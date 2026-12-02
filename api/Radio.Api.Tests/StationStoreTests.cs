using System.Text.Json;
using Microsoft.Extensions.Logging.Abstractions;
using Radio.Api;

namespace Radio.Api.Tests;

/// <summary>Records what the store asked the audio engine to do; status is settable.</summary>
public sealed class FakeAudio : IAudio
{
    public List<AudioStatus>? Statuses = [];
    public readonly List<string> Calls = [];
    public Task<List<AudioStatus>?> Status() => Task.FromResult(Statuses);
    public Task Ensure(string name, bool broadcast) { Calls.Add($"ensure {name} {broadcast}"); return Task.CompletedTask; }
    public Task Delete(string name) { Calls.Add($"delete {name}"); return Task.CompletedTask; }
    public Task Flush(string name, bool skip) { Calls.Add($"flush {name} {skip}"); return Task.CompletedTask; }
    public Task Skip(string name) { Calls.Add($"skip {name}"); return Task.CompletedTask; }

    public void Playing(string name, string url, int listeners = 1) =>
        Statuses = [new AudioStatus(name, false, listeners, true, 10, 200, false,
            new AudioNow(url, "T", "A", "B"), new TitleArtist("", ""), [])];
}

public sealed class StationStoreTests : IDisposable
{
    readonly string dir = Path.Combine(Path.GetTempPath(), "radio-test-" + Guid.NewGuid().ToString("N"));
    readonly FakeAudio audio = new();

    StationStore NewStore()
    {
        var s = new StationStore(dir, audio, NullLogger<StationStore>.Instance);
        s.Load();
        return s;
    }

    public void Dispose()
    {
        if (Directory.Exists(dir)) Directory.Delete(dir, true);
    }

    static List<Track> Tracks(params string[] names) => [.. names.Select(n => new Track($"https://x/{n}.mp3", n))];

    static PlaylistPost Post(string name, List<Track> tracks, bool live = false, int start = 0, List<Track>? fallback = null) =>
        new(name, "", tracks, live, start, fallback, false);

    [Fact]
    public async Task Stats_files_are_not_loaded_as_a_main_station()
    {
        // The Liquidsoap version loaded <name>.stats.json (a bare array) as station "main".
        Directory.CreateDirectory(dir);
        File.WriteAllText(Path.Combine(dir, "camel.json"),
            """{"name":"camel","color":"#C77DFF","tracks":[{"url":"https://x/a.mp3","title":"A","artist":null,"album":null}],"live":false,"fallback":[],"broadcast":false}""");
        File.WriteAllText(Path.Combine(dir, "camel.stats.json"),
            """[{"url":"https://x/a.mp3","title":"A","artist":"","album":"","plays":1,"skips":0,"ups":0}]""");
        File.WriteAllText(Path.Combine(dir, "camel.pos"), "0");

        var names = (await NewStore().Desired()).Select(d => d.Name).ToList();

        Assert.Equal(["camel"], names);
    }

    [Fact]
    public async Task Plays_in_order_wraps_and_persists_position()
    {
        var s = NewStore();
        await s.Upsert(Post("rock", Tracks("a", "b", "c")));

        var got = new List<string?>();
        for (int i = 0; i < 4; i++) got.Add((await s.Next("rock"))?.Title);
        Assert.Equal(["a", "b", "c", "a"], got);

        // A restarted API carries on where it was.
        Assert.Equal("b", (await NewStore().Next("rock"))?.Title);
    }

    [Fact]
    public async Task Auto_skipped_recordings_are_passed_over_unless_all_are()
    {
        var s = NewStore();
        await s.Upsert(Post("rock", Tracks("a", "b")));
        // a: 3 plays, 2 skips -> auto-skip
        for (int i = 0; i < 2; i++)
        {
            audio.Playing("rock", "https://x/a.mp3");
            await s.Started("rock", "https://x/a.mp3", 1);
            var tid = StationStore.TrackId("https://x/a.mp3");
            await s.Vote("rock", $$"""{"session":"session-{{i}}xx","track":"{{tid}}","vote":"down"}""", audio.Statuses![0]);
            await s.Started("rock", "https://x/b.mp3", 1);
        }
        await s.Started("rock", "https://x/a.mp3", 1);

        Assert.Equal(["b", "b", "b"], [(await s.Next("rock"))!.Title!, (await s.Next("rock"))!.Title!, (await s.Next("rock"))!.Title!]);
        Assert.Single((await s.AutoSkipped("rock"))!);
    }

    [Fact]
    public async Task Live_station_plays_queue_once_then_loops_fallback()
    {
        var s = NewStore();
        await s.Upsert(Post("live1", Tracks("a", "b"), live: true, start: 1, fallback: Tracks("f1", "f2")));

        var got = new List<string?>();
        for (int i = 0; i < 4; i++) got.Add((await s.Next("live1"))?.Title);

        Assert.Equal(["b", "f1", "f2", "f1"], got);
        Assert.Empty(await s.List(null));   // live stations are hidden
    }

    [Fact]
    public async Task Append_adds_to_the_end_without_flushing()
    {
        var s = NewStore();
        await s.Upsert(Post("rock", Tracks("a", "b", "c")));
        await s.Next("rock");
        audio.Calls.Clear();

        var r = await s.Append("rock", Tracks("d"));

        Assert.Equal(200, r!.Code);
        Assert.Empty(audio.Calls);
        Assert.Equal(["b", "c", "d", "a"], [(await s.Next("rock"))!.Title!, (await s.Next("rock"))!.Title!,
            (await s.Next("rock"))!.Title!, (await NewStore().Next("rock"))!.Title!]);   // persisted
    }

    [Fact]
    public async Task Append_after_a_wrap_plays_the_new_tracks_next()
    {
        var s = NewStore();
        await s.Upsert(Post("rock", Tracks("a", "b")));
        await s.Next("rock");
        await s.Next("rock");
        await s.Started("rock", "https://x/b.mp3", 1);

        await s.Append("rock", Tracks("c"));

        Assert.Equal("c", (await s.Next("rock"))?.Title);
    }

    [Fact]
    public async Task Append_and_shuffle_refuse_non_playlists_and_unknown_names()
    {
        var s = NewStore();
        await s.Upsert(Post("live1", Tracks("a"), live: true));
        await s.Upsert(new PlaylistPost("mix1", "", [], false, 0, null, false, new MixSpec(null, null, null, null, null, null)));

        Assert.Equal(400, (await s.Append("live1", Tracks("b")))!.Code);
        Assert.Equal(400, (await s.Shuffle("mix1"))!.Code);
        Assert.Null(await s.Append("nope", Tracks("b")));
        Assert.Null(await s.Shuffle("nope"));
        Assert.Equal(400, (await s.Append("live1", [new Track("file:///etc/passwd")]))!.Code);
    }

    [Fact]
    public async Task Shuffle_restarts_from_the_top_after_the_current_song_and_keeps_every_track()
    {
        var s = NewStore();
        var names = Enumerable.Range(0, 20).Select(i => $"t{i}").ToArray();
        await s.Upsert(Post("rock", Tracks(names)));
        await s.Next("rock");
        await s.Started("rock", "https://x/t0.mp3", 1);
        audio.Calls.Clear();

        var r = await s.Shuffle("rock");

        Assert.Equal(200, r!.Code);
        Assert.Equal(["flush rock False"], audio.Calls);
        var got = new List<string>();
        for (int i = 0; i < 20; i++) got.Add((await s.Next("rock"))!.Title!);
        Assert.NotEqual("t0", got[0]);   // the song playing doesn't come straight back
        Assert.Equal(names.Order(), got.Order());
    }

    [Fact]
    public async Task Replacing_a_playlist_restarts_from_the_top_after_the_current_song()
    {
        var s = NewStore();
        await s.Upsert(Post("rock", Tracks("a", "b", "c")));
        await s.Next("rock");
        await s.Next("rock");
        audio.Calls.Clear();

        var r = await s.Upsert(Post("rock", Tracks("x", "y")));

        Assert.Equal(200, r.Code);
        Assert.Equal(["flush rock False"], audio.Calls);
        Assert.Equal("x", (await s.Next("rock"))?.Title);
    }

    [Fact]
    public async Task Live_replace_keeps_the_song_playing_or_jumps_to_it()
    {
        var s = NewStore();
        await s.Upsert(Post("live1", Tracks("a", "b", "c"), live: true));

        // Jellytune moved on to c while b plays here: jump now.
        audio.Playing("live1", "https://x/b.mp3");
        audio.Calls.Clear();
        await s.Upsert(Post("live1", Tracks("a", "b", "c"), live: true, start: 2));
        Assert.Equal(["flush live1 True"], audio.Calls);
        Assert.Equal("c", (await s.Next("live1"))?.Title);

        // Same song still on here: carry on with the song after it.
        audio.Playing("live1", "https://x/b.mp3");
        audio.Calls.Clear();
        await s.Upsert(Post("live1", Tracks("a", "b", "c"), live: true, start: 1));
        Assert.Equal(["flush live1 False"], audio.Calls);
        Assert.Equal("c", (await s.Next("live1"))?.Title);
    }

    [Fact]
    public async Task Down_vote_majority_skips_and_counts()
    {
        var s = NewStore();
        await s.Upsert(Post("rock", Tracks("a", "b")));
        audio.Playing("rock", "https://x/a.mp3", listeners: 3);
        await s.Started("rock", "https://x/a.mp3", 3);
        var tid = StationStore.TrackId("https://x/a.mp3");
        audio.Calls.Clear();

        var first = await s.Vote("rock", $$"""{"session":"aaaaaaaa","track":"{{tid}}","vote":"down"}""", audio.Statuses![0]);
        var second = await s.Vote("rock", $$"""{"session":"bbbbbbbb","track":"{{tid}}","vote":"down"}""", audio.Statuses![0]);

        Assert.Equal("counted", Prop(first!.Body, "result"));
        Assert.Equal("skipped", Prop(second!.Body, "result"));
        Assert.Equal(["skip rock"], audio.Calls);
        var stats = JsonSerializer.Deserialize<List<Stat>>(File.ReadAllText(Path.Combine(dir, "rock.stats.json")), Json.Options)!;
        Assert.Equal((1, 1), (stats[0].Plays, stats[0].Skips));
    }

    [Fact]
    public async Task Votes_never_carry_over_to_the_next_song_when_the_start_event_was_lost()
    {
        var s = NewStore();
        await s.Upsert(Post("rock", Tracks("a", "b")));
        audio.Playing("rock", "https://x/a.mp3", listeners: 3);
        await s.Started("rock", "https://x/a.mp3", 3);
        await s.Vote("rock", $$"""{"session":"aaaaaaaa","track":"{{StationStore.TrackId("https://x/a.mp3")}}","vote":"down"}""", audio.Statuses![0]);

        // b starts, but the API never hears about it.
        audio.Playing("rock", "https://x/b.mp3", listeners: 3);
        audio.Calls.Clear();
        var r = await s.Vote("rock", $$"""{"session":"bbbbbbbb","track":"{{StationStore.TrackId("https://x/b.mp3")}}","vote":"down"}""", audio.Statuses![0]);

        Assert.Equal("counted", Prop(r!.Body, "result"));   // 1 of 2 needed, not 2
        Assert.Empty(audio.Calls);
    }

    [Fact]
    public async Task Stale_or_unsupported_votes_are_refused()
    {
        var s = NewStore();
        await s.Upsert(Post("rock", Tracks("a")));
        await s.Upsert(Post("live1", Tracks("a"), live: true));
        audio.Playing("rock", "https://x/a.mp3");

        var changed = await s.Vote("rock", """{"session":"aaaaaaaa","track":"nope","vote":"down"}""", audio.Statuses![0]);
        var live = await s.Vote("live1", """{"session":"aaaaaaaa","track":"x","vote":"down"}""", null);
        var badSession = await s.Vote("rock", """{"session":"a b","track":"x","vote":"down"}""", null);

        Assert.Equal(409, changed!.Code);
        Assert.Equal((400, "unsupported"), (live!.Code, Prop(live.Body, "result")));
        Assert.Equal(400, badSession!.Code);
    }

    [Fact]
    public async Task Validation_matches_the_old_messages()
    {
        var s = NewStore();
        Assert.Equal("bad playlist: no tracks", (await s.Upsert(Post("rock", []))).Message);
        Assert.Equal("bad playlist: 1 track url(s) not http(s), e.g. \"file:///etc/passwd\"",
            (await s.Upsert(Post("rock", [new Track("file:///etc/passwd")]))).Message);
        Assert.StartsWith("bad playlist: name must be", (await s.Upsert(Post("Bad Name", Tracks("a")))).Message);
        Assert.Equal("main", StationStore.ParsePost("""[{"url":"https://x/a.mp3"}]""").Name);
    }

    [Fact]
    public async Task Delete_removes_files_and_stops_the_engine_station()
    {
        var s = NewStore();
        await s.Upsert(Post("rock", Tracks("a")));
        await s.Next("rock");
        audio.Calls.Clear();

        Assert.True(await s.Delete("rock"));

        Assert.Empty(Directory.GetFiles(dir));
        Assert.Equal(["delete rock"], audio.Calls);
        Assert.False(await s.Delete("rock"));
    }

    [Fact]
    public async Task Reconcile_starts_missing_and_stops_extra_stations()
    {
        var s = NewStore();
        await s.Upsert(Post("rock", Tracks("a")));
        await s.Upsert(new PlaylistPost("mic", "", [], false, 0, null, true));
        audio.Statuses =
        [
            AudioStatus.Idle("old", false),     // not ours: stop
            AudioStatus.Idle("mic", false),     // wrong kind: stop and start again
        ];
        audio.Calls.Clear();

        await Reconciler.Once(s, audio, NullLogger.Instance);

        Assert.Equal(["delete old", "delete mic", "ensure rock False", "ensure mic True"], audio.Calls);
    }

    // The engine has asked for a, b, c, d (a playing, three downloaded ahead) and a started.
    async Task<StationStore> PlayingAWithThreeAhead()
    {
        var s = NewStore();
        await s.Upsert(Post("rock", Tracks("a", "b", "c", "d", "e")));
        for (int i = 0; i < 4; i++) await s.Next("rock");
        await s.Started("rock", "https://x/a.mp3", 1);
        return s;
    }

    [Fact]
    public async Task Audio_restart_resumes_at_the_song_that_was_playing()
    {
        var s = await PlayingAWithThreeAhead();
        audio.Statuses = [];   // engine came back empty

        await Reconciler.Once(s, audio, NullLogger.Instance);

        Assert.Equal("a", (await s.Next("rock"))?.Title);
    }

    [Fact]
    public async Task Api_restart_alone_keeps_the_read_ahead()
    {
        await PlayingAWithThreeAhead();
        var restarted = NewStore();
        audio.Statuses = [AudioStatus.Idle("rock", false)];   // engine kept playing, queue intact

        await Reconciler.Once(restarted, audio, NullLogger.Instance);

        Assert.Equal("e", (await restarted.Next("rock"))?.Title);
    }

    [Fact]
    public async Task Both_restarting_resumes_at_the_song_that_was_playing()
    {
        await PlayingAWithThreeAhead();
        var restarted = NewStore();
        audio.Statuses = [];

        await Reconciler.Once(restarted, audio, NullLogger.Instance);

        Assert.Equal("a", (await restarted.Next("rock"))?.Title);
    }

    [Fact]
    public async Task A_replaced_playlist_starts_from_the_top_after_an_audio_restart()
    {
        var s = await PlayingAWithThreeAhead();
        await s.Upsert(Post("rock", Tracks("x", "y")));
        audio.Statuses = [];

        await Reconciler.Once(s, audio, NullLogger.Instance);

        Assert.Equal("x", (await s.Next("rock"))?.Title);
    }

    static string? Prop(object o, string name) => o.GetType().GetProperty(name)?.GetValue(o)?.ToString();
}

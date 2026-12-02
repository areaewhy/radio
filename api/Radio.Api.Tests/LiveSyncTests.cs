using Microsoft.Extensions.Logging.Abstractions;

namespace Radio.Api.Tests;

/// <summary>A clock the test moves by hand.</summary>
public sealed class ManualClock : TimeProvider
{
    public DateTimeOffset Now = new(2026, 12, 2, 12, 0, 0, TimeSpan.Zero);
    public override DateTimeOffset GetUtcNow() => Now;
    public void Add(double seconds) => Now = Now.AddSeconds(seconds);
}

/// <summary>Live stations following their client's clock (jellytune): join, drift, pause, quiet.</summary>
public sealed class LiveSyncTests : IDisposable
{
    readonly string dir = Path.Combine(Path.GetTempPath(), "radio-sync-" + Guid.NewGuid().ToString("N"));
    readonly FakeAudio audio = new();
    readonly ManualClock clock = new();

    StationStore NewStore()
    {
        var s = new StationStore(dir, audio, NullLogger<StationStore>.Instance, clock);
        s.Load();
        return s;
    }

    public void Dispose()
    {
        if (Directory.Exists(dir)) Directory.Delete(dir, true);
    }

    static List<Track> Tracks(params string[] names) => [.. names.Select(n => new Track($"https://x/{n}.mp3", n))];
    static string Url(string n) => $"https://x/{n}.mp3";

    static PlaylistPost Live(int start = 0, double? position = null, bool? playing = null, List<Track>? tracks = null) =>
        new("live1", "", tracks ?? Tracks("a", "b", "c"), true, start, Tracks("f1", "f2"), false, null, position, playing);

    /// <summary>The engine is playing url, elapsed seconds in (from its cue), to listeners.</summary>
    void Engine(string? url, double elapsed = 0, int listeners = 1) =>
        audio.Statuses = [new AudioStatus("live1", false, listeners, url is not null, url is null ? -1 : elapsed, 200, false,
            new AudioNow(url ?? "", "", "", ""), new TitleArtist("", ""), [])];

    static SyncPost At(int start, double position, bool playing = true, string? url = null) => new(start, position, playing, url);

    [Fact]
    public async Task Tune_in_joins_the_clients_song_where_the_client_is()
    {
        var s = NewStore();
        await s.Upsert(Live(start: 1, position: 40, playing: true));
        clock.Add(5);

        var first = await s.Next("live1");
        var second = await s.Next("live1");

        Assert.Equal(("b", "45.0"), (first!.Title, first.CueIn));
        Assert.Equal(("c", null), (second!.Title, second.CueIn));   // the songs after it start at the top
    }

    [Fact]
    public async Task A_song_just_started_is_not_cued()
    {
        var s = NewStore();
        await s.Upsert(Live(position: 1, playing: true));

        Assert.Null((await s.Next("live1"))!.CueIn);
    }

    [Fact]
    public async Task A_client_that_sends_no_position_keeps_the_old_behaviour()
    {
        var s = NewStore();
        await s.Upsert(Live());
        clock.Add(600);   // long past the quiet limit: does not apply without a clock

        var t = await s.Next("live1");
        await s.CheckQuiet();

        Assert.Equal(("a", null), (t!.Title, t.CueIn));
        Assert.DoesNotContain(audio.Calls, c => c.StartsWith("flush"));
    }

    [Fact]
    public async Task In_step_reports_change_nothing()
    {
        var s = NewStore();
        await s.Upsert(Live(position: 30, playing: true));
        await s.Next("live1");   // a, cued at 30
        Engine(Url("a"), elapsed: 8);   // 30 + 8 = 38
        audio.Calls.Clear();

        var r = await s.Sync("live1", At(0, 45));   // 7 s apart: within the drift limit

        Assert.Equal((200, "live1: instep"), (r!.Code, r.Message));
        Assert.Empty(audio.Calls);
    }

    [Fact]
    public async Task Drift_or_the_wrong_song_jumps_back_to_the_client()
    {
        var s = NewStore();
        await s.Upsert(Live(position: 30, playing: true));
        await s.Next("live1");
        Engine(Url("a"), elapsed: 8);   // engine at 38
        audio.Calls.Clear();

        var drift = await s.Sync("live1", At(0, 60));   // client at 60: 22 s apart
        var next = await s.Next("live1");
        Engine(Url("c"), elapsed: 3);   // engine on another song
        var wrong = await s.Sync("live1", At(0, 70));

        Assert.Equal("live1: jump", drift!.Message);
        Assert.Equal(("a", "60.0"), (next!.Title, next.CueIn));
        Assert.Equal("live1: jump", wrong!.Message);
        Assert.Equal(["flush live1 True", "flush live1 True"], audio.Calls);
    }

    [Fact]
    public async Task Pause_is_silence_then_the_fallback_after_30_s_and_resume_rejoins()
    {
        var s = NewStore();
        await s.Upsert(Live(position: 30, playing: true));
        await s.Next("live1");
        Engine(Url("a"), elapsed: 5);
        audio.Calls.Clear();

        var paused = await s.Sync("live1", At(0, 35, playing: false));
        var silent = await s.Next("live1");
        clock.Add(29);
        var stillSilent = await s.Next("live1");
        clock.Add(2);
        var fallback = await s.Next("live1");
        Engine(Url("f1"), elapsed: 2);
        var resumed = await s.Sync("live1", At(0, 35));
        var back = await s.Next("live1");

        Assert.Equal("live1: paused", paused!.Message);
        Assert.Null(silent);
        Assert.Null(stillSilent);
        Assert.Equal("f1", fallback!.Title);
        Assert.Equal("live1: jump", resumed!.Message);
        Assert.Equal(("a", "35.0"), (back!.Title, back.CueIn));
        Assert.Equal(["flush live1 True", "flush live1 True"], audio.Calls);
    }

    [Fact]
    public async Task A_client_gone_quiet_gets_the_fallback_once()
    {
        var s = NewStore();
        await s.Upsert(Live(position: 30, playing: true));
        await s.Next("live1");
        audio.Calls.Clear();

        clock.Add(29);
        await s.CheckQuiet();
        Assert.Empty(audio.Calls);   // not yet

        clock.Add(2);
        await s.CheckQuiet();
        await s.CheckQuiet();
        Assert.Equal(["flush live1 True"], audio.Calls);   // once
        Assert.Equal("f1", (await s.Next("live1"))!.Title);
    }

    [Fact]
    public async Task An_idle_engine_is_only_pointed_at_the_clients_song()
    {
        var s = NewStore();
        await s.Upsert(Live(position: 30, playing: true));
        await s.Next("live1");
        await s.Next("live1");   // read ahead past the client's song
        Engine(null, listeners: 0);
        audio.Calls.Clear();

        var r = await s.Sync("live1", At(0, 50));
        var t = await s.Next("live1");

        Assert.Equal("live1: idle", r!.Message);
        Assert.Empty(audio.Calls);
        Assert.Equal(("a", "50.0"), (t!.Title, t.CueIn));
    }

    [Fact]
    public async Task Loading_with_listeners_is_left_alone()
    {
        var s = NewStore();
        await s.Upsert(Live(position: 30, playing: true));
        await s.Next("live1");
        Engine(null, listeners: 1);   // downloading the jump
        audio.Calls.Clear();

        Assert.Equal("live1: wait", (await s.Sync("live1", At(0, 32)))!.Message);
        Assert.Empty(audio.Calls);
    }

    [Fact]
    public async Task Switching_off_plays_the_fallback_at_once_even_when_paused()
    {
        var s = NewStore();
        await s.Upsert(Live(position: 30, playing: true));
        await s.Sync("live1", At(0, 31, playing: false));

        await s.Upsert(Live(tracks: []));   // jellytune's switch off: no tracks, no position

        Assert.Equal("f1", (await s.Next("live1"))!.Title);
    }

    [Fact]
    public async Task Sync_refuses_other_queues_kinds_and_names()
    {
        var s = NewStore();
        await s.Upsert(Live(position: 0, playing: true));
        await s.Upsert(new PlaylistPost("rock", "", Tracks("a"), false, 0, null, false));

        Assert.Equal(409, (await s.Sync("live1", At(5, 0)))!.Code);
        Assert.Equal(409, (await s.Sync("live1", At(0, 0, url: Url("zzz"))))!.Code);
        Assert.Equal(200, (await s.Sync("live1", At(0, 0, url: Url("a"))))!.Code);
        Assert.Equal(400, (await s.Sync("rock", At(0, 0)))!.Code);
        Assert.Null(await s.Sync("nope", At(0, 0)));
    }

    [Fact]
    public void Sync_bodies_are_validated()
    {
        Assert.Equal(new SyncPost(1, 12.5, false, null), StationStore.ParseSync("""{"start":1,"position":12.5,"playing":false}"""));
        Assert.Throws<FormatException>(() => StationStore.ParseSync("""{"start":1,"position":-1,"playing":true}"""));
        Assert.Throws<FormatException>(() => StationStore.ParseSync("""{"start":1,"playing":true}"""));
        Assert.Throws<FormatException>(() => StationStore.ParseSync("""{"position":1,"playing":true}"""));
        var p = StationStore.ParsePost("""{"name":"l","live":true,"tracks":[],"position":3,"playing":true}""");
        Assert.Equal((3.0, true), (p.Position, p.Playing));
    }
}

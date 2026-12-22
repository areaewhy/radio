using System.Text.Json;
using Microsoft.Extensions.Logging.Abstractions;
using Radio.Api;

namespace Radio.Api.Tests;

public sealed class MixTests : IDisposable
{
    readonly string dir = Path.Combine(Path.GetTempPath(), "radio-mix-" + Guid.NewGuid().ToString("N"));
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

    static Track T(string n, string artist = "", string album = "") => new($"https://x/{n}.mp3", n, artist, album);

    static PlaylistPost Src(string name, params Track[] t) => new(name, "", [.. t], false, 0, null, false);

    static PlaylistPost Live(string name, params Track[] t) => new(name, "", [.. t], true, 0, null, false);

    static PlaylistPost Mix(string name, MixSpec? spec = null) =>
        new(name, "", [], false, 0, null, false, spec ?? new MixSpec(null, null, null, null, null, null));

    static MixSpec Spec(string[]? stations = null, int? lo = null, int? hi = null,
        string? artist = null, string? album = null, string? title = null) =>
        new(stations is null ? null : [.. stations], lo, hi, artist, album, title);

    static async Task<List<string>> Draw(StationStore s, string mix, int n)
    {
        var got = new List<string>();
        for (int i = 0; i < n; i++) got.Add((await s.Next(mix))?.Title ?? "<null>");
        return got;
    }

    // ---- ParsePost ----------------------------------------------------------------

    [Fact]
    public void ParsePost_reads_a_mix()
    {
        var p = StationStore.ParsePost("""
            {"name":"classic","mix":{"stations":["Yes"," genesis"],"years":[null,1979],"artist":"^Yes$","album":"a","title":"(?i)t"}}
            """);
        Assert.Equal(["yes", "genesis"], p.Mix!.Stations);
        Assert.Null(p.Mix.MinYear);
        Assert.Equal(1979, p.Mix.MaxYear);
        Assert.Equal("^Yes$", p.Mix.Artist);
        Assert.Empty(p.Tracks);
    }

    [Fact]
    public void ParsePost_empty_mix_is_a_mix_of_everything()
    {
        var p = StationStore.ParsePost("""{"name":"all","mix":{}}""");
        Assert.NotNull(p.Mix);
        Assert.Null(p.Mix.Stations);
    }

    [Theory]
    [InlineData("""{"name":"m","mix":{},"tracks":[]}""")]
    [InlineData("""{"name":"m","mix":{},"live":true}""")]
    [InlineData("""{"name":"m","mix":{},"broadcast":true}""")]
    [InlineData("""{"name":"m","mix":{},"fallback":[]}""")]
    [InlineData("""{"name":"m","mix":{"artist":"(unclosed"}}""")]
    [InlineData("""{"name":"m","mix":{"years":[1970]}}""")]
    [InlineData("""{"name":"m","mix":{"years":[1970,1980,1990]}}""")]
    [InlineData("""{"name":"m","mix":{"years":["1970",null]}}""")]
    [InlineData("""{"name":"m","mix":{"years":[1.5,null]}}""")]
    [InlineData("""{"name":"m","mix":{"years":1970}}""")]
    [InlineData("""{"name":"m","mix":{"years":[1980,1970]}}""")]
    [InlineData("""{"name":"m","mix":{"stations":"yes"}}""")]
    [InlineData("""{"name":"m","mix":{"stations":[1]}}""")]
    [InlineData("""{"name":"m","mix":{"artist":5}}""")]
    [InlineData("""{"name":"m","mix":{"tags":"album:foxtrot"}}""")]
    [InlineData("""{"name":"m","mix":{"tags":[1]}}""")]
    [InlineData("""{"name":"m","mix":{"tags":[" "]}}""")]
    [InlineData("""{"name":"m","tracks":[{"url":"https://x/a.mp3","tags":"x"}]}""")]
    [InlineData("""{"name":"m","tracks":[{"url":"https://x/a.mp3","tags":[""]}]}""")]
    [InlineData("""{"name":"m","mix":[]}""")]
    public void ParsePost_rejects_bad_mix(string body)
    {
        var e = Assert.Throws<FormatException>(() => StationStore.ParsePost(body));
        Assert.False(string.IsNullOrWhiteSpace(e.Message));
    }

    [Fact]
    public void ParsePost_reads_tags_trimmed_lowercased_deduped()
    {
        var p = StationStore.ParsePost("""
            {"name":"a","tracks":[{"url":"https://x/a.mp3","tags":[" Album:Foxtrot","album:foxtrot","song:x"]},{"url":"https://x/b.mp3"}]}
            """);
        Assert.Equal(["album:foxtrot", "song:x"], p.Tracks[0].Tags);
        Assert.Null(p.Tracks[1].Tags);
        Assert.Equal(["album:foxtrot"], StationStore.ParsePost("""{"name":"m","mix":{"tags":["ALBUM:Foxtrot"]}}""").Mix!.Tags);
    }

    [Fact]
    public void ParsePost_without_mix_is_unchanged()
    {
        Assert.Null(StationStore.ParsePost("""{"name":"a","tracks":[{"url":"https://x/a.mp3"}]}""").Mix);
    }

    // ---- year parsing -------------------------------------------------------------

    [Theory]
    [InlineData("London-05-24-75", 1975)]
    [InlineData("Paris-1-2-03", 2003)]
    [InlineData("Live-12-31-49", 2049)]
    [InlineData("Live-12-31-50", 1950)]
    [InlineData("1971 Demos", 1971)]
    [InlineData("2004", 2004)]
    [InlineData("73 Soundboards", 1973)]
    [InlineData("70s Demos", 1970)]
    [InlineData("05 Rarities", 2005)]
    public void Year_is_derived_from_album(string album, int year) => Assert.Equal(year, MixYear.FromAlbum(album));

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("Close to the Edge")]
    [InlineData("12345 Thing")]
    [InlineData("73Soundboards")]
    [InlineData("Best of 1971")]
    public void Year_unparseable(string? album) => Assert.Null(MixYear.FromAlbum(album));

    // ---- selection ----------------------------------------------------------------

    [Fact]
    public async Task Picks_only_from_named_eligible_stations()
    {
        var s = NewStore();
        await s.Upsert(Src("yes", T("y1"), T("y2")));
        await s.Upsert(Src("other", T("o1")));
        await s.Upsert(Live("live1", T("l1")));
        await s.Upsert(new PlaylistPost("mic", "", [], false, 0, null, true));
        await s.Upsert(Mix("m2"));
        await s.Upsert(Mix("m1", Spec(["yes", "live1", "mic", "m2", "ghost"])));

        var got = await Draw(s, "m1", 40);
        Assert.All(got, g => Assert.StartsWith("y", g));
        Assert.Contains("y1", got);
        Assert.Contains("y2", got);
    }

    [Fact]
    public async Task All_eligible_when_stations_omitted_excluding_live_broadcast_mix_and_self()
    {
        var s = NewStore();
        await s.Upsert(Src("a", T("a1")));
        await s.Upsert(Src("b", T("b1")));
        await s.Upsert(Live("live1", T("l1")));
        await s.Upsert(new PlaylistPost("mic", "", [], false, 0, null, true));
        await s.Upsert(Mix("m1"));
        await s.Upsert(Mix("m2"));

        var got = await Draw(s, "m1", 60);
        Assert.Equal(["a1", "b1"], got.Distinct().Order());
    }

    [Fact]
    public async Task Regex_and_years_filter()
    {
        var s = NewStore();
        await s.Upsert(Src("a",
            T("old", "Yes", "London-05-24-75"), T("new", "Yes", "1985 Tour"),
            T("other", "Genesis", "London-05-24-75"), T("noyear", "Yes", "Studio")));
        await s.Upsert(Mix("m1", Spec(lo: 1970, hi: 1979, artist: "^Yes$")));
        await s.Upsert(Mix("m2", Spec(lo: 1980)));
        await s.Upsert(Mix("m3", Spec(title: "(?i)^NEW$|^OTHER$")));
        await s.Upsert(Mix("m4", Spec(album: "Nothing matches")));

        Assert.Equal(["old"], (await Draw(s, "m1", 10)).Distinct());
        Assert.Equal(["new"], (await Draw(s, "m2", 10)).Distinct());
        Assert.Equal(["new", "other"], (await Draw(s, "m3", 40)).Distinct().Order());
        Assert.Null(await s.Next("m4"));
    }

    static Track Tagged(string n, params string[] tags) => new($"https://x/{n}.mp3", n, "", "", [.. tags]);

    [Fact]
    public async Task Tags_filter_matches_any_listed_tag_and_combines_with_regex()
    {
        var s = NewStore();
        await s.Upsert(Src("a", Tagged("fox", "album:foxtrot"), Tagged("sel", "album:selling-england", "song:firth"),
            Tagged("abacab", "album:abacab"), T("untagged")));
        await s.Upsert(Mix("m1", Spec() with { Tags = ["album:foxtrot", "album:selling-england"] }));
        await s.Upsert(Mix("m2", Spec(title: "^sel$") with { Tags = ["album:foxtrot", "album:selling-england"] }));
        await s.Upsert(Mix("m3", Spec() with { Tags = [] }));

        Assert.Equal(["fox", "sel"], (await Draw(s, "m1", 40)).Distinct().Order());
        Assert.Equal(["sel"], (await Draw(s, "m2", 10)).Distinct());
        Assert.Equal(4, (await Draw(s, "m3", 80)).Distinct().Count());
    }

    [Fact]
    public async Task Source_auto_skipped_track_is_excluded()
    {
        var s = NewStore();
        await s.Upsert(Src("a", T("bad"), T("good")));
        await s.Upsert(Mix("m1"));
        // bad: 3 plays, 2 skips on the SOURCE station -> auto-skip
        for (int i = 0; i < 2; i++)
        {
            audio.Playing("a", "https://x/bad.mp3");
            await s.Started("a", "https://x/bad.mp3", 1);
            await s.Vote("a", $$"""{"session":"session-{{i}}xx","track":"{{StationStore.TrackId("https://x/bad.mp3")}}","vote":"down"}""", audio.Statuses![0]);
            await s.Started("a", "https://x/good.mp3", 1);
        }
        await s.Started("a", "https://x/bad.mp3", 1);

        Assert.Equal(["good"], (await Draw(s, "m1", 20)).Distinct());
    }

    [Fact]
    public async Task No_immediate_repeat_of_a_track_or_source_when_alternatives_exist()
    {
        var s = NewStore();
        await s.Upsert(Src("a", T("a1"), T("a2"), T("a3")));
        await s.Upsert(Src("b", T("b1"), T("b2"), T("b3")));
        await s.Upsert(Mix("m1"));

        var got = await Draw(s, "m1", 6);   // exactly all six tracks, no repeats
        Assert.Equal(6, got.Distinct().Count());
        for (int i = 1; i < 6; i++)
            Assert.NotEqual(got[i][0], got[i - 1][0]);   // a / b alternate while both have fresh tracks
    }

    [Fact]
    public async Task Repeats_allowed_when_nothing_fresh_left()
    {
        var s = NewStore();
        await s.Upsert(Src("a", T("a1")));
        await s.Upsert(Mix("m1"));

        Assert.Equal(["a1", "a1", "a1"], await Draw(s, "m1", 3));
    }

    [Fact]
    public async Task Edits_to_a_source_apply_on_the_next_pick()
    {
        var s = NewStore();
        await s.Upsert(Src("a", T("a1")));
        await s.Upsert(Mix("m1"));
        Assert.Equal("a1", (await s.Next("m1"))!.Title);

        await s.Upsert(Src("a", T("a2")));
        Assert.Equal("a2", (await s.Next("m1"))!.Title);

        await s.Delete("a");
        Assert.Null(await s.Next("m1"));

        await s.Upsert(Src("b", T("b1")));
        Assert.Equal("b1", (await s.Next("m1"))!.Title);
    }

    // ---- votes land on the source -------------------------------------------------

    [Fact]
    public async Task Plays_and_votes_land_on_the_source_station()
    {
        var s = NewStore();
        await s.Upsert(Src("a", T("a1")));
        await s.Upsert(Mix("m1"));
        var t = (await s.Next("m1"))!;

        audio.Playing("m1", t.Url);
        await s.Started("m1", t.Url, 1);
        var tid = StationStore.TrackId(t.Url);
        await s.Vote("m1", $$"""{"session":"session-1xx","track":"{{tid}}","vote":"up"}""", audio.Statuses![0]);
        await s.Vote("m1", $$"""{"session":"session-2xx","track":"{{tid}}","vote":"down"}""", audio.Statuses![0]);

        // one listener: a single down vote skips
        Assert.Contains("skip m1", audio.Calls);
        var statsFile = File.ReadAllText(Path.Combine(dir, "a.stats.json"));
        Assert.Contains("\"plays\":1", statsFile);
        Assert.Contains("\"skips\":1", statsFile);
        Assert.Contains("\"ups\":1", statsFile);
        Assert.False(File.Exists(Path.Combine(dir, "m1.stats.json")));
    }

    [Fact]
    public async Task Unknown_source_after_restart_is_not_counted_and_does_not_crash()
    {
        var s = NewStore();
        await s.Upsert(Src("a", T("a1")));
        await s.Upsert(Mix("m1"));
        var s2 = NewStore();   // no memory of what was handed out

        await s2.Started("m1", "https://x/a1.mp3", 1);

        Assert.False(File.Exists(Path.Combine(dir, "a.stats.json")));
        Assert.False(File.Exists(Path.Combine(dir, "m1.stats.json")));
    }

    // ---- persistence, listing -----------------------------------------------------

    [Fact]
    public async Task Mix_spec_survives_save_and_load()
    {
        var s = NewStore();
        await s.Upsert(Src("a", T("a1", "Yes", "1971 Demos"), T("a2", "Yes", "1985"), T("a3", "Yes", "1971 Demos")));
        await s.Upsert(Mix("m1", Spec(["a"], 1970, 1979, "^Yes$", null, "^a1$")));

        var s2 = NewStore();
        var json = JsonSerializer.Serialize(await s2.Info("m1", null), Json.Options);
        Assert.Contains("\"min_year\":1970", json);
        Assert.Equal(["a1"], (await Draw(s2, "m1", 5)).Distinct());
        Assert.Contains(await s2.Desired(), d => d.Name == "m1");
        Assert.DoesNotContain("tracks", File.ReadAllText(Path.Combine(dir, "m1.json")));
    }

    [Fact]
    public async Task Track_and_mix_tags_survive_save_and_load()
    {
        var s = NewStore();
        await s.Upsert(Src("a", Tagged("fox", "album:foxtrot"), T("plain")));
        await s.Upsert(Mix("m1", Spec() with { Tags = ["album:foxtrot"] }));

        var s2 = NewStore();
        Assert.Equal(["fox"], (await Draw(s2, "m1", 5)).Distinct());
        Assert.Contains("\"tags\":[\"album:foxtrot\"]", File.ReadAllText(Path.Combine(dir, "a.json")));
        Assert.DoesNotContain("\"tags\":null", File.ReadAllText(Path.Combine(dir, "a.json")));
    }

    [Fact]
    public async Task Mix_lists_and_reports_without_crashing()
    {
        var s = NewStore();
        await s.Upsert(Src("a", T("a1"), T("a2")));
        await s.Upsert(Mix("m1", Spec(title: "a1")));
        await s.Upsert(Mix("empty", Spec(title: "zzz")));

        var json = JsonSerializer.Serialize(await s.List(null), Json.Options);
        Assert.Contains("\"name\":\"m1\"", json);
        Assert.Contains("\"tracks\":1", json);
        Assert.Contains("\"name\":\"empty\"", json);
        Assert.Null(await s.Next("empty"));
        await s.Rewind("m1");
        Assert.Equal(["a", "empty", "m1"], (await s.Desired()).Select(d => d.Name).Order());
        Assert.True(await s.Delete("m1"));
        Assert.Equal("a1", (await s.Next("a"))!.Title);
    }

    [Fact]
    public async Task Hidden_station_is_unlisted_and_only_in_mixes_that_name_it()
    {
        var s = NewStore();
        await s.Upsert(Src("a", T("a1")));
        await s.Upsert(Src("pool", T("p1")) with { Hidden = true });
        await s.Upsert(Mix("everything"));
        await s.Upsert(Mix("only", Spec(["pool"])));

        var list = JsonSerializer.Serialize(await s.List(null), Json.Options);
        Assert.DoesNotContain("\"name\":\"pool\"", list);
        Assert.Contains("\"name\":\"only\"", list);
        Assert.Equal(["a1"], (await Draw(s, "everything", 10)).Distinct());
        Assert.Equal(["p1"], (await Draw(s, "only", 3)).Distinct());
        Assert.Contains("\"hidden\":true", JsonSerializer.Serialize(await s.Info("pool", null), Json.Options));

        var s2 = NewStore();   // survives save and load
        Assert.DoesNotContain("\"name\":\"pool\"", JsonSerializer.Serialize(await s2.List(null), Json.Options));
        Assert.Equal(["p1"], (await Draw(s2, "only", 2)).Distinct());

        await s2.Upsert(Src("pool", T("p1")));   // same name overwrites: listed again
        Assert.Contains("\"name\":\"pool\"", JsonSerializer.Serialize(await s2.List(null), Json.Options));
    }

    [Fact]
    public void ParsePost_reads_hidden()
    {
        Assert.True(StationStore.ParsePost("""{"name":"p","hidden":true,"tracks":[{"url":"https://x/1.mp3"}]}""").Hidden);
        Assert.False(StationStore.ParsePost("""{"name":"p","tracks":[{"url":"https://x/1.mp3"}]}""").Hidden);
    }

    [Theory]
    [InlineData("https://www.Andy.com/A/x%20y.mp3", "andy.com/A/x y.mp3")]
    [InlineData("http://andy.com/A/x y.mp3", "andy.com/A/x y.mp3")]
    [InlineData("https://andy.com/A/Rock%20%26%20Roll.mp3", "andy.com/A/Rock & Roll.mp3")]
    public void Key_ignores_scheme_www_and_escaping(string url, string key) => Assert.Equal(key, MixState.Key(url));

    [Fact]
    public async Task Same_recording_on_two_sources_is_one_track()
    {
        var s = NewStore();
        Assert.Equal(201, (await s.Upsert(Src("a", new Track("https://www.x.com/A/one%20%26%20song.mp3", "one"), new Track("https://x.com/A/two.mp3", "two")))).Code);
        Assert.Equal(201, (await s.Upsert(Src("b", new Track("http://x.com/A/one%20&%20song.mp3", "one"), new Track("https://x.com/B/three.mp3", "three")))).Code);
        await s.Upsert(Mix("m1"));

        Assert.Contains("\"tracks\":3", JsonSerializer.Serialize(await s.Info("m1", null), Json.Options));
        var got = await Draw(s, "m1", 3);   // all three, "one" only once
        Assert.Equal(["one", "three", "two"], got.Order());
    }

    [Theory]
    [InlineData(0.0, 0.20)]   // per track: 500 / 2500
    [InlineData(0.5, 0.33)]   // sqrt: 22.4 / (44.7 + 22.4)
    [InlineData(1.0, 0.50)]   // every artist equal
    public async Task Balance_scales_artist_weight(double balance, double bShare)
    {
        var s = NewStore();
        // Two stations, one artist spread over both: weighting is per artist, not per station.
        await s.Upsert(Src("one", [.. Enumerable.Range(0, 1000).Select(i => T($"a{i}", "A"))]));
        await s.Upsert(Src("two", [.. Enumerable.Range(1000, 1000).Select(i => T($"a{i}", "A")),
            .. Enumerable.Range(0, 500).Select(i => T($"b{i}", "b"))]));
        await s.Upsert(Mix("m1", Spec() with { Balance = balance }));

        var got = await Draw(s, "m1", 1500);
        Assert.InRange(got.Count(t => t[0] == 'b') / 1500.0, bShare - 0.05, bShare + 0.05);
        Assert.Contains(Enumerable.Range(1, 1499), i => got[i][0] == got[i - 1][0]);   // an artist may repeat
    }

    [Fact]
    public void ParsePost_reads_mix_balance()
    {
        Assert.Equal(0.5, StationStore.ParsePost("""{"name":"m","mix":{"balance":0.5}}""").Mix!.Balance);
        Assert.Null(StationStore.ParsePost("""{"name":"m","mix":{}}""").Mix!.Balance);
    }

    [Theory]
    [InlineData("1.5")]
    [InlineData("-0.1")]
    [InlineData("\"half\"")]
    public void ParsePost_rejects_bad_balance(string v) =>
        Assert.Throws<FormatException>(() => StationStore.ParsePost($$$"""{"name":"m","mix":{"balance":{{{v}}}}}"""));

    [Fact]
    public async Task Balance_survives_save_and_load()
    {
        var s = NewStore();
        await s.Upsert(Src("a", T("a1", "A"), T("b1", "B")));
        await s.Upsert(Mix("m1", Spec() with { Balance = 0.5 }));
        Assert.Contains("\"balance\":0.5", File.ReadAllText(Path.Combine(dir, "m1.json")));
        Assert.Contains("\"balance\":0.5", JsonSerializer.Serialize(await NewStore().Info("m1", null), Json.Options));
    }

    [Fact]
    public async Task Balance_by_album_weights_shows_not_artists()
    {
        var s = NewStore();
        // One artist, two shows (900 and 300 tracks): at balance 1 by album each show gets half the plays.
        await s.Upsert(Src("a", [.. Enumerable.Range(0, 900).Select(i => T($"big{i}", "A", "Big-01-01-80")),
            .. Enumerable.Range(0, 300).Select(i => T($"s{i}", "A", "Small-01-01-81"))]));
        await s.Upsert(Mix("m1", Spec() with { Balance = 1, BalanceBy = "album" }));
        var got = await Draw(s, "m1", 600);
        Assert.InRange(got.Count(t => t.StartsWith('s')) / 600.0, 0.42, 0.58);   // equal shows: 0.5 (per track: 0.25)
        Assert.Equal("album", StationStore.ParsePost("""{"name":"m","mix":{"balance_by":"Album"}}""").Mix!.BalanceBy);
        Assert.Throws<FormatException>(() => StationStore.ParsePost("""{"name":"m","mix":{"balance_by":"song"}}"""));
    }

    [Fact]
    public async Task Mix_lists_its_sources_auto_skips_that_it_matches()
    {
        var s = NewStore();
        var bad = T("bad", "A");
        await s.Upsert(Src("pool", bad, T("other", "B")));
        await s.Upsert(Mix("m1", Spec(artist: "^A$")));
        await s.Upsert(Mix("m2", Spec(artist: "^B$")));
        for (int i = 0; i < 3; i++)
        {
            audio.Playing("pool", bad.Url, listeners: 1);
            await s.Started("pool", bad.Url, 1);
            await s.Vote("pool", $$"""{"session":"session-000{{i}}","track":"{{StationStore.TrackId(bad.Url)}}","vote":"down"}""", audio.Statuses![0]);
            await s.Started("pool", "", 1);   // another song in between, so the next start counts
        }
        Assert.Single((await s.AutoSkipped("pool"))!);
        Assert.Single((await s.AutoSkipped("m1"))!);
        Assert.Empty((await s.AutoSkipped("m2"))!);
    }

    [Fact]
    public async Task Stats_merge_by_normalized_url_once_per_pair()
    {
        var s = NewStore();
        var a = new Track("https://www.x.com/A/one%20song.mp3", "one", "A");
        await s.Upsert(Src("old", a, T("gone", "A")));
        await s.Upsert(Src("pool", new Track("https://x.com/A/one song.mp3".Replace(" ", "%20"), "one", "A")));
        for (int i = 0; i < 2; i++) { audio.Playing("old", a.Url); await s.Started("old", a.Url, 1); await s.Started("old", "", 1); }

        var r = await s.MergeStats("pool", "old", again: false);
        Assert.Equal(200, r!.Code);
        Assert.Contains("1 recordings", r.Message);
        Assert.Equal(409, (await s.MergeStats("pool", "old", again: false))!.Code);
        Assert.Equal(200, (await s.MergeStats("pool", "old", again: true))!.Code);
        Assert.Null(await s.MergeStats("pool", "nope", false));
        var stats = File.ReadAllText(Path.Combine(dir, "pool.stats.json"));
        Assert.Contains("\"url\":\"https://x.com/A/one%20song.mp3\"", stats);   // the pool's URL
        Assert.Contains("\"plays\":4", stats);                                     // 2 plays, merged twice
        Assert.True(NewStore() is var s2 && (await s2.MergeStats("pool", "old", false))!.Code == 409);   // guard survives restart
    }

    [Fact]
    public async Task Tracks_from_swaps_a_staged_list_in_whole()
    {
        var s = NewStore();
        var keep = T("keep", "A");
        await s.Upsert(Src("pool", keep, T("old", "A")) with { Hidden = true });
        await s.Upsert(Mix("m", Spec(["pool"])));
        audio.Playing("pool", keep.Url); await s.Started("pool", keep.Url, 1); await s.Started("pool", "", 1);
        await s.Upsert(Src("stage", keep, T("new1", "B")) with { Hidden = true });
        await s.Append("stage", [T("new2", "B")]);

        Assert.Equal(400, (await s.TracksFrom("pool", "m"))!.Code);   // a mix has no tracks
        Assert.Equal(400, (await s.TracksFrom("pool", "pool"))!.Code);
        Assert.Null(await s.TracksFrom("pool", "nope"));
        Assert.Equal(200, (await s.TracksFrom("pool", "stage"))!.Code);

        Assert.False(await s.Exists("stage"));
        var r = NewStore();   // what was saved
        Assert.Equal(["keep", "new1", "new2"], JsonDocument.Parse(File.ReadAllText(Path.Combine(dir, "pool.json")))
            .RootElement.GetProperty("tracks").EnumerateArray().Select(t => t.GetProperty("title").GetString() ?? "").ToArray());
        Assert.Contains("\"plays\":1", File.ReadAllText(Path.Combine(dir, "pool.stats.json")));   // stats kept
        Assert.DoesNotContain(await r.List(null), o => JsonSerializer.Serialize(o).Contains("\"name\":\"pool\""));   // still hidden
        Assert.Equal(3, (await Draw(r, "m", 30)).Distinct().Count());   // the mix sees the new list
    }

    [Fact]
    public async Task History_lists_started_songs_newest_first_capped_and_kept()
    {
        var s = NewStore();
        await s.Upsert(Src("pool", T("a", "A", "show1"), T("b", "B", "show2")) with { Hidden = true });
        await s.Upsert(Mix("m", Spec(["pool"])));
        var first = (await s.Next("m"))!;
        await s.Started("m", first.Url, 2);
        await s.Started("m", first.Url, 2);   // the same start reported twice: one entry
        await s.Started("m", "", 1);          // nothing on: no entry
        var h = (await s.History("m"))!;
        Assert.Single(h);
        Assert.Equal((first.Title, first.Artist, first.Album, 2), (h[0].Title, h[0].Artist, h[0].Album, h[0].Listeners));
        Assert.NotEqual("", h[0].Artist);   // looked up on the source station
        Assert.Empty((await s.History("pool"))!);   // the pool didn't play it
        Assert.Null(await s.History("nope"));

        for (int i = 0; i < StationStore.HistoryMax + 5; i++)
        {
            await s.Started("pool", "https://x/a.mp3", 0);
            await s.Started("pool", "https://x/b.mp3", 0);
        }
        h = (await s.History("pool"))!;
        Assert.Equal(StationStore.HistoryMax, h.Count);
        Assert.Equal("b", h[0].Title);   // newest first
        Assert.True(h[0].At >= h[^1].At);

        var r = NewStore();   // kept across a restart, and not read as a station
        Assert.Equal(StationStore.HistoryMax, (await r.History("pool"))!.Count);
        Assert.Single((await r.History("m"))!);
        Assert.False(await r.Exists("pool.history"));
        Assert.False(await r.Exists("main"));   // a bare array would load as station "main"
        await r.Delete("m");
        Assert.False(File.Exists(Path.Combine(dir, "m.history.json")));
    }

    [Fact]
    public async Task Count_cache_follows_filter_and_sources()
    {
        var s = NewStore();
        await s.Upsert(Src("a", T("a1", "A"), T("b1", "B")));
        await s.Upsert(Mix("m1", Spec(artist: "^A$")));
        Assert.Contains("\"tracks\":1", JsonSerializer.Serialize(await s.Info("m1", null), Json.Options));
        await s.Upsert(Mix("m1", Spec()));
        Assert.Contains("\"tracks\":2", JsonSerializer.Serialize(await s.Info("m1", null), Json.Options));
        await s.Upsert(Src("b", T("c1", "C")));
        Assert.Contains("\"tracks\":3", JsonSerializer.Serialize(await s.Info("m1", null), Json.Options));
    }

    [Fact]
    public async Task Cannot_turn_a_playlist_into_a_mix_or_back()
    {
        var s = NewStore();
        await s.Upsert(Src("a", T("a1")));
        await s.Upsert(Mix("m1"));

        Assert.Equal(400, (await s.Upsert(Mix("a"))).Code);
        Assert.Equal(400, (await s.Upsert(Src("m1", T("x")))).Code);
        Assert.Equal(200, (await s.Upsert(Mix("m1", Spec(title: "a1")))).Code);
    }
}

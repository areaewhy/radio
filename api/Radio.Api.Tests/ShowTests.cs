using System.Text.Json;
using Microsoft.Extensions.Logging.Abstractions;

namespace Radio.Api.Tests;

/// <summary>Shows: the pool's shows (newest first), and show stations: one show, in order, once,
/// shared by everyone who opens it, swept when nobody listens.</summary>
public sealed class ShowTests : IDisposable
{
    readonly string dir = Path.Combine(Path.GetTempPath(), "radio-show-" + Guid.NewGuid().ToString("N"));
    readonly FakeAudio audio = new();
    readonly ManualClock clock = new();

    StationStore NewStore(ShowRules? rules = null)
    {
        var s = new StationStore(dir, audio, NullLogger<StationStore>.Instance, clock);
        s.Load();
        s.Visitors = new VisitorRules(Pool: "pool");
        s.ShowLimits = rules ?? new ShowRules();
        return s;
    }

    public void Dispose()
    {
        if (Directory.Exists(dir)) Directory.Delete(dir, true);
    }

    static Track T(string n, string artist, string album) => new($"https://x/{n}.mp3", n, artist, album);

    // Pool order = newest show first, each show's songs in order (as radio-refresh uploads it).
    async Task<StationStore> WithPool(ShowRules? rules = null)
    {
        var s = NewStore(rules);
        await s.Upsert(new PlaylistPost("pool", "", [
            T("c1", "Rush", "Charlotte-11-22-26"), T("c2", "Rush", "Charlotte-11-22-26"), T("c3", "Rush", "Charlotte-11-22-26"),
            T("w1", "WHO", "Albany-11-18-96"),
            T("t1", "Rush", "Toronto-05-03-81"), T("t2", "Rush", "Toronto-05-03-81"),
        ], false, 0, null, false, Hidden: true));
        return s;
    }

    static ShowPost Charlotte => new("rush", "charlotte-11-22-26");   // case ignored

    static List<AudioStatus> Listening(string name, int listeners, string url = "") =>
        [new AudioStatus(name, false, listeners, url != "", 1, 100, false, new AudioNow(url, "", "", ""), new TitleArtist("", ""), [])];

    static async Task<List<string>> Draw(StationStore s, string name, int n)
    {
        var got = new List<string>();
        for (int i = 0; i < n; i++) got.Add((await s.Next(name))?.Title ?? "<null>");
        return got;
    }

    static JsonElement Info(object o) => JsonSerializer.SerializeToElement(o, Json.Options);

    [Fact]
    public async Task Shows_are_listed_newest_first_with_track_counts()
    {
        var s = await WithPool();
        var recent = (await s.Shows(null))!;
        Assert.Equal(["Charlotte-11-22-26", "Albany-11-18-96", "Toronto-05-03-81"], recent.Select(e => e.Album));
        Assert.Equal([3, 1, 2], recent.Select(e => e.Tracks));
        Assert.Equal(["2026-11-22", "1996-11-18", "1981-05-03"], recent.Select(e => e.Date));
        Assert.Equal(["Charlotte-11-22-26", "Toronto-05-03-81"], (await s.Shows("rush"))!.Select(e => e.Album));
        Assert.Empty((await s.Shows("nobody"))!);

        await s.Upsert(new PlaylistPost("pool", "", [.. Enumerable.Range(0, 40).Select(i => T($"x{i}", "A", $"S{i:00}"))],
            false, 0, null, false, Hidden: true));
        var many = (await s.Shows(null))!;
        Assert.Equal(StationStore.RecentShows, many.Count);   // 30 newest
        Assert.Equal("S00", many[0].Album);                    // rebuilt when the pool changed
    }

    [Fact]
    public async Task Random_show_picks_any_show_of_the_artist_and_starts_nothing()
    {
        var s = await WithPool();
        var seen = new HashSet<string>();
        for (int i = 0; i < 200; i++) seen.Add((await s.RandomShow(null)).Show!.Album);
        Assert.Equal(3, seen.Count);   // every show turns up
        seen.Clear();
        for (int i = 0; i < 100; i++) seen.Add((await s.RandomShow("RUSH")).Show!.Album);
        Assert.Equal(["Charlotte-11-22-26", "Toronto-05-03-81"], seen.Order());
        Assert.Equal((false, null), await s.RandomShow("nobody"));
        var off = NewStore();
        off.Visitors = new VisitorRules(Pool: "");
        Assert.True((await off.RandomShow(null)).Off);   // no pool: off
        Assert.Equal(["ensure pool False"], audio.Calls);   // looking plays nothing (that one made the pool)
    }

    [Fact]
    public async Task A_show_plays_once_in_order_and_starts_again_when_reopened_after_it_ended()
    {
        var s = await WithPool();
        var r = await s.OpenShow(Charlotte, "1.2.3.4");
        Assert.Equal(201, r.Code);
        var name = r.Name!;
        Assert.Contains($"ensure {name} False", audio.Calls);
        Assert.Equal(["c1", "c2"], await Draw(s, name, 2));

        var again = await s.OpenShow(Charlotte, "5.6.7.8");   // someone else, mid-show: joins
        Assert.Equal((200, name), (again.Code, again.Name));
        Assert.Equal(["c3", "<null>", "<null>"], await Draw(s, name, 3));   // then silence, no loop

        Assert.False(Info((await s.Info(name, Listening(name, 1, "https://x/c3.mp3")))!).GetProperty("show").GetProperty("ended").GetBoolean());
        var ended = Info((await s.Info(name, Listening(name, 1)))!);   // last song over
        Assert.True(ended.GetProperty("show").GetProperty("ended").GetBoolean());
        Assert.Equal("Rush", ended.GetProperty("show").GetProperty("artist").GetString());
        Assert.Equal("", ended.GetProperty("upcoming").GetProperty("title").GetString());   // nothing after the last song

        var top = await s.OpenShow(Charlotte, "1.2.3.4");
        Assert.Equal((200, name), (top.Code, top.Name));
        Assert.Contains("from the top", top.Message);
        Assert.Equal(["c1"], await Draw(s, name, 1));
        Assert.Equal(404, (await s.OpenShow(new("Rush", "Nowhere-01-01-99"), "1.2.3.4")).Code);
    }

    [Fact]
    public async Task Show_plays_and_votes_count_on_the_pool()
    {
        var s = await WithPool();
        var name = (await s.OpenShow(Charlotte, "1.2.3.4")).Name!;
        await s.Next(name);
        await s.Started(name, "https://x/c1.mp3", 2);
        Assert.Contains("\"plays\":1", File.ReadAllText(Path.Combine(dir, "pool.stats.json")));
        Assert.False(File.Exists(Path.Combine(dir, name + ".stats.json")));
        Assert.Equal("Rush", (await s.History(name))![0].Artist);
    }

    [Fact]
    public async Task Listed_only_while_someone_listens_and_swept_when_nobody_does()
    {
        var s = await WithPool(new ShowRules(StartSeconds: 60, IdleSeconds: 30));
        var name = (await s.OpenShow(Charlotte, "1.2.3.4")).Name!;
        string Names(List<object> l) => string.Join(",", l.Select(o => Info(o).GetProperty("name").GetString()));
        Assert.DoesNotContain(name, Names(await s.List(Listening(name, 0))));
        Assert.Contains(name, Names(await s.List(Listening(name, 2))));

        Assert.True(NewStore() is var r && await r.Exists(name));   // kept across a restart, still a show
        Assert.Equal(200, (await r.OpenShow(Charlotte, "1.2.3.4")).Code);

        clock.Add(59);
        Assert.Empty(await s.SweepVisitors(Listening(name, 0)));
        clock.Add(2);
        Assert.Equal([name], await s.SweepVisitors(Listening(name, 0)));   // never tuned in
        Assert.False(await s.Exists(name));

        var back = await s.OpenShow(Charlotte, "1.2.3.4");
        Assert.Equal((201, name), (back.Code, back.Name));   // the same name comes back
        await s.SweepVisitors(Listening(name, 1));
        clock.Add(29);
        Assert.Empty(await s.SweepVisitors(Listening(name, 0)));
        clock.Add(2);
        Assert.Equal([name], await s.SweepVisitors(Listening(name, 0)));   // idle after listening
    }

    [Fact]
    public async Task Caps_apply_to_shows_alone()
    {
        var s = await WithPool(new ShowRules(MaxAlive: 2, PerIpPerHour: 2));
        Assert.Equal(201, (await s.CreateVisitor(new VisitorPost("session-0002", ["Rush"], null, null), "3.3.3.3")).Code);   // doesn't count
        Assert.Equal(201, (await s.OpenShow(Charlotte, "1.1.1.1")).Code);
        Assert.Equal(201, (await s.OpenShow(new("WHO", "Albany-11-18-96"), "1.1.1.1")).Code);
        Assert.Equal(429, (await s.OpenShow(new("Rush", "Toronto-05-03-81"), "2.2.2.2")).Code);   // 2 alive
        await s.Delete((await s.OpenShow(Charlotte, "1.1.1.1")).Name!);
        Assert.Equal(429, (await s.OpenShow(new("Rush", "Toronto-05-03-81"), "1.1.1.1")).Code);   // 2 per IP per hour
        Assert.Equal(201, (await s.OpenShow(new("Rush", "Toronto-05-03-81"), "2.2.2.2")).Code);
        Assert.Equal(201, (await s.CreateVisitor(new VisitorPost("session-0001", ["Rush"], null, null), "2.2.2.2")).Code);   // visitor cap is separate
    }

    [Theory]
    [InlineData("Charlotte-11-22-26", "2026-11-22")]
    [InlineData("London-5-4-75", "1975-05-04")]
    [InlineData("1971 Demos", "1971")]
    [InlineData("Paris-13-40-78", "1978")]   // not a month/day: the year alone
    [InlineData("Rehearsals", null)]
    [InlineData("Berkeley-04-29-76-FULL", "1976-04-29")]          // something after the date
    [InlineData("Akron-03-20-98-Second Show", "1998-03-20")]
    [InlineData("Fillmore East10-22-69", "1969-10-22")]
    [InlineData("MSG-01-18-2003", "2003-01-18")]                   // 4-digit year
    public void Show_dates_come_from_the_name(string album, string? date) => Assert.Equal(date, MixYear.DateFromAlbum(album));

    [Fact]
    public void Show_names_are_stable_and_valid()
    {
        Assert.Equal(NameGen.For("rush\ncharlotte-11-22-26\n0"), NameGen.For("rush\ncharlotte-11-22-26\n0"));
        Assert.NotEqual(NameGen.For("rush\ncharlotte-11-22-26\n0"), NameGen.For("rush\ncharlotte-11-22-26\n1"));
        for (int i = 0; i < 2000; i++) Assert.True(StationStore.ValidName(NameGen.For("x" + i)));
    }

    [Theory]
    [InlineData("""{"artist":"Rush"}""")]
    [InlineData("""{"album":"x"}""")]
    [InlineData("""{"artist":" ","album":"x"}""")]
    [InlineData("""[1]""")]
    [InlineData("""nope""")]
    public void ParseShow_rejects(string body) => Assert.Throws<FormatException>(() => StationStore.ParseShow(body));
}

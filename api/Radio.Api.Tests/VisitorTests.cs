using System.Text.Json;
using Microsoft.Extensions.Logging.Abstractions;

namespace Radio.Api.Tests;

/// <summary>Visitor stations: hidden mixes of the pool, made without a token, swept when nobody listens.</summary>
public sealed class VisitorTests : IDisposable
{
    readonly string dir = Path.Combine(Path.GetTempPath(), "radio-visitor-" + Guid.NewGuid().ToString("N"));
    readonly FakeAudio audio = new();
    readonly ManualClock clock = new();

    StationStore NewStore(VisitorRules? rules = null)
    {
        var s = new StationStore(dir, audio, NullLogger<StationStore>.Instance, clock);
        s.Load();
        s.Visitors = rules ?? new VisitorRules(Pool: "pool");
        return s;
    }

    public void Dispose()
    {
        if (Directory.Exists(dir)) Directory.Delete(dir, true);
    }

    static Track T(string n, string artist, string album = "Show-01-01-75") => new($"https://x/{n}.mp3", n, artist, album);

    async Task<StationStore> WithPool(VisitorRules? rules = null)
    {
        var s = NewStore(rules);
        await s.Upsert(new PlaylistPost("pool", "", [T("r1", "Rush"), T("r2", "Rush", "Show-01-01-91"), T("y1", "Yes"), T("g1", "Genesis")],
            false, 0, null, false, Hidden: true));
        return s;
    }

    static VisitorPost Post(string session = "session-0001", params string[] artists) =>
        new(session, artists.Length > 0 ? [.. artists] : ["rush"], null, null);

    static async Task<List<string>> Draw(StationStore s, string mix, int n)
    {
        var got = new List<string>();
        for (int i = 0; i < n; i++) got.Add((await s.Next(mix))?.Title ?? "<null>");
        return got;
    }

    static List<AudioStatus> Listening(string name, int listeners) =>
        [new AudioStatus(name, false, listeners, true, 1, 100, false, new AudioNow("", "", "", ""), new TitleArtist("", ""), [])];

    [Fact]
    public void Generated_names_are_valid_station_names()
    {
        var r = new Random(1);
        for (int i = 0; i < 2000; i++) Assert.True(StationStore.ValidName(NameGen.Next(r)));
    }

    [Theory]
    [InlineData("""{"artists":["Rush"]}""")]                                  // no session
    [InlineData("""{"session":"session-0001"}""")]                             // no artists
    [InlineData("""{"session":"session-0001","artists":[]}""")]
    [InlineData("""{"session":"session-0001","artists":[1]}""")]
    [InlineData("""{"session":"session-0001","artists":["Rush"],"years":[1990,1980]}""")]
    [InlineData("""{"session":"session-0001","artists":["Rush"],"years":[1,null]}""")]
    public void ParseVisitor_rejects(string body) => Assert.Throws<FormatException>(() => StationStore.ParseVisitor(body));

    [Fact]
    public void ParseVisitor_reads_artists_and_years()
    {
        var p = StationStore.ParseVisitor("""{"session":"session-0001","artists":[" Rush","rush","Yes"],"years":[1970,null]}""");
        Assert.Equal(["Rush", "Yes"], p.Artists);
        Assert.Equal(1970, p.MinYear);
        Assert.Null(p.MaxYear);
    }

    [Fact]
    public async Task Off_without_a_pool()
    {
        var s = NewStore();
        Assert.Null(await s.VisitorArtists());
        Assert.Equal(503, (await s.CreateVisitor(Post(), "1.1.1.1")).Code);
    }

    [Fact]
    public async Task Artists_come_from_the_pool()
    {
        var s = await WithPool();
        Assert.Equal([new ArtistCount("Genesis", 1), new ArtistCount("Rush", 2), new ArtistCount("Yes", 1)], await s.VisitorArtists());
    }

    [Fact]
    public async Task Creates_a_hidden_mix_of_the_chosen_artists_and_years()
    {
        var s = await WithPool();
        var r = await s.CreateVisitor(Post("session-0001", "rush", "YES"), "1.1.1.1");
        Assert.Equal(201, r.Code);
        Assert.True(StationStore.ValidName(r.Name!));
        Assert.DoesNotContain(r.Name!, JsonSerializer.Serialize(await s.List(null), Json.Options));
        Assert.Equal(["r1", "r2", "y1"], (await Draw(s, r.Name!, 30)).Distinct().Order());
        Assert.Contains("\"tracks\":3", JsonSerializer.Serialize(await s.Info(r.Name!, null), Json.Options));

        var old = await s.CreateVisitor(new VisitorPost("session-0002", ["Rush"], null, 1980), "2.2.2.2");
        Assert.Equal(["r1"], (await Draw(s, old.Name!, 5)).Distinct());
    }

    [Fact]
    public async Task Balance_option_reaches_the_mix()
    {
        Assert.Equal(0.5, StationStore.ParseVisitor("""{"session":"session-0001","artists":["Rush"],"balance":0.5}""").Balance);
        Assert.Throws<FormatException>(() => StationStore.ParseVisitor("""{"session":"session-0001","artists":["Rush"],"balance":2}"""));
        var s = await WithPool();
        var name = (await s.CreateVisitor(Post("session-0001", "Rush", "Yes") with { Balance = 1 }, "1.1.1.1")).Name!;
        Assert.Contains("\"balance\":1", JsonSerializer.Serialize(await s.Info(name, null), Json.Options));
        Assert.Equal(["r1", "r2", "y1"], (await Draw(s, name, 20)).Distinct().Order());
    }

    [Fact]
    public async Task Listed_only_while_someone_listens()
    {
        var s = await WithPool();
        var name = (await s.CreateVisitor(Post(), "1.1.1.1")).Name!;
        Assert.DoesNotContain(name, JsonSerializer.Serialize(await s.List(Listening(name, 0)), Json.Options));
        var listed = JsonSerializer.Serialize(await s.List(Listening(name, 1)), Json.Options);
        Assert.Contains($"\"name\":\"{name}\"", listed);
        Assert.Contains("\"visitor\":true", listed);
        Assert.DoesNotContain("\"name\":\"pool\"", listed);   // other hidden stations stay off
    }

    [Fact]
    public async Task Unknown_artist_is_refused()
    {
        var s = await WithPool();
        var r = await s.CreateVisitor(Post("session-0001", "Rush", "Nickelback"), "1.1.1.1");
        Assert.Equal(400, r.Code);
        Assert.Contains("Nickelback", r.Message);
    }

    [Fact]
    public async Task Same_session_updates_its_station_in_place()
    {
        var s = await WithPool(new VisitorRules(Pool: "pool", PerIpPerHour: 1));
        var first = await s.CreateVisitor(Post("session-0001", "Rush"), "1.1.1.1");
        Assert.Equal(429, (await s.CreateVisitor(Post("session-0001", "Yes"), "1.1.1.1")).Code);   // < 10 s apart
        clock.Add(10);
        var again = await s.CreateVisitor(Post("session-0001", "Yes"), "1.1.1.1");   // IP limit doesn't apply
        Assert.Equal(200, again.Code);
        Assert.Equal(first.Name, again.Name);
        Assert.Contains($"flush {first.Name} False", audio.Calls);
        Assert.Equal(["y1"], (await Draw(s, first.Name!, 5)).Distinct());
        var mine = JsonSerializer.Serialize(await s.MyVisitor("session-0001"), Json.Options);
        Assert.Contains("\"artists\":[\"Yes\"]", mine);
        Assert.Null(await s.MyVisitor("session-9999"));
        clock.Add(590);   // 600 s after creation: the update didn't restart the start window
        Assert.Equal([first.Name!], await s.SweepVisitors([]));
    }

    [Fact]
    public async Task Total_cap()
    {
        var s = await WithPool(new VisitorRules(Pool: "pool", MaxAlive: 2));
        Assert.Equal(201, (await s.CreateVisitor(Post("session-0001"), "1.1.1.1")).Code);
        Assert.Equal(201, (await s.CreateVisitor(Post("session-0002"), "2.2.2.2")).Code);
        Assert.Equal(429, (await s.CreateVisitor(Post("session-0003"), "3.3.3.3")).Code);
    }

    [Fact]
    public async Task Per_ip_cap_resets_after_an_hour()
    {
        var s = await WithPool(new VisitorRules(Pool: "pool", PerIpPerHour: 2));
        Assert.Equal(201, (await s.CreateVisitor(Post("session-0001"), "1.1.1.1")).Code);
        Assert.Equal(201, (await s.CreateVisitor(Post("session-0002"), "1.1.1.1")).Code);
        Assert.Equal(429, (await s.CreateVisitor(Post("session-0003"), "1.1.1.1")).Code);
        Assert.Equal(201, (await s.CreateVisitor(Post("session-0004"), "9.9.9.9")).Code);
        clock.Add(3600);
        Assert.Equal(201, (await s.CreateVisitor(Post("session-0005"), "1.1.1.1")).Code);
    }

    [Fact]
    public async Task Never_tuned_in_is_deleted_after_the_start_window()
    {
        var s = await WithPool();
        var name = (await s.CreateVisitor(Post(), "1.1.1.1")).Name!;
        clock.Add(599);
        Assert.Empty(await s.SweepVisitors([]));
        clock.Add(1);
        Assert.Equal([name], await s.SweepVisitors([]));
        Assert.False(await s.Exists(name));
        Assert.Contains($"delete {name}", audio.Calls);
        Assert.True(await s.Exists("pool"));
    }

    [Fact]
    public async Task Deleted_after_last_listener_leaves_plus_idle_window()
    {
        var s = await WithPool();
        var name = (await s.CreateVisitor(Post(), "1.1.1.1")).Name!;
        clock.Add(500);
        Assert.Empty(await s.SweepVisitors(Listening(name, 1)));
        clock.Add(1000);   // still listening, long past the start window
        Assert.Empty(await s.SweepVisitors(Listening(name, 2)));
        clock.Add(299);
        Assert.Empty(await s.SweepVisitors(Listening(name, 0)));
        clock.Add(1);
        Assert.Equal([name], await s.SweepVisitors(Listening(name, 0)));
    }

    [Fact]
    public async Task Engine_down_deletes_nothing()
    {
        var s = await WithPool();
        await s.CreateVisitor(Post(), "1.1.1.1");
        clock.Add(100000);
        Assert.Empty(await s.SweepVisitors(null));
    }

    [Fact]
    public async Task Survives_restart_and_gets_a_fresh_idle_window()
    {
        var s = await WithPool();
        var name = (await s.CreateVisitor(Post(), "1.1.1.1")).Name!;
        clock.Add(10000);

        var s2 = NewStore();
        Assert.Equal(name, (await s2.MyVisitor("session-0001")) is { } v ? JsonDocument.Parse(JsonSerializer.Serialize(v, Json.Options)).RootElement.GetProperty("name").GetString() : null);   // session remembered
        Assert.Empty(await s2.SweepVisitors([]));
        clock.Add(300);
        Assert.Equal([name], await s2.SweepVisitors([]));
    }

    [Fact]
    public async Task Owner_stations_are_never_swept()
    {
        var s = await WithPool();
        await s.Upsert(new PlaylistPost("mine", "", [T("m1", "Me")], false, 0, null, false, Hidden: true));
        clock.Add(100000);
        Assert.Empty(await s.SweepVisitors([]));
    }

    [Fact]
    public async Task Count_follows_pool_changes()
    {
        var s = await WithPool();
        var name = (await s.CreateVisitor(Post("session-0001", "Yes"), "1.1.1.1")).Name!;
        Assert.Contains("\"tracks\":1", JsonSerializer.Serialize(await s.Info(name, null), Json.Options));
        await s.Append("pool", [T("y2", "Yes")]);
        Assert.Contains("\"tracks\":2", JsonSerializer.Serialize(await s.Info(name, null), Json.Options));
    }
}

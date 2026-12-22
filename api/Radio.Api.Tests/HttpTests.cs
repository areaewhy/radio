using System.Net;
using System.Net.Http.Json;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.DependencyInjection;

namespace Radio.Api.Tests;

public sealed class HttpTests : IDisposable
{
    const string Token = "test-token";
    readonly string dir = Path.Combine(Path.GetTempPath(), "radio-http-" + Guid.NewGuid().ToString("N"));
    readonly FakeAudio audio = new();
    readonly List<WebApplicationFactory<Program>> factories = [];

    HttpClient Client(string localPostOnly = "false", int internalPort = 0, string engineLoopback = "false", IPAddress? remoteIp = null)
    {
        var f = new WebApplicationFactory<Program>().WithWebHostBuilder(b =>
        {
            b.UseSetting("DATA_DIR", dir);
            b.UseSetting("PLAYLIST_TOKEN_MD5", Convert.ToHexStringLower(MD5.HashData(Encoding.UTF8.GetBytes(Token))));
            b.UseSetting("LOCAL_POST_ONLY", localPostOnly);
            // TestServer connections report local port 0.
            b.UseSetting("INTERNAL_PORT", internalPort.ToString());
            b.UseSetting("ENGINE_LOOPBACK", engineLoopback);
            b.UseSetting("VISITOR_POOL", "pool");
            b.UseSetting("VISITOR_PER_IP_HOUR", "1");
            b.ConfigureTestServices(s =>
            {
                s.AddSingleton<IAudio>(audio);
                if (remoteIp is not null) s.AddSingleton<IStartupFilter>(new RemoteIp(remoteIp));
            });
        });
        factories.Add(f);
        return f.CreateClient();
    }

    public void Dispose()
    {
        foreach (var f in factories) f.Dispose();
        if (Directory.Exists(dir)) Directory.Delete(dir, true);
    }

    static HttpRequestMessage PostPlaylist(string body, string? token = Token)
    {
        var r = new HttpRequestMessage(HttpMethod.Post, "/playlist") { Content = new StringContent(body, Encoding.UTF8, "application/json") };
        if (token is not null) r.Headers.Authorization = new("Bearer", token);
        return r;
    }

    const string Rock = """{"name":"rock","tracks":[{"url":"https://x/a.mp3","title":"A","artist":"Band"}]}""";

    static HttpRequestMessage PostVisitor(string session, string cfIp) =>
        new(HttpMethod.Post, "/visitor")
        {
            Content = new StringContent($$"""{"session":"{{session}}","artists":["Band"]}""", Encoding.UTF8, "application/json"),
            Headers = { { "cf-connecting-ip", cfIp } },
        };

    [Fact]
    public async Task Visitor_station_needs_no_token_and_is_limited_per_client_ip()
    {
        var c = Client();
        Assert.Equal(HttpStatusCode.ServiceUnavailable, (await c.GetAsync("/visitor/artists")).StatusCode);
        Assert.Equal(HttpStatusCode.Created, (await c.SendAsync(PostPlaylist("""{"name":"pool","hidden":true,"tracks":[{"url":"https://x/a.mp3","title":"A","artist":"Band"}]}"""))).StatusCode);
        Assert.Contains("\"name\":\"Band\"", await c.GetStringAsync("/visitor/artists"));

        var r = await c.SendAsync(PostVisitor("session-0001", "203.0.113.1"));
        Assert.Equal(HttpStatusCode.Created, r.StatusCode);
        var name = JsonDocument.Parse(await r.Content.ReadAsStringAsync()).RootElement.GetProperty("name").GetString()!;
        Assert.Equal(HttpStatusCode.OK, (await c.GetAsync("/nowplaying/" + name)).StatusCode);
        Assert.Equal(HttpStatusCode.TooManyRequests, (await c.SendAsync(PostVisitor("session-0002", "203.0.113.1"))).StatusCode);
        Assert.Equal(HttpStatusCode.Created, (await c.SendAsync(PostVisitor("session-0003", "203.0.113.2"))).StatusCode);
        Assert.Equal(HttpStatusCode.BadRequest, (await c.PostAsync("/visitor", new StringContent("{}", Encoding.UTF8, "application/json"))).StatusCode);
        Assert.Contains("<div id=\"app\">", await c.GetStringAsync("/make"));
    }

    [Fact]
    public async Task Playlist_changes_need_the_token()
    {
        var c = Client();
        Assert.Equal(HttpStatusCode.Unauthorized, (await c.SendAsync(PostPlaylist(Rock, token: null))).StatusCode);
        Assert.Equal(HttpStatusCode.Unauthorized, (await c.SendAsync(PostPlaylist(Rock, token: "wrong"))).StatusCode);
        var ok = await c.SendAsync(PostPlaylist(Rock));
        Assert.Equal(HttpStatusCode.Created, ok.StatusCode);
        Assert.StartsWith("rock: created, 1 tracks, #", (await ok.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("message").GetString());
    }

    [Fact]
    public async Task Append_and_shuffle_need_the_token()
    {
        var c = Client();
        await c.SendAsync(PostPlaylist(Rock));
        HttpRequestMessage Req(string path, string body, string? token = Token)
        {
            var r = new HttpRequestMessage(HttpMethod.Post, path) { Content = new StringContent(body, Encoding.UTF8, "application/json") };
            if (token is not null) r.Headers.Authorization = new("Bearer", token);
            return r;
        }
        const string More = """[{"url":"https://x/b.mp3","title":"B"}]""";

        Assert.Equal(HttpStatusCode.Unauthorized, (await c.SendAsync(Req("/playlist/rock/append", More, token: null))).StatusCode);
        Assert.Equal(HttpStatusCode.Unauthorized, (await c.SendAsync(Req("/playlist/rock/shuffle", "", token: "wrong"))).StatusCode);
        Assert.Equal(HttpStatusCode.OK, (await c.SendAsync(Req("/playlist/rock/append", More))).StatusCode);
        Assert.Equal(HttpStatusCode.OK, (await c.SendAsync(Req("/playlist/rock/append", $$"""{"tracks":{{More}}}"""))).StatusCode);
        Assert.Equal(HttpStatusCode.BadRequest, (await c.SendAsync(Req("/playlist/rock/append", "nope"))).StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, (await c.SendAsync(Req("/playlist/jazz/append", More))).StatusCode);
        Assert.Equal(HttpStatusCode.OK, (await c.SendAsync(Req("/playlist/rock/shuffle", ""))).StatusCode);
        Assert.Equal(3, (await c.GetFromJsonAsync<JsonElement>("/nowplaying/rock")).GetProperty("tracks").GetInt32());
    }

    [Fact]
    public async Task Sync_needs_the_token_and_the_engine_gets_the_cue()
    {
        var c = Client(internalPort: 0);   // one app: sync state is in memory
        await c.SendAsync(PostPlaylist("""{"name":"live1","live":true,"start":0,"tracks":[{"url":"https://x/a.mp3","title":"A"}]}"""));
        HttpRequestMessage Sync(string? token = Token)
        {
            var r = new HttpRequestMessage(HttpMethod.Post, "/playlist/live1/sync")
            { Content = new StringContent("""{"start":0,"position":42,"playing":true}""", Encoding.UTF8, "application/json") };
            if (token is not null) r.Headers.Authorization = new("Bearer", token);
            return r;
        }

        Assert.Equal(HttpStatusCode.Unauthorized, (await c.SendAsync(Sync(token: null))).StatusCode);
        Assert.Equal(HttpStatusCode.OK, (await c.SendAsync(Sync())).StatusCode);

        var next = await c.GetFromJsonAsync<JsonElement>("/internal/next/live1");
        Assert.StartsWith("42.", next.GetProperty("cue_in").GetString());
    }

    [Fact]
    public async Task Local_post_only_refuses_requests_through_cloudflare()
    {
        var c = Client(localPostOnly: "true");
        var r = PostPlaylist(Rock);
        r.Headers.Add("cf-ray", "abc");
        Assert.Equal(HttpStatusCode.Forbidden, (await c.SendAsync(r)).StatusCode);
        Assert.Equal(HttpStatusCode.Created, (await c.SendAsync(PostPlaylist(Rock))).StatusCode);
    }

    [Fact]
    public async Task Stations_and_nowplaying_keep_the_page_contract()
    {
        var c = Client();
        await c.SendAsync(PostPlaylist(Rock));
        audio.Playing("rock", "https://x/a.mp3", listeners: 2);

        var list = await c.GetFromJsonAsync<JsonElement>("/stations");
        var s = list[0];
        string[] keys = ["name", "color", "tracks", "listeners", "title", "artist", "album", "hidden",
            "elapsed", "duration", "broadcast", "on_air", "track", "can_skip", "downs", "ups", "needed",
            "plays", "skips", "previous", "upcoming"];
        Assert.Equal(keys.Order(), s.EnumerateObject().Select(p => p.Name).Order());
        Assert.Equal(2, s.GetProperty("listeners").GetInt32());
        Assert.Equal(StationStoreTrackId("https://x/a.mp3"), s.GetProperty("track").GetString());

        Assert.Equal(HttpStatusCode.OK, (await c.GetAsync("/nowplaying/rock")).StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, (await c.GetAsync("/nowplaying/nope")).StatusCode);
        Assert.Equal(JsonValueKind.Array, (await c.GetFromJsonAsync<JsonElement>("/history/rock")).ValueKind);
        Assert.Equal(HttpStatusCode.NotFound, (await c.GetAsync("/history/nope")).StatusCode);
    }

    [Fact]
    public async Task Stations_still_answer_when_the_audio_engine_is_down()
    {
        var c = Client();
        await c.SendAsync(PostPlaylist(Rock));
        audio.Statuses = null;

        var s = (await c.GetFromJsonAsync<JsonElement>("/stations"))[0];

        Assert.Equal(0, s.GetProperty("listeners").GetInt32());
        Assert.Equal(-1, s.GetProperty("elapsed").GetDouble());
    }

    [Fact]
    public async Task Pages_are_served()
    {
        var c = Client();
        foreach (var path in new[] { "/", "/listen/rock", "/broadcast/mic" })
        {
            var r = await c.GetAsync(path);
            Assert.Equal(HttpStatusCode.OK, r.StatusCode);
            Assert.Contains("<html", await r.Content.ReadAsStringAsync(), StringComparison.OrdinalIgnoreCase);
        }
        // Module scripts only run when served with a JavaScript content type.
        foreach (var path in new[] { "/js/app.js", "/js/engine.js", "/js/viz.js", "/js/vendor/preact.mjs", "/js/vendor/preact-hooks.mjs", "/js/vendor/htm.mjs" })
        {
            var r = await c.GetAsync(path);
            Assert.Equal(HttpStatusCode.OK, r.StatusCode);
            Assert.Equal("text/javascript", r.Content.Headers.ContentType?.MediaType);
        }
    }

    [Fact]
    public async Task Engine_callbacks_only_answer_on_the_internal_port()
    {
        var pub = Client(internalPort: 8081);   // request arrives on port 0, not 8081
        await pub.SendAsync(PostPlaylist(Rock));
        Assert.Equal(HttpStatusCode.NotFound, (await pub.GetAsync("/internal/next/rock")).StatusCode);

        var engine = Client(internalPort: 0);
        var t = await engine.GetFromJsonAsync<JsonElement>("/internal/next/rock");
        Assert.Equal("https://x/a.mp3", t.GetProperty("url").GetString());
        Assert.Equal(HttpStatusCode.NoContent, (await engine.GetAsync("/internal/next/nope")).StatusCode);
    }

    // IIS: one site port, so ENGINE_LOOPBACK lets the engine on this machine in.
    [Theory]
    [InlineData("true", "127.0.0.1", null, HttpStatusCode.OK)]
    [InlineData("true", "::1", null, HttpStatusCode.OK)]
    [InlineData("true", "::ffff:127.0.0.1", null, HttpStatusCode.OK)]
    [InlineData("true", "127.0.0.1", "cf-ray", HttpStatusCode.NotFound)]           // cloudflared on the box
    [InlineData("true", "127.0.0.1", "cf-connecting-ip", HttpStatusCode.NotFound)]
    [InlineData("true", "192.168.1.20", null, HttpStatusCode.NotFound)]            // LAN
    [InlineData("false", "127.0.0.1", null, HttpStatusCode.NotFound)]              // off by default
    public async Task Engine_loopback_lets_only_local_non_cloudflare_callers_in(string on, string ip, string? header, HttpStatusCode want)
    {
        var c = Client(internalPort: 8081, engineLoopback: on, remoteIp: IPAddress.Parse(ip));
        await c.SendAsync(PostPlaylist(Rock));
        var req = new HttpRequestMessage(HttpMethod.Get, "/internal/next/rock");
        if (header is not null) req.Headers.Add(header, "x");
        Assert.Equal(want, (await c.SendAsync(req)).StatusCode);
    }

    sealed class RemoteIp(IPAddress ip) : IStartupFilter
    {
        public Action<IApplicationBuilder> Configure(Action<IApplicationBuilder> next) => app =>
        {
            app.Use((ctx, n) => { ctx.Connection.RemoteIpAddress = ip; return n(); });
            next(app);
        };
    }

    [Fact]
    public async Task Delete_needs_the_token_and_removes_the_station()
    {
        var c = Client();
        await c.SendAsync(PostPlaylist(Rock));
        Assert.Equal(HttpStatusCode.Unauthorized, (await c.DeleteAsync("/playlist/rock")).StatusCode);

        var del = new HttpRequestMessage(HttpMethod.Delete, "/playlist/rock");
        del.Headers.Authorization = new("Bearer", Token);
        Assert.Equal(HttpStatusCode.OK, (await c.SendAsync(del)).StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, (await c.GetAsync("/nowplaying/rock")).StatusCode);
    }

    static string StationStoreTrackId(string url) => StationStore.TrackId(url);
}

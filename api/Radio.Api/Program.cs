// Radio API: pages, station lists, votes, stats and playlist changes. The audio engine
// (Liquidsoap) streams; the proxy (Caddy) sends /stream/* and /live/* to it and
// everything else here. Docs: https://learn.microsoft.com/aspnet/core/fundamentals/minimal-apis
using System.Security.Cryptography;
using System.Text;
using Radio.Api;

var builder = WebApplication.CreateBuilder(args);
builder.WebHost.UseUrls(
    $"http://*:{builder.Configuration.GetValue("PUBLIC_PORT", 8080)}",
    $"http://*:{builder.Configuration.GetValue("INTERNAL_PORT", 8081)}");
builder.Services.AddSingleton<StatusCache>();
builder.Services.AddHttpClient<IAudio, AudioClient>((sp, c) =>
{
    c.BaseAddress = new Uri(sp.GetRequiredService<IConfiguration>()["AUDIO_URL"] ?? "http://audio:8001");
    c.Timeout = TimeSpan.FromSeconds(3);
});
builder.Services.AddSingleton(sp =>
{
    var dir = sp.GetRequiredService<IConfiguration>()["DATA_DIR"] ?? "/data/stations";
    var s = new StationStore(dir, sp.GetRequiredService<IAudio>(), sp.GetRequiredService<ILogger<StationStore>>());
    s.Load();
    var c = sp.GetRequiredService<IConfiguration>();
    var d = new VisitorRules();
    s.Visitors = new VisitorRules(c["VISITOR_POOL"] ?? d.Pool, c.GetValue("VISITOR_MAX", d.MaxAlive),
        c.GetValue("VISITOR_PER_IP_HOUR", d.PerIpPerHour), d.MaxArtists,
        c.GetValue("VISITOR_START_SECONDS", d.StartSeconds), c.GetValue("VISITOR_IDLE_SECONDS", d.IdleSeconds));
    var sd = new ShowRules();
    s.ShowLimits = new ShowRules(c.GetValue("SHOW_MAX", sd.MaxAlive), c.GetValue("SHOW_PER_IP_HOUR", sd.PerIpPerHour),
        sd.StartSeconds, sd.IdleSeconds);
    return s;
});
builder.Services.AddHostedService<Reconciler>();

var app = builder.Build();
var cfg = app.Configuration;
// Engine callbacks only. Never routed by the proxy, and checked per request below.
int internalPort = cfg.GetValue("INTERNAL_PORT", 8081);
// MD5 of the POST token (README > Token). Empty = changes disabled.
string tokenMd5 = (cfg["PLAYLIST_TOKEN_MD5"] ?? "").Trim().ToLowerInvariant();
// true: refuse changes that came through Cloudflare; only callers on the box / LAN.
bool localPostOnly = cfg["LOCAL_POST_ONLY"] == "true";
// IIS (one site port, no INTERNAL_PORT): "true" also lets the engine reach /internal from
// this machine (127.0.0.1 / ::1), unless the request came through Cloudflare.
bool engineLoopback = cfg["ENGINE_LOOPBACK"] == "true";
var www = Path.Combine(app.Environment.ContentRootPath, "wwwroot");

IResult Json(object body, int code = 200) => Results.Json(body, Radio.Api.Json.Options, statusCode: code);
IResult Message(int code, string msg) => Json(new { message = msg }, code);

// Cloudflare adds these to every request it forwards (tunnel or proxy), and an
// outside caller cannot remove them: their presence means "came from the internet".
static bool ViaCloudflare(HttpRequest req) =>
    req.Headers.ContainsKey("cf-connecting-ip") || req.Headers.ContainsKey("cf-ray");

// Engine callbacks: the internal port, or (ENGINE_LOOPBACK) a caller on this machine. A
// cloudflared on the same box also connects from loopback, hence the Cloudflare check.
bool FromEngine(HttpContext ctx)
{
    if (ctx.Connection.LocalPort == internalPort) return true;
    if (!engineLoopback || ctx.Connection.RemoteIpAddress is not { } ip) return false;
    if (ip.IsIPv4MappedToIPv6) ip = ip.MapToIPv4();
    return System.Net.IPAddress.IsLoopback(ip) && !ViaCloudflare(ctx.Request);
}

// Token check shared by POST and DELETE /playlist. null = go ahead.
IResult? Refused(HttpRequest req)
{
    var auth = req.Headers.Authorization.ToString();
    var given = auth.StartsWith("Bearer ", StringComparison.Ordinal) ? auth["Bearer ".Length..].Trim() : "";
    if (localPostOnly && ViaCloudflare(req)) return Message(403, "updates are only accepted from the local network");
    if (tokenMd5 == "") return Message(403, "updates disabled (no token configured)");
    var md5 = given == "" ? "" : Convert.ToHexStringLower(MD5.HashData(Encoding.UTF8.GetBytes(given)));
    if (md5 == "" || !CryptographicOperations.FixedTimeEquals(Encoding.ASCII.GetBytes(md5), Encoding.ASCII.GetBytes(tokenMd5)))
        return Message(401, "bad token");
    return null;
}

app.Use(async (ctx, next) =>
{
    ctx.Response.Headers.CacheControl = "no-store";
    await next();
});

// ---- pages ---------------------------------------------------------------------
IResult Page(string file) => Results.File(Path.Combine(www, file), "text/html; charset=utf-8");
// One page for the list and the player (a client-side app), so playback continues while
// you browse; /js/* is served from wwwroot.
app.UseStaticFiles();
app.MapGet("/", () => Page("app.html"));
app.MapGet("/listen/{name}", (string name) => Page("app.html"));
app.MapGet("/make", () => Page("app.html"));
app.MapGet("/shows", () => Page("app.html"));
app.MapGet("/show/{artist}/{album}", (string artist, string album) => Page("app.html"));
// Sender page for a broadcast station; the token is entered in the page, not here.
app.MapGet("/broadcast/{name}", (string name) => Page("broadcast.html"));

// ---- public API ------------------------------------------------------------------
app.MapGet("/stations", async (StationStore store, IAudio audio) =>
    Json(await store.List(await audio.Status())));

app.MapGet("/nowplaying/{name}", async (string name, StationStore store, IAudio audio) =>
    await store.Info(name, await audio.Status()) is { } info ? Json(info) : Message(404, "no such station"));

// GET /history/<name>: the last 100 songs the station started, newest first:
// [{"at", "title", "artist", "album", "listeners"}]. Not shown on the page.
app.MapGet("/history/{name}", async (string name, StationStore store) =>
    await store.History(name) is { } h ? Json(h) : Message(404, "no such station"));

// POST /vote/<name>  {"session": "<random id per browser session>", "track": "<info.track>",
//                     "vote": "up" | "down"}. One vote per session per song; no token, by design.
app.MapPost("/vote/{name}", async (string name, HttpRequest req, StationStore store, IAudio audio) =>
{
    if (!await store.Exists(name)) return Message(404, "no such station");
    var body = await new StreamReader(req.Body).ReadToEndAsync();
    var status = (await audio.Status())?.FirstOrDefault(a => a.Name == name);
    var r = await store.Vote(name, body, status);
    return r is null ? Message(404, "no such station") : Json(r.Body, r.Code);
});

// Recordings this station now always passes over (3+ plays, skipped on most).
app.MapGet("/autoskipped/{name}", async (string name, StationStore store) =>
    await store.AutoSkipped(name) is { } l ? Json(l) : Message(404, "no such station"));

// ---- shows (no token; Shows.cs) ---------------------------------------------------------
// GET /shows/recent: the 30 newest shows in the pool [{artist, album, tracks}].
// GET /shows/list?artist=<name>: that artist's shows, newest first.
app.MapGet("/shows/recent", async (StationStore store) =>
    await store.Shows(null) is { } l ? Json(l) : Message(503, "shows are off"));
app.MapGet("/shows/list", async (string? artist, StationStore store) =>
    artist is not { Length: > 0 } ? Message(400, "artist is required")
    : await store.Shows(artist) is { } l ? Json(l) : Message(503, "shows are off"));

// GET /shows/random[?artist=<name>]: one show picked at random {artist, album, tracks}; nothing plays.
app.MapGet("/shows/random", async (string? artist, StationStore store) =>
    await store.RandomShow(artist is { Length: > 0 } ? artist : null) switch
    {
        (true, _) => Message(503, "shows are off"),
        (_, { } e) => Json(e),
        _ => Message(404, "no shows for " + artist),
    });

// POST /show  {"artist", "album"} -> {name}: the show's station, shared and in sync; 201 made,
// 200 joined (or, if it had ended, started again from the top). Deleted when nobody listens.
app.MapPost("/show", async (HttpContext ctx, StationStore store) =>
{
    var buf = new char[4 * 1024];
    var len = await new StreamReader(ctx.Request.Body).ReadBlockAsync(buf);
    if (len == buf.Length) return Message(413, "request too large");
    ShowPost p;
    try { p = StationStore.ParseShow(new string(buf, 0, len)); }
    catch (FormatException e) { return Message(400, e.Message); }
    var r = await store.OpenShow(p, ClientIp(ctx));
    return Json(new { message = r.Message, name = r.Name }, r.Code);
});

// ---- visitor stations (no token; Visitors.cs) ----------------------------------------
// The caller's address: Cloudflare's header when it came through Cloudflare (the connection is
// then cloudflared or the proxy), else the connection's.
static string ClientIp(HttpContext ctx) =>
    ctx.Request.Headers["cf-connecting-ip"].FirstOrDefault() is { Length: > 0 } cf ? cf
    : ctx.Connection.RemoteIpAddress?.ToString() ?? "";

// GET /visitor/artists: [{name, tracks}] a visitor can pick from; 503 = visitor stations are off.
app.MapGet("/visitor/artists", async (StationStore store) =>
    await store.VisitorArtists() is { } l ? Json(l) : Message(503, "visitor stations are off"));

// GET /visitor/mine?session=<id>: this session's station and its choices, 404 if none.
app.MapGet("/visitor/mine", async (string? session, StationStore store) =>
    session is { Length: > 0 } && await store.MyVisitor(session) is { } v ? Json(v) : Message(404, "no station"));

// POST /visitor  {"session", "artists": [...], "years"?: [min|null, max|null], "balance"?: 0..1}
// -> 201 {name, message}: a hidden mix, deleted when nobody listens; 200 {name}: this session's
// station was updated in place (same name and link).
app.MapPost("/visitor", async (HttpContext ctx, StationStore store) =>
{
    var buf = new char[16 * 1024];
    var len = await new StreamReader(ctx.Request.Body).ReadBlockAsync(buf);
    if (len == buf.Length) return Message(413, "request too large");
    VisitorPost p;
    try { p = StationStore.ParseVisitor(new string(buf, 0, len)); }
    catch (FormatException e) { return Message(400, e.Message); }
    var r = await store.CreateVisitor(p, ClientIp(ctx));
    return Json(new { message = r.Message, name = r.Name }, r.Code);
});

// POST /playlist  Authorization: Bearer <token>
// {"name": "acdc", "color"?: "#8AFB17", "tracks": [...]}; a bare array = station "main".
// Live (jellytune): "live": true, "start": <index of the song playing now>, "fallback"?: [...].
// Broadcast: {"name": ..., "broadcast": true}, no tracks; then stream to /live/<name>.
// Mix: {"name": ..., "mix": {"stations"?, "years"?: [min|null, max|null], "artist"?, "album"?, "title"?}}, no tracks.
app.MapPost("/playlist", async (HttpRequest req, StationStore store) =>
{
    if (Refused(req) is { } no) return no;
    PlaylistPost p;
    try { p = StationStore.ParsePost(await new StreamReader(req.Body).ReadToEndAsync()); }
    catch (FormatException e) { return Message(400, "bad playlist: " + e.Message); }
    var r = await store.Upsert(p);
    return Message(r.Code, r.Message);
});

// POST /playlist/<name>/append  [...tracks] or {"tracks": [...]}: adds to the end, nothing restarts.
app.MapPost("/playlist/{name}/append", async (string name, HttpRequest req, StationStore store) =>
{
    if (Refused(req) is { } no) return no;
    List<Track> tracks;
    try { tracks = StationStore.ParseAppend(await new StreamReader(req.Body).ReadToEndAsync()); }
    catch (FormatException e) { return Message(400, "bad tracks: " + e.Message); }
    return await store.Append(name, tracks) is { } r ? Message(r.Code, r.Message) : Message(404, $"no station {name}");
});

// POST /playlist/<name>/shuffle (no body): new order from the top after the current song.
app.MapPost("/playlist/{name}/shuffle", async (string name, HttpRequest req, StationStore store) =>
{
    if (Refused(req) is { } no) return no;
    return await store.Shuffle(name) is { } r ? Message(r.Code, r.Message) : Message(404, $"no station {name}");
});

// POST /playlist/<name>/sync  {"start": i, "position": seconds, "playing": bool, "url"?}: a live
// station's client (jellytune) says where it is, ~every 10 s. The station joins, follows and
// pauses with it; 409 = its queue differs, send the playlist.
app.MapPost("/playlist/{name}/sync", async (string name, HttpRequest req, StationStore store) =>
{
    if (Refused(req) is { } no) return no;
    SyncPost p;
    try { p = StationStore.ParseSync(await new StreamReader(req.Body).ReadToEndAsync()); }
    catch (FormatException e) { return Message(400, "bad sync: " + e.Message); }
    return await store.Sync(name, p) is { } r ? Message(r.Code, r.Message) : Message(404, $"no station {name}");
});

// POST /playlist/<to>/stats-from/<from>[?again=1]: add from's plays/skips/ups to the same recordings
// on to (moving a station into a mix of a pool keeps its history). Once per pair unless again=1.
app.MapPost("/playlist/{to}/stats-from/{from}", async (string to, string from, HttpRequest req, StationStore store) =>
{
    if (Refused(req) is { } no) return no;
    var r = await store.MergeStats(to, from, req.Query["again"] == "1");
    return r is null ? Message(404, $"no station {to} or {from}") : Message(r.Code, r.Message);
});

// POST /playlist/<to>/tracks-from/<from>: to's tracks become from's in one step, then from is
// deleted. Upload a big list in chunks to a hidden staging station, then swap it in whole.
app.MapPost("/playlist/{to}/tracks-from/{from}", async (string to, string from, HttpRequest req, StationStore store) =>
{
    if (Refused(req) is { } no) return no;
    var r = await store.TracksFrom(to, from);
    return r is null ? Message(404, $"no station {to} or {from}") : Message(r.Code, r.Message);
});

// DELETE /playlist/<name>: stops the station and removes its files.
app.MapDelete("/playlist/{name}", async (string name, HttpRequest req, StationStore store) =>
{
    if (Refused(req) is { } no) return no;
    return await store.Delete(name) ? Message(200, $"{name}: deleted") : Message(404, $"no station {name}");
});

// ---- engine callbacks (internal port, or loopback under IIS) -------------------------
var engine = app.MapGroup("/internal").AddEndpointFilter(async (ctx, next) =>
    FromEngine(ctx.HttpContext) ? await next(ctx) : Results.NotFound());

engine.MapGet("/next/{name}", async (string name, StationStore store) =>
    await store.Next(name) is { } t ? Json(t) : Results.NoContent());

engine.MapPost("/started/{name}", async (string name, HttpRequest req, StationStore store) =>
{
    var s = await req.ReadFromJsonAsync<Started>(Radio.Api.Json.Options);
    if (s is null) return Results.BadRequest();
    await store.Started(name, s.Url, s.Listeners);
    return Results.NoContent();
});

app.Run();

record Started(string Url, int Listeners);

public partial class Program;

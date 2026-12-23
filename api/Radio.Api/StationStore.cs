using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Text.RegularExpressions;

namespace Radio.Api;

/// <summary>Talks to the audio engine. Failures are logged and swallowed: the reconcile
/// loop repairs any station the engine missed.</summary>
public interface IAudio
{
    /// <summary>null = engine unreachable.</summary>
    Task<List<AudioStatus>?> Status();
    Task Ensure(string name, bool broadcast);
    Task Delete(string name);
    Task Flush(string name, bool skip);
    Task Skip(string name);
}

public sealed class Station
{
    public required string Name { get; init; }
    public string Color { get; set; } = "";
    public List<Track> Tracks { get; set; } = [];
    public bool Live { get; init; }
    public List<Track> Fallback { get; set; } = [];
    public bool Broadcast { get; init; }
    /// <summary>Off the public list and out of mixes that don't name it (POST "hidden": true).</summary>
    public bool Hidden { get; set; }
    /// <summary>Set = made by a visitor (POST /visitor): deleted when nobody listens (Visitors.cs).</summary>
    public VisitorInfo? Visitor { get; set; }
    /// <summary>Set = a show station (POST /show): one show's tracks in order, played once.</summary>
    public ShowInfo? Show { get; set; }
    /// <summary>Read-ahead cursor: the next track to hand to the engine (saved in .pos).</summary>
    public int Pos { get; set; }
    /// <summary>Index of the track that last actually started playing, -1 = unknown (saved in
    /// .playing). The engine downloads a few tracks ahead, so Pos runs ahead of it.</summary>
    public int Playing { get; set; } = -1;
    public int FPos { get; set; }
    public Dictionary<string, Stat> Stats { get; } = [];
    // Votes on the song now playing; keyed by its URL so a lost "started" event
    // can never carry votes over to the next song.
    public string VoteUrl { get; set; } = "";
    public HashSet<string> Downs { get; } = [];
    public HashSet<string> Ups { get; } = [];
    public bool Counted { get; set; }
    /// <summary>Set = a mix station: owns no tracks, picks from other stations (see Mix.cs).</summary>
    public MixState? Mix { get; set; }
    /// <summary>The last songs started, oldest first (saved as name.history.json).</summary>
    public List<Played> History { get; } = [];

    // A live client's clock (jellytune), from POST /playlist/name/sync or position/playing on
    // POST /playlist. In memory only. Synced = false: none sent yet, so none of it applies.
    public bool Synced { get; set; }
    /// <summary>Index of the song the client is playing.</summary>
    public int SyncStart { get; set; }
    /// <summary>Seconds into that song when the report arrived (at SyncAt).</summary>
    public double SyncPos { get; set; }
    public DateTimeOffset SyncAt { get; set; }
    public bool SyncPlaying { get; set; } = true;
    public DateTimeOffset PausedAt { get; set; }
    /// <summary>The last client song handed out cued (CueUrl, from Cue seconds): the engine's
    /// elapsed for it counts from there.</summary>
    public string CueUrl { get; set; } = "";
    public double Cue { get; set; }
    /// <summary>The client went quiet and the engine was already sent to the fallback.</summary>
    public bool QuietFlushed { get; set; }
}

public sealed partial class StationStore(string dir, IAudio audio, ILogger<StationStore> log, TimeProvider? clock = null)
{
    readonly TimeProvider time = clock ?? TimeProvider.System;
    /// <summary>A live client paused this long, or silent (no report) this long: play the fallback.</summary>
    public static readonly TimeSpan QuietAfter = TimeSpan.FromSeconds(30);
    /// <summary>Engine this far from the client's position: jump back to it.</summary>
    public const double Drift = 10;
    /// <summary>Client song less than this far in: start it from the top (no cue).</summary>
    const double MinCue = 2;

    static readonly string[] Palette = ["#8AFB17", "#FF5E5B", "#00CECB", "#FFD23F", "#C77DFF",
        "#FF8C42", "#3DDC97", "#4EA8DE", "#F15BB5", "#FEE440", "#00F5D4", "#FF70A6"];
    static readonly JsonSerializerOptions FileJson = new(Json.Options)
    {
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
    };

    readonly Dictionary<string, Station> stations = [];
    // One gate for all station state. Held across engine calls on purpose: while a
    // playlist is replaced, the engine's refill (GET /internal/next) waits for it.
    readonly SemaphoreSlim gate = new(1, 1);

    [GeneratedRegex("^[a-z0-9][a-z0-9-]{0,39}$")] private static partial Regex NameRx();
    [GeneratedRegex("^#[0-9a-fA-F]{6}$")] private static partial Regex ColorRx();
    [GeneratedRegex(@"^https?://\S+$", RegexOptions.IgnoreCase)] private static partial Regex UrlRx();
    [GeneratedRegex("^[A-Za-z0-9-]{8,64}$")] private static partial Regex SessionRx();

    public static bool ValidName(string n) => NameRx().IsMatch(n);

    /// <summary>Opaque id of a track (MD5 hex, as Liquidsoap's string.digest): a vote names
    /// it, and a live station's URLs may carry credentials.</summary>
    public static string TrackId(string url) =>
        url == "" ? "" : Convert.ToHexStringLower(MD5.HashData(Encoding.UTF8.GetBytes(url)));

    string FilePath(string name, string ext) => Path.Combine(dir, name + ext);

    // ---- load / save -------------------------------------------------------

    public void Load()
    {
        Directory.CreateDirectory(dir);
        foreach (var f in Directory.GetFiles(dir, "*.json").Order())
        {
            if (f.EndsWith(".stats.json", StringComparison.Ordinal) || f.EndsWith(".history.json", StringComparison.Ordinal)) continue;
            try
            {
                var text = File.ReadAllText(f);
                var p = ParsePost(text);
                var s = new Station
                {
                    Name = p.Name, Live = p.Live, Broadcast = p.Broadcast, Hidden = p.Hidden,
                    Color = ColorRx().IsMatch(p.Color) ? p.Color : RandomColor(),
                    Tracks = p.Tracks, Fallback = p.Fallback ?? [],
                    Mix = p.Mix is null ? null : new MixState(p.Mix),
                    Visitor = ReadVisitor(text), Show = ReadShow(text),
                    Pos = ReadInt(FilePath(p.Name, ".pos")),
                    Playing = File.Exists(FilePath(p.Name, ".playing")) ? ReadInt(FilePath(p.Name, ".playing")) : -1,
                };
                foreach (var st in ReadStats(FilePath(p.Name, ".stats.json"))) s.Stats[st.Url] = st;
                s.History.AddRange(ReadList<Played>(FilePath(p.Name, ".history.json")));
                stations[s.Name] = s;
                log.LogInformation("Station {Name}: {Count} tracks{Kind}", s.Name, s.Tracks.Count,
                    s.Broadcast ? " (broadcast)" : s.Live ? " (live)" : "");
            }
            catch (Exception e)
            {
                log.LogError("Skipping {File}: {Message}", Path.GetFileName(f), e.Message);
            }
        }
    }

    static int ReadInt(string f) =>
        File.Exists(f) && int.TryParse(File.ReadAllText(f).Trim(), out var n) ? n : 0;

    static List<Stat> ReadStats(string f) => ReadList<Stat>(f);

    static List<T> ReadList<T>(string f)
    {
        try { return File.Exists(f) ? JsonSerializer.Deserialize<List<T>>(File.ReadAllText(f), Json.Options) ?? [] : []; }
        catch (JsonException) { return []; }
    }

    // Write to a temp file and rename: a crash mid-write never leaves half a file.
    void WriteFile(string path, string text)
    {
        try
        {
            var tmp = path + ".tmp";
            File.WriteAllText(tmp, text);
            File.Move(tmp, path, overwrite: true);
        }
        catch (Exception e)
        {
            // A failed write (full disk, permissions) must not stop playback or a vote.
            log.LogWarning("Can't write {File}: {Message}", Path.GetFileName(path), e.Message);
        }
    }

    void Save(Station s) => WriteFile(FilePath(s.Name, ".json"), JsonSerializer.Serialize(new
    {
        name = s.Name, color = s.Color, tracks = s.Mix is null ? s.Tracks : null, live = s.Live,
        fallback = s.Mix is null ? s.Fallback : null, broadcast = s.Broadcast, hidden = s.Hidden,
        mix = s.Mix is { Spec: var m } ? new
        {
            stations = m.Stations, years = m.MinYear is null && m.MaxYear is null ? null : new int?[] { m.MinYear, m.MaxYear },
            artist = m.Artist, album = m.Album, title = m.Title, tags = m.Tags, artists = m.Artists, balance = m.Balance, balance_by = m.BalanceBy,
        } : null,
        visitor = s.Visitor, show = s.Show,
    }, FileJson));

    void SetPlaying(Station s, int i)
    {
        s.Playing = i;
        if (i < 0) DeleteFile(FilePath(s.Name, ".playing"));
        else WriteFile(FilePath(s.Name, ".playing"), i.ToString());
    }

    void DeleteFile(string path)
    {
        try { File.Delete(path); }
        catch (Exception e) { log.LogWarning("Can't delete {File}: {Message}", Path.GetFileName(path), e.Message); }
    }

    void SetPos(Station s, int p)
    {
        s.Pos = p;
        WriteFile(FilePath(s.Name, ".pos"), p.ToString());
    }

    void SaveStats(Station s) =>
        WriteFile(FilePath(s.Name, ".stats.json"), JsonSerializer.Serialize(s.Stats.Values, Json.Options));

    static string RandomColor() => Palette[Random.Shared.Next(Palette.Length)];

    // ---- parsing -------------------------------------------------------------

    /// <summary>{name, color?, tracks?, live?, start?, fallback?, broadcast?}; a bare array
    /// means the station "main". Throws FormatException with a readable message.</summary>
    public static PlaylistPost ParsePost(string body)
    {
        JsonDocument doc;
        try { doc = JsonDocument.Parse(body); }
        catch (JsonException e) { throw new FormatException("not JSON: " + e.Message); }
        using (doc)
        {
            var r = doc.RootElement;
            if (r.ValueKind == JsonValueKind.Array)
                return new("main", "", ParseTracks(r, "tracks"), false, 0, null, false);
            if (r.ValueKind != JsonValueKind.Object) throw new FormatException("expected an object or an array");
            if (!r.TryGetProperty("name", out var n) || n.ValueKind != JsonValueKind.String)
                throw new FormatException("name is required");
            var post = new PlaylistPost(
                n.GetString()!.Trim().ToLowerInvariant(),
                Str(r, "color") ?? "",
                Has(r, "tracks") ? ParseTracks(r.GetProperty("tracks"), "tracks") : [],
                Bool(r, "live"),
                Has(r, "start") ? (r.GetProperty("start").TryGetInt32(out var i) ? i : throw new FormatException("start must be an integer")) : 0,
                Has(r, "fallback") ? ParseTracks(r.GetProperty("fallback"), "fallback") : null,
                Bool(r, "broadcast"),
                ParseMix(r),
                Has(r, "position") ? Seconds(r.GetProperty("position")) : null,
                Has(r, "playing") ? Bool(r, "playing") : null,
                Bool(r, "hidden"));
            if (post.Mix is not null && (Has(r, "tracks") || Has(r, "fallback") || Has(r, "start") || post.Live || post.Broadcast))
                throw new FormatException("a mix station can't have tracks, live, broadcast, start or fallback");
            return post;
        }
    }

    /// <summary>"mix": {stations?, years?: [min|null, max|null], artist?, album?, title?, tags?}; null when absent.</summary>
    static MixSpec? ParseMix(JsonElement r)
    {
        if (!Has(r, "mix")) return null;
        var m = r.GetProperty("mix");
        if (m.ValueKind != JsonValueKind.Object) throw new FormatException("mix must be an object");
        List<string>? names = null;
        if (Has(m, "stations"))
        {
            var a = m.GetProperty("stations");
            if (a.ValueKind != JsonValueKind.Array || a.EnumerateArray().Any(e => e.ValueKind != JsonValueKind.String))
                throw new FormatException("mix.stations must be an array of station names");
            names = [.. a.EnumerateArray().Select(e => e.GetString()!.Trim().ToLowerInvariant())];
        }
        int? lo = null, hi = null;
        if (Has(m, "years"))
        {
            var y = m.GetProperty("years");
            if (y.ValueKind != JsonValueKind.Array || y.GetArrayLength() != 2)
                throw new FormatException("mix.years must be [min, max] (either may be null)");
            lo = Year(y[0]);
            hi = Year(y[1]);
            if (lo > hi) throw new FormatException("mix.years: min is after max");
        }
        List<string>? artists = null;
        if (Has(m, "artists"))
        {
            var a = m.GetProperty("artists");
            if (a.ValueKind != JsonValueKind.Array || a.EnumerateArray().Any(e => e.ValueKind != JsonValueKind.String))
                throw new FormatException("mix.artists must be an array of artist names");
            artists = [.. a.EnumerateArray().Select(e => e.GetString()!.Trim()).Where(e => e != "")];
        }
        var by = Str(m, "balance_by") is { } bb ? bb.Trim().ToLowerInvariant() : null;
        if (by is not (null or "artist" or "album")) throw new FormatException("mix.balance_by must be \"artist\" or \"album\"");
        var spec = new MixSpec(names, lo, hi, Str(m, "artist"), Str(m, "album"), Str(m, "title"), Tags(m, "mix.tags"), artists,
            Balance(m, "mix.balance"), by == "artist" ? null : by);
        try { MixState.Validate(spec); }
        catch (ArgumentException e) { throw new FormatException("mix has a bad regex: " + e.Message); }
        return spec;

        static int? Year(JsonElement e) => e.ValueKind == JsonValueKind.Null ? null
            : e.ValueKind == JsonValueKind.Number && e.TryGetInt32(out var v) ? v
            : throw new FormatException("mix.years must be integers or null");
    }

    static double Seconds(JsonElement e) =>
        e.ValueKind == JsonValueKind.Number && e.TryGetDouble(out var v) && v >= 0 && double.IsFinite(v) ? v
        : throw new FormatException("position must be a number of seconds, 0 or more");

    /// <summary>{"start": i, "position": seconds, "playing": bool, "url"?: start song's url}.</summary>
    public static SyncPost ParseSync(string body)
    {
        JsonDocument doc;
        try { doc = JsonDocument.Parse(body); }
        catch (JsonException e) { throw new FormatException("not JSON: " + e.Message); }
        using (doc)
        {
            var r = doc.RootElement;
            if (r.ValueKind != JsonValueKind.Object) throw new FormatException("expected an object");
            if (!Has(r, "start") || !r.GetProperty("start").TryGetInt32(out var start))
                throw new FormatException("start must be an integer");
            if (!Has(r, "position")) throw new FormatException("position is required");
            if (!Has(r, "playing")) throw new FormatException("playing is required");
            return new(start, Seconds(r.GetProperty("position")), Bool(r, "playing"), Str(r, "url"));
        }
    }

    /// <summary>Optional number 0..1 (mix artist balance); null when absent.</summary>
    static double? Balance(JsonElement o, string label) =>
        !Has(o, "balance") ? null
        : o.GetProperty("balance") is { ValueKind: JsonValueKind.Number } v && v.TryGetDouble(out var d) && d is >= 0 and <= 1 ? d
        : throw new FormatException(label + " must be a number from 0 to 1");

    static bool Has(JsonElement o, string p) =>
        o.TryGetProperty(p, out var v) && v.ValueKind != JsonValueKind.Null;

    static string? Str(JsonElement o, string p)
    {
        if (!Has(o, p)) return null;
        var v = o.GetProperty(p);
        return v.ValueKind == JsonValueKind.String ? v.GetString() : throw new FormatException($"{p} must be a string");
    }

    static bool Bool(JsonElement o, string p)
    {
        if (!Has(o, p)) return false;
        var v = o.GetProperty(p);
        return v.ValueKind switch
        {
            JsonValueKind.True => true,
            JsonValueKind.False => false,
            _ => throw new FormatException($"{p} must be true or false"),
        };
    }

    static List<Track> ParseTracks(JsonElement a, string what)
    {
        if (a.ValueKind != JsonValueKind.Array) throw new FormatException($"{what} must be an array");
        var list = new List<Track>();
        foreach (var t in a.EnumerateArray())
        {
            if (t.ValueKind != JsonValueKind.Object) throw new FormatException($"{what}: each track must be an object");
            var url = Str(t, "url") ?? throw new FormatException($"{what}: every track needs a url");
            list.Add(new Track(url, Str(t, "title"), Str(t, "artist"), Str(t, "album"), Tags(t, "tags")));
        }
        return list;
    }

    /// <summary>Optional array of non-empty strings (trimmed, lowercased); null when absent.</summary>
    static List<string>? Tags(JsonElement o, string what)
    {
        if (!Has(o, "tags")) return null;
        var a = o.GetProperty("tags");
        if (a.ValueKind != JsonValueKind.Array || a.EnumerateArray().Any(e => e.ValueKind != JsonValueKind.String || string.IsNullOrWhiteSpace(e.GetString())))
            throw new FormatException($"{what} must be an array of non-empty strings");
        return [.. a.EnumerateArray().Select(e => e.GetString()!.Trim().ToLowerInvariant()).Distinct()];
    }

    // ---- queries ---------------------------------------------------------------

    public async Task<List<(string Name, bool Broadcast)>> Desired()
    {
        await gate.WaitAsync();
        try { return [.. stations.Values.Select(s => (s.Name, s.Broadcast))]; }
        finally { gate.Release(); }
    }

    public async Task<bool> Exists(string name)
    {
        await gate.WaitAsync();
        try { return stations.ContainsKey(name); }
        finally { gate.Release(); }
    }

    static int Needed(AudioStatus a) => a.Listeners / 2 + 1;

    object InfoOf(Station s, AudioStatus a)
    {
        var votesApply = s.VoteUrl != "" && s.VoteUrl == a.Now.Url;
        var stat = s.Broadcast || a.Now.Url == "" ? null : (StatsHome(s, a.Now.Url) ?? s).Stats.GetValueOrDefault(a.Now.Url);
        // The song after this one: the first downloaded-ahead track, else the next
        // one this station would hand out. Read-only: listeners can't skip ahead.
        var upcoming = a.Next.Count > 0 ? a.Next[0] : Peek(s);
        var info = new
        {
            name = s.Name, color = s.Color, tracks = s.Mix is null ? s.Tracks.Count : MixMatchCount(s),
            listeners = a.Listeners, title = a.Now.Title, artist = a.Now.Artist, album = a.Now.Album,
            hidden = s.Live || s.Broadcast || s.Hidden, elapsed = a.Elapsed, duration = a.Duration,
            broadcast = s.Broadcast, on_air = a.OnAir,
            track = TrackId(a.Now.Url),
            can_skip = !s.Live && !s.Broadcast,
            downs = votesApply ? s.Downs.Count : 0, ups = votesApply ? s.Ups.Count : 0,
            needed = s.Broadcast ? 1 : Needed(a),
            plays = stat?.Plays ?? 0, skips = stat?.Skips ?? 0,
            previous = a.Previous, upcoming,
        };
        if (s.Mix is null && s.Show is null) return info;
        // Only a mix carries "mix" and only a show "show": the page contract for other stations stays as it was.
        var node = System.Text.Json.JsonSerializer.SerializeToNode(info, Json.Options)!.AsObject();
        if (s.Mix is not null) node["mix"] = System.Text.Json.JsonSerializer.SerializeToNode(s.Mix.Spec, Json.Options);
        if (s.Visitor is not null) node["visitor"] = true;   // only visitor stations carry it
        if (s.Show is { } sh)   // ended: every song handed out and the last one over
            node["show"] = System.Text.Json.JsonSerializer.SerializeToNode(new
                { artist = sh.Artist, album = sh.Album, ended = s.Pos >= s.Tracks.Count && a.Now.Url == "" }, Json.Options);
        return node;
    }

    // A mix's next song is random and only chosen when the engine asks: nothing to peek at.
    static TitleArtist Peek(Station s)
    {
        if (s.Mix is not null) return new TitleArtist("", "");
        int n = s.Tracks.Count, m = s.Fallback.Count;
        if (s.Show is not null && s.Pos >= n) return new TitleArtist("", "");   // the show's last song: nothing after
        Track? t = s.Broadcast ? null
            : s.Live && s.Pos >= n ? (m > 0 ? s.Fallback[s.FPos % m] : null)
            : n > 0 ? s.Tracks[s.Pos % n] : null;
        return new TitleArtist(t?.Title ?? "", t?.Artist ?? "");
    }

    static AudioStatus StatusFor(Station s, IEnumerable<AudioStatus>? all) =>
        all?.FirstOrDefault(a => a.Name == s.Name) ?? AudioStatus.Idle(s.Name, s.Broadcast);

    /// <summary>Public list: live, broadcast and hidden stations are secret (reachable only by name),
    /// except a visitor station while someone listens (the page shows it under Listening now only).</summary>
    public async Task<List<object>> List(IEnumerable<AudioStatus>? all)
    {
        await gate.WaitAsync();
        try
        {
            return [.. stations.Values.Where(s => !s.Live && !s.Broadcast
                    && (!s.Hidden || (s.Visitor is not null || s.Show is not null) && StatusFor(s, all).Listeners > 0))
                .OrderBy(s => s.Name, StringComparer.Ordinal)
                .Select(s => InfoOf(s, StatusFor(s, all)))];
        }
        finally { gate.Release(); }
    }

    public async Task<object?> Info(string name, IEnumerable<AudioStatus>? all)
    {
        await gate.WaitAsync();
        try { return stations.TryGetValue(name, out var s) ? InfoOf(s, StatusFor(s, all)) : null; }
        finally { gate.Release(); }
    }

    public async Task<List<object>?> AutoSkipped(string name)
    {
        await gate.WaitAsync();
        try
        {
            if (!stations.TryGetValue(name, out var s)) return null;
            // A mix keeps no stats: its sources' auto-skips, for the recordings it would play.
            var stats = s.Mix is not { } m ? s.Stats.Values.Where(e => e.AutoSkip)
                : MixSources(s).SelectMany(src => src.Tracks.Where(t => m.Matches(t)
                    && src.Stats.GetValueOrDefault(t.Url) is { AutoSkip: true }).Select(t => src.Stats[t.Url]));
            return [.. stats.Select(e => (object)new { title = e.Title, artist = e.Artist, album = e.Album, plays = e.Plays, skips = e.Skips })];
        }
        finally { gate.Release(); }
    }

    // ---- engine callbacks --------------------------------------------------------

    /// <summary>Next track for the engine. Position counts tracks handed out, so the engine's
    /// few downloaded-ahead tracks are skipped after it restarts. A live station plays its
    /// queue once, then loops its fallback.</summary>
    public async Task<NextTrack?> Next(string name)
    {
        await gate.WaitAsync();
        try
        {
            if (!stations.TryGetValue(name, out var s) || s.Broadcast) return null;
            if (s.Mix is not null) return PickMix(s) is { } mt ? NextTrack.Of(mt) : null;
            int n = s.Tracks.Count;
            if (s.Live && s.Synced && Quiet(s) is { } paused)
            {
                if (paused) return null;   // just paused: silence, until it plays again or turns quiet
                return NextFallback(s);
            }
            if (s.Live && s.Pos >= n) return NextFallback(s);
            if (n == 0) return null;
            if (s.Show is not null)
            {
                // Once, in order, every song (auto-skip is for stations that loop): then silence.
                if (s.Pos >= n) return null;
                var st = s.Tracks[s.Pos];
                SetPos(s, s.Pos + 1);
                return NextTrack.Of(st);
            }
            if (s.Live)
            {
                int i = s.Pos;
                var t = s.Tracks[i % n];
                SetPos(s, s.Pos + 1);
                // The client's song now: join it where the client is.
                if (s.Synced && i == s.SyncStart)
                {
                    var at = Expected(s);
                    s.Cue = at >= MinCue ? Math.Round(at, 1) : 0;
                    s.CueUrl = t.Url;
                    return NextTrack.Of(t, s.Cue > 0 ? s.Cue.ToString("0.0", System.Globalization.CultureInfo.InvariantCulture) : null);
                }
                return NextTrack.Of(t);
            }
            // Pass over recordings voted off often enough (all of them: play anyway).
            for (int tries = 1; ; tries++)
            {
                var t = s.Tracks[s.Pos % n];
                SetPos(s, (s.Pos + 1) % n);
                if (tries >= n || !(s.Stats.GetValueOrDefault(t.Url)?.AutoSkip ?? false)) return NextTrack.Of(t);
            }
        }
        finally { gate.Release(); }
    }

    static NextTrack? NextFallback(Station s)
    {
        int m = s.Fallback.Count;
        if (m == 0) return null;
        var f = s.Fallback[s.FPos % m];
        s.FPos++;
        return NextTrack.Of(f);
    }

    /// <summary>Seconds into the client's song now (its last report, plus the time since if playing).</summary>
    double Expected(Station s) =>
        s.SyncPos + (s.SyncPlaying ? (time.GetUtcNow() - s.SyncAt).TotalSeconds : 0);

    /// <summary>null = the client is playing and reporting. true = paused under Quiet (silence).
    /// false = paused for Quiet or more, or no report for Quiet (fallback).</summary>
    bool? Quiet(Station s)
    {
        var now = time.GetUtcNow();
        if (!s.SyncPlaying) return now - s.PausedAt < QuietAfter;
        return now - s.SyncAt >= QuietAfter ? false : null;
    }

    // ---- mix stations ------------------------------------------------------------

    /// <summary>Stations a mix may draw from now: named (or all but hidden), existing, not live /
    /// broadcast / mix, not the mix itself.</summary>
    IEnumerable<Station> MixSources(Station mix) =>
        stations.Values.Where(x => x != mix && !x.Live && !x.Broadcast && x.Mix is null
            && (mix.Mix!.Spec.Stations is { Count: > 0 } names ? names.Contains(x.Name) : !x.Hidden))
            .OrderBy(x => x.Name, StringComparer.Ordinal);

    static IEnumerable<Track> MixCandidates(MixState m, Station src) =>
        src.Tracks.Where(t => m.Matches(t) && !(src.Stats.GetValueOrDefault(t.Url)?.AutoSkip ?? false));

    /// <summary>Unique recordings: the same file on two sources (www. or not, escaped or not) counts once.</summary>
    int MixMatchCount(Station mix)
    {
        // Polled by every page for every mix, and a mix may filter a 246k-track pool: counted again
        // only when a source's size, the set of sources or the filter changes, or after 5 minutes
        // (new auto-skips).
        var srcs = MixSources(mix).ToList();
        var m = mix.Mix!;
        var sig = HashCode.Combine(srcs.Count, srcs.Sum(x => x.Tracks.Count), string.Join(",", srcs.Select(x => x.Name)));
        var now = time.GetUtcNow();
        if (m.CountCache is { } c && c.Sig == sig && now - m.CountedAt < TimeSpan.FromMinutes(5)) return c.Count;
        var n = srcs.Count == 1 ? MixCandidates(m, srcs[0]).Count()
            : srcs.SelectMany(src => MixCandidates(m, src)).Select(t => MixState.Key(t.Url)).Distinct().Count();
        m.CountCache = (sig, n);
        m.CountedAt = now;
        return n;
    }

    /// <summary>The station whose stats a mix's track counts toward; null for non-mix or unknown.</summary>
    /// <summary>Where a station's plays and votes are counted: a mix's on its source, a show's on the
    /// pool (shared with everything drawn from it), anything else on itself. Null = nowhere.</summary>
    Station? StatsHome(Station s, string url) =>
        s.Mix is not null ? StatsOwner(s, url) : s.Show is not null ? ShowPool() : s;

    Station? StatsOwner(Station s, string url) =>
        s.Mix?.SourceOf(url) is { } n && stations.TryGetValue(n, out var src) && src.Mix is null ? src : null;

    Track? PickMix(Station s)
    {
        var m = s.Mix!;
        var all = MixSources(s)
            .Select(src => (Src: src, Tracks: MixCandidates(m, src).ToList()))
            .Where(x => x.Tracks.Count > 0).ToList();
        if (all.Count == 0) return null;
        var fresh = all.Select(x => (x.Src, Tracks: x.Tracks.Where(t => !m.IsRecent(t.Url)).ToList()))
            .Where(x => x.Tracks.Count > 0).ToList();
        var pool = fresh.Count > 0 ? fresh : all;   // nothing fresh: allow repeats
        if (m.Spec.Balance is { } b) return PickBalanced(m, pool, b, m.Spec.BalanceBy == "album");
        if (pool.Count > 1) pool = [.. pool.Where(x => x.Src.Name != m.LastSource)];
        var (pick, tracks) = pool[Random.Shared.Next(pool.Count)];
        var t = tracks[Random.Shared.Next(tracks.Count)];
        m.Remember(t.Url, pick.Name);
        return t;
    }

    /// <summary>Balance set: an artist (or, byAlbum, an artist's album) with weight tracks^(1 - balance)
    /// among the matching fresh tracks of all sources, then one of its tracks uniformly.</summary>
    static Track PickBalanced(MixState m, List<(Station Src, List<Track> Tracks)> pool, double balance, bool byAlbum)
    {
        var groups = pool.SelectMany(x => x.Tracks.Select(t => (x.Src, T: t)))
            .GroupBy(x => byAlbum ? (x.T.Artist ?? "") + "\n" + (x.T.Album ?? "") : x.T.Artist ?? "", StringComparer.OrdinalIgnoreCase)
            .Select(g => g.ToList()).ToList();
        var weights = groups.Select(g => Math.Pow(g.Count, 1 - balance)).ToList();
        var r = Random.Shared.NextDouble() * weights.Sum();
        var i = 0;
        while (i < groups.Count - 1 && (r -= weights[i]) >= 0) i++;
        var (src, t) = groups[i][Random.Shared.Next(groups[i].Count)];
        m.Remember(t.Url, src.Name);
        return t;
    }

    /// <summary>The engine started a song: reset votes, count a play if someone is listening.</summary>
    public async Task Started(string name, string url, int listeners)
    {
        await gate.WaitAsync();
        try
        {
            if (!stations.TryGetValue(name, out var s) || url == s.VoteUrl) return;
            s.VoteUrl = url;
            s.Downs.Clear();
            s.Ups.Clear();
            s.Counted = listeners > 0;
            if (s.Counted) Bump(s, url, 1, 0, 0);   // a mix routes this to the source station
            if (url != "") AddHistory(s, url, listeners);
            // Remember which track is really on: the handed-out one nearest behind the
            // read-ahead cursor (a playlist may list the same URL twice).
            if (!s.Live && !s.Broadcast && s.Tracks.Count > 0)
            {
                int n = s.Tracks.Count;
                for (int k = 1; k <= n; k++)
                {
                    int i = ((s.Pos - k) % n + n) % n;
                    if (s.Tracks[i].Url == url) { SetPlaying(s, i); break; }
                }
            }
        }
        finally { gate.Release(); }
    }

    /// <summary>The engine (re)created this station, so it lost its song and the tracks it had
    /// downloaded ahead: carry on from the song that was playing (from its start), instead
    /// of after the read-ahead.</summary>
    public async Task Rewind(string name)
    {
        await gate.WaitAsync();
        try
        {
            if (!stations.TryGetValue(name, out var s) || s.Live || s.Broadcast || s.Mix is not null
                || s.Playing < 0 || s.Playing >= s.Tracks.Count) return;
            log.LogInformation("Station {Name}: resuming at track {Index}", name, s.Playing);
            SetPos(s, s.Playing);
        }
        finally { gate.Release(); }
    }

    // Add to a recording's counts (live stations keep none: their URLs may carry credentials).
    // A mix keeps no stats of its own: they land on the station the track came from
    // (unknown source, e.g. after a restart: no bump).
    public const int HistoryMax = 100;

    void AddHistory(Station s, string url, int listeners)
    {
        // A mix's track lives on its source station; a live one may be on its fallback.
        var src = s.Mix is null ? s : StatsOwner(s, url);
        var t = src?.Tracks.FirstOrDefault(x => x.Url == url) ?? src?.Fallback.FirstOrDefault(x => x.Url == url);
        s.History.Add(new(time.GetUtcNow(), t?.Title ?? "", t?.Artist ?? "", t?.Album ?? "", listeners));
        if (s.History.Count > HistoryMax) s.History.RemoveRange(0, s.History.Count - HistoryMax);
        WriteFile(FilePath(s.Name, ".history.json"), JsonSerializer.Serialize(s.History, Json.Options));
    }

    /// <summary>GET /history/name: the last songs started, newest first; null = no such station.</summary>
    public async Task<List<Played>?> History(string name)
    {
        await gate.WaitAsync();
        try { return stations.TryGetValue(name, out var s) ? [.. Enumerable.Reverse(s.History)] : null; }
        finally { gate.Release(); }
    }

    void Bump(Station s, string url, int dp, int ds, int du)
    {
        if (s.Mix is not null || s.Show is not null)
        {
            if (StatsHome(s, url) is not { } src) return;
            s = src;
        }
        if (s.Live || s.Broadcast || url == "") return;
        if (!s.Stats.TryGetValue(url, out var e))
        {
            var t = s.Tracks.FirstOrDefault(x => x.Url == url);
            e = s.Stats[url] = new Stat { Url = url, Title = t?.Title ?? "", Artist = t?.Artist ?? "", Album = t?.Album ?? "" };
        }
        e.Plays += dp;
        e.Skips += ds;
        e.Ups = Math.Max(0, e.Ups + du);
        SaveStats(s);
    }

    // ---- votes -------------------------------------------------------------------

    public sealed record VoteResult(int Code, object Body);

    /// <summary>Thumbs: down is a skip vote, skipped once more than half of the current
    /// listeners vote down (at least 1); up is a tally and takes back that session's down.
    /// Live stations mirror jellytune, so their songs can't be voted on.</summary>
    public async Task<VoteResult?> Vote(string name, string body, AudioStatus? status)
    {
        string session, track, kind;
        try
        {
            using var d = JsonDocument.Parse(body);
            session = Str(d.RootElement, "session") ?? throw new FormatException("session is required");
            track = Str(d.RootElement, "track") ?? throw new FormatException("track is required");
            kind = Str(d.RootElement, "vote") ?? throw new FormatException("vote is required");
        }
        catch (Exception e) when (e is JsonException or FormatException or InvalidOperationException)
        {
            return new(400, new { message = "bad vote: " + e.Message });
        }
        if (!SessionRx().IsMatch(session)) return new(400, new { message = "bad vote: session must be 8-64 of A-Z a-z 0-9 -" });
        if (kind is not ("up" or "down")) return new(400, new { message = "bad vote: vote must be up or down" });

        await gate.WaitAsync();
        try
        {
            if (!stations.TryGetValue(name, out var s)) return null;
            var a = status ?? AudioStatus.Idle(name, s.Broadcast);
            var url = a.Now.Url;
            string result;
            if (s.Live || s.Broadcast) result = "unsupported";
            else if (!a.Playing || url == "") result = "idle";
            else if (TrackId(url) != track) result = "changed";
            else
            {
                if (s.VoteUrl != url)
                {
                    // The "started" event was missed (API restarting): start this song's tally now.
                    s.VoteUrl = url;
                    s.Downs.Clear();
                    s.Ups.Clear();
                    s.Counted = false;
                }
                if (kind == "up")
                {
                    if (s.Ups.Add(session))
                    {
                        s.Downs.Remove(session);
                        Bump(s, url, 0, 0, 1);
                    }
                    result = "counted";
                }
                else
                {
                    if (s.Ups.Remove(session)) Bump(s, url, 0, 0, -1);
                    s.Downs.Add(session);
                    if (s.Downs.Count >= Needed(a))
                    {
                        log.LogInformation("Station {Name}: skipped {Title} ({Votes} votes)", name, a.Now.Title, s.Downs.Count);
                        // A song that started to an empty room counts as played once it's skipped.
                        Bump(s, url, s.Counted ? 0 : 1, 1, 0);
                        s.Counted = true;
                        s.Downs.Clear();
                        await audio.Skip(name);
                        result = "skipped";
                    }
                    else result = "counted";
                }
            }
            int code = result is "skipped" or "counted" ? 200 : result == "changed" ? 409 : 400;
            return new(code, new { result, downs = s.Downs.Count, ups = s.Ups.Count, needed = Needed(a) });
        }
        finally { gate.Release(); }
    }

    // ---- playlist changes --------------------------------------------------------

    public sealed record Change(int Code, string Message);

    /// <summary>POST /playlist. Same name overwrites.</summary>
    public async Task<Change> Upsert(PlaylistPost p)
    {
        if (!ValidName(p.Name)) return Bad($"name must be 1-40 of a-z, 0-9, - (got \"{p.Name}\")");
        if (p.Color != "" && !ColorRx().IsMatch(p.Color)) return Bad($"color must be #RRGGBB (got \"{p.Color}\")");
        // A live station may be emptied (it then plays its fallback); a playlist may not.
        if (p.Tracks.Count == 0 && !p.Live && !p.Broadcast && p.Mix is null) return Bad("no tracks");
        if (p.Broadcast && p.Tracks.Count > 0) return Bad("a broadcast station has no tracks");
        // Only web URLs: no file://, no other protocols or local paths.
        var bad = p.Tracks.Concat(p.Fallback ?? []).Where(t => !UrlRx().IsMatch(t.Url)).ToList();
        if (bad.Count > 0) return Bad($"{bad.Count} track url(s) not http(s), e.g. \"{bad[0].Url}\"");

        // Read before taking the gate: a live replace needs to know what is playing.
        var all = p.Live ? await audio.Status() : null;

        await gate.WaitAsync();
        try
        {
            if (stations.TryGetValue(p.Name, out var s))
            {
                if (p.Broadcast != s.Broadcast)
                    return Bad($"{p.Name} is {(s.Broadcast ? "a broadcast" : "not a broadcast")} station");
                if ((p.Mix is not null) != (s.Mix is not null))
                    return Bad($"{p.Name} is {(s.Mix is not null ? "a mix" : "not a mix")} station");
                if (p.Color != "") s.Color = p.Color;
                s.Hidden = p.Hidden;   // same name overwrites: a re-POST without "hidden" lists it again
                if (s.Mix is not null)
                {
                    s.Mix.Set(p.Mix!);
                    Save(s);
                    await audio.Flush(s.Name, false);   // drop downloaded-ahead tracks picked by the old filter
                    return new(200, $"{s.Name}: mix replaced, {s.Color}; starts after the current song");
                }
                if (!s.Broadcast) await Replace(s, p, StatusFor(s, all));
                Save(s);
                return new(200, s.Broadcast ? $"{s.Name}: broadcast, {s.Color}"
                    : $"{s.Name}: replaced, {p.Tracks.Count} tracks, {s.Color}" +
                      (s.Live ? $", {s.Fallback.Count} fallback" : "; starts after the current song"));
            }
            s = new Station
            {
                Name = p.Name, Color = p.Color != "" ? p.Color : RandomColor(),
                Tracks = p.Tracks, Live = p.Live || p.Broadcast, Broadcast = p.Broadcast,
                Hidden = p.Hidden, Fallback = p.Fallback ?? [],
                Mix = p.Mix is null ? null : new MixState(p.Mix),
            };
            // A new live station starts at the song jellytune is playing now.
            SetPos(s, s.Live && !s.Broadcast && p.Start >= 0 && p.Start < p.Tracks.Count ? p.Start : 0);
            if (s.Live && !s.Broadcast && s.Tracks.Count > 0 && p.Position is { } pos)
                Follow(s, s.Pos, pos, p.Playing ?? true, AudioStatus.Idle(s.Name, false));
            stations[s.Name] = s;
            Save(s);
            await audio.Ensure(s.Name, s.Broadcast);
            if (s.Mix is not null) return new(201, $"{s.Name}: created, mix, {s.Color}");
            return new(201, s.Broadcast ? $"{s.Name}: created, broadcast at /live/{s.Name}, {s.Color}"
                : $"{s.Name}: created, {s.Tracks.Count} tracks, {s.Color}");
        }
        finally { gate.Release(); }

        static Change Bad(string m) => new(400, "bad playlist: " + m);
    }

    async Task Replace(Station s, PlaylistPost p, AudioStatus a)
    {
        s.Tracks = p.Tracks;
        if (p.Fallback is not null)
        {
            s.Fallback = p.Fallback;
            s.FPos = 0;
        }
        bool skip;
        if (!s.Live)
        {
            SetPos(s, 0);   // current song finishes, then the new list from the top
            SetPlaying(s, -1);
            skip = false;
        }
        else if (p.Tracks.Count == 0)
        {
            s.Synced = false;   // nothing to follow
            SetPos(s, 0);   // nothing live (or streaming switched off): fallback, now
            skip = true;
        }
        else
        {
            var start = p.Start < 0 || p.Start >= p.Tracks.Count ? 0 : p.Start;
            if (p.Position is { } pos)
            {
                // In step: carry on with the new queue after this song; else jump (cued) or pause.
                var act = Follow(s, start, pos, p.Playing ?? true, a);
                SetPos(s, act == Act.InStep ? start + 1 : start);
                skip = act != Act.InStep;
            }
            else
            {
                s.Synced = false;   // a client that sends no position: no clock to follow
                var playing = a.Playing && a.Now.Url == p.Tracks[start].Url;
                // Same song still on: carry on with the new queue; else jump to it now.
                SetPos(s, playing ? start + 1 : start);
                skip = !playing;
            }
        }
        await audio.Flush(s.Name, skip);   // drop downloaded-ahead tracks
    }

    // ---- live clock (jellytune) ----------------------------------------------------

    enum Act { InStep, Wait, Idle, Jump, Paused }

    /// <summary>Takes the client's report (song index, seconds in, playing) and says what the
    /// engine must do. Sets Pos for Idle / Jump / Paused (the caller flushes for Jump / Paused).</summary>
    Act Follow(Station s, int start, double pos, bool playing, AudioStatus a)
    {
        var now = time.GetUtcNow();
        bool wasPlaying = !s.Synced || s.SyncPlaying;
        bool wasQuiet = s.Synced && Quiet(s) is not null;   // engine on silence or fallback
        s.Synced = true;
        s.SyncStart = start;
        s.SyncPos = pos;
        s.SyncAt = now;
        s.QuietFlushed = false;
        if (!playing)
        {
            if (wasPlaying) s.PausedAt = now;
            s.SyncPlaying = false;
            SetPos(s, start);   // resume picks this song up again
            return Act.Paused;
        }
        s.SyncPlaying = true;
        if (!a.Playing)
        {
            // Nobody listening and nothing on: just be ready to hand out the client's song.
            if (a.Listeners == 0) { SetPos(s, start); return Act.Idle; }
            // Listeners but nothing on yet: between songs or loading a jump. Leave it.
            if (!wasQuiet) return Act.Wait;
        }
        bool onSong = a.Playing && a.Now.Url == s.Tracks[start].Url;
        if (!wasQuiet && onSong && Math.Abs(EngineAt(s, a) - pos) <= Drift) return Act.InStep;
        SetPos(s, start);   // Next cues it at the client's position
        return Act.Jump;
    }

    /// <summary>Seconds into the song the engine is playing (its elapsed counts from the cue).</summary>
    static double EngineAt(Station s, AudioStatus a) => a.Elapsed + (a.Now.Url == s.CueUrl ? s.Cue : 0);

    /// <summary>POST /playlist/name/sync: the live client's position, ~every 10 s and on pause /
    /// resume. In memory only; 409 = the station's queue isn't the client's (send it again).</summary>
    public async Task<Change?> Sync(string name, SyncPost p)
    {
        var all = await audio.Status();
        await gate.WaitAsync();
        try
        {
            if (!stations.TryGetValue(name, out var s)) return null;
            if (!s.Live || s.Broadcast) return new(400, $"{name} is not a live station");
            if (p.Start < 0 || p.Start >= s.Tracks.Count || (p.Url is not null && p.Url != s.Tracks[p.Start].Url))
                return new(409, $"{name}: queue differs from the client's; send the playlist");
            var act = Follow(s, p.Start, p.Position, p.Playing, StatusFor(s, all));
            if (act is Act.Jump or Act.Paused) await audio.Flush(s.Name, true);
            return new(200, $"{name}: {act.ToString().ToLowerInvariant()}");
        }
        finally { gate.Release(); }
    }

    /// <summary>Reconcile tick: a live client that stopped reporting (tab closed, phone off) gets
    /// the fallback now, not after the downloaded-ahead songs.</summary>
    public async Task CheckQuiet()
    {
        await gate.WaitAsync();
        try
        {
            foreach (var s in stations.Values)
            {
                if (!s.Live || !s.Synced || !s.SyncPlaying || s.QuietFlushed || Quiet(s) != false) continue;
                s.QuietFlushed = true;
                log.LogInformation("Station {Name}: client quiet, playing the fallback", s.Name);
                await audio.Flush(s.Name, true);
            }
        }
        finally { gate.Release(); }
    }

    /// <summary>POST /playlist/name/append: a bare array or {"tracks": [...]}; same track format
    /// as POST /playlist.</summary>
    public static List<Track> ParseAppend(string body)
    {
        JsonDocument doc;
        try { doc = JsonDocument.Parse(body); }
        catch (JsonException e) { throw new FormatException("not JSON: " + e.Message); }
        using (doc)
        {
            var r = doc.RootElement;
            if (r.ValueKind == JsonValueKind.Object && Has(r, "tracks")) r = r.GetProperty("tracks");
            return ParseTracks(r, "tracks");
        }
    }

    // Only plain playlists: jellytune owns a live station's order, a mix owns no tracks.
    static string? NotAPlaylist(Station s) =>
        s.Broadcast ? "a broadcast" : s.Live ? "a live" : s.Mix is not null ? "a mix" : null;

    /// <summary>Adds tracks to the end. The read-ahead stays valid, so nothing is flushed; a
    /// station that just wrapped to the top plays the new tracks next.</summary>
    public async Task<Change?> Append(string name, List<Track> tracks)
    {
        if (tracks.Count == 0) return new(400, "bad tracks: none given");
        var bad = tracks.Where(t => !UrlRx().IsMatch(t.Url)).ToList();
        if (bad.Count > 0) return new(400, $"bad tracks: {bad.Count} url(s) not http(s), e.g. \"{bad[0].Url}\"");
        await gate.WaitAsync();
        try
        {
            if (!stations.TryGetValue(name, out var s)) return null;
            if (NotAPlaylist(s) is { } kind) return new(400, $"{name} is {kind} station");
            int n = s.Tracks.Count;
            s.Tracks = [.. s.Tracks, .. tracks];
            if (s.Pos == 0 && s.Playing >= 0) SetPos(s, n);
            Save(s);
            return new(200, $"{name}: appended {tracks.Count}, {s.Tracks.Count} tracks");
        }
        finally { gate.Release(); }
    }

    /// <summary>Shuffles the playlist; like a replace, the new order starts from the top after
    /// the current song (which is moved off the top so it doesn't play twice in a row).</summary>
    public async Task<Change?> Shuffle(string name)
    {
        await gate.WaitAsync();
        try
        {
            if (!stations.TryGetValue(name, out var s)) return null;
            if (NotAPlaylist(s) is { } kind) return new(400, $"{name} is {kind} station");
            var t = s.Tracks.ToArray();
            Random.Shared.Shuffle(t);
            if (t.Length > 1 && t[0].Url == s.VoteUrl) (t[0], t[^1]) = (t[^1], t[0]);
            s.Tracks = [.. t];
            SetPos(s, 0);
            SetPlaying(s, -1);
            Save(s);
            await audio.Flush(s.Name, false);   // drop downloaded-ahead tracks of the old order
            return new(200, $"{name}: shuffled {s.Tracks.Count} tracks; starts after the current song");
        }
        finally { gate.Release(); }
    }

    /// <summary>DELETE /playlist/name: stops the station and removes its files.</summary>
    /// <summary>POST /playlist/to/stats-from/from: adds from's plays, skips and ups to the same
    /// recordings on to (matched by MixState.Key, saved under to's URL). Recordings to doesn't have are
    /// skipped. Once per pair (recorded in to.merged), unless again: a second run would double counts.</summary>
    public async Task<Change?> MergeStats(string to, string from, bool again)
    {
        await gate.WaitAsync();
        try
        {
            if (!stations.TryGetValue(to, out var t) || !stations.TryGetValue(from, out var f)) return null;
            if (t == f) return new(400, "a station can't merge into itself");
            if (t.Mix is not null || f.Mix is not null) return new(400, "mixes keep no stats");
            var donePath = FilePath(to, ".merged");
            var done = File.Exists(donePath) ? File.ReadAllLines(donePath).ToHashSet() : [];
            if (done.Contains(from) && !again) return new(409, $"{from} was already merged into {to} (add ?again=1 to add its counts again)");
            var urlOf = new Dictionary<string, string>();
            foreach (var tr in t.Tracks) urlOf.TryAdd(MixState.Key(tr.Url), tr.Url);
            int merged = 0, missing = 0;
            foreach (var st in f.Stats.Values)
            {
                if (!urlOf.TryGetValue(MixState.Key(st.Url), out var url)) { missing++; continue; }
                if (!t.Stats.TryGetValue(url, out var mine))
                    t.Stats[url] = mine = new Stat { Url = url, Title = st.Title, Artist = st.Artist, Album = st.Album };
                mine.Plays += st.Plays;
                mine.Skips += st.Skips;
                mine.Ups += st.Ups;
                merged++;
            }
            SaveStats(t);
            done.Add(from);
            WriteFile(donePath, string.Join("\n", done) + "\n");
            return new(200, $"{to}: merged stats of {merged} recordings from {from}" + (missing > 0 ? $"; {missing} not on {to}, skipped" : ""));
        }
        finally { gate.Release(); }
    }

    /// <summary>POST /playlist/to/tracks-from/from: to's tracks become from's in one step, then from
    /// is deleted (a big list uploaded in chunks to a staging station swaps in whole). Like a
    /// replace: to keeps its stats, color and hidden flag; the new list starts after the current song.</summary>
    public async Task<Change?> TracksFrom(string to, string from)
    {
        int n;
        await gate.WaitAsync();
        try
        {
            if (!stations.TryGetValue(to, out var t) || !stations.TryGetValue(from, out var f)) return null;
            if (t == f) return new(400, "a station can't take its own tracks");
            if (NotAPlaylist(t) is { } k1) return new(400, $"{to} is {k1} station");
            if (NotAPlaylist(f) is { } k2) return new(400, $"{from} is {k2} station");
            t.Tracks = f.Tracks;
            n = t.Tracks.Count;
            SetPos(t, 0);
            SetPlaying(t, -1);
            Save(t);
            await audio.Flush(t.Name, false);   // drop downloaded-ahead tracks of the old list
        }
        finally { gate.Release(); }
        await Delete(from);
        return new(200, $"{to}: replaced with {from}'s {n} tracks; {from} deleted");
    }

    public async Task<bool> Delete(string name)
    {
        await gate.WaitAsync();
        try
        {
            if (!stations.Remove(name)) return false;
            foreach (var ext in new[] { ".json", ".pos", ".playing", ".stats.json", ".history.json", ".merged" })
            {
                try { File.Delete(FilePath(name, ext)); }
                catch (Exception e) { log.LogWarning("Can't delete {Name}{Ext}: {Message}", name, ext, e.Message); }
            }
            log.LogInformation("Station {Name}: deleted", name);
        }
        finally { gate.Release(); }
        await audio.Delete(name);
        return true;
    }
}

using System.Text.Json;

namespace Radio.Api;

/// <summary>Limits for show stations (README > Shows), separate from visitor stations.</summary>
public sealed record ShowRules(int MaxAlive = 20, int PerIpPerHour = 10, double StartSeconds = 600, double IdleSeconds = 300);

/// <summary>Which show a show station plays. Saved with the station.</summary>
public sealed record ShowInfo(DateTimeOffset Created, string Artist, string Album) : Swept(Created);

/// <summary>One show in the pool: GET /shows/recent, /shows/list, /shows/random. Date: from its name,
/// "2026-11-22" ("Charlotte-11-22-26"), "1971" ("1971 Demos"), or null; the order they come in is
/// the order they were added (newest first).</summary>
public sealed record ShowEntry(string Artist, string Album, int Tracks, string? Date);

/// <summary>POST /show body: {"artist", "album"}, exactly as /shows lists them (case ignored).</summary>
public sealed record ShowPost(string Artist, string Album);

// A show is the pool's tracks with one artist + album, in pool order. The pool is uploaded newest show
// first, each show's tracks in playing order (radio-refresh), so "recent" and track order are free.
public sealed partial class StationStore
{
    public const int RecentShows = 30;
    public ShowRules ShowLimits { get; set; } = new();
    readonly Dictionary<string, List<DateTimeOffset>> showsByIp = [];
    (List<Track> Tracks, List<ShowEntry> List)? showCache;

    public static ShowPost ParseShow(string body)
    {
        try
        {
            using var doc = JsonDocument.Parse(body);
            var r = doc.RootElement;
            if (r.ValueKind != JsonValueKind.Object) throw new FormatException("expected an object");
            var artist = Str(r, "artist")?.Trim() ?? "";
            var album = Str(r, "album")?.Trim() ?? "";
            if (artist == "" || album == "") throw new FormatException("artist and album are required");
            return new(artist, album);
        }
        catch (JsonException e) { throw new FormatException("not JSON: " + e.Message); }
    }

    static bool Same(string? a, string? b) => string.Equals(a, b, StringComparison.OrdinalIgnoreCase);

    Station? ShowPool() =>
        Visitors.Pool != "" && stations.TryGetValue(Visitors.Pool, out var p) && p.Mix is null && !p.Live && !p.Broadcast ? p : null;

    // Caller holds the gate. Every show, newest first; rebuilt only when the pool's list changes.
    List<ShowEntry>? ShowList()
    {
        if (ShowPool() is not { } pool) return null;
        if (showCache is { } c && ReferenceEquals(c.Tracks, pool.Tracks)) return c.List;
        var list = new List<ShowEntry>();
        var at = new Dictionary<(string, string), int>();
        foreach (var t in pool.Tracks)
        {
            if (string.IsNullOrWhiteSpace(t.Artist) || string.IsNullOrWhiteSpace(t.Album)) continue;
            var k = (t.Artist.ToLowerInvariant(), t.Album.ToLowerInvariant());
            if (at.TryGetValue(k, out var i)) list[i] = list[i] with { Tracks = list[i].Tracks + 1 };
            else { at[k] = list.Count; list.Add(new(t.Artist, t.Album, 1, MixYear.DateFromAlbum(t.Album))); }
        }
        showCache = (pool.Tracks, list);
        return list;
    }

    /// <summary>GET /shows/recent (artist null) or GET /shows?artist=: newest first; null = no pool.</summary>
    public async Task<List<ShowEntry>?> Shows(string? artist)
    {
        await gate.WaitAsync();
        try
        {
            if (ShowList() is not { } all) return null;
            return artist is null ? [.. all.Take(RecentShows)] : [.. all.Where(e => Same(e.Artist, artist))];
        }
        finally { gate.Release(); }
    }

    /// <summary>GET /shows/random[?artist=]: any one show (of that artist), to look at before playing it.
    /// Off = no pool; Show = null when the artist has none.</summary>
    public async Task<(bool Off, ShowEntry? Show)> RandomShow(string? artist)
    {
        await gate.WaitAsync();
        try
        {
            if (ShowList() is not { } all) return (true, null);
            var from = artist is null ? all : [.. all.Where(e => Same(e.Artist, artist))];
            return (false, from.Count == 0 ? null : from[Random.Shared.Next(from.Count)]);
        }
        finally { gate.Release(); }
    }

    /// <summary>POST /show: the show's station, shared by everyone who opens it. Playing: you join it
    /// where it is (200). Ended: back to its first song for everyone (200). None yet: made (201), named
    /// by the show so a reopened show gets its old name back when it's free.</summary>
    public async Task<VisitorResult> OpenShow(ShowPost p, string ip)
    {
        await gate.WaitAsync();
        try
        {
            var now = time.GetUtcNow();
            if (ShowList() is not { } all || ShowPool() is not { } pool) return new(503, "shows are off");
            if (all.FirstOrDefault(e => Same(e.Artist, p.Artist) && Same(e.Album, p.Album)) is not { } show)
                return new(404, "no such show");
            if (stations.Values.FirstOrDefault(s => s.Show is { } x && Same(x.Artist, show.Artist) && Same(x.Album, show.Album)) is { } on)
            {
                if (on.Pos < on.Tracks.Count) return new(200, $"{on.Name}: playing", on.Name);
                SetPos(on, 0);
                SetPlaying(on, -1);
                await audio.Flush(on.Name, false);
                return new(200, $"{on.Name}: from the top", on.Name);
            }
            if (stations.Values.Count(s => s.Show is not null) >= ShowLimits.MaxAlive)
                return new(429, "Too many shows playing right now, try again later.");
            var recent = showsByIp.TryGetValue(ip, out var l) ? l : showsByIp[ip] = [];
            recent.RemoveAll(t => now - t >= TimeSpan.FromHours(1));
            if (recent.Count >= ShowLimits.PerIpPerHour) return new(429, "Too many new shows from here, try again later.");

            var name = "";
            for (var i = 0; i < 50 && (name == "" || stations.ContainsKey(name)); i++)
                name = NameGen.For($"{show.Artist.ToLowerInvariant()}\n{show.Album.ToLowerInvariant()}\n{i}");
            if (stations.ContainsKey(name)) return new(503, "no free station name, try again");

            var s = new Station
            {
                Name = name, Color = RandomColor(), Hidden = true,
                Tracks = [.. pool.Tracks.Where(t => Same(t.Artist, show.Artist) && Same(t.Album, show.Album))],
                Show = new ShowInfo(now, show.Artist, show.Album),
            };
            stations[name] = s;
            recent.Add(now);
            Save(s);
            await audio.Ensure(name, false);
            log.LogInformation("Show station {Name}: {Artist} {Album} ({Ip})", name, show.Artist, show.Album, ip);
            return new(201, $"{name}: created", name);
        }
        finally { gate.Release(); }
    }

    ShowInfo? ReadShow(string json) => ReadSwept<ShowInfo>(json, "show");
}

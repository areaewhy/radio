using System.Text.RegularExpressions;

namespace Radio.Api;

/// <summary>A mix station's filter. It owns no tracks: every Next() picks from the other
/// stations' current lists. Stations null/empty = all eligible; years inclusive, either end open.
/// Tags null/empty = no tag filter, else a track needs at least one of them. Artists null/empty =
/// any, else the track's artist is one of them (exact, case-insensitive; no regex).
/// Balance: null = a source station uniformly, then a track. 0..1 = an artist (across all sources)
/// with weight tracks^(1 - balance), then one of their tracks: 0 = per track (big artists dominate),
/// 1 = every artist equal, 0.5 = square root. Independent draws: an artist may repeat.
/// BalanceBy: null/"artist", or "album" (artist + album: each show weighted by its track count the same way).</summary>
public sealed record MixSpec(
    List<string>? Stations, int? MinYear, int? MaxYear, string? Artist, string? Album, string? Title,
    List<string>? Tags = null, List<string>? Artists = null, double? Balance = null, string? BalanceBy = null);

public static partial class MixYear
{
    // Month-day-year anywhere; the last one wins: "London-05-24-75", "Berkeley-04-29-76-FULL", "MSG-01-18-2003".
    [GeneratedRegex(@"(?<!\d)(\d{1,2})-(\d{1,2})-(\d{4}|\d{2})(?!\d)", RegexOptions.RightToLeft)] private static partial Regex DateRx();
    [GeneratedRegex(@"^(\d{4})(?!\d)")] private static partial Regex Leading4Rx();
    [GeneratedRegex(@"^(\d{2})(?:\s|s)")] private static partial Regex Leading2Rx();

    /// <summary>Year of a recording from its album title: "London-05-24-75", "Berkeley-04-29-76-FULL" -> 1975 /
    /// 1976, "1971 Demos" -> 1971, "73 Soundboards" / "70s Demos" -> 1973 / 1970. null = unknown.</summary>
    public static int? FromAlbum(string? album)
    {
        if (string.IsNullOrEmpty(album)) return null;
        if (DateRx().Match(album) is { Success: true } t) return Year(t.Groups[3].Value);
        if (Leading4Rx().Match(album) is { Success: true } f) return int.Parse(f.Groups[1].Value);
        if (Leading2Rx().Match(album) is { Success: true } l) return TwoDigit(l.Groups[1].Value);
        return null;
    }

    /// <summary>A show's date from its album title, as far as it says: "London-05-24-75" -> "1975-05-24",
    /// "1971 Demos" -> "1971", nothing -> null. Same years as FromAlbum.</summary>
    public static string? DateFromAlbum(string? album)
    {
        if (string.IsNullOrEmpty(album)) return null;
        if (DateRx().Match(album) is { Success: true } m
            && int.Parse(m.Groups[1].Value) is var mo and >= 1 and <= 12 && int.Parse(m.Groups[2].Value) is var d and >= 1 and <= 31)
            return $"{Year(m.Groups[3].Value)}-{mo:00}-{d:00}";
        return FromAlbum(album)?.ToString();
    }

    static int Year(string y) => y.Length == 4 ? int.Parse(y) : TwoDigit(y);

    static int TwoDigit(string yy) { var n = int.Parse(yy); return n >= 50 ? 1900 + n : 2000 + n; }
}

/// <summary>Runtime side of a mix station: compiled filters and what it recently handed out.</summary>
public sealed class MixState
{
    public const int RecentMax = 200;
    static readonly TimeSpan Timeout = TimeSpan.FromMilliseconds(100);

    public MixSpec Spec { get; private set; }
    Regex? artist, album, title;
    HashSet<string>? tags, artists;
    /// <summary>Track count cached against the sources (see StationStore.MixMatchCount).</summary>
    public (int Sig, int Count)? CountCache { get; set; }
    public DateTimeOffset CountedAt { get; set; }
    readonly Queue<string> recent = new();
    readonly Dictionary<string, string> sourceOf = [];   // url -> source station name
    public string LastSource { get; set; } = "";


    public MixState(MixSpec spec) { Spec = spec; Compile(); }

    /// <summary>Throws ArgumentException on a bad pattern.</summary>
    public static void Validate(MixSpec spec)
    {
        _ = Rx(spec.Artist); _ = Rx(spec.Album); _ = Rx(spec.Title);
    }

    static Regex? Rx(string? p) => string.IsNullOrEmpty(p) ? null : new Regex(p, RegexOptions.None, Timeout);

    void Compile()
    {
        artist = Rx(Spec.Artist); album = Rx(Spec.Album); title = Rx(Spec.Title);
        tags = Spec.Tags is { Count: > 0 } l ? new(l, StringComparer.OrdinalIgnoreCase) : null;
        artists = Spec.Artists is { Count: > 0 } a ? new(a, StringComparer.OrdinalIgnoreCase) : null;
        CountCache = null;
    }

    public void Set(MixSpec spec) { Spec = spec; Compile(); }

    static bool Is(Regex? r, string? v)
    {
        if (r is null) return true;
        try { return r.IsMatch(v ?? ""); }
        catch (RegexMatchTimeoutException) { return false; }
    }

    public bool Matches(Track t)
    {
        if (tags is not null && (t.Tags is null || !t.Tags.Any(tags.Contains))) return false;
        if (artists is not null && !artists.Contains(t.Artist ?? "")) return false;
        if (!Is(artist, t.Artist) || !Is(album, t.Album) || !Is(title, t.Title)) return false;
        if (Spec.MinYear is null && Spec.MaxYear is null) return true;
        var y = MixYear.FromAlbum(t.Album);
        return y is { } v && (Spec.MinYear is not { } lo || v >= lo) && (Spec.MaxYear is not { } hi || v <= hi);
    }

    /// <summary>Same recording, whatever the spelling: "https://www.a.com/x%20y.mp3" and
    /// "http://a.com/x y.mp3" share a key (scheme and "www." dropped, host lowercased, unescaped).</summary>
    public static string Key(string url)
    {
        var i = url.IndexOf("://", StringComparison.Ordinal);
        var rest = i < 0 ? url : url[(i + 3)..];
        var slash = rest.IndexOf('/');
        var host = (slash < 0 ? rest : rest[..slash]).ToLowerInvariant();
        if (host.StartsWith("www.", StringComparison.Ordinal)) host = host[4..];
        var path = slash < 0 ? "" : rest[slash..];
        return host + Uri.UnescapeDataString(path);
    }

    public bool IsRecent(string url) => sourceOf.ContainsKey(Key(url));

    public string? SourceOf(string url) => sourceOf.GetValueOrDefault(Key(url));

    public void Remember(string url, string source)
    {
        url = Key(url);
        recent.Enqueue(url);
        sourceOf[url] = source;
        LastSource = source;
        while (recent.Count > RecentMax)
        {
            var old = recent.Dequeue();
            if (!recent.Contains(old)) sourceOf.Remove(old);
        }
    }
}

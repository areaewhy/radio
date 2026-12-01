using System.Text.Json;

namespace Radio.Api;

public sealed record Track(string Url, string? Title = null, string? Artist = null, string? Album = null);

/// <summary>Per-recording vote history. plays = times it started with someone listening;
/// skips = consensus skips. Same file format as the Liquidsoap version.</summary>
public sealed class Stat
{
    public string Url { get; set; } = "";
    public string Title { get; set; } = "";
    public string Artist { get; set; } = "";
    public string Album { get; set; } = "";
    public int Plays { get; set; }
    public int Skips { get; set; }
    public int Ups { get; set; }

    /// <summary>Played 3+ times and skipped on more than half of them: always passed over.</summary>
    public bool AutoSkip => Plays >= 3 && 2 * Skips > Plays;
}

public sealed record TitleArtist(string Title, string Artist);

public sealed record AudioNow(string Url, string Title, string Artist, string Album);

/// <summary>What the audio engine reports for one station (GET /internal/status).</summary>
public sealed record AudioStatus(
    string Name, bool Broadcast, int Listeners, bool Playing, double Elapsed, double Duration,
    bool OnAir, AudioNow Now, TitleArtist Previous, List<TitleArtist> Next)
{
    public static AudioStatus Idle(string name, bool broadcast) => new(
        name, broadcast, 0, false, -1, -1, false, new AudioNow("", "", "", ""),
        new TitleArtist("", ""), []);
}

/// <summary>Body of POST /playlist (a bare array means the station "main").</summary>
public sealed record PlaylistPost(
    string Name, string Color, List<Track> Tracks, bool Live, int Start,
    List<Track>? Fallback, bool Broadcast, MixSpec? Mix = null);

public static class Json
{
    /// <summary>snake_case: on_air, can_skip, ... (the pages and jellytune read these names).</summary>
    public static readonly JsonSerializerOptions Options = new(JsonSerializerDefaults.Web)
    {
        PropertyNamingPolicy = JsonNamingPolicy.SnakeCaseLower,
        PropertyNameCaseInsensitive = true,
    };
}

using System.Text.Json;

namespace Radio.Api;

/// <summary>Tags: optional labels set when the playlist is built (tools/enrich.cs), e.g.
/// "song:firth-of-fifth", "album:foxtrot"; mix stations can filter on them.</summary>
public sealed record Track(string Url, string? Title = null, string? Artist = null, string? Album = null,
    List<string>? Tags = null);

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

/// <summary>One song a station started (GET /history/name). Listeners = how many heard its start.</summary>
public sealed record Played(DateTimeOffset At, string Title, string Artist, string Album, int Listeners);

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

/// <summary>Body of POST /playlist (a bare array means the station "main"). Position (seconds
/// into the start song) and Playing: a live station's client clock (see Sync). Hidden: kept off
/// /stations and out of mixes that don't name it (a source for one mix only).</summary>
public sealed record PlaylistPost(
    string Name, string Color, List<Track> Tracks, bool Live, int Start,
    List<Track>? Fallback, bool Broadcast, MixSpec? Mix = null,
    double? Position = null, bool? Playing = null, bool Hidden = false);

/// <summary>POST /playlist/name/sync: where the live client is now. Url (optional) = the start
/// song's url, so a queue that differs from the client's is noticed.</summary>
public sealed record SyncPost(int Start, double Position, bool Playing, string? Url);

/// <summary>What the engine gets from /internal/next. CueIn: seconds to start into the track
/// (a string: it becomes Liquidsoap's liq_cue_in metadata as is); null = from the top.</summary>
public sealed record NextTrack(string Url, string? Title, string? Artist, string? Album, string? CueIn = null)
{
    public static NextTrack Of(Track t, string? cueIn = null) => new(t.Url, t.Title, t.Artist, t.Album, cueIn);
}

public static class Json
{
    /// <summary>snake_case: on_air, can_skip, ... (the pages and jellytune read these names).</summary>
    public static readonly JsonSerializerOptions Options = new(JsonSerializerDefaults.Web)
    {
        PropertyNamingPolicy = JsonNamingPolicy.SnakeCaseLower,
        PropertyNameCaseInsensitive = true,
    };
}

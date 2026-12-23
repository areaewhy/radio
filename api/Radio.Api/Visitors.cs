using System.Text.Json;

namespace Radio.Api;

/// <summary>Random station names for visitor stations: "velvet-thunder-42" (adjective-noun-NN,
/// 48 x 48 x 90 = ~207k combinations). Every word is lowercase a-z, so the result is a valid station name.</summary>
public static class NameGen
{
    static readonly string[] Adjectives = ["amber", "bold", "brave", "bright", "cosmic", "crimson", "crystal",
        "dusty", "electric", "fuzzy", "gentle", "golden", "groovy", "hazy", "hidden", "humble", "indigo",
        "jolly", "lazy", "lucky", "lunar", "mellow", "midnight", "misty", "neon", "noisy", "olive", "plaid",
        "purple", "quiet", "rapid", "restless", "rusty", "scarlet", "silver", "sleepy", "smoky", "solar",
        "sonic", "stormy", "sunny", "swift", "velvet", "wandering", "wild", "winding", "wooden", "zesty"];
    static readonly string[] Nouns = ["anthem", "arcade", "ballad", "banjo", "beacon", "canyon", "cassette",
        "comet", "coyote", "drum", "echo", "falcon", "fiddle", "garden", "guitar", "harbor", "highway",
        "jukebox", "lantern", "meadow", "melody", "meteor", "mirror", "motel", "needle", "orbit", "piano",
        "prairie", "quasar", "railroad", "record", "river", "rocket", "saloon", "signal", "sparrow", "speaker",
        "static", "thunder", "tiger", "trumpet", "tunnel", "vinyl", "voyage", "walrus", "wave", "willow", "zephyr"];

    public static string Next(Random r) =>
        $"{Adjectives[r.Next(Adjectives.Length)]}-{Nouns[r.Next(Nouns.Length)]}-{r.Next(10, 100)}";

    /// <summary>The same name every time for the same text (a show's artist + album): the words are
    /// picked by its SHA-256, so it doesn't depend on Random's algorithm.</summary>
    public static string For(string text)
    {
        var h = System.Security.Cryptography.SHA256.HashData(System.Text.Encoding.UTF8.GetBytes(text));
        return $"{Adjectives[BitConverter.ToUInt16(h, 0) % Adjectives.Length]}-{Nouns[BitConverter.ToUInt16(h, 2) % Nouns.Length]}-{10 + BitConverter.ToUInt16(h, 4) % 90}";
    }
}

/// <summary>Limits for visitor stations (README > Visitor stations). Pool = the hidden playlist
/// station visitors pick from; empty or missing = visitor stations are off.</summary>
public sealed record VisitorRules(
    string Pool = "andymp3-all", int MaxAlive = 20, int PerIpPerHour = 3, int MaxArtists = 50,
    double StartSeconds = 600, double IdleSeconds = 300);

/// <summary>A station made on demand and deleted when nobody listens (visitor and show stations).
/// Heard/LastHeard are runtime only: after a restart the station gets a fresh idle window.</summary>
public abstract record Swept(DateTimeOffset Created)
{
    [System.Text.Json.Serialization.JsonIgnore] public bool Heard { get; set; }
    [System.Text.Json.Serialization.JsonIgnore] public DateTimeOffset LastHeard { get; set; }
}

/// <summary>Who made a visitor station and when. Saved with the station.</summary>
public sealed record VisitorInfo(DateTimeOffset Created, string Session, string Ip) : Swept(Created)
{
    [System.Text.Json.Serialization.JsonIgnore] public DateTimeOffset Updated { get; set; }
}

/// <summary>POST /visitor body: {"session", "artists": [...], "years"?: [min|null, max|null],
/// "balance"?: 0..1 (0 = per track, 1 = every artist equal; see MixSpec)}.</summary>
public sealed record VisitorPost(string Session, List<string> Artists, int? MinYear, int? MaxYear, double? Balance = null);

public sealed record ArtistCount(string Name, int Tracks);

/// <summary>Result of POST /visitor. Name: the new station, or (409) the caller's existing one.</summary>
public sealed record VisitorResult(int Code, string Message, string? Name = null);

public sealed partial class StationStore
{
    public VisitorRules Visitors { get; set; } = new();
    readonly Dictionary<string, List<DateTimeOffset>> createsByIp = [];
    (Station Pool, int Sig, List<ArtistCount> List)? artistCache;

    public static VisitorPost ParseVisitor(string body)
    {
        JsonDocument doc;
        try { doc = JsonDocument.Parse(body); }
        catch (JsonException e) { throw new FormatException("not JSON: " + e.Message); }
        using (doc)
        {
            var r = doc.RootElement;
            if (r.ValueKind != JsonValueKind.Object) throw new FormatException("expected an object");
            var session = Str(r, "session") ?? "";
            if (!SessionRx().IsMatch(session)) throw new FormatException("session is required");
            if (!Has(r, "artists") || r.GetProperty("artists") is not { ValueKind: JsonValueKind.Array } a
                || a.EnumerateArray().Any(e => e.ValueKind != JsonValueKind.String))
                throw new FormatException("artists must be an array of names");
            var artists = a.EnumerateArray().Select(e => e.GetString()!.Trim()).Where(n => n != "")
                .Distinct(StringComparer.OrdinalIgnoreCase).ToList();
            if (artists.Count == 0) throw new FormatException("pick at least one artist");
            int? lo = null, hi = null;
            if (Has(r, "years"))
            {
                var y = r.GetProperty("years");
                if (y.ValueKind != JsonValueKind.Array || y.GetArrayLength() != 2)
                    throw new FormatException("years must be [min, max] (either may be null)");
                lo = Year(y[0]);
                hi = Year(y[1]);
                if (lo > hi) throw new FormatException("years: min is after max");
            }
            return new(session, artists, lo, hi, Balance(r, "balance"));
        }

        static int? Year(JsonElement e) => e.ValueKind == JsonValueKind.Null ? null
            : e.ValueKind == JsonValueKind.Number && e.TryGetInt32(out var v) && v is >= 1900 and <= 2100 ? v
            : throw new FormatException("years must be between 1900 and 2100, or null");
    }

    /// <summary>The pool's artists and track counts, by name; null = visitor stations are off.</summary>
    public async Task<List<ArtistCount>?> VisitorArtists()
    {
        await gate.WaitAsync();
        try { return Artists(); }
        finally { gate.Release(); }
    }

    // Caller holds the gate. Recomputed only when the pool changes (another station or more tracks).
    List<ArtistCount>? Artists()
    {
        if (Visitors.Pool == "" || !stations.TryGetValue(Visitors.Pool, out var pool) || pool.Mix is not null
            || pool.Live || pool.Broadcast) return null;
        if (artistCache is { } c && c.Pool == pool && c.Sig == pool.Tracks.Count) return c.List;
        var list = pool.Tracks.Where(t => !string.IsNullOrWhiteSpace(t.Artist))
            .GroupBy(t => t.Artist!, StringComparer.OrdinalIgnoreCase)
            .Select(g => new ArtistCount(g.Key, g.Count()))
            .OrderBy(a => a.Name, StringComparer.OrdinalIgnoreCase).ToList();
        artistCache = (pool, pool.Tracks.Count, list);
        return list;
    }

    /// <summary>POST /visitor: a hidden mix of the pool, filtered to exact artist names (+ years).
    /// No URLs or regexes from the caller. 1 alive per session, MaxAlive in all, PerIpPerHour.</summary>
    public async Task<VisitorResult> CreateVisitor(VisitorPost p, string ip)
    {
        await gate.WaitAsync();
        try
        {
            var now = time.GetUtcNow();
            if (Artists() is not { } known) return new(503, "visitor stations are off");
            if (p.Artists.Count > Visitors.MaxArtists) return new(400, $"pick at most {Visitors.MaxArtists} artists");
            var byName = known.ToDictionary(a => a.Name, a => a.Name, StringComparer.OrdinalIgnoreCase);
            var unknown = p.Artists.Where(a => !byName.ContainsKey(a)).ToList();
            if (unknown.Count > 0) return new(400, "unknown artist: " + string.Join(", ", unknown.Take(5)));

            var spec = new MixSpec([Visitors.Pool], p.MinYear, p.MaxYear, null, null, null,
                Artists: [.. p.Artists.Select(a => byName[a])], Balance: p.Balance);
            var visitors = stations.Values.Where(s => s.Visitor is not null).ToList();
            if (visitors.FirstOrDefault(s => s.Visitor!.Session == p.Session) is { } mine)
            {
                // Update in place: the shared link keeps working; timers and IP count unchanged.
                if (now - mine.Visitor!.Updated < TimeSpan.FromSeconds(10))
                    return new(429, "Just updated, try again in a few seconds.", mine.Name);
                mine.Visitor.Updated = now;
                mine.Mix!.Set(spec);
                Save(mine);
                await audio.Flush(mine.Name, false);   // drop downloaded-ahead songs picked by the old filter
                return new(200, $"{mine.Name}: updated", mine.Name);
            }
            if (visitors.Count >= Visitors.MaxAlive) return new(429, "Too many stations right now, try again later.");
            var recent = createsByIp.TryGetValue(ip, out var l) ? l : createsByIp[ip] = [];
            recent.RemoveAll(t => now - t >= TimeSpan.FromHours(1));
            if (recent.Count >= Visitors.PerIpPerHour) return new(429, "Too many new stations from here, try again later.");

            var name = "";
            for (var i = 0; i < 50 && (name == "" || stations.ContainsKey(name)); i++) name = NameGen.Next(Random.Shared);
            if (stations.ContainsKey(name)) return new(503, "no free station name, try again");

            var s = new Station
            {
                Name = name, Color = RandomColor(), Hidden = true,
                Mix = new MixState(spec),
                Visitor = new VisitorInfo(now, p.Session, ip) { Updated = now },
            };
            stations[name] = s;
            recent.Add(now);
            Save(s);
            await audio.Ensure(name, false);
            log.LogInformation("Visitor station {Name}: {Artists} ({Ip})", name, string.Join(", ", s.Mix.Spec.Artists!), ip);
            return new(201, $"{name}: created", name);
        }
        finally { gate.Release(); }
    }

    /// <summary>This session's visitor station and its choices (for the builder form); null if none.</summary>
    public async Task<object?> MyVisitor(string session)
    {
        await gate.WaitAsync();
        try
        {
            var s = stations.Values.FirstOrDefault(x => x.Visitor?.Session == session);
            if (s?.Mix?.Spec is not { } m) return null;
            return new { name = s.Name, artists = m.Artists ?? [], years = new[] { m.MinYear, m.MaxYear }, balance = m.Balance };
        }
        finally { gate.Release(); }
    }

    /// <summary>Deletes visitor and show stations nobody tuned in to within StartSeconds of creation,
    /// or nobody has listened to for IdleSeconds. running = the engine's status (null: engine down, skip).</summary>
    public async Task<List<string>> SweepVisitors(List<AudioStatus>? running)
    {
        if (running is null) return [];
        var gone = new List<string>();
        await gate.WaitAsync();
        try
        {
            var now = time.GetUtcNow();
            foreach (var s in stations.Values)
            {
                Swept? v = s.Visitor is not null ? s.Visitor : s.Show;
                if (v is null) continue;
                var (start, idle) = s.Show is not null ? (ShowLimits.StartSeconds, ShowLimits.IdleSeconds)
                    : (Visitors.StartSeconds, Visitors.IdleSeconds);
                if ((running.FirstOrDefault(a => a.Name == s.Name)?.Listeners ?? 0) > 0)
                {
                    v.Heard = true;
                    v.LastHeard = now;
                }
                else if (v.Heard ? (now - v.LastHeard).TotalSeconds >= idle : (now - v.Created).TotalSeconds >= start)
                    gone.Add(s.Name);
            }
        }
        finally { gate.Release(); }
        foreach (var n in gone)
        {
            log.LogInformation("Station {Name}: made on demand, nobody listening, deleting", n);
            await Delete(n);
        }
        return gone;
    }

    /// <summary>The "visitor" (or "show") object of a saved station file, null if absent. A station
    /// loaded after a restart counts as heard now, so it gets a full idle window.</summary>
    VisitorInfo? ReadVisitor(string json) => ReadSwept<VisitorInfo>(json, "visitor");

    T? ReadSwept<T>(string json, string prop) where T : Swept
    {
        try
        {
            using var doc = JsonDocument.Parse(json);
            if (!doc.RootElement.TryGetProperty(prop, out var v) || v.ValueKind != JsonValueKind.Object) return null;
            var info = v.Deserialize<T>(Json.Options);
            if (info is not null) { info.Heard = true; info.LastHeard = time.GetUtcNow(); }
            return info;
        }
        catch (JsonException) { return null; }
    }
}

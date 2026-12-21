// Enrich: tags a playlist file in place, before it is pushed, from band rules files (run from the repo root):
//   dotnet run tools/enrich.cs -- rush.json Rush
//   dotnet run tools/enrich.cs -- roger-waters.json "Roger Waters" "Pink Floyd"
//   dotnet run tools/enrich.cs -- steve-hackett.json "Steve Hackett" tags/genesis.json
// Each band is tags/<slug>.json (or a .json path). A missing file is built from MusicBrainz first:
// every studio album (release group of type Album, no secondary type but Soundtrack: no live,
// compilation...) with the songs of its earliest official release; "(...)" / "[...]" title suffixes
// dropped, a song already on an earlier album skipped, generic titles (Intro, Untitled...) dropped.
// "Band=<mbid>" picks the MusicBrainz artist; else the best exact-name search hit (printed: check it).
// Existing files are never replaced (hand-added aliases live there): delete one to rebuild it.
// MusicBrainz allows 1 request a second: https://musicbrainz.org/doc/MusicBrainz_API/Rate_Limiting
// Rules from several bands: on equal-length song names the first band listed wins.
// Each track whose title is a song in the rules gets "song:<slug>", "album:<slug>" and
// "album-year:<year>"; earlier tags of those three kinds are replaced, other tags are kept.
// Prints counts and the most common untagged titles (to grow the alias lists).
// Title matching: case-insensitive, at the start of the title, after an optional track number
// and "The"/"A"; separators [space - _ . ,], apostrophes optional, "and" = "&" = "'n'"; the next
// character can't be a letter, digit or apostrophe ("It" doesn't match "It's"). Titles with
// "story" are spoken intros and are skipped. Longest song name wins ("Rhayader Goes to Town"
// over "Rhayader"). Aliases in the rules are extra .NET regexes, matched the same way.
using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;

if (args.Length < 2) { Console.Error.WriteLine("usage: dotnet run tools/enrich.cs -- <playlist.json> <band>[=<mbid>]|<rules.json> ..."); return 1; }
var playlistPath = args[0];

var songs = new List<(Regex Rx, int Len, string[] Tags)>();
foreach (var band in args[1..])
{
    var rulesPath = band;
    if (!band.EndsWith(".json", StringComparison.OrdinalIgnoreCase))
    {
        var name = band.Split('=')[0];
        rulesPath = Path.Combine("tags", Slug(name) + ".json");
        if (!File.Exists(rulesPath)) await MusicBrainz.Build(name, band.Contains('=') ? band.Split('=')[1] : null, rulesPath);
    }
    foreach (var a in JsonNode.Parse(File.ReadAllText(rulesPath))!["albums"]!.AsArray())
    {
        var album = a!["album"]!.GetValue<string>();
        var year = a["year"]!.GetValue<int>();
        foreach (var (song, aliases) in a["songs"]!.AsObject())
        {
            string[] tags = [$"song:{Slug(song)}", $"album:{Slug(album)}", $"album-year:{year}"];
            foreach (var p in aliases!.AsArray().Select(x => x!.GetValue<string>()).Prepend(Pat(song)))
                songs.Add((Anchor(p), p.Length, tags));
        }
    }
}
songs = [.. songs.OrderByDescending(s => s.Len)];

var root = JsonNode.Parse(File.ReadAllText(playlistPath))!.AsArray();
int tagged = 0;
var missed = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
foreach (var t in root.Select(n => n!.AsObject()))
{
    var title = t["title"]?.GetValue<string>() ?? "";
    var keep = (t["tags"]?.AsArray().Select(x => x!.GetValue<string>()) ?? [])
        .Where(x => !x.StartsWith("song:") && !x.StartsWith("album:") && !x.StartsWith("album-year:")).ToList();
    var hit = StoryRx().IsMatch(title) ? null : songs.FirstOrDefault(s => s.Rx.IsMatch(title)).Tags;
    if (hit is not null) { keep.AddRange(hit); tagged++; }
    else missed[title] = missed.GetValueOrDefault(title) + 1;
    if (keep.Count > 0) t["tags"] = new JsonArray([.. keep.Select(x => JsonValue.Create(x))]);
    else t.Remove("tags");
}
File.WriteAllText(playlistPath, root.ToJsonString(new JsonSerializerOptions
    { WriteIndented = true, Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping }));

Console.WriteLine($"{Path.GetFileName(playlistPath)}: {tagged}/{root.Count} tracks tagged ({100.0 * tagged / Math.Max(1, root.Count):0}%)");
Console.WriteLine("Most common untagged titles:");
foreach (var (title, n) in missed.OrderByDescending(m => m.Value).Take(25)) Console.WriteLine($"{n,5}  {title}");
return 0;

static string Slug(string s) => Regex.Replace(s.ToLowerInvariant().Replace("&", " and "), "[^a-z0-9]+", "-").Trim('-');

static Regex Anchor(string p) => new($@"(?i)^\W*(?:\d+\W+)?(?:(?:the|a)\s+)?(?:{p})(?![\w'’])");

// "Get 'Em Out by Friday" -> Get[\s\-_.,]+['’]?Em[\s\-_.,]+Out ...
static string Pat(string title)
{
    title = Regex.Replace(title, @"^(The|A) ", "").Trim('.');
    var words = Regex.Split(title, @"[\s\-,]+").Where(w => w != "").Select(w =>
        w.Equals("and", StringComparison.OrdinalIgnoreCase) || w is "&" or "'n'" or "'n" or "n'" ? "(?:and|&|['’]?n['’]?)"
        : Regex.Escape(w.TrimEnd('.')).Replace("'", "['’]?").Replace(@"\.", @"\.?"));
    return string.Join(@"[\s\-_.,]+", words);
}

partial class Program
{
    [GeneratedRegex(@"(?i)\bstor(?:y|ies)\b")] private static partial Regex StoryRx();
}

static class MusicBrainz
{
    static readonly HttpClient Http = new() { BaseAddress = new Uri("https://musicbrainz.org/ws/2/"), DefaultRequestHeaders = { { "User-Agent", "radio-enrich/1.0" } } };
    static DateTime last = DateTime.MinValue;

    public static async Task Build(string artist, string? mbid, string outPath)
    {
        if (mbid is null)
        {
            var hits = (await Get($"artist?query={Uri.EscapeDataString($"artist:\"{artist}\"")}&limit=10"))["artists"]!.AsArray();
            var hit = hits.FirstOrDefault(a => string.Equals((string?)a!["name"], artist, StringComparison.OrdinalIgnoreCase)) ?? hits[0]!;
            mbid = (string)hit["id"]!;
            Console.WriteLine($"{artist}: MusicBrainz artist {hit["name"]} ({hit["disambiguation"] ?? hit["country"]}) {mbid}");
        }
        var groups = new List<JsonNode>();
        for (int off = 0; ; off += 100)
        {
            var page = await Get($"release-group?artist={mbid}&type=album&limit=100&offset={off}");
            groups.AddRange(page["release-groups"]!.AsArray().Select(g => g!));
            if (off + 100 >= (int)page["release-group-count"]!) break;
        }
        var studio = groups
            .Where(g => (string?)g["primary-type"] == "Album" && g["secondary-types"]!.AsArray().All(t => (string?)t == "Soundtrack"))
            .Select(g => (Id: (string)g["id"]!, Title: (string)g["title"]!, Date: (string?)g["first-release-date"] ?? ""))
            .Where(g => g.Date.Length >= 4).OrderBy(g => g.Date).ToList();

        var seen = new HashSet<string>();
        var dropped = new SortedSet<string>();
        var albums = new JsonArray();
        foreach (var g in studio)
        {
            // The usual track list (the track count most releases share: no bonus tracks), earliest
            // first; a release whose track list MusicBrainz lacks is passed over.
            var rels = new List<JsonNode>();
            for (int off = 0; ; off += 100)
            {
                var page = await Get($"release?release-group={g.Id}&status=official&inc=media&limit=100&offset={off}");
                rels.AddRange(page["releases"]!.AsArray().Select(r => r!).Where(r => r["media"]!.AsArray().Count > 0));
                if (off + 100 >= (int)page["release-count"]!) break;
            }
            static int Count(JsonNode r) => r["media"]!.AsArray().Sum(m => (int?)m!["track-count"] ?? 0);
            var usual = rels.Where(r => Count(r) > 0).GroupBy(Count).OrderByDescending(c => c.Count()).ThenBy(c => c.Key).FirstOrDefault()?.Key;
            JsonNode? first = null;
            foreach (var r in rels.Where(r => Count(r) > 0).OrderBy(r => Count(r) == usual ? 0 : 1)
                .ThenBy(r => (string?)r["date"] is { Length: > 0 } d ? d : "9999").Take(3))
            {
                var full = await Get($"release/{(string)r["id"]!}?inc=recordings");
                if (full["media"]!.AsArray().Sum(m => m!["tracks"]?.AsArray().Count ?? 0) >= Count(r)) { first = full; break; }
            }
            if (first is null) { Console.WriteLine($"  no full track list: {g.Title}"); continue; }
            var songs = new JsonObject();
            foreach (var title in first["media"]!.AsArray().SelectMany(m => m!["tracks"]?.AsArray() ?? [])
                .SelectMany(t => ((string)t!["title"]!).Split(" / ")).Select(Clean))
            {
                if (title == "") continue;
                if (Regex.IsMatch(title, @"(?i)^(?:intro(?:duction)?|outro|interlude|untitled|reprise|prelude|overture|jam|medley|instrumental|hidden track|segue|tuning)$")) { dropped.Add(title); continue; }
                if (seen.Add(Regex.Replace(title.ToLowerInvariant().Replace("&", "and"), "[^a-z0-9]+", ""))) songs[title] = new JsonArray();
            }
            if (songs.Count > 0) albums.Add((JsonNode)new JsonObject { ["album"] = Clean(g.Title), ["year"] = int.Parse(g.Date[..4]), ["songs"] = songs });
        }
        var doc = new JsonObject
        {
            ["note"] = $"{artist} studio albums from MusicBrainz (tools/enrich.cs, artist {mbid}). songs: canonical title -> extra .NET regexes for bootleg spellings (case-insensitive, matched at the start of the title).",
            ["albums"] = albums,
        };
        File.WriteAllText(outPath, doc.ToJsonString(new JsonSerializerOptions { WriteIndented = true, Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping }) + "\n");
        Console.WriteLine($"{outPath}: {albums.Count} studio albums, {seen.Count} songs" + (dropped.Count > 0 ? $"; dropped generic: {string.Join(", ", dropped)}" : ""));
    }

    static async Task<JsonNode> Get(string path)
    {
        for (int tries = 0; ; tries++)
        {
            var wait = last.AddMilliseconds(1100) - DateTime.UtcNow;
            if (wait > TimeSpan.Zero) await Task.Delay(wait);
            last = DateTime.UtcNow;
            using var r = await Http.GetAsync(path + (path.Contains('?') ? "&" : "?") + "fmt=json");
            if ((int)r.StatusCode >= 500 && tries < 5) { await Task.Delay(3000 * (tries + 1)); continue; }
            r.EnsureSuccessStatusCode();
            return JsonNode.Parse(await r.Content.ReadAsStringAsync())!;
        }
    }

    // What a bootleg calls the song: "Hey Hey, My My (Into the Black)" -> "Hey Hey, My My",
    // "Another Brick in the Wall, Part 1" -> "Another Brick in the Wall", "Atom Heart Mother: a) ..." ->
    // "Atom Heart Mother", "In the Flesh?" -> "In the Flesh". Curly quotes and dashes made plain.
    static string Clean(string s)
    {
        s = s.Replace('’', '\'').Replace('‘', '\'').Replace('‐', '-').Replace('–', '-').Replace('—', '-');
        s = Regex.Replace(s, @"\s*[\(\[].*$", "");
        s = Regex.Replace(s, @"(?i),?\s+(?:parts?|pt\.?)\s+(?:[ivx]+|\d+)\b.*$", "");
        s = Regex.Replace(s, @":\s.*$", "");
        return s.Trim(' ', '.', '-', ':', '/', '?', '!', ',');
    }
}

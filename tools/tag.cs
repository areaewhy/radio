// Tags a playlist file from a band's rules file, in place, before it is pushed:
//   dotnet run tools/tag.cs -- genesis.json tags/genesis.json
// Each track whose title is a song in the rules gets "song:<slug>", "album:<slug>" and
// "album-year:<year>"; earlier tags of those three kinds are replaced, other tags are kept.
// Prints counts and the most common untagged titles (to grow the alias lists).
// Title matching: case-insensitive, at the start of the title, after an optional track number
// and "The"/"A"; separators [space - _ . ,], apostrophes optional, "and" = "&"; the next
// character can't be a letter, digit or apostrophe ("It" doesn't match "It's"). Titles with
// "story" are spoken intros and are skipped. Longest song name wins ("Rhayader Goes to Town"
// over "Rhayader"). Aliases in the rules are extra .NET regexes, matched the same way.
using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;

if (args.Length != 2) { Console.Error.WriteLine("usage: dotnet run tools/tag.cs -- <playlist.json> <rules.json>"); return 1; }
var (playlistPath, rulesPath) = (args[0], args[1]);

var songs = new List<(Regex Rx, int Len, string[] Tags)>();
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

Console.WriteLine($"{Path.GetFileName(playlistPath)}: {tagged}/{root.Count} tracks tagged");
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
        w.Equals("and", StringComparison.OrdinalIgnoreCase) || w == "&" ? "(?:and|&)"
        : Regex.Escape(w.TrimEnd('.')).Replace("'", "['’]?").Replace(@"\.", @"\.?"));
    return string.Join(@"[\s\-_.,]+", words);
}

partial class Program
{
    [GeneratedRegex(@"(?i)\bstor(?:y|ies)\b")] private static partial Regex StoryRx();
}

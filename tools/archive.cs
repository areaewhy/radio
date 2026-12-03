// Catalogs andymp3.com's archive: every artist (letters A-Z) and every show on each artist
// page, with whether the show is a green pick. No tracks are fetched.
//   dotnet run tools/archive.cs -- [-o archive.json] [--delay 1] [--letters ABC]
// Same calls the site's Archive.aspx makes: getArtists.aspx?q=<letter> (SID), then
// getArtistDetail.aspx?q=<path>&id=<PID> (PID). Waits --delay seconds between requests.
// Writes the file after each letter, so a stopped run keeps what it got.
// Output: [{ letter, id, path, name, url, shows: [{ id, name, green, color, rating }] }]
//   url = artist page for andymp3.py; color = show's <FONT color> (null if none);
//   green = color is #8AFB17; rating = "(8/10)" text without parens, null if missing.
#:property JsonSerializerIsReflectionEnabledByDefault=true
using System.Net;
using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.RegularExpressions;

var outPath = "archive.json";
var delay = TimeSpan.FromSeconds(1);
var letters = "ABCDEFGHIJKLMNOPQRSTUVWXYZ";
for (var i = 0; i < args.Length; i++)
    switch (args[i])
    {
        case "-o": outPath = args[++i]; break;
        case "--delay": delay = TimeSpan.FromSeconds(double.Parse(args[++i])); break;
        case "--letters": letters = args[++i].ToUpperInvariant(); break;
        default: Console.Error.WriteLine("usage: dotnet run tools/archive.cs -- [-o archive.json] [--delay 1] [--letters ABC]"); return 1;
    }

const string Base = "https://www.andymp3.com/music/";
const string Green = "#8AFB17";
using var http = new HttpClient { Timeout = TimeSpan.FromSeconds(60) };
http.DefaultRequestHeaders.UserAgent.ParseAdd("playlist-scraper/1.0");

var artistRx = new Regex(@"PID\((\d+),""([^""]+)""\);\s*CLASS=\w+>\+?\s*([^<]+)</A>", RegexOptions.IgnoreCase);
var showRx = new Regex(@"<a href=""[^""]*MP3\.aspx\?AL=Y&(?:amp;)?PID=(\d+)""[^>]*>(?:&nbsp;|\s)*(?:<font color=([^>\s]+)>)?([^<]+)(?:</font>)?\s*-?\s*(?:<span[^>]*>\(([^)]*)\)</span>)?", RegexOptions.IgnoreCase);

var all = new List<Artist>();
var json = new JsonSerializerOptions { WriteIndented = true, PropertyNamingPolicy = JsonNamingPolicy.CamelCase, Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping };
var first = true;
foreach (var letter in letters)
{
    var list = await Get($"getArtists.aspx?q={letter}");
    var artists = artistRx.Matches(list).Select(m => (Id: int.Parse(m.Groups[1].Value), Path: m.Groups[2].Value, Name: Clean(m.Groups[3].Value))).ToList();
    Console.Error.WriteLine($"{letter}: {artists.Count} artists");
    foreach (var (id, path, name) in artists)
    {
        var q = $"getArtistDetail.aspx?q={Uri.EscapeDataString(path).Replace("%2F", "/")}&id={id}";
        List<Show> shows;
        try
        {
            shows = showRx.Matches(await Get(q)).Select(m =>
            {
                var color = m.Groups[2].Success ? "#" + m.Groups[2].Value.Trim('"', '\'').TrimStart('#').ToUpperInvariant() : null;
                return new Show(int.Parse(m.Groups[1].Value), Clean(m.Groups[3].Value), color == Green, color, m.Groups[4].Success ? m.Groups[4].Value : null);
            }).ToList();
        }
        catch (Exception e) { Console.Error.WriteLine($"  skip {name}: {e.Message}"); continue; }
        all.Add(new Artist(letter.ToString(), id, path, name, Base + q, shows));
        Console.Error.WriteLine($"  {name}: {shows.Count} shows, {shows.Count(s => s.Green)} green");
    }
    File.WriteAllText(outPath, JsonSerializer.Serialize(all, json) + "\n");
}
Console.Error.WriteLine($"{all.Count} artists, {all.Sum(a => a.Shows.Count)} shows, {all.Sum(a => a.Shows.Count(s => s.Green))} green -> {outPath}");
return 0;

async Task<string> Get(string rel)
{
    if (!first) await Task.Delay(delay);
    first = false;
    return await http.GetStringAsync(Base + rel);
}

static string Clean(string s) => WebUtility.HtmlDecode(s).Replace(' ', ' ').Trim().TrimEnd('-').Trim();

record Show(int Id, string Name, bool Green, string? Color, string? Rating);
record Artist(string Letter, int Id, string Path, string Name, string Url, List<Show> Shows);

// Load test: fake listeners that each hold a stream open and poll now-playing like the
// player page does. Ramps through listener counts and reports, per step, whether every
// listener still gets audio in real time and how fast polls answer.
//
//   dotnet run tools/loadtest.cs -- http://127.0.0.1:8699 acdc,queen,rush 250,500,1000,2000 30
//     base URL, stations (listeners spread round-robin), listener steps, seconds per step,
//     optional poll base URL (default: base URL; e.g. stream straight from audio:8000, poll api:8080)
//
// A listener "stalls" in a 5 s window if it got less than half of real time (128 kbps =
// 16,000 bytes/s). Run against a local stack: against prod it would use your upload.
using System.Collections.Concurrent;
using System.Diagnostics;

var baseUrl = args.ElementAtOrDefault(0) ?? "http://127.0.0.1:8699";
var stations = (args.ElementAtOrDefault(1) ?? "acdc").Split(',');
var steps = (args.ElementAtOrDefault(2) ?? "100,250,500").Split(',').Select(int.Parse).ToArray();
var secondsPerStep = int.Parse(args.ElementAtOrDefault(3) ?? "30");
var pollBase = new Uri(args.ElementAtOrDefault(4) ?? baseUrl);
const double RealTime = 16_000;           // 128 kbps in bytes/s
const double PollEverySeconds = 5;        // rough average of the page's 1.5-10 s schedule

var http = new HttpClient(new SocketsHttpHandler
{
    MaxConnectionsPerServer = int.MaxValue,
    PooledConnectionLifetime = Timeout.InfiniteTimeSpan,
}) { BaseAddress = new Uri(baseUrl), Timeout = Timeout.InfiniteTimeSpan };

var listeners = new List<Listener>();
var stop = new CancellationTokenSource();
var latencies = new ConcurrentBag<double>();
long pollErrors = 0, streamErrors = 0;

Console.WriteLine($"{baseUrl}  stations={string.Join(',', stations)}  steps={string.Join(',', steps)}  {secondsPerStep}s each");
Console.WriteLine("listeners | streaming | stalled | MB/s total | per-listener KB/s min/p50 | polls/s | poll ms p50/p95/max | errors");

foreach (var target in steps)
{
    while (listeners.Count < target)
    {
        var l = new Listener(stations[listeners.Count % stations.Length]);
        listeners.Add(l);
        _ = Stream(l, stop.Token);
        _ = Poll(l, stop.Token);
        if (listeners.Count % 50 == 0) await Task.Delay(100);   // ramp, don't SYN-flood
    }
    var end = Stopwatch.StartNew();
    while (end.Elapsed.TotalSeconds < secondsPerStep)
    {
        foreach (var l in listeners) l.Mark();
        latencies.Clear();
        await Task.Delay(5000);
        Report(5);
    }
}
stop.Cancel();

void Report(double seconds)
{
    var rates = listeners.Select(l => l.Window() / seconds).OrderBy(r => r).ToArray();
    var lat = latencies.OrderBy(x => x).ToArray();
    double P(double[] a, double q) => a.Length == 0 ? 0 : a[Math.Min(a.Length - 1, (int)(q * a.Length))];
    int streaming = listeners.Count(l => l.Connected);
    int stalled = rates.Count(r => r < RealTime / 2);
    Console.WriteLine($"{listeners.Count,9} | {streaming,9} | {stalled,7} | {rates.Sum() / 1e6,10:F1} | {P(rates, 0) / 1000,10:F1} / {P(rates, .5) / 1000,5:F1}  " +
        $"| {lat.Length / seconds,7:F0} | {P(lat, .5),6:F0} / {P(lat, .95),5:F0} / {(lat.Length > 0 ? lat[^1] : 0),5:F0} " +
        $"| stream {Interlocked.Read(ref streamErrors)}, poll {Interlocked.Read(ref pollErrors)}");
}

async Task Stream(Listener l, CancellationToken ct)
{
    var buf = new byte[16 * 1024];
    while (!ct.IsCancellationRequested)
    {
        try
        {
            using var res = await http.GetAsync($"/stream/{l.Station}", HttpCompletionOption.ResponseHeadersRead, ct);
            res.EnsureSuccessStatusCode();
            await using var s = await res.Content.ReadAsStreamAsync(ct);
            l.Connected = true;
            int n;
            while ((n = await s.ReadAsync(buf, ct)) > 0) l.Add(n);
        }
        catch (OperationCanceledException) { return; }
        catch { Interlocked.Increment(ref streamErrors); }
        l.Connected = false;
        await Task.Delay(1000, ct).ContinueWith(_ => { });      // the page reconnects too
    }
}

async Task Poll(Listener l, CancellationToken ct)
{
    await Task.Delay(Random.Shared.Next((int)(PollEverySeconds * 1000)), ct).ContinueWith(_ => { });
    while (!ct.IsCancellationRequested)
    {
        var t = Stopwatch.StartNew();
        try
        {
            using var res = await http.GetAsync(new Uri(pollBase, $"/nowplaying/{l.Station}"), ct);
            res.EnsureSuccessStatusCode();
            await res.Content.ReadAsByteArrayAsync(ct);
            latencies.Add(t.Elapsed.TotalMilliseconds);
        }
        catch (OperationCanceledException) { return; }
        catch { Interlocked.Increment(ref pollErrors); }
        await Task.Delay(TimeSpan.FromSeconds(PollEverySeconds), ct).ContinueWith(_ => { });
    }
}

sealed class Listener(string station)
{
    public string Station { get; } = station;
    public volatile bool Connected;
    long bytes, mark;
    public void Add(int n) => Interlocked.Add(ref bytes, n);
    public void Mark() => mark = Interlocked.Read(ref bytes);
    public long Window() => Interlocked.Read(ref bytes) - mark;
}

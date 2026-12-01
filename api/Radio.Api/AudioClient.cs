using System.Net.Http.Json;

namespace Radio.Api;

/// <summary>The audio engine's internal control port (Liquidsoap, CONTROL_PORT).</summary>
public sealed class AudioClient(HttpClient http, ILogger<AudioClient> log) : IAudio
{
    public async Task<List<AudioStatus>?> Status()
    {
        try { return await http.GetFromJsonAsync<List<AudioStatus>>("/internal/status", Json.Options); }
        catch (Exception e)
        {
            log.LogWarning("Audio engine status unavailable: {Message}", e.Message);
            return null;
        }
    }

    public Task Ensure(string name, bool broadcast) =>
        Send(HttpMethod.Put, $"/internal/stations/{name}", new { broadcast });

    public Task Delete(string name) => Send(HttpMethod.Delete, $"/internal/stations/{name}");

    public Task Flush(string name, bool skip) =>
        Send(HttpMethod.Post, $"/internal/stations/{name}/flush", new { skip });

    public Task Skip(string name) => Send(HttpMethod.Post, $"/internal/stations/{name}/skip", new { });

    async Task Send(HttpMethod method, string path, object? body = null)
    {
        try
        {
            using var req = new HttpRequestMessage(method, path);
            if (body is not null) req.Content = JsonContent.Create(body);
            using var res = await http.SendAsync(req);
            if (!res.IsSuccessStatusCode)
                log.LogWarning("Audio {Method} {Path}: {Code} {Body}", method, path, (int)res.StatusCode,
                    await res.Content.ReadAsStringAsync());
        }
        catch (Exception e)
        {
            log.LogWarning("Audio {Method} {Path} failed: {Message}", method, path, e.Message);
        }
    }
}

/// <summary>Every few seconds: make the engine run exactly the stations the API has.
/// Repairs either side restarting, in any order.</summary>
public sealed class Reconciler(StationStore store, IAudio audio, ILogger<Reconciler> log) : BackgroundService
{
    public static TimeSpan Interval { get; set; } = TimeSpan.FromSeconds(5);

    protected override async Task ExecuteAsync(CancellationToken stop)
    {
        while (!stop.IsCancellationRequested)
        {
            try { await Once(store, audio, log); }
            catch (Exception e) { log.LogWarning("Reconcile failed: {Message}", e.Message); }
            try { await Task.Delay(Interval, stop); } catch (OperationCanceledException) { }
        }
    }

    public static async Task Once(StationStore store, IAudio audio, ILogger log)
    {
        var running = await audio.Status();
        if (running is null) return;   // engine down: try again next round
        var want = await store.Desired();
        foreach (var r in running)
        {
            var w = want.FirstOrDefault(x => x.Name == r.Name);
            if (w.Name is null || w.Broadcast != r.Broadcast)
            {
                log.LogInformation("Reconcile: stopping {Name}", r.Name);
                await audio.Delete(r.Name);
            }
        }
        foreach (var w in want)
        {
            var r = running.FirstOrDefault(x => x.Name == w.Name);
            if (r is null || r.Broadcast != w.Broadcast)
            {
                log.LogInformation("Reconcile: starting {Name}", w.Name);
                // The engine restarted (or lost the station): resume at the song that was on.
                await store.Rewind(w.Name);
                await audio.Ensure(w.Name, w.Broadcast);
            }
        }
    }
}

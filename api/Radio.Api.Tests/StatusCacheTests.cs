using Microsoft.Extensions.Configuration;
using Radio.Api;

namespace Radio.Api.Tests;

public sealed class StatusCacheTests
{
    static StatusCache Cache(int ms) => new(new ConfigurationBuilder()
        .AddInMemoryCollection(new Dictionary<string, string?> { ["STATUS_CACHE_MS"] = ms.ToString() }).Build());

    [Fact]
    public async Task Concurrent_callers_share_one_fetch_and_reuse_it_within_the_ttl()
    {
        var cache = Cache(60_000);
        int fetches = 0;
        var gate = new TaskCompletionSource();
        async Task<List<AudioStatus>?> Fetch() { Interlocked.Increment(ref fetches); await gate.Task; return []; }

        var waiting = Enumerable.Range(0, 100).Select(_ => cache.Get(Fetch)).ToList();
        gate.SetResult();
        await Task.WhenAll(waiting);
        await cache.Get(Fetch);

        Assert.Equal(1, fetches);
    }

    [Fact]
    public async Task Refetches_after_the_ttl_or_an_invalidate()
    {
        var cache = Cache(0);
        int fetches = 0;
        Task<List<AudioStatus>?> Fetch() { fetches++; return Task.FromResult<List<AudioStatus>?>([]); }

        await cache.Get(Fetch);
        await cache.Get(Fetch);
        Assert.Equal(2, fetches);

        var cached = Cache(60_000);
        fetches = 0;
        await cached.Get(Fetch);
        cached.Invalidate();
        await cached.Get(Fetch);
        Assert.Equal(2, fetches);
    }
}

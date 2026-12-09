using Microsoft.Extensions.Caching.Memory;
using Microsoft.Extensions.Primitives;

namespace Hms.Api.Caching;

/// <summary>Caches directory queries and invalidates every query variant for an affected directory.</summary>
public sealed class DirectoryCache(IConfiguration configuration) : IDisposable
{
    private static readonly TimeSpan Lifetime = TimeSpan.FromHours(12);
    private readonly MemoryCache cache = new(new MemoryCacheOptions { SizeLimit = 1024 });
    private readonly object gate = new();

    public async Task<T> ReadAsync<T>(DirectoryRegion region, Func<Task<T>> load, string search = "", int offset = 0)
    {
        if (!configuration.GetValue("Caching:DirectoriesEnabled", true)) return await load();

        CancellationToken version;
        lock (gate)
        {
            if (!cache.TryGetValue(region, out CancellationTokenSource? source) || source is null)
            {
                source = new CancellationTokenSource();
                cache.Set(region, source, new MemoryCacheEntryOptions { Size = 1, SlidingExpiration = Lifetime });
            }
            version = source.Token;
        }

        // A read started before invalidation cannot populate the next version of the directory.
        var key = (region, version, search, offset);
        if (cache.TryGetValue(key, out T? result)) return result!;
        result = await load();
        cache.Set(key, result, new MemoryCacheEntryOptions
        {
            Size = 1,
            AbsoluteExpirationRelativeToNow = Lifetime
        }.AddExpirationToken(new CancellationChangeToken(version)));
        return result;
    }

    public void Invalidate(DirectoryRegion region)
    {
        lock (gate)
        {
            if (!cache.TryGetValue(region, out CancellationTokenSource? source) || source is null) return;
            cache.Remove(region);
            source.Cancel();
        }
    }

    public void Dispose() => cache.Dispose();
}

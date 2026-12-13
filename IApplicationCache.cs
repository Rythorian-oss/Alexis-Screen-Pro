namespace AlexisScreenPro.Interfaces;

public sealed record CacheEntryPolicy
{
    public static CacheEntryPolicy Default { get; } = new()
    {
        AbsoluteExpiration = TimeSpan.FromMinutes(5),
        SlidingExpiration = TimeSpan.FromMinutes(1)
    };

    public TimeSpan? AbsoluteExpiration { get; init; }

    public TimeSpan? SlidingExpiration { get; init; }
}

public sealed record CacheStatistics(
    long Hits,
    long Misses,
    long Evictions,
    long Invalidations,
    int CurrentEntryCount,
    int Capacity)
{
    public double HitRatio => Hits + Misses == 0
        ? 0d
        : (double)Hits / (Hits + Misses);
}

/// <summary>
/// Bounded, thread-safe in-memory cache with single-flight stampede protection,
/// TTL expiration, LRU eviction, prefix invalidation, and telemetry counters.
/// </summary>
public interface IApplicationCache : IDisposable
{
    bool TryGet<T>(string key, out T? value);

    void Set<T>(string key, T value, CacheEntryPolicy? policy = null);

    Task<T> GetOrCreateAsync<T>(
        string key,
        Func<CancellationToken, Task<T>> factory,
        CacheEntryPolicy? policy = null,
        CancellationToken cancellationToken = default);

    bool Remove(string key);

    int InvalidateByPrefix(string prefix);

    void Clear();

    CacheStatistics GetStatistics();
}
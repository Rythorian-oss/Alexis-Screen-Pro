using AlexisScreenPro.Interfaces;
using System.Collections.Concurrent;

namespace AlexisScreenPro.Core;

/// <summary>
/// Enterprise in-memory cache implementing bounded LRU eviction, sliding +
/// absolute expiration, per-key single-flight stampede prevention, and atomic
/// hit/miss telemetry.
/// </summary>
public sealed class ApplicationCache : DisposableBase, IApplicationCache
{
    private readonly int _capacity;
    private readonly TimeProvider _timeProvider;
    private readonly object _storeLock = new();
    private readonly Dictionary<string, LinkedListNode<CacheRecord>> _entries;
    private readonly LinkedList<CacheRecord> _lruOrder = new();
    private readonly ConcurrentDictionary<string, InFlightLoad> _inFlight = new(StringComparer.Ordinal);

    private long _hits;
    private long _misses;
    private long _evictions;
    private long _invalidations;

    public ApplicationCache(int capacity = 256, TimeProvider? timeProvider = null)
    {
        if (capacity < 1)
        {
            throw new ArgumentOutOfRangeException(nameof(capacity), "Cache capacity must be at least 1.");
        }

        _capacity = capacity;
        _timeProvider = timeProvider ?? TimeProvider.System;
        _entries = new Dictionary<string, LinkedListNode<CacheRecord>>(capacity, StringComparer.Ordinal);
    }

    public bool TryGet<T>(string key, out T? value)
    {
        ThrowIfDisposed();
        ArgumentException.ThrowIfNullOrWhiteSpace(key);

        var now = _timeProvider.GetUtcNow();
        lock (_storeLock)
        {
            if (_entries.TryGetValue(key, out var node))
            {
                if (IsExpired(node.Value, now))
                {
                    RemoveNodeLocked(node, countAsEviction: true);
                }
                else
                {
                    TouchNodeLocked(node, now);
                    Interlocked.Increment(ref _hits);
                    value = node.Value.Value is T typed ? typed : default;
                    return node.Value.Value is T or null;
                }
            }
        }

        Interlocked.Increment(ref _misses);
        value = default;
        return false;
    }

    public void Set<T>(string key, T value, CacheEntryPolicy? policy = null)
    {
        ThrowIfDisposed();
        ArgumentException.ThrowIfNullOrWhiteSpace(key);

        var effectivePolicy = policy ?? CacheEntryPolicy.Default;
        ValidatePolicy(effectivePolicy);

        var now = _timeProvider.GetUtcNow();
        var record = CreateRecord(key, value, effectivePolicy, now);

        lock (_storeLock)
        {
            if (_entries.TryGetValue(key, out var existing))
            {
                existing.Value = record;
                _lruOrder.Remove(existing);
                _lruOrder.AddFirst(existing);
                return;
            }

            if (_entries.Count >= _capacity && _lruOrder.Last is { } lruNode)
            {
                RemoveNodeLocked(lruNode, countAsEviction: true);
            }

            var node = new LinkedListNode<CacheRecord>(record);
            _lruOrder.AddFirst(node);
            _entries[key] = node;
        }
    }

    public async Task<T> GetOrCreateAsync<T>(
        string key,
        Func<CancellationToken, Task<T>> factory,
        CacheEntryPolicy? policy = null,
        CancellationToken cancellationToken = default)
    {
        ThrowIfDisposed();
        ArgumentException.ThrowIfNullOrWhiteSpace(key);
        ArgumentNullException.ThrowIfNull(factory);

        if (TryGet<T>(key, out var cached))
        {
            return cached!;
        }

        var effectivePolicy = policy ?? CacheEntryPolicy.Default;
        ValidatePolicy(effectivePolicy);

        // Single-flight coalescing: only one factory executes per key at a time.
        // Callers await with their own CancellationToken so one caller cancelling
        // does not poison concurrent waiters sharing the load.
        var createdNew = false;
        var load = _inFlight.GetOrAdd(key, _ =>
        {
            createdNew = true;
            return new InFlightLoad();
        });

        if (createdNew)
        {
            _ = ExecuteSingleFlightAsync(key, factory, effectivePolicy, load);
        }

        var rawResult = await load.Completion.Task.WaitAsync(cancellationToken).ConfigureAwait(false);
        return (T)rawResult!;
    }

    public bool Remove(string key)
    {
        ThrowIfDisposed();
        if (string.IsNullOrWhiteSpace(key))
        {
            return false;
        }

        lock (_storeLock)
        {
            if (_entries.TryGetValue(key, out var node))
            {
                RemoveNodeLocked(node, countAsEviction: false);
                Interlocked.Increment(ref _invalidations);
                return true;
            }
        }

        return false;
    }

    public int InvalidateByPrefix(string prefix)
    {
        ThrowIfDisposed();
        ArgumentNullException.ThrowIfNull(prefix);

        var removed = 0;
        lock (_storeLock)
        {
            var matching = _entries.Keys
                .Where(k => k.StartsWith(prefix, StringComparison.Ordinal))
                .ToList();

            foreach (var key in matching)
            {
                if (_entries.TryGetValue(key, out var node))
                {
                    RemoveNodeLocked(node, countAsEviction: false);
                    removed++;
                }
            }
        }

        if (removed > 0)
        {
            Interlocked.Add(ref _invalidations, removed);
        }

        return removed;
    }

    public void Clear()
    {
        ThrowIfDisposed();
        lock (_storeLock)
        {
            var count = _entries.Count;
            _entries.Clear();
            _lruOrder.Clear();
            if (count > 0)
            {
                Interlocked.Add(ref _invalidations, count);
            }
        }
    }

    public CacheStatistics GetStatistics()
    {
        ThrowIfDisposed();
        int count;
        lock (_storeLock)
        {
            count = _entries.Count;
        }

        return new CacheStatistics(
            Hits: Interlocked.Read(ref _hits),
            Misses: Interlocked.Read(ref _misses),
            Evictions: Interlocked.Read(ref _evictions),
            Invalidations: Interlocked.Read(ref _invalidations),
            CurrentEntryCount: count,
            Capacity: _capacity);
    }

    private async Task ExecuteSingleFlightAsync<T>(
        string key,
        Func<CancellationToken, Task<T>> factory,
        CacheEntryPolicy policy,
        InFlightLoad load)
    {
        try
        {
            var value = await factory(CancellationToken.None).ConfigureAwait(false);
            if (!IsDisposed)
            {
                Set(key, value, policy);
            }

            load.Completion.TrySetResult(value);
        }
        catch (Exception ex)
        {
            load.Completion.TrySetException(ex);
        }
        finally
        {
            _inFlight.TryRemove(new KeyValuePair<string, InFlightLoad>(key, load));
        }
    }

    private static CacheRecord CreateRecord(
        string key,
        object? value,
        CacheEntryPolicy policy,
        DateTimeOffset now)
    {
        DateTimeOffset? absoluteExpiry = policy.AbsoluteExpiration is { } abs
            ? now.Add(abs)
            : null;

        DateTimeOffset? slidingExpiry = policy.SlidingExpiration is { } slide
            ? now.Add(slide)
            : null;

        return new CacheRecord(key, value, absoluteExpiry, policy.SlidingExpiration, slidingExpiry);
    }

    private static bool IsExpired(CacheRecord record, DateTimeOffset now)
    {
        if (record.AbsoluteExpiry is { } abs && now >= abs)
        {
            return true;
        }

        if (record.SlidingExpiry is { } slide && now >= slide)
        {
            return true;
        }

        return false;
    }

    private void TouchNodeLocked(LinkedListNode<CacheRecord> node, DateTimeOffset now)
    {
        if (node.Value.SlidingWindow is { } window)
        {
            var nextSliding = now.Add(window);
            if (node.Value.AbsoluteExpiry is { } abs && nextSliding > abs)
            {
                nextSliding = abs;
            }

            node.Value = node.Value with { SlidingExpiry = nextSliding };
        }

        if (!ReferenceEquals(_lruOrder.First, node))
        {
            _lruOrder.Remove(node);
            _lruOrder.AddFirst(node);
        }
    }

    private void RemoveNodeLocked(LinkedListNode<CacheRecord> node, bool countAsEviction)
    {
        _entries.Remove(node.Value.Key);
        _lruOrder.Remove(node);
        if (countAsEviction)
        {
            Interlocked.Increment(ref _evictions);
        }
    }

    private static void ValidatePolicy(CacheEntryPolicy policy)
    {
        if (policy.AbsoluteExpiration is { TotalMilliseconds: <= 0 })
        {
            throw new ArgumentOutOfRangeException(nameof(policy), "Absolute expiration must be positive.");
        }

        if (policy.SlidingExpiration is { TotalMilliseconds: <= 0 })
        {
            throw new ArgumentOutOfRangeException(nameof(policy), "Sliding expiration must be positive.");
        }
    }

    protected override void Dispose(bool disposing)
    {
        if (IsDisposed)
        {
            return;
        }

        if (disposing)
        {
            lock (_storeLock)
            {
                _entries.Clear();
                _lruOrder.Clear();
            }

            foreach (var pair in _inFlight)
            {
                pair.Value.Completion.TrySetCanceled();
            }

            _inFlight.Clear();
        }

        base.Dispose(disposing);
    }

    private sealed record CacheRecord(
        string Key,
        object? Value,
        DateTimeOffset? AbsoluteExpiry,
        TimeSpan? SlidingWindow,
        DateTimeOffset? SlidingExpiry);

    private sealed class InFlightLoad
    {
        public TaskCompletionSource<object?> Completion { get; } =
            new(TaskCreationOptions.RunContinuationsAsynchronously);
    }
}
using System.Collections.Concurrent;

namespace Server.Security;

public sealed class LoginRateLimiter
{
    private readonly TimeSpan _window;
    private readonly int _maxFailuresPerAccount;
    private readonly int _maxFailuresPerIp;

    private readonly ConcurrentDictionary<string, SlidingBucket> _accountBuckets = new(StringComparer.Ordinal);
    private readonly ConcurrentDictionary<string, SlidingBucket> _ipBuckets = new(StringComparer.Ordinal);

    private long _lastCleanupTicks = DateTimeOffset.UtcNow.UtcTicks;

    public LoginRateLimiter(
        int windowSeconds = 60,
        int maxFailuresPerAccount = 5,
        int maxFailuresPerIp = 25)
    {
        _window = TimeSpan.FromSeconds(Math.Clamp(windowSeconds, 1, 3600));
        _maxFailuresPerAccount = Math.Max(1, maxFailuresPerAccount);
        _maxFailuresPerIp = Math.Max(_maxFailuresPerAccount, maxFailuresPerIp);
    }

    public bool IsAllowed(string clientIp, string normalizedUsername, out int retryAfterSeconds)
    {
        DateTimeOffset now = DateTimeOffset.UtcNow;
        MaybeCleanup(now);

        string ipKey = NormalizeKey(clientIp);
        string accountKey = $"{ipKey}\u001f{NormalizeKey(normalizedUsername)}";

        int ipRetry = GetRetryAfterSeconds(_ipBuckets, ipKey, _maxFailuresPerIp, now);
        int accountRetry = GetRetryAfterSeconds(_accountBuckets, accountKey, _maxFailuresPerAccount, now);

        retryAfterSeconds = Math.Max(ipRetry, accountRetry);
        return retryAfterSeconds == 0;
    }

    public void RecordFailure(string clientIp, string normalizedUsername)
    {
        DateTimeOffset now = DateTimeOffset.UtcNow;
        string ipKey = NormalizeKey(clientIp);
        string accountKey = $"{ipKey}\u001f{NormalizeKey(normalizedUsername)}";

        AddFailure(_ipBuckets, ipKey, now);
        AddFailure(_accountBuckets, accountKey, now);
    }

    public void RecordSuccess(string clientIp, string normalizedUsername)
    {
        string ipKey = NormalizeKey(clientIp);
        string accountKey = $"{ipKey}\u001f{NormalizeKey(normalizedUsername)}";

        _accountBuckets.TryRemove(accountKey, out _);
    }

    private int GetRetryAfterSeconds(
        ConcurrentDictionary<string, SlidingBucket> buckets,
        string key,
        int limit,
        DateTimeOffset now)
    {
        if (!buckets.TryGetValue(key, out SlidingBucket? bucket))
        {
            return 0;
        }

        lock (bucket.SyncRoot)
        {
            DateTimeOffset cutoff = now - _window;
            bucket.Prune(cutoff);

            if (bucket.Timestamps.Count < limit)
            {
                return 0;
            }

            DateTimeOffset oldest = bucket.Timestamps.Peek();
            TimeSpan remaining = (oldest + _window) - now;
            return Math.Max(1, (int)Math.Ceiling(remaining.TotalSeconds));
        }
    }

    private void AddFailure(
        ConcurrentDictionary<string, SlidingBucket> buckets,
        string key,
        DateTimeOffset now)
    {
        SlidingBucket bucket = buckets.GetOrAdd(key, static _ => new SlidingBucket());
        lock (bucket.SyncRoot)
        {
            bucket.Prune(now - _window);
            bucket.Timestamps.Enqueue(now);
        }
    }

    private void MaybeCleanup(DateTimeOffset now)
    {
        long lastTicks = Interlocked.Read(ref _lastCleanupTicks);
        if (now.UtcTicks - lastTicks < TimeSpan.FromMinutes(5).Ticks)
        {
            return;
        }

        if (Interlocked.CompareExchange(ref _lastCleanupTicks, now.UtcTicks, lastTicks) != lastTicks)
        {
            return;
        }

        DateTimeOffset cutoff = now - _window;
        PruneDictionary(_accountBuckets, cutoff);
        PruneDictionary(_ipBuckets, cutoff);
    }

    private static void PruneDictionary(ConcurrentDictionary<string, SlidingBucket> buckets, DateTimeOffset cutoff)
    {
        foreach (KeyValuePair<string, SlidingBucket> entry in buckets)
        {
            bool isEmpty;
            lock (entry.Value.SyncRoot)
            {
                entry.Value.Prune(cutoff);
                isEmpty = entry.Value.Timestamps.Count == 0;
            }

            if (isEmpty)
            {
                buckets.TryRemove(entry.Key, out _);
            }
        }
    }

    private static string NormalizeKey(string? value) =>
        string.IsNullOrWhiteSpace(value) ? "unknown" : value.Trim();

    private sealed class SlidingBucket
    {
        public object SyncRoot { get; } = new();
        public Queue<DateTimeOffset> Timestamps { get; } = new();

        public void Prune(DateTimeOffset cutoff)
        {
            while (Timestamps.Count > 0 && Timestamps.Peek() <= cutoff)
            {
                Timestamps.Dequeue();
            }
        }
    }
}

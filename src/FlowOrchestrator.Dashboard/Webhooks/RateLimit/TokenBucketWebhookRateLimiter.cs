using System.Collections.Concurrent;

namespace FlowOrchestrator.Dashboard.Webhooks.RateLimit;

/// <summary>In-process token-bucket implementation of <see cref="IWebhookRateLimiter"/>, with one bucket per key.</summary>
/// <remarks>
/// A bucket is filled when it is asked, for the time that has passed since: there is no timer, and any rate holds, also a fraction, and one above the burst. When the options of a key change,
/// it starts again with a full bucket. A bucket that is full again is the same as none, and is removed, so that callers with ever new addresses do not fill the memory.
/// </remarks>
/// <param name="clock">The clock; the system's by default.</param>
internal sealed class TokenBucketWebhookRateLimiter(TimeProvider? clock = null) : IWebhookRateLimiter, IDisposable
{
    /// <summary>How often buckets that are full again are looked for.</summary>
    internal static readonly TimeSpan SweepInterval = TimeSpan.FromSeconds(10);

    private readonly ConcurrentDictionary<string, Bucket> _buckets = new(StringComparer.Ordinal);
    private readonly TimeProvider _clock = clock ?? TimeProvider.System;
    private long _lastSweep = (clock ?? TimeProvider.System).GetTimestamp();

    // Read by requests while the host's shutdown thread writes it.
    private int _disposed;

    /// <summary>The number of buckets that are held now.</summary>
    internal int Count => _buckets.Count;

    /// <inheritdoc/>
    public RateLimitDecision TryAcquire(string key, WebhookRateLimitOptions options)
    {
        if (!options.IsEnabled || Volatile.Read(ref _disposed) != 0)
            return new RateLimitDecision(true, TimeSpan.Zero);

        // An infinite rate has to stay a number.
        var rate = Math.Min(options.PermitsPerSecond, int.MaxValue);
        var capacity = Math.Max(1, options.BurstSize ?? Math.Ceiling(rate));
        var now = _clock.GetTimestamp();
        SweepWhenDue(now);

        while (true)
        {
            var bucket = _buckets.GetOrAdd(key, static _ => new Bucket());
            lock (bucket)
            {
                // Swept between the two lines above. The next round makes a new one.
                if (bucket.IsRemoved)
                    continue;

                bucket.Fill(rate, capacity, now, _clock);

                // The sum of many small fractions may end just below a whole permit.
                if (bucket.Permits >= 1 - 1e-9)
                {
                    bucket.Permits = Math.Max(0, bucket.Permits - 1);
                    return new RateLimitDecision(true, TimeSpan.Zero);
                }

                return new RateLimitDecision(false, TimeSpan.FromSeconds(Math.Min((1 - bucket.Permits) / rate, TimeSpan.SecondsPerDay * 365)));
            }
        }
    }

    // O(buckets), by one caller every ten seconds.
    private void SweepWhenDue(long now)
    {
        var last = Volatile.Read(ref _lastSweep);
        if (_clock.GetElapsedTime(last, now) < SweepInterval || Interlocked.CompareExchange(ref _lastSweep, now, last) != last)
            return;

        foreach (var entry in _buckets)
        {
            lock (entry.Value)
            {
                entry.Value.Fill(entry.Value.Rate, entry.Value.Capacity, now, _clock);
                if (entry.Value.Permits >= entry.Value.Capacity)
                {
                    entry.Value.IsRemoved = true;
                    _buckets.TryRemove(entry);
                }
            }
        }
    }

    /// <summary>From now on every call is allowed: a host that shuts down does not refuse deliveries for it.</summary>
    public void Dispose()
    {
        Interlocked.Exchange(ref _disposed, 1);
        _buckets.Clear();
    }

    /// <summary>What is left for one key. Every access holds the lock on it.</summary>
    private sealed class Bucket
    {
        private long _filledAt;

        public double Rate { get; private set; }

        public double Capacity { get; private set; }

        public double Permits { get; set; }

        public bool IsRemoved { get; set; }

        public void Fill(double rate, double capacity, long now, TimeProvider clock)
        {
            // Settings, not results of a calculation: any difference is a new setting.
            if (!Rate.Equals(rate) || !Capacity.Equals(capacity))
            {
                (Rate, Capacity, Permits, _filledAt) = (rate, capacity, capacity, now);
                return;
            }

            // Another request may have come here first with a later time.
            if (now > _filledAt)
            {
                Permits = Math.Min(capacity, Permits + (clock.GetElapsedTime(_filledAt, now).TotalSeconds * rate));
                _filledAt = now;
            }
        }
    }
}

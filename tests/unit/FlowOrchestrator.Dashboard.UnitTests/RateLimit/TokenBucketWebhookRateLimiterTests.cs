using FlowOrchestrator.Dashboard.Webhooks.RateLimit;
using Microsoft.Extensions.Time.Testing;

namespace FlowOrchestrator.Dashboard.UnitTests.RateLimit;

/// <summary>Tests for the token-bucket webhook rate limiter.</summary>
public sealed class TokenBucketWebhookRateLimiterTests
{
    [Fact]
    public void Disabled_options_always_allow()
    {
        // Arrange
        using var limiter = new TokenBucketWebhookRateLimiter();
        var opts = new WebhookRateLimitOptions(); // PermitsPerSecond = 0

        // Act
        var result = limiter.TryAcquire("flow-1", opts);

        // Assert
        Assert.True(result.Allowed);
    }

    [Fact]
    public void Burst_allows_first_n_then_rejects()
    {
        // Arrange
        using var limiter = new TokenBucketWebhookRateLimiter();
        var opts = new WebhookRateLimitOptions { PermitsPerSecond = 1, BurstSize = 3 };

        // Act
        var first = limiter.TryAcquire("flow-1", opts);
        var second = limiter.TryAcquire("flow-1", opts);
        var third = limiter.TryAcquire("flow-1", opts);
        var fourth = limiter.TryAcquire("flow-1", opts);

        // Assert
        Assert.True(first.Allowed);
        Assert.True(second.Allowed);
        Assert.True(third.Allowed);
        Assert.False(fourth.Allowed);
    }

    [Fact]
    public void Independent_keys_have_independent_buckets()
    {
        // Arrange
        using var limiter = new TokenBucketWebhookRateLimiter();
        var opts = new WebhookRateLimitOptions { PermitsPerSecond = 1, BurstSize = 1 };

        // Act
        var a1 = limiter.TryAcquire("flow-A", opts);
        var b1 = limiter.TryAcquire("flow-B", opts);
        var a2 = limiter.TryAcquire("flow-A", opts);

        // Assert
        Assert.True(a1.Allowed);
        Assert.True(b1.Allowed);
        Assert.False(a2.Allowed);
    }

    [Fact]
    public void Bucket_follows_changed_options_for_the_same_key()
    {
        // Arrange — the key was first seen with a 1-token burst, then its trigger asks for 100.
        using var limiter = new TokenBucketWebhookRateLimiter();
        var slow = new WebhookRateLimitOptions { PermitsPerSecond = 1, BurstSize = 1 };
        var fast = new WebhookRateLimitOptions { PermitsPerSecond = 100, BurstSize = 100 };
        limiter.TryAcquire("flow-1|webhook", slow);

        // Act
        var results = Enumerable.Range(0, 50).Select(_ => limiter.TryAcquire("flow-1|webhook", fast).Allowed).ToArray();

        // Assert
        Assert.All(results, Assert.True);
    }

    [Fact]
    public async Task Dispose_racing_in_flight_acquires_fails_open_instead_of_throwing()
    {
        // Arrange — a request caught between the entry check and AttemptAcquire when the host disposes the
        // limiter used to surface ObjectDisposedException. One round rarely lands a worker in that window, so
        // repeat it; the pre-fix code fails within the first few rounds.
        const int rounds = 200;
        var allowedAfterDispose = new List<bool>(rounds);

        // Act — a worker that hit ObjectDisposedException faults its task, which WhenAll rethrows here.
        for (var round = 0; round < rounds; round++)
        {
            allowedAfterDispose.Add(await DisposeUnderLoadAsync());
        }

        // Assert
        Assert.All(allowedAfterDispose, Assert.True);
    }

    /// <summary>
    /// Disposes a limiter while eight workers hammer it, waits for every worker, and reports whether a
    /// call made after disposal is still allowed.
    /// </summary>
    private static async Task<bool> DisposeUnderLoadAsync()
    {
        // `using` covers an early throw; the explicit Dispose below is the race under test (Dispose is idempotent).
        using var limiter = new TokenBucketWebhookRateLimiter();
        var opts = new WebhookRateLimitOptions { PermitsPerSecond = 1000, BurstSize = 1000 };
        using var stop = new CancellationTokenSource();
        const int workerCount = 8;
        using var started = new CountdownEvent(workerCount);
        var workers = new Task[workerCount];
        for (var w = 0; w < workerCount; w++)
        {
            var worker = w;
            workers[w] = Task.Run(() =>
            {
                started.Signal();
                for (var i = 0; !stop.IsCancellationRequested && i < 1_000_000; i++)
                {
                    limiter.TryAcquire("flow-" + ((worker + i) & 7), opts);
                }
            });
        }

        Assert.True(started.Wait(TimeSpan.FromSeconds(30)));
        limiter.Dispose();
        stop.Cancel();
        await Task.WhenAll(workers).WaitAsync(TimeSpan.FromSeconds(30));
        return limiter.TryAcquire("flow-0", opts).Allowed;
    }

    [Theory]
    [InlineData(0.1, 10)]
    [InlineData(0.5, 2)]
    [InlineData(1, 1)]
    public void Rate_below_one_per_second_gives_its_next_permit_after_the_whole_time(double permitsPerSecond, int seconds)
    {
        // Arrange - it used to be rounded up to one per second.
        using var limiter = new TokenBucketWebhookRateLimiter(new FakeTimeProvider());
        var options = new WebhookRateLimitOptions { PermitsPerSecond = permitsPerSecond, BurstSize = 1 };

        // Act
        var first = limiter.TryAcquire("k", options);
        var second = limiter.TryAcquire("k", options);

        // Assert
        Assert.Equal((true, false), (first.Allowed, second.Allowed));
        Assert.Equal(TimeSpan.FromSeconds(seconds), second.RetryAfter);
    }

    [Theory]
    [InlineData(1e-7, null)]
    [InlineData(1e-300, null)]
    [InlineData(1e300, null)]
    [InlineData(5, 0)]
    [InlineData(5, -3)]
    public void Extreme_limits_do_not_break_the_endpoint(double permitsPerSecond, int? burst)
    {
        // Arrange
        using var limiter = new TokenBucketWebhookRateLimiter();
        var options = new WebhookRateLimitOptions { PermitsPerSecond = permitsPerSecond, BurstSize = burst };

        // Act
        var first = limiter.TryAcquire("k", options);

        // Assert
        Assert.True(first.Allowed);
    }

    [Theory]
    [InlineData(0.1, null, 5)]
    [InlineData(0.5, 1, 21)]
    [InlineData(1.0, null, 41)]
    [InlineData(1.1, 1, 45)]
    [InlineData(1.5, null, 62)]
    [InlineData(1.5, 1, 61)]
    [InlineData(2.5, 2, 102)]
    [InlineData(10.0, 1, 401)]
    [InlineData(50.0, 10, 2010)]
    public void Sustained_rate_is_the_one_that_was_set(double permitsPerSecond, int? burst, int allowedIn40Seconds)
    {
        // Arrange - a caller that asks every 10 ms. A burst below the rate used to cap the rate: 10 per second with a burst of 1 let one pass.
        var clock = new FakeTimeProvider();
        using var limiter = new TokenBucketWebhookRateLimiter(clock);
        var options = new WebhookRateLimitOptions { PermitsPerSecond = permitsPerSecond, BurstSize = burst };

        // Act
        var allowed = 0;
        for (var i = 0; i <= 4000; i++)
        {
            allowed += limiter.TryAcquire("k", options).Allowed ? 1 : 0;
            clock.Advance(TimeSpan.FromMilliseconds(10));
        }

        // Assert - the first burst, and 40 s at the rate. A caller that comes every 10 ms can be that late for a permit.
        Assert.InRange(allowed, allowedIn40Seconds - 2, allowedIn40Seconds + 1);
    }

    [Fact]
    public void Changed_rate_with_the_same_burst_is_followed()
    {
        // Arrange
        var clock = new FakeTimeProvider();
        using var limiter = new TokenBucketWebhookRateLimiter(clock);
        limiter.TryAcquire("k", new WebhookRateLimitOptions { PermitsPerSecond = 0.5, BurstSize = 1 });
        var slower = new WebhookRateLimitOptions { PermitsPerSecond = 0.1, BurstSize = 1 };

        // Act - a changed limit begins with a full bucket.
        var first = limiter.TryAcquire("k", slower);
        clock.Advance(TimeSpan.FromSeconds(9));
        var tooEarly = limiter.TryAcquire("k", slower);
        clock.Advance(TimeSpan.FromSeconds(1));
        var inTime = limiter.TryAcquire("k", slower);

        // Assert
        Assert.Equal((true, false, true), (first.Allowed, tooEarly.Allowed, inTime.Allowed));
    }

    [Fact]
    public void Buckets_of_callers_that_are_gone_are_removed_and_the_others_keep_their_count()
    {
        // Arrange - one bucket per address, and somebody with ever new addresses.
        var clock = new FakeTimeProvider();
        using var limiter = new TokenBucketWebhookRateLimiter(clock);
        var fast = new WebhookRateLimitOptions { PermitsPerSecond = 1, BurstSize = 1 };
        var slow = new WebhookRateLimitOptions { PermitsPerSecond = 0.01, BurstSize = 1 };
        limiter.TryAcquire("slow", slow);
        for (var i = 0; i < 1000; i++)
            limiter.TryAcquire($"address-{i}", fast);

        // Act
        clock.Advance(TokenBucketWebhookRateLimiter.SweepInterval);
        var stillLimited = limiter.TryAcquire("slow", slow);

        // Assert
        Assert.False(stillLimited.Allowed);
        Assert.Equal(1, limiter.Count);
    }

    [Fact]
    public async Task Parallel_callers_get_no_more_than_the_burst_while_buckets_are_swept()
    {
        // Arrange - the clock jumps between the rounds, so that each round sweeps the buckets of the one before.
        var clock = new FakeTimeProvider();
        using var limiter = new TokenBucketWebhookRateLimiter(clock);
        var options = new WebhookRateLimitOptions { PermitsPerSecond = 1, BurstSize = 5 };

        // Act
        var perRound = new List<int>();
        for (var round = 0; round < 200; round++)
        {
            clock.Advance(TokenBucketWebhookRateLimiter.SweepInterval);
            var results = await Task.WhenAll(Enumerable.Range(0, 8).Select(_ => Task.Run(() => Enumerable.Range(0, 5).Count(_ => limiter.TryAcquire("k", options).Allowed))));
            perRound.Add(results.Sum());
        }

        // Assert
        Assert.All(perRound, allowed => Assert.Equal(5, allowed));
    }
}

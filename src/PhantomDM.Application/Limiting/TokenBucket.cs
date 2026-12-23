using System.Diagnostics;

namespace PhantomDM.Application.Limiting;

/// <summary>
/// Async token-bucket rate limiter. Callers <see cref="WaitAsync"/> before
/// (or just after) moving a chunk of bytes; the bucket refills at
/// <see cref="BytesPerSecond"/> up to a burst cap. A rate of 0 means
/// unlimited. The rate can be changed live while waiters are queued.
///
/// Implementation note: waiters reserve tokens immediately (the balance may
/// go negative) and then delay for the deficit, so concurrent waiters are
/// served in arrival order and the aggregate throughput matches the rate
/// instead of every waiter waking up at once and racing for tokens.
/// </summary>
public sealed class TokenBucket
{
    private readonly object _gate = new();
    private long _bytesPerSecond;
    private long _burstCapacity;
    private double _tokens;
    private long _lastRefillTimestamp;

    public TokenBucket(long bytesPerSecond, long? burstCapacity = null)
    {
        if (bytesPerSecond < 0)
        {
            throw new ArgumentOutOfRangeException(nameof(bytesPerSecond));
        }

        _bytesPerSecond = bytesPerSecond;
        _burstCapacity = burstCapacity ?? DefaultBurst(bytesPerSecond);
        _tokens = _burstCapacity;
        _lastRefillTimestamp = Stopwatch.GetTimestamp();
    }

    /// <summary>Current rate in bytes/second; 0 = unlimited.</summary>
    public long BytesPerSecond
    {
        get { lock (_gate) { return _bytesPerSecond; } }
    }

    public bool IsUnlimited => BytesPerSecond == 0;

    private static long DefaultBurst(long rate) =>
        rate == 0 ? 0 : Math.Max(rate, 64 * 1024);

    /// <summary>Changes the rate live. 0 removes the limit.</summary>
    public void SetRate(long bytesPerSecond, long? burstCapacity = null)
    {
        if (bytesPerSecond < 0)
        {
            throw new ArgumentOutOfRangeException(nameof(bytesPerSecond));
        }

        lock (_gate)
        {
            RefillLocked();
            _bytesPerSecond = bytesPerSecond;
            _burstCapacity = burstCapacity ?? DefaultBurst(bytesPerSecond);
            _tokens = Math.Min(_tokens, _burstCapacity);
        }
    }

    /// <summary>
    /// Waits until <paramref name="bytes"/> worth of allowance is available.
    /// Returns immediately when unlimited or when burst tokens cover it.
    /// </summary>
    public async ValueTask WaitAsync(long bytes, CancellationToken cancellationToken = default)
    {
        if (bytes <= 0)
        {
            return;
        }

        TimeSpan delay;
        lock (_gate)
        {
            if (_bytesPerSecond == 0)
            {
                return;
            }

            RefillLocked();
            _tokens -= bytes;
            if (_tokens >= 0)
            {
                return;
            }

            delay = TimeSpan.FromSeconds(-_tokens / _bytesPerSecond);
        }

        try
        {
            await Task.Delay(delay, cancellationToken).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            // Refund the reservation so a cancelled waiter does not throttle
            // everyone behind it.
            lock (_gate)
            {
                RefillLocked();
                _tokens = Math.Min(_tokens + bytes, _burstCapacity);
            }

            throw;
        }
    }

    private void RefillLocked()
    {
        var now = Stopwatch.GetTimestamp();
        if (_bytesPerSecond > 0 && now > _lastRefillTimestamp)
        {
            var elapsedSeconds = (now - _lastRefillTimestamp) / (double)Stopwatch.Frequency;
            _tokens = Math.Min(_burstCapacity, _tokens + elapsedSeconds * _bytesPerSecond);
        }

        _lastRefillTimestamp = now;
    }
}

/// <summary>Named speed-limit presets for settings UI.</summary>
public static class SpeedLimitPresets
{
    public sealed record Preset(string Name, long BytesPerSecond);

    public static readonly IReadOnlyList<Preset> All =
    [
        new("Unlimited", 0),
        new("50 KB/s", 50 * 1024),
        new("100 KB/s", 100 * 1024),
        new("250 KB/s", 250 * 1024),
        new("500 KB/s", 500 * 1024),
        new("1 MB/s", 1024 * 1024),
        new("2 MB/s", 2 * 1024 * 1024),
        new("5 MB/s", 5 * 1024 * 1024),
        new("10 MB/s", 10 * 1024 * 1024),
        new("25 MB/s", 25 * 1024 * 1024),
        new("50 MB/s", 50 * 1024 * 1024),
    ];
}

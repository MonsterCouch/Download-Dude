using System.Diagnostics;

namespace DownloadDude.Core.Engine;

/// <summary>
/// Thread-safe token bucket bandwidth limiter shared across active workers.
/// Setting BytesPerSecond &lt;= 0 disables throttling.
/// </summary>
public sealed class TokenBucketRateLimiter
{
    private readonly object _lock = new();
    private long _bytesPerSecond;
    private double _availableTokens;
    private long _lastTimestamp;

    public TokenBucketRateLimiter(long bytesPerSecond = 0)
    {
        _bytesPerSecond = Math.Max(0, bytesPerSecond);
        _availableTokens = _bytesPerSecond;
        _lastTimestamp = Stopwatch.GetTimestamp();
    }

    public long BytesPerSecond
    {
        get => Volatile.Read(ref _bytesPerSecond);
        set
        {
            lock (_lock)
            {
                _bytesPerSecond = Math.Max(0, value);
                _availableTokens = Math.Min(_availableTokens, _bytesPerSecond);
                _lastTimestamp = Stopwatch.GetTimestamp();
            }
        }
    }

    public async ValueTask ThrottleAsync(int byteCount, CancellationToken ct)
    {
        if (byteCount <= 0 || BytesPerSecond <= 0)
            return;

        while (true)
        {
            int delayMs = 0;
            lock (_lock)
            {
                var limit = _bytesPerSecond;
                if (limit <= 0)
                    return;

                var now = Stopwatch.GetTimestamp();
                var elapsedSec = Stopwatch.GetElapsedTime(_lastTimestamp, now).TotalSeconds;
                _lastTimestamp = now;

                // Burst window up to 0.5 seconds so writes stay smooth
                var maxBurst = Math.Max(limit * 0.5, 65536);
                _availableTokens = Math.Min(maxBurst, _availableTokens + elapsedSec * limit);

                if (_availableTokens >= byteCount)
                {
                    _availableTokens -= byteCount;
                    return;
                }

                var deficit = byteCount - _availableTokens;
                _availableTokens = 0;
                delayMs = (int)Math.Ceiling(deficit / limit * 1000.0);
                delayMs = Math.Clamp(delayMs, 5, 500);
            }

            await Task.Delay(delayMs, ct).ConfigureAwait(false);
        }
    }
}

namespace MatAi.Core.Gateway;

/// <summary>One limit of requests: a key (<c>client:matbu</c>, <c>model:default</c>), how many and in which window.</summary>
public sealed record RateLimit(string Key, int Limit, TimeSpan Window, string Description);

/// <summary>
/// Counts requests in fixed windows (a minute, a day), in memory: MatAi runs as one process, and a restart forgetting the counts of the current minute is harmless.
/// <see cref="TryTake"/> checks every limit first and counts the request only when all of them have room, so a refused request uses nothing up.
/// </summary>
public sealed class RateCounter
{
    private readonly Dictionary<string, (long Window, int Count)> _counts = new(StringComparer.Ordinal);
    private readonly Lock _lock = new();
    private readonly TimeProvider _clock;
    private DateTimeOffset _lastCleanup;

    public RateCounter(TimeProvider clock)
    {
        _clock = clock;
        _lastCleanup = clock.GetUtcNow();
    }

    /// <summary>Takes one request from every limit, or none: then the first limit that is full and the seconds until its window ends.</summary>
    public bool TryTake(IReadOnlyList<RateLimit> limits, out RateLimit? hit, out int retryAfterSeconds)
    {
        hit = null;
        retryAfterSeconds = 0;
        var now = _clock.GetUtcNow();
        lock (_lock)
        {
            Cleanup(now);
            foreach (var limit in limits)
            {
                var window = Window(now, limit.Window);
                var key = Key(limit);
                if (limit.Limit <= 0 || (_counts.TryGetValue(key, out var entry) && entry.Window == window && entry.Count >= limit.Limit))
                {
                    hit = limit;
                    var end = DateTimeOffset.FromUnixTimeMilliseconds((window + 1) * (long)limit.Window.TotalMilliseconds);
                    retryAfterSeconds = Math.Max(1, (int)Math.Ceiling((end - now).TotalSeconds));
                    return false;
                }
            }

            foreach (var limit in limits)
            {
                var window = Window(now, limit.Window);
                var key = Key(limit);
                _counts[key] = _counts.TryGetValue(key, out var entry) && entry.Window == window ? (window, entry.Count + 1) : (window, 1);
            }

            return true;
        }
    }

    /// <summary>Whether a limit is full now, without counting anything.</summary>
    public bool IsFull(RateLimit limit)
    {
        var now = _clock.GetUtcNow();
        lock (_lock)
        {
            return _counts.TryGetValue(Key(limit), out var entry) && entry.Window == Window(now, limit.Window) && entry.Count >= limit.Limit;
        }
    }

    /// <summary>Forgets every count (the tests).</summary>
    public void Clear()
    {
        lock (_lock)
        {
            _counts.Clear();
        }
    }

    private static string Key(RateLimit limit) => limit.Key + "|" + (long)limit.Window.TotalSeconds;

    private static long Window(DateTimeOffset now, TimeSpan window) => now.ToUnixTimeMilliseconds() / (long)window.TotalMilliseconds;

    private void Cleanup(DateTimeOffset now)
    {
        if (now - _lastCleanup < TimeSpan.FromMinutes(10))
        {
            return;
        }

        _lastCleanup = now;
        foreach (var key in _counts.Keys.ToList())
        {
            var seconds = long.Parse(key[(key.LastIndexOf('|') + 1)..], System.Globalization.CultureInfo.InvariantCulture);
            if (_counts[key].Window < Window(now, TimeSpan.FromSeconds(seconds)))
            {
                _counts.Remove(key);
            }
        }
    }
}

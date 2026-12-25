namespace SpaceBattle.Server;

/// <summary>Sliding-window limiter keyed by game and session.</summary>
public sealed class RateLimiter
{
    private readonly object _gate = new();
    private readonly Dictionary<string, Queue<DateTimeOffset>> _hits = new(StringComparer.Ordinal);
    private readonly Func<DateTimeOffset> _clock;

    public RateLimiter(Func<DateTimeOffset> clock)
    {
        ArgumentNullException.ThrowIfNull(clock);
        _clock = clock;
    }

    public int TrackedKeyCount
    {
        get
        {
            lock (_gate)
            {
                return _hits.Count;
            }
        }
    }

    public int Prune(TimeSpan window)
    {
        if (window <= TimeSpan.Zero)
        {
            throw new ArgumentOutOfRangeException(nameof(window));
        }

        lock (_gate)
        {
            var now = _clock();
            var removed = 0;
            foreach (var key in _hits.Keys.ToList())
            {
                var hits = _hits[key];
                while (hits.Count > 0 && hits.Peek() <= now - window)
                {
                    hits.Dequeue();
                }

                if (hits.Count == 0)
                {
                    _hits.Remove(key);
                    removed++;
                }
            }

            return removed;
        }
    }

    public bool TryAcquire(string key, int limit, TimeSpan window)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(key);
        if (limit <= 0)
        {
            throw new ArgumentOutOfRangeException(nameof(limit));
        }

        if (window <= TimeSpan.Zero)
        {
            throw new ArgumentOutOfRangeException(nameof(window));
        }

        lock (_gate)
        {
            var now = _clock();
            if (!_hits.TryGetValue(key, out var hits))
            {
                hits = new Queue<DateTimeOffset>();
                _hits[key] = hits;
            }

            while (hits.Count > 0 && hits.Peek() <= now - window)
            {
                hits.Dequeue();
            }

            if (hits.Count >= limit)
            {
                return false;
            }

            hits.Enqueue(now);
            return true;
        }
    }
}

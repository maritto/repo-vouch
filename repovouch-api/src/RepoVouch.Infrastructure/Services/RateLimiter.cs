namespace RepoVouch.Infrastructure.Services;

public enum RateWindow { Minute, Day }

public enum Bucket { Read, Checks }

/// <summary>State of one bucket after (or without) consuming.</summary>
public sealed record BucketSnapshot(Bucket Bucket, int Limit, int Remaining, DateTime ResetAt, int ResetSeconds);

/// <summary>
/// Fixed-window counters (SM 10.4): read windows align to the UTC minute, check windows to the UTC day.
/// State is in memory, per process (README: v1 assumes a single API instance), so it resets on restart.
/// </summary>
public sealed class RateLimiter(TimeProvider time)
{
    private readonly Dictionary<string, (DateTime WindowStart, int Used)> _state = new(StringComparer.Ordinal);
    private readonly Lock _lock = new();

    private DateTime Now => time.GetUtcNow().UtcDateTime;

    public static (DateTime Start, DateTime End) Window(RateWindow w, DateTime now)
    {
        if (w == RateWindow.Minute)
        {
            var start = new DateTime(now.Year, now.Month, now.Day, now.Hour, now.Minute, 0, DateTimeKind.Utc);
            return (start, start.AddMinutes(1));
        }
        var day = DateTime.SpecifyKind(now.Date, DateTimeKind.Utc);
        return (day, day.AddDays(1));
    }

    private int UsedLocked(string key, DateTime windowStart) =>
        _state.TryGetValue(key, out var s) && s.WindowStart == windowStart ? s.Used : 0;

    private BucketSnapshot Snapshot(Bucket bucket, int limit, int used, DateTime end, DateTime now) =>
        new(bucket, limit, Math.Max(0, limit - used), end, Math.Max(1, (int)Math.Ceiling((end - now).TotalSeconds)));

    public BucketSnapshot Peek(string key, Bucket bucket, int limit, RateWindow w)
    {
        var now = Now;
        var (start, end) = Window(w, now);
        lock (_lock) return Snapshot(bucket, limit, UsedLocked(key, start), end, now);
    }

    /// <summary>
    /// Consumes one unit in every given bucket, or none if any is exhausted. Returns the snapshot of the first bucket
    /// (or of the exhausted bucket on failure).
    /// </summary>
    public (bool Allowed, BucketSnapshot Snapshot) TryConsume(params (string Key, Bucket Bucket, int Limit, RateWindow Window)[] buckets) =>
        TryConsume(1, buckets);

    /// <summary>Consumes <paramref name="units"/> in every given bucket, or nothing if any bucket has fewer left.</summary>
    public (bool Allowed, BucketSnapshot Snapshot) TryConsume(int units, params (string Key, Bucket Bucket, int Limit, RateWindow Window)[] buckets)
    {
        var now = Now;
        lock (_lock)
        {
            Cleanup(now);
            foreach (var b in buckets)
            {
                var (start, end) = Window(b.Window, now);
                var used = UsedLocked(b.Key, start);
                if (used + units > b.Limit) return (false, Snapshot(b.Bucket, b.Limit, used, end, now));
            }

            BucketSnapshot? first = null;
            foreach (var b in buckets)
            {
                var (start, end) = Window(b.Window, now);
                var used = UsedLocked(b.Key, start) + units;
                _state[b.Key] = (start, used);
                first ??= Snapshot(b.Bucket, b.Limit, used, end, now);
            }
            return (true, first!);
        }
    }

    /// <summary>Gives back units (used when a later step rejects a request that already consumed them).</summary>
    public void Refund(string key, RateWindow w, int units = 1)
    {
        var now = Now;
        var (start, _) = Window(w, now);
        lock (_lock)
        {
            if (_state.TryGetValue(key, out var s) && s.WindowStart == start && s.Used > 0) _state[key] = (start, Math.Max(0, s.Used - units));
        }
    }

    private DateTime _lastCleanup;

    private void Cleanup(DateTime now)
    {
        if (now - _lastCleanup < TimeSpan.FromMinutes(5)) return;
        _lastCleanup = now;
        var dayStart = now.Date;
        foreach (var key in _state.Where(kv => kv.Value.WindowStart < dayStart || (kv.Key.EndsWith(":read", StringComparison.Ordinal) && kv.Value.WindowStart < now.AddMinutes(-1)))
                     .Select(kv => kv.Key).ToList())
            _state.Remove(key);
    }
}

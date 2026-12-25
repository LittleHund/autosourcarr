namespace AutoSourcarr.Core.Guests;

/// <summary>
/// 0.6.2 (GST-2): a request limit per key (a guest identity, an address) in a fixed window, in the way of the sign-in
/// slow-down (<c>LoginThrottle</c>): every request is counted before it is looked at, so parallel requests cannot
/// skip the limit; the table is bounded; expired entries are removed at most once per window. When the table is full
/// of live entries a new key is refused until one expires (it cannot grow, and nobody's count is dropped to make room).
/// In memory only: a restart starts the counts again.
/// </summary>
public sealed class GuestRateLimiter(int limit, TimeSpan window, int maxKeys = 20_000, Func<DateTimeOffset>? clock = null)
{
    private readonly Func<DateTimeOffset> _clock = clock ?? (() => DateTimeOffset.UtcNow);
    private readonly Dictionary<string, (long Since, int Count)> _counts = new(StringComparer.Ordinal);
    private readonly object _gate = new();
    private long _pruned;

    public int Limit => limit;
    public TimeSpan Window => window;

    /// <summary>Counts one request of <paramref name="key"/>. Null: allowed. Otherwise how long until the key's window ends.</summary>
    public TimeSpan? Hit(string key)
    {
        var now = _clock().UtcTicks;
        lock (_gate)
        {
            if (_counts.TryGetValue(key, out var entry) && now >= entry.Since && now - entry.Since < window.Ticks)
            {
                if (entry.Count >= limit) return TimeSpan.FromTicks(window.Ticks - (now - entry.Since));
                _counts[key] = (entry.Since, entry.Count + 1);
                return null;
            }
            if (entry.Count == 0 && _counts.Count >= maxKeys)
            {
                if (now - _pruned >= window.Ticks || now < _pruned)
                {
                    _pruned = now;
                    foreach (var old in _counts.Where(pair => now < pair.Value.Since || now - pair.Value.Since >= window.Ticks).Select(pair => pair.Key).ToArray()) _counts.Remove(old);
                }
                if (_counts.Count >= maxKeys) return window;
            }
            _counts[key] = (now, 1);
            return limit >= 1 ? null : window;
        }
    }

    /// <summary>Keys held (for tests of the bound).</summary>
    public int Keys { get { lock (_gate) return _counts.Count; } }
}

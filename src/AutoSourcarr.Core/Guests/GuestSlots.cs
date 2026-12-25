namespace AutoSourcarr.Core.Guests;

/// <summary>
/// 0.6.2 (security read 58, findings 2 and 4): places for guest work that runs at the same time, counted twice: all
/// guests together (<paramref name="total"/>) and one guest identity (<paramref name="perKey"/>, all its devices). One
/// guest can so never hold every place: the others still get theirs. In memory only; a key is held only while it has
/// a place, so the table is as large as <paramref name="total"/> at most.
/// </summary>
public sealed class GuestSlots(int total, int perKey)
{
    private readonly int _total = Math.Max(1, total), _perKey = Math.Clamp(perKey, 1, Math.Max(1, total));
    private readonly object _gate = new();
    private readonly Dictionary<string, int> _held = new(StringComparer.Ordinal);
    private TaskCompletionSource<bool>? _released;
    private int _all;

    public int Total => _total;
    public int PerKey => _perKey;
    /// <summary>Places taken now (for tests).</summary>
    public int Held { get { lock (_gate) return _all; } }

    /// <summary>A place for <paramref name="key"/> now, or null. <paramref name="keyBusy"/>: the key has all its own places
    /// (the caller answers "you are doing too much at once", not "the app is busy").</summary>
    public IDisposable? TryEnter(string key, out bool keyBusy)
    {
        ArgumentNullException.ThrowIfNull(key);
        lock (_gate) return Take(key, out keyBusy);
    }

    /// <summary>A place for <paramref name="key"/>, waiting up to <paramref name="wait"/> for one. Null: none in that time.</summary>
    public async ValueTask<(IDisposable? Place, bool KeyBusy)> EnterAsync(string key, TimeSpan wait, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(key);
        var deadline = Environment.TickCount64 + (long)Math.Max(0, wait.TotalMilliseconds);
        while (true)
        {
            Task released; bool keyBusy;
            lock (_gate)
            {
                if (Take(key, out keyBusy) is { } place) return (place, false);
                released = (_released ??= new(TaskCreationOptions.RunContinuationsAsynchronously)).Task;
            }
            var left = deadline - Environment.TickCount64;
            if (left <= 0) return (null, keyBusy);
            try { await released.WaitAsync(TimeSpan.FromMilliseconds(left), cancellationToken).ConfigureAwait(false); }
            catch (TimeoutException) { return (null, keyBusy); }
        }
    }

    // Under _gate.
    private Place? Take(string key, out bool keyBusy)
    {
        var mine = _held.GetValueOrDefault(key);
        keyBusy = mine >= _perKey;
        if (keyBusy || _all >= _total) return null;
        _held[key] = mine + 1; _all++;
        return new Place(this, key);
    }

    private void Release(string key)
    {
        TaskCompletionSource<bool>? waiting;
        lock (_gate)
        {
            if (_held.GetValueOrDefault(key) is var mine && mine <= 1) _held.Remove(key); else _held[key] = mine - 1;
            _all--;
            waiting = _released; _released = null;
        }
        waiting?.TrySetResult(true); // everyone waiting looks again; the number of waiters is bounded by the request limits
    }

    private sealed class Place(GuestSlots owner, string key) : IDisposable
    {
        private int _done;
        public void Dispose() { if (Interlocked.Exchange(ref _done, 1) == 0) owner.Release(key); }
    }
}

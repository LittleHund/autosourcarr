using AutoSourcarr.Core.Collections;
using AutoSourcarr.Core.Concurrency;
using AutoSourcarr.Core.Settings;

namespace AutoSourcarr.Core.Imaging;

public sealed record CoverData(ReadOnlyMemory<byte> Content, string ContentType);

/// <summary>
/// 0.6.0: a loader could not ask for the cover right now (local timeout, capacity or pacing deferral, source host down).
/// Hard rule 3: that says nothing about the cover, so the fill ends without the 30 s failure memory.
/// </summary>
public sealed class CoverLoadDeferredException(string message, bool timedOut, Exception? inner = null) : Exception(message, inner)
{
    public bool TimedOut { get; } = timedOut;
}

/// <summary>Bounded per-key cover fills with independent inline waiting, disk freshness and physical ownership.</summary>
public sealed class CoverCache : IAsyncDisposable
{
    public const int MaximumImageBytes = 32 * 1024 * 1024;
    private readonly CoverCacheFiles _files;
    private readonly Func<AutoSourcarrSettings> _settings;
    private readonly BoundedWorkScheduler _io;
    private readonly TimeProvider _clock;
    private readonly Func<double> _monotonic;
    private readonly object _gate = new(), _write = new();
    private readonly OperationOwner _owner = new();
    private readonly SemaphoreSlim _loaders, _clears = new(1, 1);
    private readonly Dictionary<string, Fill> _tasks = new(StringComparer.Ordinal);
    private readonly Dictionary<string, object> _generations = new(StringComparer.Ordinal);
    private readonly BoundedLruCache<string, double> _failures = new(2048);
    private readonly BoundedLruCache<string, Presence> _presence = new(4096);
    private readonly int _maximumPending;
    private readonly TimeSpan _loaderDeadline;
    private long _epoch;
    /// <summary>PERF-4: the cache size as last counted plus what was written since (-1: not counted yet). Guarded by _write.</summary>
    private long _bytes = -1;
    private int _evicted;
    private int _pending, _active;
    private bool _clearing, _closed;
    /// <summary>Whether shutdown has reached the cache (fills that finish now write nothing).</summary>
    internal bool Closed { get { lock (_gate) return _closed; } }
    private Task? _closing;
    private int _disposed;

    public CoverCache(string dataDirectory, Func<AutoSourcarrSettings> settings, BoundedWorkScheduler io, int maximumPending = 64,
        TimeSpan? loaderDeadline = null, TimeProvider? clock = null, Func<double>? monotonic = null)
    {
        _files = new(dataDirectory); _settings = settings; _io = io; _clock = clock ?? TimeProvider.System;
        _monotonic = monotonic ?? (() => (double)System.Diagnostics.Stopwatch.GetTimestamp() / System.Diagnostics.Stopwatch.Frequency);
        _maximumPending = Math.Max(1, maximumPending); _loaderDeadline = loaderDeadline ?? TimeSpan.FromSeconds(30);
        if (_loaderDeadline < TimeSpan.FromMilliseconds(10)) _loaderDeadline = TimeSpan.FromMilliseconds(10);
        if (_loaderDeadline.TotalMilliseconds > 4294967294) throw new ArgumentOutOfRangeException(nameof(loaderDeadline));
        _loaders = new(Math.Max(1, settings().CoverFetchConcurrency));
    }
    public (int Pending, int Active, int Failed, int Presence) Snapshot
    { get { lock (_gate) return (_pending, _active, _failures.Count, _presence.Count); } }
    /// <summary>Covers removed by the size limit since start (PERF-4).</summary>
    public int Evicted { get { lock (_gate) return _evicted; } }

    public CoverData? Read(string key)
    {
        using var owned = _owner.Enter(); return ReadCore(key);
    }
    public Task<CoverData?> ReadAsync(string key, CancellationToken cancellationToken = default) =>
        OwnedIoAsync(() => ReadCore(key), cancellationToken);
    private CoverData? ReadCore(string key)
    {
        var now = _clock.GetUtcNow(); var value = _files.Read(key, _settings().CoverCacheTtlSeconds, now);
        if (value is not null && _settings().CoverCacheMaxMb > 0) _files.MarkUsed(key, now);
        return value;
    }

    public void Write(string key, CoverData value)
    {
        using var owned = _owner.Enter(); lock (_write) { lock (_gate) if (_clearing || _closed) return; WriteCore(key, value); }
    }
    public Task WriteAsync(string key, CoverData value, CancellationToken cancellationToken = default) => OwnedIoAsync(() =>
    { lock (_write) { lock (_gate) if (_clearing || _closed) return 0; WriteCore(key, value); } return 0; }, cancellationToken);
    private void WriteCore(string key, CoverData value)
    {
        if (!_files.Write(key, value)) return;
        // A new cover makes its smaller copies stale (CoverThumbnails): they are made again from these bytes.
        var derived = CoverThumbnails.DerivedKeys(key);
        if (derived.Length != 0) { _files.Clear(derived); lock (_gate) foreach (var copy in derived) _presence.Remove(copy); }
        lock (_gate) { _epoch++; var ttl = _settings().CoverCacheTtlSeconds; Remember(key, true, Math.Min(30, ttl), ttl); }
        EnforceLimit(key, value.Content.Length);
    }

    /// <summary>
    /// PERF-4 (COVER_CACHE_MAX_MB): when the cache grows past its limit, the least recently used covers are removed until
    /// it is at 90 % of the limit. The size is counted once and then estimated from writes (a replaced cover counts twice
    /// until the next count, so the estimate only errs towards counting early). Caller holds _write.
    /// </summary>
    private void EnforceLimit(string written, int bytes)
    {
        var limit = (long)_settings().CoverCacheMaxMb * 1024 * 1024;
        if (limit <= 0) { _bytes = -1; return; }
        try
        {
            _bytes = _bytes < 0 ? _files.Size() : _bytes + bytes + 64;
            if (_bytes <= limit) return;
            var (remaining, removed) = _files.Trim(limit / 10 * 9, written);
            _bytes = remaining;
            if (removed > 0) lock (_gate) { _evicted += removed; _presence.Clear(); _epoch++; }
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or InvalidDataException) { _bytes = -1; }
    }

    /// <summary>A short-lived card hint only. Actual reads still validate their own regular file, bytes and TTL.</summary>
    public bool IsCached(string key)
    {
        IDisposable owned;
        try { owned = _owner.Enter(); } catch (OperationCanceledException) { return false; }
        using (owned)
        {
            long epoch; var ttl = _settings().CoverCacheTtlSeconds; var now = _monotonic();
            lock (_gate)
            {
                if (_presence.TryGet(key, out var known) && known.Deadline > now && known.Ttl == ttl) return known.Present;
                epoch = _epoch;
            }
            var remaining = _files.Remaining(key, ttl, _clock.GetUtcNow()); var present = remaining >= 0;
            lock (_gate)
            {
                if (epoch == _epoch) Remember(key, present, present ? Math.Min(30, remaining) : 5, ttl);
                else return _presence.TryGet(key, out var newer) && newer.Deadline > _monotonic() && newer.Ttl == ttl && newer.Present;
            }
            return present;
        }
    }

    public async Task<CoverData?> GetAsync(string key, Func<CancellationToken, Task<CoverData>> loader, TimeSpan? wait = null, CancellationToken cancellationToken = default)
    {
        using var request = _owner.Enter(); using var linked = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, _owner.CancellationToken);
        var cached = await _io.RunAsync(() => ReadCore(key), linked.Token).ConfigureAwait(false); if (cached is not null) return cached;
        Fill fill;
        lock (_gate)
        {
            if (_clearing || _closed) return null;
            if (_failures.TryGet(key, out var failure) && failure > _monotonic()) return null; _failures.Remove(key);
            if (!_tasks.TryGetValue(key, out fill!))
            {
                // Count physical fills, including invalidated ones still draining, rather than only visible dictionary entries.
                if (_pending >= _maximumPending) return null;
                var lease = _owner.Enter(); var generation = new object(); var stop = CancellationTokenSource.CreateLinkedTokenSource(_owner.CancellationToken);
                fill = new(generation, stop); _pending++; _generations[key] = generation; _tasks[key] = fill;
                fill.Work = FillAsync(key, fill, loader, lease); fill.Published.TrySetResult();
            }
        }
        var inline = wait ?? TimeSpan.FromSeconds(Math.Max(0, _settings().CoverInlineWait)); if (inline <= TimeSpan.Zero) return null;
        try { return await fill.Work.WaitAsync(inline, linked.Token).ConfigureAwait(false) ?? await _io.RunAsync(() => ReadCore(key), linked.Token).ConfigureAwait(false); }
        catch (TimeoutException) { return null; }
    }

    private async Task<CoverData?> FillAsync(string key, Fill fill, Func<CancellationToken, Task<CoverData>> loader, IDisposable lease)
    {
        await fill.Published.Task.ConfigureAwait(false); var active = false;
        using var deadline = new CancellationTokenSource(_loaderDeadline); using var linked = CancellationTokenSource.CreateLinkedTokenSource(fill.Stop.Token, deadline.Token);
        try
        {
            await _loaders.WaitAsync(linked.Token).ConfigureAwait(false); active = true; lock (_gate) _active++;
            CoverData value;
            try { value = await loader(linked.Token).ConfigureAwait(false); }
            finally { lock (_gate) _active--; _loaders.Release(); active = false; }
            linked.Token.ThrowIfCancellationRequested();
            if (value.Content.IsEmpty) throw new InvalidDataException("Empty cover response");
            var current = await _io.RunAsync(() =>
            {
                lock (_write)
                {
                    lock (_gate) if (_closed || _clearing || !_generations.TryGetValue(key, out var known) || !ReferenceEquals(known, fill.Generation)) return false;
                    WriteCore(key, value); return true;
                }
            }, linked.Token).ConfigureAwait(false);
            return current ? value : null;
        }
        // 0.6.0 (hard rule 3): the loader deadline is the cache's own time limit and includes the wait for a loader slot.
        // Running into it is a deferral like a stopped fill: nothing is remembered, so the next request loads again
        // instead of answering "no cover" for 30 s.
        catch (OperationCanceledException) { return null; }
        catch (CoverLoadDeferredException) { return null; }
        catch (Exception) { RememberFailure(key, fill.Generation); return null; }
        finally
        {
            if (active) { lock (_gate) _active--; _loaders.Release(); }
            lock (_gate)
            {
                if (_tasks.TryGetValue(key, out var current) && ReferenceEquals(current, fill)) _tasks.Remove(key);
                if (_generations.TryGetValue(key, out var generation) && ReferenceEquals(generation, fill.Generation)) _generations.Remove(key);
                _pending--;
            }
            fill.Stop.Dispose(); lease.Dispose();
        }
    }

    public int ClearKeys(IEnumerable<string> keys)
    {
        using var owned = _owner.Enter(); return ClearKeysCore(Keys(keys));
    }
    private int ClearKeysCore(IReadOnlyList<string> keys)
    {
        // The smaller copies of a cover leave with it.
        keys = keys.Concat(keys.SelectMany(CoverThumbnails.DerivedKeys)).Distinct(StringComparer.Ordinal).ToArray();
        lock (_write)
        {
            lock (_gate) { foreach (var key in keys) { _generations.Remove(key); _failures.Remove(key); _presence.Remove(key); } _epoch++; }
            var removed = _files.Clear(keys); _bytes = -1;
            lock (_gate) { _epoch++; foreach (var key in keys) Remember(key, false, 5, _settings().CoverCacheTtlSeconds); }
            return removed;
        }
    }
    public async Task<int> ClearKeysAsync(IEnumerable<string> keys, CancellationToken cancellationToken = default)
    {
        using var owned = _owner.Enter(); var selected = Keys(keys); using var linked = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, _owner.CancellationToken);
        await _clears.WaitAsync(linked.Token).ConfigureAwait(false);
        try
        {
            Fill[] captured;
            lock (_gate)
            {
                captured = selected.Select(key => _tasks.GetValueOrDefault(key)).OfType<Fill>().ToArray();
                foreach (var key in selected) { _tasks.Remove(key); _generations.Remove(key); }
            }
            var errors = await CancelAndDrainAsync(captured).ConfigureAwait(false);
            var result = await _io.RunAsync(() => ClearKeysCore(selected), CancellationToken.None).ConfigureAwait(false);
            if (errors.Count != 0) throw new AggregateException("Cover invalidation drained work with cancellation errors", errors);
            cancellationToken.ThrowIfCancellationRequested(); return result;
        }
        finally { _clears.Release(); }
    }
    public async Task<int> ClearAllAsync(CancellationToken cancellationToken = default)
    {
        using var owned = _owner.Enter(); using var linked = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, _owner.CancellationToken);
        await _clears.WaitAsync(linked.Token).ConfigureAwait(false);
        try
        {
            Fill[] captured;
            lock (_gate) { _clearing = true; captured = _tasks.Values.ToArray(); _tasks.Clear(); _generations.Clear(); _failures.Clear(); _presence.Clear(); _epoch++; }
            var errors = await CancelAndDrainAsync(captured).ConfigureAwait(false);
            var result = await _io.RunAsync(() => { lock (_write) { var removed = _files.ClearAll(); _bytes = -1; lock (_gate) { _presence.Clear(); _epoch++; } return removed; } }, CancellationToken.None).ConfigureAwait(false);
            if (errors.Count != 0) throw new AggregateException("Cover reset drained work with cancellation errors", errors);
            cancellationToken.ThrowIfCancellationRequested(); return result;
        }
        finally { lock (_gate) _clearing = false; _clears.Release(); }
    }
    public Task CloseAsync()
    {
        lock (_gate)
        {
            if (_closing is not null) return _closing; _closed = true; _generations.Clear();
            // StopAsync invokes cancellation outside its own lock and joins every physical lease.
            _closing = _owner.StopAsync(); return _closing;
        }
    }
    public async ValueTask DisposeAsync()
    {
        try { await CloseAsync().ConfigureAwait(false); }
        finally
        {
            if (Interlocked.Exchange(ref _disposed, 1) == 0)
                try { await _owner.DisposeAsync().ConfigureAwait(false); }
                finally { _loaders.Dispose(); _clears.Dispose(); }
        }
    }

    private async Task<T> OwnedIoAsync<T>(Func<T> operation, CancellationToken token)
    {
        using var owned = _owner.Enter(); using var linked = CancellationTokenSource.CreateLinkedTokenSource(token, _owner.CancellationToken);
        return await _io.RunAsync(operation, linked.Token).ConfigureAwait(false);
    }
    /// <summary>0.6.0: the last fill of this key failed for good less than 30 s ago (GetAsync answers null without loading).</summary>
    public bool RecentlyFailed(string key) { lock (_gate) return _failures.TryGet(key, out var until) && until > _monotonic(); }
    private void RememberFailure(string key, object generation)
    { lock (_gate) if (_generations.TryGetValue(key, out var known) && ReferenceEquals(known, generation)) _failures.Set(key, _monotonic() + 30); }
    private void Remember(string key, bool present, double seconds, double ttl) => _presence.Set(key, new(_monotonic() + Math.Max(0, seconds), present, ttl));
    private static string[] Keys(IEnumerable<string> keys) => keys.Where(key => !string.IsNullOrEmpty(key)).Distinct(StringComparer.Ordinal).ToArray();
    private static async Task<IReadOnlyList<Exception>> CancelAndDrainAsync(IEnumerable<Fill> fills)
    {
        var captured = fills.ToArray(); var errors = new List<Exception>();
        foreach (var fill in captured) try { await fill.Stop.CancelAsync().ConfigureAwait(false); } catch (ObjectDisposedException) { } catch (Exception error) { errors.Add(error); }
        foreach (var fill in captured) try { await fill.Work.ConfigureAwait(false); } catch (Exception error) { errors.Add(error); }
        return errors;
    }
    private sealed class Fill(object generation, CancellationTokenSource stop)
    {
        public object Generation { get; } = generation; public CancellationTokenSource Stop { get; } = stop;
        public TaskCompletionSource Published { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public Task<CoverData?> Work { get; set; } = Task.FromResult<CoverData?>(null);
    }
    private sealed record Presence(double Deadline, bool Present, double Ttl);
}

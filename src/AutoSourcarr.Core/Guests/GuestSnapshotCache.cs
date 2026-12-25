using System.Threading.Channels;
using AutoSourcarr.Core.Jobs;

namespace AutoSourcarr.Core.Guests;

/// <summary>One finished answer for guests: the HTTP status and the JSON body as bytes (already reduced to what a guest may see).</summary>
public sealed record GuestSnapshot(int Status, byte[] Body);

/// <summary>
/// 0.6.2 (PERF-11): the answers guests read, kept as finished snapshots. A guest request for a key that is held and
/// fresh is answered from memory: no database read, no catalogue write gate, no job, no scheduler. Everything else
/// goes to the builders of this cache (<see cref="Builders"/>, one by default): they run the read the snapshot is
/// made from, off the request path, one after the other. So whatever the number of guests, the database sees at most
/// that many guest reads at a time, and nothing a guest asks for waits in the request pipeline behind, or in front
/// of, an admin's request or a background job.
/// <list type="bullet">
/// <item>Refresh on change: <see cref="Changed"/> (called for the app's change events, <see cref="Follow"/>) makes
/// every held snapshot stale. A stale snapshot is rebuilt when a guest next asks for it; one build per key at a time,
/// and never more often than <see cref="MinimumFresh"/> for one key, so a busy background job that publishes events
/// all the time cannot turn guests into a constant stream of rebuilds.</item>
/// <item>A request waits for the build of its key at most <c>wait</c>; then it gets the stale snapshot when there is
/// one, else nothing (the route answers "preparing, retry").</item>
/// <item>Bounded: at most <see cref="MaximumEntries"/> snapshots and <see cref="MaximumBytes"/> bytes (least recently
/// used go first), and at most <see cref="MaximumPending"/> builds waiting; past that a miss is answered "retry".</item>
/// </list>
/// </summary>
public sealed class GuestSnapshotCache : IDisposable
{
    public int MaximumEntries { get; init; } = 256;
    public long MaximumBytes { get; init; } = 16L * 1024 * 1024;
    public int MaximumPending { get; init; } = 64;
    public TimeSpan MinimumFresh { get; init; } = TimeSpan.FromSeconds(2);
    public int Builders { get; }

    private sealed class Entry(string key)
    {
        public string Key { get; } = key;
        public GuestSnapshot? Value;
        public long BuiltAt, Generation = -1;
        public Task<GuestSnapshot?>? Building;
        public LinkedListNode<Entry>? Node;
    }

    private sealed record Work(Entry Entry, Func<CancellationToken, Task<GuestSnapshot>> Build, TaskCompletionSource<GuestSnapshot?> Done);

    private readonly object _gate = new();
    private readonly Dictionary<string, Entry> _entries = new(StringComparer.Ordinal);
    private readonly LinkedList<Entry> _recent = new(); // most recently used first
    private readonly Channel<Work> _queue = Channel.CreateUnbounded<Work>(); // bounded by _pending
    private readonly CancellationTokenSource _stop = new();
    private readonly Func<long> _milliseconds;
    private readonly List<Task> _workers = [];
    private long _generation, _bytes, _hits, _builds;
    private int _pending;

    public GuestSnapshotCache(int builders = 1, Func<long>? milliseconds = null)
    {
        Builders = Math.Clamp(builders, 1, 4);
        _milliseconds = milliseconds ?? (() => Environment.TickCount64);
        for (var index = 0; index < Builders; index++) _workers.Add(Task.Run(BuildLoopAsync));
    }

    /// <summary>Answers served from memory without a build.</summary>
    public long Hits => Interlocked.Read(ref _hits);
    /// <summary>Builds run (each is one read of the underlying data).</summary>
    public long Builds => Interlocked.Read(ref _builds);
    public int Entries { get { lock (_gate) return _entries.Count(pair => pair.Value.Value is not null); } }
    public long Bytes { get { lock (_gate) return _bytes; } }

    /// <summary>Something guests can see changed: every snapshot built before now is stale.</summary>
    public void Changed() { lock (_gate) _generation++; }

    /// <summary>
    /// Calls <see cref="Changed"/> for every event of <paramref name="topics"/> on the app's event stream, until the cache
    /// is disposed. A reader that fell behind (overflow, resync) counts as a change.
    /// </summary>
    public Task Follow(EventStream events, IReadOnlySet<string> topics) => Task.Run(async () =>
    {
        while (!_stop.IsCancellationRequested)
        {
            using var subscription = events.Subscribe(topics: topics);
            try
            {
                while (true)
                    if (await subscription.NextAsync(TimeSpan.FromMinutes(1), _stop.Token).ConfigureAwait(false) is not null) Changed();
            }
            catch (OperationCanceledException) { return; }
            catch (Exception error) when (error is EventStreamOverflowException or ChannelClosedException) { Changed(); }
        }
    });

    /// <summary>
    /// The snapshot of <paramref name="key"/>: from memory when it is fresh (built since the last change, or less than
    /// <see cref="MinimumFresh"/> ago; and younger than <paramref name="maximumAge"/>). Otherwise a build is queued
    /// (<paramref name="build"/> must not use anything of the request: it runs on a builder) and awaited for at most
    /// <paramref name="wait"/>. Null: nothing to answer yet.
    /// </summary>
    public async Task<GuestSnapshot?> GetAsync(string key, TimeSpan maximumAge, Func<CancellationToken, Task<GuestSnapshot>> build, TimeSpan wait, CancellationToken cancellationToken)
    {
        Task<GuestSnapshot?> building; GuestSnapshot? stale;
        lock (_gate)
        {
            if (_stop.IsCancellationRequested) return null; // shutting down: the route answers "retry"
            var now = _milliseconds();
            if (!_entries.TryGetValue(key, out var entry)) _entries[key] = entry = new Entry(key);
            stale = entry.Value;
            if (stale is not null)
            {
                Touch(entry);
                var age = now - entry.BuiltAt;
                if (age >= 0 && age < maximumAge.TotalMilliseconds && (entry.Generation == _generation || age < MinimumFresh.TotalMilliseconds))
                {
                    Interlocked.Increment(ref _hits);
                    return stale;
                }
            }
            if (entry.Building is null)
            {
                if (_pending >= MaximumPending)
                {
                    if (stale is null) _entries.Remove(key);
                    return stale;
                }
                var done = new TaskCompletionSource<GuestSnapshot?>(TaskCreationOptions.RunContinuationsAsynchronously);
                entry.Building = done.Task;
                _pending++;
                _queue.Writer.TryWrite(new Work(entry, build, done));
            }
            building = entry.Building;
        }
        try { return await building.WaitAsync(wait, cancellationToken).ConfigureAwait(false) ?? stale; }
        catch (TimeoutException) { return stale; }
    }

    private async Task BuildLoopAsync()
    {
        try
        {
            await foreach (var work in _queue.Reader.ReadAllAsync(_stop.Token).ConfigureAwait(false))
            {
                GuestSnapshot? built = null; long generation;
                // Read before the build: a change during the build leaves the snapshot stale, so it is built again.
                lock (_gate) generation = _generation;
                try { built = await work.Build(_stop.Token).ConfigureAwait(false); Interlocked.Increment(ref _builds); }
                catch (Exception error) when (error is not OutOfMemoryException) { _ = error; } // the request answers "retry"; the next one builds again
                lock (_gate)
                {
                    _pending--;
                    var entry = work.Entry;
                    entry.Building = null;
                    if (built is not null && _entries.TryGetValue(entry.Key, out var held) && ReferenceEquals(held, entry))
                    {
                        _bytes += built.Body.LongLength - (entry.Value?.Body.LongLength ?? 0);
                        entry.Value = built; entry.BuiltAt = _milliseconds(); entry.Generation = generation;
                        Touch(entry);
                        Trim();
                    }
                    else if (entry.Value is null && _entries.TryGetValue(entry.Key, out var empty) && ReferenceEquals(empty, entry)) _entries.Remove(entry.Key);
                }
                work.Done.TrySetResult(built);
            }
        }
        catch (OperationCanceledException) { }
    }

    // Under _gate.
    private void Touch(Entry entry)
    {
        if (entry.Node is { } node) _recent.Remove(node);
        entry.Node = _recent.AddFirst(entry);
    }

    // Under _gate: the least recently used snapshots go until the cache is inside its limits (never the one just stored alone).
    private void Trim()
    {
        while (_recent.Count > 1 && (_recent.Count > MaximumEntries || _bytes > MaximumBytes))
        {
            var last = _recent.Last!.Value;
            _recent.RemoveLast(); last.Node = null;
            _bytes -= last.Value?.Body.LongLength ?? 0;
            last.Value = null;
            if (last.Building is null) _entries.Remove(last.Key);
        }
    }

    public void Dispose()
    {
        if (_stop.IsCancellationRequested) return;
        _stop.Cancel();
        _queue.Writer.TryComplete();
        try { Task.WaitAll([.. _workers], TimeSpan.FromSeconds(5)); }
        catch (AggregateException) { }
    }
}

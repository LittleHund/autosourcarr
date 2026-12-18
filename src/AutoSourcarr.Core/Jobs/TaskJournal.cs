using System.Text.Json;
using System.Text.Json.Nodes;
using System.Threading.Channels;
using AutoSourcarr.Core.Concurrency;
using AutoSourcarr.Core.Privacy;
using AutoSourcarr.Core.Jobs;
using AutoSourcarr.Core.Persistence;

namespace AutoSourcarr.Core.Jobs;

public sealed class TaskJournal(SqliteDatabase database, TaskRegistry registry, BoundedWorkScheduler io, SupportPrivacy privacy,
    TimeSpan? flushInterval = null, Action<string>? log = null) : IAsyncDisposable
{
    // 0.6.0: task changes (every progress report) are saved at most once per interval and once at shutdown, not 150 ms
    // after each change: on a large catalogue the journal otherwise held the catalogue's write lock much of the time.
    private readonly TimeSpan _interval = flushInterval ?? TimeSpan.FromSeconds(3);
    private readonly CancellationTokenSource _stopping = new();
    // What the table holds per task id (the unredacted JSON it was written from); only rows that differ are written.
    // Touched under _flush only. Null until the first full write, and again after a failed one.
    private Dictionary<string, string>? _written;
    private int _writes;
    /// <summary>How many write transactions the journal has run (tests).</summary>
    public int Writes => Volatile.Read(ref _writes);
    private readonly Channel<bool> _changed = Channel.CreateBounded<bool>(new BoundedChannelOptions(1) { FullMode = BoundedChannelFullMode.DropWrite, SingleReader = true });
    private readonly SemaphoreSlim _flush = new(1, 1);
    private readonly SemaphoreSlim _lifecycle = new(1, 1);
    private readonly OperationOwner _owner = new();
    private readonly object _stopGate = new();
    private Task? _writer;
    private Task? _dispose;
    private bool _available;
    private string _error = "";
    public bool Available => Volatile.Read(ref _available);
    public string Error => Volatile.Read(ref _error);

    public async Task StartAsync(CancellationToken cancellationToken = default)
    {
        using var lease = _owner.Enter();
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, _owner.CancellationToken);
        await _lifecycle.WaitAsync(linked.Token).ConfigureAwait(false);
        try
        {
            if (_writer is not null) return;
            registry.HistoryStatus = () => (Available, Error);
            IReadOnlyList<TaskRecord> records;
            try { records = await io.RunAsync(Load, linked.Token).ConfigureAwait(false); }
            catch (Exception error) when (error is not OperationCanceledException)
            { Volatile.Write(ref _error, "Task history could not be loaded; existing rows retained. Check diagnostics and storage."); return; }
            registry.Restore(records); registry.Changed += Changed;
            Volatile.Write(ref _available, true);
            _writer = RunAsync(); Changed();
        }
        finally { _lifecycle.Release(); }
    }
    public async Task FlushAsync(CancellationToken cancellationToken = default)
    {
        using var lease = _owner.Enter();
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, _owner.CancellationToken);
        if (!Available) throw new InvalidOperationException("Task history is unavailable; existing rows are retained.");
        await FlushCoreAsync(linked.Token).ConfigureAwait(false);
    }
    public ValueTask DisposeAsync() { lock (_stopGate) return new(_dispose ??= StopAsync()); }
    private async Task StopAsync()
    {
        await _owner.StopAsync().ConfigureAwait(false);
        registry.Changed -= Changed; _changed.Writer.TryComplete(); _stopping.Cancel();
        try
        {
            if (_writer is not null) { await _writer.ConfigureAwait(false); await FlushCoreAsync(CancellationToken.None).ConfigureAwait(false); }
        }
        finally
        {
            Volatile.Write(ref _available, false); registry.HistoryStatus = null;
            await _owner.DisposeAsync().ConfigureAwait(false); _flush.Dispose(); _lifecycle.Dispose(); _stopping.Dispose();
        }
    }
    private void Changed() => _changed.Writer.TryWrite(true);
    private async Task RunAsync()
    {
        await foreach (var signal in _changed.Reader.ReadAllAsync().ConfigureAwait(false))
        {
            // Shutdown ends the wait; StopAsync then writes the last state itself.
            try { await Task.Delay(_interval, _stopping.Token).ConfigureAwait(false); }
            catch (OperationCanceledException) { return; }
            while (_changed.Reader.TryRead(out _)) { }
            try { await FlushCoreAsync(CancellationToken.None).ConfigureAwait(false); }
            catch (Exception error)
            {
                // 0.6.0: the message and chain, not only the type ("SqliteException" alone says nothing); logged once per distinct failure.
                string text;
                try { text = "Task history could not be saved: " + privacy.Text(Diagnostics.ErrorText.Of(error)); }
                catch (Exception) { text = "Task history could not be saved: " + error.GetType().Name; }
                if (Volatile.Read(ref _error) != text) { try { log?.Invoke(text); } catch (Exception) { } }
                Volatile.Write(ref _error, text);
            }
        }
    }
    private IReadOnlyList<TaskRecord> Load() => database.Read(DatabaseFile.Catalog, session => session.Query(
        "SELECT record_json FROM general_task_history ORDER BY updated_at DESC LIMIT 300").Select(row =>
    {
        var value = JsonSerializer.Deserialize<TaskRecord>(row.Text("record_json"), TaskRegistry.JsonOptions);
        if (value is null || value.Id.Length == 0 || value.State is not ("running" or "completed" or "failed")) throw new JsonException("Invalid general task history");
        return value;
    }).ToArray());
    private async Task FlushCoreAsync(CancellationToken token)
    {
        await _flush.WaitAsync(token).ConfigureAwait(false);
        try
        {
            var records = registry.PersistentSnapshot();
            await io.RunAsync(() => Write(records, token), token).ConfigureAwait(false);
            Volatile.Write(ref _error, "");
        }
        finally { _flush.Release(); }
    }
    private int Write(IReadOnlyList<TaskRecord> records, CancellationToken token)
    {
        using var metric = Diagnostics.RuntimeMetrics.Shared.Phase("journal");
        // 0.6.0: compare and redact before the write transaction (redaction is dozens of regex passes per row), and
        // write only the rows that changed; with nothing changed no transaction is opened at all.
        var known = _written; var next = new Dictionary<string, string>(records.Count, StringComparer.Ordinal);
        var changed = new List<(string Id, string Json, string At)>();
        foreach (var row in records)
        {
            var raw = JsonSerializer.Serialize(row, TaskRegistry.JsonOptions); next[row.Id] = raw;
            if (known is not null && known.TryGetValue(row.Id, out var before) && before == raw) continue;
            changed.Add((row.Id, privacy.Scrub(JsonNode.Parse(raw))!.ToJsonString(), row.UpdatedAt));
        }
        var removed = known?.Keys.Where(id => !next.ContainsKey(id)).ToArray();
        if (known is not null && changed.Count == 0 && removed!.Length == 0) return 0;
        _written = null; // a failed write leaves the table unknown: the next one is a full comparison again
        WriteCore(changed, removed is null ? JsonSerializer.Serialize(next.Keys) : null, removed, token);
        _written = next; Interlocked.Increment(ref _writes);
        return changed.Count;
    }

    /// <param name="keep">First write after a start or a failure: every id not in this JSON list is deleted.</param>
    private int WriteCore(IReadOnlyList<(string Id, string Json, string At)> changed, string? keep, string[]? removed, CancellationToken token) => database.Write(DatabaseFile.Catalog, session =>
    {
        if (keep is not null) session.Execute("DELETE FROM general_task_history WHERE id NOT IN(SELECT value FROM json_each($ids))", ("$ids", keep));
        else if (removed is { Length: > 0 }) session.Execute("DELETE FROM general_task_history WHERE id IN(SELECT value FROM json_each($ids))", ("$ids", JsonSerializer.Serialize(removed)));
        foreach (var row in changed)
            session.Execute("""
                INSERT INTO general_task_history(id,record_json,updated_at) VALUES($id,$json,$at)
                ON CONFLICT(id) DO UPDATE SET record_json=excluded.record_json,updated_at=excluded.updated_at
                WHERE general_task_history.record_json<>excluded.record_json
                """, ("$id", row.Id), ("$json", row.Json), ("$at", row.At));
        return changed.Count;
    }, token);
}

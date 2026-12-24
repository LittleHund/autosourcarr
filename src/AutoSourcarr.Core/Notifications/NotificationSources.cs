using System.Globalization;
using System.Text.Json.Nodes;
using AutoSourcarr.Core.Diagnostics;
using AutoSourcarr.Core.Jobs;
using AutoSourcarr.Core.Sources;

namespace AutoSourcarr.Core.Notifications;

/// <summary>
/// 0.6.1 (SET-11, PERF-8): reads the one event stream like a browser does and hands each event to the handlers of its
/// topic. Nothing is polled: a handler looks at the app's state only when an event says it changed. A handler gets
/// null when events were missed (the reader fell behind) and then looks at everything once. The reader has its own
/// bounded buffer, so a slow handler never holds a publisher.
/// </summary>
public sealed class NotificationEventPump(EventStream events, Action<string>? log = null) : IAsyncDisposable
{
    private readonly Dictionary<string, List<Action<AppEvent?>>> _handlers = new(StringComparer.Ordinal);
    private readonly CancellationTokenSource _stop = new();
    private EventSubscription? _subscription;
    private Task? _loop;

    public NotificationEventPump On(string topic, Action<AppEvent?> handler)
    {
        if (_loop is not null) throw new InvalidOperationException("Handlers are added before the start.");
        if (!_handlers.TryGetValue(topic, out var list)) _handlers[topic] = list = [];
        list.Add(handler);
        return this;
    }

    /// <summary>Subscribes now (events from here on are seen, and those still held are replayed) and starts reading.</summary>
    public void Start()
    {
        if (_loop is not null) return;
        _subscription = events.Subscribe(0, _handlers.Keys.ToHashSet(StringComparer.Ordinal));
        _loop = Task.Run(RunAsync);
    }

    private async Task RunAsync()
    {
        while (!_stop.IsCancellationRequested)
        {
            AppEvent? item;
            try { item = await _subscription!.NextAsync(TimeSpan.FromSeconds(30), _stop.Token).ConfigureAwait(false); }
            catch (OperationCanceledException) { return; }
            catch (EventStreamOverflowException)
            {
                _subscription!.Dispose();
                _subscription = events.Subscribe(null, _handlers.Keys.ToHashSet(StringComparer.Ordinal));
                Dispatch(null);
                continue;
            }
            if (item is null) continue;
            Dispatch(item.Topic == "resync" ? null : item);
        }
    }

    /// <summary>Runs the handlers of one event (null: all of them, to look at everything). Tests call it directly.</summary>
    public void Dispatch(AppEvent? item)
    {
        foreach (var handler in item is null ? _handlers.Values.SelectMany(list => list) : _handlers.GetValueOrDefault(item.Topic) ?? [])
        {
            try { handler(item); }
            catch (Exception error) when (error is not OutOfMemoryException) { try { log?.Invoke("A notification source failed (" + error.GetType().Name + ")."); } catch (Exception) { } }
        }
    }

    public async ValueTask DisposeAsync()
    {
        if (_stop.IsCancellationRequested) return;
        await _stop.CancelAsync().ConfigureAwait(false);
        if (_loop is not null) try { await _loop.ConfigureAwait(false); } catch (OperationCanceledException) { }
        _subscription?.Dispose();
    }
}

/// <summary>
/// What the app already raises, turned into notification events. Each method returns the handler for one topic; a
/// handler is only ever called from the pump's single reader, so its small memory of what it already reported needs no
/// lock. Hard rule 3 holds here too: a local deferral or timeout and a locked chapter are never reported as a source
/// problem or a failed task.
/// </summary>
public static class NotificationSources
{
    /// <summary>
    /// Topic <c>tasks</c>: a task that finished after <paramref name="since"/> (the start of this process, so restored
    /// history is not reported again). Failed: by its kind a failed restore, a failed update, a failed backup or a
    /// failed task. Completed restore: "A restore finished". Cancelled by the user and interrupted by a restart: nothing.
    /// </summary>
    public static Action<AppEvent?> Tasks(NotificationHub hub, TaskRegistry tasks, DateTimeOffset since)
    {
        var seen = new HashSet<string>(StringComparer.Ordinal);
        return _ =>
        {
            var rows = tasks.PersistentSnapshot();
            foreach (var row in rows)
            {
                if (row.State == "running" || !DateTimeOffset.TryParse(row.FinishedAt, CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal, out var finished)
                    || finished < since || !seen.Add(row.Id) || row.Interrupted || row.CancelRequested) continue;
                if (row.State == "completed")
                {
                    if (row.Kind == "instance-restore") hub.Raise(NotificationKinds.RestoreFinished, row.Message);
                    continue;
                }
                var reason = FirstLine(row.Error.Length > 0 ? row.Error : row.Message);
                var cause = SourceFailures.Kind(row.Error + " " + row.Message);
                if (cause is "deferred" or "locked") continue;
                var label = row.Kind.Length > 0 ? row.Name + " (" + row.Kind + ")" : row.Name;
                if (row.Kind == "instance-restore") hub.Raise(NotificationKinds.RestoreFailed, reason);
                else if (row.Kind == "instance-rollback") hub.Raise(NotificationKinds.UpdateFailed, row.Name + ": " + FirstLine(row.Message.Length > 0 ? row.Message : row.Error));
                else if (row.Kind.StartsWith("instance-backup", StringComparison.Ordinal)) hub.Raise(NotificationKinds.BackupFailed, row.Name + ": " + reason);
                else if (cause == "extension_incompatible") hub.Raise(NotificationKinds.ExtensionIncompatible, reason);
                else hub.Raise(NotificationKinds.TaskFailed, label + ": " + reason);
            }
            if (seen.Count > 2000) seen.IntersectWith(rows.Select(row => row.Id));
        };
    }

    /// <summary>Topic <c>errors</c>: a failed-login burst (urgent) and an extension that needs a newer AutoSourcarr, once per new occurrence.</summary>
    public static Action<AppEvent?> Errors(NotificationHub hub, ErrorRegistry errors)
    {
        var seen = new Dictionary<string, long>(StringComparer.Ordinal);
        return _ =>
        {
            var items = (errors.Snapshot(100, includeResolved: false)["items"] as JsonArray ?? []).OfType<JsonObject>().ToArray();
            foreach (var row in items)
            {
                var message = Text(row, "message");
                var kind = Text(row, "key") == "failed-login-burst" ? NotificationKinds.LoginBurst
                    : message.Contains(SourceFailures.ExtensionIncompatibleMarker, StringComparison.OrdinalIgnoreCase) ? NotificationKinds.ExtensionIncompatible : null;
                if (kind is null) continue;
                var id = Text(row, "id"); var count = row["count"] is JsonValue value && value.TryGetValue<long>(out var number) ? number : 1;
                if (seen.TryGetValue(id, out var before) && before >= count) continue;
                seen[id] = count;
                hub.Raise(kind, FirstLine(message));
            }
            if (seen.Count > 500) { var live = items.Select(row => Text(row, "id")).ToHashSet(StringComparer.Ordinal); foreach (var id in seen.Keys.Where(id => !live.Contains(id)).ToArray()) seen.Remove(id); }
        };
    }

    /// <summary>
    /// Topic <c>source-health</c>: a source the result tracker paused. The tracker already ignores local timeouts,
    /// capacity deferrals, locked chapters and failures of the app's own link to the source engine (hard rule 3), so a
    /// pause is a real outage: a block, a CAPTCHA, a rate limit or repeated errors. Reported once per pause.
    /// </summary>
    public static Action<AppEvent?> Sources(NotificationHub hub, SourceResultTracker results, Func<string, string?>? name = null)
    {
        var reported = new HashSet<string>(StringComparer.Ordinal);
        return _ =>
        {
            var rows = results.Snapshot().OfType<JsonObject>().ToDictionary(row => Text(row, "source_id"), StringComparer.Ordinal);
            reported.RemoveWhere(id => !results.Paused(id));
            foreach (var (id, row) in rows)
            {
                if (!results.Paused(id) || Text(row, "kind") is "deferred" or "timeout" or "locked" or "extension_incompatible" || !reported.Add(id)) continue;
                var label = name?.Invoke(id) is { Length: > 0 } known ? known : "Source " + id;
                hub.Raise(NotificationKinds.SourceAttention, label + " is paused: " + FirstLine(SourceFailures.Summary(Text(row, "last_error"), label)));
            }
        };
    }

    /// <summary>Topic <c>backups</c>: the start-time outcome "updated" (the database update of a new version finished).</summary>
    public static Action<AppEvent?> Backups(NotificationHub hub, string version) => item =>
    {
        if (item is not null && Text(item.Data, "change") == "updated") hub.Raise(NotificationKinds.UpdateFinished, "AutoSourcarr now runs version " + version + ".");
    };

    /// <summary>Topic <c>repairs</c>: a repair report that found a new address and waits for the admin (needs_confirmation), once per package and address.</summary>
    public static Action<AppEvent?> Repairs(NotificationHub hub, Func<string, JsonObject?> lastReport)
    {
        var reported = new Dictionary<string, string>(StringComparer.Ordinal);
        return item =>
        {
            if (item?.Data["packages"] is not JsonArray packages) return;
            foreach (var package in packages.Select(node => node is JsonValue value && value.TryGetValue<string>(out var text) ? text : "").Where(text => text.Length > 0))
            {
                var report = lastReport(package);
                if (report?["needs_confirmation"] is not JsonValue flag || !flag.TryGetValue<bool>(out var waiting) || !waiting) { reported.Remove(package); continue; }
                var host = Text(report, "proposed_new_host");
                if (reported.TryGetValue(package, out var before) && before == host) continue;
                reported[package] = host;
                hub.Raise(NotificationKinds.RepairProposal, package + ": a new address" + (host.Length > 0 ? " (" + host + ")" : "") + " was found and waits for your confirmation under Tasks, Repairs.");
            }
        };
    }

    private static string Text(JsonObject row, string name) => row[name] is JsonValue value && value.TryGetValue<string>(out var text) ? text : "";

    private static string FirstLine(string text)
    {
        var line = text.Trim().Split('\n', 2)[0].Trim();
        return line.Length > 300 ? line[..300] + "…" : line;
    }
}

using System.Globalization;
using System.Text.Json.Nodes;
using AutoSourcarr.Core.Privacy;
using AutoSourcarr.Core.Unicode;

namespace AutoSourcarr.Core.Diagnostics;

public sealed class ErrorRegistry(RuntimeIdentity identity, SupportPrivacy privacy, int maximumEntries = 100,
    Action<JsonObject>? recordLog = null, Func<DateTimeOffset>? clock = null)
{
    private readonly object _gate = new();
    private readonly Dictionary<string, LinkedListNode<JsonObject>> _items = new(StringComparer.Ordinal);
    private readonly LinkedList<JsonObject> _order = [];
    private readonly int _limit = Math.Max(20, maximumEntries);
    private readonly Func<DateTimeOffset> _clock = clock ?? (() => DateTimeOffset.UtcNow);
    /// <summary>Raised after an error is recorded, resolved or cleared (outside the lock); feeds the event stream.</summary>
    public event Action? Changed;

    /// <summary>0.6.0: never throws (a redaction timeout, a failing log callback or a failing Changed subscriber must not
    /// break the caller, which is usually already handling a failure); returns "" when the error could not be kept.</summary>
    public string Record(string component, string message, string? key = null, string severity = "error", string path = "", string method = "",
        int statusCode = 500, string errorType = "", string detail = "", JsonObject? sourceContext = null, bool pinned = false, JsonObject? context = null, Exception? exception = null)
    {
        try { return RecordCore(component, message, key, severity, path, method, statusCode, errorType, detail, sourceContext, pinned, context, exception); }
        catch (Exception) { return ""; }
    }

    /// <summary>0.6.0: one support-log line for a recorded error: message, error type and the exception chain with the
    /// innermost function of each link, so the log shows where an error came from. The row is already redacted.</summary>
    public static (string Source, string Message) LogLine(JsonObject row)
    {
        var message = D.Text(row, "message"); var text = new System.Text.StringBuilder(message);
        if (D.Text(row, "error_type") is { Length: > 0 } type) text.Append(" [").Append(type).Append(']');
        if (D.Text(row, "method") is { Length: > 0 } method) text.Append(' ').Append(method).Append(' ').Append(D.Text(row, "path"));
        var first = true;
        foreach (var link in row["exception_chain"] as JsonArray ?? [])
        {
            if (link is not JsonObject item) continue;
            text.Append(first ? " | " : " <- ").Append(D.Text(item, "type")); first = false;
            if (D.Text(item, "message") is { Length: > 0 } inner && !message.Contains(inner, StringComparison.Ordinal)) text.Append(": ").Append(inner);
            if ((item["frames"] as JsonArray)?.LastOrDefault() is JsonObject frame && D.Text(frame, "function") is { Length: > 0 } function)
            {
                text.Append(" (at ").Append(function);
                if (D.Text(frame, "file") is { Length: > 0 } file) text.Append(' ').Append(Path.GetFileName(file)).Append(':').Append(frame["line"]?.ToString());
                text.Append(')');
            }
        }
        return (D.Text(row, "component") is { Length: > 0 } component ? component : "AutoSourcarr", text.ToString());
    }

    private string RecordCore(string component, string message, string? key, string severity, string path, string method,
        int statusCode, string errorType, string detail, JsonObject? sourceContext, bool pinned, JsonObject? context, Exception? exception)
    {
        component = Cut(component.Length > 0 ? component : "AutoSourcarr", 120);
        message = Cut(privacy.Text(message.Length > 0 ? message : "Unknown error"), 2000);
        severity = severity.ToLowerInvariant(); if (severity is not ("error" or "warning")) severity = "error";
        var signature = Cut(privacy.Text(key ?? $"{component}|{method}|{path}|{errorType}|{message}"), 1200);
        var source = new JsonObject();
        if (sourceContext is not null)
            foreach (var field in new[] { "source_id", "source_name", "source_chapter_id", "source_chapter_url" })
                if (sourceContext.ContainsKey(field)) source[field] = Cut(sourceContext[field] is JsonValue value && value.TryGetValue<string>(out var text) ? text : sourceContext[field]?.ToJsonString() ?? "None", 500);
        source = privacy.Scrub(source)!.AsObject();
        var fullDetail = privacy.Text(detail); var chain = DiagnosticContext.ExceptionChain(exception, privacy);
        var metadata = new JsonObject { ["app_version"] = identity.Version, ["instance_id"] = identity.InstanceId,
            ["context"] = privacy.Scrub(context ?? new()), ["exception_chain"] = chain, ["detail_truncated"] = fullDetail.EnumerateRunes().Count() > 12000 };
        // 0.6.0: a failing log callback never loses the in-memory record.
        try
        {
            recordLog?.Invoke(new() { ["component"] = component, ["message"] = message, ["error_type"] = errorType, ["status_code"] = statusCode,
                ["path"] = privacy.Text(path), ["method"] = method, ["detail"] = Cut(fullDetail, 12000), ["exception_chain"] = chain.DeepClone() });
        }
        catch (Exception) { }
        var now = Now();
        string recorded;
        lock (_gate)
        {
            JsonObject item;
            if (_items.TryGetValue(signature, out var existing))
            {
                item = existing.Value; _order.Remove(existing); _order.AddLast(existing);
                item["count"] = D.Integer(item, "count") + 1; item["pinned"] = pinned || D.Flag(item, "pinned"); item.Remove("resolved_at");
            }
            else
            {
                item = new() { ["id"] = Guid.NewGuid().ToString("N")[..12], ["key"] = signature, ["component"] = component,
                    ["first_seen"] = now, ["count"] = 1L, ["pinned"] = pinned };
                _items.Add(signature, _order.AddLast(item));
            }
            item["last_seen"] = now; item["message"] = message; item["detail"] = Cut(fullDetail, 12000); item["source_context"] = source;
            item["status_code"] = statusCode; item["error_type"] = Cut(errorType, 160); item["path"] = Cut(privacy.Text(path), 500);
            item["method"] = Cut(method, 16); item["severity"] = severity; item["resolved"] = false;
            foreach (var (field, value) in metadata) item[field] = value?.DeepClone();
            var id = D.Text(item, "id");
            while (_items.Count > _limit)
            {
                var victim = _order.FirstOrDefault(row => D.Flag(row, "resolved")) ?? _order.FirstOrDefault(row => !D.Flag(row, "pinned")) ?? _order.First!.Value;
                Remove(D.Text(victim, "key"));
            }
            recorded = id;
        }
        try { Changed?.Invoke(); } catch (Exception) { }
        return recorded;
    }

    public int Resolve(string? key = null, string? component = null) => ResolveWhere((signature, row) => (key is null || signature == key) && (component is null || D.Text(row, "component") == component));
    public int ResolvePrefix(string prefix) => prefix.Length == 0 ? 0 : ResolveWhere((signature, _) => signature.StartsWith(prefix, StringComparison.Ordinal));
    public int Clear(bool resolvedOnly = true)
    {
        int cleared;
        lock (_gate)
        {
            var keys = _order.Where(row => !resolvedOnly || D.Flag(row, "resolved")).Select(row => D.Text(row, "key")).ToArray();
            foreach (var key in keys) Remove(key); cleared = keys.Length;
        }
        if (cleared > 0) Changed?.Invoke();
        return cleared;
    }
    public JsonObject Snapshot(int limit = 50, bool includeResolved = true)
    {
        limit = Math.Clamp(limit == 0 ? 50 : limit, 1, 100);
        JsonObject[] rows;
        lock (_gate) rows = _order.Select(row => (JsonObject)row.DeepClone()).ToArray();
        var active = rows.Where(row => !D.Flag(row, "resolved")).ToArray();
        var included = includeResolved ? rows : active;
        var shown = included.Reverse().OrderByDescending(row => D.Flag(row, "pinned") && !D.Flag(row, "resolved")).Take(limit).ToArray();
        var groups = DiagnosticGroups.Group(included); var activeGroups = DiagnosticGroups.Group(active);
        return new() { ["app_version"] = identity.Version, ["instance_id"] = identity.InstanceId, ["started_at"] = identity.StartedAt, ["captured_at"] = Now(),
            ["retention_limit"] = _limit, ["omitted_records"] = included.Length - shown.Length, ["groups"] = Array(groups.Take(limit)),
            ["grouped_active_count"] = activeGroups.Count, ["grouped_active_error_count"] = activeGroups.Count(row => D.Text(row, "severity") == "error"),
            ["grouped_active_warning_count"] = activeGroups.Count(row => D.Text(row, "severity") == "warning"), ["active_count"] = active.Length,
            ["active_error_count"] = active.Count(row => D.Text(row, "severity") == "error"), ["active_warning_count"] = active.Count(row => D.Text(row, "severity") == "warning"),
            ["history_count"] = rows.Length, ["items"] = new JsonArray(shown.Select(row => privacy.Scrub(row)).ToArray()) };
    }
    private int ResolveWhere(Func<string, JsonObject, bool> predicate)
    {
        var changed = 0; var now = Now();
        lock (_gate)
            foreach (var (signature, node) in _items)
                if (predicate(signature, node.Value) && !D.Flag(node.Value, "resolved"))
                { node.Value["resolved"] = true; node.Value["resolved_at"] = now; changed++; }
        if (changed > 0) Changed?.Invoke();
        return changed;
    }
    private void Remove(string key) { if (_items.Remove(key, out var node)) _order.Remove(node); }
    private string Now() => _clock().ToString("O", CultureInfo.InvariantCulture);
    private static string Cut(string text, int length) => UnicodeCaseFold.Truncate(text, length);
    private static JsonArray Array(IEnumerable<JsonObject> rows) => new(rows.Select(row => (JsonNode?)row.DeepClone()).ToArray());
}

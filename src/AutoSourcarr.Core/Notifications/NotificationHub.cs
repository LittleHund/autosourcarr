using System.Globalization;
using System.Text.Json.Nodes;
using AutoSourcarr.Core.Privacy;

namespace AutoSourcarr.Core.Notifications;

/// <summary>The instance-wide notification settings (NOTIFICATIONS_ENABLED, NOTIFICATION_GROUP_SECONDS, NOTIFICATION_QUIET_HOURS).</summary>
public sealed record NotificationOptions(bool Enabled, TimeSpan GroupWindow, QuietHours? Quiet)
{
    public static NotificationOptions Default { get; } = new(true, TimeSpan.FromMinutes(5), null);
}

/// <summary>
/// 0.6.1 (SET-11): the notification core. <see cref="Raise"/> only notes the event in memory (no I/O, never throws), so
/// the event stream, a job or a request never waits for a channel. One background loop does the rest:
/// <list type="bullet">
/// <item>Grouping: equal events (same kind and text) inside the window become one item with a count and the first and
/// last time. A non-urgent item is sent when its window closes; an urgent one is sent at once and its repeats inside
/// the window follow as one item.</item>
/// <item>Routing: an item goes to every channel target that at least one user chose for its kind. A non-urgent item
/// waits until the quiet hours of those users end (the earliest end wins); everything that waited for one target is
/// sent as one message.</item>
/// <item>Isolation: one send per target at a time, each with a timeout, at most <see cref="MaxParallel"/> at once. A
/// failed send is retried with back-off (or after the time the service names) and blocks only its own target.</item>
/// <item>Bounds: at most <see cref="MaxDeliveries"/> waiting deliveries and <see cref="MaxGroups"/> open groups; the
/// oldest is dropped and each target is told once how many were dropped.</item>
/// <item>Restart: open groups, waiting deliveries and the short history live in <c>notifications/state.json</c> and
/// <c>history.json</c> under the data folder (files, not a table: they must work in safe mode, when no database is
/// opened, and need no migration).</item>
/// </list>
/// Texts are scrubbed once, when the event is raised (SupportPrivacy), so no secret reaches a channel, the history or
/// the log.
/// </summary>
public sealed class NotificationHub : IAsyncDisposable
{
    public const string DefaultUser = "local:default";
    private readonly string? _statePath, _historyPath;
    private readonly IReadOnlyList<INotificationChannel> _channels;
    private readonly SupportPrivacy _privacy;
    private readonly Func<NotificationOptions> _options;
    private readonly Func<IReadOnlyList<string>>? _admins;
    private readonly Func<DateTimeOffset> _clock;
    private readonly TimeZoneInfo _zone;
    private readonly Action<string>? _log;
    private readonly object _gate = new(), _fileGate = new();
    private readonly Dictionary<string, Group> _groups = new(StringComparer.Ordinal);
    private readonly List<NotificationItem> _ready = [];
    private readonly List<Delivery> _deliveries = [];
    private readonly Dictionary<string, int> _dropped = new(StringComparer.Ordinal);
    private readonly Dictionary<string, DateTimeOffset> _blocked = new(StringComparer.Ordinal);
    private readonly HashSet<string> _sending = new(StringComparer.Ordinal);
    private readonly LinkedList<JsonObject> _history = [];
    private readonly SemaphoreSlim _signal = new(0), _slots;
    private readonly CancellationTokenSource _stop = new();
    private (long At, IReadOnlyList<NotificationTarget> Targets, HashSet<string> Listed)? _targets;
    private int _droppedAll, _inFlight;
    private bool _dirty, _historyDirty;
    private long _lastWrite;
    private Task? _loop;

    public NotificationHub(string? directory, IEnumerable<INotificationChannel> channels, NotificationPreferences preferences, SupportPrivacy privacy,
        Func<NotificationOptions>? options = null, Func<IReadOnlyList<string>>? admins = null, Func<DateTimeOffset>? clock = null,
        TimeZoneInfo? zone = null, Action<string>? log = null, int maxParallel = 4)
    {
        _channels = channels.ToArray(); Preferences = preferences; _privacy = privacy;
        _options = options ?? (() => NotificationOptions.Default); _admins = admins;
        _clock = clock ?? (() => DateTimeOffset.UtcNow); _zone = zone ?? TimeZoneInfo.Local; _log = log;
        MaxParallel = Math.Max(1, maxParallel); _slots = new(MaxParallel);
        if (directory is not null) { _statePath = Path.Combine(directory, "state.json"); _historyPath = Path.Combine(directory, "history.json"); }
        Load();
    }

    public NotificationPreferences Preferences { get; }
    public TimeZoneInfo Zone => _zone;
    public int MaxParallel { get; }
    public int MaxDeliveries { get; init; } = 500;
    public int MaxGroups { get; init; } = 200;
    public int MaxAttempts { get; init; } = 5;
    public int HistoryLimit { get; init; } = 100;
    /// <summary>The most items one message carries; the rest follow in the next message.</summary>
    public int MaxBatch { get; init; } = 20;
    public TimeSpan SendTimeout { get; init; } = TimeSpan.FromSeconds(30);
    /// <summary>0.6.1 (audit p11b): whether a profile may still receive (a current admin or owner, see
    /// <see cref="NotificationAccess"/>). Saved choices of anyone else do not count for any channel. Null: no rule (tests).</summary>
    public Func<string, bool>? MayReceive { get; init; }
    /// <summary>False while <see cref="MayReceive"/> cannot be answered yet (the accounts are not open at the very start):
    /// nothing is routed then, so what the start itself raised still reaches the right users a moment later.</summary>
    public Func<bool>? AccessReady { get; init; }
    /// <summary>The shortest time between two presses of the test button by one user (it sends at once, past grouping and the queue).</summary>
    public TimeSpan TestInterval { get; init; } = TimeSpan.FromSeconds(5);
    private readonly Dictionary<string, DateTimeOffset> _tests = new(StringComparer.Ordinal);

    /// <summary>False when this user pressed the test button less than <see cref="TestInterval"/> ago; else notes the press.</summary>
    public bool TryStartTest(string user)
    {
        var now = _clock();
        lock (_gate)
        {
            if (_tests.TryGetValue(user, out var last) && now >= last && now - last < TestInterval) return false;
            if (_tests.Count >= 1000) _tests.Clear();
            _tests[user] = now;
            return true;
        }
    }
    /// <summary>Wait before attempt n+1 after n failures: 30 s, 2 min, 10 min, 30 min.</summary>
    public Func<int, TimeSpan> Backoff { get; init; } = attempts => attempts switch
    { <= 1 => TimeSpan.FromSeconds(30), 2 => TimeSpan.FromMinutes(2), 3 => TimeSpan.FromMinutes(10), _ => TimeSpan.FromMinutes(30) };

    /// <summary>Notes an event. Never blocks on I/O and never throws: the caller is the event stream or a failing task.</summary>
    public void Raise(string kindId, string text)
    {
        try
        {
            var options = _options();
            if (!options.Enabled || NotificationKinds.Find(kindId) is not { } kind) return;
            text = Cut(_privacy.Text(text ?? "").Trim(), 500);
            var key = kind.Id + "|" + text;
            var now = _clock();
            lock (_gate)
            {
                if (_groups.TryGetValue(key, out var group))
                {
                    if (group.Count++ == 0) group.First = now;
                    group.Last = now;
                }
                else if (_groups.Count >= MaxGroups) _droppedAll++;
                else
                {
                    // An urgent event goes out at once; the group then only counts its repeats inside the window.
                    _groups[key] = new Group { Kind = kind.Id, Text = text, Count = kind.Urgent ? 0 : 1, First = now, Last = now, CloseAt = now + options.GroupWindow };
                    if (kind.Urgent) _ready.Add(new(kind.Id, kind.Title, text, true, 1, now, now));
                }
                _dirty = true;
            }
            Signal();
        }
        catch (Exception error) when (error is not OutOfMemoryException) { Log("A notification event was not kept: " + error.GetType().Name); }
    }

    /// <summary>Starts the background loop (the app; tests call <see cref="ProcessAsync"/> themselves with their own clock).</summary>
    public void Start() => _loop ??= Task.Run(RunAsync);

    /// <summary>Forgets the cached channel targets (a connection was added, changed or removed).</summary>
    public void InvalidateTargets() { lock (_gate) _targets = null; Signal(); }

    private async Task RunAsync()
    {
        while (!_stop.IsCancellationRequested)
        {
            try { _ = ProcessAsync(); }
            catch (Exception error) when (error is not OutOfMemoryException) { Log("The notification loop met an error: " + _privacy.Text(error.Message)); }
            try { await _signal.WaitAsync(NextDelay(), _stop.Token).ConfigureAwait(false); }
            catch (OperationCanceledException) { break; }
        }
    }

    private TimeSpan NextDelay()
    {
        var now = _clock();
        lock (_gate)
        {
            DateTimeOffset? next = null;
            void Consider(DateTimeOffset at) { if (next is null || at < next) next = at; }
            foreach (var group in _groups.Values) Consider(group.CloseAt);
            foreach (var delivery in _deliveries)
            {
                var at = delivery.Due > delivery.NextTry ? delivery.Due : delivery.NextTry;
                Consider(_blocked.TryGetValue(delivery.Target, out var until) && until > at ? until : at);
            }
            var wait = next is { } due ? due - now : TimeSpan.FromMinutes(1);
            if (_dirty || _historyDirty) wait = wait < TimeSpan.FromSeconds(1) ? wait : TimeSpan.FromSeconds(1);
            return wait < TimeSpan.FromMilliseconds(50) ? TimeSpan.FromMilliseconds(50) : wait > TimeSpan.FromMinutes(1) ? TimeSpan.FromMinutes(1) : wait;
        }
    }

    /// <summary>
    /// One pass: closes the groups whose window ended, routes their items, and starts a send for every target that has
    /// something due. The returned task ends when those sends ended (the loop does not wait for it).
    /// </summary>
    public Task ProcessAsync()
    {
        if (AccessReady is { } ready && !ready()) return Task.CompletedTask;
        var now = _clock();
        var (targets, listed) = Targets();
        var users = Recipients();
        var defaultQuiet = _options().Quiet;
        var sends = new List<(NotificationTarget Target, List<Delivery> Batch, int Dropped)>();
        lock (_gate)
        {
            foreach (var (key, group) in _groups.Where(pair => pair.Value.CloseAt <= now).ToArray())
            {
                _groups.Remove(key); _dirty = true;
                if (group.Count > 0 && NotificationKinds.Find(group.Kind) is { } kind)
                    _ready.Add(new(kind.Id, kind.Title, group.Text, kind.Urgent, group.Count, group.First, group.Last));
            }
            if (_droppedAll > 0)
            {
                foreach (var target in targets) _dropped[target.Id] = _dropped.GetValueOrDefault(target.Id) + _droppedAll;
                _droppedAll = 0; _dirty = true;
            }
            foreach (var item in _ready) Route(item, targets, users, defaultQuiet, now);
            if (_ready.Count > 0) { _ready.Clear(); _dirty = true; }
            // A target that is gone (connection removed or switched off) loses its waiting messages; one whose channel
            // could not be listed right now keeps them.
            var known = targets.Select(target => target.Id).ToHashSet(StringComparer.Ordinal);
            if (_deliveries.RemoveAll(delivery => listed.Contains(delivery.TargetType) && !known.Contains(delivery.Target) && !_sending.Contains(delivery.Target)) > 0) _dirty = true;
            foreach (var id in _dropped.Keys.Where(id => !known.Contains(id)).ToArray()) { _dropped.Remove(id); _dirty = true; }
            foreach (var target in targets)
            {
                if (_sending.Contains(target.Id) || _blocked.TryGetValue(target.Id, out var until) && until > now) continue;
                var batch = _deliveries.Where(delivery => delivery.Target == target.Id && delivery.Due <= now && delivery.NextTry <= now).Take(MaxBatch).ToList();
                var dropped = _dropped.GetValueOrDefault(target.Id);
                if (batch.Count == 0 && dropped == 0) continue;
                _sending.Add(target.Id); Interlocked.Increment(ref _inFlight);
                sends.Add((target, batch, dropped));
            }
        }
        Persist(force: false);
        return sends.Count == 0 ? Task.CompletedTask
            : Task.WhenAll(sends.Select(send => Task.Run(() => SendBatchAsync(send.Target, send.Batch, send.Dropped))));
    }

    private void Route(NotificationItem item, IReadOnlyList<NotificationTarget> targets, IReadOnlyList<string> users, QuietHours? defaultQuiet, DateTimeOffset now)
    {
        if (NotificationKinds.Find(item.Kind) is not { } kind) return;
        foreach (var target in targets)
        {
            var wanting = users.Where(user => (target.User is null || target.User == user) && Preferences.Of(user).Wants(kind, target.Choice)).ToArray();
            if (wanting.Length == 0) continue;
            var due = item.Urgent ? now : wanting.Min(user => Preferences.Of(user).QuietHours(defaultQuiet)?.EndsAt(now, _zone) ?? now);
            while (_deliveries.Count >= MaxDeliveries && _deliveries.FirstOrDefault(delivery => !_sending.Contains(delivery.Target)) is { } oldest)
            {
                _deliveries.Remove(oldest);
                _dropped[oldest.Target] = _dropped.GetValueOrDefault(oldest.Target) + 1;
            }
            _deliveries.Add(new Delivery { Target = target.Id, TargetType = target.Type, Item = item, Due = due, NextTry = now });
        }
    }

    private async Task SendBatchAsync(NotificationTarget target, List<Delivery> batch, int dropped)
    {
        var items = batch.Select(delivery => delivery.Item).ToList();
        var now = _clock();
        if (dropped > 0)
            items.Add(new(NotificationKinds.Dropped, "Notifications were dropped", dropped.ToString(CultureInfo.InvariantCulture)
                + (dropped == 1 ? " notification was" : " notifications were") + " dropped because too many were waiting.", false, 1, now, now));
        var message = new NotificationMessage(Guid.NewGuid().ToString("N"), items, now);
        var result = await SendAsync(target, message).ConfigureAwait(false);
        try
        {
            if (result is not null) Complete(target, batch, dropped, message, result);
        }
        finally
        {
            lock (_gate) _sending.Remove(target.Id);
            Interlocked.Decrement(ref _inFlight);
            Signal();
        }
    }

    /// <summary>One bounded send; null when the app is stopping (the delivery stays queued for the next start).</summary>
    private async Task<ChannelResult?> SendAsync(NotificationTarget target, NotificationMessage message)
    {
        var channel = _channels.FirstOrDefault(channel => channel.Type == target.Type);
        if (channel is null) return ChannelResult.Fail("This channel type is not available.", permanent: true);
        try { await _slots.WaitAsync(_stop.Token).ConfigureAwait(false); }
        catch (OperationCanceledException) { return null; }
        try
        {
            using var deadline = CancellationTokenSource.CreateLinkedTokenSource(_stop.Token);
            deadline.CancelAfter(SendTimeout);
            return await channel.SendAsync(target, message, deadline.Token).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (_stop.IsCancellationRequested) { return null; }
        catch (OperationCanceledException) { return ChannelResult.Fail("No answer within " + SendTimeout.TotalSeconds.ToString("0.#", CultureInfo.InvariantCulture) + " s."); }
        catch (Exception error) when (error is not OutOfMemoryException) { return ChannelResult.Fail(error.GetType().Name + ": " + error.Message); }
        finally { _slots.Release(); }
    }

    private void Complete(NotificationTarget target, List<Delivery> batch, int dropped, NotificationMessage message, ChannelResult result)
    {
        var now = _clock();
        var error = result.Ok ? "" : Cut(_privacy.Text(result.Error), 300);
        lock (_gate)
        {
            _dirty = true;
            if (result.Ok)
            {
                foreach (var delivery in batch) _deliveries.Remove(delivery);
                if (dropped > 0) { var left = _dropped.GetValueOrDefault(target.Id) - dropped; if (left > 0) _dropped[target.Id] = left; else _dropped.Remove(target.Id); }
                _blocked.Remove(target.Id);
                AddHistory(now, "sent", target, message, batch.Count == 0 ? 1 : batch.Max(delivery => delivery.Attempts) + 1, "");
                return;
            }
            foreach (var delivery in batch) delivery.Attempts++;
            var attempts = batch.Count == 0 ? 1 : batch.Max(delivery => delivery.Attempts);
            var wait = result.RetryAfter is { } asked ? asked < TimeSpan.FromSeconds(1) ? TimeSpan.FromSeconds(1) : asked > TimeSpan.FromHours(1) ? TimeSpan.FromHours(1) : asked : Backoff(attempts);
            var given = batch.Where(delivery => result.Permanent || delivery.Attempts >= MaxAttempts).ToList();
            foreach (var delivery in given) _deliveries.Remove(delivery);
            foreach (var delivery in batch.Except(given)) delivery.NextTry = now + wait;
            // The rest of this target's queue waits too, so messages keep their order and a broken service is not hammered.
            if (!result.Permanent) _blocked[target.Id] = now + wait;
            var gaveUp = given.Count == batch.Count && batch.Count > 0;
            AddHistory(now, gaveUp ? "failed" : "retry", target, message, attempts, error);
            Log("Notification to " + target.Label + " (" + target.Type + ") failed: " + error + (gaveUp ? " Given up after " + attempts.ToString(CultureInfo.InvariantCulture) + " attempts."
                : " Next attempt in " + Math.Round(wait.TotalSeconds).ToString(CultureInfo.InvariantCulture) + " s."));
        }
    }

    /// <summary>
    /// The "Send a test notification" button: one message now to the user's channels (or one of them), past grouping,
    /// quiet hours and the queue. Returns what each channel answered.
    /// </summary>
    public async Task<IReadOnlyList<(NotificationTarget Target, ChannelResult Result)>> SendTestAsync(string user, string? choice, CancellationToken cancellationToken)
    {
        var now = _clock();
        var results = new List<(NotificationTarget, ChannelResult)>();
        foreach (var target in Targets().Targets.Where(target => (target.User is null || target.User == user) && (choice is null || target.Choice == choice)))
        {
            cancellationToken.ThrowIfCancellationRequested();
            var message = new NotificationMessage(Guid.NewGuid().ToString("N"), [new(NotificationKinds.Test, "Test notification",
                "AutoSourcarr can reach this channel. Sent with the test button on the Notifications tab.", false, 1, now, now)], now, Test: true);
            var result = await SendAsync(target, message).ConfigureAwait(false) ?? ChannelResult.Fail("AutoSourcarr is stopping.");
            result = result with { Error = result.Ok ? "" : Cut(_privacy.Text(result.Error), 300) };
            lock (_gate) AddHistory(_clock(), result.Ok ? "sent" : "failed", target, message, 1, result.Error);
            results.Add((target, result));
        }
        Signal();
        return results;
    }

    /// <summary>The channel targets a user can choose from (shared ones and their own).</summary>
    public IReadOnlyList<NotificationTarget> TargetsFor(string user) => Targets().Targets.Where(target => target.User is null || target.User == user).ToArray();

    private (IReadOnlyList<NotificationTarget> Targets, HashSet<string> Listed) Targets()
    {
        lock (_gate)
            if (_targets is { } cached && Environment.TickCount64 - cached.At < 5000) return (cached.Targets, cached.Listed);
        var targets = new List<NotificationTarget>(); var listed = new HashSet<string>(StringComparer.Ordinal);
        foreach (var channel in _channels)
        {
            try { targets.AddRange(channel.Targets()); listed.Add(channel.Type); }
            catch (Exception error) when (error is not OutOfMemoryException) { Log("The " + channel.Label + " channels could not be read: " + _privacy.Text(error.Message)); }
        }
        lock (_gate) _targets = (Environment.TickCount64, targets, listed);
        return (targets, listed);
    }

    /// <summary>
    /// Whose choices count: every admin and owner account, plus the profiles that saved choices (an external sign-in
    /// has no account). A saved profile of an account that is no longer an admin is ignored. With nobody known, one
    /// default profile stands in, so urgent messages still go out.
    /// </summary>
    private IReadOnlyList<string> Recipients()
    {
        IReadOnlyList<string> admins = [];
        try { admins = _admins?.Invoke() ?? []; }
        catch (Exception error) when (error is not OutOfMemoryException) { Log("The accounts could not be read for notifications: " + _privacy.Text(error.Message)); }
        var users = admins.Concat(Preferences.SavedUsers().Where(user => _admins is null || !user.StartsWith("account:", StringComparison.Ordinal) || admins.Contains(user)))
            .Distinct(StringComparer.Ordinal).Where(user => MayReceive is null || MayReceive(user)).ToArray();
        return users.Length > 0 ? users : [DefaultUser];
    }

    /// <summary>
    /// The last sent, retried and failed messages, newest first. Texts were scrubbed when they were recorded.
    /// 0.6.1 (audit p11b): only the rows of instance-wide channels and of <paramref name="user"/>'s own devices; a
    /// row of another user's device (its name, that it exists) is not shown, and the stored user is never returned.
    /// </summary>
    public JsonArray History(string? user)
    {
        lock (_gate)
            return new JsonArray(_history.Reverse().Where(row => RowUser(row) is { } owner && (owner.Length == 0 || owner == user)).Select(row =>
            {
                var copy = (JsonObject)row.DeepClone(); copy.Remove("user");
                return (JsonNode?)copy;
            }).ToArray());
    }

    /// <summary>The user a history row belongs to, "" for an instance-wide channel; null for a per-user row that names nobody (never shown).</summary>
    private static string? RowUser(JsonObject row) => row["user"] is JsonValue value && value.TryGetValue<string>(out var user) ? user
        : _perUserTypes.Contains(Text(row, "type")) ? null : "";
    private static readonly string[] _perUserTypes = [Push.WebPushChannel.ChannelType];

    /// <summary>Counts for the Notifications tab: waiting messages, open groups and dropped ones not yet reported.</summary>
    public JsonObject Status()
    {
        lock (_gate)
            return new JsonObject { ["waiting"] = _deliveries.Count, ["grouping"] = _groups.Count(pair => pair.Value.Count > 0) + _ready.Count, ["dropped"] = _dropped.Values.Sum() + _droppedAll };
    }

    private void AddHistory(DateTimeOffset at, string status, NotificationTarget target, NotificationMessage message, int attempts, string error)
    {
        _history.AddLast(new JsonObject
        {
            ["at"] = Stamp(at), ["status"] = status, ["kind"] = message.Kind, ["title"] = message.Title, ["channel"] = target.Label, ["type"] = target.Type,
            ["items"] = message.Items.Count, ["count"] = message.Items.Sum(item => item.Count), ["attempts"] = attempts, ["error"] = error, ["test"] = message.Test,
            ["user"] = target.User ?? "",
        });
        while (_history.Count > HistoryLimit) _history.RemoveFirst();
        _historyDirty = true;
    }

    /// <summary>Writes the queue and the history now (shutdown, tests).</summary>
    public void Flush() => Persist(force: true);

    private void Persist(bool force)
    {
        JsonObject? state = null, history = null;
        lock (_gate)
        {
            if (!force && Environment.TickCount64 - _lastWrite < 1000) return;
            if (_dirty)
            {
                var dropped = new JsonObject();
                foreach (var (target, count) in _dropped) dropped[target] = count;
                state = new JsonObject
                {
                    ["version"] = 1, ["dropped"] = dropped, ["dropped_all"] = _droppedAll,
                    ["groups"] = new JsonArray(_groups.Values.Select(group => (JsonNode?)new JsonObject
                    {
                        ["kind"] = group.Kind, ["text"] = group.Text, ["count"] = group.Count, ["first"] = Stamp(group.First), ["last"] = Stamp(group.Last), ["close_at"] = Stamp(group.CloseAt),
                    }).ToArray()),
                    ["ready"] = new JsonArray(_ready.Select(item => (JsonNode?)ItemJson(item)).ToArray()),
                    ["deliveries"] = new JsonArray(_deliveries.Select(delivery => (JsonNode?)new JsonObject
                    {
                        ["target"] = delivery.Target, ["type"] = delivery.TargetType, ["item"] = ItemJson(delivery.Item), ["due"] = Stamp(delivery.Due),
                        ["next_try"] = Stamp(delivery.NextTry), ["attempts"] = delivery.Attempts,
                    }).ToArray()),
                };
                _dirty = false;
            }
            if (_historyDirty) { history = new JsonObject { ["version"] = 1, ["items"] = new JsonArray(_history.Select(row => row.DeepClone()).ToArray()) }; _historyDirty = false; }
            if (state is not null || history is not null) _lastWrite = Environment.TickCount64;
        }
        if (state is null && history is null) return;
        try
        {
            lock (_fileGate)
            {
                if (state is not null) NotificationFiles.Write(_statePath, state);
                if (history is not null) NotificationFiles.Write(_historyPath, history);
            }
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException)
        {
            // Kept in memory and written again with the next change; a full disk must not stop the sends.
            lock (_gate) { _dirty |= state is not null; _historyDirty |= history is not null; }
            Log("The notification queue could not be saved: " + _privacy.Text(error.Message));
        }
    }

    private void Load()
    {
        if (NotificationFiles.Read(_historyPath)?["items"] is JsonArray rows)
            foreach (var row in rows.OfType<JsonObject>().TakeLast(HistoryLimit)) _history.AddLast((JsonObject)row.DeepClone());
        if (NotificationFiles.Read(_statePath) is not { } state) return;
        foreach (var row in (state["groups"] as JsonArray ?? []).OfType<JsonObject>())
            if (Text(row, "kind") is { Length: > 0 } kind && NotificationKinds.Find(kind) is not null && _groups.Count < MaxGroups)
                _groups[kind + "|" + Text(row, "text")] = new Group { Kind = kind, Text = Text(row, "text"), Count = Number(row, "count"), First = Time(row, "first"), Last = Time(row, "last"), CloseAt = Time(row, "close_at") };
        foreach (var row in (state["ready"] as JsonArray ?? []).OfType<JsonObject>())
            if (Item(row) is { } item) _ready.Add(item);
        foreach (var row in (state["deliveries"] as JsonArray ?? []).OfType<JsonObject>())
            if (row["item"] is JsonObject saved && Item(saved) is { } item && Text(row, "target").Length > 0 && _deliveries.Count < MaxDeliveries)
                _deliveries.Add(new Delivery { Target = Text(row, "target"), TargetType = Text(row, "type"), Item = item, Due = Time(row, "due"), NextTry = Time(row, "next_try"), Attempts = Number(row, "attempts") });
        foreach (var (target, count) in state["dropped"] as JsonObject ?? [])
            if (count is JsonValue value && value.TryGetValue<int>(out var number) && number > 0) _dropped[target] = number;
        _droppedAll = Math.Max(0, Number(state, "dropped_all"));
    }

    private static JsonObject ItemJson(NotificationItem item) => new()
    {
        ["kind"] = item.Kind, ["title"] = item.Title, ["text"] = item.Text, ["urgent"] = item.Urgent, ["count"] = item.Count, ["first"] = Stamp(item.First), ["last"] = Stamp(item.Last),
    };

    private static NotificationItem? Item(JsonObject row) => Text(row, "kind") is { Length: > 0 } kind
        ? new(kind, Text(row, "title"), Text(row, "text"), row["urgent"] is JsonValue flag && flag.TryGetValue<bool>(out var urgent) && urgent, Math.Max(1, Number(row, "count")), Time(row, "first"), Time(row, "last")) : null;

    private static string Text(JsonObject row, string name) => row[name] is JsonValue value && value.TryGetValue<string>(out var text) ? text : "";
    private static int Number(JsonObject row, string name) => row[name] is JsonValue value && value.TryGetValue<int>(out var number) ? number : 0;
    private static DateTimeOffset Time(JsonObject row, string name) =>
        DateTimeOffset.TryParse(Text(row, name), CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal, out var time) ? time : DateTimeOffset.MinValue;
    private static string Stamp(DateTimeOffset value) => value.ToUniversalTime().ToString("O", CultureInfo.InvariantCulture);
    private static string Cut(string text, int length) => text.Length <= length ? text : text[..(char.IsHighSurrogate(text[length - 1]) ? length - 1 : length)] + "…";

    private void Signal() { try { if (_signal.CurrentCount == 0) _signal.Release(); } catch (ObjectDisposedException) { } }

    private void Log(string line) { try { _log?.Invoke(line); } catch (Exception error) when (error is not OutOfMemoryException) { } }

    public async ValueTask DisposeAsync()
    {
        if (_stop.IsCancellationRequested) return;
        await _stop.CancelAsync().ConfigureAwait(false);
        if (_loop is not null) try { await _loop.ConfigureAwait(false); } catch (OperationCanceledException) { }
        // Sends in flight see the cancellation; what they did not finish stays in the queue file.
        for (var waited = 0; Volatile.Read(ref _inFlight) > 0 && waited < 100; waited++) await Task.Delay(50).ConfigureAwait(false);
        Flush();
    }

    private sealed class Group
    {
        public required string Kind { get; init; }
        public required string Text { get; init; }
        public int Count { get; set; }
        public DateTimeOffset First { get; set; }
        public DateTimeOffset Last { get; set; }
        public DateTimeOffset CloseAt { get; init; }
    }

    private sealed class Delivery
    {
        public required string Target { get; init; }
        public required string TargetType { get; init; }
        public required NotificationItem Item { get; init; }
        public DateTimeOffset Due { get; init; }
        public DateTimeOffset NextTry { get; set; }
        public int Attempts { get; set; }
    }
}

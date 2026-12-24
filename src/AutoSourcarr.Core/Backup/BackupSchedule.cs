using System.Globalization;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using AutoSourcarr.Core.Settings;

namespace AutoSourcarr.Core.Backup;

/// <summary>
/// 0.6.1 (SET-10): the six BACKUP_SCHEDULE_* settings as the schedule uses them. Values a Compose variable can carry
/// past the Settings page (a time that is no time, a count outside its limits) fall back to the default or the
/// nearest limit, and <see cref="Problem"/> says so; the schedule never stops over them.
/// </summary>
public sealed record BackupScheduleOptions(bool Enabled, TimeOnly Time, int KeepDaily, int KeepWeekly, DayOfWeek Weekday, int KeepMonthly, string? Problem = null)
{
    public const string DefaultTime = "03:00";
    public const int MaxDaily = 365, MaxWeekly = 104, MaxMonthly = 120;
    public const string TimeMessage = "Backup time: use the 24-hour form HH:MM, for example 03:00 or 21:30.";

    /// <summary>The weekday names of BACKUP_SCHEDULE_WEEKDAY, in <see cref="DayOfWeek"/> order.</summary>
    public static readonly string[] Weekdays = ["sunday", "monday", "tuesday", "wednesday", "thursday", "friday", "saturday"];

    public static readonly string[] Keys =
        ["BACKUP_SCHEDULE_ENABLED", "BACKUP_SCHEDULE_TIME", "BACKUP_SCHEDULE_KEEP_DAILY", "BACKUP_SCHEDULE_KEEP_WEEKLY", "BACKUP_SCHEDULE_WEEKDAY", "BACKUP_SCHEDULE_KEEP_MONTHLY"];

    public static BackupScheduleOptions Default { get; } = new(false, new TimeOnly(3, 0), 7, 4, DayOfWeek.Sunday, 0);

    /// <summary>"3:00" or "03:00" as "03:00"; null when it is not a time of day.</summary>
    public static string? NormalizeTime(string? text) =>
        TimeOnly.TryParseExact((text ?? "").Trim(), ["H:mm", "HH:mm"], CultureInfo.InvariantCulture, DateTimeStyles.None, out var time)
            ? time.ToString("HH:mm", CultureInfo.InvariantCulture) : null;

    private static (int Minimum, int Maximum, string Name)? Limits(string key) => key switch
    {
        "BACKUP_SCHEDULE_KEEP_DAILY" => (1, MaxDaily, "Daily backups to keep"),
        "BACKUP_SCHEDULE_KEEP_WEEKLY" => (0, MaxWeekly, "Weekly backups to keep"),
        "BACKUP_SCHEDULE_KEEP_MONTHLY" => (0, MaxMonthly, "Monthly backups to keep"),
        _ => null,
    };

    /// <summary>The plain message for a count outside its limits; null for a good value and for every other setting.</summary>
    public static string? CountProblem(string key, double value) => Limits(key) is { } limit && (value < limit.Minimum || value > limit.Maximum)
        ? FormattableString.Invariant($"{limit.Name}: use a whole number from {limit.Minimum} to {limit.Maximum}{(limit.Minimum == 0 ? " (0 keeps none)" : "")}.") : null;

    public static BackupScheduleOptions From(AutoSourcarrSettings settings)
    {
        ArgumentNullException.ThrowIfNull(settings);
        var all = SettingsLoader.ToEnvironment(settings);
        return From(Keys.ToDictionary(key => key, key => all.GetValueOrDefault(key), StringComparer.Ordinal));
    }

    /// <summary>From the effective setting texts (SettingsEditor.Effective), so a saved change applies without a restart.</summary>
    public static BackupScheduleOptions From(IReadOnlyDictionary<string, string?> values)
    {
        ArgumentNullException.ThrowIfNull(values);
        var problems = new List<string>();
        string Text(string key) => (values.GetValueOrDefault(key) ?? "").Trim();
        int Count(string key, int fallback)
        {
            var (minimum, maximum, name) = Limits(key)!.Value;
            if (Text(key).Length == 0) return fallback;
            if (!int.TryParse(Text(key), NumberStyles.AllowLeadingSign, CultureInfo.InvariantCulture, out var number))
            {
                problems.Add(FormattableString.Invariant($"{name} ({key}) is not a whole number; {fallback} is used."));
                return fallback;
            }
            if (number >= minimum && number <= maximum) return number;
            var used = Math.Clamp(number, minimum, maximum);
            problems.Add(FormattableString.Invariant($"{name} ({key}) must be {minimum} to {maximum}; {used} is used."));
            return used;
        }
        var enabled = Text("BACKUP_SCHEDULE_ENABLED").ToLowerInvariant() is "true" or "1" or "yes" or "on" or "t" or "y";
        var time = Default.Time;
        if (Text("BACKUP_SCHEDULE_TIME").Length > 0)
        {
            if (NormalizeTime(Text("BACKUP_SCHEDULE_TIME")) is { } normal) time = TimeOnly.ParseExact(normal, "HH:mm", CultureInfo.InvariantCulture);
            else problems.Add("The backup time (BACKUP_SCHEDULE_TIME) is not a time of day in the form HH:MM; " + DefaultTime + " is used.");
        }
        var weekday = Default.Weekday;
        if (Text("BACKUP_SCHEDULE_WEEKDAY").Length > 0)
        {
            var index = Array.IndexOf(Weekdays, Text("BACKUP_SCHEDULE_WEEKDAY").ToLowerInvariant());
            if (index >= 0) weekday = (DayOfWeek)index;
            else problems.Add("The weekly backup day (BACKUP_SCHEDULE_WEEKDAY) is not a weekday name; sunday is used.");
        }
        return new(enabled, time, Count("BACKUP_SCHEDULE_KEEP_DAILY", Default.KeepDaily), Count("BACKUP_SCHEDULE_KEEP_WEEKLY", Default.KeepWeekly), weekday,
            Count("BACKUP_SCHEDULE_KEEP_MONTHLY", Default.KeepMonthly), problems.Count == 0 ? null : string.Join(' ', problems));
    }
}

/// <summary>
/// 0.6.1 (SET-10) retention of scheduled backups. Only backups of kind "scheduled" are ever chosen for removal: manual
/// backups, automatic backups before an update, pre-restore backups and the database files a restore sets aside
/// (*.before-restore-&lt;UTC&gt;, which are not backups in this store at all) are not looked at.
/// <para>Kept are: the newest <c>KeepDaily</c> scheduled backups; the newest <c>KeepWeekly</c> weekly ones (the newest
/// backup of each local day that is the chosen weekday); the newest <c>KeepMonthly</c> monthly ones (the first backup of
/// each local calendar month). One backup can count for several rules. A backup whose date cannot be read is kept.</para>
/// </summary>
public static class BackupRetention
{
    public static (IReadOnlyList<BackupSummary> Keep, IReadOnlyList<BackupSummary> Remove) Plan(IEnumerable<BackupSummary> backups,
        BackupScheduleOptions options, TimeZoneInfo zone)
    {
        ArgumentNullException.ThrowIfNull(backups); ArgumentNullException.ThrowIfNull(options); ArgumentNullException.ThrowIfNull(zone);
        var scheduled = backups.Where(row => row.Kind == InstanceBackupStore.ScheduledKind).ToArray();
        var keep = new HashSet<string>(StringComparer.Ordinal);
        var dated = new List<(BackupSummary Row, DateTimeOffset At, DateOnly Day)>();
        foreach (var row in scheduled)
        {
            if (BackupSchedule.Stamp(row.CreatedAt) is { } at) dated.Add((row, at, DateOnly.FromDateTime(TimeZoneInfo.ConvertTime(at, zone).DateTime)));
            else keep.Add(row.Id);
        }
        dated.Sort((left, right) => right.At.CompareTo(left.At));
        foreach (var item in dated.Take(Math.Max(1, options.KeepDaily))) keep.Add(item.Row.Id);
        foreach (var item in dated.Where(item => item.Day.DayOfWeek == options.Weekday).GroupBy(item => item.Day).Select(day => day.First()).Take(Math.Max(0, options.KeepWeekly)))
            keep.Add(item.Row.Id);
        foreach (var item in dated.GroupBy(item => (item.Day.Year, item.Day.Month)).Select(month => month.Last()).Take(Math.Max(0, options.KeepMonthly)))
            keep.Add(item.Row.Id);
        return (scheduled.Where(row => keep.Contains(row.Id)).ToArray(), scheduled.Where(row => !keep.Contains(row.Id)).ToArray());
    }
}

/// <summary>How one scheduled run ended: completed, failed or cancelled, with the task's message or error.</summary>
public sealed record BackupRunResult(string Outcome, string Message);

/// <summary>What the schedule needs from the running app (the job queue, the task list, the log).</summary>
public interface IBackupScheduleHost
{
    /// <summary>Why a scheduled backup must wait now (a reset, a restore, another backup, paused work); null when it may start.</summary>
    string? Busy();

    /// <summary>
    /// Runs <paramref name="work"/> as a job of the same type as a manual backup (so Tasks shows it with progress and it
    /// can be cancelled) and answers how it ended. <paramref name="work"/> gets the progress reporter and the job's
    /// cancellation token and answers the result text.
    /// </summary>
    Task<BackupRunResult> RunAsync(Func<Action<string>, CancellationToken, string> work, CancellationToken stop);

    /// <summary>A run that did not start (too little free space): a failed task with this reason.</summary>
    void Skipped(string reason);

    void Log(string line);
}

/// <summary>
/// 0.6.1 (SET-10): one scheduled backup a day at the set time in the server's time zone, in the SET-8 format, through
/// <see cref="InstanceBackupStore.Create"/> with kind "scheduled"; afterwards <see cref="BackupRetention"/> prunes that
/// kind only, through the same <see cref="InstanceBackupStore.Delete"/> a manual delete uses.
/// <list type="bullet">
/// <item>A day's run is due from its time on, once per local day. A run missed because the app was off is taken once
/// after the start (the newest missed time counts, not one per missed day).</item>
/// <item>While a restore is armed, a reset or another backup runs, or background work is paused, the run waits and is
/// tried again a minute later: a deferral, never a failure (hard rule 3 spirit).</item>
/// <item>With less free space than the databases plus the last backup plus a margin, the run is skipped with a message.</item>
/// <item>A failed or skipped run is a failed task and is tried again the next day; nothing here can stop the app.</item>
/// </list>
/// State (the day last handled, the last result) is kept in scheduled-backups.json next to the backups.
/// </summary>
public sealed class BackupSchedule
{
    public const string StateFile = "scheduled-backups.json";
    /// <summary>Free space kept beyond the estimate, as for staging a restore.</summary>
    public const long FreeSpaceMargin = 256L << 20;
    /// <summary>The wait after the start before the first look, so a missed run does not compete with the start itself.</summary>
    public static readonly TimeSpan StartDelay = TimeSpan.FromMinutes(2);
    public static readonly TimeSpan Interval = TimeSpan.FromSeconds(60);

    private readonly object _gate = new();
    private readonly SemaphoreSlim _tick = new(1, 1);
    private readonly InstanceBackupStore _store;
    private readonly Func<BackupScheduleOptions> _options;
    private readonly IBackupScheduleHost _host;
    private readonly TimeProvider _clock;
    private string? _waiting;
    private bool _running;

    public BackupSchedule(InstanceBackupStore store, Func<BackupScheduleOptions> options, IBackupScheduleHost host, TimeProvider? clock = null)
    {
        _store = store; _options = options; _host = host; _clock = clock ?? TimeProvider.System;
    }

    /// <summary>Free bytes of the folder's volume; null when it cannot be read (then the run is not held back).</summary>
    public Func<string, long?> FreeBytes { get; init; } = folder =>
    {
        try { return new DriveInfo(Path.GetPathRoot(Path.GetFullPath(folder))!).AvailableFreeSpace; }
        catch (Exception error) when (error is ArgumentException or IOException or UnauthorizedAccessException) { _ = error; return null; }
    };

    private TimeZoneInfo Zone => _clock.LocalTimeZone;

    internal static DateTimeOffset? Stamp(string? text) =>
        DateTimeOffset.TryParse(text, CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal | DateTimeStyles.AdjustToUniversal, out var value) ? value : null;

    private static string Iso(DateTimeOffset value) => value.UtcDateTime.ToString("O", CultureInfo.InvariantCulture);

    /// <summary>The instant of <paramref name="time"/> on a local day. A time skipped by the clock change in spring runs an hour later.</summary>
    internal static DateTimeOffset At(DateOnly day, TimeOnly time, TimeZoneInfo zone)
    {
        var wall = day.ToDateTime(time);
        if (zone.IsInvalidTime(wall)) wall = wall.AddHours(1);
        return new DateTimeOffset(wall, zone.GetUtcOffset(wall));
    }

    /// <summary>The newest scheduled time that is not after <paramref name="now"/>, with its local day.</summary>
    internal static (DateTimeOffset At, DateOnly Day) Slot(DateTimeOffset now, TimeOnly time, TimeZoneInfo zone)
    {
        var day = DateOnly.FromDateTime(TimeZoneInfo.ConvertTime(now, zone).DateTime);
        var at = At(day, time, zone);
        return at <= now ? (at, day) : (At(day.AddDays(-1), time, zone), day.AddDays(-1));
    }

    // ---- state ------------------------------------------------------------------------------------------------

    private JsonObject ReadState()
    {
        var path = Path.Combine(_store.Root, StateFile);
        try { return File.Exists(path) && JsonNode.Parse(File.ReadAllText(path)) is JsonObject state ? state : new JsonObject(); }
        catch (Exception error) when (error is JsonException or IOException or UnauthorizedAccessException) { _ = error; return new JsonObject(); }
    }

    /// <summary>A state that cannot be saved is logged; the next look decides again from what is on disk.</summary>
    private void WriteState(JsonObject state)
    {
        try { InstanceBackupStore.WriteAtomic(Path.Combine(_store.Root, StateFile), Encoding.UTF8.GetBytes(state.ToJsonString())); }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException) { Log("The scheduled backup state could not be saved: " + error.Message); }
    }

    private static string? Text(JsonObject state, string name) => state[name] is JsonValue value && value.TryGetValue<string>(out var text) ? text : null;

    private static DateOnly? Day(string? text) =>
        DateOnly.TryParseExact(text, "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out var day) ? day : null;

    /// <summary>The run that is due now (its time and local day), or null. A day is handled once, whatever its result.</summary>
    private (DateTimeOffset At, DateOnly Day)? Due(JsonObject state, BackupScheduleOptions options, DateTimeOffset now)
    {
        var slot = Slot(now, options.Time, Zone);
        // Switched on after today's time: the first run is the next one, not one "missed" before the switch.
        if (Stamp(Text(state, "enabled_since")) is not { } since || slot.At <= since) return null;
        return Day(Text(state, "handled_day")) is { } handled && slot.Day <= handled ? null : slot;
    }

    private void Record(DateOnly day, string status, string message, DateTimeOffset now, string? backupId = null)
    {
        lock (_gate)
        {
            var state = ReadState();
            state["handled_day"] = day.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);
            state["last"] = new JsonObject { ["at"] = Iso(now), ["status"] = status, ["message"] = message, ["backup_id"] = backupId };
            if (status == "completed") state["last_success_at"] = Iso(now);
            WriteState(state);
        }
    }

    private void Log(string line)
    {
        try { _host.Log(line); }
        catch (Exception error) when (error is not OutOfMemoryException) { _ = error; }
    }

    // ---- the loop ---------------------------------------------------------------------------------------------

    /// <summary>The background loop: a look every minute until <paramref name="stop"/>. Never throws.</summary>
    public async Task RunAsync(CancellationToken stop)
    {
        try
        {
            await Task.Delay(StartDelay, _clock, stop).ConfigureAwait(false);
            while (!stop.IsCancellationRequested)
            {
                try { await TickAsync(stop).ConfigureAwait(false); }
                catch (OperationCanceledException) when (stop.IsCancellationRequested) { return; }
                catch (Exception error) when (error is not OutOfMemoryException) { Log("The scheduled backup check failed: " + error.Message); }
                await Task.Delay(Interval, _clock, stop).ConfigureAwait(false);
            }
        }
        catch (OperationCanceledException) { }
    }

    /// <summary>
    /// One look: starts the run when one is due and nothing holds it back. Answers what happened: off, not-due, busy
    /// (another look is still running), deferred, skipped, completed, failed, cancelled or stopped (the app is stopping).
    /// </summary>
    public async Task<string> TickAsync(CancellationToken stop = default)
    {
        if (!await _tick.WaitAsync(0, CancellationToken.None).ConfigureAwait(false)) return "busy";
        try { return await LookAsync(stop).ConfigureAwait(false); }
        finally { _tick.Release(); }
    }

    private async Task<string> LookAsync(CancellationToken stop)
    {
        var options = _options();
        var now = _clock.GetUtcNow();
        (DateTimeOffset At, DateOnly Day)? due;
        lock (_gate)
        {
            var state = ReadState();
            if (!options.Enabled)
            {
                _waiting = null;
                // Switching it on again later starts fresh: nothing counts as missed while it was off.
                if (state.Remove("enabled_since")) WriteState(state);
                return "off";
            }
            if (Stamp(Text(state, "enabled_since")) is null) { state["enabled_since"] = Iso(now); WriteState(state); }
            due = Due(state, options, now);
        }
        if (due is not { } slot) { _waiting = null; return "not-due"; }

        if (Busy() is { } reason)
        {
            if (_waiting != reason) Log("The scheduled backup waits: " + reason + ". It starts when that is over.");
            _waiting = reason;
            return "deferred";
        }
        _waiting = null;

        if (SpaceProblem(Local(At(slot.Day.AddDays(1), options.Time, Zone))) is { } space)
        {
            Record(slot.Day, "skipped", space, now);
            Log(space);
            try { _host.Skipped(space); }
            catch (Exception error) when (error is not OutOfMemoryException) { Log("The skipped scheduled backup could not be shown in Tasks: " + error.Message); }
            return "skipped";
        }

        BackupRunResult result;
        string? created = null;
        _running = true;
        try
        {
            result = await _host.RunAsync((report, token) =>
            {
                var summary = _store.Create(InstanceBackupStore.ScheduledKind, "Scheduled backup", report: report, cancellationToken: token);
                created = summary.Id;
                var removed = Prune(options);
                return "Scheduled backup created: " + summary.Files.ToString(CultureInfo.InvariantCulture) + " files, "
                    + (summary.Bytes / 1048576.0).ToString("0.0", CultureInfo.InvariantCulture) + " MiB. " + removed;
            }, stop).ConfigureAwait(false);
        }
        // The app is stopping: nothing is recorded, so the run is taken after the next start.
        catch (Exception error) when (stop.IsCancellationRequested && error is OperationCanceledException or ObjectDisposedException) { return "stopped"; }
        catch (Exception error) when (error is not OutOfMemoryException) { result = new("failed", error.Message); }
        finally { _running = false; }
        if (stop.IsCancellationRequested && result.Outcome != "completed") return "stopped";

        // A reset or an armed restore cancels every job: that is a deferral, and the run is taken when it is over.
        if (result.Outcome == "cancelled" && Busy() is { } stopped)
        {
            _waiting = stopped;
            Log("The scheduled backup was stopped: " + stopped + ". It starts again when that is over.");
            return "deferred";
        }
        var finished = _clock.GetUtcNow();
        // One run covers every scheduled time up to its end (a run that waited past the next day's time is not followed
        // by a second one at once); whatever its result, the next try is the day after.
        var handled = Slot(finished, options.Time, Zone).Day;
        if (handled < slot.Day) handled = slot.Day;
        var again = " The next try is " + Local(At(handled.AddDays(1), options.Time, Zone)) + ".";
        switch (result.Outcome)
        {
            case "completed":
                Record(handled, "completed", result.Message, finished, created);
                Log(result.Message);
                return "completed";
            case "cancelled":
                Record(handled, "cancelled", "The scheduled backup was cancelled in Tasks." + again, finished);
                Log("The scheduled backup was cancelled in Tasks." + again);
                return "cancelled";
            default:
                var message = "The scheduled backup failed: " + (result.Message.Length > 0 ? result.Message : "unknown error") + (result.Message.EndsWith('.') ? "" : ".") + again;
                Record(handled, "failed", message, finished);
                Log(message);
                return "failed";
        }
    }

    private string Local(DateTimeOffset value) =>
        TimeZoneInfo.ConvertTime(value, Zone).ToString("yyyy-MM-dd HH:mm", CultureInfo.InvariantCulture) + " (" + Zone.Id + ")";

    private string? Busy()
    {
        if (_store.Creating) return "another backup is being created";
        if (_store.PendingRestore() is not null) return "a restore is armed for the next start";
        return _host.Busy();
    }

    /// <summary>
    /// The databases are copied into a work folder and then packed, so a run needs about their size plus the size of
    /// the backup file (taken from the newest saved backup) plus a margin. Null when there is room or it cannot be told.
    /// </summary>
    private string? SpaceProblem(string nextTry)
    {
        if (FreeBytes(_store.Root) is not { } free) return null;
        long databases = 0;
        foreach (var item in BackupDatabases.Files)
        {
            try { var file = new FileInfo(BackupDatabases.PathOf(_store.Database.Paths, item.File)); if (file.Exists) databases += file.Length; }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException) { _ = error; }
        }
        var last = _store.List().FirstOrDefault()?.Bytes ?? 0;
        var needed = databases + last + FreeSpaceMargin;
        if (free >= needed) return null;
        static string Size(long bytes) => (bytes / 1048576.0).ToString("0", CultureInfo.InvariantCulture) + " MiB";
        return "The scheduled backup was skipped: the data folder has " + Size(free) + " free and a backup needs about " + Size(needed)
            + " (the databases " + Size(databases) + ", the last backup " + Size(last) + " and a margin of " + Size(FreeSpaceMargin)
            + "). Free some space or delete old backups. The next try is " + nextTry + ".";
    }

    /// <summary>Removes the scheduled backups the rules no longer keep and says what happened (for the task and the log).</summary>
    private string Prune(BackupScheduleOptions options)
    {
        var plan = BackupRetention.Plan(_store.List(), options, Zone);
        var removed = new List<string>(); var kept = 0;
        foreach (var old in plan.Remove)
        {
            // The same delete as "Delete backup": it refuses a backup that is armed for a restore, which then stays.
            try { _store.Delete(old.Id); removed.Add(old.CreatedAt); }
            catch (Exception error) when (error is BackupRefusedException or KeyNotFoundException or IOException or UnauthorizedAccessException)
            { kept++; Log("The old scheduled backup of " + old.CreatedAt + " was not removed: " + error.Message); }
        }
        if (removed.Count > 0) Log("Scheduled backup retention removed " + removed.Count.ToString(CultureInfo.InvariantCulture) + " older scheduled backup(s): " + string.Join(", ", removed) + ".");
        var count = (plan.Keep.Count + kept).ToString(CultureInfo.InvariantCulture);
        return (removed.Count == 0 ? "No older scheduled backup was removed" : "Removed " + removed.Count.ToString(CultureInfo.InvariantCulture) + " older scheduled backup" + (removed.Count == 1 ? "" : "s"))
            + "; " + count + " scheduled backup" + (plan.Keep.Count + kept == 1 ? " is" : "s are") + " kept.";
    }

    // ---- status -----------------------------------------------------------------------------------------------

    /// <summary>What Settings → Backup &amp; restore shows: the settings in use, the next run and the last result.</summary>
    public JsonObject Status()
    {
        var options = _options();
        var now = _clock.GetUtcNow();
        JsonObject state;
        lock (_gate) state = ReadState();
        string? next = null; var nextState = "off";
        if (options.Enabled)
        {
            // Not yet seen switched on by the loop: the first run is the next time of day from now.
            if (Stamp(Text(state, "enabled_since")) is null) state["enabled_since"] = Iso(now);
            if (Due(state, options, now) is { } due)
            {
                next = Iso(due.At);
                nextState = _running ? "running" : _waiting is not null || Busy() is not null ? "waiting" : "due";
            }
            else
            {
                var slot = Slot(now, options.Time, Zone);
                var day = slot.Day.AddDays(1);
                // A day already handled (or the day it was switched on) is not run again when only the time moves later.
                if (Day(Text(state, "handled_day")) is { } handled && day <= handled) day = handled.AddDays(1);
                next = Iso(At(day, options.Time, Zone));
                nextState = "scheduled";
            }
        }
        var scheduled = _store.List().Where(row => row.Kind == InstanceBackupStore.ScheduledKind).ToArray();
        return new JsonObject
        {
            ["available"] = true, ["enabled"] = options.Enabled, ["time"] = options.Time.ToString("HH:mm", CultureInfo.InvariantCulture),
            ["weekday"] = BackupScheduleOptions.Weekdays[(int)options.Weekday], ["keep_daily"] = options.KeepDaily, ["keep_weekly"] = options.KeepWeekly,
            ["keep_monthly"] = options.KeepMonthly, ["time_zone"] = Zone.Id, ["problem"] = options.Problem,
            ["next_run_at"] = next, ["next_run_state"] = nextState, ["waiting"] = nextState == "waiting" ? _waiting ?? Busy() : null,
            ["last"] = state["last"]?.DeepClone(), ["last_success_at"] = Text(state, "last_success_at"),
            ["kept"] = scheduled.Length, ["kept_bytes"] = scheduled.Sum(row => row.Bytes),
        };
    }
}

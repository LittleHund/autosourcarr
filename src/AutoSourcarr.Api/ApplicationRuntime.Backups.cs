using System.Globalization;
using System.Text.Json.Nodes;
using AutoSourcarr.Api.Endpoints;
using AutoSourcarr.Api.Security;
using AutoSourcarr.Core.Backup;
using AutoSourcarr.Core.Diagnostics;
using AutoSourcarr.Core.Settings;
using Microsoft.AspNetCore.Http;

namespace AutoSourcarr.Api;

internal sealed partial class ApplicationRuntime
{
    private OldFileCleanup? _oldFiles;
    private volatile bool _restoreArmed;

    /// <summary>Safe mode (a failed or blocked update) or an armed restore: changes are refused with this reason.</summary>
    internal string? WritesRefused => _upgrade?.SafeMode == true
        ? "AutoSourcarr runs in safe mode after a failed update; changes are refused. See Settings → Backup & restore."
        : _restoreArmed ? "A restore is armed for the next start; changes are refused until AutoSourcarr restarts (or the restore is cancelled)." : null;

    internal bool SafeMode => _upgrade?.SafeMode == true;

    /// <summary>SET-3 old-file removal over the app folder and the app's own temporary files.</summary>
    private OldFileCleanup? OldFiles()
    {
        if (_dataDirectory is null || _database is null || _backups is null) return null;
        return _oldFiles ??= new OldFileCleanup(() => _appRoot ?? AppContext.BaseDirectory, _backups.ConfigurationRoot, _dataDirectory,
            _database.Paths.Directory, Version);
    }

    private BackupV1Services BackupServices(Func<long, JsonObject>? sharePage) => new()
    {
        Store = _backups!, SharePage = sharePage, Cleanup = SafeMode ? null : OldFiles(),
        Invalidate = () => _duplicates?.Invalidate(), SafeMode = SafeMode,
        StartNotice = _upgrade is { } outcome ? UpgradeGuard.OutcomeNotice(outcome) : null,
        RestoreArmed = armed => _restoreArmed = armed,
        Schedule = SafeMode ? null : Schedule(),
        // 0.6.1 (SET-12, MAT-10): recovery-code actions are logged with their user; the log is the one the routes use.
        Decisions = () => _apiV1?.TagSynonyms?.Decisions,
    };

    /// <summary>
    /// 0.6.1 (audit s40): the owner changed, or the owner sign-in was reset from outside (handover, recovery by backup
    /// code, AUTH_RESET_OWNER). A restore whose secrets were opened before could put the earlier accounts back at the
    /// next start, so its opened secrets are dropped and an armed one is cancelled; Tasks, Status and a notification
    /// say so. Never fails or holds up the caller: a running backup holds the backup store, so the work is finished in
    /// the background then (the start-time check in the store refuses such a restore in any case).
    /// </summary>
    private void CancelOwnerRestores(string reason)
    {
        if (_backups is not { } store) return;
        void Told((int Stages, bool Disarmed) done)
        {
            if (done.Stages == 0) return;
            try
            {
                if (done.Disarmed) { _restoreArmed = false; Jobs.ResumeBackground(); }
                var message = (done.Disarmed ? "The restore that was armed for the next start was cancelled" : "The secrets that were opened for a restore were closed again")
                    + ": " + reason + ". Nothing was replaced. To restore, the owner opens the restore preview again.";
                var task = Tasks.Create("Restore cancelled", origin: "automatic", kind: "instance-restore");
                Tasks.Fail(task, reason, message);
                Errors.Record("Backup", message, "restore-cancelled-owner", severity: "warning");
                Events.Publish("backups", new JsonObject { ["change"] = "restore-cancelled", ["reason"] = "owner-changed" });
            }
            catch (Exception error) when (error is not OutOfMemoryException) { _ = error; }
        }
        try
        {
            if (store.CancelOwnerBound(reason, TimeSpan.FromSeconds(2)) is { } done) { Told(done); return; }
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException) { _ = error; }
        _ = Task.Run(() =>
        {
            for (var attempt = 0; attempt < 240 && !_healthStop.IsCancellationRequested; attempt++)
            {
                try { if (store.CancelOwnerBound(reason, TimeSpan.FromSeconds(30)) is { } later) { Told(later); return; } }
                catch (Exception error) when (error is IOException or UnauthorizedAccessException) { _ = error; Thread.Sleep(1000); }
            }
        });
    }

    private BackupSchedule? _schedule;
    /// <summary>For tests: one look of the schedule without waiting for the loop.</summary>
    internal BackupSchedule? ScheduledBackupsForTests => _schedule;

    /// <summary>
    /// 0.6.1 (SET-10): the scheduled backups, built once with the backup routes. The six settings are read from
    /// config.json at every look, so a change applies without a restart. An offline run (the cutover tool) never starts
    /// the loop.
    /// </summary>
    private BackupSchedule Schedule()
    {
        if (_schedule is not null) return _schedule;
        var schedule = _schedule = new BackupSchedule(_backups!, () =>
        {
            try { if (_apiV1 is { } api) return BackupScheduleOptions.From(api.Editor.Effective()); }
            catch (Exception error) when (error is ConfigurationException or IOException or UnauthorizedAccessException) { _ = error; }
            return BackupScheduleOptions.From(Settings);
        }, new ScheduledBackups(this));
        if (!_offline) _ = Task.Run(() => schedule.RunAsync(_healthStop.Token));
        return schedule;
    }

    private sealed class ScheduledBackups(ApplicationRuntime owner) : IBackupScheduleHost
    {
        private static readonly string[] Resets = [MaintenanceV1Endpoints.DatabaseResetJob.Name, MaintenanceV1Endpoints.FullResetJob.Name];
        private static readonly string[] Backups = [BackupV1Endpoints.CreateJob.Name, BackupV1Endpoints.RetryJob.Name];

        public string? Busy() =>
            owner._restoreArmed ? "a restore is armed for the next start"
            : owner.Jobs.Active(Resets) > 0 ? "a reset is running"
            : owner.Jobs.Active(Backups) > 0 ? "another backup is waiting or running"
            : owner.Jobs.ExclusivePending ? "the databases are being moved"
            : owner.Jobs.Paused ? "background work is paused for a reset or a restore" : null;

        /// <summary>The same job type as "Create backup" (starts at once, cancellable in Tasks), told apart by its title and origin.</summary>
        public async Task<BackupRunResult> RunAsync(Func<Action<string>, CancellationToken, string> work, CancellationToken stop)
        {
            var handle = owner.Jobs.Enqueue(BackupV1Endpoints.CreateJob, InstanceBackupStore.ScheduledKind, async job =>
            {
                await Task.Yield();
                job.Result(work(message => job.Report(message: message), job.CancellationToken));
            }, origin: "automatic", title: "Scheduled backup");
            var outcome = await handle.Completion.WaitAsync(stop).ConfigureAwait(false);
            var task = owner.Tasks.Find(handle.Id);
            if (outcome == AutoSourcarr.Core.Jobs.JobOutcome.Completed)
            {
                owner.Events.Publish("backups", new JsonObject { ["change"] = "created", ["kind"] = InstanceBackupStore.ScheduledKind });
                return new("completed", task?.Message ?? "");
            }
            owner.Events.Publish("backups", new JsonObject { ["change"] = "scheduled-" + (outcome == AutoSourcarr.Core.Jobs.JobOutcome.Cancelled ? "cancelled" : "failed") });
            return new(outcome == AutoSourcarr.Core.Jobs.JobOutcome.Cancelled ? "cancelled" : "failed",
                owner.Privacy.Text(task is null ? "" : task.Error.Length > 0 ? task.Error : task.Message));
        }

        public void Skipped(string reason)
        {
            var task = owner.Tasks.Create("Scheduled backup", origin: "automatic", kind: BackupV1Endpoints.CreateJob.Name);
            owner.Tasks.Fail(task, reason, "Skipped: not enough free space");
            owner.Errors.Record("Backup", reason, "scheduled-backup-skipped");
            owner.Events.Publish("backups", new JsonObject { ["change"] = "scheduled-skipped" });
        }

        public void Log(string line) => owner.Logs.Record("Backup", line);
    }

    /// <summary>
    /// The minimal safe mode (phase 12 audit): after a rolled-back or blocked update nothing that reads or writes the
    /// catalogue is built — no source engine, catalogue, matching, reader, library, jobs or feature-schema writers. Only
    /// sign-in, status/health, diagnostics, settings reads and Settings → Backup & restore are served; every change except
    /// sign-in and the backup actions is refused (<see cref="WriteGateAsync"/>).
    /// </summary>
    private void OpenSafeMode(StartupConfigurationSnapshot startup)
    {
        _access = OpenAccounts(this, startup);
        _apiV1 = new ApiV1Services(() => Settings, startup.ConfigurationRoot, startup.Conversion, startup.Environment,
            values => Privacy.Register(values), status: null, stop: RequestRestart, health: SafeHealthAsync, databasePaths: () => Database.Paths)
        {
            Tasks = Tasks, Jobs = Jobs, Events = Events, Errors = Errors, Access = _access, InstanceId = Identity.InstanceId,
            Diagnostics = new DiagnosticExporter(Io, Identity, Errors, Logs, () => Settings, new RuntimeDiagnosticSources(this)),
            Backups = BackupServices(null),
        };
        _writer = WriteLogsAsync();
        RecordUpgrade();
        Logs.Record("Update", "Started in safe mode (" + _upgrade!.Status + ").");
    }

    private Task<JsonObject> SafeHealthAsync(CancellationToken cancellationToken) => Task.FromResult(new JsonObject
    {
        ["ok"] = false, ["status"] = "safe-mode", ["version"] = Version, ["safe_mode"] = _backups is null ? null : UpgradeGuard.PublicNotice(_backups), // guests read health: status and a short message only
        ["message"] = "AutoSourcarr runs in safe mode after a failed update. Open Settings → Backup & restore.",
    });

    /// <summary>Refuses changes while in safe mode or while a restore is armed; sign-in and the backup actions stay open.</summary>
    private async Task WriteGateAsync(HttpContext context, RequestDelegate next)
    {
        var method = context.Request.Method;
        if (WritesRefused is { } reason && !(HttpMethods.IsGet(method) || HttpMethods.IsHead(method) || HttpMethods.IsOptions(method))
            && !WriteAllowed(AccessPolicy.Canonical(context.Request.Path.Value ?? "")))
        {
            context.Response.Headers.RetryAfter = "30";
            await Http.ApiJson.ProblemAsync(context, 503, reason).ConfigureAwait(false);
            return;
        }
        await next(context).ConfigureAwait(false);
    }

    internal static bool WriteAllowed(string path) => path.StartsWith("/api/v1/auth/", StringComparison.Ordinal) || path == "/login"
        || path == "/api/v1/backups" || path.StartsWith("/api/v1/backups/", StringComparison.Ordinal)
        // 0.6.1 (SET-12): opening a backup's secrets with a recovery code belongs to the restore, in safe mode too.
        || path.StartsWith("/api/v1/recovery-codes/", StringComparison.Ordinal);

    /// <summary>SET-9: each automatic backup, rollback, safe-mode start and restore at start appears in Tasks and the event stream.</summary>
    private void RecordUpgrade()
    {
        // 0.5.3: already on stdout (written at once during the start); not again.
        foreach (var line in _upgradeLog) Logs.Record("Update", line, mirror: !StdoutLogging());
        if (_restoreResult is { } restore)
        {
            var task = Tasks.Create("Restore at start", origin: "manual", kind: "instance-restore");
            var message = restore["message"]?.GetValue<string>() ?? "";
            if (restore["status"]?.GetValue<string>() is "restored" or "recovered") Tasks.Complete(task, message);
            else Tasks.Fail(task, Privacy.Text(restore["error"]?.GetValue<string>()), message);
            Events.Publish("backups", new JsonObject { ["change"] = "restore-" + restore["status"]?.GetValue<string>() });
        }
        if (_upgrade is not { } outcome) return;
        if (outcome.Backup is { } backup && outcome.Status != "safe-mode")
        {
            var task = Tasks.Create("Automatic backup before update", origin: "automatic", kind: "instance-backup", context: backup.Id);
            Tasks.Complete(task, (backup.Reason ?? "Before an update") + ": backup of " + backup.CreatedAt + " with "
                + backup.Entries.ToString(CultureInfo.InvariantCulture) + " entries kept in Settings → Backup & restore.");
        }
        if (outcome.SafeMode)
        {
            var title = outcome.Status switch
            {
                "rolled-back" => "Update rolled back", "backup-failed" => "Update not started: the automatic backup failed",
                "safe-mode" => "Update paused (safe mode)", UpgradeGuard.StartFailed => "Database check at start failed (safe mode)",
                "databases-missing" => "Databases missing (safe mode)", _ => "Update failed",
            };
            var task = Tasks.Create(title, origin: "automatic", kind: "instance-rollback", context: outcome.Backup?.Id ?? "");
            var message = (UpgradeGuard.OutcomeNotice(outcome) ?? (_backups is null ? null : UpgradeGuard.SafeModeNotice(_backups)))?["message"]?.GetValue<string>() ?? title;
            Tasks.Fail(task, Privacy.Text(outcome.Error), message);
            Errors.Record("Update", message, "update-" + outcome.Status);
        }
        if (outcome.Status != "unchanged" && outcome.Status != "fresh")
            Events.Publish("backups", new JsonObject { ["change"] = outcome.Status, ["backup_id"] = outcome.Backup?.Id });
    }
}

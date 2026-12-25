using System.Globalization;
using System.Net;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using AutoSourcarr.Api;
using AutoSourcarr.Core.Backup;
using AutoSourcarr.Core.Persistence;
using AutoSourcarr.Core.Settings;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Data.Sqlite;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;

namespace AutoSourcarr.Tests.Backup;

/// <summary>
/// 0.6.1 scheduled backups with retention (SET-10), with a clock the test moves: one run a day at the set local time,
/// a missed run taken once, deferral while a restore or reset holds the data, a skip on low disk space, a failure
/// retried the next day, pruning of scheduled backups only, the settings' validation and the wiring in the app.
/// </summary>
public static class BackupScheduleTests
{
    /// <summary>A fixed zone two hours ahead of UTC, so "the server's day" differs from the UTC day around midnight.</summary>
    private static readonly TimeZoneInfo Zone = TimeZoneInfo.CreateCustomTimeZone("Test/Plus2", TimeSpan.FromHours(2), "Test +2", "Test +2");

    public static void Register(TestSuite suite)
    {
        suite.Add("scheduled backup retention: daily keep 7 and weekly keep 4 leave exactly those files after 60 simulated days; manual, automatic and pre-restore backups are never pruned", SixtyDays);
        suite.Add("scheduled backup retention plan: monthly keeps the first backup of each month, a backup can count for several rules, other kinds and undated backups are never chosen", Plan);
        suite.Add("scheduled backup: a run missed while the app was off is taken once after the start, and switching it on after today's time waits for the next day", Missed);
        suite.Add("scheduled backup: nothing starts while a restore is armed, a reset runs or another job cancelled it; the run is deferred without a failure and taken afterwards", Deferred);
        suite.Add("scheduled backup: too little free space skips the run with a clear message and tries again the next day", LowSpace);
        suite.Add("scheduled backup: a failed run is recorded with its reason, retried the next day and never throws; a run stopped with the app is taken after the next start", Failure);
        suite.Add("scheduled backup settings: off by default, each settable by environment variable, validated with plain messages; bad Compose values fall back with a notice", SettingsValidation);
        suite.Add("scheduled backup wiring: GET /api/v1/backups shows the schedule, a saved setting applies without a restart, and a run is a Create backup job titled Scheduled backup", () => Wiring().GetAwaiter().GetResult());
    }

    private sealed class Clock(DateTimeOffset start) : TimeProvider
    {
        public DateTimeOffset Now { get; set; } = start;
        public override DateTimeOffset GetUtcNow() => Now;
        public override TimeZoneInfo LocalTimeZone => Zone;
        /// <summary>Moves to a local day (counted from 2026-01-01) and time of day.</summary>
        public void Local(int day, int hour, int minute = 0) =>
            Now = new DateTimeOffset(new DateTime(2026, 1, 1, hour, minute, 0, DateTimeKind.Unspecified).AddDays(day), Zone.BaseUtcOffset);
    }

    private sealed class Host : IBackupScheduleHost
    {
        public string? BusyReason { get; set; }
        public int Runs { get; private set; }
        public List<string> Skips { get; } = [];
        public List<string> Lines { get; } = [];
        /// <summary>Answers instead of running the work (a cancelled or failed job).</summary>
        public Func<BackupRunResult>? Instead { get; set; }
        public Exception? Throw { get; set; }

        public string? Busy() => BusyReason;
        public Task<BackupRunResult> RunAsync(Func<Action<string>, CancellationToken, string> work, CancellationToken stop)
        {
            Runs++;
            if (Throw is { } thrown) throw thrown;
            if (Instead is { } instead) return Task.FromResult(instead());
            try { return Task.FromResult(new BackupRunResult("completed", work(_ => { }, stop))); }
            catch (BackupRefusedException error) { return Task.FromResult(new BackupRunResult("failed", error.Message)); }
        }
        public void Skipped(string reason) => Skips.Add(reason);
        public void Log(string line) => Lines.Add(line);
    }

    private sealed class Rig : IDisposable
    {
        private readonly Sandbox _temp = new();
        public SqliteDatabase Database { get; }
        public InstanceBackupStore Store { get; }
        public Clock Clock { get; } = new(DateTimeOffset.UnixEpoch);
        public Host Host { get; } = new();
        public BackupScheduleOptions Options { get; set; } = BackupScheduleOptions.Default with { Enabled = true };
        public long? Free { get; set; } = 1L << 40;
        public BackupSchedule Schedule { get; }

        public Rig()
        {
            var data = Path.Combine(_temp.Path, "data");
            Directory.CreateDirectory(data);
            Database = new SqliteDatabase(new AutoSourcarrSettings { DataDir = data });
            new SchemaMigrator(Database).Initialize();
            Clock.Local(0, 0);
            Store = new InstanceBackupStore(data, Path.Combine(_temp.Path, "config"), Database, "0.6.1", Clock);
            Schedule = new BackupSchedule(Store, () => Options, Host, Clock) { FreeBytes = _ => Free };
        }

        public string Tick() => Schedule.TickAsync().GetAwaiter().GetResult();
        public BackupSummary[] Scheduled() => Store.List().Where(row => row.Kind == "scheduled").ToArray();
        public string[] Days() => Scheduled().Select(row => TimeZoneInfo.ConvertTime(DateTimeOffset.Parse(row.CreatedAt, CultureInfo.InvariantCulture), Zone)
            .ToString("MM-dd", CultureInfo.InvariantCulture)).Order(StringComparer.Ordinal).ToArray();
        public JsonObject State() => JsonNode.Parse(File.ReadAllText(Path.Combine(Store.Root, BackupSchedule.StateFile)))!.AsObject();

        public void Dispose() { Database.Dispose(); SqliteConnection.ClearAllPools(); _temp.Dispose(); }
    }

    private static void SixtyDays()
    {
        using var rig = new Rig();
        // Backups of the other kinds, older than everything the schedule makes.
        var manual = rig.Store.Create("manual", "by hand");
        var automatic = rig.Store.Create("automatic", "before an update");
        var restore = rig.Store.Create("pre-restore", "before a restore");
        // What a restore sets aside next to the databases is no backup of this store; it must stay where it is.
        var setAside = Path.Combine(Path.GetDirectoryName(rig.Database.Paths.Catalog)!, "catalog.sqlite" + DatabaseSwap.KeptPrefix + "20260101T000000Z");
        File.WriteAllText(setAside, "kept");

        Check.Equal("not-due", rig.Tick()); // switched on at 00:00 of day 0
        for (var day = 0; day < 60; day++)
        {
            rig.Clock.Local(day, 2, 59);
            Check.Equal("not-due", rig.Tick());
            rig.Clock.Local(day, 3, 0);
            Check.Equal("completed", rig.Tick());
            Check.Equal("not-due", rig.Tick()); // one a day
            rig.Clock.Local(day, 15, 0);
            Check.Equal("not-due", rig.Tick());
            Check.True(rig.Scheduled().Length <= 7 + 4, "never more than daily + weekly: day " + day);
        }
        Check.Equal(60, rig.Host.Runs);
        // Day 59 is Sunday 1 March 2026: the newest 7 days (23 February to 1 March) and the newest 4 Sundays (8, 15, 22
        // February and 1 March, which is also a daily).
        Check.Equal("02-08,02-15,02-22,02-23,02-24,02-25,02-26,02-27,02-28,03-01", string.Join(',', rig.Days()));
        var files = Directory.EnumerateFiles(rig.Store.Root, "*" + InstanceBackupStore.Extension).Select(Path.GetFileNameWithoutExtension).Order(StringComparer.Ordinal).ToArray();
        var expected = rig.Scheduled().Select(row => row.Id).Concat([manual.Id, automatic.Id, restore.Id]).Order(StringComparer.Ordinal).ToArray();
        Check.Equal(string.Join(',', expected), string.Join(',', files!));
        Check.Equal(13, Directory.EnumerateFiles(rig.Store.Root, "*.json").Count(file => InstanceBackupStore.ValidId(Path.GetFileNameWithoutExtension(file))));
        foreach (var kept in new[] { manual, automatic, restore }) Check.True(rig.Store.Find(kept.Id) is not null, kept.Kind + " backup kept");
        Check.Equal("kept", File.ReadAllText(setAside));
        Check.True(rig.Host.Lines.Any(line => line.StartsWith("Scheduled backup retention removed 1 older scheduled backup(s): 2026-", StringComparison.Ordinal)), "what was removed is logged");
        var last = rig.Schedule.Status()["last"]!.AsObject();
        Check.Equal("completed", last["status"]!.GetValue<string>());
        Check.True(last["message"]!.GetValue<string>().Contains("Removed 1 older scheduled backup; 10 scheduled backups are kept.", StringComparison.Ordinal), last["message"]!.GetValue<string>());

        // Daily 2, no weeklies: the next run leaves exactly the two newest.
        rig.Options = rig.Options with { KeepDaily = 2, KeepWeekly = 0 };
        rig.Clock.Local(60, 3, 0);
        Check.Equal("completed", rig.Tick());
        Check.Equal("03-01,03-02", string.Join(',', rig.Days()));
        Check.True(rig.Store.Find(manual.Id) is not null && rig.Store.Find(automatic.Id) is not null && rig.Store.Find(restore.Id) is not null);
    }

    private static BackupSummary Row(string id, string kind, string createdAt) =>
        new(id.PadLeft(32, '0'), createdAt, "0.6.1", kind, null, 100, false, 1, 0, 0, false, 3);

    private static void Plan()
    {
        var rows = new List<BackupSummary>();
        // One scheduled backup a day at 01:00 UTC = 03:00 local from 1 January to 10 March 2026 (69 days).
        for (var day = 0; day < 69; day++)
            rows.Add(Row(day.ToString(CultureInfo.InvariantCulture), "scheduled", new DateTime(2026, 1, 1, 1, 0, 0, DateTimeKind.Utc).AddDays(day).ToString("O", CultureInfo.InvariantCulture)));
        rows.Add(Row("a1", "manual", "2025-01-01T00:00:00.0000000Z"));
        rows.Add(Row("a2", "automatic", "2025-01-01T00:00:00.0000000Z"));
        rows.Add(Row("a3", "pre-restore", "2025-01-01T00:00:00.0000000Z"));
        rows.Add(Row("a4", "scheduled", "not a date"));
        string Kept(BackupScheduleOptions options)
        {
            var plan = BackupRetention.Plan(rows, options, Zone);
            Check.True(plan.Remove.All(row => row.Kind == "scheduled"), "only scheduled backups are removed");
            Check.True(plan.Keep.Any(row => row.Id.EndsWith("a4", StringComparison.Ordinal)), "a backup without a readable date is kept");
            Check.Equal(70, plan.Keep.Count + plan.Remove.Count);
            return string.Join(',', plan.Keep.Where(row => !row.Id.EndsWith("a4", StringComparison.Ordinal))
                .Select(row => TimeZoneInfo.ConvertTime(DateTimeOffset.Parse(row.CreatedAt, CultureInfo.InvariantCulture), Zone).ToString("MM-dd", CultureInfo.InvariantCulture)).Order(StringComparer.Ordinal));
        }
        var daily = BackupScheduleOptions.Default with { KeepDaily = 3, KeepWeekly = 0 };
        Check.Equal("03-08,03-09,03-10", Kept(daily));
        // Weekly on Monday: 9 March counts as daily and weekly.
        Check.Equal("03-02,03-08,03-09,03-10", Kept(daily with { KeepWeekly = 2, Weekday = DayOfWeek.Monday }));
        // Monthly: the first backup of March, February and January.
        Check.Equal("01-01,02-01,03-01,03-08,03-09,03-10", Kept(daily with { KeepMonthly = 3 }));
        Check.Equal("02-01,03-01,03-08,03-09,03-10", Kept(daily with { KeepMonthly = 2 }));
        // The local day decides: 22:30 UTC on Saturday 7 March is 00:30 on Sunday 8 March in the server's zone.
        rows.Add(Row("b1", "scheduled", "2026-03-07T22:30:00.0000000Z"));
        var sunday = BackupRetention.Plan(rows, BackupScheduleOptions.Default with { KeepDaily = 1, KeepWeekly = 1 }, Zone).Keep.Select(row => row.Id.TrimStart('0')).Order(StringComparer.Ordinal).ToArray();
        // Newest daily = 10 March (id 68); the weekly is the newest backup of Sunday 8 March, the 03:00 one (id 66), not b1.
        Check.Equal("66,68,a4", string.Join(',', sunday));
    }

    private static void Missed()
    {
        using var rig = new Rig();
        // Switched on at 10:00, after today's 03:00: nothing is "missed", the first run is tomorrow.
        rig.Clock.Local(0, 10);
        Check.Equal("not-due", rig.Tick());
        Check.Equal(0, rig.Host.Runs);
        var status = rig.Schedule.Status();
        Check.Equal("scheduled", status["next_run_state"]!.GetValue<string>());
        Check.Equal("2026-01-02T01:00:00.0000000Z", status["next_run_at"]!.GetValue<string>()); // 03:00 at +02:00
        Check.Equal("Test/Plus2", status["time_zone"]!.GetValue<string>());
        rig.Clock.Local(1, 3);
        Check.Equal("completed", rig.Tick());

        // The app is off for five days and starts on day 6 at 10:00: one backup, not five.
        rig.Clock.Local(6, 10);
        Check.Equal("due", rig.Schedule.Status()["next_run_state"]!.GetValue<string>());
        Check.Equal("completed", rig.Tick());
        Check.Equal("not-due", rig.Tick());
        Check.Equal(2, rig.Host.Runs);
        Check.Equal("01-02,01-07", string.Join(',', rig.Days()));
        Check.Equal("2026-01-08T01:00:00.0000000Z", rig.Schedule.Status()["next_run_at"]!.GetValue<string>());
        // A later time on a day that already had its run does not run again that day.
        rig.Options = rig.Options with { Time = new TimeOnly(20, 0) };
        rig.Clock.Local(6, 20, 5);
        Check.Equal("not-due", rig.Tick());
        Check.Equal("2026-01-08T18:00:00.0000000Z", rig.Schedule.Status()["next_run_at"]!.GetValue<string>());

        // Switched off and on again: the days in between are not missed runs.
        rig.Options = rig.Options with { Enabled = false };
        Check.Equal("off", rig.Tick());
        Check.Equal("off", rig.Schedule.Status()["next_run_state"]!.GetValue<string>());
        Check.True(rig.Schedule.Status()["next_run_at"] is null);
        rig.Clock.Local(12, 21);
        rig.Options = rig.Options with { Enabled = true };
        Check.Equal("not-due", rig.Tick());
        Check.Equal(2, rig.Host.Runs);
        rig.Clock.Local(13, 20);
        Check.Equal("completed", rig.Tick());
    }

    private static void Deferred()
    {
        using var rig = new Rig();
        Check.Equal("not-due", rig.Tick());
        rig.Clock.Local(0, 3);

        // A restore armed for the next start.
        var pending = Path.Combine(rig.Store.Root, InstanceBackupStore.PendingFile);
        File.WriteAllText(pending, "{\"backup_id\":\"" + new string('a', 32) + "\"}");
        Check.Equal("deferred", rig.Tick());
        Check.Equal("deferred", rig.Tick());
        var status = rig.Schedule.Status();
        Check.Equal("waiting", status["next_run_state"]!.GetValue<string>());
        Check.Equal("a restore is armed for the next start", status["waiting"]!.GetValue<string>());
        Check.Equal(1, rig.Host.Lines.Count(line => line.StartsWith("The scheduled backup waits: a restore is armed", StringComparison.Ordinal)));
        File.Delete(pending);

        // A reset (what the app's job queue reports).
        rig.Host.BusyReason = "a reset is running";
        Check.Equal("deferred", rig.Tick());
        // Started, then cancelled by a reset that began meanwhile: still a deferral.
        rig.Host.BusyReason = null;
        rig.Host.Instead = () => { rig.Host.BusyReason = "a reset is running"; return new BackupRunResult("cancelled", "Stopped: Database reset"); };
        Check.Equal("deferred", rig.Tick());
        rig.Host.Instead = null;

        // Nothing ran, nothing failed, nothing was skipped, and the day is still open.
        Check.Equal(0, rig.Scheduled().Length);
        Check.Equal(0, rig.Host.Skips.Count);
        Check.True(rig.State()["handled_day"] is null && rig.State()["last"] is null, "a deferral records no result");

        // Over (two days later): one run.
        rig.Host.BusyReason = null;
        rig.Clock.Local(2, 9);
        Check.Equal("completed", rig.Tick());
        Check.Equal("not-due", rig.Tick());
        Check.Equal(1, rig.Scheduled().Length);

        // Cancelled by a person in Tasks while nothing else holds the data: recorded, next try tomorrow.
        rig.Clock.Local(3, 3);
        rig.Host.Instead = () => new BackupRunResult("cancelled", "Cancelled by user");
        Check.Equal("cancelled", rig.Tick());
        Check.Equal("not-due", rig.Tick());
        Check.Equal("cancelled", rig.Schedule.Status()["last"]!["status"]!.GetValue<string>());
    }

    private static void LowSpace()
    {
        using var rig = new Rig();
        Check.Equal("not-due", rig.Tick());
        rig.Clock.Local(0, 3);
        rig.Free = 100L << 20; // less than the 256 MiB margin alone
        Check.Equal("skipped", rig.Tick());
        Check.Equal(0, rig.Host.Runs);
        Check.Equal(0, rig.Scheduled().Length);
        Check.Equal(1, rig.Host.Skips.Count);
        var message = rig.Host.Skips[0];
        Check.True(message.StartsWith("The scheduled backup was skipped: the data folder has 100 MiB free and a backup needs about ", StringComparison.Ordinal), message);
        Check.True(message.Contains("a margin of 256 MiB", StringComparison.Ordinal) && message.EndsWith("The next try is 2026-01-02 03:00 (Test/Plus2).", StringComparison.Ordinal), message);
        Check.Equal("skipped", rig.Schedule.Status()["last"]!["status"]!.GetValue<string>());
        Check.Equal("not-due", rig.Tick()); // not again today
        Check.Equal(1, rig.Host.Skips.Count);

        // The size of the newest backup of any kind counts: a 300 MiB backup needs more than 400 MiB free.
        rig.Free = 1L << 40;
        rig.Clock.Local(1, 3);
        Check.Equal("completed", rig.Tick());
        var newest = rig.Scheduled()[0];
        var summary = Path.Combine(rig.Store.Root, newest.Id + ".json");
        var json = JsonNode.Parse(File.ReadAllText(summary))!.AsObject();
        json["bytes"] = 300L << 20;
        File.WriteAllText(summary, json.ToJsonString());
        rig.Free = 400L << 20;
        rig.Clock.Local(2, 3);
        Check.Equal("skipped", rig.Tick());
        Check.True(rig.Host.Skips[1].Contains("the last backup 300 MiB", StringComparison.Ordinal), rig.Host.Skips[1]);
        // Free space that cannot be read does not hold a run back.
        rig.Free = null;
        rig.Clock.Local(3, 3);
        Check.Equal("completed", rig.Tick());
    }

    private static void Failure()
    {
        using var rig = new Rig();
        Check.Equal("not-due", rig.Tick());
        rig.Clock.Local(0, 3);
        rig.Host.Instead = () => new BackupRunResult("failed", "catalog.sqlite failed SQLite's integrity check; no backup was written.");
        Check.Equal("failed", rig.Tick());
        var last = rig.Schedule.Status()["last"]!.AsObject();
        Check.Equal("failed", last["status"]!.GetValue<string>());
        Check.Equal("The scheduled backup failed: catalog.sqlite failed SQLite's integrity check; no backup was written. The next try is 2026-01-02 03:00 (Test/Plus2).",
            last["message"]!.GetValue<string>());
        Check.True(rig.Schedule.Status()["last_success_at"] is null);
        Check.Equal("not-due", rig.Tick()); // not retried in a loop
        rig.Clock.Local(0, 23);
        Check.Equal("not-due", rig.Tick());
        Check.Equal(1, rig.Host.Runs);

        // An error from the queue itself is a failure too, never an exception out of the look.
        rig.Clock.Local(1, 3);
        rig.Host.Instead = null;
        rig.Host.Throw = new InvalidOperationException("queue broke");
        Check.Equal("failed", rig.Tick());
        Check.True(rig.Schedule.Status()["last"]!["message"]!.GetValue<string>().StartsWith("The scheduled backup failed: queue broke.", StringComparison.Ordinal));

        // The next day works again.
        rig.Host.Throw = null;
        rig.Clock.Local(2, 3);
        Check.Equal("completed", rig.Tick());
        Check.Equal(1, rig.Scheduled().Length);
        Check.True(rig.Schedule.Status()["last_success_at"] is not null);

        // The app stops during a run: nothing is recorded, so the run is taken after the next start.
        rig.Clock.Local(3, 3);
        using var stop = new CancellationTokenSource();
        rig.Host.Instead = () => { stop.Cancel(); return new BackupRunResult("cancelled", "Stopped"); };
        Check.Equal("stopped", rig.Schedule.TickAsync(stop.Token).GetAwaiter().GetResult());
        Check.Equal("2026-01-03", rig.State()["handled_day"]!.GetValue<string>());
        rig.Host.Instead = null;
        rig.Clock.Local(3, 9);
        Check.Equal("completed", rig.Tick());
    }

    private static void SettingsValidation()
    {
        var defaults = new AutoSourcarrSettings();
        Check.True(!defaults.BackupScheduleEnabled, "off by default");
        Check.Equal("03:00", defaults.BackupScheduleTime);
        Check.Equal(7, defaults.BackupScheduleKeepDaily);
        Check.Equal(4, defaults.BackupScheduleKeepWeekly);
        Check.Equal("sunday", defaults.BackupScheduleWeekday);
        Check.Equal(0, defaults.BackupScheduleKeepMonthly);
        Check.Equal(BackupScheduleOptions.Default, BackupScheduleOptions.From(defaults));

        // Each one by environment variable.
        var loaded = SettingsLoader.Load(environment: new Dictionary<string, string?>
        {
            ["BACKUP_SCHEDULE_ENABLED"] = "true", ["BACKUP_SCHEDULE_TIME"] = "21:30", ["BACKUP_SCHEDULE_KEEP_DAILY"] = "14",
            ["BACKUP_SCHEDULE_KEEP_WEEKLY"] = "8", ["BACKUP_SCHEDULE_WEEKDAY"] = "friday", ["BACKUP_SCHEDULE_KEEP_MONTHLY"] = "6",
        });
        Check.Equal(new BackupScheduleOptions(true, new TimeOnly(21, 30), 14, 8, DayOfWeek.Friday, 6), BackupScheduleOptions.From(loaded));
        Check.Throws<ConfigurationException>(() => SettingsLoader.Load(environment: new Dictionary<string, string?> { ["BACKUP_SCHEDULE_WEEKDAY"] = "someday" }));

        // All six are in one group of the Settings page and can be edited in the app.
        foreach (var key in BackupScheduleOptions.Keys)
        {
            var entry = SettingsSchema.ByKey[key];
            Check.Equal("Backup & restore", entry.Group);
            Check.True(entry.Editable && !entry.Secret && key == entry.ComposeVariable, key);
            Check.True(!SettingsSchema.OwnerOnly.Contains(key), key + " is for the owner and admins");
        }

        static string? N(string key, string json) => SettingsEditor.Normalize(SettingsSchema.ByKey[key], JsonDocument.Parse(json).RootElement);
        Check.Equal("03:05", N("BACKUP_SCHEDULE_TIME", "\"3:05\""));
        Check.Equal("23:59", N("BACKUP_SCHEDULE_TIME", "\" 23:59 \""));
        foreach (var bad in new[] { "\"24:00\"", "\"3\"", "\"03:60\"", "\"3 am\"", "\"\"" })
            Check.Equal("Backup time: use the 24-hour form HH:MM, for example 03:00 or 21:30.", Check.Throws<SettingsValidationException>(() => N("BACKUP_SCHEDULE_TIME", bad)).Message);
        Check.Equal("7", N("BACKUP_SCHEDULE_KEEP_DAILY", "7"));
        Check.Equal("Daily backups to keep: use a whole number from 1 to 365.", Check.Throws<SettingsValidationException>(() => N("BACKUP_SCHEDULE_KEEP_DAILY", "0")).Message);
        Check.Equal("Daily backups to keep: use a whole number from 1 to 365.", Check.Throws<SettingsValidationException>(() => N("BACKUP_SCHEDULE_KEEP_DAILY", "366")).Message);
        Check.Throws<SettingsValidationException>(() => N("BACKUP_SCHEDULE_KEEP_DAILY", "1.5"));
        Check.Equal("0", N("BACKUP_SCHEDULE_KEEP_WEEKLY", "0"));
        Check.Equal("Weekly backups to keep: use a whole number from 0 to 104 (0 keeps none).", Check.Throws<SettingsValidationException>(() => N("BACKUP_SCHEDULE_KEEP_WEEKLY", "-1")).Message);
        Check.Equal("Monthly backups to keep: use a whole number from 0 to 120 (0 keeps none).", Check.Throws<SettingsValidationException>(() => N("BACKUP_SCHEDULE_KEEP_MONTHLY", "121")).Message);
        Check.Equal("monday", N("BACKUP_SCHEDULE_WEEKDAY", "\"monday\""));
        Check.Throws<SettingsValidationException>(() => N("BACKUP_SCHEDULE_WEEKDAY", "\"someday\""));
        Check.Equal("true", N("BACKUP_SCHEDULE_ENABLED", "\"on\""));
        Check.Throws<SettingsValidationException>(() => N("BACKUP_SCHEDULE_ENABLED", "\"sometimes\""));
        // Other integer settings keep their own limits.
        Check.Equal("75", N("BROWSE_PAGE_SIZE", "75"));

        // Values that reached the schedule past the Settings page (a Compose variable): a default or the nearest limit, with a notice.
        var odd = BackupScheduleOptions.From(new Dictionary<string, string?>
        {
            ["BACKUP_SCHEDULE_ENABLED"] = "true", ["BACKUP_SCHEDULE_TIME"] = "noon", ["BACKUP_SCHEDULE_KEEP_DAILY"] = "0",
            ["BACKUP_SCHEDULE_KEEP_WEEKLY"] = "500", ["BACKUP_SCHEDULE_WEEKDAY"] = "someday", ["BACKUP_SCHEDULE_KEEP_MONTHLY"] = "x",
        });
        Check.Equal(new BackupScheduleOptions(true, new TimeOnly(3, 0), 1, 104, DayOfWeek.Sunday, 0), odd with { Problem = null });
        foreach (var part in new[] { "BACKUP_SCHEDULE_TIME", "03:00 is used", "BACKUP_SCHEDULE_KEEP_DAILY) must be 1 to 365; 1 is used", "104 is used", "sunday is used", "is not a whole number; 0 is used" })
            Check.True(odd.Problem!.Contains(part, StringComparison.Ordinal), odd.Problem);

        // The kind itself: accepted by the store, an unknown one is not.
        Check.Equal("manual,scheduled,automatic,pre-restore", string.Join(',', InstanceBackupStore.Kinds));
        using var rig = new Rig();
        Check.Throws<ArgumentException>(() => rig.Store.Create("nightly"));
        // Scheduled backups do not count toward the limit of manual backups, and the keep-3 rule of automatic ones leaves them alone.
        for (var index = 0; index < 5; index++) rig.Store.Create("scheduled");
        Check.Equal(5, rig.Scheduled().Length);
    }

    private static async Task Wiring()
    {
        using var temp = new Sandbox();
        var settings = new AutoSourcarrSettings
        {
            DataDir = Path.Combine(temp.Path, "data"), SettingsConfigDir = Path.Combine(temp.Path, "config"), SourceEngineMode = "external",
            SourceSuwayomiUrl = "http://127.0.0.1:1", AdminToken = Phase11WiringTests.AdminToken, LibraryDir = Path.Combine(temp.Path, "library"),
        };
        var runtime = await ApplicationRuntime.CreateExternalForTestsAsync(settings, settings.SettingsConfigDir);
        var assets = Path.Combine(temp.Path, "assets", "static"); Directory.CreateDirectory(assets);
        File.WriteAllText(Path.Combine(assets, "index.html"), "app-page"); File.WriteAllText(Path.Combine(assets, "login.html"), "login-page");
        var host = new HostBuilder().ConfigureWebHost(web => web.UseTestServer().ConfigureServices(services => services.AddRouting())
            .Configure(app => runtime.ConfigureHttp(app, assets))).Build();
        await host.StartAsync();
        var app = new Phase11WiringTests.App(runtime, host, temp, settings);
        try
        {
            using var admin = app.Client(Phase11WiringTests.AdminToken);
            async Task<JsonObject> Get(string path)
            {
                using var response = await admin.GetAsync(path);
                var text = await response.Content.ReadAsStringAsync();
                Check.True(response.StatusCode == HttpStatusCode.OK, (int)response.StatusCode + " " + path + ": " + text);
                return JsonNode.Parse(text)!.AsObject();
            }
            async Task<(HttpStatusCode Status, JsonObject Body)> Save(JsonObject values)
            {
                var revision = (await Get("/api/v1/settings"))["revision"]!.GetValue<string>();
                using var response = await admin.PutAsync("/api/v1/settings", new StringContent(new JsonObject { ["revision"] = revision, ["values"] = values }.ToJsonString(), Encoding.UTF8, "application/json"));
                return (response.StatusCode, JsonNode.Parse(await response.Content.ReadAsStringAsync())!.AsObject());
            }

            var list = await Get("/api/v1/backups");
            Check.Equal("manual,scheduled,automatic,pre-restore", string.Join(',', list["kinds"]!.AsArray().Select(kind => kind!.GetValue<string>())));
            var schedule = list["schedule"]!.AsObject();
            Check.True(schedule["available"]!.GetValue<bool>() && !schedule["enabled"]!.GetValue<bool>());
            Check.Equal("off", schedule["next_run_state"]!.GetValue<string>());
            Check.Equal("03:00", schedule["time"]!.GetValue<string>());
            Check.Equal(7, schedule["keep_daily"]!.GetValue<int>());
            Check.Equal(4, schedule["keep_weekly"]!.GetValue<int>());
            Check.Equal("sunday", schedule["weekday"]!.GetValue<string>());
            Check.Equal(0, schedule["keep_monthly"]!.GetValue<int>());
            // The settings page lists the six under "Backup & restore".
            var group = (await Get("/api/v1/settings"))["groups"]!.AsArray().Select(node => node!.AsObject()).Single(node => node["name"]!.GetValue<string>() == "Backup & restore");
            Check.Equal(6, group["items"]!.AsArray().Count);

            // A refused value says why and saves nothing.
            var refused = await Save(new JsonObject { ["BACKUP_SCHEDULE_ENABLED"] = true, ["BACKUP_SCHEDULE_TIME"] = "25:00" });
            Check.Equal(HttpStatusCode.BadRequest, refused.Status);
            Check.True(refused.Body.ToJsonString().Contains("Backup time: use the 24-hour form HH:MM", StringComparison.Ordinal), refused.Body.ToJsonString());
            Check.True(!(await Get("/api/v1/backups"))["schedule"]!["enabled"]!.GetValue<bool>());

            // Saved: in use at once, without a restart.
            var saved = await Save(new JsonObject { ["BACKUP_SCHEDULE_ENABLED"] = true, ["BACKUP_SCHEDULE_TIME"] = "4:30", ["BACKUP_SCHEDULE_KEEP_DAILY"] = 2, ["BACKUP_SCHEDULE_KEEP_WEEKLY"] = 0 });
            Check.Equal(HttpStatusCode.OK, saved.Status);
            schedule = (await Get("/api/v1/backups"))["schedule"]!.AsObject();
            Check.True(schedule["enabled"]!.GetValue<bool>());
            Check.Equal("04:30", schedule["time"]!.GetValue<string>());
            Check.Equal(2, schedule["keep_daily"]!.GetValue<int>());
            Check.Equal("scheduled", schedule["next_run_state"]!.GetValue<string>());
            Check.True(DateTimeOffset.Parse(schedule["next_run_at"]!.GetValue<string>(), CultureInfo.InvariantCulture) > DateTimeOffset.UtcNow);

            // A run that is due (switched on two days ago, nothing handled): the look runs it as a job.
            var look = runtime.ScheduledBackupsForTests!;
            var store = Path.Combine(settings.DataDir, "instance-backups");
            File.WriteAllText(Path.Combine(store, BackupSchedule.StateFile), new JsonObject { ["enabled_since"] = DateTimeOffset.UtcNow.AddDays(-2).UtcDateTime.ToString("O", CultureInfo.InvariantCulture) }.ToJsonString());
            Check.Equal("due", (await Get("/api/v1/backups"))["schedule"]!["next_run_state"]!.GetValue<string>());
            // While a reset job is listed the run waits.
            using var release = new ManualResetEventSlim();
            var reset = runtime.Jobs.Enqueue(new AutoSourcarr.Core.Jobs.JobType("database-reset", "Reset database", Flags: AutoSourcarr.Core.Jobs.JobFlags.LongRunning), "", async _ => { await Task.Yield(); release.Wait(); });
            Check.Equal("deferred", await look.TickAsync());
            Check.Equal("a reset is running", (await Get("/api/v1/backups"))["schedule"]!["waiting"]!.GetValue<string>());
            release.Set();
            await reset.Completion;
            Check.Equal("completed", await look.TickAsync());
            Check.Equal("not-due", await look.TickAsync());

            list = await Get("/api/v1/backups");
            var item = list["items"]!.AsArray().Select(node => node!.AsObject()).Single();
            Check.Equal("scheduled", item["kind"]!.GetValue<string>());
            Check.Equal("Scheduled backup", item["reason"]!.GetValue<string>());
            Check.True(!item["protected"]!.GetValue<bool>());
            var last = list["schedule"]!["last"]!.AsObject();
            Check.Equal("completed", last["status"]!.GetValue<string>());
            Check.Equal(item["id"]!.GetValue<string>(), last["backup_id"]!.GetValue<string>());
            Check.True(last["message"]!.GetValue<string>().StartsWith("Scheduled backup created: ", StringComparison.Ordinal), last["message"]!.GetValue<string>());
            Check.Equal(1, list["schedule"]!["kept"]!.GetValue<int>());
            // The task: the same kind as a manual backup, told apart by its name and origin.
            var tasks = (await Get("/api/v1/tasks"))["items"]!.AsArray().Select(node => node!.AsObject()).Where(node => node["name"]!.GetValue<string>() == "Scheduled backup").ToArray();
            Check.Equal(1, tasks.Length);
            Check.Equal("completed", tasks[0]["state"]!.GetValue<string>());
            Check.Equal("instance-backup", tasks[0]["kind"]!.GetValue<string>());
            Check.Equal("automatic", tasks[0]["origin"]!.GetValue<string>());

            // A manual backup made through the route stays a manual one next to it.
            using (var created = await admin.PostAsync("/api/v1/backups", new StringContent("{}", Encoding.UTF8, "application/json")))
            {
                Check.Equal(HttpStatusCode.Accepted, created.StatusCode);
                var id = JsonNode.Parse(await created.Content.ReadAsStringAsync())!["task_id"]!.GetValue<string>();
                for (var attempt = 0; attempt < 600 && runtime.Tasks.Find(id) is { State: "running" or "queued" }; attempt++) await Task.Delay(50);
            }
            Check.Equal("manual,scheduled", string.Join(',', (await Get("/api/v1/backups"))["items"]!.AsArray().Select(node => node!["kind"]!.GetValue<string>()).Order(StringComparer.Ordinal)));
        }
        finally
        {
            app.Host.Dispose();
            await app.Runtime.DisposeAsync();
            SqliteConnection.ClearAllPools();
        }
    }
}

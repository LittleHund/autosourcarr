using System.Text.Json.Nodes;
using AutoSourcarr.Core.Settings;
using AutoSourcarr.Core.Concurrency;
using AutoSourcarr.Core.Privacy;
using AutoSourcarr.Core.Jobs;
using AutoSourcarr.Core.Persistence;

namespace AutoSourcarr.Tests;

public static class TaskRegistryTests
{
    public static void Register(TestSuite suite)
    {
        suite.Add("task registry: queued wait time does not distort active work estimates", () =>
        {
            var now = DateTimeOffset.Parse("2026-10-19T00:00:00+00:00");
            var registry = new TaskRegistry(() => now);
            var id = registry.Create("health", 6, activity: "queued", origin: "manual");
            now += TimeSpan.FromSeconds(30); registry.Update(id, current: 1);
            var row = registry.Snapshot()["items"]![0]!;
            Check.Equal(30L, row["waiting_seconds"]!.GetValue<long>());
            Check.True(row["eta_seconds"] is null);
            registry.MarkActive(id); now += TimeSpan.FromSeconds(2);
            row = registry.Snapshot()["items"]![0]!;
            Check.Equal(2L, row["elapsed_seconds"]!.GetValue<long>());
            Check.Equal(10L, row["eta_seconds"]!.GetValue<long>());
            registry.Complete(id);
            Check.Equal(6, registry.Snapshot()["items"]![0]!["current"]!.GetValue<int>());
        });
        suite.Add("task registry: cancel visibility is immediate while runtime ownership drains", () =>
        {
            var registry = new TaskRegistry();
            var id = registry.Create("owned request");
            using var cancel = new CancellationTokenSource();
            var physical = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var observer = registry.BindRuntimeAsync(id, physical.Task, cancel);
            Check.True(registry.RequestCancelAsync(id).GetAwaiter().GetResult());
            Check.True(cancel.IsCancellationRequested);
            Check.True(!observer.IsCompleted);
            var snapshot = registry.Snapshot();
            Check.Equal(0, snapshot["running"]!.GetValue<int>()); Check.Equal(1, snapshot["failed"]!.GetValue<int>());
            Check.True(snapshot["items"]![0]!["cancel_requested"]!.GetValue<bool>());
            physical.TrySetResult(); observer.GetAwaiter().GetResult();
            Check.True(!registry.RequestCancelAsync(id).GetAwaiter().GetResult());
        });
        suite.Add("task registry: retention and clear preserve running work", () =>
        {
            var now = DateTimeOffset.Parse("2026-10-19T00:00:00+00:00");
            var registry = new TaskRegistry(() => now);
            var active = registry.Create("preserve");
            for (var i = 0; i < 305; i++) { now += TimeSpan.FromSeconds(1); registry.Complete(registry.Create("done")); }
            Check.Equal(300, registry.History()["total"]!.GetValue<int>());
            now += TimeSpan.FromDays(8);
            Check.Equal(0, registry.History()["total"]!.GetValue<int>());
            registry.Complete(registry.Create("new done"));
            Check.Equal(1, registry.ClearHistory()["cleared"]!.GetValue<int>());
            Check.True(registry.IsRunning(active));
        });
        suite.Add("task journal: restart retains finished history and marks unfinished work interrupted", () =>
        {
            using var temp = new Sandbox();
            using var database = new SqliteDatabase(new AutoSourcarrSettings { DataDir = temp.Path });
            new SchemaMigrator(database).Initialize();
            var io = new BoundedWorkScheduler(2, 8);
            var privacy = new SupportPrivacy(); privacy.Register(new Dictionary<string, string?> { ["password"] = "sentinel-journal-secret" });
            try
            {
                var registry = new TaskRegistry();
                var journal = new TaskJournal(database, registry, io, privacy);
                try
                {
                    journal.StartAsync().GetAwaiter().GetResult();
                    registry.Create("unfinished", message: "sentinel-journal-secret");
                    registry.Complete(registry.Create("finished")); journal.FlushAsync().GetAwaiter().GetResult();
                    Check.True(journal.Available);
                }
                finally { journal.DisposeAsync().AsTask().GetAwaiter().GetResult(); }
                var raw = database.Read(DatabaseFile.Catalog, session => string.Concat(session.Query("SELECT record_json FROM general_task_history").Select(row => row.Text("record_json"))));
                Check.True(!raw.Contains("sentinel-journal-secret", StringComparison.Ordinal));
                var restored = new TaskRegistry(); var restarted = new TaskJournal(database, restored, io, privacy);
                try
                {
                    restarted.StartAsync().GetAwaiter().GetResult();
                    var snapshot = restored.Snapshot();
                    Check.True(snapshot["durable"]!.GetValue<bool>());
                    Check.Equal(0, snapshot["running"]!.GetValue<int>());
                    Check.Equal(1, snapshot["failed"]!.GetValue<int>()); Check.Equal(1, snapshot["completed"]!.GetValue<int>());
                    Check.True(snapshot["items"]!.AsArray().Any(row => row!["interrupted"]!.GetValue<bool>()));
                    restored.ClearHistory(); restarted.FlushAsync().GetAwaiter().GetResult();
                    Check.Equal(0L, database.Read(DatabaseFile.Catalog, session => (long)session.Scalar("SELECT count(*) FROM general_task_history")!));
                }
                finally { restarted.DisposeAsync().AsTask().GetAwaiter().GetResult(); }
            }
            finally { io.DisposeAsync().AsTask().GetAwaiter().GetResult(); }
        });
        suite.Add("task journal: a burst of progress reports is written once, unchanged tasks are not written again", () =>
        {
            using var temp = new Sandbox();
            using var database = new SqliteDatabase(new AutoSourcarrSettings { DataDir = temp.Path });
            new SchemaMigrator(database).Initialize();
            var io = new BoundedWorkScheduler(2, 8); var registry = new TaskRegistry(); var lines = new List<string>();
            var journal = new TaskJournal(database, registry, io, new SupportPrivacy(), TimeSpan.FromMilliseconds(400), lines.Add);
            try
            {
                journal.StartAsync().GetAwaiter().GetResult();
                var id = registry.Create("burst", 200);
                journal.FlushAsync().GetAwaiter().GetResult(); var before = journal.Writes;
                Thread.Sleep(700); // the start's own pending signal has passed; nothing changed, so nothing was written
                Check.Equal(before, journal.Writes);
                for (var i = 1; i <= 200; i++) registry.Update(id, current: i);
                Thread.Sleep(1200);
                Check.Equal(before + 1, journal.Writes);
                journal.FlushAsync().GetAwaiter().GetResult(); Check.Equal(before + 1, journal.Writes);
                var stored = database.Read(DatabaseFile.Catalog, session => (string)session.Scalar("SELECT record_json FROM general_task_history WHERE id=$id", ("$id", id))!);
                Check.Equal(200L, JsonNode.Parse(stored)!["current"]!.GetValue<long>());
                registry.Complete(id); // the last state is written at shutdown without waiting for the interval
            }
            finally { journal.DisposeAsync().AsTask().GetAwaiter().GetResult(); io.DisposeAsync().AsTask().GetAwaiter().GetResult(); }
            Check.True(database.Read(DatabaseFile.Catalog, session => (string)session.Scalar("SELECT record_json FROM general_task_history")!).Contains("completed", StringComparison.Ordinal));
            Check.Equal(0, lines.Count);
        });
        suite.Add("sqlite: two writers on one file both succeed although the first holds its transaction longer than the busy timeout", () =>
        {
            using var temp = new Sandbox();
            using var database = new SqliteDatabase(new AutoSourcarrSettings { DataDir = temp.Path, SqliteBusyTimeoutMs = 250 });
            new SchemaMigrator(database).Initialize();
            using var entered = new ManualResetEventSlim();
            var first = Task.Run(() => database.Write(DatabaseFile.Catalog, session =>
            {
                session.Execute("INSERT INTO general_task_history VALUES('first','{}','2026-12-13')");
                entered.Set(); Thread.Sleep(2500); return 0;
            }));
            Check.True(entered.Wait(TimeSpan.FromSeconds(10)));
            // A write nested in a read waits for its turn as well, and a write nested in that write does not wait for itself.
            var second = Task.Run(() => database.Read(DatabaseFile.Catalog, _ => database.Write(DatabaseFile.Catalog, session =>
                database.Write(DatabaseFile.Catalog, inner => inner.Execute("INSERT INTO general_task_history VALUES('second','{}','2026-12-13')")))));
            var third = Task.Run(() => database.Write(DatabaseFile.Catalog, session => session.Execute("INSERT INTO general_task_history VALUES('third','{}','2026-12-13')")));
            Task.WaitAll([first, second, third], TimeSpan.FromSeconds(30));
            Check.Equal(3L, database.Read(DatabaseFile.Catalog, session => (long)session.Scalar("SELECT count(*) FROM general_task_history")!));
            // The wait ends with the caller's token, and the turn is free again after every writer has finished.
            using var cancelled = new CancellationTokenSource(); using var hold = new ManualResetEventSlim(); using var holding = new ManualResetEventSlim();
            var holder = Task.Run(() => database.Write(DatabaseFile.Catalog, _ => { holding.Set(); hold.Wait(TimeSpan.FromSeconds(20)); return 0; }));
            Check.True(holding.Wait(TimeSpan.FromSeconds(10))); cancelled.CancelAfter(200);
            Check.Throws<OperationCanceledException>(() => database.Write(DatabaseFile.Catalog, _ => 0, cancelled.Token));
            hold.Set(); holder.Wait(TimeSpan.FromSeconds(20));
            Check.Equal(0, database.Write(DatabaseFile.Catalog, _ => 0));
        });
        suite.Add("task journal: unreadable historical records are retained without overwrite", () =>
        {
            using var temp = new Sandbox();
            using var database = new SqliteDatabase(new AutoSourcarrSettings { DataDir = temp.Path });
            new SchemaMigrator(database).Initialize();
            database.Write(DatabaseFile.Catalog, session => session.Execute("INSERT INTO general_task_history VALUES('retained','not json','2026-10-19')"));
            var io = new BoundedWorkScheduler(1, 4);
            var registry = new TaskRegistry(); var journal = new TaskJournal(database, registry, io, new SupportPrivacy());
            try
            {
                journal.StartAsync().GetAwaiter().GetResult(); Check.True(!journal.Available); Check.True(journal.Error.Length > 0);
                registry.Create("new"); Check.Throws<InvalidOperationException>(() => journal.FlushAsync().GetAwaiter().GetResult());
            }
            finally { journal.DisposeAsync().AsTask().GetAwaiter().GetResult(); io.DisposeAsync().AsTask().GetAwaiter().GetResult(); }
            Check.Equal("not json", database.Read(DatabaseFile.Catalog, session => (string)session.Scalar("SELECT record_json FROM general_task_history WHERE id='retained'")!));
        });
    }
}

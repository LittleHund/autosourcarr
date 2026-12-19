using System.Net;
using System.Text;
using System.Text.Json.Nodes;
using AutoSourcarr.Api.Endpoints;
using AutoSourcarr.Api.Security;
using AutoSourcarr.Core.Connections.Types;
using AutoSourcarr.Core.Imports;
using AutoSourcarr.Core.Jobs;
using AutoSourcarr.Core.Matching.Decisions;
using AutoSourcarr.Core.Persistence;
using AutoSourcarr.Core.Settings;
using AutoSourcarr.Tests.Matching;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;

namespace AutoSourcarr.Tests.Imports;

/// <summary>
/// Phase 9 audit fixes: provider-id conflicts refuse the automatic gate (H2), a shutdown keeps a run resumable (H3),
/// previewed import resets (M2), the Match transaction (M3), unrestorable remembered matches return to review (M6) and
/// one run per import id (L3).
/// </summary>
public static partial class ImportsTests
{
    private static string RunState(Setup setup, string importId) =>
        setup.Database.Read(DatabaseFile.Catalog, c => c.Scalar("SELECT state FROM import_runs WHERE id=$id", ("$id", importId)) as string ?? "");

    private static ImportRuns QueuedRuns(Setup setup, JobQueue jobs) => new(setup.Database, setup.Gate, setup.Log, setup.Ingest)
    {
        Manual = setup.Manual, Library = setup.Library, Sources = setup.Sources, History = setup.Log, DataDirectory = setup.DataDirectory, Jobs = jobs,
    };

    /// <summary>Live sources that hold every search whose query contains <see cref="BlockOn"/> until released.</summary>
    private sealed class GatedSources(IImportSourceSearch inner) : IImportSourceSearch
    {
        private TaskCompletionSource? _gate = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private int _blocked;
        public string BlockOn { get; init; } = "";
        public int Blocked => Volatile.Read(ref _blocked);
        public void Release() => Interlocked.Exchange(ref _gate, null)?.TrySetResult();
        public void Hold() => Volatile.Write(ref _gate, new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously));

        public async Task<IReadOnlyList<JsonObject>> SearchAsync(string sourceId, string query, CancellationToken cancellationToken)
        {
            if (Volatile.Read(ref _gate) is { } gate && query.Contains(BlockOn, StringComparison.OrdinalIgnoreCase))
            {
                Interlocked.Increment(ref _blocked);
                await gate.Task.WaitAsync(TimeSpan.FromSeconds(20), cancellationToken).ConfigureAwait(false);
            }
            return await inner.SearchAsync(sourceId, query, cancellationToken).ConfigureAwait(false);
        }

        public Task<JsonObject?> DetailsAsync(long mangaId, CancellationToken cancellationToken) => inner.DetailsAsync(mangaId, cancellationToken);
    }

    private static void RegisterAudit(TestSuite suite)
    {
        suite.Add("imports: a provider id on both sides that differs refuses the automatic gate (H2)", () =>
        {
            using var setup = new Setup();
            var entry = MatchingFixtures.Entry(setup.Database, "Lantern Keeper of the Ninth Harbor", "Mirela Tov");
            MatchingFixtures.Record(setup.Database, entry, Harbor, 777, "Lantern Keeper of the Ninth Harbor", "Mirela Tov");
            setup.Sql("INSERT INTO identity_links(entry_id,provider,external_id,confidence,title,last_checked) VALUES($e,'anilist','111',0.97,'Lantern Keeper of the Ninth Harbor','2026-01-01')",
                ("$e", entry));
            var item = new JsonObject
            {
                ["source"] = long.Parse(Harbor, System.Globalization.CultureInfo.InvariantCulture), ["url"] = "/series/elsewhere",
                ["title"] = "Lantern Keeper of the Ninth Harbor", ["author"] = "Mirela Tov", ["sourceName"] = "Harborlight (EN)",
                [ImportRuns.MetadataKey] = new JsonObject
                {
                    ["identities"] = new JsonArray(new JsonObject { ["provider"] = "AniList", ["external_id"] = "222", ["confidence"] = 0.99 }),
                },
            };
            // The exact full title alone would pass; the different AniList id refuses it.
            var refused = setup.Runs.CandidateEvidence(item, entry);
            Check.True(!refused.Eligible && refused.Reason.StartsWith("different anilist identities", StringComparison.Ordinal), refused.Reason);
            Check.Equal("different anilist identities (222 / 111)", setup.Runs.IdentityConflict(item, entry));
            item[ImportRuns.MetadataKey]!["identities"]![0]!["external_id"] = "111";
            var shared = setup.Runs.CandidateEvidence(item, entry);
            Check.True(shared.Eligible && shared.SharedIdentities.Contains("anilist:111"), shared.Reason);
            // Different providers, or one common id among several, are no conflict.
            Check.True(ImportRuns.IdentityConflict(["mangadex:abc"], ["anilist:1"]) is null, "different providers");
            Check.True(ImportRuns.IdentityConflict(["anilist:1", "anilist:2"], ["anilist:2"]) is null, "one common id");
        });

        suite.Add("imports: a title alone, or a summary under a title below the floor, never imports automatically (hard rule 2)", () =>
        {
            using var setup = new Setup();
            const string Summary = "A lighthouse keeper's daughter rows out each night to relight the beacons of a harbour that the sea keeps swallowing.";
            var entry = MatchingFixtures.Entry(setup.Database, "Lantern Keeper of the Ninth Harbor", "Mirela Tov");
            MatchingFixtures.Record(setup.Database, entry, Harbor, 777, "Lantern Keeper of the Ninth Harbor", "Mirela Tov");
            setup.Sql("UPDATE entries SET description=$d WHERE id=$e", ("$d", Summary), ("$e", entry));
            JsonObject Item(string title, string author = "", string description = "") => new()
            {
                ["source"] = long.Parse(Harbor, System.Globalization.CultureInfo.InvariantCulture), ["url"] = "/series/elsewhere",
                ["title"] = title, ["author"] = author, ["description"] = description, ["sourceName"] = "Harborlight (EN)",
            };
            // The exact title with nothing else: kept for review (an exact cover may still decide), never automatic.
            var alone = setup.Runs.CandidateEvidence(Item("Lantern Keeper of the Ninth Harbor"), entry);
            Check.True(!alone.Eligible && alone.TitleOnly, alone.Reason);
            // The same title with an agreeing creator or summary imports.
            Check.True(setup.Runs.CandidateEvidence(Item("Lantern Keeper of the Ninth Harbor", "Mirela Tov"), entry).Eligible, "title + creator");
            Check.True(setup.Runs.CandidateEvidence(Item("Lantern Keeper of the Ninth Harbor", description: Summary), entry).Eligible, "title + summary");
            // A title below the floor is never lifted by the summary.
            var below = setup.Runs.CandidateEvidence(Item("Lantern Keeper of the Harbor", description: Summary), entry);
            Check.True(!below.Eligible && below.TitleScore < 0.94, below.TitleScore + " " + below.Reason);
            // Metadata records: the title must reach the floor and needs a summary or creator to agree.
            var candidate = new MetadataCandidate { Provider = "anilist", ExternalId = "1", Title = "Lantern Keeper of the Ninth Harbor" };
            Check.Equal(0.0, setup.Runs.MetadataCandidateScore(Item("Lantern Keeper of the Ninth Harbor"), candidate).Score);
            Check.True(setup.Runs.MetadataCandidateScore(Item("Lantern Keeper of the Ninth Harbor", description: Summary), candidate with { Description = Summary }).Score >= 0.94, "metadata title + summary");
            Check.Equal(0.0, setup.Runs.MetadataCandidateScore(Item("Lantern Keeper of the Harbor", description: Summary), candidate with { Description = Summary }).Score);
        });

        suite.Add("imports: a shutdown keeps the run resumable; only a person's Cancel ends it (H3)", () =>
        {
            const string file = "mihon-0.21.tachibk";
            var bytes = File.ReadAllBytes(Fixture(file));
            using (var setup = new Setup())
            {
                var tasks = new TaskRegistry(); var jobs = new JobQueue(tasks);
                setup.Library.Gate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
                var runs = QueuedRuns(setup, jobs);
                var importId = runs.AcceptUpload(bytes, file, Id(41), Person)["import_id"]!.GetValue<string>();
                Check.True(SpinWait.SpinUntil(() => setup.Library.AddCalls > 0, TimeSpan.FromSeconds(10)), "the import reached the library step");
                jobs.DisposeAsync().AsTask().Wait(TimeSpan.FromSeconds(45));
                Check.Equal("running", RunState(setup, importId));
                var upload = Path.Combine(setup.DataDirectory, "imports", importId, "upload.bin");
                Check.True(File.Exists(upload), "the upload stays for the next start");
                setup.Library.Gate = null;
                var restarted = setup.NewRuns();
                Check.Equal(1, restarted.RecoverInterrupted()["resumed_runs"]!.GetValue<int>());
                restarted.Idle().GetAwaiter().GetResult();
                Check.Equal("completed", RunState(setup, importId));
                Check.True(!File.Exists(upload), "the upload is removed once the resumed import finished");
            }
            using (var setup = new Setup())
            {
                var tasks = new TaskRegistry(); var jobs = new JobQueue(tasks);
                try
                {
                    setup.Library.Gate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
                    var runs = QueuedRuns(setup, jobs);
                    var accepted = runs.AcceptUpload(bytes, file, Id(42), Person);
                    var importId = accepted["import_id"]!.GetValue<string>();
                    Check.True(SpinWait.SpinUntil(() => setup.Library.AddCalls > 0, TimeSpan.FromSeconds(10)), "the import reached the library step");
                    Check.True(tasks.RequestCancelAsync(accepted["task_id"]!.GetValue<string>()).GetAwaiter().GetResult(), "the import task is cancellable");
                    runs.Idle().GetAwaiter().GetResult();
                    Check.Equal("cancelled", RunState(setup, importId));
                    Check.True(!Directory.Exists(Path.Combine(setup.DataDirectory, "imports", importId)), "a cancelled import drops its upload");
                    Check.Equal(0, setup.NewRuns().RecoverInterrupted()["resumed_runs"]!.GetValue<int>());
                }
                finally { jobs.DisposeAsync().AsTask().Wait(TimeSpan.FromSeconds(45)); }

                // Clearing history removes the kept upload of a finished run; a running run keeps its upload.
                // (A process that has not looked for interrupted work yet: a run without a job is still about to be resumed.)
                setup.NewRuns();
                var failedFolder = Path.Combine(setup.DataDirectory, "imports", Id(43));
                var runningFolder = Path.Combine(setup.DataDirectory, "imports", Id(44));
                foreach (var (id, folder) in new[] { (Id(43), failedFolder), (Id(44), runningFolder) })
                {
                    Directory.CreateDirectory(folder); File.WriteAllBytes(Path.Combine(folder, "upload.bin"), bytes);
                    setup.Runs.CreateRun(id, file);
                }
                setup.Sql("UPDATE import_runs SET state='failed' WHERE id=$id", ("$id", Id(43)));
                setup.Runs.ClearHistory(Person);
                Check.True(!Directory.Exists(failedFolder), "cleared history drops the kept upload");
                Check.True(File.Exists(Path.Combine(runningFolder, "upload.bin")), "a running import keeps its upload");
            }
        });

        suite.Add("imports: only a person's Cancel pauses discovery; a background pause is resumed afterwards (0.6.0)", () =>
        {
            using var setup = new Setup();
            var tasks = new TaskRegistry(); var jobs = new JobQueue(tasks);
            try
            {
                var gated = new GatedSources(setup.Sources) { BlockOn = "Saltmarsh" };
                var runs = new ImportRuns(setup.Database, setup.Gate, setup.Log, setup.Ingest)
                {
                    Manual = setup.Manual, Library = setup.Library, Sources = gated, History = setup.Log, DataDirectory = setup.DataDirectory, Jobs = jobs,
                };
                jobs.BackgroundResumed += runs.ResumeAfterPause;
                var importId = Id(51);
                var first = setup.Row(importId, 1, "Tidewater Almanac of Glass", Harbor, "/series/tidewater-almanac", "Harborlight (EN)");
                var second = setup.Row(importId, 2, "Saltmarsh Cartographers Guild", Harbor, "/series/saltmarsh-cartographers", "Harborlight (EN)");
                setup.Sql("UPDATE import_runs SET state='completed' WHERE id=$id", ("$id", importId));
                string Suggestion(long item) => setup.Row(importId, item).Text("suggestion_state");

                // A request made while this run's discovery is running: the rows it queued again are searched by the running job.
                Check.True(runs.ScheduleDiscovery(importId, resumeOnly: false) is not null, "discovery queued");
                Check.True(SpinWait.SpinUntil(() => gated.Blocked > 0, TimeSpan.FromSeconds(10)), "discovery reached the second row");
                Check.Equal("done", Suggestion(first));
                runs.ScheduleDiscovery(importId, resumeOnly: false);
                Check.Equal("queued", Suggestion(first));
                gated.Release();
                runs.Idle().GetAwaiter().GetResult();
                Check.Equal("done", Suggestion(first));
                Check.Equal("done", Suggestion(second));

                // A maintenance pause (reset, restore) stops the job; the waiting rows are not paused and are searched after it.
                gated.Hold();
                runs.ScheduleDiscovery(importId, resumeOnly: false);
                Check.True(SpinWait.SpinUntil(() => gated.Blocked > 1, TimeSpan.FromSeconds(10)), "discovery is searching again");
                Check.True(jobs.StopBackgroundAsync("Database reset").GetAwaiter().GetResult(), "background work stopped");
                Check.True(Suggestion(second) != "paused", "a pause does not pause discovery: " + Suggestion(second));
                gated.Release();
                jobs.ResumeBackground();
                runs.Idle().GetAwaiter().GetResult();
                Check.Equal("done", Suggestion(second));
                Check.Equal(1L, setup.Row(importId, second).Integer("suggestion_checked"));

                // A person's Cancel pauses the rows that were still waiting.
                gated.Hold();
                var taskId = runs.ScheduleDiscovery(importId, resumeOnly: false)!;
                Check.True(SpinWait.SpinUntil(() => gated.Blocked > 2, TimeSpan.FromSeconds(10)), "discovery is searching a third time");
                Check.True(tasks.RequestCancelAsync(taskId).GetAwaiter().GetResult(), "discovery is cancellable");
                runs.Idle().GetAwaiter().GetResult();
                Check.Equal("paused", Suggestion(second));
            }
            finally { jobs.DisposeAsync().AsTask().Wait(TimeSpan.FromSeconds(45)); }
        });

        suite.Add("imports: a passing failure is retried, a paused run resumes, and a run nothing works on can be cleared (0.6.0)", () =>
        {
            const string file = "mihon-0.21.tachibk";
            var bytes = File.ReadAllBytes(Fixture(file));
            using var setup = new Setup();
            ImportRuns Runs(JobQueue? jobs = null) => new(setup.Database, setup.Gate, setup.Log, setup.Ingest)
            {
                Manual = setup.Manual, Library = setup.Library, Sources = setup.Sources, History = setup.Log, DataDirectory = setup.DataDirectory, Jobs = jobs,
                ImportRetryDelay = TimeSpan.FromMilliseconds(10),
            };
            // Main Suwayomi unreachable twice: the same job tries again and finishes the run.
            var runs = Runs();
            setup.Library.Unreachable = 2;
            var retried = runs.AcceptUpload(bytes, file, Id(61), Person)["import_id"]!.GetValue<string>();
            runs.Idle().GetAwaiter().GetResult();
            Check.Equal("completed", RunState(setup, retried));

            // Unreachable for every attempt: the run stays resumable. Once this process has looked for interrupted work and
            // nothing works on the run any more, clearing the history removes it (before, it could only wait for a restart).
            setup.Library.Unreachable = 1000;
            var stranded = runs.AcceptUpload(bytes, file, Id(62), Person)["import_id"]!.GetValue<string>();
            runs.Idle().GetAwaiter().GetResult();
            Check.Equal("running", RunState(setup, stranded));
            Check.Equal(1L, runs.ClearHistory(Person)["running_preserved"]!.GetValue<long>());
            Check.Equal(1, runs.RecoverInterrupted()["resumed_runs"]!.GetValue<int>());
            runs.Idle().GetAwaiter().GetResult();
            Check.Equal("running", RunState(setup, stranded));
            Check.True(File.Exists(Path.Combine(setup.DataDirectory, "imports", stranded, "upload.bin")), "the upload is kept while the run can resume");
            Check.Equal(0L, runs.ClearHistory(Person)["running_preserved"]!.GetValue<long>());
            Check.Equal("", RunState(setup, stranded));
            Check.True(!Directory.Exists(Path.Combine(setup.DataDirectory, "imports", stranded)), "a cleared run drops its upload");
            setup.Library.Unreachable = 0;

            // A maintenance pause cancels the import job; the run continues when background work resumes.
            var tasks = new TaskRegistry(); var jobs = new JobQueue(tasks);
            try
            {
                var queued = Runs(jobs);
                jobs.BackgroundResumed += queued.ResumeAfterPause;
                setup.Library.Gate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
                var calls = setup.Library.AddCalls;
                var paused = queued.AcceptUpload(bytes, file, Id(63), Person)["import_id"]!.GetValue<string>();
                Check.True(SpinWait.SpinUntil(() => setup.Library.AddCalls > calls || RunState(setup, paused) == "completed", TimeSpan.FromSeconds(10)), "the import started");
                Check.True(jobs.StopBackgroundAsync("Database reset").GetAwaiter().GetResult(), "background work stopped");
                setup.Library.Gate = null;
                jobs.ResumeBackground();
                queued.Idle().GetAwaiter().GetResult();
                Check.Equal("completed", RunState(setup, paused));
            }
            finally { setup.Library.Gate = null; jobs.DisposeAsync().AsTask().Wait(TimeSpan.FromSeconds(45)); }
        });

        suite.Add("imports: a source skipped after a local timeout leaves the row unfinished, not \"no candidates\" (hard rule 3)", () =>
        {
            using var setup = new Setup();
            var runs = new ImportRuns(setup.Database, setup.Gate, setup.Log, setup.Ingest)
            {
                Manual = setup.Manual, Library = setup.Library, Sources = setup.Sources, History = setup.Log, DataDirectory = setup.DataDirectory,
                SourceCooldown = TimeSpan.FromMilliseconds(400),
            };
            var importId = Id(71);
            var first = setup.Row(importId, 1, "Tidewater Almanac of Glass", Harbor, "/series/tidewater-almanac", "Harborlight (EN)");
            var second = setup.Row(importId, 2, "Saltmarsh Cartographers Guild", Harbor, "/series/saltmarsh-cartographers", "Harborlight (EN)");
            setup.Sources.Failing.Add(Harbor); setup.Sources.Failing.Add(Quill);
            // The row whose own request timed out says so (Retry is available) and is finished.
            var timedOut = runs.LiveSuggestionsAsync(importId, first, "", automatic: true).GetAwaiter().GetResult();
            Check.True(timedOut["source_errors"]!.AsArray().Any(error => error!["kind"]!.GetValue<string>() == "timeout"), timedOut.ToJsonString());
            // The next row is not asked at all (cooldown): it was never searched, so it must not be stored as searched.
            var searches = setup.Sources.Searched.Count;
            var skipped = runs.LiveSuggestionsAsync(importId, second, "", automatic: true).GetAwaiter().GetResult();
            Check.Equal(searches, setup.Sources.Searched.Count);
            Check.True(skipped["live_incomplete"]!.GetValue<bool>(), "the skipped source leaves the row incomplete");
            Check.Equal(0L, setup.Row(importId, second).Integer("suggestion_checked"));
            Check.True(setup.Row(importId, second).Text("suggestion_state") != "done", "not stored as done");
            Check.True(skipped["source_errors"]!.AsArray().Any(error => error!["kind"]!.GetValue<string>() == "deferred"), skipped.ToJsonString());
            // After the wait the source answers and the row is finished.
            setup.Sources.Failing.Clear();
            Thread.Sleep(500);
            var answered = runs.LiveSuggestionsAsync(importId, second, "", automatic: true).GetAwaiter().GetResult();
            Check.True(!answered["live_incomplete"]!.GetValue<bool>(), "answered after the wait");
            Check.Equal(1L, setup.Row(importId, second).Integer("suggestion_checked"));
            Check.Equal("done", setup.Row(importId, second).Text("suggestion_state"));
        });

        suite.Add("imports: a row still unanswered after the discovery's one retry is queued as deferred and searched once more later", () =>
        {
            using var setup = new Setup();
            var runs = new ImportRuns(setup.Database, setup.Gate, setup.Log, setup.Ingest)
            {
                Manual = setup.Manual, Library = setup.Library, Sources = setup.Sources, History = setup.Log, DataDirectory = setup.DataDirectory,
                SourceCooldown = TimeSpan.FromMilliseconds(400),
            };
            var importId = Id(72);
            setup.Row(importId, 1, "Tidewater Almanac of Glass", Harbor, "/series/tidewater-almanac", "Harborlight (EN)");
            setup.Row(importId, 2, "Saltmarsh Cartographers Guild", Harbor, "/series/saltmarsh-cartographers", "Harborlight (EN)");
            var third = setup.Row(importId, 3, "Lanternfish Postal Route", Harbor, "/series/lanternfish-postal", "Harborlight (EN)");
            setup.Sources.Failing.Add(Harbor); setup.Sources.Failing.Add(Quill);
            // Row 1 times out, rows 2 and 3 are skipped; after the wait row 2 times out and row 3 is skipped again.
            runs.ScheduleDiscovery(importId, resumeOnly: false);
            Check.True(SpinWait.SpinUntil(() => setup.Row(importId, third).Text("reason") == ImportRuns.DeferredDiscoveryReason, TimeSpan.FromSeconds(20)),
                "the unanswered row is written back as deferred: " + setup.Row(importId, third).Text("suggestion_state") + " / " + setup.Row(importId, third).Text("reason"));
            Check.Equal("queued", setup.Row(importId, third).Text("suggestion_state"));
            Check.Equal(0L, setup.Row(importId, third).Integer("suggestion_checked"));
            // The one later discovery finishes it once the source answers.
            setup.Sources.Failing.Clear();
            Check.True(SpinWait.SpinUntil(() => setup.Row(importId, third).Integer("suggestion_checked") == 1, TimeSpan.FromSeconds(20)), "searched again later");
        });

        suite.Add("imports: rejection and remembered-match resets need the preview they confirm (M2)", () =>
        {
            using var setup = new Setup();
            var wrong = MatchingFixtures.Entry(setup.Database, "Lantern Keeper", "Someone Else");
            MatchingFixtures.Record(setup.Database, wrong, Quill, 888, "Lantern Keeper", "Someone Else");
            var item = new JsonObject
            {
                ["source"] = long.Parse(Harbor, System.Globalization.CultureInfo.InvariantCulture), ["url"] = "/series/elsewhere",
                ["title"] = "Lantern Keeper of the Ninth Harbor", ["sourceName"] = "Harborlight (EN)",
            };
            var preview = setup.Runs.PreviewResetRejections();
            Check.Equal(0L, preview["rejections"]!.GetValue<long>());
            setup.Runs.RememberRejection(item, wrong);
            Check.Throws<ImportConflictException>(() => setup.Runs.ResetRejections(Person, preview["preview_token"]!.GetValue<string>()));
            Check.True(setup.Runs.IsRejected(item, wrong), "a stale preview resets nothing");
            var fresh = setup.Runs.PreviewResetRejections();
            Check.True(fresh["rejections"]!.GetValue<long>() >= 1, fresh.ToJsonString());
            Check.True(setup.Runs.ResetRejections(Person, fresh["preview_token"]!.GetValue<string>())["rejections_cleared"]!.GetValue<long>() >= 1, "confirmed reset");
            Check.True(!setup.Runs.IsRejected(item, wrong), "rejection forgotten");

            var mapping = setup.Runs.PreviewResetManualAutoresolve();
            setup.Runs.RememberManualAutoresolve(item, wrong, Person);
            Check.Throws<ImportConflictException>(() => setup.Runs.ResetManualAutoresolve(Person, mapping["preview_token"]!.GetValue<string>()));
            var current = setup.Runs.PreviewResetManualAutoresolve();
            Check.Equal(1L, current["autoresolve_mappings"]!.GetValue<long>());
            Check.Equal(1L, setup.Runs.ResetManualAutoresolve(Person, current["preview_token"]!.GetValue<string>())["autoresolve_mappings_removed"]!.GetValue<long>());

            // The routes: GET preview, POST {confirm, preview_token}; the recheck after a reset is a task (202).
            var settings = new AutoSourcarrSettings { AdminToken = "admin" };
            using var host = new HostBuilder().ConfigureWebHost(builder => builder.UseTestServer()
                .ConfigureServices(collection => collection.AddRouting())
                .Configure(app =>
                {
                    app.UseRouting();
                    app.UseEndpoints(endpoints =>
                    {
                        var group = endpoints.MapGroup("/api/v1").AddEndpointFilter(new AdminAuthorizationFilter(() => settings));
                        ImportsV1Endpoints.Map(group, ApiJsonContext.Default, new ImportsV1Services { Runs = setup.Runs });
                    });
                })).Build();
            host.StartAsync().GetAwaiter().GetResult();
            using var admin = host.GetTestServer().CreateClient();
            admin.DefaultRequestHeaders.Add("X-Admin-Token", "admin");
            HttpResponseMessage Post(string path, string body) => admin.PostAsync(path, new StringContent(body, Encoding.UTF8, "application/json")).GetAwaiter().GetResult();
            setup.Runs.RememberRejection(item, wrong);
            using (var unconfirmed = Post("/api/v1/imports/reset-rejections", "{}")) Check.Equal(HttpStatusCode.BadRequest, unconfirmed.StatusCode);
            using (var stale = Post("/api/v1/imports/reset-rejections", """{"confirm":true,"preview_token":"stale"}""")) Check.Equal(HttpStatusCode.Conflict, stale.StatusCode);
            var token = JsonNode.Parse(admin.GetStringAsync("/api/v1/imports/reset-rejections").GetAwaiter().GetResult())!["preview_token"]!.GetValue<string>();
            using (var confirmed = Post("/api/v1/imports/reset-rejections", new JsonObject { ["confirm"] = true, ["preview_token"] = token }.ToJsonString()))
                Check.Equal(HttpStatusCode.OK, confirmed.StatusCode);
            Check.True(!setup.Runs.IsRejected(item, wrong), "reset through the route");
            var mappingToken = JsonNode.Parse(admin.GetStringAsync("/api/v1/imports/reset-manual-autoresolve").GetAwaiter().GetResult())!["preview_token"]!.GetValue<string>();
            using (var confirmed = Post("/api/v1/imports/reset-manual-autoresolve", new JsonObject { ["confirm"] = true, ["preview_token"] = mappingToken }.ToJsonString()))
                Check.Equal(HttpStatusCode.OK, confirmed.StatusCode);
            using (var recheck = Post("/api/v1/imports/recheck-after-reset", "{}")) Check.Equal(HttpStatusCode.Accepted, recheck.StatusCode);
            setup.Runs.Idle().GetAwaiter().GetResult();
            Check.True(setup.Log.Kinds.Count(kind => kind == "reset.import.rejections") == 2, string.Join(',', setup.Log.Kinds));
            host.StopAsync().GetAwaiter().GetResult();
        });

        suite.Add("imports: racing Match clicks leave the remembered match on the row's entry (M3)", () =>
        {
            using var setup = new Setup();
            var first = MatchingFixtures.Entry(setup.Database, "Lantern Keeper of the Ninth Harbor", "Mirela Tov");
            MatchingFixtures.Record(setup.Database, first, Harbor, 777, "Lantern Keeper of the Ninth Harbor", "Mirela Tov");
            var second = MatchingFixtures.Entry(setup.Database, "Lantern Keeper of the Ninth Harbor (Remastered)", "Mirela Tov");
            MatchingFixtures.Record(setup.Database, second, Harbor, 778, "Lantern Keeper of the Ninth Harbor (Remastered)", "Mirela Tov");
            for (var round = 0; round < 6; round++)
            {
                var importId = Id(50 + round);
                var itemId = setup.Row(importId, 1, "Lantern Keeper of the Ninth Harbor", Harbor, "/series/race-" + round, "Harborlight (EN)", "Mirela Tov");
                var clicks = new[] { first, second }.Select(entry => Task.Run(() => setup.Runs.ScheduleMatch(importId, itemId, entry, Person))).ToArray();
                Task.WaitAll(clicks);
                setup.Runs.Idle().GetAwaiter().GetResult();
                var row = setup.Row(importId, itemId);
                var key = setup.Runs.RejectionKey(ImportRuns.ItemPayload(row));
                var remembered = setup.Database.Read(DatabaseFile.Catalog, c => c.Scalar("SELECT target_entry_id_hint FROM import_manual_autoresolve WHERE backup_key=$key", ("$key", key)));
                Check.True(row.Text("state") is "added" or "existing", row.Text("state") + ": " + row.Text("reason"));
                Check.Equal(row.Integer("entry_id"), Convert.ToInt64(remembered, System.Globalization.CultureInfo.InvariantCulture));
            }
        });

        suite.Add("imports: a remembered manual match whose work is gone returns to review after a reset (M6)", () =>
        {
            using var setup = new Setup();
            var entry = MatchingFixtures.Entry(setup.Database, "Salt and Ember Cartography", "Ines Varo");
            var importId = Id(61);
            var itemId = setup.Row(importId, 1, "Salt and Ember Cartography", Harbor, "/series/salt-and-ember-cartography", "Harborlight (EN)", "Ines Varo");
            setup.Runs.ScheduleMatch(importId, itemId, entry, Person);
            setup.Runs.Idle().GetAwaiter().GetResult();
            Check.True(setup.Row(importId, itemId).Text("state") is "added" or "existing", setup.Row(importId, itemId).Text("reason"));
            setup.Sql("DELETE FROM source_matches"); setup.Sql("DELETE FROM source_variants"); setup.Sql("DELETE FROM titles"); setup.Sql("DELETE FROM entries");
            var result = setup.Runs.RecheckAfterReset(DecisionActor.Automatic);
            Check.True(result["restored"]!.GetValue<int>() == 0 && result["reopened"]!.GetValue<int>() == 1 && result["manual_reopened"]!.GetValue<int>() == 1, result.ToJsonString());
            var row = setup.Row(importId, itemId);
            Check.True(row.Text("state") == "unresolved" && row["entry_id"] is null, row.Text("state"));
            Check.True(row.Text("reason").Contains("could not be restored", StringComparison.Ordinal), row.Text("reason"));
            Check.True(setup.Log.Kinds.Contains("import.recheck.reopened"), string.Join(',', setup.Log.Kinds));
            // The remembered match itself is a manual decision: it stays until its explicit reset.
            Check.Equal(1L, setup.Database.Read(DatabaseFile.Catalog, c => Convert.ToInt64(c.Scalar("SELECT COUNT(*) FROM import_manual_autoresolve"), System.Globalization.CultureInfo.InvariantCulture)));
        });

        suite.Add("imports: the same X-Import-Id twice creates one run and one import (L3)", () =>
        {
            const string file = "mihon-0.21.tachibk";
            var bytes = File.ReadAllBytes(Fixture(file));
            using var setup = new Setup();
            var answers = Enumerable.Range(0, 4).Select(_ => Task.Run(() => setup.Runs.AcceptUpload(bytes, file, Id(70), Person))).ToArray();
            Task.WaitAll(answers);
            setup.Runs.Idle().GetAwaiter().GetResult();
            Check.True(answers.All(answer => answer.Result["import_id"]!.GetValue<string>() == Id(70)), "one identity");
            Check.Equal(1, answers.Count(answer => answer.Result["version"] is not null));
            Check.Equal(1L, setup.Database.Read(DatabaseFile.Catalog, c => Convert.ToInt64(c.Scalar("SELECT COUNT(*) FROM import_runs"), System.Globalization.CultureInfo.InvariantCulture)));
            Check.Equal(2, setup.Library.AddCalls);
            Check.Equal(1, setup.Log.Kinds.Count(kind => kind == "import.upload"));
        });
    }
}

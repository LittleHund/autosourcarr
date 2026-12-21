using System.Net;
using System.Text;
using System.Text.Json.Nodes;
using AutoSourcarr.Core.Catalogue.Maintenance;
using AutoSourcarr.Core.Concurrency;
using AutoSourcarr.Core.Jobs;
using AutoSourcarr.Core.Library;
using AutoSourcarr.Core.Matching.Decisions;
using AutoSourcarr.Core.Matching.Manual;
using AutoSourcarr.Core.Persistence;
using AutoSourcarr.Core.Settings;
using AutoSourcarr.Core.Sources;
using AutoSourcarr.Core.Sources.Library;

namespace AutoSourcarr.Tests.Matching;

/// <summary>0.6.0 audit (catalogue reset): the rebuild is queued or nothing is cleared, an interrupted reset finishes at the
/// next start, upgrade markers and download rows survive.</summary>
public static class CatalogueResetTests
{
    private static readonly DecisionActor Owner = DecisionActor.User("owner");

    public static void Register(TestSuite suite)
    {
        suite.Add("catalogue reset: the library rebuild is queued after a reset, and a reset that cannot queue it clears nothing", () =>
        {
            using var f = new Setup();
            f.Database.Write(DatabaseFile.Catalog, c => c.Execute("""
                INSERT INTO entries(id,preferred_title,created_at,updated_at) VALUES(41,'Work','now','now');
                INSERT INTO settings(key,value) VALUES('startup_catalog_maintenance_version','"0.2.69"'),('bound_title_consensus_version','"0.2.78"'),('duplicate_review_snapshot_v1','{}');
                """));
            ManualFixture.Record(f.Database, 41, "a", 10, "Work");
            // No rebuild wired: the reset refuses before anything is cleared.
            var bare = new CatalogueMaintenance(f.Database, f.Gate, f.Log, f.Manual, library: f.Library, jobs: f.Jobs);
            var refused = Check.Throws<InvalidOperationException>(() => bare.ResetAsync(full: false, Owner).GetAwaiter().GetResult());
            Check.True(refused.Message.Contains("nothing was cleared", StringComparison.Ordinal), refused.Message);
            Check.Throws<InvalidOperationException>(() => bare.ResetAsync(full: true, Owner).GetAwaiter().GetResult());
            Check.Equal(1L, ManualFixture.Count(f.Database, "SELECT COUNT(*) FROM entries"));
            Check.Equal(1L, ManualFixture.Count(f.Database, "SELECT COUNT(*) FROM source_matches"));
            Check.Equal(0L, ManualFixture.Count(f.Database, "SELECT COUNT(*) FROM settings WHERE key='" + CatalogueMaintenance.PendingSetting + "'"));

            var result = f.Maintenance().ResetAsync(full: false, Owner).GetAwaiter().GetResult();
            Check.True(result["subbed_rebrowse_queued"]!.GetValue<bool>(), "the rebuild is queued: " + result.ToJsonString());
            Check.True(result["catalog_hint_replay_queued"]!.GetValue<bool>(), "the old catalogue is queued for revalidation");
            Check.Equal(1, result["subbed_restored"]!.GetValue<int>());
            f.WaitForRebuild();
            Check.Equal("41:a:10", string.Join(",", f.Rebuilt));
            Check.True(SpinWait.SpinUntil(() => f.Discovery > 0, TimeSpan.FromSeconds(10)), "finding new entries starts after the rebuild");
            // The one-time upgrade markers stay; other state is cleared.
            Check.Equal(2L, ManualFixture.Count(f.Database, "SELECT COUNT(*) FROM settings WHERE key IN ('startup_catalog_maintenance_version','bound_title_consensus_version')"));
            Check.Equal(0L, ManualFixture.Count(f.Database, "SELECT COUNT(*) FROM settings WHERE key='duplicate_review_snapshot_v1'"));
            // The upgrade cleanup keeps the restored subscription's only trusted title.
            f.Database.Write(DatabaseFile.Catalog, c => c.Execute("INSERT INTO titles(entry_id,title,normalized,title_type) VALUES(41,'Werk','werk','translated-origin'),(41,'Work Id','work id','identity-primary'),(41,'Old','old','source')"));
            bare.SanitizeCatalogText();
            Check.Equal(3L, ManualFixture.Count(f.Database, "SELECT COUNT(*) FROM titles WHERE entry_id=41 AND title_type IN ('main-library','translated-origin','identity-primary')"));
            Check.Equal(0L, ManualFixture.Count(f.Database, "SELECT COUNT(*) FROM titles WHERE title_type='source'"));
        });

        suite.Add("catalogue reset: a reset interrupted after its clearing is finished at the next start", () =>
        {
            using var f = new Setup();
            f.Database.Write(DatabaseFile.Catalog, c => c.Execute("INSERT INTO entries(id,preferred_title,created_at,updated_at) VALUES(41,'Work','now','now')"));
            ManualFixture.Record(f.Database, 41, "a", 10, "Work");
            var seed = new JsonObject
            {
                ["entry_id"] = 41, ["canonical_entry_id"] = 41, ["title"] = "Work", ["manual_title"] = false,
                ["rebuild_hints"] = new JsonArray(new JsonObject { ["source_id"] = "a", ["source_manga_id"] = 10 }),
            };
            // The clearing committed with its seeds; the process stopped before the restore.
            f.Maintenance().ClearTables(full: false, Owner, [seed]);
            Check.Equal(0L, ManualFixture.Count(f.Database, "SELECT COUNT(*) FROM entries"));
            Check.Equal(1L, ManualFixture.Count(f.Database, "SELECT COUNT(*) FROM settings WHERE key='" + CatalogueMaintenance.PendingSetting + "'"));

            var resumed = f.Maintenance().ResumePendingReset();
            Check.True(resumed["pending"]!.GetValue<bool>() && resumed["subbed_rebrowse_queued"]!.GetValue<bool>(), resumed.ToJsonString());
            Check.Equal("Work", f.Database.Read(DatabaseFile.Catalog, c => c.Scalar("SELECT preferred_title FROM entries WHERE id=41") as string));
            f.WaitForRebuild();
            Check.Equal("41:a:10", string.Join(",", f.Rebuilt));
            Check.True(f.Log.Kinds.Contains("reset.resume"), "the resume is logged");
            Check.True(f.Maintenance().ResumePendingReset()["pending"]!.GetValue<bool>() == false, "a finished reset is not resumed again");
        });

        suite.Add("catalogue reset: a download row follows its rebuilt chapter", () =>
        {
            using var f = new Setup();
            var work = ManualFixture.Entry(f.Database, "Work"); ManualFixture.Record(f.Database, work, "a", 10, "Work");
            long Chapter(long entry, string key) => f.Database.Write(DatabaseFile.Origins, o =>
            {
                o.Execute("INSERT INTO virtual_chapters(entry_id,chapter_key,chapter_number,volume_number,display_name,created_at,updated_at) VALUES($e,$k,1,0,'Chapter','t','t')", ("$e", entry), ("$k", key));
                return Convert.ToInt64(o.Scalar("SELECT last_insert_rowid()"), System.Globalization.CultureInfo.InvariantCulture);
            });
            var chapter = Chapter(work, "c:1");
            f.Database.Write(DatabaseFile.Catalog, c =>
            {
                c.Execute("INSERT INTO library_series(entry_id,in_library,series_name,folder,folder_key,added_at,updated_at) VALUES($e,1,'Work','Work','WORK','t','t')", ("$e", work));
                return c.Execute("INSERT INTO library_downloads(chapter_id,entry_id,file,downloaded_at) VALUES($c,$e,'Work/Ch.001.cbz','t')", ("$c", chapter), ("$e", work));
            });
            var maintenance = f.Maintenance();
            maintenance.ClearTables(full: false, Owner);
            Check.Equal(0L, Convert.ToInt64(f.Database.Read(DatabaseFile.Origins, o => o.Scalar("SELECT COUNT(*) FROM virtual_chapters")), System.Globalization.CultureInfo.InvariantCulture));
            // The work is matched again under a new entry id; its chapters get new ids.
            var rebuilt = ManualFixture.Entry(f.Database, "Work"); ManualFixture.Record(f.Database, rebuilt, "a", 10, "Work");
            maintenance.RekeyKeptDecisions();
            var store = new LibraryStore(f.Database);
            Check.Equal(0, store.AdoptResetDownloads(rebuilt));
            Chapter(rebuilt, "c:0"); var fresh = Chapter(rebuilt, "c:1");
            Check.True(fresh != chapter, "the rebuilt chapter has a new id");
            Check.Equal(1, store.AdoptResetDownloads(rebuilt));
            Check.Equal("Work/Ch.001.cbz", store.Downloaded(rebuilt)[fresh]);
            Check.Equal(1L, ManualFixture.Count(f.Database, "SELECT COUNT(*) FROM library_downloads"));
            Check.Equal(0L, ManualFixture.Count(f.Database, "SELECT COUNT(*) FROM settings WHERE key='" + LibraryStore.ResetDownloadKeys + "'"));
            Check.Equal(0, store.AdoptResetDownloads(rebuilt));
        });

        // 0.6.0 second review (hard rule 1): what the owner did after a reset is never undone by finishing that reset.
        suite.Add("catalogue reset: a merge or deletion made after a reset survives a resume", () =>
        {
            using var f = new Setup();
            f.Database.Write(DatabaseFile.Catalog, c => c.Execute("INSERT INTO entries(id,preferred_title,created_at,updated_at) VALUES(41,'Work','now','now')"));
            ManualFixture.Record(f.Database, 41, "a", 10, "Work");
            var seed = new JsonObject
            {
                ["entry_id"] = 41, ["canonical_entry_id"] = 41, ["title"] = "Work", ["manual_title"] = false,
                ["rebuild_hints"] = new JsonArray(new JsonObject { ["source_id"] = "a", ["source_manga_id"] = 10 }),
            };
            f.Maintenance().ClearTables(full: false, Owner, [seed]);
            // First start: the restore runs, the rebuild cannot reach its sources, so the reset stays open.
            f.Fail = true;
            var first = f.Maintenance().ResumePendingReset();
            Check.Equal(1, first["subbed_restored"]!.GetValue<int>());
            Check.True(SpinWait.SpinUntil(() => Volatile.Read(ref f.Rechecks) == 1, TimeSpan.FromSeconds(20)), "the first rebuild job ended");
            Thread.Sleep(200);
            Check.Equal(1L, ManualFixture.Count(f.Database, "SELECT COUNT(*) FROM settings WHERE key='" + CatalogueMaintenance.PendingSetting + "' AND json_extract(value,'$.restored')=1"));
            // The owner merges the subscribed work into another one.
            f.Database.Write(DatabaseFile.Catalog, c => c.Execute("""
                INSERT INTO entries(id,preferred_title,created_at,updated_at) VALUES(50,'Other','now','now');
                DELETE FROM titles WHERE entry_id=41; DELETE FROM entries WHERE id=41;
                INSERT INTO entry_aliases(old_entry_id,canonical_entry_id,reason,merged_at) VALUES(41,50,'manual-merge','now');
                """));
            f.Fail = false;
            var second = f.Maintenance().ResumePendingReset();
            Check.Equal("already-done", second["restore"]!.GetValue<string>());
            Check.True(second["subbed_restored"] is null, "the seeds are not applied a second time");
            f.WaitForRebuild();
            Check.Equal(0L, ManualFixture.Count(f.Database, "SELECT COUNT(*) FROM entries WHERE id=41"));
            Check.Equal(50L, ManualFixture.Count(f.Database, "SELECT canonical_entry_id FROM entry_aliases WHERE old_entry_id=41"));
            Check.Equal(1, f.Rebuilt.Count);
            // Applying the seeds directly (a restore that stopped half-way) leaves a merged or deleted work alone as well.
            Check.Equal(0, f.Library.RestoreResetSeeds([seed]));
            Check.Equal(0L, ManualFixture.Count(f.Database, "SELECT COUNT(*) FROM entries WHERE id=41"));
            f.Database.Write(DatabaseFile.Catalog, c => c.Execute("DELETE FROM entry_aliases; INSERT INTO deleted_entries_history(old_entry_id,preferred_title,source_records,deleted_at) VALUES(41,'Work',1,'now')"));
            Check.Equal(0, f.Library.RestoreResetSeeds([seed]));
            Check.Equal(0L, ManualFixture.Count(f.Database, "SELECT COUNT(*) FROM entries WHERE id=41"));
        });

        suite.Add("catalogue reset: a refused reset writes nothing, also with an unfinished reset before it", () =>
        {
            using var f = new Setup();
            f.Database.Write(DatabaseFile.Catalog, c => c.Execute("INSERT INTO entries(id,preferred_title,created_at,updated_at) VALUES(41,'Work','now','now')"));
            ManualFixture.Record(f.Database, 41, "a", 10, "Work");
            var seed = new JsonObject { ["entry_id"] = 41, ["canonical_entry_id"] = 41, ["title"] = "Work", ["manual_title"] = false, ["rebuild_hints"] = new JsonArray() };
            // An earlier reset stopped right after its clearing: its restore has not run.
            f.Maintenance().ClearTables(full: false, Owner, [seed]);
            string State() => string.Join("|", f.Database.Read(DatabaseFile.Catalog, c => c.QueryAs<string>(
                "SELECT 'e'||id FROM entries UNION ALL SELECT 'a'||old_entry_id FROM entry_aliases UNION ALL SELECT 't'||id FROM titles UNION ALL SELECT key||'='||value FROM settings ORDER BY 1")));
            var before = State(); var logged = f.Log.Kinds.Count;
            var refused = Check.Throws<InvalidOperationException>(() => f.Maintenance().ResetAsync(full: false, Owner, previewToken: "not-the-preview").GetAwaiter().GetResult());
            Check.True(refused.Message.Contains("nothing was reset", StringComparison.Ordinal), refused.Message);
            Check.Equal(before, State());
            Check.Equal(logged, f.Log.Kinds.Count);
            // With the confirmed preview the earlier reset is settled first and the new one runs.
            var token = f.Manual.PreviewReset(ManualResetScope.All)["preview_token"]!.GetValue<string>();
            var result = f.Maintenance().ResetAsync(full: false, Owner, previewToken: token).GetAwaiter().GetResult();
            Check.True(result["reset"]!.GetValue<bool>() && result["subbed_rebrowse_queued"]!.GetValue<bool>(), result.ToJsonString());
            f.WaitForRebuild();
        });

        suite.Add("catalogue reset: a decision saved while the covers are cleared refuses the reset inside its transaction", () =>
        {
            using var f = new Setup();
            f.Database.Write(DatabaseFile.Catalog, c => c.Execute("INSERT INTO entries(id,preferred_title,created_at,updated_at) VALUES(41,'Work','now','now')"));
            ManualFixture.Record(f.Database, 41, "a", 10, "Work");
            var token = f.Manual.PreviewReset(ManualResetScope.All)["preview_token"]!.GetValue<string>();
            // The API stays writable during the snapshot and the cover deletion: a title is set after the last check before the clearing.
            f.Covers = () => f.Database.Write(DatabaseFile.Catalog, c => c.Execute("INSERT INTO preferred_title_overrides(entry_id,title,updated_at) VALUES(41,'My title','t')"));
            var logged = f.Log.Kinds.Count;
            var refused = Check.Throws<InvalidOperationException>(() => f.Maintenance().ResetAsync(full: true, Owner, previewToken: token).GetAwaiter().GetResult());
            Check.True(refused.Message.Contains("changed after the preview; nothing was reset", StringComparison.Ordinal), refused.Message);
            Check.Equal(1L, ManualFixture.Count(f.Database, "SELECT COUNT(*) FROM entries WHERE id=41"));
            Check.Equal(1L, ManualFixture.Count(f.Database, "SELECT COUNT(*) FROM source_matches"));
            Check.Equal(1L, ManualFixture.Count(f.Database, "SELECT COUNT(*) FROM preferred_title_overrides WHERE title='My title'"));
            Check.Equal(0L, ManualFixture.Count(f.Database, "SELECT COUNT(*) FROM settings WHERE key='" + CatalogueMaintenance.PendingSetting + "'"));
            Check.Equal(logged, f.Log.Kinds.Count);
        });

        suite.Add("catalogue reset: library membership and monitoring are part of the preview token", () =>
        {
            using var f = new Setup();
            f.Database.Write(DatabaseFile.Catalog, c => c.Execute("INSERT INTO entries(id,preferred_title,created_at,updated_at) VALUES(41,'Work','now','now')"));
            string Token() => f.Manual.PreviewReset(ManualResetScope.All)["preview_token"]!.GetValue<string>();
            var preview = f.Manual.PreviewReset(ManualResetScope.All); var empty = Token();
            f.Database.Write(DatabaseFile.Catalog, c => c.Execute("INSERT INTO library_series(entry_id,in_library,series_name,folder,folder_key,added_at,updated_at) VALUES(41,1,'Work','Work','WORK','t','t')"));
            var member = Token(); Check.True(member != empty, "library membership changes the token");
            f.Database.Write(DatabaseFile.Catalog, c => c.Execute("INSERT INTO library_tracking(entry_id,monitored,revision,observation_json,observed_at,updated_at) VALUES(41,1,1,'{}','t','t')"));
            var monitored = Token(); Check.True(monitored != member, "monitoring changes the token");
            // Bookkeeping of the same membership (revision, clocks) is no change, and the shown counts stay those of the decisions.
            f.Database.Write(DatabaseFile.Catalog, c => c.Execute("UPDATE library_tracking SET revision=2,observed_at='u',updated_at='u'; UPDATE library_series SET updated_at='u'"));
            Check.Equal(monitored, Token());
            Check.Equal(preview["counts"]!.ToJsonString(), f.Manual.PreviewReset(ManualResetScope.All)["counts"]!.ToJsonString());
            // The clearing itself refuses the older preview and clears nothing.
            Check.Throws<InvalidOperationException>(() => f.Maintenance().ClearTables(full: true, Owner, previewToken: empty));
            Check.Equal(1L, ManualFixture.Count(f.Database, "SELECT COUNT(*) FROM library_series"));
            Check.Equal(1L, ManualFixture.Count(f.Database, "SELECT COUNT(*) FROM entries"));
        });

        suite.Add("catalogue reset: download keys left after a work's rebuild are dropped and counted", () =>
        {
            using var f = new Setup();
            var work = ManualFixture.Entry(f.Database, "Work"); ManualFixture.Record(f.Database, work, "a", 10, "Work");
            long Chapter(string key) => f.Database.Write(DatabaseFile.Origins, o =>
            {
                o.Execute("INSERT INTO virtual_chapters(entry_id,chapter_key,chapter_number,volume_number,display_name,created_at,updated_at) VALUES($e,$k,1,0,'Chapter','t','t')", ("$e", work), ("$k", key));
                return Convert.ToInt64(o.Scalar("SELECT last_insert_rowid()"), System.Globalization.CultureInfo.InvariantCulture);
            });
            var one = Chapter("c:1"); var nine = Chapter("c:9");
            f.Database.Write(DatabaseFile.Catalog, c => c.Execute("INSERT INTO library_downloads(chapter_id,entry_id,file,downloaded_at) VALUES($a,$e,'Work/Ch.001.cbz','t'),($b,$e,'Work/Ch.009.cbz','t')", ("$a", one), ("$b", nine), ("$e", work)));
            var seed = new JsonObject { ["entry_id"] = work, ["canonical_entry_id"] = work, ["title"] = "Work", ["manual_title"] = false, ["rebuild_hints"] = new JsonArray() };
            f.Maintenance().ClearTables(full: false, Owner, [seed]);
            f.Database.Write(DatabaseFile.Catalog, c => c.Execute("INSERT INTO entries(id,preferred_title,created_at,updated_at) VALUES($e,'Work','t','t')", ("$e", work)));
            // Chapter 9 comes back under another key (its number changed).
            var fresh = Chapter("c:1"); Chapter("c:9.5");
            var store = new LibraryStore(f.Database);
            // While the reset is unfinished nothing counts as left over.
            Check.Equal(1, store.AdoptResetDownloads(work, rebuilt: true, out var early));
            Check.Equal(0, early);
            Check.Equal(1L, ManualFixture.Count(f.Database, "SELECT COUNT(*) FROM settings WHERE key='" + LibraryStore.ResetDownloadKeys + "'"));
            f.Database.Write(DatabaseFile.Catalog, c => c.Execute("DELETE FROM settings WHERE key='" + CatalogueMaintenance.PendingSetting + "'"));
            Check.Equal(0, store.AdoptResetDownloads(work));
            Check.Equal(1L, ManualFixture.Count(f.Database, "SELECT COUNT(*) FROM settings WHERE key='" + LibraryStore.ResetDownloadKeys + "'"));
            Check.Equal(0, store.AdoptResetDownloads(work, rebuilt: true, out var dropped));
            Check.Equal(1, dropped);
            Check.Equal(0L, ManualFixture.Count(f.Database, "SELECT COUNT(*) FROM settings WHERE key='" + LibraryStore.ResetDownloadKeys + "'"));
            Check.Equal("Work/Ch.001.cbz", store.Downloaded(work)[fresh]);
            Check.Equal(2L, ManualFixture.Count(f.Database, "SELECT COUNT(*) FROM library_downloads"));
        });

        suite.Add("catalogue reset: decisions of a work that came back split are listed, and no owner is picked", () =>
        {
            using var f = new Setup();
            var work = ManualFixture.Entry(f.Database, "Work");
            ManualFixture.Record(f.Database, work, "a", 10, "Work"); ManualFixture.Record(f.Database, work, "b", 20, "Work");
            f.Database.Write(DatabaseFile.Catalog, c => c.Execute("INSERT INTO preferred_title_overrides(entry_id,title,updated_at) VALUES($e,'My title','t')", ("$e", work)));
            var maintenance = f.Maintenance();
            maintenance.ClearTables(full: false, Owner);
            var left = ManualFixture.Entry(f.Database, "Work A"); ManualFixture.Record(f.Database, left, "a", 10, "Work");
            var right = ManualFixture.Entry(f.Database, "Work B"); ManualFixture.Record(f.Database, right, "b", 20, "Work");
            var result = maintenance.RekeyKeptDecisions();
            Check.Equal(1, result["waiting_split_works"]!.GetValue<int>());
            Check.Equal("Work A,Work B", string.Join(",", result["waiting_split"]![0]!["works"]!.AsArray().Select(item => item!["title"]!.GetValue<string>())));
            Check.True(CatalogueMaintenance.WaitingSplitText(result).Contains("Work A / Work B", StringComparison.Ordinal), CatalogueMaintenance.WaitingSplitText(result));
            Check.Equal((long)work, ManualFixture.Count(f.Database, "SELECT entry_id FROM preferred_title_overrides"));
            Check.Equal(0L, ManualFixture.Count(f.Database, "SELECT COUNT(*) FROM entry_aliases"));
        });
    }

    private sealed class Setup : IDisposable
    {
        private readonly Sandbox _temp = new();
        private readonly SuwayomiClient _client;
        private readonly BoundedWorkScheduler _io = new(1, 4);
        public SqliteDatabase Database { get; }
        public object Gate { get; } = new();
        public InMemoryDecisionLog Log { get; } = new();
        public ManualDecisions Manual { get; }
        public SuwayomiLibrary Library { get; }
        public JobQueue Jobs { get; } = new(new TaskRegistry());
        public List<string> Rebuilt { get; } = [];
        public int Discovery;
        public int Rechecks;
        public volatile bool Fail;
        /// <summary>Runs where the reset clears the cover cache (after its token checks, before the clearing transaction).</summary>
        public Action? Covers;

        public Setup()
        {
            Database = ManualFixture.Open(_temp);
            Manual = new ManualDecisions(Database, Gate, Log);
            _client = new SuwayomiClient(SettingsLoader.Load(), "http://main.test:4567", handler: new FakeMain());
            Library = new SuwayomiLibrary(Database, new SettingsRepository(Database), () => new AutoSourcarrSettings { MainSuwayomiUrl = "http://main.test:4567" }, () => _client, _io);
        }

        /// <summary>A maintenance service wired like the runtime (a new one stands for the next start).</summary>
        public CatalogueMaintenance Maintenance() => new(Database, Gate, Log, Manual, new CatalogueMaintenanceHooks
        {
            RebuildHintsForEntries = ids => ids.ToDictionary(id => id, id => new JsonArray(Database.Read(DatabaseFile.Catalog, c => c.Query("SELECT source_id,source_manga_id FROM source_matches WHERE entry_id=$id", ("$id", id)))
                .Select(row => (JsonNode)new JsonObject { ["source_id"] = row.Text("source_id"), ["source_manga_id"] = row.Integer("source_manga_id") }).ToArray())),
            CaptureRebuildHints = () => new JsonObject { ["records"] = 1, ["path"] = "hints" },
            ScheduleHintReplay = _ => true,
            ScheduleContinuousDiscovery = () => { Interlocked.Increment(ref Discovery); return true; },
            RebuildSubscribedEntry = (entry, hints, _) =>
            {
                lock (Rebuilt) Rebuilt.Add(entry + ":" + string.Join("|", hints.OfType<JsonObject>().Select(hint => hint["source_id"] + ":" + hint["source_manga_id"])));
                return Fail ? throw new InvalidOperationException("no source record yet; 1 source request(s) were not answered") : Task.FromResult(1L);
            },
            ClearCovers = _ => { Covers?.Invoke(); return Task.FromResult(0); },
            AfterResetRebuild = _ => { Interlocked.Increment(ref Rechecks); return new JsonObject(); },
        }, Library, Jobs);

        public void WaitForRebuild() => Check.True(SpinWait.SpinUntil(() => ManualFixture.Count(Database, "SELECT COUNT(*) FROM settings WHERE key='" + CatalogueMaintenance.PendingSetting + "'") == 0,
            TimeSpan.FromSeconds(20)), "the rebuild job finished and closed the reset");

        public void Dispose()
        {
            Jobs.DisposeAsync().AsTask().GetAwaiter().GetResult();
            Library.DisposeAsync().AsTask().GetAwaiter().GetResult();
            _client.Dispose();
            _io.DisposeAsync().AsTask().GetAwaiter().GetResult();
            Database.Dispose();
            _temp.Dispose();
        }
    }

    /// <summary>Main Suwayomi with the AutoSourcarr source and one subscribed work (entry 41).</summary>
    private sealed class FakeMain : HttpMessageHandler
    {
        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            var body = request.Content is null ? "" : await request.Content.ReadAsStringAsync(cancellationToken).ConfigureAwait(false);
            var json = body.Contains("AutoSourcarrSources", StringComparison.Ordinal) ? """{"data":{"sources":{"nodes":[{"id":"777","name":"AutoSourcarr","displayName":"AutoSourcarr (EN)"}]}}}"""
                : body.Contains("AutoSourcarrLibrary", StringComparison.Ordinal) ? """{"data":{"mangas":{"nodes":[{"id":2,"sourceId":"777","url":"41/","title":"Work","inLibrary":true}],"pageInfo":{"hasNextPage":false,"endCursor":null}}}}"""
                : """{"errors":[{"message":"unexpected operation"}]}""";
            return new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(json, Encoding.UTF8, "application/json") };
        }
    }
}

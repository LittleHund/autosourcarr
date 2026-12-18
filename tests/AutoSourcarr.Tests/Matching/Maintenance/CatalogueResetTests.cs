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
                return Task.FromResult(1L);
            },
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

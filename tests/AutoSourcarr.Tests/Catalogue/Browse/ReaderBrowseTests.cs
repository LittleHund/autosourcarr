using System.Text.Json.Nodes;
using AutoSourcarr.Core.Catalogue.Browse;
using AutoSourcarr.Core.Catalogue.Chapters;
using AutoSourcarr.Core.Concurrency;
using AutoSourcarr.Core.Jobs;
using AutoSourcarr.Core.Persistence;
using AutoSourcarr.Core.Reader;
using AutoSourcarr.Tests.Catalogue.Chapters;

namespace AutoSourcarr.Tests.Catalogue.Browse;

/// <summary>READ-3: the reader gets stored data at once; old feeds and chapter lists only queue a background refresh.</summary>
public static class ReaderBrowseTests
{
    public static void Register(TestSuite suite)
    {
        suite.Add("reader browse: saved feeds serve at once, old ones queue a crawl, missing ones answer preparing", () => Feeds().GetAwaiter().GetResult());
        suite.Add("reader browse: opening a work serves stored chapters and refreshes old records in the background", () => Chapters().GetAwaiter().GetResult());
        suite.Add("reader browse: chapters refresh checks records concurrently and answers stored chapters at the overall limit (0.6.0)", () => Overall().GetAwaiter().GetResult());
        suite.Add("reader browse: chapters refresh keeps a local deferral apart from record failures (0.6.0)", () => Deferral().GetAwaiter().GetResult());
        suite.Add("reader pages: a failure inside the app is told apart from the source's answer (503, not 502)", () =>
        {
            Check.True(AutoSourcarr.Api.Endpoints.ReaderEndpoints.AppSide(new Microsoft.Data.Sqlite.SqliteException("database is locked", 5)));
            Check.True(AutoSourcarr.Api.Endpoints.ReaderEndpoints.AppSide(new IOException("disk")));
            Check.True(AutoSourcarr.Api.Endpoints.ReaderEndpoints.AppSide(new InvalidOperationException("state")));
            Check.True(!AutoSourcarr.Api.Endpoints.ReaderEndpoints.AppSide(new AutoSourcarr.Core.Sources.SuwayomiException("HTTP 404 from the site")));
            Check.True(!AutoSourcarr.Api.Endpoints.ReaderEndpoints.AppSide(new HttpRequestException("bad gateway", null, System.Net.HttpStatusCode.BadGateway)));
            Check.True(!AutoSourcarr.Api.Endpoints.ReaderEndpoints.AppSide(new InvalidDataException("unreadable page list")));
            // The engine link keeps its own 503 text.
            Check.True(!AutoSourcarr.Api.Endpoints.ReaderEndpoints.AppSide(new AutoSourcarr.Core.Sources.SourceEngineUnavailableException("starting")));
        });
    }

    private static async Task Feeds()
    {
        using var world = new ChapterWorld();
        world.Write(ChapterWorld.SourceA, ChapterWorld.MangaA, ChapterWorld.Chapter(1, 1, "Chapter 1"));
        world.Database.Write(DatabaseFile.Catalog, s => s.Execute("""
            INSERT INTO browse_cache(cache_key,mode,page,entry_ids_json,has_next_page,updated_at,last_accessed)
            VALUES('popular-1','POPULAR',1,'[1]',1,'2020-01-01T00:00:00+00:00','2020-01-01T00:00:00+00:00')
            """));
        var crawls = 0;
        await using var io = new BoundedWorkScheduler(2, 16);
        var browse = Browse(world, io, null, (_, _, _, _) => Task.FromResult(new JsonObject()), () => { crawls++; return true; });

        var popular = await browse.BrowseAsync(new ReaderBrowseRequest("POPULAR"), default);
        Check.Equal(1, popular["items"]!.AsArray().Count);
        Check.True(popular["refreshing"]!.GetValue<bool>() && popular["has_next_page"]!.GetValue<bool>());
        Check.Equal(1, crawls);
        // Filters apply to the saved page: no record of another source, and not enough sources.
        Check.Equal(0, (await browse.BrowseAsync(new ReaderBrowseRequest("POPULAR", SourceIds: ["9999"]), default))["items"]!.AsArray().Count);
        Check.Equal(0, (await browse.BrowseAsync(new ReaderBrowseRequest("POPULAR", MinimumMatches: 3), default))["items"]!.AsArray().Count);
        // No saved Latest page yet: "preparing", and the crawl is queued.
        await ThrowsAsync<ReaderBrowsePendingException>(() => browse.BrowseAsync(new ReaderBrowseRequest("LATEST"), default));
        Check.True(crawls >= 2);
        // 0.6.0: the crawl saves two pages. Page 2 is the last one, and a deeper page ends the list without a crawl.
        world.Database.Write(DatabaseFile.Catalog, s => s.Execute("""
            INSERT INTO browse_cache(cache_key,mode,page,entry_ids_json,has_next_page,updated_at,last_accessed)
            VALUES('popular-2','POPULAR',2,'[1]',1,'2020-01-01T00:00:00+00:00','2020-01-01T00:00:00+00:00')
            """));
        Check.True(!(await browse.BrowseAsync(new ReaderBrowseRequest("POPULAR", 2), default))["has_next_page"]!.GetValue<bool>(), "last crawled page");
        var depth = crawls;
        var deeper = await browse.BrowseAsync(new ReaderBrowseRequest("POPULAR", 3), default);
        Check.True(deeper["items"]!.AsArray().Count == 0 && !deeper["has_next_page"]!.GetValue<bool>(), "beyond crawl depth");
        Check.Equal(depth, crawls);
        var search = await browse.BrowseAsync(new ReaderBrowseRequest("SEARCH", Query: "solo"), default);
        Check.Equal(1, search["items"]!.AsArray().Count);
        Check.True(search["items"]![0]!["match_confidence"]!.GetValue<double>() > 0);
        // 0.6.3: a saved feed page is answered whole; a smaller requested size used to hide the rest of the page for good.
        world.Database.Write(DatabaseFile.Catalog, s =>
        {
            foreach (var id in new[] { 2, 3 })
            {
                s.Execute("INSERT INTO entries(id,preferred_title,created_at,updated_at) VALUES($id,$title,'now','now')", ("$id", id), ("$title", "Feed Work " + id));
                s.Execute("INSERT INTO source_matches(entry_id,source_id,source_manga_id,source_title,last_checked) VALUES($id,'1001',$manga,$title,'now')", ("$id", id), ("$manga", 600 + id), ("$title", "Feed Work " + id));
            }
            s.Execute("""
                INSERT INTO browse_cache(cache_key,mode,page,entry_ids_json,has_next_page,updated_at,last_accessed)
                VALUES('latest-1','LATEST',1,'[1,2,3]',0,'2020-01-01T00:00:00+00:00','2020-01-01T00:00:00+00:00')
                """);
            return 0;
        });
        var whole = await browse.BrowseAsync(new JsonObject { ["mode"] = "LATEST", ["page_size"] = 2 }, default);
        Check.Equal(3, whole["items"]!.AsArray().Count); Check.Equal(3, whole["page_size"]!.GetValue<int>());
        // 0.6.3: the work whose title is exactly the query is found although more than 200 other titles contain it.
        world.Database.Write(DatabaseFile.Catalog, s =>
        {
            void Add(long id, string title, bool matched)
            {
                s.Execute("INSERT INTO entries(id,preferred_title,created_at,updated_at) VALUES($id,$title,'now','now')", ("$id", id), ("$title", title));
                s.Execute("INSERT INTO titles(entry_id,title,normalized) VALUES($id,$title,$normalized)", ("$id", id), ("$title", title), ("$normalized", AutoSourcarr.Core.Matching.TextMatcher.NormalizeTitle(title)));
                if (matched) s.Execute("INSERT INTO source_matches(entry_id,source_id,source_manga_id,source_title,last_checked) VALUES($id,'1001',$manga,$title,'now')", ("$id", id), ("$manga", 7000 + id), ("$title", title));
            }
            for (var id = 100; id < 305; id++) Add(id, "Hero Tale Side Story " + id, false);
            Add(900, "Hero Tale", true);
            return 0;
        });
        var exact = await browse.BrowseAsync(new ReaderBrowseRequest("SEARCH", Query: "Hero Tale"), default);
        Check.Equal(1, exact["items"]!.AsArray().Count); Check.Equal(900L, exact["items"]![0]!["id"]!.GetValue<long>());
        var admin = await browse.BrowseAsync(new JsonObject { ["mode"] = "SEARCH", ["q"] = "story", ["page_size"] = 5 }, default);
        Check.Equal(5, admin["page_size"]!.GetValue<int>());
        // The reader source's private entry-id token resolves one known work locally (no source search, no crawl).
        var before = crawls;
        var token = await browse.BrowseAsync(new ReaderBrowseRequest("SEARCH", Query: "__autosourcarr_entry_id__:1"), default);
        Check.True(token["internal_entry_lookup"]!.GetValue<bool>() && token["exact_local_match"]!.GetValue<bool>(), "token lookup");
        Check.Equal(1, token["items"]!.AsArray().Count);
        Check.Equal(0, (await browse.BrowseAsync(new ReaderBrowseRequest("SEARCH", Query: "__autosourcarr_entry_id__:424242"), default))["items"]!.AsArray().Count);
        Check.Equal(before, crawls);
    }

    private static async Task Chapters()
    {
        using var world = new ChapterWorld();
        world.Write(ChapterWorld.SourceA, ChapterWorld.MangaA, ChapterWorld.Chapter(1, 1, "Chapter 1"));
        var fetched = new List<long>();
        var done = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        Task<JsonObject> Fetch(long manga, bool details, bool chapters, CancellationToken token)
        {
            lock (fetched) { fetched.Add(manga); if (fetched.Count == 2) done.TrySetResult(); }
            var id = manga == ChapterWorld.MangaA ? 1 : 11;
            return Task.FromResult(new JsonObject { ["chapters"] = new JsonArray(ChapterWorld.Chapter(id, 1, "Chapter 1"), ChapterWorld.Chapter(id + 1, 2, "Chapter 2")) });
        }
        await using var io = new BoundedWorkScheduler(2, 16);
        var tasks = new TaskRegistry();
        await using var jobs = new JobQueue(tasks);
        var browse = Browse(world, io, jobs, Fetch);

        // Source B was never checked: the stored entry answers at once and a refresh job fetches both records.
        var entry = await browse.EntryAsync(ChapterWorld.Entry, default);
        Check.Equal(ChapterWorld.Entry, entry["id"]!.GetValue<long>());
        await done.Task.WaitAsync(TimeSpan.FromSeconds(20));
        for (var wait = 0; wait < 200 && world.Scalar(DatabaseFile.Origins, "SELECT COUNT(*) FROM source_record_scans WHERE entry_id=1") < 2; wait++) await Task.Delay(50);
        Check.Equal(2L, world.Scalar(DatabaseFile.Origins, "SELECT COUNT(*) FROM source_record_scans WHERE entry_id=1"));
        for (var wait = 0; wait < 200 && world.Reader.ListChapters(ChapterWorld.Entry).Count < 2; wait++) await Task.Delay(50);
        Check.Equal(2, world.Reader.ListChapters(ChapterWorld.Entry).Count);

        // Fresh records do not queue another refresh.
        var refresh = new ChapterRefresh(world.Database, world.Gate, world.Writer, Fetch);
        Check.True(!refresh.ScheduleIfStale(jobs, ChapterWorld.Entry, TimeSpan.FromHours(6)));

        // Refresh fetches now and answers the entry with its chapters; an unknown work is 404.
        var refreshed = await browse.RefreshAsync(ChapterWorld.Entry, fetchDetails: false, fetchChapters: true, default);
        Check.Equal(2, refreshed["chapters"]!.AsArray().Count);
        await ThrowsAsync<KeyNotFoundException>(() => browse.RefreshAsync(424242, true, true, default));

        // A failed check is remembered on the record and leaves its chapters alone.
        var failing = new ChapterRefresh(world.Database, world.Gate, world.Writer, (_, _, _, _) => Task.FromException<JsonObject>(new InvalidDataException("source down")));
        await ThrowsAsync<InvalidDataException>(() => failing.RefreshRecordAsync(ChapterWorld.Entry, ChapterWorld.SourceB, ChapterWorld.MangaB));
        Check.Equal(1L, world.Scalar(DatabaseFile.Origins, "SELECT COUNT(*) FROM source_record_scans WHERE source_id=$s AND error='source down'", ("$s", ChapterWorld.SourceB)));
        Check.Equal(2, world.Reader.ListChapters(ChapterWorld.Entry).Count);
        await ThrowsAsync<KeyNotFoundException>(() => failing.RefreshRecordAsync(ChapterWorld.Entry, "unknown", 1));
    }

    private static async Task Overall()
    {
        using var world = new ChapterWorld();
        world.Write(ChapterWorld.SourceA, ChapterWorld.MangaA, ChapterWorld.Chapter(1, 1, "Chapter 1"));
        await using var io = new BoundedWorkScheduler(2, 16);
        // Both records are in flight at the same time: each fetch waits until the other one has started.
        var both = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously); var started = 0;
        async Task<JsonObject> Together(long manga, bool details, bool chapters, CancellationToken token)
        {
            if (Interlocked.Increment(ref started) == 2) both.TrySetResult();
            await both.Task.WaitAsync(TimeSpan.FromSeconds(20), token);
            var id = manga == ChapterWorld.MangaA ? 1 : 11;
            return new JsonObject { ["chapters"] = new JsonArray(ChapterWorld.Chapter(id, 1, "Chapter 1"), ChapterWorld.Chapter(id + 1, 2, "Chapter 2")) };
        }
        var concurrent = new ChapterRefresh(world.Database, world.Gate, world.Writer, Together, overallTimeout: () => TimeSpan.FromSeconds(30));
        var result = await concurrent.RefreshEntryAsync(ChapterWorld.Entry, null, default, limited: true);
        Check.Equal(2, result["records"]!.GetValue<int>()); Check.Equal(4L, result["chapters_found"]!.GetValue<long>());
        Check.Equal(0, result["failures"]!.AsArray().Count + result["deferred"]!.AsArray().Count);

        // One record never answers: at the overall limit the reader gets the stored chapters, the answered record is
        // stored, and the slow one is deferred: no failure, no stored error, not marked checked.
        world.Database.Write(DatabaseFile.Origins, s => s.Execute("DELETE FROM source_record_scans WHERE source_id=$s", ("$s", ChapterWorld.SourceB)));
        async Task<JsonObject> Slow(long manga, bool details, bool chapters, CancellationToken token)
        {
            if (manga == ChapterWorld.MangaB) await Task.Delay(Timeout.Infinite, token);
            return new JsonObject { ["chapters"] = new JsonArray(ChapterWorld.Chapter(1, 1, "Chapter 1"), ChapterWorld.Chapter(2, 2, "Chapter 2"), ChapterWorld.Chapter(3, 3, "Chapter 3")) };
        }
        var limited = new ChapterRefresh(world.Database, world.Gate, world.Writer, Slow, overallTimeout: () => TimeSpan.FromMilliseconds(300));
        var browse = new ReaderBrowse(world.Database, world.Gate, new Read(), world.Reader, limited, io);
        var clock = System.Diagnostics.Stopwatch.StartNew();
        var answer = await browse.RefreshAsync(ChapterWorld.Entry, fetchDetails: false, fetchChapters: true, default);
        Check.True(clock.Elapsed < TimeSpan.FromSeconds(15), "answered at the overall limit");
        Check.Equal(3, answer["chapters"]!.AsArray().Count);
        var direct = await limited.RefreshEntryAsync(ChapterWorld.Entry, null, default, limited: true);
        Check.Equal(0, direct["failures"]!.AsArray().Count); Check.Equal(1, direct["deferred"]!.AsArray().Count);
        Check.Equal(ChapterWorld.SourceB, direct["deferred"]![0]!["source_id"]!.GetValue<string>());
        Check.Equal(0L, world.Scalar(DatabaseFile.Origins, "SELECT COUNT(*) FROM source_record_scans WHERE source_id=$s", ("$s", ChapterWorld.SourceB)));
    }

    private static async Task Deferral()
    {
        using var world = new ChapterWorld();
        world.Write(ChapterWorld.SourceA, ChapterWorld.MangaA, ChapterWorld.Chapter(1, 1, "Chapter 1"));
        var reported = 0;
        Task<JsonObject> Fetch(long manga, bool details, bool chapters, CancellationToken token) => manga == ChapterWorld.MangaA
            ? Task.FromException<JsonObject>(new AutoSourcarr.Core.Sources.SourceWorkDeferredException("Source capacity or verification is busy; no upstream request started."))
            : Task.FromException<JsonObject>(new InvalidDataException("HTTP 404"));
        var refresh = new ChapterRefresh(world.Database, world.Gate, world.Writer, Fetch) { RecordFailed = (_, _, _) => Interlocked.Increment(ref reported) };
        var result = await refresh.RefreshEntryAsync(ChapterWorld.Entry);
        Check.Equal(1, result["deferred"]!.AsArray().Count); Check.Equal(ChapterWorld.SourceA, result["deferred"]![0]!["source_id"]!.GetValue<string>());
        Check.Equal(1, result["failures"]!.AsArray().Count); Check.Equal(ChapterWorld.SourceB, result["failures"]![0]!["source_id"]!.GetValue<string>());
        Check.Equal(1, reported);
        // The deferred record has no stored error and no new check; the real failure is remembered on its record.
        Check.Equal(0L, world.Scalar(DatabaseFile.Origins, "SELECT COUNT(*) FROM source_record_scans WHERE source_id=$s AND COALESCE(error,'')<>''", ("$s", ChapterWorld.SourceA)));
        Check.Equal(1L, world.Scalar(DatabaseFile.Origins, "SELECT COUNT(*) FROM source_record_scans WHERE source_id=$s AND error='HTTP 404'", ("$s", ChapterWorld.SourceB)));
        // A busy catalogue database is the app's own state (second review): deferred, never reported against the source.
        var busyReports = 0;
        var busy = new ChapterRefresh(world.Database, world.Gate, world.Writer, (_, _, _, _) => Task.FromException<JsonObject>(new Microsoft.Data.Sqlite.SqliteException("database is locked", 5)))
        { RecordFailed = (_, _, _) => Interlocked.Increment(ref busyReports) };
        var locked = await busy.RefreshEntryAsync(ChapterWorld.Entry);
        Check.Equal(0, (locked["failures"] as JsonArray)?.Count ?? 0); Check.True(locked["deferred"]!.AsArray().Count >= 1, locked.ToJsonString()); Check.Equal(0, busyReports);
        // An engine that cannot be reached (no HTTP status) is local too (finding 9).
        var offline = new ChapterRefresh(world.Database, world.Gate, world.Writer, (_, _, _, _) => Task.FromException<JsonObject>(new HttpRequestException("Connection refused")));
        await ThrowsAsync<HttpRequestException>(() => offline.RefreshRecordAsync(ChapterWorld.Entry, ChapterWorld.SourceA, ChapterWorld.MangaA));
        Check.Equal(0L, world.Scalar(DatabaseFile.Origins, "SELECT COUNT(*) FROM source_record_scans WHERE source_id=$s AND COALESCE(error,'')<>''", ("$s", ChapterWorld.SourceA)));
        Check.Equal(1, world.Reader.ListChapters(ChapterWorld.Entry).Count);
    }

    private static ReaderBrowse Browse(ChapterWorld world, BoundedWorkScheduler io, JobQueue? jobs, Func<long, bool, bool, CancellationToken, Task<JsonObject>> fetch, Func<bool>? crawl = null) =>
        new(world.Database, world.Gate, new Read(), world.Reader, new ChapterRefresh(world.Database, world.Gate, world.Writer, fetch), io,
            () => new ReaderFreshness(TimeSpan.FromMinutes(10), TimeSpan.FromHours(6), 50)) { Jobs = jobs, ScheduleFeedRefresh = crawl };

    private static async Task ThrowsAsync<T>(Func<Task> run) where T : Exception
    {
        try { await run(); }
        catch (T) { return; }
        throw new InvalidOperationException("Expected exception " + typeof(T).Name);
    }

    private sealed class Read : IReaderCatalogueRead
    {
        public Task<JsonObject> SourcesAsync(CancellationToken cancellationToken) => Task.FromResult(new JsonObject { ["items"] = new JsonArray() });
        public Task<JsonObject> EntryAsync(long entryId, CancellationToken cancellationToken) =>
            entryId == ChapterWorld.Entry ? Task.FromResult(new JsonObject { ["id"] = entryId }) : Task.FromException<JsonObject>(new KeyNotFoundException("Entry not found"));
    }
}

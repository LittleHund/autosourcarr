using System.Globalization;
using System.Text.Json.Nodes;
using AutoSourcarr.Core.Catalogue.Browse;
using AutoSourcarr.Core.Catalogue.Chapters;
using AutoSourcarr.Core.Catalogue.Serving;
using AutoSourcarr.Core.Concurrency;
using AutoSourcarr.Core.Library;
using AutoSourcarr.Core.Persistence;
using AutoSourcarr.Core.Reader;
using AutoSourcarr.Core.Settings;
using AutoSourcarr.Core.Sources;
using Microsoft.Data.Sqlite;

namespace AutoSourcarr.Tests.Catalogue.Chapters;

/// <summary>0.6.1: the chapter access state extensions report (open, unlocked, locked, scheduled) from the host's chapter JSON
/// to storage, serving, the reader API and failure kinds. Hard rules 1 and 3.</summary>
public static class ChapterAccessTests
{
    private const long Future = 4102444800000; // 2100-01-01T00:00:00Z

    public static void Register(TestSuite suite)
    {
        suite.Add("chapter access: a 0.6.0 origins database gets the two columns in place and its chapters are open (migration)", () =>
        {
            using var temp = new Sandbox();
            using (var first = new SqliteDatabase(new AutoSourcarrSettings { DataDir = temp.Path })) new SchemaMigrator(first).Initialize();
            // Back to the 0.6.0 file: the origins baseline only, with a chapter stored by 0.6.0.
            using (var connection = new SqliteConnection("Data Source=" + Path.Combine(temp.Path, "chapter-origins.sqlite") + ";Pooling=False"))
            {
                connection.Open(); using var command = connection.CreateCommand();
                command.CommandText = """
                    ALTER TABLE chapter_candidates DROP COLUMN content_access; ALTER TABLE chapter_candidates DROP COLUMN unlock_at;
                    DELETE FROM VersionInfo WHERE Version=2026122411;
                    INSERT INTO virtual_chapters(id,entry_id,chapter_key,chapter_number,display_name,created_at,updated_at) VALUES(1,1,'n:1',1,'Chapter 1','now','now');
                    INSERT INTO chapter_candidates(id,virtual_chapter_id,source_id,source_name,source_manga_id,source_chapter_id,name,first_seen,last_seen) VALUES(1,1,'1001','Alpha',501,7,'Chapter 1','then','then');
                    """;
                command.ExecuteNonQuery();
            }
            using var database = new SqliteDatabase(new AutoSourcarrSettings { DataDir = temp.Path });
            new SchemaMigrator(database).Initialize();
            var row = database.Read(DatabaseFile.Origins, session => session.Query("SELECT * FROM chapter_candidates WHERE id=1").Single());
            Check.Equal("open", row.Text("content_access")); Check.Equal(0L, row.Integer("unlock_at")); Check.Equal("then", row.Text("first_seen"));
            Check.Equal(2026122411L, Convert.ToInt64(database.Read(DatabaseFile.Origins, session => session.Scalar("SELECT MAX(Version) FROM VersionInfo")), CultureInfo.InvariantCulture));
            Check.Equal("ok", database.Read(DatabaseFile.Origins, session => session.Scalar("PRAGMA integrity_check") as string));
            new SchemaMigrator(database).Initialize(); // a second start changes nothing
        });

        suite.Add("chapter access: an absent field is open; the host's values and the unlock time are stored and follow a refresh", () =>
        {
            Check.Equal("open", NativeChapter.FromJson(ChapterWorld.Chapter(1, 1, "Chapter 1")).Access);
            Check.Equal("unlocked", NativeChapter.FromJson(Access(ChapterWorld.Chapter(1, 1, "Chapter 1"), "unlocked")).Access);
            Check.Equal("locked", NativeChapter.FromJson(Access(ChapterWorld.Chapter(1, 1, "Chapter 1"), "something new")).Access); // unknown counts as locked, as in Mihon
            var scheduled = NativeChapter.FromJson(Access(ChapterWorld.Chapter(1, 1, "Chapter 1"), "scheduled", Future));
            Check.Equal("scheduled", scheduled.Access); Check.Equal(Future, scheduled.UnlockAt);
            Check.Equal(0L, NativeChapter.FromJson(Access(ChapterWorld.Chapter(1, 1, "Chapter 1"), "locked", Future)).UnlockAt); // a time only belongs to "scheduled"
            Check.Equal(0L, NativeChapter.FromJson(Access(ChapterWorld.Chapter(1, 1, "Chapter 1"), "scheduled", null, "soon")).UnlockAt);

            using var world = new ChapterWorld();
            world.Write(ChapterWorld.SourceA, ChapterWorld.MangaA, ChapterWorld.Chapter(1, 1, "Chapter 1"), Access(ChapterWorld.Chapter(2, 2, "Chapter 2"), "locked"),
                Access(ChapterWorld.Chapter(3, 3, "Chapter 3"), "scheduled", Future));
            string Stored(long chapter) => world.Database.Read(DatabaseFile.Origins, session => session.Query("SELECT content_access,unlock_at FROM chapter_candidates WHERE source_chapter_id=$id", ("$id", chapter))
                .Select(row => row.Text("content_access") + "/" + row.Integer("unlock_at").ToString(CultureInfo.InvariantCulture)).Single());
            Check.Equal("open/0", Stored(1)); Check.Equal("locked/0", Stored(2)); Check.Equal("scheduled/" + Future.ToString(CultureInfo.InvariantCulture), Stored(3));
            var first = world.Scalar(DatabaseFile.Origins, "SELECT id FROM chapter_candidates WHERE source_chapter_id=2");
            // The next refresh: chapter 2 was unlocked, chapter 3 was released. Same rows (provenance untouched), new state.
            var result = world.Write(ChapterWorld.SourceA, ChapterWorld.MangaA, ChapterWorld.Chapter(1, 1, "Chapter 1"), Access(ChapterWorld.Chapter(2, 2, "Chapter 2"), "unlocked"), ChapterWorld.Chapter(3, 3, "Chapter 3"));
            Check.Equal("unlocked/0", Stored(2)); Check.Equal("open/0", Stored(3));
            Check.Equal(first, world.Scalar(DatabaseFile.Origins, "SELECT id FROM chapter_candidates WHERE source_chapter_id=2"));
            Check.Equal(3, result.TouchedChapters.Count);
        });

        suite.Add("chapter serving: a readable copy is served before a locked one whatever the priority; a chapter that exists only locked is listed and marked", () =>
        {
            using var world = new ChapterWorld();
            world.Write(ChapterWorld.SourceA, ChapterWorld.MangaA, ChapterWorld.Chapter(1, 1, "Chapter 1", 10));
            world.Write(ChapterWorld.SourceB, ChapterWorld.MangaB, ChapterWorld.Chapter(11, 1, "Chapter 1", 10));
            var preferred = ReaderValue.Text(world.Reader.ListChapters(ChapterWorld.Entry).Single(), "serving_source_id");
            var (preferredManga, other) = preferred == ChapterWorld.SourceA ? (ChapterWorld.MangaA, ChapterWorld.SourceB) : (ChapterWorld.MangaB, ChapterWorld.SourceA);
            var preferredChapter = preferred == ChapterWorld.SourceA ? 1 : 11;
            // The source that wins on priority now reports its copy as locked: the other source serves the chapter.
            world.Write(preferred, preferredManga, Access(ChapterWorld.Chapter(preferredChapter, 1, "Chapter 1", 10), "locked"));
            var chapter = world.Reader.ListChapters(ChapterWorld.Entry).Single();
            Check.Equal(other, ReaderValue.Text(chapter, "serving_source_id")); Check.Equal("open", ReaderValue.Text(chapter, "content_access"));
            Check.Equal(2L, ReaderValue.Integer(chapter, "candidate_count"));
            var detail = world.Reader.ChapterDetails(ReaderValue.Integer(chapter, "id"));
            Check.Equal(ReaderValue.Integer(chapter, "serving_candidate_id"), detail["would_serve_candidate_id"]!.GetValue<long>());
            Check.Equal("locked", ReaderValue.Text(detail["candidates"]![1]!.AsObject(), "content_access"));
            // "unlocked" is readable: the usual order is back.
            world.Write(preferred, preferredManga, Access(ChapterWorld.Chapter(preferredChapter, 1, "Chapter 1", 10), "unlocked"));
            Check.Equal(preferred, ReaderValue.Text(world.Reader.ListChapters(ChapterWorld.Entry).Single(), "serving_source_id"));
            // Only locked copies: still listed, marked, with the unlock time of a scheduled one.
            world.Write(ChapterWorld.SourceA, ChapterWorld.MangaA, Access(ChapterWorld.Chapter(1, 1, "Chapter 1", 10), "scheduled", Future));
            world.Write(ChapterWorld.SourceB, ChapterWorld.MangaB, Access(ChapterWorld.Chapter(11, 1, "Chapter 1", 10), "scheduled", Future));
            chapter = world.Reader.ListChapters(ChapterWorld.Entry).Single();
            Check.Equal("scheduled", ReaderValue.Text(chapter, "content_access")); Check.Equal(Future, ReaderValue.Integer(chapter, "unlock_at"));
            var library = new CatalogueLibrary(world.Database, world.Reader).Chapters(ChapterWorld.Entry).Single();
            Check.True(library.Locked, "the library sees the lock"); Check.Equal(Future, library.UnlockAt);
        });

        suite.Add("reader API: a locked or scheduled chapter has the lock before its name in the reader extension's chapter list only; nothing stored changes", () => Prefix().GetAwaiter().GetResult());
        suite.Add("reader serving: a locked chapter is not requested and answers as locked; a scheduled one is asked at its time and a failure stays locked (hard rule 3)", () => Pages().GetAwaiter().GetResult());

        suite.Add("source results: a locked chapter is its own failure kind and never pauses a source or asks for attention (0.6.1)", () =>
        {
            var error = new ChapterLockedException("Alpha Scans", Future, new InvalidOperationException("HTTP 403 Forbidden: captcha required"));
            Check.Equal("locked", SourceFailures.Kind(error)); Check.Equal("locked", SourceFailures.Kind(error.Message));
            Check.Equal("", SourceFailures.AssistanceReason(error)); Check.Equal(0, SourceFailures.ChapterRetryDelay(new ChapterLockedException("Alpha Scans")));
            Check.True(SourceResultTracker.IsLocal(error), "says nothing about the source");
            Check.True(error.Message.Contains("unlocks at 2100-01-01 00:00 UTC", StringComparison.Ordinal), error.Message);
            Check.True(SourceFailures.Summary(error, "Alpha Scans").Contains("not a source failure", StringComparison.Ordinal), SourceFailures.Summary(error, "Alpha Scans"));
            var tracker = new SourceResultTracker(() => new AutoSourcarrSettings { SourceFailureThreshold = 1, SourceCooldownSeconds = 120 });
            for (var attempt = 0; attempt < 5; attempt++) tracker.Record("1001", error);
            Check.True(!tracker.Paused("1001"), "never paused"); Check.Equal(0, tracker.Snapshot().Count);
            // The other kinds are unchanged.
            Check.Equal("access_denied", SourceFailures.Kind(new InvalidOperationException("HTTP 403 Forbidden")));
        });
    }

    private static JsonObject Access(JsonObject chapter, string access, long? unlockAt = null, string? unlockText = null)
    {
        chapter["contentAccess"] = access;
        if (unlockAt.HasValue) chapter["unlockAt"] = unlockAt.Value.ToString(CultureInfo.InvariantCulture); // the host sends epoch milliseconds as text
        if (unlockText is not null) chapter["unlockAt"] = unlockText;
        return chapter;
    }

    private static async Task Prefix()
    {
        using var world = new ChapterWorld();
        world.Write(ChapterWorld.SourceA, ChapterWorld.MangaA, ChapterWorld.Chapter(1, 1, "Chapter 1"), Access(ChapterWorld.Chapter(2, 2, "Chapter 2"), "locked"),
            Access(ChapterWorld.Chapter(3, 3, "Chapter 3"), "scheduled", Future), Access(ChapterWorld.Chapter(4, 4, "Chapter 4"), "unlocked"));
        await using var io = new BoundedWorkScheduler(2, 16);
        var refresh = new ChapterRefresh(world.Database, world.Gate, world.Writer, (_, _, _, _) => Task.FromException<JsonObject>(new InvalidOperationException("not asked")));
        var browse = new ReaderBrowse(world.Database, world.Gate, new Read(), world.Reader, refresh, io);
        var answer = await browse.RefreshAsync(ChapterWorld.Entry, fetchDetails: false, fetchChapters: false, default);
        var names = answer["chapters"]!.AsArray().OrderBy(row => row!["chapter_number"]!.GetValue<double>()).Select(row => row!["display_name"]!.GetValue<string>()).ToArray();
        Check.Equal("Chapter 1|\U0001F512 Chapter 2|\U0001F512 Chapter 3|Chapter 4", string.Join('|', names));
        Check.Equal(4, answer["chapters"]!.AsArray().Count); // locked chapters are listed
        Check.Equal("scheduled", answer["chapters"]!.AsArray().Single(row => row!["chapter_number"]!.GetValue<double>() == 3)!["content_access"]!.GetValue<string>());
        // The admin list and the stored rows carry the state, never the prefix.
        Check.True(world.Reader.ListChapters(ChapterWorld.Entry).All(row => !ReaderValue.Text(row, "display_name").StartsWith(ChapterAccess.NamePrefix, StringComparison.Ordinal)), "list without prefix");
        Check.Equal(0L, world.Scalar(DatabaseFile.Origins, "SELECT (SELECT COUNT(*) FROM chapter_candidates WHERE name LIKE '%\U0001F512%')+(SELECT COUNT(*) FROM virtual_chapters WHERE display_name LIKE '%\U0001F512%')"));
    }

    private static async Task Pages()
    {
        using var world = new ChapterWorld();
        world.Write(ChapterWorld.SourceA, ChapterWorld.MangaA, Access(ChapterWorld.Chapter(1, 1, "Chapter 1"), "locked"), Access(ChapterWorld.Chapter(2, 2, "Chapter 2"), "scheduled", Future),
            Access(ChapterWorld.Chapter(3, 3, "Chapter 3"), "scheduled", 1000), Access(ChapterWorld.Chapter(4, 4, "Chapter 4"), "locked"));
        world.Write(ChapterWorld.SourceB, ChapterWorld.MangaB, ChapterWorld.Chapter(14, 4, "Chapter 4"));
        long Id(double number) => ReaderValue.Integer(world.Reader.ListChapters(ChapterWorld.Entry).Single(row => ReaderValue.Number(row, "chapter_number") == number), "id");
        var source = new Source(); await using var io = new BoundedWorkScheduler(2, 16);
        await using var pages = new ReaderPageService(world.Reader, source, io, TimeSpan.FromHours(1));

        // Locked, and scheduled for later: the source is never asked (no back-off anywhere), the answer is "locked".
        foreach (var number in new[] { 1.0, 2.0 })
        {
            var locked = await Throws<ChapterLockedException>(() => pages.ResolvePagesAsync(Id(number)));
            Check.Equal("locked", SourceFailures.Kind(locked)); Check.True(locked.Message.StartsWith("Alpha Scans: ", StringComparison.Ordinal), locked.Message);
            Check.Equal(number == 2 ? Future : 0L, locked.UnlockAt);
        }
        Check.Equal(0, source.Fetches);
        // A cached page list of a locked copy is not served either, and its image is not requested.
        var candidate = world.Scalar(DatabaseFile.Origins, "SELECT id FROM chapter_candidates WHERE source_chapter_id=1");
        world.Database.Write(DatabaseFile.Origins, session => session.Execute("INSERT INTO candidate_pages(candidate_id,page_index,private_url,updated_at) VALUES($id,0,'https://images.invalid/1.png',$time)",
            ("$id", candidate), ("$time", DateTimeOffset.UtcNow.ToString("O", CultureInfo.InvariantCulture))));
        await Throws<ChapterLockedException>(() => pages.ResolvePagesAsync(Id(1)));
        await Throws<ChapterLockedException>(() => pages.OpenImageAsync(candidate, 0));
        Check.Equal(0, source.Fetches + source.Opens);
        // The quality sampler does not ask for a locked copy either.
        var sampler = new ReaderCandidatePages(world.Database, world.Gate, source, pages);
        await Throws<ChapterLockedException>(() => sampler.PageCountAsync(world.Scalar(DatabaseFile.Origins, "SELECT id FROM chapter_candidates WHERE source_chapter_id=2"), default));
        Check.Equal(0, source.Fetches);

        // Scheduled and its time has come: asked once; a refusal is still "locked" (with its cause), not a failed source,
        // and it sets no chapter back-off (the next request asks again).
        source.Fetch = () => throw new InvalidOperationException("HTTP 403 Forbidden");
        var late = await Throws<ChapterLockedException>(() => pages.ResolvePagesAsync(Id(3)));
        Check.Equal(1, source.Fetches); Check.True(late.InnerException is InvalidOperationException, "the cause is kept");
        await Throws<ChapterLockedException>(() => pages.ResolvePagesAsync(Id(3)));
        Check.Equal(2, source.Fetches);
        source.Fetch = () => ["https://images.invalid/a.png", "https://images.invalid/b.png"];
        Check.Equal(2, (await pages.ResolvePagesAsync(Id(3)))["pages"]!.AsArray().Count);

        // One copy locked, one readable: the readable copy serves the chapter and only it is asked.
        var before = source.Fetches;
        var served = await pages.ResolvePagesAsync(Id(4));
        Check.Equal(ChapterWorld.SourceB, ReaderValue.Text(served["candidate"]!.AsObject(), "source_id")); Check.Equal(before + 1, source.Fetches);
        // The readable copy fails for real: that error is the answer, not the other copy's lock.
        world.Database.Write(DatabaseFile.Origins, session => session.Execute("DELETE FROM candidate_pages"));
        source.Fetch = () => throw new InvalidOperationException("Source returned garbage");
        var real = await Throws<InvalidOperationException>(() => pages.ResolvePagesAsync(Id(4)));
        Check.True(real.Message.Contains("garbage", StringComparison.Ordinal), real.Message);
    }

    private static async Task<T> Throws<T>(Func<Task> run) where T : Exception
    {
        try { await run(); }
        catch (T error) { return error; }
        throw new InvalidOperationException("Expected " + typeof(T).Name);
    }

    private sealed class Read : IReaderCatalogueRead
    {
        public Task<JsonObject> SourcesAsync(CancellationToken cancellationToken) => Task.FromResult(new JsonObject { ["items"] = new JsonArray() });
        public Task<JsonObject> EntryAsync(long entryId, CancellationToken cancellationToken) => Task.FromResult(new JsonObject { ["id"] = entryId });
    }

    private sealed class Source : IReaderPageSource
    {
        public int Fetches, Opens; public Func<IReadOnlyList<string>> Fetch = () => ["https://images.invalid/a.png"];
        public Task CheckAttentionAsync(long chapterId, CancellationToken cancellationToken) => Task.CompletedTask;
        public Task<IReadOnlyList<string>> FetchPagesAsync(long chapterId, CancellationToken cancellationToken)
        { Interlocked.Increment(ref Fetches); try { return Task.FromResult(Fetch()); } catch (Exception error) { return Task.FromException<IReadOnlyList<string>>(error); } }
        public Task<int> ChapterIndexAsync(long mangaId, long chapterId, CancellationToken cancellationToken) => Task.FromResult(0);
        public Task<ReaderImageStream> OpenPageAsync(long mangaId, int chapterIndex, int pageIndex, CancellationToken cancellationToken) { Interlocked.Increment(ref Opens); return Task.FromException<ReaderImageStream>(new InvalidOperationException("not asked")); }
        public Task<ReaderImageStream> OpenBinaryAsync(string privateUrl, CancellationToken cancellationToken) { Interlocked.Increment(ref Opens); return Task.FromException<ReaderImageStream>(new InvalidOperationException("not asked")); }
    }
}

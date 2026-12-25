using System.Globalization;
using System.Net;
using System.Net.Http.Json;
using System.Text;
using System.Text.Json.Nodes;
using AutoSourcarr.Api;
using AutoSourcarr.Api.Endpoints;
using AutoSourcarr.Api.Security;
using AutoSourcarr.Core.Accounts;
using AutoSourcarr.Core.Guests;
using AutoSourcarr.Core.Guests.Reports;
using AutoSourcarr.Core.Notifications;
using AutoSourcarr.Core.Persistence;
using AutoSourcarr.Core.Settings;

namespace AutoSourcarr.Tests.Api;

/// <summary>
/// 0.6.2 (GST-5, GST-8 server part, GST-2): guest reports. The store tests use a database and a clock of their own;
/// the route tests run the whole app like the route matrix, with real guest devices, a guest account and a portal guest.
/// </summary>
public static partial class AccessControlTests
{
    private static void RegisterReports(TestSuite suite)
    {
        suite.Add("guest reports: three guests reporting one chapter are one item with three reporters, the same guest again is one reporter, and nothing in the catalogue changes", ReportsAreOneItem);
        suite.Add("guest reports: a note is plain text of at most 500 characters, the daily limit holds per identity over 24 hours (fake clock), repeats do not count, and 0 switches reports off", ReportLimits);
        suite.Add("guest reports: a guest's list has only their own reports, with their own note, and nothing of another reporter", ReportsMine);
        suite.Add("guest reports: finished items leave the open list for the archive, which is paged and bounded, and the same target can be reported anew", ReportArchive);
        suite.Add("guest reports: a report whose entry or chapter is gone is listed as gone without an error, and is attached again when a rebuilt catalogue has its source records on one entry", ReportTargetGone);
        suite.Add("guest reports: reports travel in a backup with the catalogue database, and a database reset's table lists leave them alone", ReportBackup);
        suite.Add("guest report routes: guests (two devices and a guest account) send reports and nobody else does; limits, the note and the target are checked; the write asks again whether the guest stands; admins are told once per item", () => ReportRoutes().GetAwaiter().GetResult());
        suite.Add("guest report routes: confirm calls the existing reject or split with the admin as actor and writes exactly one decision-log entry; dismiss changes nothing in the library; a handled or gone report is refused", () => ReportConfirm().GetAwaiter().GetResult());
        suite.Add("guest report routes: a guest of the sign-in portal reports under the portal's name; GUEST_REPORTS_PER_DAY is a setting with limits, and its value in force is the one the route applies", () => ReportSetting().GetAwaiter().GetResult());
    }

    // ---- seeding (the same rows for the store tests and the running app) ------------------------------------------------

    private static long ReportEntry(SqliteDatabase database, string title, params (string Source, long Manga)[] records) => database.Write(DatabaseFile.Catalog, catalog =>
    {
        catalog.Execute("INSERT INTO entries(preferred_title,created_at,updated_at) VALUES($title,'2026-01-01','2026-01-01')", ("$title", title));
        var id = Convert.ToInt64(catalog.Scalar("SELECT last_insert_rowid()"), CultureInfo.InvariantCulture);
        foreach (var (source, manga) in records) ReportRecord(catalog, id, source, manga, title);
        return id;
    });

    private static void ReportRecord(DatabaseSession catalog, long entry, string source, long manga, string title)
    {
        catalog.Execute("INSERT OR IGNORE INTO source_config(source_id,name,last_seen) VALUES($source,$name,'2026-01-01')", ("$source", source), ("$name", "Source " + source));
        catalog.Execute("INSERT INTO source_matches(entry_id,source_id,source_manga_id,source_manga_url,source_title,confidence,match_type,last_checked) VALUES($entry,$source,$manga,$url,$title,1,'auto','2026-01-01')",
            ("$entry", entry), ("$source", source), ("$manga", manga), ("$url", "/manga/" + manga.ToString(CultureInfo.InvariantCulture)), ("$title", title));
    }

    private static long ReportChapter(SqliteDatabase database, long entry, string key, string name, params (string Source, long Manga, long SourceChapter)[] candidates) => database.Write(DatabaseFile.Origins, origins =>
    {
        origins.Execute("INSERT INTO virtual_chapters(entry_id,chapter_key,chapter_number,display_name,created_at,updated_at) VALUES($entry,$key,1,$name,'2026-01-01','2026-01-01')", ("$entry", entry), ("$key", key), ("$name", name));
        var id = Convert.ToInt64(origins.Scalar("SELECT last_insert_rowid()"), CultureInfo.InvariantCulture);
        foreach (var (source, manga, chapter) in candidates)
            origins.Execute("INSERT INTO chapter_candidates(virtual_chapter_id,source_id,source_name,source_manga_id,source_chapter_id,name,first_seen,last_seen) VALUES($id,$source,$sourceName,$manga,$chapter,$name,'2026-01-01','2026-01-01')",
                ("$id", id), ("$source", source), ("$sourceName", "Source " + source), ("$manga", manga), ("$chapter", chapter), ("$name", name));
        return id;
    });

    private static long ReportScalar(SqliteDatabase database, DatabaseFile file, string sql) => Convert.ToInt64(database.Read(file, session => session.Scalar(sql)) ?? 0L, CultureInfo.InvariantCulture);

    /// <summary>Everything a report must never change by itself: the library's rows, the decisions and the chapter provenance, as text.</summary>
    private static string Library(SqliteDatabase database)
    {
        var text = new StringBuilder();
        void Dump(DatabaseFile file, params string[] tables)
        {
            foreach (var table in tables)
                database.Read(file, session =>
                {
                    text.Append(table).Append('\n');
                    foreach (var row in session.Query("SELECT * FROM \"" + table + "\" ORDER BY 1,2"))
                        text.Append(string.Join('\u001f', row.Values.Select(value => Convert.ToString(value, CultureInfo.InvariantCulture)))).Append('\n');
                    return 0;
                });
        }
        Dump(DatabaseFile.Catalog, "entries", "source_matches", "source_variants", "entry_aliases", "manual_match_groups", "manual_match_bindings", "manual_separate_records", "duplicate_reviews",
            "import_runs", "import_items", "library_tracking", "decision_log", "pending_entry_splits");
        Dump(DatabaseFile.Origins, "virtual_chapters", "chapter_candidates", "chapter_candidate_rejections", "served_origin", "origin_history");
        return text.ToString();
    }

    private sealed class ReportRig : IDisposable
    {
        private readonly Sandbox _temp = new();
        public long Now = 1_800_000_000;
        public int Limit = 20;
        public SqliteDatabase Database { get; }
        public GuestReports Store { get; }
        public long Entry { get; }
        public long Chapter { get; }
        public ReportRig()
        {
            Database = new(new AutoSourcarrSettings { DataDir = _temp.Path });
            new SchemaMigrator(Database).Initialize();
            Store = new(Database, () => Limit, () => DateTimeOffset.FromUnixTimeSeconds(Now));
            Entry = ReportEntry(Database, "Solo Story", ("1001", 501), ("1002", 502));
            Chapter = ReportChapter(Database, Entry, "ch-1", "Chapter 1", ("1001", 501, 9001), ("1002", 502, 9002));
        }
        public GuestReportReceipt Send(string who, long entry, long chapter, string? note = null) =>
            Store.Commit(Store.Prepare(entry, chapter), new GuestReporter("guest:" + who, who), note, CancellationToken.None);
        public void Dispose() { Database.Dispose(); _temp.Dispose(); }
    }

    private static JsonArray Items(JsonObject list) => list["items"]!.AsArray();

    // ---- the store ------------------------------------------------------------------------------------------------------

    private static void ReportsAreOneItem()
    {
        using var rig = new ReportRig();
        // Entry 777 was merged into the rig's entry some time ago.
        rig.Database.Write(DatabaseFile.Catalog, catalog => catalog.Execute("INSERT INTO entry_aliases(old_entry_id,canonical_entry_id,merged_at) VALUES(777,$entry,'2026-01-01')", ("$entry", rig.Entry)));
        var before = Library(rig.Database);
        var first = rig.Send("sam", 0, rig.Chapter, "pages are from another series");
        var second = rig.Send("kim", rig.Entry, rig.Chapter);
        var third = rig.Send("lee", 0, rig.Chapter, "same here");
        Check.True(first is { Created: true, Added: true, Kind: GuestReports.KindChapter } && second is { Created: false, Added: true } && third is { Created: false, Added: true }, "one new item, then two more reporters");
        Check.True(first.Id == second.Id && second.Id == third.Id && first.EntryId == rig.Entry && first.ChapterLabel == "Chapter 1" && first.EntryTitle == "Solo Story", "the same item");
        // The same guest again: still one reporter; a new note replaces theirs.
        var again = rig.Send("sam", 0, rig.Chapter, "and the wrong language");
        Check.True(again is { Created: false, Added: false } && again.Id == first.Id, "a repeat is the same reporter of the same item");
        var list = rig.Store.List(archived: false, 50, "");
        Check.Equal(1, Items(list).Count);
        var item = Items(list)[0]!.AsObject();
        Check.True(item["reporters"]!.GetValue<long>() == 3 && item["kind"]!.GetValue<string>() == "chapter" && item["status"]!.GetValue<string>() == "pending" && item["target"]!.GetValue<string>() == "ok", item.ToJsonString());
        Check.True(item["entry"]!["id"]!.GetValue<long>() == rig.Entry && item["entry"]!["title"]!.GetValue<string>() == "Solo Story" && item["chapter"]!["id"]!.GetValue<long>() == rig.Chapter
            && item["chapter"]!["label"]!.GetValue<string>() == "Chapter 1", "the entry and the marked chapter are shown: " + item.ToJsonString());
        Check.Equal("sam,kim,lee", string.Join(',', item["reporter_names"]!.AsArray().Select(name => name!.GetValue<string>())));
        var detail = rig.Store.Get(first.Id)!;
        Check.Equal("guest:sam|and the wrong language,guest:kim|,guest:lee|same here", string.Join(',', detail["reports"]!.AsArray().Select(report => report!["identity"]!.GetValue<string>() + "|" + report["note"]!.GetValue<string>())));
        Check.True(detail["candidates"]!.AsArray().Count == 2 && detail["records"]!.AsArray().Count == 2 && detail["candidates"]![0]!["rejected"]!.GetValue<bool>() == false, "what a confirmation can name: " + detail.ToJsonString());
        // A report of the whole entry is another item; reporting it through an id that was merged away is the same item.
        var whole = rig.Send("sam", rig.Entry, 0);
        Check.True(whole is { Created: true, Kind: GuestReports.KindEntry } && whole.Id != first.Id, "an entry report is its own item");
        Check.True(rig.Send("kim", 777, 0) is { Created: false, Added: true } merged && merged.Id == whole.Id, "a merged-away id is the entry it became");
        Check.True(rig.Store.List(false, 50, "")["open"]!.GetValue<long>() == 2 && rig.Store.Get(whole.Id)!["candidates"] is null, "two open items");
        // A report is a row of its own: no entry, record, decision, rejection or served choice changed (hard rule 1).
        Check.Equal(before, Library(rig.Database));
        // What does not exist is refused, with one answer for "no such chapter" and "a chapter of another entry".
        var other = ReportEntry(rig.Database, "Other Story", ("1001", 601));
        Check.Equal(404, Check.Throws<GuestReportException>(() => rig.Store.Prepare(424242, 0)).Status);
        Check.Equal(404, Check.Throws<GuestReportException>(() => rig.Store.Prepare(0, 424242)).Status);
        Check.Equal("Chapter not found", Check.Throws<GuestReportException>(() => rig.Store.Prepare(other, rig.Chapter)).Message);
        Check.Equal(400, Check.Throws<GuestReportException>(() => rig.Store.Prepare(0, 0)).Status);
    }

    private static void ReportLimits()
    {
        using var rig = new ReportRig();
        // Plain text: control characters and the characters that reorder text on screen are dropped, line ends kept in a note.
        Check.Equal("ab\ncd e", GuestReports.Plain(" a\u0000b\r\nc\u202Ed\te\u0007 ", lines: true));
        Check.Equal("ab cd", GuestReports.Plain("ab\ncd", lines: false));
        // Markup is not interpreted, escaped or removed: it is stored and answered as the text it is.
        const string markup = "<img src=x onerror=alert(1)> & \"quotes\" 'single'";
        var sent = rig.Send("sam", 0, rig.Chapter, markup);
        Check.Equal(markup, rig.Store.Get(sent.Id)!["reports"]![0]!["note"]!.GetValue<string>());
        Check.Equal(markup, Items(rig.Store.Mine("guest:sam", false, 50, ""))[0]!["note"]!.GetValue<string>());
        // The store never keeps more than the limit, whatever a caller passes (the route refuses a longer note with 400).
        var longNote = rig.Send("kim", 0, rig.Chapter, new string('x', 499) + "\uD83D\uDE00" + new string('y', 600));
        var kept = rig.Store.Get(longNote.Id)!["reports"]![1]!["note"]!.GetValue<string>();
        Check.True(kept.Length == 499 && !char.IsSurrogate(kept[^1]), "cut to the limit without half a character: " + kept.Length);
        rig.Store.Commit(rig.Store.Prepare(0, rig.Chapter), new("guest:long", new string('n', 300) + "\u0000"), null, CancellationToken.None);
        Check.True(rig.Store.Get(sent.Id)!["reports"]![2]!["name"]!.GetValue<string>() == new string('n', 64), "a name is cut too");

        // The daily limit: new reports of one identity in 24 hours, counted in the database.
        rig.Limit = 3;
        var entries = Enumerable.Range(0, 6).Select(index => ReportEntry(rig.Database, "Title " + index, ("2001", 700 + index))).ToArray();
        rig.Now += 100;
        Check.True(rig.Send("pat", entries[0], 0).Created && rig.Send("pat", entries[1], 0).Created, "two new reports");
        rig.Now += 3600;
        Check.True(rig.Send("pat", entries[2], 0).Created, "the third");
        var over = Check.Throws<GuestReportException>(() => rig.Send("pat", entries[3], 0));
        Check.True(over.Status == 429 && over.RetryAfter is { } retry && Math.Abs(retry.TotalSeconds - (86400 - 3600)) < 2, "the fourth in 24 hours is refused until the oldest is a day old: " + over.RetryAfter);
        Check.Equal(0L, ReportScalar(rig.Database, DatabaseFile.Catalog, "SELECT COUNT(*) FROM guest_reports WHERE entry_id=" + entries[3].ToString(CultureInfo.InvariantCulture)));
        Check.Equal(429, Check.Throws<GuestReportException>(() => rig.Send("pat", 0, rig.Chapter)).Status); // joining somebody's item counts as well
        Check.True(rig.Send("pat", entries[0], 0, "more") is { Added: false }, "repeating an own report is not a new report and stays allowed");
        Check.True(rig.Send("ria", entries[3], 0).Created, "another identity has its own count");
        Check.Equal((3, 3), rig.Store.Usage("guest:pat"));
        // A new store over the same database (a restart) still knows the count.
        Check.Equal(429, Check.Throws<GuestReportException>(() => new GuestReports(rig.Database, () => 3, () => DateTimeOffset.FromUnixTimeSeconds(rig.Now)).Commit(rig.Store.Prepare(entries[4], 0), new("guest:pat", "pat"), null, CancellationToken.None)).Status);
        rig.Now += 86400 - 3600 + 1; // the first two are older than a day now
        Check.True(rig.Send("pat", entries[4], 0).Created && rig.Send("pat", entries[5], 0).Created, "allowed again as the old ones leave the 24 hours");
        Check.Equal(429, Check.Throws<GuestReportException>(() => rig.Send("pat", entries[3], 0)).Status);
        // 0 switches reports off; the setting's limits.
        rig.Limit = 0;
        Check.Equal(409, Check.Throws<GuestReportException>(() => rig.Send("ria", entries[5], 0)).Status);
        Check.True(GuestReports.DailyLimitProblem("GUEST_REPORTS_PER_DAY", 501) is not null && GuestReports.DailyLimitProblem("GUEST_REPORTS_PER_DAY", -1) is not null
            && GuestReports.DailyLimitProblem("GUEST_REPORTS_PER_DAY", 0) is null && GuestReports.DailyLimitProblem("GUEST_REPORTS_PER_DAY", 500) is null && GuestReports.DailyLimitProblem("OTHER", 9999) is null, "0 to 500");
        Check.True(GuestReports.DailyLimitOf(new Dictionary<string, string?> { ["GUEST_REPORTS_PER_DAY"] = "7" }) == 7 && GuestReports.DailyLimitOf(new Dictionary<string, string?> { ["GUEST_REPORTS_PER_DAY"] = "9999" }) == 20
            && GuestReports.DailyLimitOf(new Dictionary<string, string?>(), 4) == 4, "the value in force");
        // An identity that is no identity is refused; the burst limit is the guest limiter with 5 a minute.
        Check.Equal(403, Check.Throws<GuestReportException>(() => rig.Store.Commit(rig.Store.Prepare(rig.Entry, 0), new("", "x"), null, CancellationToken.None)).Status);
        Check.True(new ReportsV1Services { Store = rig.Store }.Burst is { Limit: GuestReports.BurstPerMinute } burst && burst.Window == TimeSpan.FromMinutes(1), "5 tries a minute");
    }

    private static readonly string[] MineKeys = ["chapter", "entry", "finished", "id", "kind", "note", "outcome", "reply", "sent", "status", "type"];

    private static void ReportsMine()
    {
        using var rig = new ReportRig();
        var shared = rig.Send("sam", 0, rig.Chapter, "private words of sam");
        rig.Send("kim", 0, rig.Chapter, "private words of kim");
        var entries = Enumerable.Range(0, 5).Select(index => ReportEntry(rig.Database, "Title " + index, ("2001", 700 + index))).ToArray();
        foreach (var entry in entries) { rig.Now += 10; rig.Send("sam", entry, 0, "note " + entry.ToString(CultureInfo.InvariantCulture)); }
        rig.Send("kim", entries[0], 0);

        var mine = rig.Store.Mine("guest:kim", archived: false, 50, "");
        Check.Equal(2, Items(mine).Count);
        var text = mine.ToJsonString();
        Check.True(!text.Contains("sam", StringComparison.OrdinalIgnoreCase) && text.Contains("private words of kim", StringComparison.Ordinal) && !text.Contains("reporters", StringComparison.Ordinal), "only the own note, no other reporter: " + text);
        foreach (var item in Items(mine)) Check.Equal(string.Join(',', MineKeys), string.Join(',', item!.AsObject().Select(pair => pair.Key).Order(StringComparer.Ordinal)));
        var own = Items(mine).Single(item => item!["id"]!.GetValue<long>() == shared.Id)!;
        Check.True(own["type"]!.GetValue<string>() == "report" && own["status"]!.GetValue<string>() == "pending" && own["entry"]!["title"]!.GetValue<string>() == "Solo Story"
            && own["chapter"]!["label"]!.GetValue<string>() == "Chapter 1" && own["finished"] is null && own["outcome"] is null, own.ToJsonString());
        Check.Equal(0, Items(rig.Store.Mine("guest:nobody", false, 50, "")).Count);
        Check.Equal(0, Items(rig.Store.Mine("guest:kim", archived: true, 50, "")).Count);
        // Pages: newest first, continued with the cursor, bounded.
        var page = rig.Store.Mine("guest:sam", false, 4, "");
        Check.True(Items(page).Count == 4 && page["has_more"]!.GetValue<bool>() && Items(page)[0]!["entry"]!["title"]!.GetValue<string>() == "Title 4", page.ToJsonString());
        var next = rig.Store.Mine("guest:sam", false, 4, page["next_cursor"]!.GetValue<string>());
        Check.True(Items(next).Count == 2 && !next["has_more"]!.GetValue<bool>() && next["next_cursor"] is null && Items(next)[1]!["id"]!.GetValue<long>() == shared.Id, next.ToJsonString());
        Check.Equal(GuestReports.MaxPage, 100);
        Check.Equal(6, Items(rig.Store.Mine("guest:sam", false, 5000, "")).Count); // a limit above the bound is the bound
        Check.Throws<ArgumentException>(() => rig.Store.Mine("guest:sam", false, 4, "abc"));
        Check.Throws<ArgumentException>(() => rig.Store.List(false, 4, "-1"));
        // The same through the seam "My requests and reports" reads.
        IGuestOwnItems source = rig.Store;
        Check.True(source.Name == "reports" && Items(source.Mine("guest:kim", false, 50, "")).Count == 2, "the reports half of the combined list");
    }

    private static void ReportArchive()
    {
        using var rig = new ReportRig();
        var entries = Enumerable.Range(0, 5).Select(index => ReportEntry(rig.Database, "Title " + index, ("2001", 700 + index))).ToArray();
        var ids = entries.Select(entry => { rig.Now += 10; return rig.Send("sam", entry, 0).Id; }).ToArray();
        rig.Send("kim", entries[0], 0);
        var before = Library(rig.Database);
        rig.Now += 100;
        Check.True(rig.Store.Finish(ids[0], GuestReports.Declined, GuestReports.NotAProblem, "olga", "this is the right chapter\u0000"), "declined");
        Check.True(rig.Store.Finish(ids[1], GuestReports.Fixed, GuestReports.AlreadyFixed, "olga", null) && rig.Store.Finish(ids[2], GuestReports.Fixed, GuestReports.EntrySplit, "olga", ""), "fixed");
        Check.True(!rig.Store.Finish(ids[0], GuestReports.Fixed, GuestReports.AlreadyFixed, "ivan", "x") && !rig.Store.Finish(424242, GuestReports.Declined, GuestReports.NotAProblem, "ivan", null), "a finished item is not finished again");
        Check.Throws<ArgumentOutOfRangeException>(() => rig.Store.Finish(ids[3], "pending", "", "olga", null));
        Check.Equal(before, Library(rig.Database)); // finishing a report writes the report only

        var open = rig.Store.List(false, 50, "");
        Check.True(Items(open).Count == 2 && open["open"]!.GetValue<long>() == 2 && open["archived"]!.GetValue<long>() == 3, open.ToJsonString());
        Check.Throws<ArgumentException>(() => rig.Store.List(true, 2, "5"));
        // Finished last comes first, whatever the order they were reported in.
        rig.Now += 100;
        Check.True(rig.Store.Finish(rig.Send("kim", entries[1], 0).Id, GuestReports.Declined, GuestReports.NotAProblem, "ivan", null), "one more, finished later");
        var archive = rig.Store.List(true, 2, "");
        Check.True(Items(archive).Count == 2 && archive["has_more"]!.GetValue<bool>() && Items(archive)[0]!["finished"]!["by"]!.GetValue<string>() == "ivan" && Items(archive)[1]!["id"]!.GetValue<long>() == ids[2]
            && Items(archive)[0]!["target"]!.GetValue<string>() == "archived", archive.ToJsonString());
        archive = rig.Store.List(true, 2, archive["next_cursor"]!.GetValue<string>());
        Check.True(Items(archive).Count == 2 && !archive["has_more"]!.GetValue<bool>() && archive["next_cursor"] is null && Items(archive)[0]!["id"]!.GetValue<long>() == ids[1] && Items(archive)[1]!["id"]!.GetValue<long>() == ids[0], archive.ToJsonString());
        var declinedItem = Items(archive)[1]!;
        var declined = declinedItem["finished"]!;
        Check.True(declined["by"]!.GetValue<string>() == "olga" && declined["outcome"]!.GetValue<string>() == "declined" && declined["reply"]!.GetValue<string>() == "this is the right chapter"
            && declined["at"]!.GetValue<long>() == rig.Now - 100 && declinedItem["status"]!.GetValue<string>() == "declined" && declinedItem["reporters"]!.GetValue<long>() == 2, declinedItem.ToJsonString());
        // The guest: gone from "open", in "archive" with the live status and the reply, without the admin's name.
        Check.Equal(2, Items(rig.Store.Mine("guest:sam", false, 50, "")).Count);
        var finished = rig.Store.Mine("guest:sam", true, 50, "");
        Check.Equal("fixed:entry-split,fixed:already-fixed,declined:declined", string.Join(',', Items(finished).Select(item => item!["status"]!.GetValue<string>() + ":" + item["outcome"]!.GetValue<string>())));
        Check.True(!finished.ToJsonString().Contains("olga", StringComparison.Ordinal) && Items(finished)[2]!["reply"]!.GetValue<string>() == "this is the right chapter" && Items(finished)[2]!["finished"]!.GetValue<long>() == rig.Now - 100, finished.ToJsonString());
        // The same target can be reported anew; the admin sees it was declined before.
        var anew = rig.Send("kim", entries[0], 0);
        Check.True(anew.Created && anew.Id != ids[0] && Items(rig.Store.List(false, 50, "")).Single(item => item!["id"]!.GetValue<long>() == anew.Id)!["declined_before"]!.GetValue<long>() == 1, "a new item after the old one was finished");

        // Bounded: the newest ArchiveItems finished items stay, and none older than ArchiveDays.
        rig.Database.Write(DatabaseFile.Catalog, catalog =>
        {
            for (var index = 0; index < GuestReports.ArchiveItems + 10; index++)
            {
                catalog.Execute("INSERT INTO guest_reports(kind,entry_id,chapter_id,status,created_at,updated_at,resolved_at,resolution) VALUES('entry',$entry,0,'fixed',1,1,$at,'already-fixed')", ("$entry", 100000 + index), ("$at", rig.Now + index));
                catalog.Execute("INSERT INTO guest_report_reporters(report_id,reporter_key,reporter_name,created_at) VALUES(last_insert_rowid(),'guest:old','old',1)");
            }
            return 0;
        });
        rig.Now += GuestReports.ArchiveItems + 100;
        Check.True(rig.Store.Finish(ids[3], GuestReports.Declined, GuestReports.NotAProblem, "olga", null), "finishing cuts the archive");
        Check.Equal((long)GuestReports.ArchiveItems, ReportScalar(rig.Database, DatabaseFile.Catalog, "SELECT COUNT(*) FROM guest_reports WHERE status<>'pending'"));
        Check.Equal(0L, ReportScalar(rig.Database, DatabaseFile.Catalog, "SELECT COUNT(*) FROM guest_report_reporters WHERE report_id NOT IN (SELECT id FROM guest_reports)"));
        Check.True(rig.Store.List(true, 50, "")["archived"]!.GetValue<long>() == GuestReports.ArchiveItems && Items(rig.Store.List(true, 50, ""))[0]!["id"]!.GetValue<long>() == ids[3]
            && ReportScalar(rig.Database, DatabaseFile.Catalog, "SELECT COUNT(*) FROM guest_reports WHERE id=" + ids[0].ToString(CultureInfo.InvariantCulture)) == 0, "the newest stay, the oldest went");
        Check.Equal(2L, ReportScalar(rig.Database, DatabaseFile.Catalog, "SELECT COUNT(*) FROM guest_reports WHERE status='pending'")); // open items are never cut
        rig.Now += (GuestReports.ArchiveDays + 1) * 86400L;
        Check.True(rig.Store.Finish(ids[4], GuestReports.Declined, GuestReports.NotAProblem, "olga", null), "and age cuts it");
        Check.Equal(1L, ReportScalar(rig.Database, DatabaseFile.Catalog, "SELECT COUNT(*) FROM guest_reports WHERE status<>'pending'"));
        // At most MaxOpenItems wait at a time.
        rig.Database.Write(DatabaseFile.Catalog, catalog =>
        {
            for (var index = 0; index < GuestReports.MaxOpenItems; index++)
                catalog.Execute("INSERT INTO guest_reports(kind,entry_id,chapter_id,status,open_key,created_at,updated_at) VALUES('entry',$entry,0,'pending',$key,1,1)", ("$entry", 200000 + index), ("$key", "entry:" + (200000 + index) + ":0"));
            return 0;
        });
        Check.Equal(503, Check.Throws<GuestReportException>(() => rig.Send("ria", entries[1], 0)).Status);
    }

    private static void ReportTargetGone()
    {
        using var rig = new ReportRig();
        var chapterReport = rig.Send("sam", 0, rig.Chapter, "wrong pages").Id;
        var entryReport = rig.Send("sam", rig.Entry, 0).Id;
        string Target(long id) => Items(rig.Store.List(false, 50, "")).Single(item => item!["id"]!.GetValue<long>() == id)!["target"]!.GetValue<string>();

        // The chapter is no longer listed: the chapter report says so, the entry report is untouched, nothing throws.
        rig.Database.Write(DatabaseFile.Origins, origins => origins.Execute("DELETE FROM virtual_chapters WHERE id=$id", ("$id", rig.Chapter)));
        Check.True(Target(chapterReport) == "gone" && Target(entryReport) == "ok", "a chapter that is gone");
        Check.True(rig.Store.Target(chapterReport) is { Attached: false, Status: "pending", Reporters: 1 } && rig.Store.Get(chapterReport) is { } gone && gone["candidates"] is null && gone["records"] is null
            && gone["chapter"]!["label"]!.GetValue<string>() == "Chapter 1", "shown with what it was");
        Check.True(rig.Store.CandidateProblem(rig.Store.Target(entryReport)!, 424242) is not null, "a candidate that does not exist is no fix");
        // The same chapter comes back under a new id (a refresh rebuilt it): found again by its key.
        var again = ReportChapter(rig.Database, rig.Entry, "ch-1", "Chapter 1", ("1001", 501, 9001));
        Check.True(Target(chapterReport) == "ok" && rig.Store.Target(chapterReport) is { Attached: true } moved && moved.ChapterId == again, "attached to the chapter with the same key");
        Check.Equal(again, ReportScalar(rig.Database, DatabaseFile.Catalog, "SELECT chapter_id FROM guest_reports WHERE id=" + chapterReport.ToString(CultureInfo.InvariantCulture)));

        // A reset rebuilt the catalogue: the entry is gone, its source records are on a new entry with a new id.
        rig.Database.Write(DatabaseFile.Catalog, catalog => catalog.Execute("DELETE FROM source_matches WHERE entry_id=$id; DELETE FROM entries WHERE id=$id", ("$id", rig.Entry)));
        rig.Database.Write(DatabaseFile.Origins, origins => origins.Execute("DELETE FROM virtual_chapters"));
        Check.True(Target(chapterReport) == "gone" && Target(entryReport) == "gone", "nothing to attach to yet");
        Check.True(rig.Store.Get(entryReport)!["entry"]!["title"]!.GetValue<string>() == "Solo Story" && Items(rig.Store.Mine("guest:sam", false, 50, "")).Count == 2, "still listed for the admin and the guest");
        Check.Equal(2L, ReportScalar(rig.Database, DatabaseFile.Catalog, "SELECT COUNT(*) FROM guest_reports WHERE status='pending' AND entry_id=" + rig.Entry.ToString(CultureInfo.InvariantCulture))); // left exactly as they were
        var rebuilt = ReportEntry(rig.Database, "Solo Story", ("1001", 501), ("1002", 502));
        var rebuiltChapter = ReportChapter(rig.Database, rebuilt, "ch-1", "Chapter 1", ("1002", 502, 9002));
        // Somebody reports the rebuilt entry before an admin looks: the old item and the new one become one.
        var fresh = rig.Send("kim", rebuilt, 0).Id;
        var list = rig.Store.List(false, 50, "");
        Check.True(Items(list).Count == 2 && Items(list).All(item => item!["target"]!.GetValue<string>() == "ok" && item["entry"]!["id"]!.GetValue<long>() == rebuilt), list.ToJsonString());
        Check.True(Items(list).Single(item => item!["kind"]!.GetValue<string>() == "entry") is { } joined && joined["id"]!.GetValue<long>() == fresh && joined["reporters"]!.GetValue<long>() == 2, "the two reports of the entry are one item with both reporters");
        Check.True(rig.Store.Get(entryReport) is null && rig.Store.Target(entryReport) is null && Items(rig.Store.Mine("guest:sam", false, 50, "")).Count == 2, "sam still has both reports");
        Check.True(rig.Store.Target(chapterReport) is { Attached: true } found && found.EntryId == rebuilt && found.ChapterId == rebuiltChapter, "the chapter report follows to the rebuilt chapter");

        // Not clear which entry it is now (the records ended on two entries): it stays as it is and says "gone".
        var split = ReportEntry(rig.Database, "Split Story", ("3001", 801), ("3002", 802));
        var splitReport = rig.Send("sam", split, 0).Id;
        rig.Database.Write(DatabaseFile.Catalog, catalog =>
        {
            catalog.Execute("DELETE FROM source_matches WHERE entry_id=$id; DELETE FROM entries WHERE id=$id", ("$id", split));
            return 0;
        });
        ReportEntry(rig.Database, "Split Story A", ("3001", 801)); ReportEntry(rig.Database, "Split Story B", ("3002", 802));
        Check.True(Target(splitReport) == "gone" && rig.Store.Target(splitReport) is { Attached: false } unclear && unclear.EntryId == split, "two candidates: an admin has to look");
        // A gone report is dismissed like any other.
        Check.True(rig.Store.Finish(splitReport, GuestReports.Declined, GuestReports.NotAProblem, "olga", "the entry was rebuilt"), "dismissed");
    }

    private static void ReportBackup()
    {
        using var rig = new ReportRig();
        var report = rig.Send("sam", 0, rig.Chapter, "a note that travels").Id;
        using var temp = new Sandbox();
        var config = Directory.CreateDirectory(Path.Combine(temp.Path, "config")).FullName;
        var store = new AutoSourcarr.Core.Backup.InstanceBackupStore(Path.Combine(temp.Path, "data"), config, rig.Database, "0.6.2-test");
        var summary = store.Create("manual", "test");
        var copy = Path.Combine(temp.Path, "catalog-from-backup.sqlite");
        using (var zip = System.IO.Compression.ZipFile.OpenRead(store.FilePath(summary.Id)))
        using (var source = zip.GetEntry("databases/catalog.sqlite")!.Open())
        using (var target = File.Create(copy)) source.CopyTo(target);
        using (var connection = new Microsoft.Data.Sqlite.SqliteConnection(new Microsoft.Data.Sqlite.SqliteConnectionStringBuilder { DataSource = copy, Mode = Microsoft.Data.Sqlite.SqliteOpenMode.ReadOnly, Pooling = false }.ToString()))
        {
            connection.Open();
            using var command = connection.CreateCommand();
            command.CommandText = "SELECT g.status||'|'||g.entry_title||'|'||r.reporter_key||'|'||r.reporter_name||'|'||r.note FROM guest_reports g JOIN guest_report_reporters r ON r.report_id=g.id WHERE g.id=$id";
            command.Parameters.AddWithValue("$id", report);
            Check.Equal("pending|Solo Story|guest:sam|sam|a note that travels", command.ExecuteScalar() as string);
        }
        // Neither reset clears them: they are in no table list of the resets (a report is not rebuildable).
        foreach (var table in new[] { GuestReports.Table, GuestReports.ReporterTable })
            Check.True(!AutoSourcarr.Core.Catalogue.Maintenance.CatalogueMaintenance.ResetCatalogTables.Contains(table) && !AutoSourcarr.Core.Catalogue.Maintenance.CatalogueMaintenance.FullResetCatalogTables.Contains(table), table + " stays through a reset");
        Check.True(AutoSourcarr.Core.Catalogue.Maintenance.CatalogueMaintenance.NormalResetSummary.Contains("Guest reports stay", StringComparison.Ordinal), "the reset's own text says so");
    }

    // ---- the routes -----------------------------------------------------------------------------------------------------

    private static async Task<(HttpStatusCode Status, JsonObject Body)> Send(HttpClient client, string path, JsonObject? body = null)
    {
        using var response = await client.PostAsync(path, Json(body ?? new()));
        var text = await response.Content.ReadAsStringAsync();
        return (response.StatusCode, text.Length > 0 && JsonNode.Parse(text) is JsonObject parsed ? parsed : new JsonObject());
    }

    private static async Task ReportRoutes()
    {
        using var temp = new Sandbox();
        await using var app = await Start(temp.Path, Settings(temp.Path) with { GuestAccess = "invite" });
        var database = app.Runtime.Database;
        var accounts = app.Runtime.Access!.Accounts;
        var reports = app.Runtime.ReportsForTests!;
        var entry = ReportEntry(database, "Solo Story", ("1001", 501), ("1002", 502));
        var chapter = ReportChapter(database, entry, "ch-1", "Chapter 1", ("1001", 501, 9001), ("1002", 502, 9002));
        var other = ReportEntry(database, "Other Story", ("1001", 601));
        accounts.CreateOwner("owner", "owner-password");
        var gina = accounts.CreateUser("gina", "guest-password", Role.Guest);
        var (samToken, samInvite, _) = await Join(app, "Sam");
        var (kimToken, kimInvite, _) = await Join(app, "Kim");
        var (_, readerKey) = accounts.CreateKey("Phone", "reader", Role.Reader);
        var (_, scriptKey) = accounts.CreateKey("Viewer", "script", Role.Guest);
        var (_, scriptAdminKey) = accounts.CreateKey("Robot", "script", Role.Admin);
        using var sam = app.Client(Site(GuestCookie(samToken)));
        using var kim = app.Client(Site(GuestCookie(kimToken)));
        using var guestAccount = app.Client(Site(("Cookie", AccessControlMiddleware.SessionCookie + "=" + accounts.IssueSession(gina.Id))));
        using var admin = app.Client(Site(("X-Admin-Token", "configured-admin-token")));
        var raised = new List<string>();
        var notify = reports.Created;
        reports.Created = (report, reporter) => { raised.Add(ApplicationRuntime.ReportNotice(report, reporter)); notify?.Invoke(report, reporter); };
        var before = Library(database);
        var grouping = app.Runtime.NotificationHubForTests!.Status()["grouping"]!.GetValue<int>();

        // Three guests (two devices and a guest account) report one chapter: one item, three reporters, one notification.
        var first = await Send(sam, "/api/v1/guest/reports", new() { ["chapter_id"] = chapter, ["note"] = "sam: <b>wrong</b> pages" });
        Check.True(first.Status == HttpStatusCode.Created && first.Body["status"]!.GetValue<string>() == "pending" && !first.Body["already_reported_by_you"]!.GetValue<bool>(), first.Body.ToJsonString());
        Check.Equal("already_reported_by_you,id,kind,status", string.Join(',', first.Body.Select(pair => pair.Key).Order(StringComparer.Ordinal))); // nothing about other reporters
        var id = first.Body["id"]!.GetValue<long>();
        var joined = await Send(kim, "/api/v1/guest/reports", new() { ["chapter_id"] = chapter, ["entry_id"] = entry, ["note"] = "words of kim" });
        Check.True(joined.Status == HttpStatusCode.Created && joined.Body["id"]!.GetValue<long>() == id, joined.Body.ToJsonString());
        Check.Equal(HttpStatusCode.Created, (await Send(guestAccount, "/api/v1/guest/reports", new() { ["chapter_id"] = chapter })).Status);
        var repeat = await Send(sam, "/api/v1/guest/reports", new() { ["chapter_id"] = chapter });
        Check.True(repeat.Status == HttpStatusCode.OK && repeat.Body["already_reported_by_you"]!.GetValue<bool>() && repeat.Body["id"]!.GetValue<long>() == id, "the same guest twice: " + repeat.Body.ToJsonString());
        Check.Equal(1, raised.Count);
        Check.True(raised[0].Contains("\"Sam\"", StringComparison.Ordinal) && raised[0].Contains("Chapter 1", StringComparison.Ordinal) && raised[0].Contains("Solo Story", StringComparison.Ordinal)
            && !raised[0].Contains("wrong", StringComparison.Ordinal), "the notification names who and what, never the note: " + raised[0]);
        Check.True(NotificationKinds.Find(NotificationKinds.GuestReport) is { Urgent: false } && app.Runtime.NotificationHubForTests!.Status()["grouping"]!.GetValue<int>() == grouping + 1, "raised once through the notification hub");
        Check.Equal(before, Library(database)); // hard rule 1: reports changed nothing

        // The admins' page: the item with the entry, the chapter and who sent it.
        var list = (await admin.GetFromJsonAsync<JsonObject>("/api/v1/reports"))!;
        Check.True(Items(list).Count == 1 && Items(list)[0]!["reporters"]!.GetValue<long>() == 3 && Items(list)[0]!["chapter"]!["id"]!.GetValue<long>() == chapter && Items(list)[0]!["entry"]!["id"]!.GetValue<long>() == entry, list.ToJsonString());
        Check.Equal("Sam,Kim,gina", string.Join(',', Items(list)[0]!["reporter_names"]!.AsArray().Select(name => name!.GetValue<string>())));
        var detail = (await admin.GetFromJsonAsync<JsonObject>("/api/v1/reports/" + id))!;
        Check.Equal($"guest:{samInvite}|sam: <b>wrong</b> pages,guest:{kimInvite}|words of kim,account:{gina.Id}|", string.Join(',', detail["reports"]!.AsArray().Select(report => report!["identity"]!.GetValue<string>() + "|" + report["note"]!.GetValue<string>())));
        Check.Equal(HttpStatusCode.NotFound, (await admin.GetAsync("/api/v1/reports/424242")).StatusCode);
        Check.Equal(HttpStatusCode.BadRequest, (await admin.GetAsync("/api/v1/reports?state=all")).StatusCode);
        Check.Equal(HttpStatusCode.BadRequest, (await admin.GetAsync("/api/v1/reports?cursor=abc")).StatusCode);

        // "My requests and reports": own items only, whoever else reported the same thing.
        var mine = (await kim.GetFromJsonAsync<JsonObject>("/api/v1/guest/mine"))!;
        var mineText = mine.ToJsonString();
        Check.True(mine["sections"]!["reports"]!["items"]!.AsArray().Count == 1 && mineText.Contains("words of kim", StringComparison.Ordinal) && !mineText.Contains("Sam", StringComparison.Ordinal)
            && !mineText.Contains("gina", StringComparison.Ordinal) && !mineText.Contains("wrong", StringComparison.Ordinal) && !mineText.Contains(samInvite, StringComparison.Ordinal) && !mineText.Contains("reporters", StringComparison.Ordinal), mineText);
        Check.True(mine["name"]!.GetValue<string>() == "Kim" && mine["limits"]!["reports_per_day"]!.GetValue<int>() == 20 && mine["limits"]!["reports_sent_today"]!.GetValue<int>() == 1 && !mine["archived"]!.GetValue<bool>(), mineText);
        Check.Equal(1, (await guestAccount.GetFromJsonAsync<JsonObject>("/api/v1/guest/mine?only=reports&limit=5"))!["sections"]!["reports"]!["items"]!.AsArray().Count);
        Check.Equal(0, (await kim.GetFromJsonAsync<JsonObject>("/api/v1/guest/mine?archived=true"))!["sections"]!["reports"]!["items"]!.AsArray().Count);
        Check.Equal(HttpStatusCode.BadRequest, (await kim.GetAsync("/api/v1/guest/mine?only=votes")).StatusCode);
        Check.Equal(HttpStatusCode.BadRequest, (await kim.GetAsync("/api/v1/guest/mine?cursor=5")).StatusCode);
        Check.Equal(HttpStatusCode.BadRequest, (await kim.GetAsync("/api/v1/guest/mine?only=reports&cursor=abc")).StatusCode);
        // An admin has no items of their own there; the identity is never taken from the request.
        var adminMine = (await admin.GetFromJsonAsync<JsonObject>("/api/v1/guest/mine?identity=guest:" + samInvite))!;
        Check.True(adminMine["sections"]!["reports"]!["items"]!.AsArray().Count == 0 && adminMine["limits"] is null, adminMine.ToJsonString());
        Check.Equal(1, (await kim.GetFromJsonAsync<JsonObject>("/api/v1/guest/mine?identity=guest:" + samInvite))!["sections"]!["reports"]!["items"]!.AsArray().Count);

        // Who may not: an admin (they fix it), a reader key, a script key, nobody; a guest reaches no admin route.
        Check.Equal(HttpStatusCode.Forbidden, (await Send(admin, "/api/v1/guest/reports", new() { ["entry_id"] = other })).Status);
        foreach (var key in new[] { readerKey, scriptKey })
        {
            using var keyed = app.Client(Site(("X-Api-Key", key)));
            Check.Equal(HttpStatusCode.Forbidden, (await Send(keyed, "/api/v1/guest/reports", new() { ["entry_id"] = other })).Status);
            Check.Equal(HttpStatusCode.Forbidden, (await keyed.GetAsync("/api/v1/guest/mine")).StatusCode);
            Check.Equal(HttpStatusCode.Forbidden, (await keyed.GetAsync("/api/v1/reports")).StatusCode);
        }
        using (var anonymous = app.Client(Site()))
        {
            Check.Equal(HttpStatusCode.Unauthorized, (await Send(anonymous, "/api/v1/guest/reports", new() { ["entry_id"] = other })).Status);
            Check.Equal(HttpStatusCode.Unauthorized, (await anonymous.GetAsync("/api/v1/guest/mine")).StatusCode);
        }
        using (var crossSite = app.Client(("Sec-Fetch-Site", "cross-site"), GuestCookie(samToken)))
            Check.Equal(HttpStatusCode.Forbidden, (await Send(crossSite, "/api/v1/guest/reports", new() { ["entry_id"] = other })).Status);
        foreach (var guest in new[] { sam, guestAccount })
        {
            Check.Equal(HttpStatusCode.Forbidden, (await guest.GetAsync("/api/v1/reports")).StatusCode);
            Check.Equal(HttpStatusCode.Forbidden, (await guest.GetAsync("/api/v1/reports/" + id)).StatusCode);
            Check.Equal(HttpStatusCode.Forbidden, (await Send(guest, "/api/v1/reports/" + id + "/confirm", new() { ["fix"] = "reject-chapter-source", ["candidate_id"] = 1 })).Status);
            Check.Equal(HttpStatusCode.Forbidden, (await Send(guest, "/api/v1/reports/" + id + "/dismiss")).Status);
        }
        // The admin routes have the reach of the operations they call: a script key with admin rights reads them too.
        using (var robot = app.Client(Site(("X-Api-Key", scriptAdminKey))))
            Check.Equal(HttpStatusCode.OK, (await robot.GetAsync("/api/v1/reports")).StatusCode);
        Check.Equal(AccessLevel.Admin, AccessPolicy.Required("POST", "/api/v1/reports/1/confirm"));
        Check.Equal(AccessPolicy.Required("POST", "/api/v1/candidates/1/reject"), AccessPolicy.Required("POST", "/api/v1/reports/1/confirm"));
        Check.Equal(AccessPolicy.Required("POST", "/api/v1/entries/1/unmatch-duplicates"), AccessPolicy.Required("POST", "/api/v1/reports/1/dismiss"));
        Check.True(AccessPolicy.Required("POST", "/api/v1/guest/reports") == AccessLevel.Guest && AccessPolicy.Required("PUT", "/api/v1/guest/reports") == AccessLevel.Admin
            && AccessPolicy.Required("POST", "/api/v1/guest/reports/1") == AccessLevel.Admin && AccessPolicy.Required("DELETE", "/api/v1/guest/mine") == AccessLevel.Admin, "one guest write, nothing beside it");

        // What is sent is checked: the target, the note, the size.
        reports.Burst = new(1_000_000, TimeSpan.FromMinutes(1));
        Check.Equal(HttpStatusCode.NotFound, (await Send(sam, "/api/v1/guest/reports", new() { ["entry_id"] = 424242 })).Status);
        Check.Equal(HttpStatusCode.NotFound, (await Send(sam, "/api/v1/guest/reports", new() { ["chapter_id"] = 424242 })).Status);
        Check.Equal(HttpStatusCode.NotFound, (await Send(sam, "/api/v1/guest/reports", new() { ["entry_id"] = other, ["chapter_id"] = chapter })).Status);
        Check.Equal(HttpStatusCode.BadRequest, (await Send(sam, "/api/v1/guest/reports")).Status);
        Check.Equal(HttpStatusCode.BadRequest, (await Send(sam, "/api/v1/guest/reports", new() { ["entry_id"] = "abc" })).Status);
        Check.Equal(HttpStatusCode.BadRequest, (await Send(sam, "/api/v1/guest/reports", new() { ["entry_id"] = -5 })).Status);
        Check.Equal(HttpStatusCode.BadRequest, (await Send(sam, "/api/v1/guest/reports", new() { ["entry_id"] = other, ["note"] = 5 })).Status);
        Check.Equal(HttpStatusCode.BadRequest, (await Send(sam, "/api/v1/guest/reports", new() { ["entry_id"] = other, ["note"] = new string('x', 501) })).Status);
        Check.Equal(HttpStatusCode.RequestEntityTooLarge, (await Send(sam, "/api/v1/guest/reports", new() { ["entry_id"] = other, ["note"] = new string('x', 9000) })).Status);
        using (var broken = await sam.PostAsync("/api/v1/guest/reports", new StringContent("{not json", Encoding.UTF8, "application/json"))) Check.Equal(HttpStatusCode.BadRequest, broken.StatusCode);
        Check.Equal(1L, ReportScalar(database, DatabaseFile.Catalog, "SELECT COUNT(*) FROM guest_reports"));
        Check.Equal(HttpStatusCode.Created, (await Send(sam, "/api/v1/guest/reports", new() { ["entry_id"] = other, ["note"] = new string('x', 500) })).Status);
        Check.Equal(2, raised.Count); // a new item: the second notification

        // 5 tries a minute per identity, counted before anything is looked at; another guest is not affected.
        reports.Burst = new(GuestReports.BurstPerMinute, TimeSpan.FromMinutes(1));
        for (var round = 0; round < GuestReports.BurstPerMinute; round++) Check.Equal(HttpStatusCode.NotFound, (await Send(sam, "/api/v1/guest/reports", new() { ["entry_id"] = 424242 })).Status);
        using (var limited = await sam.PostAsync("/api/v1/guest/reports", Json(new() { ["chapter_id"] = chapter })))
            Check.True(limited.StatusCode == HttpStatusCode.TooManyRequests && limited.Headers.RetryAfter is not null, "the sixth try in a minute: " + limited.StatusCode);
        Check.Equal(HttpStatusCode.OK, (await Send(kim, "/api/v1/guest/reports", new() { ["chapter_id"] = chapter })).Status);
        reports.Burst = new(1_000_000, TimeSpan.FromMinutes(1));

        // The write asks again whether the guest stands: what ends a guest between the check and the write ends the report.
        var rows = ReportScalar(database, DatabaseFile.Catalog, "SELECT COUNT(*) FROM guest_report_reporters");
        var third = ReportEntry(database, "Third Story", ("1001", 701));
        reports.BeforeWrite = () => accounts.EndSessions(gina.Id); // the guest account signs out everywhere
        var held = await Send(guestAccount, "/api/v1/guest/reports", new() { ["entry_id"] = third });
        Check.True(held.Status == HttpStatusCode.Forbidden && held.Body["detail"]!.GetValue<string>() == ReportsV1Endpoints.GuestGone, "a guest account that signed out meanwhile: " + held.Status);
        reports.BeforeWrite = () => accounts.RevokeGuestInvite(kimInvite); // the invite is revoked
        Check.Equal(HttpStatusCode.Forbidden, (await Send(kim, "/api/v1/guest/reports", new() { ["entry_id"] = third })).Status);
        var policy = accounts.GuestPolicy;
        reports.BeforeWrite = () => accounts.GuestPolicy = () => GuestOptions.Off; // guest access is switched off
        Check.Equal(HttpStatusCode.Forbidden, (await Send(sam, "/api/v1/guest/reports", new() { ["entry_id"] = third })).Status);
        reports.BeforeWrite = null;
        Check.Equal(rows, ReportScalar(database, DatabaseFile.Catalog, "SELECT COUNT(*) FROM guest_report_reporters"));
        Check.Equal(2, raised.Count);
        // While guest access is off a device token is nobody: refused before the route.
        Check.Equal(HttpStatusCode.Unauthorized, (await Send(sam, "/api/v1/guest/reports", new() { ["entry_id"] = third })).Status);
        Check.Equal(HttpStatusCode.Unauthorized, (await sam.GetAsync("/api/v1/guest/mine")).StatusCode);
        accounts.GuestPolicy = policy;
        Check.Equal(HttpStatusCode.Created, (await Send(sam, "/api/v1/guest/reports", new() { ["entry_id"] = third })).Status);
        // A revoked invite keeps its reports for the admins (they still say who sent them).
        Check.True((await admin.GetStringAsync("/api/v1/reports/" + id)).Contains("guest:" + kimInvite, StringComparison.Ordinal), "the report of a revoked guest stays");

        // The catalogue is busy with a long write: the report is not sent, the guest is told to retry, and the account lock was held only briefly.
        using var release = new ManualResetEventSlim();
        using var holding = new ManualResetEventSlim();
        var writer = Task.Run(() => database.Write(DatabaseFile.Catalog, _ => { holding.Set(); release.Wait(TimeSpan.FromSeconds(30)); return 0; }));
        holding.Wait(TimeSpan.FromSeconds(10));
        var fourth = ReportScalar(database, DatabaseFile.Catalog, "SELECT id FROM entries WHERE preferred_title='Other Story'");
        using (var busy = await sam.PostAsync("/api/v1/guest/reports", Json(new() { ["chapter_id"] = chapter })))
            Check.True(busy.StatusCode == HttpStatusCode.ServiceUnavailable && busy.Headers.RetryAfter is not null, "busy: " + busy.StatusCode);
        var quick = System.Diagnostics.Stopwatch.StartNew();
        using (var busy = await sam.PostAsync("/api/v1/guest/reports", Json(new() { ["entry_id"] = fourth })))
            Check.True(busy.StatusCode == HttpStatusCode.ServiceUnavailable && quick.ElapsedMilliseconds < 900, "refused at once after the first one waited: " + busy.StatusCode + " after " + quick.ElapsedMilliseconds + " ms");
        Check.Equal("guest", (await sam.GetFromJsonAsync<JsonObject>("/api/v1/auth/me"))!["role"]!.GetValue<string>()); // sign-in still answers
        release.Set(); await writer;
        Interlocked.Exchange(ref reports.BusyUntil, 0);
        Check.Equal(HttpStatusCode.OK, (await Send(sam, "/api/v1/guest/reports", new() { ["chapter_id"] = chapter })).Status);
    }

    private static async Task ReportConfirm()
    {
        using var temp = new Sandbox();
        await using var app = await Start(temp.Path, Settings(temp.Path) with { GuestAccess = "invite" });
        var database = app.Runtime.Database;
        var accounts = app.Runtime.Access!.Accounts;
        app.Runtime.ReportsForTests!.Burst = new(1_000_000, TimeSpan.FromMinutes(1));
        var entry = ReportEntry(database, "Solo Story", ("1001", 501), ("1002", 502));
        var chapter = ReportChapter(database, entry, "ch-1", "Chapter 1", ("1001", 501, 9001), ("1002", 502, 9002));
        var other = ReportEntry(database, "Other Story", ("1001", 601), ("1002", 602));
        var otherChapter = ReportChapter(database, other, "ch-1", "Chapter 1", ("1001", 601, 9101));
        long Candidate(long sourceChapter) => ReportScalar(database, DatabaseFile.Origins, "SELECT id FROM chapter_candidates WHERE source_chapter_id=" + sourceChapter.ToString(CultureInfo.InvariantCulture));
        long Decisions() => ReportScalar(database, DatabaseFile.Catalog, "SELECT COUNT(*) FROM decision_log");
        var owner = accounts.CreateOwner("owner", "owner-password");
        using var admin = app.Client(Site(("Cookie", AccessControlMiddleware.SessionCookie + "=" + accounts.IssueSession(owner.Id))));
        var (samToken, _, _) = await Join(app, "Sam");
        var (kimToken, _, _) = await Join(app, "Kim");
        using var sam = app.Client(Site(GuestCookie(samToken)));
        using var kim = app.Client(Site(GuestCookie(kimToken)));
        async Task<long> Report(HttpClient guest, JsonObject body) => (await Send(guest, "/api/v1/guest/reports", body)).Body["id"]!.GetValue<long>();

        // ---- dismiss: only the report changes --------------------------------------------------------------------------
        var dismissed = await Report(sam, new() { ["chapter_id"] = otherChapter });
        var library = Library(database);
        var declined = await Send(admin, "/api/v1/reports/" + dismissed + "/dismiss", new() { ["reply"] = "this is how the source numbers it" });
        Check.True(declined.Status == HttpStatusCode.OK && declined.Body["status"]!.GetValue<string>() == "declined", declined.Body.ToJsonString());
        Check.Equal(library, Library(database)); // no entry, record, chapter, rejection or decision
        Check.Equal(HttpStatusCode.Conflict, (await Send(admin, "/api/v1/reports/" + dismissed + "/dismiss")).Status);
        Check.Equal(HttpStatusCode.Conflict, (await Send(admin, "/api/v1/reports/" + dismissed + "/confirm", new() { ["fix"] = "reject-chapter-source", ["candidate_id"] = Candidate(9101) })).Status);
        Check.Equal(library, Library(database));
        Check.Equal(HttpStatusCode.NotFound, (await Send(admin, "/api/v1/reports/424242/dismiss")).Status);
        Check.Equal(HttpStatusCode.BadRequest, (await Send(admin, "/api/v1/reports/" + dismissed + "/dismiss", new() { ["outcome"] = "deleted" })).Status);
        var samArchive = (await sam.GetFromJsonAsync<JsonObject>("/api/v1/guest/mine?archived=true"))!["sections"]!["reports"]!["items"]!.AsArray();
        Check.True(samArchive.Count == 1 && samArchive[0]!["status"]!.GetValue<string>() == "declined" && samArchive[0]!["reply"]!.GetValue<string>() == "this is how the source numbers it"
            && !samArchive.ToJsonString().Contains("owner", StringComparison.Ordinal), "the guest sees the live status and the reply, not who handled it: " + samArchive.ToJsonString());
        Check.Equal(0, (await sam.GetFromJsonAsync<JsonObject>("/api/v1/guest/mine"))!["sections"]!["reports"]!["items"]!.AsArray().Count);

        // ---- confirm a chapter report: the existing reject, the admin as actor, one decision ------------------------------
        var wrongChapter = await Report(sam, new() { ["chapter_id"] = chapter, ["note"] = "second copy is another series" });
        Check.Equal(wrongChapter, await Report(kim, new() { ["chapter_id"] = chapter }));
        library = Library(database);
        var decisions = Decisions();
        // What does not belong to the report is refused and changes nothing.
        foreach (var bad in new JsonObject[]
                 {
                     new() { ["fix"] = "reject-chapter-source", ["candidate_id"] = Candidate(9101) }, // a copy of another entry's chapter
                     new() { ["fix"] = "reject-chapter-source", ["candidate_id"] = 424242 },
                     new() { ["fix"] = "split-entry", ["records"] = new JsonArray(new JsonObject { ["source_id"] = "1001", ["source_manga_id"] = 601 }) }, // a record of another entry
                 })
            Check.True((await Send(admin, "/api/v1/reports/" + wrongChapter + "/confirm", bad)).Status is HttpStatusCode.Conflict or HttpStatusCode.NotFound, "refused: " + bad.ToJsonString());
        foreach (var bad in new JsonObject[] { new(), new() { ["fix"] = "delete-entry" }, new() { ["fix"] = "reject-chapter-source" }, new() { ["fix"] = "split-entry" }, new() { ["fix"] = "split-entry", ["records"] = new JsonArray() } })
            Check.Equal(HttpStatusCode.BadRequest, (await Send(admin, "/api/v1/reports/" + wrongChapter + "/confirm", bad)).Status);
        Check.Equal(library, Library(database));
        var confirmed = await Send(admin, "/api/v1/reports/" + wrongChapter + "/confirm", new() { ["fix"] = "reject-chapter-source", ["candidate_id"] = Candidate(9002), ["reply"] = "thanks" });
        Check.True(confirmed.Status == HttpStatusCode.OK && confirmed.Body["status"]!.GetValue<string>() == "fixed" && confirmed.Body["outcome"]!.GetValue<string>() == "chapter-source-rejected", confirmed.Body.ToJsonString());
        Check.Equal(decisions + 1, Decisions());
        var decision = database.Read(DatabaseFile.Catalog, catalog => catalog.Query("SELECT * FROM decision_log ORDER BY id DESC LIMIT 1").Single());
        Check.True(decision.Text("kind") == "chapter.candidate.reject" && decision.Text("actor_kind") == "user" && decision.Text("actor_name") == "owner"
            && decision.Text("reason").Contains("confirmed guest report #" + wrongChapter + ", 2 reporters", StringComparison.Ordinal), "the existing operation's entry, with the admin as actor and the report as its reason: " + decision.Text("kind") + " / " + decision.Text("actor_name") + " / " + decision.Text("reason"));
        Check.True(ReportScalar(database, DatabaseFile.Origins, "SELECT COUNT(*) FROM chapter_candidate_rejections WHERE source_id='1002' AND source_chapter_id=9002") == 1
            && ReportScalar(database, DatabaseFile.Origins, "SELECT active FROM chapter_candidates WHERE source_chapter_id=9002") == 0
            && ReportScalar(database, DatabaseFile.Origins, "SELECT active FROM chapter_candidates WHERE source_chapter_id=9001") == 1, "exactly the named source copy is rejected");
        // The same as the existing route does it: rejecting the other copy directly gives the same kind of entry.
        using (var direct = await admin.PostAsync("/api/v1/candidates/" + Candidate(9001) + "/reject", null)) Check.Equal(HttpStatusCode.OK, direct.StatusCode);
        Check.Equal("chapter.candidate.reject", database.Read(DatabaseFile.Catalog, catalog => catalog.Query("SELECT kind FROM decision_log ORDER BY id DESC LIMIT 1").Single().Text("kind")));
        // Finished: in the archive with who handled it; a second confirmation is refused and decides nothing.
        decisions = Decisions();
        Check.Equal(HttpStatusCode.Conflict, (await Send(admin, "/api/v1/reports/" + wrongChapter + "/confirm", new() { ["fix"] = "reject-chapter-source", ["candidate_id"] = Candidate(9002) })).Status);
        Check.Equal(decisions, Decisions());
        var archive = (await admin.GetFromJsonAsync<JsonObject>("/api/v1/reports?state=archive"))!;
        Check.True(Items(archive).Count == 2 && Items(archive)[0]!["id"]!.GetValue<long>() == wrongChapter && Items(archive)[0]!["finished"]!["by"]!.GetValue<string>() == "owner"
            && Items(archive)[0]!["finished"]!["outcome"]!.GetValue<string>() == "chapter-source-rejected" && Items(archive)[0]!["reporters"]!.GetValue<long>() == 2, archive.ToJsonString());
        Check.Equal(0, Items((await admin.GetFromJsonAsync<JsonObject>("/api/v1/reports"))!).Count);
        var kimArchive = (await kim.GetFromJsonAsync<JsonObject>("/api/v1/guest/mine?archived=true"))!["sections"]!["reports"]!["items"]!.AsArray();
        Check.True(kimArchive.Count == 1 && kimArchive[0]!["status"]!.GetValue<string>() == "fixed" && kimArchive[0]!["outcome"]!.GetValue<string>() == "chapter-source-rejected" && kimArchive[0]!["reply"]!.GetValue<string>() == "thanks", kimArchive.ToJsonString());
        // A copy that is rejected already is not rejected again for a new report of the chapter (no second decision).
        var anew = await Report(kim, new() { ["chapter_id"] = chapter });
        Check.Equal(HttpStatusCode.Conflict, (await Send(admin, "/api/v1/reports/" + anew + "/confirm", new() { ["fix"] = "reject-chapter-source", ["candidate_id"] = Candidate(9002) })).Status);
        Check.Equal(decisions, Decisions());
        var marked = await Send(admin, "/api/v1/reports/" + anew + "/dismiss", new() { ["outcome"] = "fixed" });
        Check.True(marked.Status == HttpStatusCode.OK && marked.Body["status"]!.GetValue<string>() == "fixed" && marked.Body["outcome"]!.GetValue<string>() == "already-fixed" && decisions == Decisions(), marked.Body.ToJsonString());

        // ---- confirm an entry report: the existing split, the admin as actor, one decision --------------------------------
        var wrongEntry = await Report(sam, new() { ["entry_id"] = entry });
        var entries = ReportScalar(database, DatabaseFile.Catalog, "SELECT COUNT(*) FROM entries");
        var split = await Send(admin, "/api/v1/reports/" + wrongEntry + "/confirm", new() { ["fix"] = "split-entry", ["records"] = new JsonArray(new JsonObject { ["source_id"] = "1002", ["source_manga_id"] = 502 }) });
        Check.True(split.Status == HttpStatusCode.OK && split.Body["outcome"]!.GetValue<string>() == "entry-split" && split.Body["result"]!["new_entry_id"]!.GetValue<long>() > 0, split.Body.ToJsonString());
        Check.Equal(decisions + 1, Decisions());
        decision = database.Read(DatabaseFile.Catalog, catalog => catalog.Query("SELECT * FROM decision_log ORDER BY id DESC LIMIT 1").Single());
        Check.True(decision.Text("kind") == "split" && decision.Text("actor_kind") == "user" && decision.Text("actor_name") == "owner" && decision.Text("records_json").Contains("1002:502", StringComparison.Ordinal)
            && decision.Text("reason").Contains("confirmed guest report #" + wrongEntry + ", 1 reporter)", StringComparison.Ordinal), decision.Text("kind") + " / " + decision.Text("actor_name") + " / " + decision.Text("reason"));
        Check.True(ReportScalar(database, DatabaseFile.Catalog, "SELECT COUNT(*) FROM entries") == entries + 1
            && ReportScalar(database, DatabaseFile.Catalog, "SELECT entry_id FROM source_matches WHERE source_id='1002' AND source_manga_id=502") == split.Body["result"]!["new_entry_id"]!.GetValue<long>()
            && ReportScalar(database, DatabaseFile.Catalog, "SELECT entry_id FROM source_matches WHERE source_id='1001' AND source_manga_id=501") == entry, "the named record is on a new entry, the other stayed");

        // ---- a report whose target is gone: no fix, no error, dismiss ---------------------------------------------------
        var lost = await Report(sam, new() { ["chapter_id"] = otherChapter });
        database.Write(DatabaseFile.Origins, origins => origins.Execute("DELETE FROM chapter_candidates WHERE virtual_chapter_id=$id; DELETE FROM virtual_chapters WHERE id=$id", ("$id", otherChapter)));
        Check.Equal("gone", Items((await admin.GetFromJsonAsync<JsonObject>("/api/v1/reports"))!).Single()!["target"]!.GetValue<string>());
        Check.Equal(HttpStatusCode.OK, (await admin.GetAsync("/api/v1/reports/" + lost)).StatusCode);
        decisions = Decisions(); library = Library(database);
        Check.Equal(HttpStatusCode.Conflict, (await Send(admin, "/api/v1/reports/" + lost + "/confirm", new() { ["fix"] = "split-entry", ["records"] = new JsonArray(new JsonObject { ["source_id"] = "1002", ["source_manga_id"] = 602 }) })).Status);
        Check.Equal(HttpStatusCode.OK, (await Send(admin, "/api/v1/reports/" + lost + "/dismiss")).Status);
        Check.True(decisions == Decisions() && library == Library(database), "nothing but the report changed");
        Check.Equal(1, (await sam.GetFromJsonAsync<JsonObject>("/api/v1/guest/mine?archived=true&limit=1"))!["sections"]!["reports"]!["items"]!.AsArray().Count);
    }

    private static async Task ReportSetting()
    {
        using var temp = new Sandbox();
        await using var app = await Start(temp.Path, Settings(temp.Path, "external") with { AuthOwnerExternalUser = "boss", AuthTrustedProxies = "172.18.0.0/16", GuestReportsPerDay = 2 });
        var database = app.Runtime.Database;
        app.Runtime.ReportsForTests!.Burst = new(1_000_000, TimeSpan.FromMinutes(1)); // the per-minute limit has its own test
        var entries = Enumerable.Range(0, 4).Select(index => ReportEntry(database, "Title " + index, ("2001", 700 + index))).ToArray();
        // A guest of the sign-in portal (AUTH_GUEST_GROUPS) reports under the portal's name; no invite and no GUEST_ACCESS is involved.
        using var pat = app.Client(Site(("Remote-User", "Pat"), ("Remote-Groups", "users,family"), ("X-Test-Peer", "172.18.0.9")));
        using var boss = app.Client(Site(("Remote-User", "boss"), ("X-Test-Peer", "172.18.0.9")));
        Check.Equal(HttpStatusCode.Created, (await Send(pat, "/api/v1/guest/reports", new() { ["entry_id"] = entries[0] })).Status);
        Check.Equal(HttpStatusCode.Created, (await Send(pat, "/api/v1/guest/reports", new() { ["entry_id"] = entries[1] })).Status);
        using (var over = await pat.PostAsync("/api/v1/guest/reports", Json(new() { ["entry_id"] = entries[2] })))
            Check.True(over.StatusCode == HttpStatusCode.TooManyRequests && over.Headers.RetryAfter is not null, "the value the app was started with is the limit: " + over.StatusCode);
        var mine = (await pat.GetFromJsonAsync<JsonObject>("/api/v1/guest/mine"))!;
        Check.True(mine["limits"]!["reports_per_day"]!.GetValue<int>() == 2 && mine["limits"]!["reports_sent_today"]!.GetValue<int>() == 2 && mine["name"]!.GetValue<string>() == "Pat", mine.ToJsonString());
        var detail = (await boss.GetFromJsonAsync<JsonObject>("/api/v1/reports/1"))!;
        Check.True(detail["reports"]![0]!["identity"]!.GetValue<string>() == "authelia:pat" && detail["reports"]![0]!["name"]!.GetValue<string>() == "Pat", "the portal's name is who sent it: " + detail["reports"]!.ToJsonString());
        // Somebody the portal names without the guest group is nobody.
        using (var eve = app.Client(Site(("Remote-User", "eve"), ("Remote-Groups", "users"), ("X-Test-Peer", "172.18.0.9"))))
            Check.Equal(HttpStatusCode.Unauthorized, (await Send(eve, "/api/v1/guest/reports", new() { ["entry_id"] = entries[2] })).Status);

        // The setting: one of the settings, in the schema with its environment variable, with limits in the editor.
        Check.True(AutoSourcarrSettings.Definitions.Any(definition => definition.Key == GuestReports.DailyLimitKey) && new AutoSourcarrSettings().GuestReportsPerDay == GuestReports.DefaultDailyLimit, "GUEST_REPORTS_PER_DAY, default 20");
        var entry = SettingsSchema.Entries.Single(item => item.Key == GuestReports.DailyLimitKey);
        Check.True(entry.Group == "Security" && entry.ComposeVariable == GuestReports.DailyLimitKey && entry.Type == "integer" && entry.Default == "20", entry.Group + " / " + entry.ComposeVariable + " / " + entry.Type + " / " + entry.Default);
        // Saved in Settings by an admin (it is not one of the owner's sign-in settings), refused outside 0 to 500, and in force without a restart.
        using var admin = app.Client(Site(("X-Admin-Token", "configured-admin-token")));
        var revision = (await admin.GetFromJsonAsync<JsonObject>("/api/v1/settings"))!["revision"]!.GetValue<string>();
        Check.Equal(HttpStatusCode.BadRequest, (await admin.PutAsync("/api/v1/settings", Json(new() { ["revision"] = revision, ["values"] = new JsonObject { [GuestReports.DailyLimitKey] = 501 } }))).StatusCode);
        Check.Equal(HttpStatusCode.OK, (await admin.PutAsync("/api/v1/settings", Json(new() { ["revision"] = revision, ["values"] = new JsonObject { [GuestReports.DailyLimitKey] = 3 } }))).StatusCode);
        app.Runtime.ForgetReportLimitForTests(); // the value in force is read at most every five seconds
        Check.Equal(HttpStatusCode.Created, (await Send(pat, "/api/v1/guest/reports", new() { ["entry_id"] = entries[2] })).Status);
        Check.Equal(HttpStatusCode.TooManyRequests, (await Send(pat, "/api/v1/guest/reports", new() { ["entry_id"] = entries[3] })).Status);
        revision = (await admin.GetFromJsonAsync<JsonObject>("/api/v1/settings"))!["revision"]!.GetValue<string>();
        Check.Equal(HttpStatusCode.OK, (await admin.PutAsync("/api/v1/settings", Json(new() { ["revision"] = revision, ["values"] = new JsonObject { [GuestReports.DailyLimitKey] = 0 } }))).StatusCode);
        app.Runtime.ForgetReportLimitForTests();
        Check.Equal(HttpStatusCode.Conflict, (await Send(pat, "/api/v1/guest/reports", new() { ["entry_id"] = entries[3] })).Status); // 0: reports are off
        Check.Equal(0, (await pat.GetFromJsonAsync<JsonObject>("/api/v1/guest/mine"))!["limits"]!["reports_per_day"]!.GetValue<int>());
    }
}

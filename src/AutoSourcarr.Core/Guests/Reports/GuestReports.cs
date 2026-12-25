using System.Globalization;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using AutoSourcarr.Core.Catalogue.Sharing;
using AutoSourcarr.Core.Persistence;

namespace AutoSourcarr.Core.Guests.Reports;

/// <summary>Who sent a report: the profile key of the request and the name shown for it at that time.</summary>
public sealed record GuestReporter(string Key, string Name);

/// <summary>A report that cannot be taken or handled, with the HTTP status that says why.</summary>
public sealed class GuestReportException(int status, string message, TimeSpan? retryAfter = null) : Exception(message)
{
    public int Status => status;
    public TimeSpan? RetryAfter => retryAfter;
}

/// <summary>A checked target, read before the write (<see cref="GuestReports.Prepare"/>): the entry as it is now, and for
/// a chapter report the chapter, with what is kept to find both again after a reset.</summary>
public sealed record GuestReportDraft(string Kind, long EntryId, long ChapterId, string EntryTitle, string ChapterLabel, string ChapterKey, string RecordsJson);

/// <param name="Created">A new item (the first report of this target that is open): admins are told once.</param>
/// <param name="Added">This guest was added as a reporter (false: they had reported the item already).</param>
public sealed record GuestReportReceipt(long Id, bool Created, bool Added, string Kind, long EntryId, long ChapterId, string EntryTitle, string ChapterLabel);

/// <param name="Attached">The entry (and chapter) the report is about exist now; false: gone, the report can only be dismissed.</param>
public sealed record GuestReportTarget(long Id, string Kind, string Status, long EntryId, long ChapterId, bool Attached, int Reporters, string ResolvedBy);

/// <summary>
/// 0.6.2 (GST-5, GST-8, GST-2): the reports guests send about a wrong chapter or a wrong entry.
/// <list type="bullet">
/// <item>A report changes nothing in the catalogue (hard rule 1). It is a row here until an admin confirms it through
/// the existing operations (reject the chapter source, split the entry) or dismisses it; this class never calls
/// either and never writes outside its two tables.</item>
/// <item>One open item per target: reports of the same chapter (or entry) by several guests are one item with several
/// reporters, and the same guest reporting again stays one reporter.</item>
/// <item>Bounded: a note is at most <see cref="MaxNoteLength"/> characters of plain text, a guest sends at most
/// GUEST_REPORTS_PER_DAY new reports in 24 hours (counted in the database, so a restart does not reset it), at most
/// <see cref="MaxOpenItems"/> items wait at a time, an item has at most <see cref="MaxReportersPerItem"/> reporters,
/// and the archive keeps the newest <see cref="ArchiveItems"/> finished items of the last <see cref="ArchiveDays"/> days.</item>
/// <item>A target that is gone (entry deleted, chapter no longer listed) is not an error: the item stays, says so, and
/// can be dismissed. After a reset rebuilt the catalogue under new ids an open item is attached again when the source
/// records it was reported with are all on one entry now (owner decision Q6); otherwise it stays as "gone" for an
/// admin to look at. It is never removed by a reset.</item>
/// </list>
/// </summary>
public sealed class GuestReports(SqliteDatabase database, Func<int> dailyLimit, Func<DateTimeOffset>? clock = null) : IGuestOwnItems
{
    public const string Table = "guest_reports", ReporterTable = "guest_report_reporters";
    public const string Pending = "pending", Fixed = "fixed", Declined = "declined";
    public const string KindEntry = "entry", KindChapter = "chapter";
    /// <summary>How a finished item ended: the two fixes an admin confirmed, "fixed another way", or declined.</summary>
    public const string ChapterSourceRejected = "chapter-source-rejected", EntrySplit = "entry-split", AlreadyFixed = "already-fixed", NotAProblem = "declined";
    public const int MaxNoteLength = 500, MaxOpenItems = 2000, MaxReportersPerItem = 200, ArchiveItems = 2000, ArchiveDays = 180, MaxPage = 100;
    /// <summary>Reports one guest identity may try in a minute, whatever comes of them (counted before the body is read).</summary>
    public const int BurstPerMinute = 5;
    public const string DailyLimitKey = "GUEST_REPORTS_PER_DAY";
    public const int DefaultDailyLimit = 20, MaximumDailyLimit = 500;
    /// <summary>How long a guest's report waits for the catalogue's writer turn before it answers "busy" (it waits inside
    /// the account lock, so it must be short), and how long the lazy re-attach of an admin read waits.</summary>
    public static readonly TimeSpan WriterWait = TimeSpan.FromSeconds(1);

    private readonly Func<DateTimeOffset> _clock = clock ?? (() => DateTimeOffset.UtcNow);

    public string Name => "reports";

    /// <summary>The limit check of GUEST_REPORTS_PER_DAY for the settings editor; null when fine or another key.</summary>
    public static string? DailyLimitProblem(string key, double number) => key == DailyLimitKey && number is < 0 or > MaximumDailyLimit
        ? FormattableString.Invariant($"Guest reports per day: use 0 (off) to {MaximumDailyLimit}.") : null;

    /// <summary>GUEST_REPORTS_PER_DAY out of the effective settings; a value that is missing or outside the limits is <paramref name="fallback"/>.</summary>
    public static int DailyLimitOf(IReadOnlyDictionary<string, string?> effective, int fallback = DefaultDailyLimit) =>
        int.TryParse(effective.GetValueOrDefault(DailyLimitKey), NumberStyles.None, CultureInfo.InvariantCulture, out var limit) && limit <= MaximumDailyLimit ? limit : fallback;

    /// <summary>
    /// Free text from a guest as plain text: line ends become "\n" (or a space), every other control character and the
    /// characters that reorder text on screen are dropped, and the ends are trimmed. Nothing is escaped: the value is
    /// stored and answered as it is, and whoever shows it must treat it as text.
    /// </summary>
    public static string Plain(string? text, bool lines)
    {
        if (string.IsNullOrEmpty(text)) return "";
        var builder = new StringBuilder(text.Length);
        foreach (var character in text.ReplaceLineEndings("\n"))
        {
            if (character == '\n') builder.Append(lines ? '\n' : ' ');
            else if (character == '\t') builder.Append(' ');
            else if (char.IsControl(character) || character is >= '\u202A' and <= '\u202E' or >= '\u2066' and <= '\u2069' or '\u200E' or '\u200F' or '\uFEFF') continue;
            else builder.Append(character);
        }
        return builder.ToString().Trim();
    }

    private static string Cut(string text, int length) =>
        text.Length <= length ? text : text[..(char.IsHighSurrogate(text[length - 1]) ? length - 1 : length)];

    private long Now() => _clock().ToUnixTimeSeconds();
    private static string OpenKey(string kind, long entry, long chapter) => string.Create(CultureInfo.InvariantCulture, $"{kind}:{entry}:{chapter}");
    private static bool Exists(DatabaseSession catalog, long entry) => catalog.Scalar("SELECT 1 FROM entries WHERE id=$id", ("$id", entry)) is not null;
    private static long Number(object? value) => Convert.ToInt64(value ?? 0L, CultureInfo.InvariantCulture);

    // ---- a guest sends a report ---------------------------------------------------------------------------------------

    /// <summary>
    /// Checks the target and reads what the report keeps of it. No write and no lock of the caller's: this is the part
    /// that may wait. <paramref name="entryId"/> may be 0 for a chapter report (the chapter says which entry).
    /// </summary>
    /// <exception cref="GuestReportException">404: no such entry, or no such chapter in it.</exception>
    public GuestReportDraft Prepare(long entryId, long chapterId)
    {
        DatabaseRow? chapter = null;
        if (chapterId > 0)
            chapter = database.Read(DatabaseFile.Origins, session => session.Query("SELECT entry_id,chapter_key,display_name FROM virtual_chapters WHERE id=$id", ("$id", chapterId)).FirstOrDefault())
                ?? throw new GuestReportException(404, "Chapter not found");
        if (entryId <= 0 && chapter is null) throw new GuestReportException(400, "A report names an entry (entry_id) or a chapter (chapter_id).");
        return database.Read(DatabaseFile.Catalog, catalog =>
        {
            var entry = PortableIdentityResolver.Canonical(catalog, entryId > 0 ? entryId : chapter!.Integer("entry_id"));
            if (catalog.Scalar("SELECT preferred_title FROM entries WHERE id=$id", ("$id", entry)) is not string title) throw new GuestReportException(404, "Entry not found");
            // One answer for "no such chapter" and "a chapter of another entry": which one it is, is not a guest's to learn.
            if (chapter is not null && PortableIdentityResolver.Canonical(catalog, chapter.Integer("entry_id")) != entry) throw new GuestReportException(404, "Chapter not found");
            var records = catalog.Query("""
                SELECT source_id,source_manga_id FROM source_matches WHERE entry_id=$id AND active=1
                UNION SELECT source_id,source_manga_id FROM source_variants WHERE entry_id=$id AND active=1 LIMIT 50
                """, ("$id", entry)).Select(row => row.Text("source_id") + ":" + row.Integer("source_manga_id").ToString(CultureInfo.InvariantCulture)).Order(StringComparer.Ordinal).ToArray();
            return new GuestReportDraft(chapter is null ? KindEntry : KindChapter, entry, chapter is null ? 0 : chapterId, Cut(Plain(title, lines: false), 300),
                chapter is null ? "" : Cut(Plain(chapter.Text("display_name"), lines: false), 200), chapter?.Text("chapter_key") ?? "", JsonSerializer.Serialize(records));
        });
    }

    /// <summary>
    /// The write of one report, in one catalogue transaction: the entry is asked again, then either this guest joins the
    /// open item of the target, or a new item is made. The daily limit, the bound on open items and the bound on
    /// reporters are decided here, with the insert. The caller runs it inside <c>AccountStore.WhileGuest</c>, so it
    /// waits for the writer turn only as long as <paramref name="writerWait"/> allows.
    /// </summary>
    /// <exception cref="GuestReportException">404 gone meanwhile; 409 reports are off, or the item has its reporters; 429 the daily limit; 503 too many open items.</exception>
    /// <exception cref="OperationCanceledException">The catalogue was busy for longer than <paramref name="writerWait"/>; nothing was written.</exception>
    public GuestReportReceipt Commit(GuestReportDraft draft, GuestReporter reporter, string? note, CancellationToken writerWait)
    {
        ArgumentNullException.ThrowIfNull(draft); ArgumentNullException.ThrowIfNull(reporter);
        var text = Cut(Plain(note, lines: true), MaxNoteLength);
        var name = Cut(Plain(reporter.Name, lines: false), 64);
        if (reporter.Key.Length is 0 or > 300) throw new GuestReportException(403, "This sign-in has no guest identity to send a report with.");
        var limit = dailyLimit();
        if (limit <= 0) throw new GuestReportException(409, "Reports from guests are switched off (" + DailyLimitKey + " is 0).");
        var now = Now();
        return database.Write(DatabaseFile.Catalog, catalog =>
        {
            if (!Exists(catalog, draft.EntryId) || PortableIdentityResolver.Canonical(catalog, draft.EntryId) != draft.EntryId) throw new GuestReportException(404, "Entry not found");
            void Quota()
            {
                var since = now - 86400;
                var used = catalog.Query("SELECT COUNT(*) AS used, MIN(created_at) AS oldest FROM " + ReporterTable + " WHERE reporter_key=$key AND created_at>$since", ("$key", reporter.Key), ("$since", since)).Single();
                if (used.Integer("used") >= limit)
                    throw new GuestReportException(429, "You have sent " + limit.ToString(CultureInfo.InvariantCulture) + " reports in the last 24 hours, which is the limit. Try again later.",
                        TimeSpan.FromSeconds(Math.Clamp(used.Integer("oldest") + 86400 - now, 1, 86400)));
            }
            void Reporter(long report) => catalog.Execute("INSERT INTO " + ReporterTable + "(report_id,reporter_key,reporter_name,note,created_at) VALUES($report,$key,$name,$note,$now)",
                ("$report", report), ("$key", reporter.Key), ("$name", name), ("$note", text), ("$now", now));
            GuestReportReceipt Receipt(long id, bool created, bool added) => new(id, created, added, draft.Kind, draft.EntryId, draft.ChapterId, draft.EntryTitle, draft.ChapterLabel);

            var key = OpenKey(draft.Kind, draft.EntryId, draft.ChapterId);
            if (catalog.Query("SELECT id FROM " + Table + " WHERE open_key=$key", ("$key", key)).FirstOrDefault() is { } open)
            {
                var id = open.Integer("id");
                if (catalog.Scalar("SELECT 1 FROM " + ReporterTable + " WHERE report_id=$id AND reporter_key=$key", ("$id", id), ("$key", reporter.Key)) is not null)
                {
                    // The same guest again: still one reporter. A new note replaces theirs (they may add what they forgot).
                    if (text.Length > 0) catalog.Execute("UPDATE " + ReporterTable + " SET note=$note WHERE report_id=$id AND reporter_key=$key", ("$note", text), ("$id", id), ("$key", reporter.Key));
                    return Receipt(id, created: false, added: false);
                }
                Quota();
                if (Number(catalog.Scalar("SELECT COUNT(*) FROM " + ReporterTable + " WHERE report_id=$id", ("$id", id))) >= MaxReportersPerItem)
                    throw new GuestReportException(409, "Many people have reported this already; an admin will look at it.");
                Reporter(id);
                catalog.Execute("UPDATE " + Table + " SET updated_at=$now WHERE id=$id", ("$now", now), ("$id", id));
                return Receipt(id, created: false, added: true);
            }
            Quota();
            if (Number(catalog.Scalar("SELECT COUNT(*) FROM " + Table + " WHERE status=$pending", ("$pending", Pending))) >= MaxOpenItems)
                throw new GuestReportException(503, "Too many reports are waiting for an admin. Try again when some were looked at.", TimeSpan.FromHours(1));
            catalog.Execute("INSERT INTO " + Table + "(kind,entry_id,chapter_id,status,open_key,entry_title,chapter_label,chapter_key,records_json,created_at,updated_at) "
                + "VALUES($kind,$entry,$chapter,$status,$key,$title,$label,$chapterKey,$records,$now,$now)",
                ("$kind", draft.Kind), ("$entry", draft.EntryId), ("$chapter", draft.ChapterId), ("$status", Pending), ("$key", key), ("$title", draft.EntryTitle),
                ("$label", draft.ChapterLabel), ("$chapterKey", draft.ChapterKey), ("$records", draft.RecordsJson), ("$now", now));
            var created = Number(catalog.Scalar("SELECT last_insert_rowid()"));
            Reporter(created);
            return Receipt(created, created: true, added: true);
        }, writerWait);
    }

    /// <summary>New reports of <paramref name="identity"/> in the last 24 hours, and the limit in force (0: reports are off).</summary>
    public (int Used, int Limit) Usage(string identity)
    {
        var since = Now() - 86400;
        return ((int)Number(database.Read(DatabaseFile.Catalog, catalog => catalog.Scalar("SELECT COUNT(*) FROM " + ReporterTable + " WHERE reporter_key=$key AND created_at>$since", ("$key", identity), ("$since", since)))),
            Math.Max(0, dailyLimit()));
    }

    private const string BadCursor = "The page cursor is not valid; start again from the first page.";

    private static long Before(string cursor)
    {
        if (cursor.Length == 0) return 0;
        return cursor.Length <= 18 && long.TryParse(cursor, NumberStyles.None, CultureInfo.InvariantCulture, out var before) && before > 0 ? before
            : throw new ArgumentException(BadCursor, nameof(cursor));
    }

    /// <summary>The archive's cursor: "finished-id" of the last item of the page before (it is ordered by when an item was finished).</summary>
    private static (long At, long Id) After(string cursor)
    {
        if (cursor.Length == 0) return (0, 0);
        var parts = cursor.Split('-');
        return cursor.Length <= 40 && parts.Length == 2 && long.TryParse(parts[0], NumberStyles.None, CultureInfo.InvariantCulture, out var at)
            && long.TryParse(parts[1], NumberStyles.None, CultureInfo.InvariantCulture, out var id) && id > 0 ? (at, id) : throw new ArgumentException(BadCursor, nameof(cursor));
    }

    /// <summary>
    /// GST-8: the reports <paramref name="identity"/> sent, newest first: the open ones, or the finished ones. An item
    /// carries the guest's own note and time, the status, how it ended and the admin's reply; never who else reported
    /// it, how many did, or which admin handled it.
    /// </summary>
    public JsonObject Mine(string identity, bool archived, int limit, string cursor)
    {
        ArgumentNullException.ThrowIfNull(identity); ArgumentNullException.ThrowIfNull(cursor);
        limit = Math.Clamp(limit, 1, MaxPage);
        var before = Before(cursor);
        var rows = database.Read(DatabaseFile.Catalog, catalog => catalog.Query("""
            SELECT g.id,g.kind,g.entry_id,g.chapter_id,g.status,g.entry_title,g.chapter_label,g.resolution,g.resolution_note,g.resolved_at,
                   r.id AS row_id,r.note,r.created_at AS sent
            FROM guest_report_reporters r JOIN guest_reports g ON g.id=r.report_id
            WHERE r.reporter_key=$key AND (($open=1 AND g.status='pending') OR ($open=0 AND g.status<>'pending')) AND ($before=0 OR r.id<$before)
            ORDER BY r.id DESC LIMIT $limit
            """, ("$key", identity), ("$open", archived ? 0 : 1), ("$before", before), ("$limit", limit + 1)));
        var page = rows.Take(limit).ToArray();
        var more = rows.Count > limit;
        return new JsonObject
        {
            ["items"] = new JsonArray(page.Select(row => (JsonNode)new JsonObject
            {
                ["type"] = "report", ["id"] = row.Integer("id"), ["kind"] = row.Text("kind"), ["status"] = row.Text("status"), ["sent"] = row.Integer("sent"),
                ["entry"] = new JsonObject { ["id"] = row.Integer("entry_id"), ["title"] = row.Text("entry_title") },
                ["chapter"] = row.Text("kind") == KindChapter ? new JsonObject { ["id"] = row.Integer("chapter_id"), ["label"] = row.Text("chapter_label") } : null,
                ["note"] = row.Text("note"),
                ["finished"] = row.Integer("resolved_at") > 0 ? row.Integer("resolved_at") : null,
                ["outcome"] = row.Text("resolution").Length > 0 ? row.Text("resolution") : null,
                ["reply"] = row.Text("resolution_note"),
            }).ToArray()),
            ["next_cursor"] = more ? page[^1].Integer("row_id").ToString(CultureInfo.InvariantCulture) : null,
            ["has_more"] = more,
        };
    }

    // ---- the admins' side ----------------------------------------------------------------------------------------------

    private sealed record Place(long EntryId, long ChapterId, bool Attached);

    /// <summary>The entry an open item is about now: its own (through merges), or after a rebuild the one entry that holds
    /// the source records it was reported with. 0: gone, or not clear.</summary>
    private static long Current(DatabaseSession catalog, DatabaseRow row)
    {
        var canonical = PortableIdentityResolver.Canonical(catalog, row.Integer("entry_id"));
        if (Exists(catalog, canonical)) return canonical;
        string[] keys;
        try { keys = JsonSerializer.Deserialize<string[]>(row.Text("records_json", "[]")) ?? []; }
        catch (JsonException) { return 0; }
        var found = new HashSet<long>();
        foreach (var key in keys.Take(50))
        {
            var split = key.LastIndexOf(':');
            if (split <= 0 || !long.TryParse(key.AsSpan(split + 1), NumberStyles.None, CultureInfo.InvariantCulture, out var manga)) continue;
            foreach (var record in catalog.Query("""
                SELECT entry_id FROM source_matches WHERE source_id=$source AND source_manga_id=$manga AND active=1
                UNION SELECT entry_id FROM source_variants WHERE source_id=$source AND source_manga_id=$manga AND active=1
                """, ("$source", key[..split]), ("$manga", manga)))
            {
                var entry = PortableIdentityResolver.Canonical(catalog, record.Integer("entry_id"));
                if (Exists(catalog, entry)) found.Add(entry);
            }
        }
        return found.Count == 1 ? found.Single() : 0;
    }

    /// <summary>
    /// Where the open items among <paramref name="rows"/> are now. An item whose target moved (a merge, a rebuilt
    /// catalogue) is written to its new place when the catalogue's writer is free; when another open item is already
    /// there the two become one (its reporters join, <paramref name="merged"/> names it). An item whose target is gone
    /// is left exactly as it is.
    /// </summary>
    private Dictionary<long, Place> Attach(IReadOnlyList<DatabaseRow> rows, out HashSet<long> merged)
    {
        var places = new Dictionary<long, Place>();
        var gone = merged = [];
        var open = rows.Where(row => row.Text("status") == Pending).ToArray();
        if (open.Length == 0) return places;
        var chapterIds = open.Where(row => row.Text("kind") == KindChapter).Select(row => row.Integer("chapter_id")).Distinct().ToArray();
        var owners = new Dictionary<long, long>();
        if (chapterIds.Length > 0)
            database.Read(DatabaseFile.Origins, origins =>
            {
                foreach (var id in chapterIds)
                    if (origins.Query("SELECT entry_id FROM virtual_chapters WHERE id=$id", ("$id", id)).FirstOrDefault() is { } chapter) owners[id] = chapter.Integer("entry_id");
                return 0;
            });
        var astray = new List<(DatabaseRow Row, long Entry)>();
        database.Read(DatabaseFile.Catalog, catalog =>
        {
            foreach (var row in open)
            {
                var entry = Current(catalog, row);
                var chapter = row.Integer("chapter_id");
                if (entry == 0) places[row.Integer("id")] = new(row.Integer("entry_id"), chapter, false);
                else if (row.Text("kind") == KindChapter && !(owners.TryGetValue(chapter, out var owner) && PortableIdentityResolver.Canonical(catalog, owner) == entry)) astray.Add((row, entry));
                else places[row.Integer("id")] = new(entry, chapter, true);
            }
            return 0;
        });
        if (astray.Count > 0)
            database.Read(DatabaseFile.Origins, origins =>
            {
                foreach (var (row, entry) in astray)
                {
                    var key = row.Text("chapter_key");
                    var chapter = key.Length == 0 ? null : origins.Query("SELECT id FROM virtual_chapters WHERE entry_id=$entry AND chapter_key=$key", ("$entry", entry), ("$key", key)).FirstOrDefault();
                    places[row.Integer("id")] = chapter is null ? new(row.Integer("entry_id"), row.Integer("chapter_id"), false) : new(entry, chapter.Integer("id"), true);
                }
                return 0;
            });
        var moved = open.Where(row => places[row.Integer("id")] is { Attached: true } place && (place.EntryId != row.Integer("entry_id") || place.ChapterId != row.Integer("chapter_id"))).ToArray();
        if (moved.Length == 0) return places;
        try
        {
            using var wait = new CancellationTokenSource(WriterWait);
            database.Write(DatabaseFile.Catalog, catalog =>
            {
                foreach (var row in moved)
                {
                    var id = row.Integer("id"); var place = places[id];
                    // Only what was read: an item that was finished or moved by another request meanwhile is left alone.
                    if (catalog.Scalar("SELECT 1 FROM " + Table + " WHERE id=$id AND status=$pending AND entry_id=$entry AND chapter_id=$chapter",
                            ("$id", id), ("$pending", Pending), ("$entry", row.Integer("entry_id")), ("$chapter", row.Integer("chapter_id"))) is null) continue;
                    var key = OpenKey(row.Text("kind"), place.EntryId, place.ChapterId);
                    if (catalog.Query("SELECT id FROM " + Table + " WHERE open_key=$key AND id<>$id", ("$key", key), ("$id", id)).FirstOrDefault() is { } other)
                    {
                        catalog.Execute("INSERT OR IGNORE INTO " + ReporterTable + "(report_id,reporter_key,reporter_name,note,created_at) SELECT $other,reporter_key,reporter_name,note,created_at FROM "
                            + ReporterTable + " WHERE report_id=$id", ("$other", other.Integer("id")), ("$id", id));
                        catalog.Execute("DELETE FROM " + ReporterTable + " WHERE report_id=$id", ("$id", id));
                        catalog.Execute("DELETE FROM " + Table + " WHERE id=$id", ("$id", id));
                        gone.Add(id);
                    }
                    else catalog.Execute("UPDATE " + Table + " SET entry_id=$entry,chapter_id=$chapter,open_key=$key WHERE id=$id", ("$entry", place.EntryId), ("$chapter", place.ChapterId), ("$key", key), ("$id", id));
                }
                return 0;
            }, wait.Token);
        }
        // The catalogue is busy: the items are shown at their new place now and written there by a later read.
        catch (OperationCanceledException) { }
        return places;
    }

    private static JsonObject Item(DatabaseRow row, Place? place, long reporters, IEnumerable<string> names, long declinedBefore)
    {
        var open = row.Text("status") == Pending;
        var chapter = row.Text("kind") == KindChapter;
        return new JsonObject
        {
            ["id"] = row.Integer("id"), ["kind"] = row.Text("kind"), ["status"] = row.Text("status"),
            // For an open item: whether the entry (and chapter) still exist. A finished item is history and is not looked up.
            ["target"] = !open ? "archived" : place is { Attached: true } ? "ok" : "gone",
            ["entry"] = new JsonObject { ["id"] = place?.EntryId ?? row.Integer("entry_id"), ["title"] = row.Text("entry_title") },
            ["chapter"] = chapter ? new JsonObject { ["id"] = place?.ChapterId ?? row.Integer("chapter_id"), ["label"] = row.Text("chapter_label") } : null,
            ["reporters"] = reporters, ["reporter_names"] = new JsonArray(names.Select(name => (JsonNode?)JsonValue.Create(name)).ToArray()),
            ["created"] = row.Integer("created_at"), ["updated"] = row.Integer("updated_at"),
            ["declined_before"] = declinedBefore,
            ["finished"] = open ? null : new JsonObject
            {
                ["at"] = row.Integer("resolved_at"), ["by"] = row.Text("resolved_by"), ["outcome"] = row.Text("resolution"), ["reply"] = row.Text("resolution_note"),
            },
        };
    }

    private JsonObject Described(DatabaseSession catalog, DatabaseRow row, Place? place)
    {
        var id = row.Integer("id");
        var reporters = Number(catalog.Scalar("SELECT COUNT(*) FROM " + ReporterTable + " WHERE report_id=$id", ("$id", id)));
        var names = catalog.Query("SELECT reporter_name FROM " + ReporterTable + " WHERE report_id=$id ORDER BY id LIMIT 10", ("$id", id)).Select(reporter => reporter.Text("reporter_name"));
        var declined = row.Text("status") != Pending ? 0 : Number(catalog.Scalar("SELECT COUNT(*) FROM " + Table + " WHERE status=$declined AND kind=$kind AND entry_id=$entry AND chapter_id=$chapter",
            ("$declined", Declined), ("$kind", row.Text("kind")), ("$entry", place?.EntryId ?? row.Integer("entry_id")), ("$chapter", place?.ChapterId ?? row.Integer("chapter_id"))));
        return Item(row, place, reporters, names.ToArray(), declined);
    }

    /// <summary>
    /// The admins' list: the open items, newest first, or the archive, finished last first. An item names the entry and chapter, how many
    /// guests reported it and the first ten of them; <c>target</c> says whether an open item's entry and chapter still
    /// exist ("gone": it can only be dismissed). <c>open</c> and <c>archived</c> are the totals.
    /// </summary>
    public JsonObject List(bool archived, int limit, string cursor)
    {
        ArgumentNullException.ThrowIfNull(cursor);
        limit = Math.Clamp(limit, 1, MaxPage);
        var before = archived ? 0 : Before(cursor);
        var after = archived ? After(cursor) : (At: 0L, Id: 0L);
        var rows = database.Read(DatabaseFile.Catalog, catalog => archived
            ? catalog.Query("SELECT * FROM " + Table + " WHERE status<>'pending' AND ($id=0 OR resolved_at<$at OR (resolved_at=$at AND id<$id)) ORDER BY resolved_at DESC,id DESC LIMIT $limit",
                ("$at", after.At), ("$id", after.Id), ("$limit", limit + 1))
            : catalog.Query("SELECT * FROM " + Table + " WHERE status='pending' AND ($before=0 OR id<$before) ORDER BY id DESC LIMIT $limit", ("$before", before), ("$limit", limit + 1)));
        var page = rows.Take(limit).ToArray();
        var more = rows.Count > limit;
        var last = more ? page[^1] : null;
        var places = Attach(page, out var merged);
        return database.Read(DatabaseFile.Catalog, catalog => new JsonObject
        {
            ["items"] = new JsonArray(page.Where(row => !merged.Contains(row.Integer("id"))).Select(row => (JsonNode)Described(catalog, row, places.GetValueOrDefault(row.Integer("id")))).ToArray()),
            ["next_cursor"] = last is null ? null : archived ? string.Create(CultureInfo.InvariantCulture, $"{last.Integer("resolved_at")}-{last.Integer("id")}") : last.Integer("id").ToString(CultureInfo.InvariantCulture),
            ["has_more"] = more,
            ["open"] = Number(catalog.Scalar("SELECT COUNT(*) FROM " + Table + " WHERE status='pending'")),
            ["archived"] = Number(catalog.Scalar("SELECT COUNT(*) FROM " + Table + " WHERE status<>'pending'")),
        });
    }

    private DatabaseRow? Row(long id) => database.Read(DatabaseFile.Catalog, catalog => catalog.Query("SELECT * FROM " + Table + " WHERE id=$id", ("$id", id)).FirstOrDefault());

    /// <summary>
    /// One item for the admins' page: the list item, every reporter with their note (plain text, never trusted), and for
    /// an open item whose target exists what a confirmation can name: the source copies of the reported chapter
    /// (<c>candidates</c>, for "reject the chapter source") or the source records of the entry (<c>records</c>, for
    /// "split the entry"). Null: no such report.
    /// </summary>
    public JsonObject? Get(long id)
    {
        if (Row(id) is not { } row) return null;
        var place = Attach([row], out var merged).GetValueOrDefault(id);
        if (merged.Contains(id)) return null;
        var item = database.Read(DatabaseFile.Catalog, catalog =>
        {
            var described = Described(catalog, row, place);
            described["reports"] = new JsonArray(catalog.Query("SELECT reporter_key,reporter_name,note,created_at FROM " + ReporterTable + " WHERE report_id=$id ORDER BY id LIMIT $limit",
                ("$id", id), ("$limit", MaxReportersPerItem)).Select(reporter => (JsonNode)new JsonObject
            {
                ["identity"] = reporter.Text("reporter_key"), ["name"] = reporter.Text("reporter_name"), ["note"] = reporter.Text("note"), ["sent"] = reporter.Integer("created_at"),
            }).ToArray());
            if (place is { Attached: true })
                described["records"] = new JsonArray(catalog.Query("""
                    SELECT m.source_id,m.source_manga_id,m.source_title,m.match_type,m.locked,COALESCE(s.name,'') AS source_name FROM source_matches m LEFT JOIN source_config s ON s.source_id=m.source_id WHERE m.entry_id=$id AND m.active=1
                    UNION ALL SELECT v.source_id,v.source_manga_id,v.source_title,v.match_type,v.locked,COALESCE(s.name,'') FROM source_variants v LEFT JOIN source_config s ON s.source_id=v.source_id WHERE v.entry_id=$id AND v.active=1
                    LIMIT 200
                    """, ("$id", place.EntryId)).Select(record => (JsonNode)new JsonObject
                {
                    ["source_id"] = record.Text("source_id"), ["source_manga_id"] = record.Integer("source_manga_id"), ["source_name"] = record.Text("source_name"),
                    ["title"] = record.Text("source_title"), ["match_type"] = record.Text("match_type"), ["locked"] = record.Flag("locked"),
                }).ToArray());
            return described;
        });
        if (place is { Attached: true } && row.Text("kind") == KindChapter)
            item["candidates"] = database.Read(DatabaseFile.Origins, origins => new JsonArray(origins.Query("""
                SELECT c.id,c.source_id,c.source_name,c.name,c.scanlator,c.active,
                       EXISTS(SELECT 1 FROM chapter_candidate_rejections r WHERE r.source_id=c.source_id AND r.source_chapter_id=c.source_chapter_id) AS rejected,
                       EXISTS(SELECT 1 FROM served_origin o WHERE o.virtual_chapter_id=c.virtual_chapter_id AND o.candidate_id=c.id) AS served
                FROM chapter_candidates c WHERE c.virtual_chapter_id=$id ORDER BY c.id LIMIT 200
                """, ("$id", place.ChapterId)).Select(candidate => (JsonNode)new JsonObject
            {
                ["id"] = candidate.Integer("id"), ["source_id"] = candidate.Text("source_id"), ["source_name"] = candidate.Text("source_name"), ["name"] = candidate.Text("name"),
                ["scanlator"] = candidate.Text("scanlator"), ["active"] = candidate.Flag("active"), ["rejected"] = candidate.Flag("rejected"), ["served"] = candidate.Flag("served"),
            }).ToArray()));
        return item;
    }

    /// <summary>What a confirmation or dismissal acts on: the item's status and where its target is now. Null: no such report.</summary>
    public GuestReportTarget? Target(long id)
    {
        if (Row(id) is not { } row) return null;
        var place = Attach([row], out var merged).GetValueOrDefault(id);
        if (merged.Contains(id)) return null;
        var reporters = (int)Number(database.Read(DatabaseFile.Catalog, catalog => catalog.Scalar("SELECT COUNT(*) FROM " + ReporterTable + " WHERE report_id=$id", ("$id", id))));
        return new(id, row.Text("kind"), row.Text("status"), place?.EntryId ?? row.Integer("entry_id"), place?.ChapterId ?? row.Integer("chapter_id"), place is { Attached: true }, reporters, row.Text("resolved_by"));
    }

    /// <summary>
    /// Whether rejecting chapter candidate <paramref name="candidateId"/> is a fix for <paramref name="target"/>: the
    /// candidate is a source copy of the reported chapter (for an entry report: of a chapter of the reported entry) and
    /// is not rejected already. Null: yes. Otherwise why not.
    /// </summary>
    public string? CandidateProblem(GuestReportTarget target, long candidateId)
    {
        ArgumentNullException.ThrowIfNull(target);
        var candidate = database.Read(DatabaseFile.Origins, origins => origins.Query("""
            SELECT c.virtual_chapter_id,v.entry_id,
                   EXISTS(SELECT 1 FROM chapter_candidate_rejections r WHERE r.source_id=c.source_id AND r.source_chapter_id=c.source_chapter_id) AS rejected
            FROM chapter_candidates c JOIN virtual_chapters v ON v.id=c.virtual_chapter_id WHERE c.id=$id
            """, ("$id", candidateId)).FirstOrDefault());
        if (candidate is null) return "This source copy of the chapter no longer exists. Reload the report.";
        if (target.Kind == KindChapter && candidate.Integer("virtual_chapter_id") != target.ChapterId) return "This source copy does not belong to the reported chapter.";
        if (database.Read(DatabaseFile.Catalog, catalog => PortableIdentityResolver.Canonical(catalog, candidate.Integer("entry_id"))) != target.EntryId) return "This source copy does not belong to the reported entry.";
        return candidate.Flag("rejected") ? "This source copy is rejected already. If that fixed it, mark the report as fixed." : null;
    }

    /// <summary>
    /// Finishes an open item: it leaves the open list (its target can be reported anew) and joins the archive, which is
    /// then cut to its bounds. Only this row changes; nothing in the catalogue. False: the item was not open any more
    /// (another admin was first), and nothing changed.
    /// </summary>
    public bool Finish(long id, string status, string resolution, string by, string? reply)
    {
        if (status is not (Fixed or Declined)) throw new ArgumentOutOfRangeException(nameof(status));
        var now = Now();
        return database.Write(DatabaseFile.Catalog, catalog =>
        {
            if (catalog.Execute("UPDATE " + Table + " SET status=$status,open_key=NULL,resolved_at=$now,resolved_by=$by,resolution=$resolution,resolution_note=$reply WHERE id=$id AND status=$pending",
                    ("$status", status), ("$now", now), ("$by", Cut(Plain(by, lines: false), 64)), ("$resolution", resolution), ("$reply", Cut(Plain(reply, lines: true), MaxNoteLength)),
                    ("$id", id), ("$pending", Pending)) != 1) return false;
            // The archive stays short: the newest ArchiveItems finished items, none older than ArchiveDays.
            const string old = " FROM " + Table + " WHERE status<>'pending' AND (resolved_at<$cutoff OR id IN (SELECT id FROM " + Table + " WHERE status<>'pending' ORDER BY resolved_at DESC,id DESC LIMIT -1 OFFSET $keep))";
            (string, object?)[] bounds = [("$cutoff", now - ArchiveDays * 86400L), ("$keep", ArchiveItems)];
            catalog.Execute("DELETE FROM " + ReporterTable + " WHERE report_id IN (SELECT id" + old + ")", bounds);
            catalog.Execute("DELETE" + old, bounds);
            return true;
        });
    }
}

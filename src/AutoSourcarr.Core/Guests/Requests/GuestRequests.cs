using System.Collections.Concurrent;
using System.Globalization;
using System.Text.Json;
using System.Text.Json.Nodes;
using AutoSourcarr.Core.Imports;
using AutoSourcarr.Core.Matching;
using AutoSourcarr.Core.Matching.Decisions;
using AutoSourcarr.Core.Persistence;
using AutoSourcarr.Core.Unicode;

namespace AutoSourcarr.Core.Guests.Requests;

/// <summary>Requests are switched off (GUEST_REQUESTS); answered 409.</summary>
public sealed class GuestRequestsOffException() : InvalidOperationException("Requests are switched off on this AutoSourcarr (GUEST_REQUESTS).");

/// <summary>The database was busy for longer than a guest request may wait; nothing was stored (answered 503, retry).</summary>
public sealed class GuestRequestsBusyException() : InvalidOperationException("AutoSourcarr is busy; nothing was requested. Try again in a moment.");

/// <summary>What became of one title a guest sent. <see cref="State"/>: requested (a new request), joined (added to
/// somebody's open request), already (the guest's own open request), available (in the library through an earlier
/// request), declined (an admin declined it for this guest; it is not queued again), over-limit, queue-full or invalid.</summary>
/// <param name="Status">The status of the request the title belongs to now (empty when there is none).</param>
public sealed record GuestRequestOutcome(string Title, string State, long? RequestId = null, string Note = "", string Status = "");

/// <param name="Limit">The guest's limit in force (0 = none), over <paramref name="LimitDays"/> days; <paramref name="Used"/> after this submit.</param>
/// <param name="AutoApprove">Requests of this submit that skip the queue (the guest is auto-approved); the caller approves them after the guest's write.</param>
public sealed record GuestSubmitResult(IReadOnlyList<GuestRequestOutcome> Outcomes, int Limit, int LimitDays, int Used, IReadOnlyList<long> AutoApprove);

/// <summary>
/// 0.6.2 (GST-3, GST-4): guest requests, like Overseerr for Sonarr. A guest's backup or title list becomes requests and
/// nothing else: no search, no source work, no import run. An admin approves or declines; an approval hands the titles
/// to the one existing import path (<see cref="ImportRuns.AcceptUpload"/>) with the admin as actor, and the import
/// accepts a title only through its own automatic gate (hard rule 2) or the admin's Match in the Imports review.
/// <list type="bullet">
/// <item>One open request per title (by normalized title): a second guest joins it and is listed as a requester.</item>
/// <item>A declined request stays declined for its requesters: the same guest asking again is answered "declined" and
/// nothing is queued. Another guest may ask (a new request).</item>
/// <item>Limit: titles per guest in a rolling window, counted in the same write that stores them.</item>
/// <item>Auto-approve: the request skips the admin queue and goes straight to the import, which decides each title by
/// the same gate as for an admin's import; what the gate does not pass waits for an admin in the Imports review.</item>
/// <item>A local timeout or a failed row never declines or completes a request (hard rule 3): it stays approved.</item>
/// </list>
/// Nothing here writes a subscription, a match or an import decision itself (hard rule 1).
/// </summary>
public sealed class GuestRequests : IGuestOwnItems
{
    public const string Pending = "pending", Approved = "approved", Completed = "completed", Declined = "declined";
    public static readonly IReadOnlyList<string> Statuses = [Pending, Approved, Completed, Declined];
    /// <summary>Rows of one submit that are looked at; a longer backup is refused whole, in plain words.</summary>
    public const int MaxRowsPerSubmit = 5000;
    /// <summary>Open (pending or approved) requests kept at once; past it new titles are answered "queue-full".</summary>
    public const int MaxOpen = 10_000;
    /// <summary>Requests one approval hands to one import run.</summary>
    public const int MaxBatch = 500;
    /// <summary>0.6.2 (GST-8): finished (completed or declined) requests that are kept: the newest <see cref="ArchiveItems"/>
    /// of the last <see cref="ArchiveDays"/> days, as for reports. See <see cref="Prune"/> for what is never removed.</summary>
    public const int ArchiveItems = 2000, ArchiveDays = 180;
    /// <summary>The largest page of <see cref="Mine(string, bool, int, string)"/>.</summary>
    public const int MaxPage = 100;
    public const string DetailQueued = "Approved; the import is queued.", DetailRunning = "Approved; the import is working on it.",
        DetailReview = "Approved; it was not matched automatically, so an admin decides under Imports.",
        DetailCleared = "Approved, but its import run was cleared from the history before it finished; an admin can approve it again.",
        NoteSkipped = "Skipped in the import review.";

    private readonly SqliteDatabase _database;
    private readonly ImportRuns? _imports;
    private readonly Func<DateTimeOffset> _clock;
    private readonly ConcurrentDictionary<string, byte> _tracked = new(StringComparer.Ordinal), _dirty = new(StringComparer.Ordinal);
    private int _syncing;
    private Task _sync = Task.CompletedTask;

    public GuestRequests(SqliteDatabase database, ImportRuns? imports, Func<DateTimeOffset>? clock = null)
    {
        ArgumentNullException.ThrowIfNull(database);
        _database = database; _imports = imports; _clock = clock ?? (() => DateTimeOffset.UtcNow);
    }

    /// <summary>The request settings in force, read at every use.</summary>
    public Func<GuestRequestOptions> Options { get; init; } = () => GuestRequestOptions.Default;
    /// <summary>Raised after a change (the live topic <c>requests</c>; it carries no title and no name).</summary>
    public Action? Changed { get; set; }
    /// <summary>A notification for the admins: the kind id and its text (the notification hub; null = none).</summary>
    public Action<string, string>? Notify { get; set; }
    public Action<string>? Log { get; set; }
    /// <summary>How long a guest's write waits for the database's writer turn. It is called under the account lock
    /// (<c>AccountStore.WhileGuest</c>), so it must not wait behind a long write: past this it answers "busy".</summary>
    public TimeSpan WriteWait { get; init; } = TimeSpan.FromSeconds(3);
    /// <summary>Import changes of one run are looked at once per this time.</summary>
    public TimeSpan SyncDelay { get; init; } = TimeSpan.FromMilliseconds(400);

    private long Now() => _clock().ToUnixTimeSeconds();
    private T Read<T>(Func<DatabaseSession, T> operation) => _database.Read(DatabaseFile.Catalog, operation);
    private T Write<T>(Func<DatabaseSession, T> operation) => _database.Write(DatabaseFile.Catalog, operation);
    private static long Number(object? value) => value is null or DBNull ? 0 : Convert.ToInt64(value, CultureInfo.InvariantCulture);
    private static string Ids(IEnumerable<long> ids) => JsonSerializer.Serialize(ids.ToArray());

    // ---- what a guest sends --------------------------------------------------------------------------------------------

    /// <summary>
    /// One backup row or typed title as a request row: only the fields the import reads, cleaned and bounded (a guest's
    /// file must not fill the database), without the cover address. Null: no usable title, or not a library entry of the
    /// backup (favorite false).
    /// </summary>
    public static JsonObject? Clean(JsonObject row)
    {
        ArgumentNullException.ThrowIfNull(row);
        if (row["favorite"] is JsonValue favorite && favorite.TryGetValue<bool>(out var member) && !member) return null;
        static string Text(JsonNode? node, int runes)
        {
            if (node is not JsonValue value || !value.TryGetValue<string>(out var text)) return "";
            var clean = new string(text.Where(character => !char.IsControl(character) || character is '\n').ToArray()).Trim();
            return UnicodeCaseFold.Truncate(clean, runes);
        }
        var title = Text(row["title"], 300).ReplaceLineEndings(" ");
        if (title.Length == 0 || TextMatcher.NormalizeTitle(title).Length == 0) return null;
        var genres = (row["genre"] as JsonArray ?? []).Select(genre => Text(genre, 100).ReplaceLineEndings(" ")).Where(genre => genre.Length > 0).Take(50).ToArray();
        // 0.6.2 (security read 58, hard rule 2): the import reads "Alternative titles: ..." in a description as titles of
        // the row (ImportRuns.EvidenceTitles) and measures them against the title floor. In a request that text is the
        // guest's: a request shown as "A" with the alias "B" and B's author was matched to B automatically, although
        // its own title is nowhere near the floor. A description that names alternative titles is therefore not kept;
        // the request is then matched by its own title (with the creator), or waits in the Imports review.
        var description = Text(row["description"], 4000);
        if (TextMatcher.ExtractAltTitles(description).Count > 0) description = "";
        return new JsonObject
        {
            ["title"] = title, ["author"] = Text(row["author"], 300).ReplaceLineEndings(" "), ["artist"] = Text(row["artist"], 300).ReplaceLineEndings(" "),
            ["description"] = description, ["genre"] = new JsonArray(genres.Select(genre => (JsonNode?)JsonValue.Create(genre)).ToArray()),
            ["status"] = row["status"] is JsonValue status && status.GetValueKind() == JsonValueKind.Number && status.TryGetValue<int>(out var state) && state > 0 ? state : 0,
        };
    }

    /// <summary>
    /// Stores a guest's titles as requests, in ONE write: the settings in force, the limit count, the merge with open
    /// requests and the inserts are decided together, so two submits of one guest cannot both pass the limit. Starts
    /// nothing: no search, no source request, no import. Call it inside <c>AccountStore.WhileGuest</c>: the guest's
    /// credential is then asked again together with this write.
    /// </summary>
    /// <exception cref="GuestRequestsOffException">GUEST_REQUESTS is off.</exception>
    /// <exception cref="GuestRequestsBusyException">The database did not give its writer turn in <see cref="WriteWait"/>.</exception>
    /// <exception cref="ArgumentException">More than <see cref="MaxRowsPerSubmit"/> rows.</exception>
    public GuestSubmitResult Submit(GuestRequester requester, IReadOnlyList<JsonObject> rows, string origin = "title")
    {
        ArgumentNullException.ThrowIfNull(requester); ArgumentNullException.ThrowIfNull(rows);
        if (requester.Key.Length == 0) throw new ArgumentException("A request needs to know who sent it.", nameof(requester));
        var options = Options();
        if (!options.Enabled) throw new GuestRequestsOffException();
        if (rows.Count > MaxRowsPerSubmit)
            throw new ArgumentException("This backup has more than " + MaxRowsPerSubmit.ToString(CultureInfo.InvariantCulture) + " titles. Ask an admin to import it.");
        var limit = options.LimitFor(requester); var automatic = options.AutoApproved(requester);
        var now = Now(); var cutoff = now - options.LimitDays * 86400L;
        var name = UnicodeCaseFold.Truncate(requester.Name.Trim().Length > 0 ? requester.Name.Trim() : requester.Key, 100);
        var outcomes = new List<GuestRequestOutcome>(rows.Count); var approve = new List<long>(); var created = new List<string>();
        var used = 0;
        using var wait = new CancellationTokenSource(WriteWait);
        try
        {
            _database.Write(DatabaseFile.Catalog, c =>
            {
                // 0.6.2: requests and live searches are one count, read in this write (a search is refused at the same number).
                used = (int)Math.Min(int.MaxValue, Counted(c, requester.Key, cutoff));
                var open = Number(c.Scalar("SELECT COUNT(*) FROM guest_requests WHERE status IN ('pending','approved')"));
                var seen = new HashSet<string>(StringComparer.Ordinal);
                foreach (var sent in rows)
                {
                    // Not a library entry of the guest's backup: not asked for. No usable title: counted as invalid.
                    if (sent["favorite"] is JsonValue favorite && favorite.TryGetValue<bool>(out var member) && !member) continue;
                    if (Clean(sent) is not { } row) { outcomes.Add(new("", "invalid")); continue; }
                    var title = row["title"]!.GetValue<string>(); var key = TextMatcher.NormalizeTitle(title);
                    if (!seen.Add(key)) continue;
                    var known = c.Query("""
                        SELECT r.id,r.status,r.note,
                          (SELECT 1 FROM guest_request_requesters q WHERE q.request_id=r.id AND q.requester_key=$who) AS mine,
                          (SELECT 1 FROM entries e WHERE e.id=r.entry_id) AS entry
                        FROM guest_requests r WHERE r.title_key=$key ORDER BY r.id DESC
                        """, ("$key", key), ("$who", requester.Key));
                    // In the library through an earlier request (and its entry still exists): nothing to ask for.
                    if (known.FirstOrDefault(item => item.Text("status") == Completed && item["entry"] is long) is { } done)
                    {
                        if (done["mine"] is not long) Join(c, done.Integer("id"), requester.Key, name, now, counted: false);
                        outcomes.Add(new(title, "available", done.Integer("id"), Status: Completed));
                        continue;
                    }
                    var active = known.FirstOrDefault(item => item.Text("status") is Pending or Approved);
                    if (active?["mine"] is long) { outcomes.Add(new(title, "already", active.Integer("id"), Status: active.Text("status"))); continue; }
                    // Declined for this guest: it stays declined and is not queued again, whoever else asks.
                    if (known.FirstOrDefault(item => item.Text("status") == Declined && item["mine"] is long) is { } refused)
                    {
                        outcomes.Add(new(title, "declined", refused.Integer("id"), refused.Text("note"), Declined));
                        continue;
                    }
                    if (limit > 0 && used >= limit) { outcomes.Add(new(title, "over-limit")); continue; }
                    if (active is not null)
                    {
                        Join(c, active.Integer("id"), requester.Key, name, now, counted: true);
                        used++;
                        outcomes.Add(new(title, "joined", active.Integer("id"), Status: active.Text("status")));
                        if (automatic && active.Text("status") == Pending)
                        {
                            // The pending request holds the row of the guest who asked first, who is not trusted with an
                            // automatic approval. What is approved automatically is the auto-approved guest's own row:
                            // it replaces the stored one in this write (same normalized title), and is named as its supplier.
                            c.Execute("UPDATE guest_requests SET title=$title,raw_json=$raw,payload_by=$who,updated_at=$now WHERE id=$id AND status='pending'",
                                ("$title", title), ("$raw", row.ToJsonString()), ("$who", requester.Key), ("$now", now), ("$id", active.Integer("id")));
                            approve.Add(active.Integer("id"));
                        }
                        continue;
                    }
                    if (open >= MaxOpen) { outcomes.Add(new(title, "queue-full")); continue; }
                    c.Execute("INSERT INTO guest_requests(title_key,title,status,origin,raw_json,payload_by,created_at,updated_at) VALUES($key,$title,'pending',$origin,$raw,$who,$now,$now)",
                        ("$key", key), ("$title", title), ("$origin", origin == "backup" ? "backup" : "title"), ("$raw", row.ToJsonString()), ("$who", requester.Key), ("$now", now));
                    var id = Number(c.Scalar("SELECT last_insert_rowid()"));
                    Join(c, id, requester.Key, name, now, counted: true);
                    used++; open++;
                    outcomes.Add(new(title, "requested", id, Status: Pending));
                    created.Add(title);
                    if (automatic) approve.Add(id);
                }
                return 0;
            }, wait.Token);
        }
        catch (OperationCanceledException) when (wait.IsCancellationRequested) { throw new GuestRequestsBusyException(); }
        if (outcomes.Any(outcome => outcome.State is "requested" or "joined" or "available")) Changed?.Invoke();
        if (created.Count > 0 && !automatic)
            // 0.6.2 (security read 58, finding 6): who and how many, never the titles. A title is free text a guest typed; in
            // the notification it went to Discord, a webhook, mail and push, where a link or a sentence in it reads as the
            // server's own words. The titles are on the Requests page. The same rule as the report notification.
            Notify?.Invoke(Notifications.NotificationKinds.RequestNew, "\"" + name + "\" asked for " + created.Count.ToString(CultureInfo.InvariantCulture) + (created.Count == 1 ? " title" : " titles")
                + ". Approve or decline under Requests.");
        return new(outcomes, limit, options.LimitDays, used, approve);
    }

    private static void Join(DatabaseSession c, long requestId, string who, string name, long now, bool counted)
    {
        c.Execute("INSERT INTO guest_request_requesters(request_id,requester_key,requester_name,requested_at,counted) VALUES($id,$who,$name,$now,$counted) ON CONFLICT(request_id,requester_key) DO NOTHING",
            ("$id", requestId), ("$who", who), ("$name", name), ("$now", now), ("$counted", counted ? 1 : 0));
        c.Execute("UPDATE guest_requests SET updated_at=$now WHERE id=$id", ("$now", now), ("$id", requestId));
    }

    /// <summary>0.6.2 (GST-4): what <paramref name="who"/> used of the request limit since <paramref name="cutoff"/>: the counted
    /// requests and the live source searches the guest started (find and merge). The one count behind the submit, the
    /// search and the allowance a guest is shown, so the three cannot disagree.</summary>
    private static long Counted(DatabaseSession c, string who, long cutoff) =>
        Number(c.Scalar("SELECT COALESCE(SUM(counted),0) FROM guest_request_requesters WHERE requester_key=$who AND requested_at>=$cutoff", ("$who", who), ("$cutoff", cutoff)))
        + FindMerge.GuestLiveSearch.Used(c, who, cutoff);

    /// <summary>0.6.2: the limit in force for <paramref name="requester"/> (0 = none), the days it is counted over and what is
    /// used of it, read in <paramref name="catalog"/>: a write that is open on the catalogue decides with these numbers
    /// and stores its row in the same step (the live search's count, <c>GuestLiveSearch.Charge</c>).</summary>
    public (int Limit, int Days, long Used) Used(DatabaseSession catalog, GuestRequester requester)
    {
        ArgumentNullException.ThrowIfNull(catalog); ArgumentNullException.ThrowIfNull(requester);
        var options = Options();
        return (options.LimitFor(requester), options.LimitDays, Counted(catalog, requester.Key, Now() - options.LimitDays * 86400L));
    }

    /// <summary>What a guest may still request: its limit in force (0 = none), the days it is counted over, what is used
    /// (requests and live searches) and whether its requests skip the queue.</summary>
    public JsonObject Allowance(GuestRequester requester)
    {
        ArgumentNullException.ThrowIfNull(requester);
        var options = Options();
        var limit = options.LimitFor(requester);
        var used = Read(c => Counted(c, requester.Key, Now() - options.LimitDays * 86400L));
        return new JsonObject
        {
            ["enabled"] = options.Enabled, ["limit"] = limit, ["days"] = options.LimitDays, ["used"] = used,
            ["remaining"] = limit == 0 ? null : Math.Max(0, limit - used), ["unlimited"] = limit == 0, ["auto_approve"] = options.AutoApproved(requester),
        };
    }

    // ---- reads ----------------------------------------------------------------------------------------------------------

    /// <summary>The section of "My requests and reports" (GET /api/v1/guest/mine) these items are answered in.</summary>
    public string Name => "requests";

    private const string BadCursor = "The page cursor is not valid; start again from the first page.";

    /// <summary>The cursor of <see cref="Mine(string, bool, int, string)"/>: "asked-id" of the last item of the page before.</summary>
    private static (long At, long Id) After(string cursor)
    {
        if (cursor.Length == 0) return (0, 0);
        var parts = cursor.Split('-');
        return cursor.Length <= 40 && parts.Length == 2 && long.TryParse(parts[0], NumberStyles.None, CultureInfo.InvariantCulture, out var at) && at > 0
            && long.TryParse(parts[1], NumberStyles.None, CultureInfo.InvariantCulture, out var id) && id > 0 ? (at, id) : throw new ArgumentException(BadCursor, nameof(cursor));
    }

    /// <summary>
    /// GST-8: one page of the requests <paramref name="identity"/> sent, newest first: the open ones (pending or
    /// approved), or with <paramref name="archived"/> the finished ones (completed or declined). An item has type
    /// "request", id, status, sent, the title, finished, the admin's reply to a decline, progress while approved and the
    /// entry once it is in the library; never who else asked or how many did, never which admin decided, never another
    /// guest's request. The same rows and the same rule as the guest's own list (<see cref="Mine(GuestRequester)"/>,
    /// the detailed view that also says how many others asked): only rows whose requester is this identity.
    /// </summary>
    /// <exception cref="ArgumentException">The cursor is not one of this source's.</exception>
    public JsonObject Mine(string identity, bool archived, int limit, string cursor)
    {
        ArgumentNullException.ThrowIfNull(identity); ArgumentNullException.ThrowIfNull(cursor);
        limit = Math.Clamp(limit, 1, MaxPage);
        var (at, last) = After(cursor);
        var rows = Read(c => c.Query("""
            SELECT r.id,r.title,r.status,r.note,r.detail,r.completed_at,r.decided_at,q.requested_at,
              (SELECT e.id FROM entries e WHERE e.id=r.entry_id) AS entry
            FROM guest_request_requesters q JOIN guest_requests r ON r.id=q.request_id
            WHERE q.requester_key=$who AND (($open=1 AND r.status IN ('pending','approved')) OR ($open=0 AND r.status IN ('completed','declined')))
              AND ($at=0 OR q.requested_at<$at OR (q.requested_at=$at AND r.id<$last))
            ORDER BY q.requested_at DESC, r.id DESC LIMIT $limit
            """, ("$who", identity), ("$open", archived ? 0 : 1), ("$at", at), ("$last", last), ("$limit", limit + 1)));
        var page = rows.Take(limit).ToArray();
        var more = rows.Count > limit;
        return new JsonObject
        {
            ["items"] = new JsonArray(page.Select(row => (JsonNode)new JsonObject
            {
                ["type"] = "request", ["id"] = row.Integer("id"), ["status"] = row.Text("status"), ["sent"] = row.Integer("requested_at"), ["title"] = row.Text("title"),
                ["finished"] = row.Text("status") == Completed ? row.Integer("completed_at") : row.Text("status") == Declined ? row.Integer("decided_at") : null,
                ["reply"] = row.Text("status") == Declined ? row.Text("note") : "", ["progress"] = row.Text("status") == Approved ? row.Text("detail") : "",
                ["entry_id"] = row.Text("status") == Completed && row["entry"] is long entry ? entry : null,
            }).ToArray()),
            ["next_cursor"] = more ? page[^1].Integer("requested_at").ToString(CultureInfo.InvariantCulture) + "-" + page[^1].Integer("id").ToString(CultureInfo.InvariantCulture) : null,
            ["has_more"] = more,
        };
    }

    /// <summary>
    /// Keeps the finished requests bounded, like the report archive: removes completed and declined requests that
    /// finished more than <see cref="ArchiveDays"/> days ago, and those beyond the newest <see cref="ArchiveItems"/>
    /// finished ones, with their requester rows. Never removed: an open (pending or approved) request, and a finished
    /// one that still counts toward somebody's limit (a counted requester row inside the limit window in force), so
    /// pruning never gives a guest more requests than the limit allows. What goes with a removed request: a declined
    /// one no longer answers "declined" (the guest can ask again and an admin decides again), and a completed one no
    /// longer answers "available" (a new request, which the import answers "existing"). Called after a request is
    /// finished and at the start. Returns how many requests were removed.
    /// </summary>
    public int Prune()
    {
        var now = Now();
        const string Finished = "CASE status WHEN 'completed' THEN completed_at ELSE decided_at END";
        const string Old = " FROM guest_requests WHERE status IN ('completed','declined')"
            + " AND NOT EXISTS (SELECT 1 FROM guest_request_requesters q WHERE q.request_id=guest_requests.id AND q.counted=1 AND q.requested_at>=$window)"
            + " AND (" + Finished + "<$cutoff OR id IN (SELECT id FROM guest_requests WHERE status IN ('completed','declined') ORDER BY " + Finished + " DESC,id DESC LIMIT -1 OFFSET $keep))";
        (string, object?)[] bounds = [("$window", now - Options().LimitDays * 86400L), ("$cutoff", now - ArchiveDays * 86400L), ("$keep", ArchiveItems)];
        var removed = Write(c =>
        {
            var ids = Ids(c.Query("SELECT id" + Old, bounds).Select(row => row.Integer("id")));
            c.Execute("DELETE FROM guest_request_requesters WHERE request_id IN (SELECT value FROM json_each($ids))", ("$ids", ids));
            return c.Execute("DELETE FROM guest_requests WHERE id IN (SELECT value FROM json_each($ids)) AND status IN ('completed','declined')", ("$ids", ids));
        });
        if (removed > 0) Changed?.Invoke();
        return removed;
    }

    /// <summary>As <see cref="Prune"/>, for the places where a failure of the clean-up must not fail what was just done.</summary>
    private void PruneQuietly()
    {
        try { Prune(); }
        catch (Exception error) when (error is not OutOfMemoryException) { try { Log?.Invoke("Old finished requests could not be removed (" + error.GetType().Name + "); the next finished request tries again."); } catch (Exception) { } }
    }

    /// <summary>
    /// A guest's own requests, newest first (at most 500): the title, the status, when it was asked and decided, an
    /// admin's note on a decline, the entry when it is in the library, and how many other guests asked for the same
    /// title; never who they are, never another guest's request.
    /// </summary>
    public JsonObject Mine(GuestRequester requester)
    {
        ArgumentNullException.ThrowIfNull(requester);
        var rows = Read(c => c.Query("""
            SELECT r.id,r.title,r.status,r.note,r.detail,r.updated_at,r.completed_at,r.decided_at,q.requested_at,
              (SELECT e.id FROM entries e WHERE e.id=r.entry_id) AS entry,
              (SELECT COUNT(*) FROM guest_request_requesters x WHERE x.request_id=r.id) AS requesters
            FROM guest_request_requesters q JOIN guest_requests r ON r.id=q.request_id
            WHERE q.requester_key=$who ORDER BY q.requested_at DESC, r.id DESC LIMIT 500
            """, ("$who", requester.Key)));
        return new JsonObject
        {
            ["requests"] = new JsonArray(rows.Select(row => (JsonNode)new JsonObject
            {
                ["id"] = row.Integer("id"), ["title"] = row.Text("title"), ["status"] = row.Text("status"), ["requested_at"] = row.Integer("requested_at"),
                ["updated_at"] = row.Integer("updated_at"), ["finished_at"] = row.Text("status") == Completed ? row.Integer("completed_at") : row.Text("status") == Declined ? row.Integer("decided_at") : null,
                ["note"] = row.Text("status") == Declined ? row.Text("note") : "", ["progress"] = row.Text("status") == Approved ? row.Text("detail") : "",
                ["entry_id"] = row.Text("status") == Completed && row["entry"] is long entry ? entry : null,
                ["other_requesters"] = Math.Max(0, row.Integer("requesters") - 1),
            }).ToArray()),
            ["allowance"] = Allowance(requester),
        };
    }

    /// <summary>The admin list: requests of one status (empty: the open ones, pending first), oldest first for open and
    /// newest first for finished ones, with every requester, and the count per status.</summary>
    public JsonObject List(string status = "", int limit = 200, int offset = 0)
    {
        status = (status ?? "").Trim().ToLowerInvariant();
        if (status.Length > 0 && status is not ("open" or "archived") && !Statuses.Contains(status)) throw new ArgumentException("Unknown request status; use open, archived, pending, approved, completed or declined.");
        var size = Math.Clamp(limit, 1, 500); var skip = Math.Max(0, offset);
        var open = status.Length == 0 || status == "open";
        return Read(c =>
        {
            const string Select = "SELECT r.*, (SELECT e.id FROM entries e WHERE e.id=r.entry_id) AS entry FROM guest_requests r WHERE ";
            var rows = open
                ? c.Query(Select + "r.status IN ('pending','approved') ORDER BY CASE r.status WHEN 'pending' THEN 0 ELSE 1 END, r.id LIMIT $limit OFFSET $offset", ("$limit", size + 1), ("$offset", skip))
                // "archived": everything finished (completed and declined), newest first; what Prune keeps bounded.
                : c.Query(Select + "(r.status=$status OR ($status='archived' AND r.status IN ('completed','declined'))) ORDER BY r.updated_at DESC, r.id DESC LIMIT $limit OFFSET $offset", ("$status", status), ("$limit", size + 1), ("$offset", skip));
            var page = rows.Take(size).ToArray();
            var who = c.Query("SELECT request_id,requester_key,requester_name,requested_at FROM guest_request_requesters WHERE request_id IN (SELECT value FROM json_each($ids)) ORDER BY requested_at,rowid",
                ("$ids", Ids(page.Select(row => row.Integer("id"))))).ToLookup(row => row.Integer("request_id"));
            var counts = new JsonObject();
            foreach (var name in Statuses) counts[name] = 0;
            foreach (var row in c.Query("SELECT status,COUNT(*) n FROM guest_requests GROUP BY status")) counts[row.Text("status")] = row.Integer("n");
            return new JsonObject
            {
                ["requests"] = new JsonArray(page.Select(row =>
                {
                    JsonObject raw;
                    try { raw = JsonNode.Parse(row.Text("raw_json", "{}")) as JsonObject ?? new JsonObject(); } catch (JsonException) { raw = new JsonObject(); }
                    string Raw(string key) => raw[key] is JsonValue value && value.TryGetValue<string>(out var text) ? text : "";
                    return (JsonNode)new JsonObject
                    {
                        ["id"] = row.Integer("id"), ["title"] = row.Text("title"), ["status"] = row.Text("status"), ["origin"] = row.Text("origin"),
                        ["created_at"] = row.Integer("created_at"), ["updated_at"] = row.Integer("updated_at"), ["decided_at"] = row.Integer("decided_at"),
                        ["decided_by"] = row.Text("decided_by"), ["note"] = row.Text("note"), ["auto_approved"] = row.Flag("auto_approved"),
                        ["import_id"] = row.Text("import_id"), ["import_position"] = row.Integer("import_position"), ["progress"] = row.Text("detail"),
                        ["entry_id"] = row["entry"] is long entry ? entry : null, ["completed_at"] = row.Integer("completed_at"),
                        // Everything an approval hands to the import (GuestRequestBackup.RowKeys), as stored: nothing acts unseen.
                        ["author"] = Raw("author"), ["artist"] = Raw("artist"), ["description"] = Raw("description"),
                        ["genre"] = raw["genre"] is JsonArray genres ? genres.DeepClone() : new JsonArray(), ["publication_status"] = raw["status"] is JsonValue code && code.TryGetValue<int>(out var publication) ? publication : 0,
                        ["supplied_by"] = row.Text("payload_by"),
                        ["requesters"] = new JsonArray(who[row.Integer("id")].Select(item => (JsonNode)new JsonObject
                        {
                            ["identity"] = item.Text("requester_key"), ["name"] = item.Text("requester_name"), ["requested_at"] = item.Integer("requested_at"),
                        }).ToArray()),
                    };
                }).ToArray()),
                ["counts"] = counts, ["status"] = open ? "open" : status, ["offset"] = skip, ["limit"] = size, ["has_more"] = rows.Count > size,
                ["archive"] = new JsonObject { ["items"] = ArchiveItems, ["days"] = ArchiveDays },
            };
        });
    }

    // ---- an admin decides -----------------------------------------------------------------------------------------------

    /// <summary>
    /// Approves pending requests: they are claimed in one write (so two approvals cannot both take a request) and handed
    /// to the import as one backup file through <see cref="ImportRuns.AcceptUpload"/> with <paramref name="actor"/>; from
    /// there on everything is the normal import. When the import cannot take them (no main library configured, the app
    /// stopping) the claim is taken back and the requests are pending again. Also takes an approved request whose import
    /// run was cleared from the history before it finished.
    /// </summary>
    /// <exception cref="ImportUnavailableException">This host has no import, or the import cannot start now.</exception>
    public JsonObject Approve(IReadOnlyCollection<long> ids, DecisionActor actor, string decidedBy, bool automatic = false)
    {
        // 0.6.2 (review of f86ee4b): an automatic approval has to say whose rows it approves (ApproveAutomatic).
        if (automatic) throw new ArgumentException("An automatic approval names the auto-approved guest: use ApproveAutomatic.", nameof(automatic));
        return Approve(ids, actor, decidedBy, null);
    }

    /// <summary>
    /// GST-3: the approval without an admin, for a guest named in GUEST_REQUEST_AUTO_APPROVE. Takes only pending
    /// requests whose stored row was supplied by this very guest (<c>payload_by</c>), and only while the guest is
    /// auto-approved by the settings in force now; everything else stays pending for an admin. So a row that another,
    /// not trusted guest wrote is never imported on the word of the trusted one. The actor of the import is "automatic".
    /// </summary>
    /// <param name="stands">0.6.2 (security read 58, finding 8): asked last, directly before the import is handed the
    /// rows: is the guest still a guest (<c>AccountStore.WhileGuest</c>)? The submit ran under the account lock, this
    /// runs after it, and an invite revoked in between must not start the import. False: nothing is approved.</param>
    public JsonObject ApproveAutomatic(IReadOnlyCollection<long> ids, GuestRequester requester, Func<bool>? stands = null)
    {
        ArgumentNullException.ThrowIfNull(ids); ArgumentNullException.ThrowIfNull(requester);
        if (requester.Key.Length == 0 || !Options().AutoApproved(requester) || stands?.Invoke() == false)
            return new JsonObject { ["approved"] = 0, ["import_id"] = null, ["ids"] = new JsonArray(), ["not_pending"] = new JsonArray(ids.Select(id => (JsonNode)id).ToArray()) };
        return Approve(ids, DecisionActor.Automatic, requester.Name, requester.Key);
    }

    private JsonObject Approve(IReadOnlyCollection<long> ids, DecisionActor actor, string decidedBy, string? suppliedBy)
    {
        var automatic = suppliedBy is not null;
        ArgumentNullException.ThrowIfNull(ids); ArgumentNullException.ThrowIfNull(actor);
        if (_imports is not { } imports) throw new ImportUnavailableException("Imports are not available in this host.");
        var wanted = ids.Where(id => id > 0).Distinct().ToArray();
        if (wanted.Length == 0) throw new ArgumentException("Name the requests to approve: {\"ids\": [..]}.");
        if (wanted.Length > MaxBatch) throw new ArgumentException("Approve at most " + MaxBatch.ToString(CultureInfo.InvariantCulture) + " requests at a time.");
        // An approved request whose run is gone from the import history can be handed in again (a run never comes back).
        var gone = Read(c => c.QueryAs<string>("SELECT DISTINCT import_id FROM guest_requests WHERE status='approved' AND import_id<>'' AND id IN (SELECT value FROM json_each(@ids))", new { ids = Ids(wanted) }))
            .Where(id => imports.Receipt(id) is null).ToArray();
        var importId = Guid.NewGuid().ToString("N"); var now = Now();
        var claimed = Write(c =>
        {
            // An automatic approval takes pending requests only, and only rows its guest supplied (asked in the claim itself).
            var rows = c.Query("SELECT id,title,raw_json FROM guest_requests WHERE id IN (SELECT value FROM json_each($ids)) AND (status='pending' OR ($auto=0 AND status='approved' AND import_id IN (SELECT value FROM json_each($gone))))"
                + " AND ($auto=0 OR payload_by=$who) ORDER BY id",
                ("$ids", Ids(wanted)), ("$gone", JsonSerializer.Serialize(gone)), ("$auto", automatic ? 1 : 0), ("$who", suppliedBy ?? ""));
            var position = 0;
            foreach (var row in rows)
                c.Execute("UPDATE guest_requests SET status='approved',decided_at=$now,decided_by=$by,auto_approved=$auto,import_id=$import,import_position=$position,updated_at=$now,detail=$detail,note='' WHERE id=$id",
                    ("$now", now), ("$by", UnicodeCaseFold.Truncate(decidedBy ?? "", 100)), ("$auto", automatic ? 1 : 0), ("$import", importId), ("$position", ++position), ("$detail", DetailQueued), ("$id", row.Integer("id")));
            return rows;
        });
        if (claimed.Count == 0) return new JsonObject { ["approved"] = 0, ["import_id"] = null, ["ids"] = new JsonArray(), ["not_pending"] = new JsonArray(wanted.Select(id => (JsonNode)id).ToArray()) };
        JsonObject receipt;
        try
        {
            // Cleaned again on the way out: a row stored by an earlier build may still hold a source id or an address.
            var rows = claimed.Select(row => Clean(JsonNode.Parse(row.Text("raw_json")) as JsonObject ?? new JsonObject { ["title"] = row.Text("title") }) ?? new JsonObject { ["title"] = row.Text("title") }).ToList();
            _tracked[importId] = 0;
            receipt = imports.AcceptUpload(GuestRequestBackup.Write(rows), Filename(decidedBy ?? "", claimed.Count, automatic), importId, actor);
        }
        catch (Exception error) when (error is not OutOfMemoryException)
        {
            // Nothing was imported: the requests wait again, exactly as before the approval.
            _tracked.TryRemove(importId, out _);
            Write(c => c.Execute("UPDATE guest_requests SET status='pending',decided_at=0,decided_by='',auto_approved=0,import_id='',import_position=0,detail='',updated_at=$now WHERE import_id=$import AND status='approved'",
                ("$now", Now()), ("$import", importId)));
            Changed?.Invoke();
            if (error is ImportUnavailableException or Imports.Backup.BackupDecodeException or ImportConflictException or ArgumentException) throw new ImportUnavailableException("The import could not start, so nothing was approved: " + error.Message);
            throw;
        }
        Changed?.Invoke();
        ImportChanged(importId);
        var taken = claimed.Select(row => row.Integer("id")).ToHashSet();
        return new JsonObject
        {
            ["approved"] = claimed.Count, ["import_id"] = importId, ["task_id"] = receipt["task_id"]?.DeepClone(),
            ["ids"] = new JsonArray(taken.Select(id => (JsonNode)id).ToArray()),
            ["not_pending"] = new JsonArray(wanted.Where(id => !taken.Contains(id)).Select(id => (JsonNode)id).ToArray()),
        };
    }

    /// <summary>The name of the import run an approval makes (shown in the import history): who approved and how many titles.</summary>
    private static string Filename(string decidedBy, int count, bool automatic)
    {
        var who = new string(decidedBy.Where(character => char.IsAsciiLetterOrDigit(character) || character is '-' or '_').Take(40).ToArray());
        return (automatic ? "guest-requests-auto-approved-" : "guest-requests-approved-by-") + (who.Length > 0 ? who : "admin") + "-" + count.ToString(CultureInfo.InvariantCulture) + ".tachibk";
    }

    /// <summary>
    /// Declines requests that are pending, or approved and not finished (the import itself is left as it is: a decline
    /// never changes an import decision). Each requester keeps the decline: the same title is not queued for them again.
    /// </summary>
    public JsonObject Decline(IReadOnlyCollection<long> ids, string decidedBy, string note)
    {
        ArgumentNullException.ThrowIfNull(ids);
        var wanted = ids.Where(id => id > 0).Distinct().Take(MaxRowsPerSubmit).ToArray();
        if (wanted.Length == 0) throw new ArgumentException("Name the requests to decline: {\"ids\": [..]}.");
        var text = UnicodeCaseFold.Truncate(new string((note ?? "").Where(character => !char.IsControl(character)).ToArray()).Trim(), 300);
        var now = Now();
        var declined = Write(c =>
        {
            var rows = c.QueryAs<long>("SELECT id FROM guest_requests WHERE id IN (SELECT value FROM json_each(@ids)) AND status IN ('pending','approved') ORDER BY id", new { ids = Ids(wanted) });
            c.Execute("UPDATE guest_requests SET status='declined',decided_at=$now,decided_by=$by,note=$note,detail='',updated_at=$now WHERE id IN (SELECT value FROM json_each($ids)) AND status IN ('pending','approved')",
                ("$now", now), ("$by", UnicodeCaseFold.Truncate(decidedBy ?? "", 100)), ("$note", text), ("$ids", Ids(rows)));
            return rows;
        });
        if (declined.Count > 0) { Changed?.Invoke(); PruneQuietly(); }
        return new JsonObject
        {
            ["declined"] = declined.Count, ["ids"] = new JsonArray(declined.Select(id => (JsonNode)id).ToArray()),
            ["not_open"] = new JsonArray(wanted.Where(id => !declined.Contains(id)).Select(id => (JsonNode)id).ToArray()),
        };
    }

    /// <summary>Takes a decline back: the request is pending again for all its requesters, unless the same title has an open request meanwhile.</summary>
    public JsonObject Reopen(IReadOnlyCollection<long> ids, string decidedBy)
    {
        ArgumentNullException.ThrowIfNull(ids);
        var wanted = ids.Where(id => id > 0).Distinct().Take(MaxRowsPerSubmit).ToArray();
        if (wanted.Length == 0) throw new ArgumentException("Name the requests to reopen: {\"ids\": [..]}.");
        var now = Now();
        var reopened = Write(c =>
        {
            var done = new List<long>();
            foreach (var row in c.Query("SELECT id,title_key FROM guest_requests WHERE id IN (SELECT value FROM json_each($ids)) AND status='declined' ORDER BY id", ("$ids", Ids(wanted))))
            {
                if (c.Scalar("SELECT 1 FROM guest_requests WHERE title_key=$key AND status IN ('pending','approved')", ("$key", row.Text("title_key"))) is not null) continue;
                c.Execute("UPDATE guest_requests SET status='pending',decided_at=0,decided_by=$by,note='',import_id='',import_position=0,detail='',updated_at=$now WHERE id=$id AND status='declined'",
                    ("$by", UnicodeCaseFold.Truncate(decidedBy ?? "", 100)), ("$now", now), ("$id", row.Integer("id")));
                done.Add(row.Integer("id"));
            }
            return done;
        });
        if (reopened.Count > 0) Changed?.Invoke();
        return new JsonObject
        {
            ["reopened"] = reopened.Count, ["ids"] = new JsonArray(reopened.Select(id => (JsonNode)id).ToArray()),
            ["not_reopened"] = new JsonArray(wanted.Where(id => !reopened.Contains(id)).Select(id => (JsonNode)id).ToArray()),
        };
    }

    // ---- what the import did --------------------------------------------------------------------------------------------

    /// <summary>The import runs approvals made that still have unfinished requests; called once at the start, then they are looked at once.</summary>
    public void Resume()
    {
        PruneQuietly();
        foreach (var id in Read(c => c.QueryAs<string>("SELECT DISTINCT import_id FROM guest_requests WHERE status='approved' AND import_id<>''")))
        {
            _tracked[id] = 0;
            ImportChanged(id);
        }
    }

    /// <summary>An import run changed (<see cref="ImportRuns.Changed"/>). Cheap for runs that are not from requests; the
    /// others are looked at shortly after, off the caller's thread, once per burst of changes.</summary>
    public void ImportChanged(string importId)
    {
        if (string.IsNullOrEmpty(importId) || !_tracked.ContainsKey(importId)) return;
        _dirty[importId] = 0;
        if (Interlocked.CompareExchange(ref _syncing, 1, 0) == 0) _sync = Task.Run(SyncLoopAsync);
    }

    private async Task SyncLoopAsync()
    {
        try
        {
            while (true)
            {
                await Task.Delay(SyncDelay).ConfigureAwait(false);
                var ids = _dirty.Keys.ToArray();
                if (ids.Length == 0) break;
                foreach (var id in ids)
                {
                    _dirty.TryRemove(id, out _);
                    try { Sync(id); }
                    catch (Exception error) when (error is not OutOfMemoryException) { try { Log?.Invoke("The requests of import " + id + " could not be updated (" + error.GetType().Name + "); the next change of the run tries again."); } catch (Exception) { } }
                }
            }
        }
        finally
        {
            Volatile.Write(ref _syncing, 0);
            if (!_dirty.IsEmpty && Interlocked.CompareExchange(ref _syncing, 1, 0) == 0) _sync = Task.Run(SyncLoopAsync);
        }
    }

    /// <summary>Completes when no import change waits to be looked at (tests).</summary>
    public async Task Idle()
    {
        while (Volatile.Read(ref _syncing) != 0 || !_dirty.IsEmpty)
        {
            await _sync.ConfigureAwait(false);
            await Task.Delay(10).ConfigureAwait(false);
        }
    }

    /// <summary>
    /// Brings the requests of one import run in line with its rows (read through <see cref="ImportRuns.Items"/>): a row
    /// that was added or is in the library already completes its request and the admins are told with every requester's
    /// name; a row an admin skipped declines it; anything else (not matched, failed, a source that did not answer) leaves
    /// it approved, waiting for an admin (hard rule 3). A rejected import match takes a completed request back to
    /// approved. Returns how many requests changed.
    /// </summary>
    public int Sync(string importId)
    {
        if (_imports is not { } imports) return 0;
        var rows = Read(c => c.Query("SELECT id,title,status,import_position,entry_id,detail FROM guest_requests WHERE import_id=$id AND status IN ('approved','completed')", ("$id", importId)));
        if (rows.Count == 0) { _tracked.TryRemove(importId, out _); return 0; }
        JsonObject page;
        try { page = imports.Items(importId, "", 5000, 0, "all"); }
        catch (KeyNotFoundException)
        {
            // The claim is written before the run exists; only a run that was there and is gone counts as cleared.
            var cleared = Write(c => c.Execute("UPDATE guest_requests SET detail=$detail,updated_at=$now WHERE import_id=$id AND status='approved' AND detail NOT IN ($detail,$queued)",
                ("$detail", DetailCleared), ("$queued", DetailQueued), ("$now", Now()), ("$id", importId)));
            if (cleared > 0) Changed?.Invoke();
            return cleared;
        }
        var items = new Dictionary<long, JsonObject>();
        foreach (var item in (page["items"] as JsonArray ?? []).OfType<JsonObject>())
            if (item["position"] is JsonValue value && value.TryGetValue<long>(out var position)) items[position] = item;
        static string Text(JsonObject item, string key) => item[key] is JsonValue value && value.TryGetValue<string>(out var text) ? text : "";
        var now = Now(); var changed = 0; var finished = new List<(long Id, long Entry)>();
        foreach (var row in rows)
        {
            if (!items.TryGetValue(row.Integer("import_position"), out var item)) continue; // the import has not stored this row yet
            if (TextMatcher.NormalizeTitle(Text(item, "title")) != TextMatcher.NormalizeTitle(row.Text("title"))) continue;
            var state = Text(item, "state");
            long? entry = item["entry_id"] is JsonValue found && found.TryGetValue<long>(out var entryId) && entryId > 0 ? entryId : null;
            var id = row.Integer("id");
            if (state is "added" or "existing" && entry is { } accepted)
            {
                if (row.Text("status") == Completed && row["entry_id"] is long same && same == accepted) continue;
                var first = row.Text("status") != Completed;
                if (Write(c => c.Execute("UPDATE guest_requests SET status='completed',entry_id=$entry,completed_at=CASE WHEN status='completed' THEN completed_at ELSE $now END,detail='',updated_at=$now WHERE id=$id AND import_id=$import AND status IN ('approved','completed')",
                        ("$entry", accepted), ("$now", now), ("$id", id), ("$import", importId))) == 0) continue;
                changed++;
                if (first) finished.Add((id, accepted));
            }
            else if (state == "skipped")
            {
                changed += Write(c => c.Execute("UPDATE guest_requests SET status='declined',note=$note,detail='',entry_id=NULL,decided_at=$now,updated_at=$now WHERE id=$id AND import_id=$import AND status IN ('approved','completed')",
                    ("$note", NoteSkipped), ("$now", now), ("$id", id), ("$import", importId)));
            }
            else
            {
                var detail = state is "resolving" or "retrying" ? DetailRunning : DetailReview;
                if (row.Text("status") == Approved && row.Text("detail") == detail) continue;
                changed += Write(c => c.Execute("UPDATE guest_requests SET status='approved',entry_id=NULL,completed_at=0,detail=$detail,updated_at=$now WHERE id=$id AND import_id=$import AND status IN ('approved','completed')",
                    ("$detail", detail), ("$now", now), ("$id", id), ("$import", importId)));
            }
        }
        if (changed > 0) Changed?.Invoke();
        foreach (var (id, entry) in finished)
        {
            // 0.6.2 (security read 58, finding 6): the catalogue's title of the entry, not the spelling the guest typed.
            var title = Read(c => c.Scalar("SELECT preferred_title FROM entries WHERE id=$id", ("$id", entry)) as string) is { Length: > 0 } stored ? stored : "A requested title";
            var names = Read(c => c.QueryAs<string>("SELECT requester_name FROM guest_request_requesters WHERE request_id=@id ORDER BY requested_at,rowid", new { id }));
            Notify?.Invoke(Notifications.NotificationKinds.RequestDone, (title == "A requested title" ? title : "\"" + title + "\"") + " is in the library. Requested by " + string.Join(", ", names.Take(8)) + (names.Count > 8 ? " and " + (names.Count - 8).ToString(CultureInfo.InvariantCulture) + " more" : "") + ".");
        }
        if (changed > 0) PruneQuietly();
        return changed;
    }
}

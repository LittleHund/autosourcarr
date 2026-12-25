using System.Globalization;
using System.Text.Json;
using System.Text.Json.Nodes;
using AutoSourcarr.Core.Catalogue.Sharing;
using AutoSourcarr.Core.Guests.Reports;
using AutoSourcarr.Core.Persistence;

namespace AutoSourcarr.Core.Guests.Votes;

/// <summary>Who votes: the profile key of the request and the name shown for it at that time.</summary>
public sealed record GuestVoter(string Key, string Name);

/// <summary>A pair on the duplicates list (the completed review snapshot): the two entries, smaller id first, and how alike their titles are.</summary>
public sealed record GuestListedPair(long Left, long Right, double Similarity);

/// <summary>A vote or suggestion that cannot be taken, with the HTTP status that says why.</summary>
public sealed class GuestVoteException(int status, string message, TimeSpan? retryAfter = null) : Exception(message)
{
    public int Status => status;
    public TimeSpan? RetryAfter => retryAfter;
}

/// <summary>A checked pair, read before the write (<see cref="GuestVotes.Prepare"/>): both entries as they are now (through
/// merges), smaller id first, and what is kept to find them again after a reset.</summary>
/// <param name="MayOpen">A row may be made for this pair: it is on the duplicates list, or a guest suggests it.</param>
public sealed record GuestVoteDraft(long Left, long Right, string LeftTitle, string RightTitle, string LeftRecords, string RightRecords, bool MayOpen, bool Suggested);

/// <param name="Status">One of <see cref="GuestVotes.Voted"/>, <see cref="GuestVotes.Removed"/>, or why nothing was written.</param>
/// <param name="Passed">This vote brought the score to GUEST_VOTE_NOTIFY_SCORE for the first time: admins are told once.</param>
/// <param name="Created">A row was made for the pair by this call.</param>
public sealed record GuestVoteReceipt(string Status, long PairId, long Left, long Right, int Vote, long Score, long Up, long Down, bool Passed, bool Created, string LeftTitle, string RightTitle)
{
    public bool Written => Status is GuestVotes.Voted or GuestVotes.Removed;
}

/// <summary>
/// 0.6.2 (GST-6, GST-7): what guests think of duplicate pairs.
/// <list type="bullet">
/// <item>A vote changes nothing in the catalogue (hard rule 1). It is a row here; this class never merges, never writes
/// a review and never writes outside its two tables. The only way a pair is merged or rejected is an admin's decision
/// through the existing operations (<c>DuplicateMatching.Review</c> and its siblings), which call
/// <see cref="Close"/> inside their own transaction: voting for the pair ends in the same commit as the decision, and
/// the tally is part of the decision's reason in the decision log.</item>
/// <item>One changeable vote per identity and pair: +1 (the same work), -1 (different works), or removed.</item>
/// <item>A pair an admin rejected (a "different works" review) cannot be voted on; it is shown to guests as rejected.</item>
/// <item>Accuracy of a voter is the share of their votes on closed pairs that matched the decision; open pairs never count.</item>
/// <item>Bounded: at most <see cref="MaxOpenPairs"/> open pairs, <see cref="MaxSuggestionsPerDay"/> new suggested pairs
/// per identity in 24 hours, pages of at most <see cref="MaxPage"/>, and the newest <see cref="ClosedPairs"/> closed pairs.</item>
/// <item>A pair whose entry is gone is never deleted: it stays, is hidden from guests and shows as "gone" (needs a look)
/// to admins. After a reset rebuilt the catalogue under new ids it is attached again when the source records each side
/// was stored with are on one entry each (owner decision Q6).</item>
/// </list>
/// </summary>
public sealed class GuestVotes(SqliteDatabase database, Func<GuestVoteOptions> options, Func<DateTimeOffset>? clock = null)
{
    public const string PairTable = "guest_vote_pairs", VoteTable = "guest_votes";
    public const string Open = "open", MergedStatus = "merged", RejectedStatus = "rejected";
    public const string OriginList = "list", OriginSuggested = "suggested";
    public const string Duplicate = "duplicate", NotDuplicate = "not_duplicate";
    /// <summary>What a write answers: the vote is stored or removed, or why nothing was written.</summary>
    public const string Voted = "voted", Removed = "removed", Rejected = "rejected", SameEntry = "merged", NotListed = "not-listed", Gone = "gone", Off = "off", Full = "full", Limit = "limit";
    public const int MaxOpenPairs = 5000, MaxListed = 5000, ClosedPairs = 5000, MaxPage = 100, MaxOffset = 100_000, MaxSuggestionsPerDay = 30, MaxPicks = 6, MaxVotersShown = 50;
    /// <summary>Votes and suggestions one guest identity may try in a minute (counted before the body is read).</summary>
    public const int VotesPerMinute = 60, SuggestionsPerMinute = 6;
    /// <summary>How long a guest's write waits for the catalogue's writer turn before it answers "busy" (it waits inside the account lock).</summary>
    public static readonly TimeSpan WriterWait = TimeSpan.FromSeconds(1);

    private readonly Func<DateTimeOffset> _clock = clock ?? (() => DateTimeOffset.UtcNow);
    private long _reconciled = long.MinValue;

    private long Now() => _clock().ToUnixTimeSeconds();
    private static long Number(object? value) => Convert.ToInt64(value ?? 0L, CultureInfo.InvariantCulture);
    private static string Key(long left, long right) => string.Create(CultureInfo.InvariantCulture, $"{left}:{right}");
    private static bool Exists(DatabaseSession catalog, long entry) => catalog.Scalar("SELECT 1 FROM entries WHERE id=$id", ("$id", entry)) is not null;
    private static string Cut(string text, int length) => text.Length <= length ? text : text[..(char.IsHighSurrogate(text[length - 1]) ? length - 1 : length)];
    private static bool RejectedNow(DatabaseSession catalog, long left, long right) =>
        catalog.Scalar("SELECT 1 FROM duplicate_reviews WHERE left_entry_id=$l AND right_entry_id=$r AND decision='not_duplicate'", ("$l", left), ("$r", right)) is not null;

    private static string Records(DatabaseSession catalog, long entry) => JsonSerializer.Serialize(catalog.Query("""
        SELECT source_id,source_manga_id FROM source_matches WHERE entry_id=$id AND active=1
        UNION SELECT source_id,source_manga_id FROM source_variants WHERE entry_id=$id AND active=1 LIMIT 50
        """, ("$id", entry)).Select(row => row.Text("source_id") + ":" + row.Integer("source_manga_id").ToString(CultureInfo.InvariantCulture)).Order(StringComparer.Ordinal).ToArray());

    // ---- a guest votes or suggests ------------------------------------------------------------------------------------

    /// <summary>
    /// Checks the two entries and reads what a new row keeps of them. No write: this is the part that may wait.
    /// <paramref name="listed"/> says whether a pair (smaller id first) is on the duplicates list.
    /// </summary>
    /// <exception cref="GuestVoteException">404: an entry does not exist.</exception>
    public GuestVoteDraft Prepare(long leftId, long rightId, Func<long, long, bool>? listed, bool suggested = false) => database.Read(DatabaseFile.Catalog, catalog =>
    {
        var left = PortableIdentityResolver.Canonical(catalog, leftId); var right = PortableIdentityResolver.Canonical(catalog, rightId);
        if (left > right) (left, right) = (right, left);
        string Title(long id) => catalog.Scalar("SELECT preferred_title FROM entries WHERE id=$id", ("$id", id)) is string title
            ? Cut(GuestReports.Plain(title, lines: false), 300) : throw new GuestVoteException(404, "Entry not found");
        return new GuestVoteDraft(left, right, Title(left), Title(right), Records(catalog, left), Records(catalog, right), suggested || left != right && listed?.Invoke(left, right) == true, suggested);
    });

    /// <summary>The entry a pick of the find-and-merge page names: an entry id, or a source copy that is in the catalogue. 0: not in the catalogue.</summary>
    public long EntryOf(long entryId, string sourceId, long sourceMangaId) => database.Read(DatabaseFile.Catalog, catalog =>
    {
        if (entryId <= 0)
            entryId = catalog.Query("""
                SELECT entry_id FROM source_matches WHERE source_id=$source AND source_manga_id=$manga AND active=1
                UNION SELECT entry_id FROM source_variants WHERE source_id=$source AND source_manga_id=$manga AND active=1 LIMIT 1
                """, ("$source", sourceId), ("$manga", sourceMangaId)).FirstOrDefault()?.Integer("entry_id") ?? 0;
        var entry = entryId > 0 ? PortableIdentityResolver.Canonical(catalog, entryId) : 0;
        return entry > 0 && Exists(catalog, entry) ? entry : 0;
    });

    /// <summary>
    /// One vote, in one catalogue transaction: +1, -1, or 0 to take the own vote back. Everything that decides is asked
    /// here, with the write: GUEST_VOTES, both entries still there and still two entries, no "different works" review,
    /// and the bounds. The caller runs it inside <c>AccountStore.WhileGuest</c>.
    /// </summary>
    /// <exception cref="OperationCanceledException">The catalogue was busy for longer than <paramref name="writerWait"/>; nothing was written.</exception>
    public GuestVoteReceipt Commit(GuestVoteDraft draft, GuestVoter voter, int vote, CancellationToken writerWait)
    {
        ArgumentNullException.ThrowIfNull(draft); ArgumentNullException.ThrowIfNull(voter);
        if (vote is not (1 or -1 or 0)) throw new ArgumentOutOfRangeException(nameof(vote));
        var now = Now(); var settings = options();
        return database.Write(DatabaseFile.Catalog, catalog => CommitIn(catalog, draft, voter, vote, now, settings), writerWait);
    }

    /// <summary>
    /// GST-7: a guest suggests that the entries of <paramref name="drafts"/> are one work. Every pair joins the duplicates
    /// list with the guest's +1, in one transaction; a pair that is rejected, or over a bound, is answered as such and
    /// the others are still taken. Nothing is merged.
    /// </summary>
    public IReadOnlyList<GuestVoteReceipt> Suggest(IReadOnlyList<GuestVoteDraft> drafts, GuestVoter voter, CancellationToken writerWait)
    {
        ArgumentNullException.ThrowIfNull(drafts); ArgumentNullException.ThrowIfNull(voter);
        var now = Now(); var settings = options();
        return database.Write(DatabaseFile.Catalog, catalog => drafts.Select(draft => CommitIn(catalog, draft, voter, 1, now, settings)).ToArray(), writerWait);
    }

    private static GuestVoteReceipt CommitIn(DatabaseSession catalog, GuestVoteDraft draft, GuestVoter voter, int vote, long now, GuestVoteOptions settings)
    {
        GuestVoteReceipt Answer(string status, long pair = 0, int mine = 0, long up = 0, long down = 0, bool passed = false, bool created = false) =>
            new(status, pair, draft.Left, draft.Right, mine, up - down, up, down, passed, created, draft.LeftTitle, draft.RightTitle);
        if (!settings.Votes) return Answer(Off);
        if (voter.Key.Length is 0 or > 300) return Answer(Off);
        if (draft.Left == draft.Right) return Answer(SameEntry);
        // Asked again with the write: a merge or a deletion between the read and here leaves nothing to vote on.
        foreach (var entry in new[] { draft.Left, draft.Right })
            if (!Exists(catalog, entry) || PortableIdentityResolver.Canonical(catalog, entry) != entry) return Answer(Gone);
        var key = Key(draft.Left, draft.Right);
        var open = catalog.Query("SELECT id,notified_at FROM " + PairTable + " WHERE open_key=$key", ("$key", key)).FirstOrDefault();
        // An admin said "different works": voting is over, whatever the list a guest still has on screen says.
        if (RejectedNow(catalog, draft.Left, draft.Right))
        {
            if (open is not null) CloseRow(catalog, open.Integer("id"), NotDuplicate, "", now);
            return Answer(Rejected);
        }
        var created = false;
        long id;
        if (open is not null) id = open.Integer("id");
        else
        {
            if (vote == 0) return Answer(Removed);
            if (!draft.MayOpen) return Answer(NotListed);
            if (Number(catalog.Scalar("SELECT COUNT(*) FROM " + PairTable + " WHERE status=$open", ("$open", Open))) >= MaxOpenPairs) return Answer(Full);
            if (draft.Suggested && Number(catalog.Scalar("SELECT COUNT(*) FROM " + PairTable + " WHERE created_by=$who AND origin=$origin AND created_at>$since",
                    ("$who", voter.Key), ("$origin", OriginSuggested), ("$since", now - 86400))) >= MaxSuggestionsPerDay) return Answer(Limit);
            catalog.Execute("INSERT INTO " + PairTable + "(left_entry_id,right_entry_id,open_key,status,origin,created_by,created_by_name,left_title,right_title,left_records_json,right_records_json,created_at,updated_at) "
                + "VALUES($l,$r,$key,$open,$origin,$who,$name,$lt,$rt,$lr,$rr,$now,$now)",
                ("$l", draft.Left), ("$r", draft.Right), ("$key", key), ("$open", Open), ("$origin", draft.Suggested ? OriginSuggested : OriginList), ("$who", voter.Key),
                ("$name", Cut(GuestReports.Plain(voter.Name, lines: false), 64)), ("$lt", draft.LeftTitle), ("$rt", draft.RightTitle), ("$lr", draft.LeftRecords), ("$rr", draft.RightRecords), ("$now", now));
            id = Number(catalog.Scalar("SELECT last_insert_rowid()"));
            created = true;
        }
        if (vote == 0) catalog.Execute("DELETE FROM " + VoteTable + " WHERE pair_id=$id AND voter_key=$who", ("$id", id), ("$who", voter.Key));
        else
            catalog.Execute("INSERT INTO " + VoteTable + "(pair_id,voter_key,voter_name,vote,created_at,updated_at) VALUES($id,$who,$name,$vote,$now,$now) "
                + "ON CONFLICT(pair_id,voter_key) DO UPDATE SET vote=excluded.vote,voter_name=excluded.voter_name,updated_at=excluded.updated_at",
                ("$id", id), ("$who", voter.Key), ("$name", Cut(GuestReports.Plain(voter.Name, lines: false), 64)), ("$vote", vote), ("$now", now));
        var (up, down) = Recount(catalog, id, now);
        // Told once per pair, at the first time the score is there; a score that falls and rises again tells nobody twice.
        var passed = settings.NotifyScore > 0 && up - down >= settings.NotifyScore && (open?.Integer("notified_at") ?? 0) == 0;
        if (passed) catalog.Execute("UPDATE " + PairTable + " SET notified_at=$now WHERE id=$id", ("$now", now), ("$id", id));
        return Answer(vote == 0 ? Removed : Voted, id, vote, up, down, passed, created);
    }

    private static (long Up, long Down) Recount(DatabaseSession catalog, long pair, long now)
    {
        var tally = catalog.Query("SELECT COALESCE(SUM(vote>0),0) AS up, COALESCE(SUM(vote<0),0) AS down FROM " + VoteTable + " WHERE pair_id=$id", ("$id", pair)).Single();
        var (up, down) = (tally.Integer("up"), tally.Integer("down"));
        catalog.Execute("UPDATE " + PairTable + " SET up=$up,down=$down,score=$score,updated_at=$now WHERE id=$id", ("$up", up), ("$down", down), ("$score", up - down), ("$now", now), ("$id", pair));
        return (up, down);
    }

    // ---- the decision closes voting -----------------------------------------------------------------------------------

    private static void CloseRow(DatabaseSession catalog, long pair, string decision, string by, long now)
    {
        var (up, down) = Recount(catalog, pair, now);
        catalog.Execute("UPDATE " + PairTable + " SET status=$status,open_key=NULL,closed_at=$now,closed_by=$by,decision=$decision,up=$up,down=$down,score=$score WHERE id=$id AND status=$open",
            ("$status", decision == Duplicate ? MergedStatus : RejectedStatus), ("$now", now), ("$by", Cut(GuestReports.Plain(by, lines: false), 64)), ("$decision", decision),
            ("$up", up), ("$down", down), ("$score", up - down), ("$id", pair), ("$open", Open));
        // The closed pairs stay short: the newest ClosedPairs of them. Accuracy is therefore over recent decisions.
        const string old = " FROM " + PairTable + " WHERE status<>'open' AND id IN (SELECT id FROM " + PairTable + " WHERE status<>'open' ORDER BY closed_at DESC,id DESC LIMIT -1 OFFSET $keep)";
        catalog.Execute("DELETE FROM " + VoteTable + " WHERE pair_id IN (SELECT id" + old + ")", ("$keep", ClosedPairs));
        catalog.Execute("DELETE" + old, ("$keep", ClosedPairs));
    }

    /// <summary>
    /// Called by the existing merge and "different works" operations inside their own catalogue transaction, with the
    /// two entries as they were decided on (smaller id first) and who decided: voting for the pair ends in the same
    /// commit as the decision. Answers the tally for the decision's reason in the decision log ("guest votes: 3 for, 1
    /// against, score +2"), or null when the pair has no votes. This is the only place where an open pair is closed by
    /// a decision; it writes the vote tables only.
    /// </summary>
    public string? Close(DatabaseSession catalog, long leftId, long rightId, string decision, string by)
    {
        ArgumentNullException.ThrowIfNull(catalog);
        if (decision is not (Duplicate or NotDuplicate)) return null;
        var (left, right) = leftId < rightId ? (leftId, rightId) : (rightId, leftId);
        if (catalog.Query("SELECT id FROM " + PairTable + " WHERE open_key=$key", ("$key", Key(left, right))).FirstOrDefault() is not { } open) return null;
        var id = open.Integer("id"); var now = Now();
        CloseRow(catalog, id, decision, by, now);
        var row = catalog.Query("SELECT up,down,score FROM " + PairTable + " WHERE id=$id", ("$id", id)).FirstOrDefault();
        if (row is null || row.Integer("up") + row.Integer("down") == 0) return null;
        return string.Create(CultureInfo.InvariantCulture, $"guest votes: {row.Integer("up")} for, {row.Integer("down")} against, score {row.Integer("score"):+0;-0;0}");
    }

    /// <summary>The entry one side of a pair is now: its own (through merges), or after a rebuild the one entry that holds
    /// the source records it was stored with. 0: gone, or not clear.</summary>
    private static long Current(DatabaseSession catalog, long stored, string recordsJson)
    {
        var canonical = PortableIdentityResolver.Canonical(catalog, stored);
        if (Exists(catalog, canonical)) return canonical;
        string[] keys;
        try { keys = JsonSerializer.Deserialize<string[]>(recordsJson) ?? []; }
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
    /// Brings the open pairs in line with what was decided without <see cref="Close"/> being asked (an automatic merge,
    /// a merge on another page, a reset): a pair whose two entries are one now is closed as merged, a pair with a
    /// "different works" review as rejected, a pair whose entries moved is written to its new place (two open pairs
    /// that became the same pair are folded, one vote per voter). A pair with an entry that is gone is left as it is.
    /// Runs at most every 30 seconds unless <paramref name="force"/>; when the catalogue is busy it does nothing and a
    /// later call does it. Writes the vote tables only.
    /// </summary>
    public void Reconcile(bool force = false)
    {
        var tick = Environment.TickCount64;
        var last = Interlocked.Read(ref _reconciled);
        if (!force && last != long.MinValue && tick - last is >= 0 and < 30_000) return;
        Interlocked.Exchange(ref _reconciled, tick);
        var plan = database.Read(DatabaseFile.Catalog, catalog =>
        {
            var work = new List<(long Id, long Left, long Right, long NewLeft, long NewRight, string Decision)>();
            foreach (var row in catalog.Query("SELECT id,left_entry_id,right_entry_id,left_records_json,right_records_json FROM " + PairTable + " WHERE status='open' ORDER BY id LIMIT $limit", ("$limit", MaxOpenPairs * 2)))
            {
                var left = Current(catalog, row.Integer("left_entry_id"), row.Text("left_records_json", "[]"));
                var right = Current(catalog, row.Integer("right_entry_id"), row.Text("right_records_json", "[]"));
                if (left == 0 || right == 0) continue;
                if (left > right) (left, right) = (right, left);
                var decision = left == right ? Duplicate : RejectedNow(catalog, left, right) ? NotDuplicate : "";
                if (decision.Length > 0 || left != row.Integer("left_entry_id") || right != row.Integer("right_entry_id"))
                    work.Add((row.Integer("id"), row.Integer("left_entry_id"), row.Integer("right_entry_id"), left, right, decision));
            }
            return work;
        });
        if (plan.Count == 0) return;
        var now = Now();
        try
        {
            using var wait = new CancellationTokenSource(WriterWait);
            database.Write(DatabaseFile.Catalog, catalog =>
            {
                foreach (var item in plan)
                {
                    // Only what was read: a pair that was closed or moved by another request meanwhile is left alone.
                    if (catalog.Scalar("SELECT 1 FROM " + PairTable + " WHERE id=$id AND status='open' AND left_entry_id=$l AND right_entry_id=$r", ("$id", item.Id), ("$l", item.Left), ("$r", item.Right)) is null) continue;
                    if (item.Decision.Length > 0) { CloseRow(catalog, item.Id, item.Decision, "", now); continue; }
                    var key = Key(item.NewLeft, item.NewRight);
                    if (catalog.Query("SELECT id FROM " + PairTable + " WHERE open_key=$key AND id<>$id", ("$key", key), ("$id", item.Id)).FirstOrDefault() is { } other)
                    {
                        catalog.Execute("INSERT OR IGNORE INTO " + VoteTable + "(pair_id,voter_key,voter_name,vote,created_at,updated_at) SELECT $other,voter_key,voter_name,vote,created_at,updated_at FROM "
                            + VoteTable + " WHERE pair_id=$id", ("$other", other.Integer("id")), ("$id", item.Id));
                        catalog.Execute("DELETE FROM " + VoteTable + " WHERE pair_id=$id", ("$id", item.Id));
                        catalog.Execute("DELETE FROM " + PairTable + " WHERE id=$id", ("$id", item.Id));
                        Recount(catalog, other.Integer("id"), now);
                    }
                    else catalog.Execute("UPDATE " + PairTable + " SET left_entry_id=$l,right_entry_id=$r,open_key=$key WHERE id=$id", ("$l", item.NewLeft), ("$r", item.NewRight), ("$key", key), ("$id", item.Id));
                }
                return 0;
            }, wait.Token);
        }
        // The catalogue is busy: a later read does it.
        catch (OperationCanceledException) { Interlocked.Exchange(ref _reconciled, long.MinValue); }
    }

    // ---- what guests read ---------------------------------------------------------------------------------------------

    /// <summary>What a guest sees of an entry on the duplicates list: its title, people, the names of its sources and the app's own cover address.</summary>
    private static Dictionary<long, JsonObject> Entries(DatabaseSession catalog, IEnumerable<long> ids)
    {
        var result = new Dictionary<long, JsonObject>();
        foreach (var id in ids.Distinct())
        {
            if (catalog.Query("SELECT preferred_title,author FROM entries WHERE id=$id", ("$id", id)).FirstOrDefault() is not { } entry || PortableIdentityResolver.Canonical(catalog, id) != id) continue;
            var sources = catalog.Query("SELECT DISTINCT COALESCE(s.name,'') AS name FROM source_matches m LEFT JOIN source_config s ON s.source_id=m.source_id WHERE m.entry_id=$id AND m.active=1 ORDER BY 1 LIMIT 20", ("$id", id))
                .Select(row => row.Text("name")).Where(name => name.Length > 0);
            result[id] = new JsonObject
            {
                ["id"] = id, ["title"] = entry.Text("preferred_title"), ["author"] = entry.Text("author"),
                ["sources"] = new JsonArray(sources.Select(name => (JsonNode?)JsonValue.Create(name)).ToArray()),
                ["cover_url"] = "/api/v1/covers/" + id.ToString(CultureInfo.InvariantCulture),
            };
        }
        return result;
    }

    private sealed record Line(long Left, long Right, double Similarity, long Score, long Votes, int Mine, string Status, string Origin, string Decision);

    /// <summary>
    /// GST-6: the duplicates list as a guest sees it. <paramref name="state"/> "open": the pairs of the duplicates list
    /// (<paramref name="listed"/>) and the pairs guests suggested, each with its score, the number of votes and the
    /// caller's own vote; "rejected": pairs with votes that an admin called different works (they cannot be voted on);
    /// "mine": the pairs the caller voted on, newest vote first, also the closed ones. Sorted by
    /// <paramref name="sort"/> ("similarity", "score-desc", "score-asc"; only for "open") and answered in pages. An item
    /// never names a voter and never says who suggested or decided it.
    /// </summary>
    public JsonObject GuestList(string? identity, IReadOnlyList<GuestListedPair> listed, string state, string sort, bool unvoted, int limit, int offset)
    {
        ArgumentNullException.ThrowIfNull(listed);
        if (state is not ("open" or "rejected" or "mine")) throw new ArgumentException("state is open, rejected or mine.", nameof(state));
        if (sort is not ("similarity" or "score-desc" or "score-asc")) throw new ArgumentException("sort is similarity, score-desc or score-asc.", nameof(sort));
        limit = Math.Clamp(limit, 1, MaxPage); offset = Math.Clamp(offset, 0, MaxOffset);
        var who = identity ?? "";
        return database.Read(DatabaseFile.Catalog, catalog =>
        {
            List<Line> lines; long total;
            if (state == "open")
            {
                var mine = who.Length == 0 ? [] : catalog.Query("SELECT v.pair_id,v.vote FROM " + VoteTable + " v JOIN " + PairTable + " p ON p.id=v.pair_id WHERE v.voter_key=$who AND p.status='open'", ("$who", who))
                    .ToDictionary(row => row.Integer("pair_id"), row => (int)row.Integer("vote"));
                var rows = catalog.Query("SELECT id,left_entry_id,right_entry_id,up,down,origin FROM " + PairTable + " WHERE status='open' ORDER BY id LIMIT $limit", ("$limit", MaxOpenPairs))
                    .ToDictionary(row => (row.Integer("left_entry_id"), row.Integer("right_entry_id")));
                lines = new List<Line>(listed.Count + rows.Count);
                var seen = new HashSet<(long, long)>();
                Line Of(long left, long right, double similarity) => rows.TryGetValue((left, right), out var row)
                    ? new(left, right, similarity, row.Integer("up") - row.Integer("down"), row.Integer("up") + row.Integer("down"), mine.GetValueOrDefault(row.Integer("id")), Open, row.Text("origin"), "")
                    : new(left, right, similarity, 0, 0, 0, Open, OriginList, "");
                foreach (var pair in listed.Take(MaxListed))
                    if (pair.Left > 0 && pair.Left < pair.Right && seen.Add((pair.Left, pair.Right))) lines.Add(Of(pair.Left, pair.Right, pair.Similarity));
                foreach (var pair in rows.Keys)
                    if (seen.Add(pair)) lines.Add(Of(pair.Item1, pair.Item2, 0));
                if (unvoted) lines.RemoveAll(line => line.Mine != 0);
                IOrderedEnumerable<Line> ordered = sort switch
                {
                    "score-desc" => lines.OrderByDescending(line => line.Score).ThenByDescending(line => line.Similarity),
                    "score-asc" => lines.OrderBy(line => line.Score).ThenByDescending(line => line.Similarity),
                    _ => lines.OrderByDescending(line => line.Similarity).ThenByDescending(line => line.Score),
                };
                total = lines.Count;
                lines = ordered.ThenBy(line => line.Left).ThenBy(line => line.Right).Skip(offset).Take(limit).ToList();
            }
            else
            {
                var filter = state == "rejected"
                    ? "p.status='rejected' AND EXISTS(SELECT 1 FROM duplicate_reviews r WHERE r.left_entry_id=p.left_entry_id AND r.right_entry_id=p.right_entry_id AND r.decision='not_duplicate')"
                    : "v.id IS NOT NULL";
                var from = " FROM " + PairTable + " p LEFT JOIN " + VoteTable + " v ON v.pair_id=p.id AND v.voter_key=$who WHERE " + filter;
                total = Number(catalog.Scalar("SELECT COUNT(*)" + from, ("$who", who)));
                lines = catalog.Query("SELECT p.left_entry_id,p.right_entry_id,p.up,p.down,p.status,p.origin,p.decision,COALESCE(v.vote,0) AS mine" + from
                        + (state == "rejected" ? " ORDER BY p.closed_at DESC,p.id DESC" : " ORDER BY v.updated_at DESC,v.id DESC") + " LIMIT $limit OFFSET $offset", ("$who", who), ("$limit", limit), ("$offset", offset))
                    .Select(row => new Line(row.Integer("left_entry_id"), row.Integer("right_entry_id"), 0, row.Integer("up") - row.Integer("down"), row.Integer("up") + row.Integer("down"),
                        (int)row.Integer("mine"), row.Text("status"), row.Text("origin"), row.Text("decision"))).ToList();
            }
            var entries = Entries(catalog, lines.SelectMany(line => new[] { line.Left, line.Right }));
            var items = new JsonArray();
            foreach (var line in lines)
            {
                var open = line.Status == Open;
                // An open pair with an entry that is gone or merged away is not shown to guests (admins see it as "gone").
                if (open && !(entries.ContainsKey(line.Left) && entries.ContainsKey(line.Right))) continue;
                var status = open && RejectedNow(catalog, line.Left, line.Right) ? Rejected : line.Status;
                if (open && status == Rejected && state == "open") continue;
                JsonObject Side(long id, string column) => entries.TryGetValue(id, out var entry) ? (JsonObject)entry.DeepClone() : new JsonObject
                {
                    ["id"] = id, ["title"] = catalog.Scalar("SELECT " + column + " FROM " + PairTable + " WHERE left_entry_id=$l AND right_entry_id=$r ORDER BY id DESC LIMIT 1", ("$l", line.Left), ("$r", line.Right)) as string ?? "",
                };
                items.Add(new JsonObject
                {
                    ["left"] = Side(line.Left, "left_title"), ["right"] = Side(line.Right, "right_title"),
                    ["status"] = status, ["can_vote"] = status == Open, ["suggested"] = line.Origin == OriginSuggested,
                    ["similarity"] = open && line.Similarity > 0 ? Math.Round(line.Similarity, 4) : null,
                    ["score"] = line.Score, ["votes"] = line.Votes, ["my_vote"] = line.Mine,
                    // For a closed pair of "mine": whether the caller's vote matched the decision.
                    ["matched"] = line.Decision.Length == 0 || line.Mine == 0 ? null : (line.Decision == Duplicate) == (line.Mine > 0),
                });
            }
            var answer = new JsonObject { ["state"] = state, ["sort"] = state == "open" ? sort : null, ["items"] = items, ["total"] = total, ["offset"] = offset, ["limit"] = limit, ["has_more"] = offset + lines.Count < total };
            if (who.Length > 0)
            {
                var (closed, matched) = AccuracyIn(catalog, who);
                answer["my_accuracy"] = new JsonObject { ["closed"] = closed, ["matched"] = matched, ["share"] = closed == 0 ? null : Math.Round((double)matched / closed, 4) };
            }
            return answer;
        });
    }

    /// <summary>One pair for the find-and-merge page: open, rejected, already one entry ("merged"), or not on the list, with the caller's vote. Null: an entry does not exist.</summary>
    public JsonObject? GuestPair(string? identity, long leftId, long rightId, Func<long, long, bool>? listed) => database.Read(DatabaseFile.Catalog, catalog =>
    {
        var left = PortableIdentityResolver.Canonical(catalog, leftId); var right = PortableIdentityResolver.Canonical(catalog, rightId);
        if (left > right) (left, right) = (right, left);
        if (!Exists(catalog, left) || !Exists(catalog, right)) return null;
        var row = catalog.Query("SELECT id,up,down FROM " + PairTable + " WHERE open_key=$key", ("$key", Key(left, right))).FirstOrDefault();
        var status = left == right ? SameEntry : RejectedNow(catalog, left, right) ? Rejected : row is not null || listed?.Invoke(left, right) == true ? Open : NotListed;
        var mine = row is null || string.IsNullOrEmpty(identity) ? 0 : Number(catalog.Scalar("SELECT vote FROM " + VoteTable + " WHERE pair_id=$id AND voter_key=$who", ("$id", row.Integer("id")), ("$who", identity)));
        return new JsonObject
        {
            ["left_entry_id"] = left, ["right_entry_id"] = right, ["status"] = status, ["can_vote"] = status == Open, ["can_suggest"] = status == NotListed,
            ["score"] = row is null || status != Open ? 0 : row.Integer("up") - row.Integer("down"), ["votes"] = row is null || status != Open ? 0 : row.Integer("up") + row.Integer("down"), ["my_vote"] = status == Open ? mine : 0,
        };
    });

    // ---- the admins' side ---------------------------------------------------------------------------------------------

    private static (long Closed, long Matched) AccuracyIn(DatabaseSession catalog, string identity)
    {
        var row = catalog.Query("SELECT COUNT(*) AS closed, COALESCE(SUM((p.decision='duplicate' AND v.vote>0) OR (p.decision='not_duplicate' AND v.vote<0)),0) AS matched FROM " + VoteTable + " v JOIN " + PairTable
            + " p ON p.id=v.pair_id WHERE v.voter_key=$who AND p.status<>'open' AND p.decision IN ('duplicate','not_duplicate')", ("$who", identity)).Single();
        return (row.Integer("closed"), row.Integer("matched"));
    }

    /// <summary>
    /// GST-6: one voter's accuracy: how many of their votes are on closed pairs, how many of those matched the decision,
    /// and the share (null without a closed pair). Open pairs never count. Usable as a condition elsewhere (GST-3).
    /// </summary>
    public (long Closed, long Matched, double? Share) Accuracy(string identity)
    {
        ArgumentNullException.ThrowIfNull(identity);
        var (closed, matched) = database.Read(DatabaseFile.Catalog, catalog => AccuracyIn(catalog, identity));
        return (closed, matched, closed == 0 ? null : (double)matched / closed);
    }

    /// <summary>
    /// The admins' list of pairs with votes: <paramref name="state"/> "open" or "closed", sorted by score high to low
    /// ("score-desc"), low to high ("score-asc") or newest change first ("recent"), in pages. An item names both
    /// entries, the tally, who suggested it, the voters (identity, name, vote; the first <see cref="MaxVotersShown"/>),
    /// <c>passed</c> (the score reached GUEST_VOTE_NOTIFY_SCORE), <c>probably_different</c> (at or below minus
    /// GUEST_VOTE_DIFFERENT_SCORE), <c>target</c> (ok, or gone when an entry no longer exists: it needs a look) and for
    /// a closed pair the decision, who made it and when.
    /// </summary>
    public JsonObject AdminList(string state, string sort, int limit, int offset)
    {
        if (state is not ("open" or "closed")) throw new ArgumentException("state is open or closed.", nameof(state));
        if (sort is not ("score-desc" or "score-asc" or "recent")) throw new ArgumentException("sort is score-desc, score-asc or recent.", nameof(sort));
        limit = Math.Clamp(limit, 1, MaxPage); offset = Math.Clamp(offset, 0, MaxOffset);
        Reconcile();
        var settings = options();
        return database.Read(DatabaseFile.Catalog, catalog =>
        {
            var where = state == "open" ? "status='open'" : "status<>'open'";
            var order = sort switch { "score-desc" => "score DESC,updated_at DESC,id DESC", "score-asc" => "score ASC,updated_at DESC,id DESC", _ => (state == "open" ? "updated_at" : "closed_at") + " DESC,id DESC" };
            var rows = catalog.Query("SELECT * FROM " + PairTable + " WHERE " + where + " ORDER BY " + order + " LIMIT $limit OFFSET $offset", ("$limit", limit), ("$offset", offset));
            var total = Number(catalog.Scalar("SELECT COUNT(*) FROM " + PairTable + " WHERE " + where));
            var items = new JsonArray();
            foreach (var row in rows)
            {
                var open = row.Text("status") == Open;
                var (left, right) = (row.Integer("left_entry_id"), row.Integer("right_entry_id"));
                JsonObject Side(long id, string title) => new()
                {
                    ["id"] = id, ["title"] = catalog.Scalar("SELECT preferred_title FROM entries WHERE id=$id", ("$id", id)) as string ?? row.Text(title),
                    ["exists"] = Exists(catalog, id) && PortableIdentityResolver.Canonical(catalog, id) == id,
                };
                var (a, b) = (Side(left, "left_title"), Side(right, "right_title"));
                var score = row.Integer("score");
                items.Add(new JsonObject
                {
                    ["id"] = row.Integer("id"), ["left"] = a, ["right"] = b, ["status"] = row.Text("status"), ["origin"] = row.Text("origin"),
                    ["suggested_by"] = row.Text("origin") == OriginSuggested ? new JsonObject { ["identity"] = row.Text("created_by"), ["name"] = row.Text("created_by_name") } : null,
                    ["target"] = !open ? "closed" : a["exists"]!.GetValue<bool>() && b["exists"]!.GetValue<bool>() ? "ok" : "gone",
                    ["score"] = score, ["up"] = row.Integer("up"), ["down"] = row.Integer("down"),
                    ["passed"] = open && settings.NotifyScore > 0 && score >= settings.NotifyScore,
                    ["probably_different"] = open && settings.DifferentScore > 0 && score <= -settings.DifferentScore,
                    ["voters"] = new JsonArray(catalog.Query("SELECT voter_key,voter_name,vote,updated_at FROM " + VoteTable + " WHERE pair_id=$id ORDER BY id LIMIT $limit", ("$id", row.Integer("id")), ("$limit", MaxVotersShown))
                        .Select(vote => (JsonNode)new JsonObject { ["identity"] = vote.Text("voter_key"), ["name"] = vote.Text("voter_name"), ["vote"] = vote.Integer("vote"), ["at"] = vote.Integer("updated_at") }).ToArray()),
                    ["created"] = row.Integer("created_at"), ["updated"] = row.Integer("updated_at"),
                    ["closed"] = open ? null : new JsonObject { ["at"] = row.Integer("closed_at"), ["by"] = row.Text("closed_by"), ["decision"] = row.Text("decision") },
                });
            }
            return new JsonObject
            {
                ["state"] = state, ["sort"] = sort, ["items"] = items, ["total"] = total, ["offset"] = offset, ["limit"] = limit, ["has_more"] = offset + rows.Count < total,
                ["open"] = Number(catalog.Scalar("SELECT COUNT(*) FROM " + PairTable + " WHERE status='open'")),
                ["closed"] = Number(catalog.Scalar("SELECT COUNT(*) FROM " + PairTable + " WHERE status<>'open'")),
                ["notify_score"] = settings.NotifyScore, ["different_score"] = settings.DifferentScore, ["votes_enabled"] = settings.Votes,
            };
        });
    }

    /// <summary>
    /// GST-6: every voter with how many votes they have, how many of those are on closed pairs, how many matched the
    /// decision and the share (null without a closed pair). Sorted by "accuracy-desc", "accuracy-asc" (voters without
    /// a closed pair last) or "votes"; in pages.
    /// </summary>
    public JsonObject Voters(string sort, int limit, int offset)
    {
        if (sort is not ("accuracy-desc" or "accuracy-asc" or "votes")) throw new ArgumentException("sort is accuracy-desc, accuracy-asc or votes.", nameof(sort));
        limit = Math.Clamp(limit, 1, MaxPage); offset = Math.Clamp(offset, 0, MaxOffset);
        Reconcile();
        return database.Read(DatabaseFile.Catalog, catalog =>
        {
            const string decided = "p.status<>'open' AND p.decision IN ('duplicate','not_duplicate')";
            var order = sort switch
            {
                "votes" => "votes DESC,voter_key",
                "accuracy-asc" => "closed=0, CAST(matched AS REAL)/MAX(closed,1) ASC, closed DESC, voter_key",
                _ => "closed=0, CAST(matched AS REAL)/MAX(closed,1) DESC, closed DESC, voter_key",
            };
            var rows = catalog.Query("SELECT v.voter_key, MAX(v.voter_name) AS name, COUNT(*) AS votes, COALESCE(SUM(" + decided + "),0) AS closed, "
                + "COALESCE(SUM(" + decided + " AND ((p.decision='duplicate' AND v.vote>0) OR (p.decision='not_duplicate' AND v.vote<0))),0) AS matched, MAX(v.updated_at) AS last "
                + "FROM " + VoteTable + " v JOIN " + PairTable + " p ON p.id=v.pair_id GROUP BY v.voter_key ORDER BY " + order + " LIMIT $limit OFFSET $offset", ("$limit", limit), ("$offset", offset));
            var total = Number(catalog.Scalar("SELECT COUNT(DISTINCT voter_key) FROM " + VoteTable));
            return new JsonObject
            {
                ["sort"] = sort, ["total"] = total, ["offset"] = offset, ["limit"] = limit, ["has_more"] = offset + rows.Count < total,
                ["items"] = new JsonArray(rows.Select(row => (JsonNode)new JsonObject
                {
                    ["identity"] = row.Text("voter_key"), ["name"] = row.Text("name"), ["votes"] = row.Integer("votes"), ["closed"] = row.Integer("closed"), ["matched"] = row.Integer("matched"),
                    ["accuracy"] = row.Integer("closed") == 0 ? null : Math.Round((double)row.Integer("matched") / row.Integer("closed"), 4), ["last_vote"] = row.Integer("last"),
                }).ToArray()),
            };
        });
    }
}

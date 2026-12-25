using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json.Nodes;
using AutoSourcarr.Core.Catalogue.Sharing;
using AutoSourcarr.Core.Guests.Reports;
using AutoSourcarr.Core.Jobs;
using AutoSourcarr.Core.Persistence;

namespace AutoSourcarr.Core.Guests.FindMerge;

/// <summary>
/// 0.6.2 (GST-7): the live search of the find-and-merge page: one title on one chosen source, also for a title that is
/// not in the catalogue.
/// <list type="bullet">
/// <item>It runs as a job of the lowest priority (<see cref="Job"/>, one at a time), never inside the request: a
/// guest's search waits behind admin work and behind background work that was queued before it, and guests together
/// hold at most one worker.</item>
/// <item>The answer of the source is kept in memory for <see cref="KeepFor"/> and shared: whoever asks for the same
/// title on the same source meanwhile (a guest or an admin) gets it without a new search.</item>
/// <item>Only an answer of the source is kept. A search that timed out, was deferred, was cancelled or failed is
/// "unavailable, try again": it is never kept as "nothing found" (hard rule 3), it is forgotten after
/// <see cref="RetryAfter"/>, and what it cost the guest is given back.</item>
/// <item>A search a guest starts is one row in <c>guest_live_searches</c>, counted with the guest's requests against
/// the request limit (GST-4). An answer from the cache, or joining a search that already runs, costs nothing.</item>
/// <item>The search reads the source and the catalogue. It writes nothing but that one row: no entry, no match, no title.</item>
/// </list>
/// </summary>
public sealed class GuestLiveSearch(SqliteDatabase database, Func<DateTimeOffset>? clock = null)
{
    public const string Table = "guest_live_searches";
    public const string Done = "done", Searching = "searching", Unavailable = "unavailable";
    public const int MinTitle = 2, MaxTitle = 120, MaxResults = 40, MaxKept = 400, StartsPerMinute = 6;
    /// <summary>The lowest priority there is, one run at a time, no second attempt (a failed search is "try again", by the guest).</summary>
    public static readonly JobType Job = new("guest-source-search", "Guest source search", JobPriority.Low, StallTimeout: TimeSpan.FromMinutes(3));

    private readonly Func<DateTimeOffset> _clock = clock ?? (() => DateTimeOffset.UtcNow);
    private readonly Dictionary<string, Kept> _kept = new(StringComparer.Ordinal);
    private readonly object _gate = new();

    /// <summary>The queue the search runs on. Null: live search answers "not available".</summary>
    public JobQueue? Jobs { get; set; }
    /// <summary>One search page of one source: (source id, title) → {mangas: [...]} (SuwayomiClient.FetchSourceMangaAsync "SEARCH"). Null: not available.</summary>
    public Func<string, string, CancellationToken, Task<JsonObject>>? Search { get; set; }
    /// <summary>The local deadline of one search. Reaching it says nothing about the source or the title.</summary>
    public TimeSpan Timeout { get; set; } = TimeSpan.FromSeconds(60);
    public TimeSpan KeepFor { get; set; } = TimeSpan.FromHours(6);
    public TimeSpan RetryAfter { get; set; } = TimeSpan.FromSeconds(60);

    public bool Available => Jobs is not null && Search is not null;

    private sealed class Kept
    {
        public required string SourceId, SourceName, Title;
        public string State = Searching;
        public JsonArray Results = [];
        public long At;
        /// <summary>The row of <c>guest_live_searches</c> this search cost its starter (0: nothing, an admin or no limit row).</summary>
        public long Charge;
    }

    private long Now() => _clock().ToUnixTimeSeconds();
    private static long Number(object? value) => Convert.ToInt64(value ?? 0L, CultureInfo.InvariantCulture);

    /// <summary>The title as it is searched: plain text on one line, single spaces.</summary>
    public static string Normalize(string? title) => string.Join(' ', GuestReports.Plain(title, lines: false).Split(' ', StringSplitOptions.RemoveEmptyEntries));

    /// <summary>The address of a search: the same source and the same title (case ignored) are the same search for everybody.</summary>
    public static string Id(string sourceId, string title) =>
        Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(sourceId + "\n" + Normalize(title).ToLowerInvariant())))[..32];

    /// <summary>The name of a source that can be searched now (known, available, search switched on). Null: none such.</summary>
    public string? SourceName(string sourceId) => database.Read(DatabaseFile.Catalog, catalog =>
        catalog.Query("SELECT name,display_name FROM source_config WHERE source_id=$id AND available=1 AND enabled_search=1", ("$id", sourceId)).FirstOrDefault() is { } row
            ? row.Text("display_name") is { Length: > 0 } shown ? shown : row.Text("name") : null);

    private bool Live(Kept kept, long now) => kept.State switch
    {
        Done => now - kept.At < (long)KeepFor.TotalSeconds && now >= kept.At,
        Unavailable => now - kept.At < (long)RetryAfter.TotalSeconds && now >= kept.At,
        // A search that never came back from the queue (the queue was stopped) is forgotten, so it can be asked again.
        _ => now - kept.At < 900 && now >= kept.At,
    };

    private JsonObject Answer(string id, Kept kept, long now) => new()
    {
        ["id"] = id, ["status"] = kept.State, ["source"] = new JsonObject { ["id"] = kept.SourceId, ["name"] = kept.SourceName }, ["title"] = kept.Title,
        ["results"] = kept.State == Done ? kept.Results.DeepClone() : null, ["found"] = kept.State == Done ? kept.Results.Count : null,
        ["searched_at"] = kept.State == Done ? kept.At : null,
        // Unavailable: the search did not finish here (a timeout, a deferral, a failure). That is not "nothing found".
        ["retry_after_seconds"] = kept.State == Unavailable ? Math.Max(1, kept.At + (long)RetryAfter.TotalSeconds - now) : kept.State == Searching ? 2 : null,
    };

    /// <summary>What is known of search <paramref name="id"/>: done with its results, still searching, or unavailable. Null: never asked, or forgotten.</summary>
    public JsonObject? Peek(string id)
    {
        var now = Now();
        lock (_gate) return _kept.TryGetValue(id, out var kept) && Live(kept, now) ? Answer(id, kept, now) : null;
    }

    /// <summary>Takes the search for the caller unless it is known already (done, running, or just failed). True: the caller starts it
    /// (<see cref="Start"/>) or gives it back (<see cref="Release"/>).</summary>
    public bool Reserve(string id, string sourceId, string sourceName, string title)
    {
        var now = Now();
        lock (_gate)
        {
            if (_kept.TryGetValue(id, out var kept) && Live(kept, now)) return false;
            if (_kept.Count >= MaxKept)
                foreach (var old in _kept.Where(pair => pair.Value.State != Searching).OrderBy(pair => pair.Value.At).Take(Math.Max(1, MaxKept / 10)).Select(pair => pair.Key).ToArray()) _kept.Remove(old);
            // Full of running searches: cannot happen with one run at a time and the start limits, and is refused rather than grown.
            if (_kept.Count >= MaxKept) return false;
            _kept[id] = new Kept { SourceId = sourceId, SourceName = sourceName, Title = title, At = now };
            return true;
        }
    }

    /// <summary>Gives a reserved search back without a result (the guest was refused, or the queue did not take it).</summary>
    public void Release(string id)
    {
        lock (_gate) if (_kept.TryGetValue(id, out var kept) && kept.State == Searching) _kept.Remove(id);
    }

    /// <summary>Searches <paramref name="identity"/> started since <paramref name="since"/> (Unix seconds): what they count against the request limit.</summary>
    public long Used(string identity, long since) => database.Read(DatabaseFile.Catalog, catalog => Used(catalog, identity, since));

    /// <summary>0.6.2: the same count inside a read or write that is already open on the catalogue. The request store
    /// adds it to a guest's requests, so a request and a search are refused at the same number (one counter, GST-4).</summary>
    public static long Used(DatabaseSession catalog, string identity, long since)
    {
        ArgumentNullException.ThrowIfNull(catalog);
        return Number(catalog.Scalar("SELECT COUNT(*) FROM " + Table + " WHERE searcher_key=$who AND created_at>=$since", ("$who", identity), ("$since", since)));
    }

    /// <summary>
    /// Counts one started search of a guest, in one write with the check: refused (0) when the guest's requests
    /// (<paramref name="requestsUsed"/>) and searches in the last <paramref name="days"/> days are at
    /// <paramref name="limit"/> already (0 = no limit). Otherwise the id of the row, which <see cref="Start"/> gives
    /// back when the search does not finish.
    /// </summary>
    /// <exception cref="OperationCanceledException">The catalogue was busy for longer than <paramref name="writerWait"/>; nothing was counted.</exception>
    public long Charge(string identity, string name, string sourceId, string title, int limit, int days, long requestsUsed, CancellationToken writerWait) =>
        Charge(identity, name, sourceId, title, catalog => (limit, requestsUsed + Used(catalog, identity, Now() - Math.Max(1, days) * 86400L)), writerWait);

    /// <summary>
    /// 0.6.2: as above, with the limit in force and everything the guest used of it (requests and searches) asked
    /// through <paramref name="allowance"/> INSIDE the write that counts this search
    /// (<c>GuestRequests.Used(catalog, requester)</c>). A request the same guest sends at the same moment is therefore
    /// either seen here or sees this search: together they never pass the limit.
    /// </summary>
    public long Charge(string identity, string name, string sourceId, string title, Func<DatabaseSession, (int Limit, long Used)> allowance, CancellationToken writerWait)
    {
        ArgumentNullException.ThrowIfNull(allowance);
        var now = Now();
        return database.Write(DatabaseFile.Catalog, catalog =>
        {
            var (limit, used) = allowance(catalog);
            if (limit > 0 && used >= limit) return 0L;
            catalog.Execute("INSERT INTO " + Table + "(searcher_key,searcher_name,source_id,query,created_at) VALUES($who,$name,$source,$query,$now)",
                ("$who", identity), ("$name", name.Length > 64 ? name[..64] : name), ("$source", sourceId), ("$query", title), ("$now", now));
            // The count only looks back MaximumLimitDays; older rows are of no use.
            catalog.Execute("DELETE FROM " + Table + " WHERE created_at<$old", ("$old", now - 366 * 86400L));
            return Number(catalog.Scalar("SELECT last_insert_rowid()"));
        }, writerWait);
    }

    private void Refund(long charge)
    {
        if (charge <= 0) return;
        try { database.Write(DatabaseFile.Catalog, catalog => catalog.Execute("DELETE FROM " + Table + " WHERE id=$id", ("$id", charge))); }
        catch (Exception error) when (error is Microsoft.Data.Sqlite.SqliteException or InvalidOperationException or IOException) { } // the guest keeps one count too many; never a reason to fail the job
    }

    /// <summary>
    /// Queues a reserved search. <paramref name="charge"/> is what it cost its starter (<see cref="Charge"/>; 0 for an
    /// admin). A guest's search keeps the lowest priority; <paramref name="admin"/> runs it as normal work. False: the
    /// queue did not take it; the reservation and the charge are given back.
    /// </summary>
    public bool Start(string id, long charge, bool admin)
    {
        Kept? kept;
        lock (_gate) { if (_kept.TryGetValue(id, out kept) && kept.State == Searching) kept.Charge = charge; else kept = null; }
        if (kept is null || Jobs is not { } jobs || Search is not { } search) { Release(id); Refund(charge); return false; }
        try
        {
            var handle = jobs.Enqueue(Job, id, context => RunAsync(id, kept, search, context.CancellationToken, context), admin ? JobPriority.Normal : null,
                origin: "manual", title: "Search \"" + kept.Title + "\" on " + kept.SourceName, context: admin ? "find and merge" : "find and merge, asked by a guest");
            // A job that ended without running (cancelled in the queue before a reset or at shutdown) searched nothing:
            // that is "unavailable" too, and what it cost is given back.
            _ = handle.Completion.ContinueWith(_ => Abandon(kept), CancellationToken.None, TaskContinuationOptions.ExecuteSynchronously, TaskScheduler.Default);
            return true;
        }
        catch (Exception error) when (error is ObjectDisposedException or ArgumentException or InvalidOperationException)
        {
            Release(id); Refund(charge);
            return false;
        }
    }

    private void Abandon(Kept kept)
    {
        long refund;
        lock (_gate)
        {
            if (kept.State != Searching) return;
            kept.State = Unavailable; kept.At = Now(); refund = kept.Charge; kept.Charge = 0;
        }
        Refund(refund);
    }

    private async Task RunAsync(string id, Kept kept, Func<string, string, CancellationToken, Task<JsonObject>> search, CancellationToken stop, JobContext? job)
    {
        JsonArray? results = null;
        try
        {
            using var deadline = CancellationTokenSource.CreateLinkedTokenSource(stop);
            deadline.CancelAfter(Timeout);
            var payload = await search(kept.SourceId, kept.Title, deadline.Token).WaitAsync(deadline.Token).ConfigureAwait(false);
            // Only a whole answer counts. An answer without the list is not an answer.
            if (payload?["mangas"] is JsonArray mangas) results = Project(kept.SourceId, mangas);
        }
        // Whatever stopped it here (the local deadline, a deferral, a cancelled queue, the source host, the network):
        // nothing is known about the title, so nothing is kept about it.
        catch (Exception error) when (error is not OutOfMemoryException) { results = null; }
        var now = Now(); long refund = 0;
        lock (_gate)
        {
            if (results is null) { kept.State = Unavailable; refund = kept.Charge; kept.Charge = 0; }
            else { kept.State = Done; kept.Results = results; }
            kept.At = now;
        }
        if (results is null) { Refund(refund); job?.Result("The source did not answer in time; nothing was kept. Search again later."); }
        else job?.Result("Found " + results.Count.ToString(CultureInfo.InvariantCulture) + (results.Count == 1 ? " title" : " titles"));
        stop.ThrowIfCancellationRequested();
    }

    private static string Text(JsonNode? node) => node is JsonValue value && value.TryGetValue<string>(out var text) ? text : "";

    /// <summary>What anybody may see of a source's answer: the title, the people, the id at the source, and the entry it
    /// belongs to when it is in the catalogue. Never an address of the source (cover, page) and never its description.</summary>
    private JsonArray Project(string sourceId, JsonArray mangas)
    {
        var rows = new List<(long Manga, string Title, string Author, string Artist)>();
        foreach (var manga in mangas.OfType<JsonObject>())
        {
            if (rows.Count >= MaxResults) break;
            // The id as the source host wrote it: a number, or a number in a string (whatever the JSON value is backed by).
            var id = manga["id"] is JsonValue value && long.TryParse(value.ToJsonString().Trim('"'), NumberStyles.None, CultureInfo.InvariantCulture, out var parsed) ? parsed : 0;
            var title = GuestReports.Plain(Text(manga["title"]), lines: false);
            if (id <= 0 || title.Length == 0 || rows.Any(row => row.Manga == id)) continue;
            rows.Add((id, title.Length > 300 ? title[..300] : title, GuestReports.Plain(Text(manga["author"]), lines: false), GuestReports.Plain(Text(manga["artist"]), lines: false)));
        }
        return database.Read(DatabaseFile.Catalog, catalog => new JsonArray(rows.Select(row =>
        {
            var owner = catalog.Query("""
                SELECT entry_id FROM source_matches WHERE source_id=$source AND source_manga_id=$manga AND active=1
                UNION SELECT entry_id FROM source_variants WHERE source_id=$source AND source_manga_id=$manga AND active=1 LIMIT 1
                """, ("$source", sourceId), ("$manga", row.Manga)).FirstOrDefault()?.Integer("entry_id") ?? 0;
            var entry = owner > 0 ? PortableIdentityResolver.Canonical(catalog, owner) : 0;
            var entryTitle = entry > 0 ? catalog.Scalar("SELECT preferred_title FROM entries WHERE id=$id", ("$id", entry)) as string : null;
            return (JsonNode)new JsonObject
            {
                ["source_id"] = sourceId, ["source_manga_id"] = row.Manga, ["title"] = row.Title, ["author"] = row.Author, ["artist"] = row.Artist,
                ["in_catalogue"] = entryTitle is not null, ["entry_id"] = entryTitle is null ? null : entry, ["entry_title"] = entryTitle,
            };
        }).ToArray()));
    }
}

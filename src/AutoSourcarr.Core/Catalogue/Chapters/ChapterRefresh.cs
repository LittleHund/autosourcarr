using System.Globalization;
using System.Text.Json.Nodes;
using AutoSourcarr.Core.Jobs;
using AutoSourcarr.Core.Persistence;

namespace AutoSourcarr.Core.Catalogue.Chapters;

/// <summary>
/// Chapter refreshes (0.4.5 refresh_source_record_chapters, refresh_entry's chapter part, schedule_entry_refresh_job):
/// one attached source record, or every record of a work whose source serves chapters, fetched from the source and
/// written as one complete record batch (<see cref="NativeChapterWriter"/>). A failed check is remembered on the record
/// (source_record_scans.error) without touching its chapters. READ-3: <see cref="ScheduleIfStale"/> lets readers get the
/// stored chapters at once while a refresh job brings newer source data.
/// </summary>
public sealed class ChapterRefresh(SqliteDatabase database, object sourceWriteGate, NativeChapterWriter writer,
    Func<long, bool, bool, CancellationToken, Task<JsonObject>> fetch, Func<TimeSpan>? sourceTimeout = null, TimeProvider? clock = null,
    Func<TimeSpan>? overallTimeout = null)
{
    /// <summary>0.6.0: records of one work checked at the same time (0.4.5 bounded_map).</summary>
    private const int RecordConcurrency = 4;
    public static readonly JobType CheckJob = new("chapter-check", "Check chapters", JobPriority.High, RunLimit: 2, StallTimeout: TimeSpan.FromMinutes(5));
    public static readonly JobType EntryJob = new("entry-chapter-refresh", "Refresh chapters", JobPriority.Normal, RunLimit: 2, StallTimeout: TimeSpan.FromMinutes(10))
    { MinimumShare = 1 }; // PERF-2: readers wait on chapter lists; one worker slot stays theirs while one waits
    private readonly TimeProvider _clock = clock ?? TimeProvider.System;
    private CatalogueQueries Queries => new(database, sourceWriteGate, _ => false);

    /// <summary>Runs after chapters of a record were stored (metadata hydration, colour analysis …); errors are the caller's.</summary>
    public Action<long, string, long>? Stored { get; init; }

    /// <summary>0.5.5: called once per failed record with a readable line (source, record, reason) for the logs.</summary>
    public Action<string, Record, Exception>? RecordFailed { get; init; }

    public sealed record Record(long EntryId, string SourceId, long MangaId, string SourceName);

    /// <summary>Refreshes one attached record; <see cref="KeyNotFoundException"/> when it is not attached to the work.</summary>
    public async Task<JsonObject> RefreshRecordAsync(long entryId, string sourceId, long mangaId, CancellationToken cancellationToken = default)
    {
        var record = Attached(entryId, sourceId, mangaId) ?? throw new KeyNotFoundException("Attached source record not found");
        var count = await StoreAsync(record, cancellationToken, cancellationToken).ConfigureAwait(false);
        return new JsonObject
        {
            ["ok"] = true, ["entry_id"] = record.EntryId, ["source_id"] = sourceId, ["source_manga_id"] = mangaId, ["chapters_found"] = count,
            ["stats"] = Queries.RecordChapterStats([record.EntryId]).GetValueOrDefault((record.EntryId, sourceId, mangaId))?.DeepClone() ?? new JsonObject(),
            ["entry_stats"] = Queries.EntryChapterStats([record.EntryId]).GetValueOrDefault(record.EntryId)?.DeepClone() ?? new JsonObject(),
        };
    }

    /// <summary>
    /// Refreshes every chapter-serving record of a work; one failing record does not stop the others. 0.6.0: the records
    /// are checked concurrently (bounded). With <paramref name="limited"/> (a reader waiting for the answer) the whole
    /// refresh ends at REFRESH_OVERALL_TIMEOUT and the caller answers from stored chapters. A record that was not
    /// answered for a local reason (time limit, busy capacity, engine not ready) is listed under "deferred", never under
    /// "failures": it keeps its last check and stays due (hard rule 3).
    /// </summary>
    public async Task<JsonObject> RefreshEntryAsync(long entryId, JobContext? job = null, CancellationToken cancellationToken = default, bool limited = false)
    {
        var records = Records(entryId);
        job?.Report(0, records.Count, "Checking " + records.Count.ToString(CultureInfo.InvariantCulture) + " source record(s)");
        var outcomes = new (JsonObject? Item, bool Local)[records.Count]; var done = 0; var found = 0L; var sync = new object();
        using var overall = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        if (limited) overall.CancelAfter(Overall());
        using var slots = new SemaphoreSlim(RecordConcurrency);
        async Task One(int index)
        {
            var record = records[index];
            try
            {
                await slots.WaitAsync(overall.Token).ConfigureAwait(false);
                long count;
                try { count = await StoreAsync(record, overall.Token, cancellationToken).ConfigureAwait(false); }
                finally { slots.Release(); }
                lock (sync) found += count;
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested) { throw; }
            catch (Exception error)
            {
                // 0.6.0: the same predicate as StoreAsync: a busy catalogue database is the app's own state, never a source error (hard rule 3).
                var local = Sources.SourceResultTracker.IsLocal(error) || error is Microsoft.Data.Sqlite.SqliteException;
                var reason = error is OperationCanceledException ? "The refresh time limit ended before this record was answered; nothing was changed."
                    : error.Message.Length > 0 ? error.Message : error.GetType().Name;
                outcomes[index] = (new JsonObject { ["source_id"] = record.SourceId, ["source_name"] = record.SourceName, ["source_manga_id"] = record.MangaId, ["error"] = reason }, local);
                if (!local) try { RecordFailed?.Invoke(reason, record, error); } catch (Exception) { /* logging never breaks the refresh */ }
            }
            lock (sync) job?.Report(++done, records.Count, record.SourceName);
        }
        await Task.WhenAll(Enumerable.Range(0, records.Count).Select(index => Task.Run(() => One(index), CancellationToken.None))).ConfigureAwait(false);
        cancellationToken.ThrowIfCancellationRequested();
        var canonical = records.Count > 0 ? records[0].EntryId : Canonical(entryId);
        return new JsonObject
        {
            ["entry_id"] = canonical, ["records"] = records.Count, ["chapters_found"] = found,
            ["failures"] = new JsonArray(outcomes.Where(outcome => outcome.Item is not null && !outcome.Local).Select(outcome => (JsonNode)outcome.Item!).ToArray()),
            ["deferred"] = new JsonArray(outcomes.Where(outcome => outcome.Item is not null && outcome.Local).Select(outcome => (JsonNode)outcome.Item!).ToArray()),
            ["entry_stats"] = Queries.EntryChapterStats([canonical]).GetValueOrDefault(canonical)?.DeepClone() ?? new JsonObject(),
        };
    }

    private TimeSpan Overall()
    {
        var limit = overallTimeout?.Invoke() ?? TimeSpan.FromSeconds(25);
        return limit <= TimeSpan.Zero ? TimeSpan.FromSeconds(1) : limit > TimeSpan.FromMinutes(5) ? TimeSpan.FromMinutes(5) : limit;
    }

    /// <summary>One line per failed record: "Source name (record 123): reason".</summary>
    public static string FailureText(IEnumerable<JsonObject> failures) => string.Join('\n', failures.Select(failure =>
    {
        var name = failure["source_name"]?.GetValue<string>() is { Length: > 0 } text ? text : "source " + failure["source_id"]?.GetValue<string>();
        return name + " (record " + failure["source_manga_id"]?.ToJsonString() + "): " + failure["error"]?.GetValue<string>();
    }));

    /// <summary>Queues a whole-work chapter refresh as a job (merged with one already queued for the work).</summary>
    public JobHandle ScheduleEntry(JobQueue jobs, long entryId, string origin = "manual", JobPriority? priority = null)
    {
        ArgumentNullException.ThrowIfNull(jobs);
        var canonical = Canonical(entryId);
        var title = database.Read(DatabaseFile.Catalog, session => session.Scalar("SELECT preferred_title FROM entries WHERE id=$id", ("$id", canonical)) as string)
            ?? throw new KeyNotFoundException("Entry not found");
        return jobs.Enqueue(EntryJob, "entry-chapter-refresh:" + canonical.ToString(CultureInfo.InvariantCulture), async job =>
        {
            var result = await RefreshEntryAsync(canonical, job, job.CancellationToken).ConfigureAwait(false);
            var failures = result["failures"]!.AsArray().OfType<JsonObject>().ToArray();
            var deferred = result["deferred"]!.AsArray().OfType<JsonObject>().ToArray();
            // 0.6.0: a record that was not answered for a local reason is named "deferred", not "failed" (hard rule 3).
            job.Result(result["chapters_found"]!.GetValue<long>().ToString(CultureInfo.InvariantCulture) + " chapter(s) found, "
                + failures.Length.ToString(CultureInfo.InvariantCulture) + " record(s) failed"
                + (deferred.Length > 0 ? ", " + deferred.Length.ToString(CultureInfo.InvariantCulture) + " record(s) deferred (not checked, will be retried)" : ""));
            // 0.5.5: the reasons are shown under "Technical details" of the finished task.
            var lines = new List<string>();
            if (failures.Length > 0) lines.Add(FailureText(failures));
            if (deferred.Length > 0) lines.Add("Deferred, no source error:\n" + FailureText(deferred));
            if (lines.Count > 0) job.Detail(string.Join('\n', lines));
        }, priority, origin, "Refresh chapters", title);
    }

    /// <summary>
    /// READ-3: when any chapter-serving record of the work was never checked or was last checked longer ago than
    /// <paramref name="maximumAge"/>, a low-priority refresh job is queued; the caller answers from stored data meanwhile.
    /// Returns whether a refresh was queued (or already waiting).
    /// </summary>
    public bool ScheduleIfStale(JobQueue? jobs, long entryId, TimeSpan maximumAge)
    {
        if (jobs is null || maximumAge <= TimeSpan.Zero) return false;
        var records = Records(entryId);
        if (records.Count == 0) return false;
        var canonical = records[0].EntryId;
        var scans = database.Read(DatabaseFile.Origins, session => session.Query("SELECT source_id,source_manga_id,checked_at FROM source_record_scans WHERE entry_id=$id", ("$id", canonical)))
            .ToDictionary(row => (row.Text("source_id"), row.Integer("source_manga_id")), row => row.Text("checked_at"));
        var now = _clock.GetUtcNow();
        var stale = records.Any(record => !scans.TryGetValue((record.SourceId, record.MangaId), out var checkedAt)
            || !DateTimeOffset.TryParse(checkedAt, CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal, out var stamp) || now - stamp > maximumAge);
        if (!stale) return false;
        ScheduleEntry(jobs, canonical, "automatic", JobPriority.Low);
        return true;
    }

    /// <summary>The work's active records whose source is available and serves chapters (0.4.5 refresh_entry), by priority.</summary>
    public IReadOnlyList<Record> Records(long entryId) => database.Read(DatabaseFile.Catalog, session =>
    {
        var canonical = Sharing.PortableIdentityResolver.Canonical(session, entryId);
        return (IReadOnlyList<Record>)session.Query("""
            SELECT r.source_id,r.source_manga_id,COALESCE(sc.name,r.source_id) source_name FROM (
              SELECT source_id,source_manga_id FROM source_matches WHERE entry_id=$id AND active=1
              UNION SELECT source_id,source_manga_id FROM source_variants WHERE entry_id=$id AND active=1) r
            JOIN source_config sc ON sc.source_id=r.source_id
            WHERE sc.available=1 AND sc.enabled_language=1 AND sc.enabled_chapters=1 ORDER BY sc.priority,r.source_id,r.source_manga_id
            """, ("$id", canonical)).Select(row => new Record(canonical, row.Text("source_id"), row.Integer("source_manga_id"), row.Text("source_name"))).ToArray();
    });

    private async Task<long> StoreAsync(Record record, CancellationToken fetchToken, CancellationToken cancellationToken)
    {
        JsonArray chapters;
        try
        {
            // 0.6.0: the per-record limit covers only the upstream source call. Local waiting (attention check, engine
            // availability, shared work slots) has its own allowance and ends as a deferral, never as a source failure.
            var limit = sourceTimeout?.Invoke() ?? TimeSpan.FromSeconds(12);
            limit = limit <= TimeSpan.Zero ? TimeSpan.FromSeconds(1) : limit > TimeSpan.FromHours(1) ? TimeSpan.FromHours(1) : limit;
            JsonObject payload;
            using (Concurrency.SourceWorkContext.WithBudget(limit, Overall()))
                payload = await fetch(record.MangaId, false, true, fetchToken).ConfigureAwait(false);
            chapters = payload["chapters"] as JsonArray ?? new JsonArray();
            var batch = new ChapterBatch(record.EntryId, record.SourceId, record.MangaId, chapters.OfType<JsonObject>().Select(NativeChapter.FromJson).ToArray());
            writer.Write(batch, updateScan: true, cancellationToken);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested) { throw; }
        // A local time limit, a capacity deferral, an unreachable engine or a busy catalogue database says nothing about
        // the source (0.6.0: SourceResultTracker.IsLocal): the record keeps its last check, so it stays due for the next
        // refresh and is not shown as a source error.
        catch (Exception error) when (Sources.SourceResultTracker.IsLocal(error) || error is Microsoft.Data.Sqlite.SqliteException) { throw; }
        catch (Exception error)
        {
            Failed(record, error.Message);
            throw;
        }
        Stored?.Invoke(record.EntryId, record.SourceId, record.MangaId);
        return chapters.Count;
    }

    private void Failed(Record record, string message)
    {
        if (Attached(record.EntryId, record.SourceId, record.MangaId) is null) return;
        var text = message.Length > 2000 ? message[..2000] : message;
        lock (sourceWriteGate)
            database.Write(DatabaseFile.Origins, session => session.Execute("""
                INSERT INTO source_record_scans(entry_id,source_id,source_manga_id,checked_at,chapter_count,error) VALUES($entry,$source,$manga,$time,0,$error)
                ON CONFLICT(entry_id,source_id,source_manga_id) DO UPDATE SET checked_at=excluded.checked_at,error=excluded.error
                """, ("$entry", record.EntryId), ("$source", record.SourceId), ("$manga", record.MangaId),
                ("$time", _clock.GetUtcNow().ToString("yyyy-MM-ddTHH:mm:sszzz", CultureInfo.InvariantCulture)), ("$error", text)));
    }

    private Record? Attached(long entryId, string sourceId, long mangaId) => database.Read(DatabaseFile.Catalog, session =>
    {
        var canonical = Sharing.PortableIdentityResolver.Canonical(session, entryId);
        var row = session.Query("""
            SELECT COALESCE(sc.name,r.source_id) source_name FROM (
              SELECT source_id FROM source_matches WHERE entry_id=$id AND source_id=$source AND source_manga_id=$manga AND active=1
              UNION ALL SELECT source_id FROM source_variants WHERE entry_id=$id AND source_id=$source AND source_manga_id=$manga AND active=1) r
            LEFT JOIN source_config sc ON sc.source_id=r.source_id LIMIT 1
            """, ("$id", canonical), ("$source", sourceId), ("$manga", mangaId)).FirstOrDefault();
        return row is null ? null : new Record(canonical, sourceId, mangaId, row.Text("source_name"));
    });

    private long Canonical(long entryId) => database.Read(DatabaseFile.Catalog, session => Sharing.PortableIdentityResolver.Canonical(session, entryId));
}

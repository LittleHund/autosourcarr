using System.Globalization;
using System.Text.Json.Nodes;
using AutoSourcarr.Core.Catalogue.Chapters;
using AutoSourcarr.Core.Concurrency;
using AutoSourcarr.Core.Jobs;
using AutoSourcarr.Core.Matching;
using AutoSourcarr.Core.Persistence;
using AutoSourcarr.Core.Reader;
using AutoSourcarr.Core.Unicode;

namespace AutoSourcarr.Core.Catalogue.Browse;

/// <summary>When reader data is considered old enough to refresh in the background (READ-3).</summary>
public sealed record ReaderFreshness(TimeSpan Feeds, TimeSpan Chapters, int PageSize)
{
    /// <summary>0.6.0: how many Popular/Latest pages the feed crawl saves (BROWSE_PREFETCH_PAGES); deeper pages do not exist.</summary>
    public int FeedPages { get; init; } = 2;
    public static ReaderFreshness Default { get; } = new(TimeSpan.FromMinutes(10), TimeSpan.FromHours(6), 50);
}

/// <summary>
/// The reader catalogue (Sources, Entry, Popular/Latest/Search, Refresh) under READ-3: everything the catalogue already
/// holds is served at once, and old data only schedules a background refresh. Popular/Latest serve the saved feed pages
/// (browse_cache, written by the feed crawl job) and queue a crawl when a page is missing or older than
/// <see cref="ReaderFreshness.Feeds"/>; a missing page answers "preparing" (503 + Retry-After) instead of an empty or
/// unrelated list. Search ranks the local catalogue by title similarity (live per-source search stays with the source
/// browse of the matching tools). Opening an entry queues a chapter refresh of its records when their last check is older
/// than <see cref="ReaderFreshness.Chapters"/>; Refresh fetches the records' chapters now.
/// </summary>
public sealed class ReaderBrowse(SqliteDatabase database, object sourceWriteGate, IReaderCatalogueRead read, ReaderRepository chapters,
    ChapterRefresh refresh, BoundedWorkScheduler io, Func<ReaderFreshness>? freshness = null, TimeProvider? clock = null) : IReaderCatalogue
{
    private CatalogueQueries Queries => new(database, sourceWriteGate, _ => false);
    private readonly TimeProvider _clock = clock ?? TimeProvider.System;
    private readonly Func<ReaderFreshness> _freshness = freshness ?? (() => ReaderFreshness.Default);

    /// <summary>Queues the Popular/Latest crawl (the discovery feed job); true when queued or already running.</summary>
    public Func<bool>? ScheduleFeedRefresh { get; init; }
    /// <summary>Where background chapter refreshes run; none means stored data only.</summary>
    public JobQueue? Jobs { get; init; }
    /// <summary>Refreshes one record's details (metadata hydration) for Refresh with fetch_details.</summary>
    public Action<string, long>? HydrateDetails { get; init; }
    /// <summary>0.6.0: told when the background chapter refresh of a work could not be queued (the read still answers).</summary>
    public Action<long, Exception>? ScheduleFailed { get; init; }

    public Task<JsonObject> SourcesAsync(CancellationToken cancellationToken) => read.SourcesAsync(cancellationToken);

    public async Task<JsonObject> EntryAsync(long entryId, CancellationToken cancellationToken)
    {
        var entry = await read.EntryAsync(entryId, cancellationToken).ConfigureAwait(false);
        ChaptersRead(entryId);
        return entry;
    }

    /// <summary>READ-3 for chapter lists: the stored list is served; old records get a background refresh job.</summary>
    public void ChaptersRead(long entryId)
    {
        // A background refresh that cannot be queued (deleted work, shutdown) never fails the read it follows.
        // 0.6.0: that includes a busy database ("database is locked"); it is reported, not swallowed.
        try { refresh.ScheduleIfStale(Jobs, entryId, _freshness().Chapters); }
        catch (Exception error) when (error is KeyNotFoundException or ObjectDisposedException) { }
        catch (Exception error) when (error is not OperationCanceledException)
        { try { ScheduleFailed?.Invoke(entryId, error); } catch (Exception) { /* reporting never breaks the read */ } }
    }

    public async Task<JsonObject> RefreshAsync(long entryId, bool fetchDetails, bool fetchChapters, CancellationToken cancellationToken)
    {
        _ = await read.EntryAsync(entryId, cancellationToken).ConfigureAwait(false); // 404 for unknown works
        if (fetchDetails && HydrateDetails is { } hydrate)
            foreach (var record in refresh.Records(entryId)) hydrate(record.SourceId, record.MangaId);
        // 0.6.0: the reader waits for this answer, so the refresh ends at REFRESH_OVERALL_TIMEOUT and the stored chapters
        // are answered; records that were not reached stay due for the background refresh.
        if (fetchChapters) await refresh.RefreshEntryAsync(entryId, null, cancellationToken, limited: true).ConfigureAwait(false);
        var entry = await read.EntryAsync(entryId, cancellationToken).ConfigureAwait(false);
        var list = await io.RunAsync(() => chapters.ListChapters(entryId), cancellationToken).ConfigureAwait(false);
        // 0.6.1: this answer is the reader extension's chapter list (Mihon). Its chapter model has no access state, so a
        // chapter no source can serve yet carries the lock in its name, as extensions did themselves before; only in this
        // answer, never stored. The fields content_access and unlock_at are there for a later extension.
        foreach (var row in list)
            if (!ChapterAccess.Readable(ReaderValue.Text(row, "content_access")))
                row["display_name"] = ChapterAccess.NamePrefix + ReaderValue.Text(row, "display_name");
        return new JsonObject { ["entry"] = entry, ["chapters"] = new JsonArray(list.Select(row => (JsonNode)row).ToArray()) };
    }

    public Task<JsonObject> BrowseAsync(ReaderBrowseRequest request, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(request);
        return io.RunAsync(() => Browse(request), cancellationToken);
    }

    /// <summary>0.6.2 (GST-1: a guest cannot change the queue): the same answer from stored data only. A feed that is
    /// missing or old is never a reason to queue the Popular/Latest crawl here; a missing one is still "preparing".</summary>
    public Task<JsonObject> BrowseStoredAsync(ReaderBrowseRequest request, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(request);
        return io.RunAsync(() => Browse(request, schedule: false), cancellationToken);
    }

    /// <summary>The admin catalogue browse: {mode, q, page, min_matches, match_count, sources, sort, page_size}.</summary>
    public Task<JsonObject> BrowseAsync(JsonObject request, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(request);
        string Text(string name, string fallback) => request[name] is JsonValue value && value.TryGetValue<string>(out var text) ? text : fallback;
        int Number(string name, int fallback) => request[name] is JsonValue value && value.TryGetValue<int>(out var number) ? number : fallback;
        var sources = request["sources"] is JsonArray array ? array.Select(item => item is JsonValue value && value.TryGetValue<string>(out var text) ? text : "").Where(text => text.Length > 0).ToArray() : null;
        int? exact = request["match_count"] is JsonValue match && match.TryGetValue<int>(out var count) ? count : null;
        var specification = new ReaderBrowseRequest(Text("mode", "POPULAR").ToUpperInvariant(), Math.Max(1, Number("page", 1)), Text("q", ""), sources,
            Math.Max(0, Number("min_matches", 1)), exact, Text("sort", "relevance"));
        return io.RunAsync(() => Browse(specification, Math.Clamp(Number("page_size", _freshness().PageSize), 1, 500)), cancellationToken);
    }

    private JsonObject Browse(ReaderBrowseRequest request, int? pageSize = null, bool schedule = true)
    {
        var size = Math.Clamp(pageSize ?? _freshness().PageSize, 1, 500);
        var mode = request.Mode.ToUpperInvariant();
        var query = UnicodeText.Trim(request.Query);
        if (mode == "SEARCH" && query.Length == 0) mode = "POPULAR"; // an empty search is a filtered Popular feed
        if (mode == "SEARCH") return Search(request, query, size);
        if (mode is not ("POPULAR" or "LATEST")) throw new ArgumentException("Unknown browse mode");
        var saved = database.Read(DatabaseFile.Catalog, session => session.Query("""
            SELECT cache_key,entry_ids_json,has_next_page,source_errors_json,updated_at FROM browse_cache
            WHERE mode=$mode AND page=$page AND query='' AND source_ids_json='[]' AND min_matches=1 AND exact_match_count IS NULL AND sort='relevance'
            ORDER BY updated_at DESC
            """, ("$mode", mode), ("$page", request.Page)).FirstOrDefault(row => Ids(row.Text("entry_ids_json")).Count > 0));
        if (saved is null)
        {
            // 0.6.0: the crawl saves pages 1..depth only. A deeper page will never exist, so it ends the list instead of
            // answering "preparing" forever and queueing a full feed crawl per attempt.
            if (request.Page > Math.Max(1, _freshness().FeedPages)) return new JsonObject
            {
                ["items"] = new JsonArray(), ["page_size"] = size, ["has_next_page"] = false, ["source_errors"] = new JsonArray(), ["cache_hit"] = true,
                ["persistent_cache"] = true, ["cache_updated_at"] = null, ["cache_age_seconds"] = null, ["refreshing"] = false, ["cataloged_entries"] = 0,
            };
            if (schedule) ScheduleFeedRefresh?.Invoke();
            throw new ReaderBrowsePendingException();
        }
        var age = Age(saved.Text("updated_at"));
        var refreshing = schedule && age > _freshness().Feeds && ScheduleFeedRefresh?.Invoke() == true;
        IReadOnlyList<long> ids = Canonical(Ids(saved.Text("entry_ids_json")));
        if (request.SourceIds is { Count: > 0 }) ids = Queries.SourceScopedEntryIds(ids, request.SourceIds);
        // 0.6.3: a saved feed page is answered whole. The crawl saves BROWSE_PAGE_SIZE works per page and the next page
        // is the next saved page, so cutting it to a smaller requested size hid the rest of each page for good.
        var items = Filter(Queries.Summaries(ids), request).ToArray(); size = Math.Max(size, items.Length);
        return new JsonObject
        {
            ["items"] = new JsonArray(items.Select(item => (JsonNode)item).ToArray()), ["page_size"] = size,
            ["has_next_page"] = saved.Flag("has_next_page") && request.Page < Math.Max(1, _freshness().FeedPages), ["source_errors"] = JsonNode.Parse(saved.Text("source_errors_json", "[]")) ?? new JsonArray(),
            ["cache_hit"] = true, ["persistent_cache"] = true, ["cache_updated_at"] = saved.Text("updated_at"),
            ["cache_age_seconds"] = double.IsFinite(age.TotalSeconds) ? Math.Round(age.TotalSeconds, 3) : null, ["refreshing"] = refreshing, ["cataloged_entries"] = 0,
        };
    }

    private const string EntryIdToken = "__autosourcarr_entry_id__:";

    private JsonObject Search(ReaderBrowseRequest request, string query, int size)
    {
        // The reader source's private exact-entry lookup (0.4.5 federated): a known work is answered from the catalogue in
        // one local read, so adding it to the main library never fans out into title searches on the sources.
        if (query.StartsWith(EntryIdToken, StringComparison.OrdinalIgnoreCase)
            && long.TryParse(query.AsSpan(EntryIdToken.Length), NumberStyles.None, CultureInfo.InvariantCulture, out var wanted) && wanted > 0)
        {
            var found = request.Page == 1 ? Queries.Summaries(Canonical([wanted])).ToArray() : [];
            return new JsonObject
            {
                ["items"] = new JsonArray(found.Select(item => (JsonNode)item).ToArray()), ["page_size"] = size, ["has_next_page"] = false,
                ["source_errors"] = new JsonArray(), ["cache_hit"] = true, ["persistent_cache"] = false, ["catalog_fallback"] = true,
                ["exact_local_match"] = found.Length > 0, ["internal_entry_lookup"] = true,
            };
        }
        var scope = request.SourceIds is { Count: > 0 } ? request.SourceIds : null;
        // 0.6.3: works whose title is exactly the query come first. The 200 candidates below are cut before they are
        // ranked, so with a common word the exact title could be left out of the result.
        IReadOnlyList<long> ids = Queries.ExactSearchEntryIds(query, 200, scope).Concat(Queries.SearchEntryIds(query, 200, null, scope)).Distinct().ToArray();
        var titles = database.Read(DatabaseFile.Catalog, session => ids.ToDictionary(id => id, id => session.Query(
            "SELECT title FROM titles WHERE entry_id=$id UNION SELECT preferred_title FROM entries WHERE id=$id", ("$id", id)).Select(row => row.Text("title")).ToArray()));
        var scored = Filter(Queries.Summaries(ids), request).Select(item =>
        {
            var similarity = titles.GetValueOrDefault(ReaderValue.Integer(item, "canonical_id")) is { Length: > 0 } names ? names.Max(name => TextMatcher.TitleSimilarity(query, name)) : 0;
            item["match_confidence"] = similarity;
            item["discovery_score"] = similarity * 1500 + ReaderValue.Integer(item, "match_count") * 300;
            return item;
        }).ToList();
        var title = (JsonObject item) => UnicodeCaseFold.Fold(ReaderValue.Text(item, "preferred_title"));
        IEnumerable<JsonObject> ordered = request.Sort switch
        {
            "sources" => scored.OrderByDescending(item => ReaderValue.Integer(item, "match_count")).ThenByDescending(item => ReaderValue.Number(item, "discovery_score")).ThenBy(title, StringComparer.Ordinal),
            "title" => scored.OrderBy(title, StringComparer.Ordinal),
            _ => scored.OrderByDescending(item => ReaderValue.Number(item, "discovery_score")).ThenBy(title, StringComparer.Ordinal),
        };
        var items = ordered.Skip((request.Page - 1) * size).Take(size).ToArray();
        return new JsonObject
        {
            ["items"] = new JsonArray(items.Select(item => (JsonNode)item).ToArray()), ["page_size"] = size,
            ["has_next_page"] = scored.Count > request.Page * size, ["source_errors"] = new JsonArray(), ["cache_hit"] = true,
            ["persistent_cache"] = false, ["catalog_fallback"] = true, ["refreshing"] = false, ["cataloged_entries"] = 0,
        };
    }

    private static IEnumerable<JsonObject> Filter(IEnumerable<JsonObject> items, ReaderBrowseRequest request) => items.Where(item =>
    {
        var matches = ReaderValue.Integer(item, "match_count");
        return request.ExactMatchCount is { } exact ? matches == exact : matches >= request.MinimumMatches;
    });

    private List<long> Canonical(IReadOnlyList<long> ids) => database.Read(DatabaseFile.Catalog, session =>
        ids.Select(id => Sharing.PortableIdentityResolver.Canonical(session, id)).Distinct().ToList());

    private static List<long> Ids(string json)
    {
        try { return (JsonNode.Parse(json) as JsonArray ?? new JsonArray()).OfType<JsonValue>().Select(value => value.TryGetValue<long>(out var id) ? id : 0).Where(id => id > 0).ToList(); }
        catch (System.Text.Json.JsonException) { return []; }
    }

    private TimeSpan Age(string value) => DateTimeOffset.TryParse(value, CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal, out var stamp)
        ? TimeSpan.FromSeconds(Math.Max(0, (_clock.GetUtcNow() - stamp).TotalSeconds)) : TimeSpan.MaxValue;
}

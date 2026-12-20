using System.Globalization;
using System.Text.Json.Nodes;
using AutoSourcarr.Core.Persistence;
using AutoSourcarr.Core.Settings;

namespace AutoSourcarr.Core.Catalogue;

/// <summary>
/// Status page counts (port of service.status_stats / status_stats_snapshot): one owned scan at a time,
/// the last result served for 15 seconds so polling never stacks database and folder scans.
/// Duplicate counts come from the last completed duplicate review snapshot (phase 8, <paramref name="duplicates"/>:
/// DuplicateMatching.SnapshotSummary); without it they are reported as not available.
/// 0.6.0: also the app's own library counts, the "performance" values the Status page shows (settings, the crawler's
/// state) and job counts (<paramref name="activeJobs"/>: JobQueue.Active). The data folder is counted in the background,
/// at most every 10 minutes and without the CBZ library, whose size comes from the library tables.
/// </summary>
public sealed class CatalogueStatusStats(SqliteDatabase database, Func<AutoSourcarrSettings> settings, TimeProvider? clock = null, Func<JsonObject>? duplicates = null,
    Func<int>? pausedSources = null, Func<IReadOnlyCollection<string>, int>? activeJobs = null, Func<bool>? translationEnabled = null)
{
    private const string CrawlerJob = "continuous-catalogue-discovery", CrawlerCursorKey = "continuous_catalog_cursor";
    private static readonly TimeSpan FolderFreshness = TimeSpan.FromMinutes(10);
    private readonly Lock _folderGate = new();
    private (long At, long Files, long Bytes)? _folder;
    private Task? _folderScan;
    private static readonly string[] StatusLabels = ["Unknown", "Ongoing", "Completed", "Licensed", "Publishing finished", "Cancelled", "Hiatus"];
    private readonly TimeProvider _clock = clock ?? TimeProvider.System;
    private readonly SemaphoreSlim _refresh = new(1, 1);
    private (long At, JsonObject Value)? _cached;

    public async Task<JsonObject> SnapshotAsync(CancellationToken cancellationToken = default)
    {
        var now = _clock.GetTimestamp();
        if (_cached is { } cached && _clock.GetElapsedTime(cached.At, now) < TimeSpan.FromSeconds(15))
            return With(cached.Value, _clock.GetElapsedTime(cached.At, now).TotalSeconds);
        await _refresh.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            if (_cached is { } fresh && _clock.GetElapsedTime(fresh.At, _clock.GetTimestamp()) < TimeSpan.FromSeconds(15))
                return With(fresh.Value, _clock.GetElapsedTime(fresh.At, _clock.GetTimestamp()).TotalSeconds);
            var value = await Task.Run(Build, cancellationToken).ConfigureAwait(false);
            _cached = (_clock.GetTimestamp(), value);
            return With(value, 0);
        }
        finally { _refresh.Release(); }
    }

    private static JsonObject With(JsonObject value, double age)
    {
        var copy = (JsonObject)value.DeepClone();
        copy["cache_age_seconds"] = Math.Round(age, 3);
        return copy;
    }

    public JsonObject Build()
    {
        var catalog = database.Read(DatabaseFile.Catalog, session =>
        {
            long Count(string sql) => Convert.ToInt64(session.Scalar(sql) ?? 0L, CultureInfo.InvariantCulture);
            var entries = Count("SELECT COUNT(*) FROM entries");
            var matched = Count("SELECT COUNT(DISTINCT entry_id) FROM source_matches WHERE active=1");
            var statuses = new JsonObject();
            foreach (var row in session.Query("SELECT status, COUNT(*) n FROM entries GROUP BY status ORDER BY status"))
            {
                var status = row.Integer("status");
                statuses[status is >= 0 and < 7 ? StatusLabels[(int)status] : "Status " + status.ToString(CultureInfo.InvariantCulture)] = row.Integer("n");
            }
            var latest = session.Scalar("SELECT MAX(updated_at) FROM browse_cache");
            JsonObject cursor;
            try { cursor = session.Scalar("SELECT value FROM settings WHERE key=$key", ("$key", CrawlerCursorKey)) is string text ? JsonNode.Parse(text) as JsonObject ?? new JsonObject() : new JsonObject(); }
            catch (System.Text.Json.JsonException) { cursor = new JsonObject(); }
            return new JsonObject
            {
                ["catalog"] = new JsonObject
                {
                    ["entries"] = entries,
                    ["matched_entries"] = matched,
                    ["unmatched_entries"] = Math.Max(0, entries - matched),
                    ["source_matches"] = Count("SELECT COUNT(*) FROM source_matches WHERE active=1"),
                    ["manual_matches"] = Count("SELECT (SELECT COUNT(*) FROM source_matches WHERE active=1 AND locked=1) + (SELECT COUNT(*) FROM source_variants WHERE active=1 AND locked=1)"),
                    ["alternate_source_records"] = Count("SELECT COUNT(*) FROM source_variants WHERE active=1"),
                    ["merged_aliases"] = Count("SELECT COUNT(*) FROM entry_aliases"),
                    ["possible_duplicates"] = null,
                    ["duplicate_groups"] = null,
                    ["duplicate_snapshot_ready"] = false,
                    ["duplicate_snapshot_age_seconds"] = null,
                    ["reviewed_nonduplicates"] = Count("SELECT COUNT(*) FROM duplicate_reviews WHERE decision='not_duplicate'"),
                    ["duplicate_review_history"] = Count("SELECT COUNT(*) FROM duplicate_review_history"),
                    ["entries_with_additional_matches"] = Count("SELECT COUNT(DISTINCT entry_id) FROM source_variants WHERE active=1"),
                    ["translated_titles"] = Count("SELECT COUNT(*) FROM titles WHERE title_type IN ('translated-origin','translated-literal')"),
                    ["deleted_entries"] = Count("SELECT COUNT(*) FROM deleted_entries_history"),
                    ["deleted_source_records"] = Count("SELECT COUNT(*) FROM deleted_source_records"),
                    // 0.6.0: counts for the sidebar badges, so the UI needs no extra request: entries with a provider link the
                    // owner marked "needs review", and mixed-entry findings nobody reviewed yet (same rule as MixedEntries.Candidates).
                    ["identity_reviews_open"] = Count("SELECT COUNT(DISTINCT entry_id) FROM portable_identity_reviews WHERE decision='needs-review'"),
                    ["mixed_entries_needs_review"] = Count("SELECT COUNT(*) FROM mixed_entry_findings f LEFT JOIN mixed_entry_reviews r ON r.fingerprint=f.fingerprint WHERE r.fingerprint IS NULL AND f.state='needs_review'"),
                    ["publication_statuses"] = statuses
                },
                ["sources"] = new JsonObject
                {
                    ["families"] = Count("SELECT COUNT(*) FROM (SELECT 1 FROM source_config WHERE available=1 GROUP BY name, base_url)"),
                    ["enabled_families"] = Count("SELECT COUNT(*) FROM (SELECT 1 FROM source_config WHERE available=1 AND enabled_language=1 GROUP BY name, base_url)"),
                    ["variants"] = Count("SELECT COUNT(*) FROM source_config WHERE available=1"),
                    ["enabled_variants"] = Count("SELECT COUNT(*) FROM source_config WHERE available=1 AND enabled_language=1"),
                    ["search_variants"] = Count("SELECT COUNT(*) FROM source_config WHERE available=1 AND enabled_language=1 AND enabled_search=1"),
                    ["chapter_variants"] = Count("SELECT COUNT(*) FROM source_config WHERE available=1 AND enabled_language=1 AND enabled_chapters=1"),
                    ["unavailable_variants"] = Count("SELECT COUNT(*) FROM source_config WHERE available=0"),
                    // Sources paused after repeated real failures (local timeouts and deferrals never count, hard rule 3).
                    ["temporarily_paused_variants"] = pausedSources?.Invoke() ?? 0
                },
                ["cache"] = new JsonObject
                {
                    ["persistent_browse_feeds"] = Count("SELECT COUNT(*) FROM browse_cache"),
                    ["latest_browse_refresh"] = latest is null or DBNull ? "" : Convert.ToString(latest, CultureInfo.InvariantCulture),
                    ["translation_cache_rows"] = Count("SELECT COUNT(*) FROM translation_cache")
                },
                // 0.6.0: the app's own library (membership and CBZ downloads), so Status needs no main Suwayomi for them.
                ["library"] = new JsonObject
                {
                    ["entries"] = Count("SELECT COUNT(*) FROM library_series WHERE in_library=1"),
                    ["downloaded_chapters"] = Count("SELECT COUNT(*) FROM library_downloads"),
                    ["downloaded_bytes"] = Count("SELECT COALESCE(SUM(bytes),0) FROM library_downloads")
                },
                ["crawler_cursor"] = cursor
            };
        });
        var chapters = database.Read(DatabaseFile.Origins, session =>
        {
            long Count(string sql) => Convert.ToInt64(session.Scalar(sql) ?? 0L, CultureInfo.InvariantCulture);
            return new JsonObject
            {
                ["virtual_chapters"] = Count("SELECT COUNT(*) FROM virtual_chapters WHERE hidden=0"),
                ["chapter_candidates"] = Count("SELECT COUNT(*) FROM chapter_candidates WHERE active=1"),
                ["served_history"] = Count("SELECT COUNT(*) FROM origin_history")
            };
        });
        if (duplicates?.Invoke() is { } summary && summary["ready"] is JsonValue ready && ready.TryGetValue<bool>(out var isReady) && isReady)
        {
            var counts = catalog["catalog"]!.AsObject();
            counts["possible_duplicates"] = summary["entries"]?.DeepClone();
            counts["duplicate_groups"] = summary["groups"]?.DeepClone();
            counts["duplicate_snapshot_ready"] = true;
            counts["duplicate_snapshot_age_seconds"] = summary["age_seconds"]?.DeepClone();
        }
        var current = settings();
        var (covers, coverBytes) = Folder(Path.Combine(current.DataDir, "cover-cache"), "*.img", recursive: false);
        var cache = catalog["cache"]!.AsObject();
        cache["cover_files"] = covers;
        cache["cover_bytes"] = coverBytes;
        var paths = database.Paths; // live paths: a database move switches them without a restart
        var databaseFiles = new[] { paths.Catalog, paths.Origins }.SelectMany(path => new[] { path, path + "-wal", path + "-shm" }).Where(File.Exists).ToArray();
        var databaseBytes = databaseFiles.Sum(path => { try { return new FileInfo(path).Length; } catch (IOException) { return 0L; } });
        var library = (JsonObject)catalog["library"]!;
        // The first count is waited for briefly (small installs answer at once); a large folder answers "scanning".
        var folder = DataFolder(current, TimeSpan.FromSeconds(2));
        // The folder count leaves the database files out (an open WAL's size in a folder listing can be stale); their
        // exact sizes are added here. They are part of the data folder unless the databases were moved.
        var inside = Under(paths.Directory, current.DataDir);
        catalog["chapters"] = chapters;
        catalog["storage"] = new JsonObject
        {
            ["database_dir"] = paths.Directory,
            ["database_bytes"] = databaseBytes,
            ["database_files"] = databaseFiles.Length,
            ["data_dir"] = current.DataDir,
            ["data_bytes"] = folder is { } data ? data.Bytes + (inside ? databaseBytes : 0) : null,
            ["data_files"] = folder is { } dataFiles ? dataFiles.Files + (inside ? databaseFiles.Length : 0) : null,
            ["total_bytes"] = folder is { } counted ? counted.Bytes + databaseBytes : null,
            ["total_files"] = folder is { } files ? files.Files + databaseFiles.Length : null,
            ["scanning"] = folder is null,
            ["library_bytes"] = library["downloaded_bytes"]!.DeepClone(),
            ["library_files"] = library["downloaded_chapters"]!.DeepClone()
        };
        var cursorState = (JsonObject)catalog["crawler_cursor"]!;
        catalog.Remove("crawler_cursor");
        cache["active_background_refreshes"] = activeJobs?.Invoke(["catalogue-feed-refresh"]);
        cache["translation_jobs"] = activeJobs?.Invoke(["translation-enrichment"]);
        catalog["performance"] = new JsonObject
        {
            ["interactive_source_timeout"] = current.InteractiveSourceTimeout, ["interactive_overall_timeout"] = current.InteractiveOverallTimeout,
            ["federated_source_timeout"] = current.FederatedSourceTimeout, ["federated_overall_timeout"] = current.FederatedOverallTimeout,
            ["max_source_concurrency"] = current.MaxSourceConcurrency, ["source_host_work_concurrency"] = current.SourceHostWorkConcurrency,
            ["background_source_concurrency"] = current.BackgroundSourceConcurrency, ["background_task_concurrency"] = current.BackgroundTaskConcurrency,
            ["import_resolve_concurrency"] = current.ImportResolveConcurrency, ["browse_prefetch_pages"] = current.BrowsePrefetchPages,
            ["items_per_source"] = current.FederatedItemsPerSource, ["manual_search_alias_limit"] = current.ManualSearchAliasLimit,
            ["translation_enabled"] = translationEnabled?.Invoke(), ["translation_target_languages"] = current.TranslationTargetLanguages,
            ["translation_concurrency"] = current.TranslationConcurrency, ["cover_fetch_concurrency"] = current.CoverFetchConcurrency,
            // The setting, and whether the crawler job is queued or running right now (null: not known here).
            ["continuous_catalog_discovery"] = current.ContinuousCatalogDiscovery,
            ["continuous_catalog_running"] = activeJobs?.Invoke([CrawlerJob]) is { } crawling ? crawling > 0 : null,
            ["continuous_catalog_cursor"] = cursorState
        };
        catalog["captured_at"] = DateTimeOffset.UtcNow.ToString("O", CultureInfo.InvariantCulture);
        return catalog;
    }

    /// <summary>Counts the data folder now (tests; the Status page uses the background count).</summary>
    public Task RefreshStorageAsync() { var current = settings(); return StartFolderScan(current, force: true); }

    private (long Files, long Bytes)? DataFolder(AutoSourcarrSettings current, TimeSpan wait)
    {
        Task? scan = null;
        lock (_folderGate)
            if (_folder is not { } known || _clock.GetElapsedTime(known.At) > FolderFreshness) scan = StartFolderScan(current, force: false);
        if (scan is not null && _folder is null)
            try { scan.Wait(wait); } catch (AggregateException) { }
        lock (_folderGate) return _folder is { } value ? (value.Files, value.Bytes) : null;
    }

    private Task StartFolderScan(AutoSourcarrSettings current, bool force)
    {
        lock (_folderGate)
        {
            if (_folderScan is { IsCompleted: false } running && !force) return running;
            var skip = Library.LibraryOptions.For(current).Root;
            var paths = database.Paths;
            var databases = new[] { paths.Catalog, paths.Origins }.SelectMany(path => new[] { path, path + "-wal", path + "-shm" }).Select(Path.GetFullPath)
                .ToHashSet(OperatingSystem.IsWindows() ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal);
            return _folderScan = Task.Run(() =>
            {
                var result = Folder(current.DataDir, "*", recursive: true, skip, databases);
                lock (_folderGate) _folder = (_clock.GetTimestamp(), result.Files, result.Bytes);
            });
        }
    }

    private static bool Under(string path, string root)
    {
        try
        {
            var full = Path.GetFullPath(path).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar) + Path.DirectorySeparatorChar;
            var parent = Path.GetFullPath(root).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar) + Path.DirectorySeparatorChar;
            return full.StartsWith(parent, OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal);
        }
        catch (Exception error) when (error is ArgumentException or IOException or NotSupportedException) { return false; }
    }

    /// <summary>Files and bytes of a folder; <paramref name="skip"/> (the CBZ library) is not entered at all, <paramref name="except"/> files are not counted.</summary>
    private static (long Files, long Bytes) Folder(string path, string pattern, bool recursive, string? skip = null, HashSet<string>? except = null)
    {
        if (!Directory.Exists(path))
            return (0, 0);
        long files = 0, bytes = 0;
        var options = new EnumerationOptions { RecurseSubdirectories = false, IgnoreInaccessible = true, AttributesToSkip = FileAttributes.ReparsePoint };
        var pending = new Stack<DirectoryInfo>();
        pending.Push(new DirectoryInfo(path));
        while (pending.TryPop(out var folder))
        {
            try
            {
                foreach (var file in folder.EnumerateFiles(pattern, options))
                {
                    if (except is not null && except.Contains(file.FullName)) continue;
                    files++;
                    try { bytes += file.Length; }
                    catch (IOException) { }
                }
                if (!recursive) continue;
                foreach (var child in folder.EnumerateDirectories("*", options))
                    if (skip is null || !Under(child.FullName, skip)) pending.Push(child);
            }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException) { } // a folder removed or closed during the count
        }
        return (files, bytes);
    }
}

using System.Collections.Concurrent;
using System.Globalization;
using AutoSourcarr.Core.Jobs;
using ImageMagick;

namespace AutoSourcarr.Core.Library;

/// <summary>
/// The CBZ downloader (CHAP-7, "per-source downloads"): one job per source on the shared JobQueue (job key
/// "source:&lt;id&gt;", so a source never downloads two chapters at once while different sources run side by side up to
/// the job type's run limit), chapters in queue order, a pause between pages and between chapters, page retries with
/// back-off, resumable staging and atomic files. Pausing stops every lane; a running chapter is put back in the queue
/// and resumes from its staged pages.
/// </summary>
public sealed class LibraryDownloads : IAsyncDisposable
{
    /// <summary>Per-source download lanes: at most four sources at once, never two chapters of one source.</summary>
    public static readonly JobType DownloadJob = new("library-download", "Download chapters", JobPriority.Low, JobFlags.LongRunning,
        RunLimit: 4, StallTimeout: TimeSpan.FromMinutes(10));

    private readonly LibraryStore _store;
    private readonly ILibraryCatalogue _catalogue;
    private readonly IChapterPageSource _pages;
    private readonly JobQueue _jobs;
    private readonly LibraryOptions _options;
    private readonly TimeProvider _time;
    private readonly object _gate = new();
    /// <summary>One writer per series folder: lanes of different sources may finish chapters of one series at once.</summary>
    private readonly ConcurrentDictionary<string, SemaphoreSlim> _folders = new(StringComparer.OrdinalIgnoreCase);
    private CancellationTokenSource _pause = new();
    private bool _disposed;

    public LibraryDownloads(LibraryStore store, ILibraryCatalogue catalogue, IChapterPageSource pages, JobQueue jobs, LibraryOptions options, TimeProvider? time = null)
    {
        _store = store; _catalogue = catalogue; _pages = pages; _jobs = jobs; _options = options; _time = time ?? TimeProvider.System;
    }

    public LibraryOptions Options => _options;

    /// <summary>Restart recovery and first start: interrupted chapters go back to the queue, then every lane starts.</summary>
    public void Start()
    {
        _store.ResetInterrupted();
        SweepStaging();
        // 0.6.0: a reset or restore cancels every lane (JobQueue.StopBackgroundAsync); they start again when it is over.
        // Before, the queue showed STARTED with queued chapters and nothing downloaded until something else kicked it.
        lock (_gate) if (!_listening && !_disposed) { _listening = true; _jobs.BackgroundResumed += Resumed; }
        Kick();
    }

    private bool _listening;

    private void Resumed()
    {
        lock (_gate) if (_disposed) return;
        SweepStaging();
        Kick();
    }

    /// <summary>
    /// Starts (or joins) the lane of every source with queued chapters, unless downloads are paused, background work is
    /// paused (it is kicked again on resume) or the library folder just refused a write (<see cref="Blocked"/>).
    /// </summary>
    public void Kick()
    {
        if (_store.Paused || _jobs.Paused || Blocked) return;
        foreach (var source in _store.QueuedSources()) Ensure(source);
    }

    // ---- staging and the library folder (0.6.0) --------------------------------------------------------------------

    /// <summary>How long every lane stays stopped after the library folder refused a write (the owner's Start ends it at once).</summary>
    internal static readonly TimeSpan WriteBlock = TimeSpan.FromMinutes(15);
    private long _blockedUntil;

    /// <summary>True while the lanes wait after a library write error (full disk, read-only or unmounted folder).</summary>
    public bool Blocked => Volatile.Read(ref _blockedUntil) > _time.GetUtcNow().UtcTicks;

    /// <summary>Removes the staged pages of one chapter (it left the queue or failed for good).</summary>
    public void DropStaging(long chapterId) => CbzFiles.TryDeleteFolder(Path.Combine(_options.StagingRoot, chapterId.ToString(CultureInfo.InvariantCulture)));

    /// <summary>
    /// Removes staging folders no queued or downloading chapter owns (left by failed or removed chapters, a reset or an
    /// older version). Before 0.6.0 staging was only deleted after a successful download and grew without limit.
    /// </summary>
    public int SweepStaging()
    {
        var removed = 0;
        try
        {
            if (!Directory.Exists(_options.StagingRoot)) return 0;
            var pending = _store.Pending();
            foreach (var folder in Directory.EnumerateDirectories(_options.StagingRoot))
            {
                if (long.TryParse(Path.GetFileName(folder), NumberStyles.None, CultureInfo.InvariantCulture, out var chapterId) && pending.Contains(chapterId)) continue;
                CbzFiles.TryDeleteFolder(folder);
                removed++;
            }
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException) { /* Swept again at the next start. */ }
        return removed;
    }

    /// <summary>
    /// Whether a failed write means the library folder itself cannot take files (disk full, quota, read-only, not mounted)
    /// and not only this chapter: the error says so, or a small test file cannot be written either.
    /// </summary>
    private bool LibraryRefusesWrites(Exception error)
    {
        // ERROR_DISK_FULL / ERROR_HANDLE_DISK_FULL (Windows HRESULTs), ENOSPC / EDQUOT (raw errno on Linux).
        if (error is IOException && error.HResult is unchecked((int)0x80070070) or unchecked((int)0x80070027) or 28 or 122) return true;
        var probe = Path.Combine(_options.Root, ".autosourcarr-write-test-" + Guid.NewGuid().ToString("N"));
        try
        {
            Directory.CreateDirectory(_options.Root);
            File.WriteAllBytes(probe, new byte[4096]);
            return false;
        }
        catch (Exception failed) when (failed is IOException or UnauthorizedAccessException) { return true; }
        finally { CbzFiles.TryDelete(probe); }
    }

    public bool Paused => _store.Paused;

    /// <summary>Stops all lanes; running chapters return to the queue and resume later.</summary>
    public void Pause()
    {
        _store.Paused = true;
        CancellationTokenSource old;
        lock (_gate) { old = _pause; _pause = new CancellationTokenSource(); }
        // Not disposed: a lane may still be linking to it; cancelling is what stops the lanes.
        old.Cancel();
    }

    public void Resume()
    {
        _store.Paused = false;
        // The owner's Start also ends the wait after a library write error.
        Volatile.Write(ref _blockedUntil, 0);
        Kick();
    }

    /// <summary>The queue in the shape of the 0.4.5 download page (state, queue rows with manga/chapter, revision).</summary>
    public System.Text.Json.Nodes.JsonObject Snapshot(Func<long, string> title)
    {
        ArgumentNullException.ThrowIfNull(title);
        var items = _store.Queue();
        var started = !_store.Paused;
        var rows = new System.Text.Json.Nodes.JsonArray();
        var position = 0;
        foreach (var item in items)
        {
            rows.Add(new System.Text.Json.Nodes.JsonObject
            {
                ["state"] = item.State switch { "downloading" => "DOWNLOADING", "failed" => "ERROR", LibraryStore.CancelledState => "CANCELLED", _ => "QUEUED" },
                ["progress"] = item.Progress, ["tries"] = item.Tries, ["position"] = position++, ["error"] = item.Error,
                ["source"] = new System.Text.Json.Nodes.JsonObject { ["id"] = item.SourceId, ["name"] = item.SourceName },
                ["chapter"] = new System.Text.Json.Nodes.JsonObject
                {
                    ["id"] = item.ChapterId, ["name"] = ComicInfoDocument.ChapterTitle(item.Chapter),
                    ["number"] = LibraryNames.Known(item.Chapter.Number) ? item.Chapter.Number : null,
                },
                ["manga"] = new System.Text.Json.Nodes.JsonObject { ["id"] = item.EntryId, ["title"] = title(item.EntryId) },
                ["queued_at"] = item.QueuedAt,
            });
        }
        return new System.Text.Json.Nodes.JsonObject
        {
            ["state"] = started ? "STARTED" : "STOPPED", ["queue"] = rows, ["revision"] = LibraryStore.QueueRevision(started, items),
            ["library_root"] = _options.Root,
        };
    }

    public async ValueTask DisposeAsync()
    {
        CancellationTokenSource pause;
        lock (_gate) { if (_disposed) return; _disposed = true; pause = _pause; if (_listening) _jobs.BackgroundResumed -= Resumed; }
        await pause.CancelAsync().ConfigureAwait(false);
        pause.Dispose();
    }

    private void Ensure(string sourceId)
    {
        lock (_gate) if (_disposed) return;
        var name = _store.Next(sourceId)?.SourceName ?? "";
        JobHandle handle;
        try
        {
            handle = _jobs.Enqueue(DownloadJob, "source:" + sourceId, context => DrainAsync(sourceId, context),
                title: name.Length > 0 ? "Download chapters · " + name : "Download chapters", context: sourceId);
        }
        catch (ObjectDisposedException) { return; }
        // A chapter queued while the lane was finishing merges into the ending job; look again once it has ended.
        _ = handle.Completion.ContinueWith(task =>
        {
            try
            {
                lock (_gate) if (_disposed) return;
                // 0.6.0: also after a cancelled lane (a person's Cancel stops its chapter, not the source's queue). A failed
                // or frozen lane is started again by the monitoring tick, not at once (a lane that fails at once would spin);
                // a lane stopped by a background pause is started again when background work resumes.
                if (task.Status == TaskStatus.RanToCompletion && task.Result is JobOutcome.Completed or JobOutcome.Cancelled
                    && !_store.Paused && !_jobs.Paused && !Blocked && _store.HasQueued(sourceId)) Ensure(sourceId);
            }
            catch (Exception error) when (error is ObjectDisposedException or InvalidOperationException) { /* Shutting down. */ }
        }, CancellationToken.None, TaskContinuationOptions.None, TaskScheduler.Default);
    }

    private CancellationToken PauseToken() { lock (_gate) return _pause.Token; }

    /// <summary>How long a lane waits after a local deferral before it gives the queue back.</summary>
    private static readonly TimeSpan DeferralPause = TimeSpan.FromSeconds(30);

    private async Task DrainAsync(string sourceId, JobContext job)
    {
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(job.CancellationToken, PauseToken());
        var token = linked.Token;
        var done = 0;
        while (!token.IsCancellationRequested && !_store.Paused && !Blocked)
        {
            var item = _store.Next(sourceId);
            if (item is null) break;
            if (!_store.Start(item.ChapterId)) continue;
            job.Report(done, null, "Downloading " + ComicInfoDocument.ChapterTitle(item.Chapter));
            try
            {
                await DownloadAsync(item, job, token).ConfigureAwait(false);
                done++;
            }
            catch (OperationCanceledException) when (token.IsCancellationRequested)
            {
                // 0.6.0: the lane starts again after any stop, so a person's Cancel (Tasks) now stops this chapter itself:
                // it stays in the queue as cancelled (its own state, not a failure) until the owner retries it. A chapter the watchdog had to stop three times
                // fails too instead of freezing the lane for ever. Every other stop (pause, shutdown, reset) resumes it.
                if (job.CancelledByUser) { _store.Cancel(item, "Download cancelled in Tasks; Retry queues it again"); DropStaging(item.ChapterId); }
                else if (job.CancellationToken.IsCancellationRequested && !_jobs.Paused && _stops.AddOrUpdate(item.ChapterId, 1, (_, count) => count + 1) >= 3)
                {
                    _stops.TryRemove(item.ChapterId, out _);
                    _store.Fail(item, "The download was stopped three times before it finished (no progress)");
                    DropStaging(item.ChapterId);
                }
                else _store.Requeue(item.ChapterId);
                if (job.CancellationToken.IsCancellationRequested) throw;
                break;
            }
            catch (LibraryWriteException error)
            {
                // 0.6.0: the library folder cannot take files. The chapter keeps its staged pages and its place, and every
                // lane stops with this error; before, each queued chapter was fetched completely and then failed at packing.
                _store.Requeue(item.ChapterId);
                Volatile.Write(ref _blockedUntil, (_time.GetUtcNow() + WriteBlock).UtcTicks);
                throw new IOException(error.Message + " Downloads wait " + ((int)WriteBlock.TotalMinutes).ToString(CultureInfo.InvariantCulture)
                    + " minutes before they try again; Start in the download queue tries at once.", error.InnerException);
            }
            catch (AutoSourcarr.Core.Sources.ChapterLockedException error)
            {
                // 0.6.1 (hard rule 3): the chapter is locked at its source. That is no failed download and no source failure:
                // it leaves the queue without a "failed" row or a used try, and monitoring queues it when it is unlocked.
                _store.DropLocked(item, error.Message);
                DropStaging(item.ChapterId);
            }
            catch (Exception error) when (error is not OperationCanceledException && AutoSourcarr.Core.Sources.SourceResultTracker.IsLocal(error))
            {
                // Hard rule 3: a local capacity deferral or timeout is no failed chapter: it goes back to the queue, without
                // a "failed" history row, and the lane waits before it stops (the next drain would otherwise start at once
                // and loop while the engine stays busy or unavailable).
                _store.Requeue(item.ChapterId);
                try { await Task.Delay(DeferralPause, _time, token).ConfigureAwait(false); }
                catch (OperationCanceledException) when (!job.CancellationToken.IsCancellationRequested) { }
                break;
            }
            catch (Exception error)
            {
                _store.Fail(item, error.Message);
                // 0.6.0: a failed chapter keeps no staged pages (they were never deleted and filled the data folder).
                DropStaging(item.ChapterId);
            }
            try { await Task.Delay(_options.ChapterDelay, _time, token).ConfigureAwait(false); }
            catch (OperationCanceledException) when (!job.CancellationToken.IsCancellationRequested) { break; }
        }
        job.CancellationToken.ThrowIfCancellationRequested();
        job.Result(done == 1 ? "1 chapter downloaded" : done.ToString(CultureInfo.InvariantCulture) + " chapters downloaded");
    }

    /// <summary>Downloads one chapter into the library (also used directly by tests and the safe pipeline check).</summary>
    internal async Task DownloadAsync(DownloadItem item, JobContext? job, CancellationToken token)
    {
        var series = _catalogue.Series(item.EntryId) ?? throw new KeyNotFoundException("Work no longer exists");
        var place = _store.Series(item.EntryId) ?? throw new LibraryConflictException("Work is not in the library");
        var chapter = _catalogue.Chapters(item.EntryId).FirstOrDefault(row => row.ChapterId == item.ChapterId) ?? item.Chapter;
        // 0.6.1: queued while it could be read, locked at its source since: nothing is requested (hard rule 3).
        if (chapter.Locked) throw new AutoSourcarr.Core.Sources.ChapterLockedException(chapter.SourceName, chapter.Access == "scheduled" ? chapter.UnlockAt : 0);
        var resolved = await _pages.ResolveAsync(item.ChapterId, token).ConfigureAwait(false);
        if (resolved.Count <= 0) throw new InvalidDataException("Source returned no chapter pages");

        var staging = Path.Combine(_options.StagingRoot, item.ChapterId.ToString(CultureInfo.InvariantCulture));
        PrepareStaging(staging, resolved);
        var files = new List<string>(resolved.Count);
        for (var index = 0; index < resolved.Count; index++)
        {
            if (CbzFiles.StagedPage(staging, index) is { } staged) { files.Add(staged); continue; }
            var image = await FetchPageAsync(resolved, index, token).ConfigureAwait(false);
            files.Add(CbzFiles.StagePage(staging, index, image));
            _store.Progress(item.ChapterId, (index + 1) / (double)resolved.Count);
            job?.Report(index + 1, resolved.Count, ComicInfoDocument.ChapterTitle(chapter));
            if (index + 1 < resolved.Count) await Task.Delay(_options.PageDelay, _time, token).ConfigureAwait(false);
        }
        token.ThrowIfCancellationRequested();

        var named = series with { Title = place.SeriesName };
        var folder = LibraryNames.Inside(_options.Root, place.Folder);
        // The folder step runs alone per series: the partial-file cleanup must not remove another lane's chapter in
        // progress, and cover.jpg / details.json are written by one lane at a time.
        var writer = _folders.GetOrAdd(place.Folder, _ => new SemaphoreSlim(1, 1));
        await writer.WaitAsync(token).ConfigureAwait(false);
        try
        {
            await WriteChapterAsync(item, place, named, chapter, folder, files, resolved, token).ConfigureAwait(false);
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException && LibraryRefusesWrites(error))
        {
            throw new LibraryWriteException("The library folder " + _options.Root + " cannot be written (disk full, read-only or not mounted?): " + error.Message, error);
        }
        finally { writer.Release(); }
        CbzFiles.TryDeleteFolder(staging);
        _stops.TryRemove(item.ChapterId, out _);
    }

    /// <summary>The library folder itself refused a write: nothing more is fetched until it works again.</summary>
    private sealed class LibraryWriteException(string message, Exception inner) : Exception(message, inner);

    /// <summary>How often the job of a chapter was stopped from outside (watchdog) since its last finished attempt.</summary>
    private readonly ConcurrentDictionary<long, int> _stops = new();

    private async Task WriteChapterAsync(DownloadItem item, LibrarySeries place, LibrarySeriesInfo named, LibraryChapterInfo chapter, string folder,
        List<string> files, LibraryChapterPages resolved, CancellationToken token)
    {
        Directory.CreateDirectory(folder);
        CbzFiles.RemovePartials(folder);
        var fileName = LibraryNames.ChapterFile(place.Folder, chapter.Number, chapter.Volume, ComicInfoDocument.ChapterTitle(chapter));
        var relative = place.Folder + "/" + fileName;
        if (_store.FileOwner(relative) is { } owner && owner != item.ChapterId)
        {
            fileName = LibraryNames.ChapterFile(place.Folder, chapter.Number, chapter.Volume, ComicInfoDocument.ChapterTitle(chapter), item.ChapterId);
            relative = place.Folder + "/" + fileName;
        }
        var target = LibraryNames.Inside(_options.Root, place.Folder, fileName);
        // The series files first: a failure there (a full disk) leaves no visible CBZ without a download record.
        await WriteSeriesFilesAsync(place, named, files[0], token).ConfigureAwait(false);
        var existed = File.Exists(target);
        var bytes = CbzFiles.Pack(target, files, ComicInfoDocument.Build(named, chapter, files.Count));
        var hadPrevious = _store.Downloaded(item.EntryId).TryGetValue(item.ChapterId, out var previous);
        try { _store.Complete(item, relative, files.Count, bytes, resolved.CandidateId); }
        catch
        {
            // Not recorded: a new file must not stay in the library as if it were downloaded.
            if (!existed) CbzFiles.TryDelete(target);
            throw;
        }
        // A renumbered chapter keeps one file: the old name goes once the new one is recorded.
        if (hadPrevious && previous != relative) DeleteRelative(previous!);
    }

    private static void PrepareStaging(string staging, LibraryChapterPages resolved)
    {
        // Staged pages belong to one serving candidate; a different candidate (or page count) starts over.
        var marker = Path.Combine(staging, "candidate.txt");
        var expected = resolved.CandidateId.ToString(CultureInfo.InvariantCulture) + ":" + resolved.Count.ToString(CultureInfo.InvariantCulture);
        if (Directory.Exists(staging) && (!File.Exists(marker) || File.ReadAllText(marker).Trim() != expected)) CbzFiles.TryDeleteFolder(staging);
        Directory.CreateDirectory(staging);
        if (!File.Exists(marker)) CbzFiles.WriteAtomic(marker, System.Text.Encoding.ASCII.GetBytes(expected));
    }

    private async Task<LibraryImage> FetchPageAsync(LibraryChapterPages resolved, int index, CancellationToken token)
    {
        for (var attempt = 1; ; attempt++)
        {
            try
            {
                var image = await _pages.PageAsync(resolved, index, token).ConfigureAwait(false);
                if (image.Content.Length == 0 || image.Content.Length > _options.MaximumImageBytes)
                    throw new InvalidDataException(FormattableString.Invariant($"Page {index + 1} is empty or larger than the page limit"));
                if (!CbzFiles.IsImage(image.Content)) throw new InvalidDataException(FormattableString.Invariant($"Page {index + 1} is not an image"));
                return image;
            }
            catch (Exception error) when (error is not OperationCanceledException && attempt < Math.Max(1, _options.PageAttempts))
            {
                var delay = TimeSpan.FromTicks(_options.RetryDelay.Ticks * (1L << Math.Min(attempt - 1, 6)));
                await Task.Delay(delay, _time, token).ConfigureAwait(false);
            }
        }
    }

    private async Task WriteSeriesFilesAsync(LibrarySeries place, LibrarySeriesInfo series, string firstPage, CancellationToken token)
    {
        var cover = LibraryNames.Inside(_options.Root, place.Folder, CbzFiles.CoverName);
        if (!File.Exists(cover))
        {
            LibraryImage? image = null; var failed = false;
            try { image = await _pages.CoverAsync(place.EntryId, token).ConfigureAwait(false); }
            catch (Exception error) when (error is not OperationCanceledException) { image = null; failed = true; }
            // The first page stands in only when the source has no usable cover; after a failed fetch (timeout, deferral,
            // an HTTP error) no cover is written, so a later download fetches the real one.
            if (!failed && (image is null || image.Content.Length == 0 || !CbzFiles.IsImage(image.Content)))
                image = new LibraryImage(await File.ReadAllBytesAsync(firstPage, token).ConfigureAwait(false), "");
            if (image is not null && image.Content.Length != 0) CbzFiles.WriteAtomic(cover, Jpeg(image.Content));
        }
        var details = LibraryNames.Inside(_options.Root, place.Folder, CbzFiles.DetailsName);
        var content = ComicInfoDocument.Details(series);
        // Mihon converts details.json into a series ComicInfo.xml and deletes it; once that exists, leave the folder alone.
        if (File.Exists(LibraryNames.Inside(_options.Root, place.Folder, CbzFiles.ComicInfoName))) return;
        if (!File.Exists(details) || !File.ReadAllBytes(details).AsSpan().SequenceEqual(content)) CbzFiles.WriteAtomic(details, content);
    }

    /// <summary>cover.jpg is a JPEG for every reader; other formats are converted through the bounded decoder (size,
    /// pixel and frame limits, restrictive policy), and kept as they are if that fails.</summary>
    private static byte[] Jpeg(byte[] content)
    {
        if (CbzFiles.Extension(content) == "jpg") return content;
        try
        {
            using var image = AutoSourcarr.Core.Imaging.RasterImages.Open(content);
            return image.ToJpeg();
        }
        catch (Exception error) when (error is MagickException or InvalidDataException or IOException or InvalidOperationException) { return content; }
    }

    private void DeleteRelative(string relative)
    {
        var parts = relative.Split('/');
        try { CbzFiles.TryDelete(LibraryNames.Inside(_options.Root, parts)); }
        catch (ArgumentException) { /* Not a library path: nothing to remove. */ }
    }
}

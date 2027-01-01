using System.Globalization;
using System.Net;
using AutoSourcarr.Api.Http;
using AutoSourcarr.Core.Concurrency;
using AutoSourcarr.Core.Imaging;
using AutoSourcarr.Core.Settings;
using AutoSourcarr.Core.Sources;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;

namespace AutoSourcarr.Api.Endpoints;

/// <summary>What the cover routes need from the running app.</summary>
public sealed class CoverV1Services
{
    public required CoverCache Cache { get; init; }
    public required BoundedWorkScheduler Io { get; init; }
    public required Func<AutoSourcarrSettings> Settings { get; init; }
    /// <summary>The source host's thumbnail of a stored record (SuwayomiClient.FetchMangaThumbnailAsync).</summary>
    public required Func<long, TimeSpan, CancellationToken, Task<(byte[] Bytes, string ContentType)>> Thumbnail { get; init; }
    /// <summary>The canonical entry id and its ordered cover candidates (CoverHints); KeyNotFoundException when the entry does not exist.</summary>
    public required Func<long, (long Canonical, IReadOnlyList<CoverHint> Hints)> EntryHints { get; init; }
    /// <summary>CoverHints.SourceHint: null when the catalogue holds no record with this source manga id.</summary>
    public required Func<long, CoverHint?> SourceHint { get; init; }
    /// <summary>DisplayMetadata.ArtworkSource: null inherited, 0 chosen but unavailable, else the chosen record.</summary>
    public Func<long, long?>? Artwork { get; init; }
    /// <summary>CoverHints.ScheduleRecovery after a unified cover miss.</summary>
    public Func<long, bool>? Recover { get; init; }
    /// <summary>0.6.3: the smaller copies lists ask for with <c>?size=thumb</c> (details: <c>?size=large</c>).</summary>
    public CoverThumbnails Copies => _copies ??= new(Cache);
    private CoverThumbnails? _copies;
}

/// <summary>
/// 0.6.0: the cover routes of 0.4.5 (proxy_cover, proxy_source_cover), which were never ported: the UI and the reader
/// extension got 404 for every cover. Only records the catalogue stores are fetched, always through the source host
/// (no URL from the request or the catalogue is fetched by the app). No cover answers 404; a local timeout, a deferral
/// or a host that is down answers 503/504 and is not remembered (hard rule 3). Access is the existing policy for these
/// paths (guest read, reader keys through /api/reader/v1).
/// 0.6.3: <c>?size=thumb</c> (400 px wide) and <c>?size=large</c> (1000 px wide) answer a smaller JPEG copy made from
/// the cached cover; without it the original is answered as before (the reader extension keeps getting the original).
/// Every answer carries an ETag, and a matching If-None-Match is answered 304 without a body.
/// </summary>
public static class CoverEndpoints
{
    private static readonly string[] Reads = ["GET", "HEAD"];

    public static RouteGroupBuilder MapCovers(this IEndpointRouteBuilder endpoints, CoverV1Services services)
    {
        var group = endpoints.MapGroup("/api/v1");
        group.MapMethods("/covers/{entry_id}", Reads, (Func<HttpContext, Task<IResult>>)(context => Entry(context, services)));
        group.MapMethods("/source-covers/{manga_id}", Reads, (Func<HttpContext, Task<IResult>>)(context => Source(context, services, Identity(context, "manga_id"))));
        return group;
    }

    private static async Task<IResult> Entry(HttpContext context, CoverV1Services services)
    {
        var id = Identity(context, "entry_id"); var token = context.RequestAborted; var size = Size(context);
        long canonical; IReadOnlyList<CoverHint> hints; long? chosen;
        try
        {
            (canonical, hints, chosen) = await services.Io.RunAsync(() =>
            {
                var entry = services.EntryHints(id); return (entry.Canonical, entry.Hints, services.Artwork?.Invoke(entry.Canonical));
            }, token).ConfigureAwait(false);
        }
        catch (KeyNotFoundException) { throw new ApiProblem(404, "Entry not found"); }
        if (chosen is { } record)
            return record > 0 ? await Source(context, services, record).ConfigureAwait(false)
                : throw new ApiProblem(404, "Selected artwork is cleared or its source record is unavailable");
        var key = Key("entry", id); var canonicalKey = Key("entry", canonical);
        if (await services.Copies.ReadAsync(key, size, token).ConfigureAwait(false) is { } copy) return new ImageResult(copy);
        if (await services.Cache.ReadAsync(key, token).ConfigureAwait(false) is { } cached)
            return new ImageResult(await services.Copies.MakeAsync(key, size, cached, token).ConfigureAwait(false));
        CoverLoadDeferredException? deferred = null;
        // One site may omit or block its cover while another matched record has it: try every record in order.
        var cover = await services.Cache.GetAsync(canonicalKey, async fill =>
        {
            CoverLoadDeferredException? waiting = null; Exception? last = null;
            foreach (var mangaId in hints.Select(hint => hint.SourceMangaId).Where(value => value > 0).Distinct())
            {
                if (await services.Cache.ReadAsync(Key("source", mangaId), fill).ConfigureAwait(false) is { } shared) return shared;
                try
                {
                    var loaded = await LoadAsync(services, mangaId, fill).ConfigureAwait(false);
                    await services.Cache.WriteAsync(Key("source", mangaId), loaded, fill).ConfigureAwait(false);
                    return loaded;
                }
                catch (CoverLoadDeferredException error) { waiting ??= error; }
                catch (Exception error) when (error is not OperationCanceledException) { last = error; }
            }
            if (waiting is not null) { deferred = waiting; throw waiting; }
            throw last ?? new KeyNotFoundException("No usable cover source");
        }, Wait(services), token).ConfigureAwait(false);
        if (cover is null) throw Missing(context, services, canonicalKey, deferred, () => services.Recover?.Invoke(canonical));
        if (canonical != id) await services.Cache.WriteAsync(key, cover, token).ConfigureAwait(false);
        return new ImageResult(await services.Copies.MakeAsync(key, size, cover, token).ConfigureAwait(false));
    }

    private static async Task<IResult> Source(HttpContext context, CoverV1Services services, long mangaId)
    {
        var token = context.RequestAborted; var key = Key("source", mangaId); var size = Size(context);
        if (await services.Copies.ReadAsync(key, size, token).ConfigureAwait(false) is { } copy) return new ImageResult(copy);
        if (await services.Cache.ReadAsync(key, token).ConfigureAwait(false) is { } cached)
            return new ImageResult(await services.Copies.MakeAsync(key, size, cached, token).ConfigureAwait(false));
        // Only a record the catalogue stores is asked for: the id never reaches the source host otherwise.
        if (await services.Io.RunAsync(() => services.SourceHint(mangaId), token).ConfigureAwait(false) is null) throw new ApiProblem(404, "Source record not found");
        CoverLoadDeferredException? deferred = null;
        var cover = await services.Cache.GetAsync(key, async fill =>
        {
            try { return await LoadAsync(services, mangaId, fill).ConfigureAwait(false); }
            catch (CoverLoadDeferredException error) { deferred = error; throw; }
        }, Wait(services), token).ConfigureAwait(false);
        return cover is null ? throw Missing(context, services, key, deferred, null)
            : new ImageResult(await services.Copies.MakeAsync(key, size, cover, token).ConfigureAwait(false));
    }

    private static async Task<CoverData> LoadAsync(CoverV1Services services, long mangaId, CancellationToken token)
    {
        try
        {
            var (bytes, contentType) = await services.Thumbnail(mangaId, TimeSpan.FromSeconds(Math.Max(1, services.Settings().CoverFetchTimeout)), token).ConfigureAwait(false);
            var type = contentType.Split(';', 2)[0].Trim().ToLowerInvariant();
            // 0.6.0: raster images only. A source could answer image/svg+xml, which is a script-capable document on the app's origin.
            if (type is not ("image/jpeg" or "image/png" or "image/webp" or "image/gif" or "image/avif" or "image/bmp")) throw new InvalidDataException("Thumbnail endpoint did not return a supported image");
            if (bytes.Length is 0 or > CoverCache.MaximumImageBytes) throw new InvalidDataException("Thumbnail is empty or exceeds the cover limit");
            return new(bytes, type);
        }
        // Hard rule 3: none of these is the source's answer about this cover (the host answers 404 for none, 502 for a source error).
        catch (TimeoutException error) { throw new CoverLoadDeferredException("The cover request timed out locally; retry shortly", true, error); }
        catch (Exception error) when (error is SourceWorkDeferredException or WorkDeferredException
            || error is HttpRequestException { StatusCode: null or HttpStatusCode.ServiceUnavailable or HttpStatusCode.GatewayTimeout })
        { throw new CoverLoadDeferredException("The source host is busy or not reachable; retry shortly", false, error); }
    }

    /// <summary>Why the cache answered nothing: deferred (503/504), failed for good (404), or still loading / busy / resetting (503).</summary>
    private static ApiProblem Missing(HttpContext context, CoverV1Services services, string key, CoverLoadDeferredException? deferred, Action? recover)
    {
        context.Response.Headers.CacheControl = "no-store";
        if (deferred is null && services.Cache.RecentlyFailed(key)) { recover?.Invoke(); return new(404, "No cover available"); }
        context.Response.Headers.RetryAfter = deferred is null ? "2" : "5";
        return deferred is null ? new(503, "The cover is still loading; retry shortly") : new(deferred.TimedOut ? 504 : 503, deferred.Message);
    }

    // The browser does not ask again for an image that failed, so the request waits for one fetch instead of the short
    // inline wait 0.4.5 used with its placeholder image.
    private static TimeSpan Wait(CoverV1Services services)
    {
        var settings = services.Settings(); return TimeSpan.FromSeconds(Math.Max(0, settings.CoverInlineWait) + Math.Max(1, settings.CoverFetchTimeout));
    }
    /// <summary>An unknown size is the original: an old page or the reader never gets a different image by accident.</summary>
    private static CoverSize Size(HttpContext context) => CoverThumbnails.Parse(context.Request.Query["size"].ToString());
    private static string Key(string kind, long id) => kind + "-" + id.ToString(CultureInfo.InvariantCulture);
    private static long Identity(HttpContext context, string name) =>
        long.TryParse(context.Request.RouteValues[name]?.ToString(), NumberStyles.None, CultureInfo.InvariantCulture, out var value) && value > 0
            ? value : throw new ApiProblem(422, "Invalid " + name + " integer");

    private sealed class ImageResult(CoverData cover) : IResult
    {
        public async Task ExecuteAsync(HttpContext context)
        {
            var tag = CoverThumbnails.ETag(cover);
            context.Response.Headers.ETag = tag; context.Response.Headers.CacheControl = "private, max-age=21600";
            if (context.Request.Headers.IfNoneMatch.SelectMany(value => (value ?? "").Split(',')).Any(value => value.Trim() is var sent && (sent == tag || sent == "W/" + tag || sent == "*")))
            { context.Response.StatusCode = StatusCodes.Status304NotModified; return; }
            context.Response.ContentType = cover.ContentType; context.Response.ContentLength = cover.Content.Length;
            if (!HttpMethods.IsHead(context.Request.Method)) await context.Response.Body.WriteAsync(cover.Content, context.RequestAborted).ConfigureAwait(false);
        }
    }
}

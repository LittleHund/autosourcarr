using System.Net;
using AutoSourcarr.Api.Endpoints;
using AutoSourcarr.Api.Http;
using AutoSourcarr.Core.Concurrency;
using AutoSourcarr.Core.Imaging;
using AutoSourcarr.Core.Jobs;
using AutoSourcarr.Core.Privacy;
using AutoSourcarr.Core.Settings;
using AutoSourcarr.Core.Sources;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;

namespace AutoSourcarr.Tests;

/// <summary>0.6.0: GET /api/v1/covers/{id} and /api/v1/source-covers/{id} over a real cover cache and a stub source host.</summary>
public static class CoverEndpointTests
{
    private static readonly byte[] Png = [0x89, 0x50, 0x4e, 0x47, 1, 2, 3];

    public static void Register(TestSuite suite)
    {
        suite.Add("cover routes: an entry cover is served with its type, cached, and reachable with a reader key only", () => Served().GetAwaiter().GetResult());
        suite.Add("cover routes: no cover and a non-image answer are 404, unknown ids never reach the source host", () => Missing().GetAwaiter().GetResult());
        suite.Add("cover routes: a deferral, a host that is down and a local timeout are retryable and not remembered", () => Deferred().GetAwaiter().GetResult());
        suite.Add("cover routes: size=thumb and size=large answer a smaller JPEG copy that leaves with its cover; ETag answers 304 (0.6.3)", () => Sizes().GetAwaiter().GetResult());
    }

    private static async Task Served()
    {
        using var f = new Fixture(); using var client = f.Server.CreateClient();
        f.Entries[5] = (7, [new CoverHint("s", 0, "http://127.0.0.1/never-fetched.png", ""), new CoverHint("s", 70, "", "")]);
        f.Entries[7] = f.Entries[5]; f.Answers[70] = () => (Png, "image/png; charset=binary");
        using (var response = await client.GetAsync("/api/v1/covers/5?v=1&live=2"))
        {
            Check.Equal(HttpStatusCode.OK, response.StatusCode); Check.Equal("image/png", response.Content.Headers.ContentType!.ToString());
            Check.True((await response.Content.ReadAsByteArrayAsync()).SequenceEqual(Png)); Check.Equal("max-age=21600, private", response.Headers.CacheControl!.ToString());
            Check.Equal("nosniff", response.Headers.GetValues("X-Content-Type-Options").Single());
        }
        Check.Equal(1, f.Calls);
        // Second request, the canonical id and the record's own route come from the cache.
        foreach (var path in new[] { "/api/v1/covers/5", "/api/v1/covers/7", "/api/v1/source-covers/70" })
            using (var response = await client.GetAsync(path)) { Check.Equal(HttpStatusCode.OK, response.StatusCode); Check.True((await response.Content.ReadAsByteArrayAsync()).SequenceEqual(Png)); }
        Check.Equal(1, f.Calls);
        using (var head = await client.SendAsync(new HttpRequestMessage(HttpMethod.Head, "/api/v1/covers/5")))
        { Check.Equal(HttpStatusCode.OK, head.StatusCode); Check.Equal(Png.Length, (int)head.Content.Headers.ContentLength!.Value); Check.Equal(0, (await head.Content.ReadAsByteArrayAsync()).Length); }
        using (var post = await client.PostAsync("/api/v1/covers/5", null)) Check.Equal(HttpStatusCode.MethodNotAllowed, post.StatusCode);
        // The reader alias keeps its key check (hard rule 9).
        using (var anonymous = await client.GetAsync("/api/reader/v1/covers/5")) Check.Equal(HttpStatusCode.Unauthorized, anonymous.StatusCode);
        using var keyed = new HttpRequestMessage(HttpMethod.Get, "/api/reader/v1/covers/5"); keyed.Headers.Add("X-AutoSourcarr-Api-Key", "reader");
        using (var response = await client.SendAsync(keyed)) Check.Equal(HttpStatusCode.OK, response.StatusCode);
        // A chosen artwork record is served instead; a cleared choice is 404.
        f.Entries[8] = (8, [new CoverHint("s", 70, "", "")]); f.Artwork[8] = 80; f.Records.Add(80); f.Answers[80] = () => ([9, 9], "image/webp");
        using (var response = await client.GetAsync("/api/v1/covers/8")) { Check.Equal(HttpStatusCode.OK, response.StatusCode); Check.Equal("image/webp", response.Content.Headers.ContentType!.ToString()); }
        f.Artwork[8] = 0;
        using (var response = await client.GetAsync("/api/v1/covers/8")) Check.Equal(HttpStatusCode.NotFound, response.StatusCode);
    }

    private static async Task Missing()
    {
        using var f = new Fixture(); using var client = f.Server.CreateClient();
        f.Entries[1] = (1, []); f.Entries[2] = (2, [new CoverHint("s", 20, "", "")]); f.Entries[3] = (3, [new CoverHint("s", 30, "", "")]);
        f.Answers[20] = () => ("<html>login</html>"u8.ToArray(), "text/html");
        f.Answers[30] = () => throw new HttpRequestException("no cover", null, HttpStatusCode.NotFound);
        foreach (var path in new[] { "/api/v1/covers/1", "/api/v1/covers/2", "/api/v1/covers/3", "/api/v1/source-covers/20" })
            using (var response = await client.GetAsync(path))
            { Check.Equal(HttpStatusCode.NotFound, response.StatusCode); Check.Equal("no-store", response.Headers.CacheControl!.ToString()); Check.Equal("application/json; charset=utf-8", response.Content.Headers.ContentType!.ToString()); }
        Check.True(f.Recovered.SequenceEqual(new long[] { 1, 2, 3 })); Check.True(f.Cache.Read("entry-2") is null && f.Cache.Read("source-20") is null);
        var calls = f.Calls;
        using (var response = await client.GetAsync("/api/v1/covers/999")) Check.Equal(HttpStatusCode.NotFound, response.StatusCode);
        using (var response = await client.GetAsync("/api/v1/source-covers/999")) Check.Equal(HttpStatusCode.NotFound, response.StatusCode);
        foreach (var path in new[] { "/api/v1/covers/0", "/api/v1/covers/-1", "/api/v1/covers/x", "/api/v1/source-covers/1e3", "/api/v1/covers/99999999999999999999" })
            using (var response = await client.GetAsync(path)) Check.Equal(HttpStatusCode.UnprocessableEntity, response.StatusCode);
        Check.Equal(calls, f.Calls);
    }

    private static async Task Deferred()
    {
        using var f = new Fixture(); using var client = f.Server.CreateClient();
        f.Entries[4] = (4, [new CoverHint("s", 40, "", "")]);
        var failures = new (Func<Exception> Error, HttpStatusCode Status)[]
        {
            (() => new HttpRequestException("503", null, HttpStatusCode.ServiceUnavailable), HttpStatusCode.ServiceUnavailable),
            (() => new SourceWorkDeferredException("paced"), HttpStatusCode.ServiceUnavailable),
            (() => new HttpRequestException("connection refused"), HttpStatusCode.ServiceUnavailable),
            (() => new TimeoutException("deadline"), HttpStatusCode.GatewayTimeout),
        };
        var expected = 0;
        foreach (var (error, status) in failures)
            foreach (var path in new[] { "/api/v1/covers/4", "/api/v1/source-covers/40" })
            {
                f.Answers[40] = () => throw error();
                using var response = await client.GetAsync(path);
                Check.Equal(status, response.StatusCode); Check.Equal("no-store", response.Headers.CacheControl!.ToString()); Check.True(response.Headers.RetryAfter is not null);
                // Not remembered: the next request asks the source host again.
                Check.Equal(++expected, f.Calls); Check.Equal(0, f.Cache.Snapshot.Failed);
            }
        Check.Equal(0, f.Recovered.Count);
        f.Answers[40] = () => (Png, "image/png");
        using (var response = await client.GetAsync("/api/v1/covers/4")) { Check.Equal(HttpStatusCode.OK, response.StatusCode); Check.True((await response.Content.ReadAsByteArrayAsync()).SequenceEqual(Png)); }
    }

    /// <summary>A 1200 x 1800 JPEG made from the sample fixture (the raster policy reads PNG and writes JPEG only).</summary>
    private static byte[] LargeJpeg()
    {
        var sample = File.ReadAllBytes(ConfigurationTests.Fixture("Images/sample.png"));
        RasterImages.Open(sample).Dispose(); // the policy is in place before ImageMagick is used directly
        using var image = new ImageMagick.MagickImage(sample, ImageMagick.MagickFormat.Png);
        image.Resize(new ImageMagick.MagickGeometry(1200, 1800) { IgnoreAspectRatio = true });
        image.Format = ImageMagick.MagickFormat.Jpeg; image.Quality = 95;
        return image.ToByteArray();
    }

    private static async Task Sizes()
    {
        using var f = new Fixture(); using var client = f.Server.CreateClient();
        var original = LargeJpeg();
        f.Entries[5] = (5, [new CoverHint("s", 70, "", "")]); f.Answers[70] = () => (original, "image/jpeg");
        string thumbTag; byte[] thumb;
        using (var response = await client.GetAsync("/api/v1/covers/5?size=thumb&v=1"))
        {
            Check.Equal(HttpStatusCode.OK, response.StatusCode); Check.Equal("image/jpeg", response.Content.Headers.ContentType!.ToString());
            thumb = await response.Content.ReadAsByteArrayAsync(); thumbTag = response.Headers.ETag!.Tag;
            using var decoded = RasterImages.Open(thumb);
            Check.Equal(CoverThumbnails.ThumbWidth, decoded.Width); Check.Equal(600, decoded.Height); Check.True(thumb.Length < original.Length);
            Check.Equal("max-age=21600, private", response.Headers.CacheControl!.ToString());
        }
        // The copy is stored: the second request reads it, and a matching validator gets no body.
        Check.True(f.Cache.Read("entry-5-thumb") is not null);
        using (var response = await client.GetAsync("/api/v1/covers/5?size=thumb&v=2")) Check.True((await response.Content.ReadAsByteArrayAsync()).SequenceEqual(thumb));
        using (var conditional = new HttpRequestMessage(HttpMethod.Get, "/api/v1/covers/5?size=thumb"))
        {
            conditional.Headers.TryAddWithoutValidation("If-None-Match", thumbTag);
            using var response = await client.SendAsync(conditional);
            Check.Equal(HttpStatusCode.NotModified, response.StatusCode); Check.Equal(0, (await response.Content.ReadAsByteArrayAsync()).Length); Check.Equal(thumbTag, response.Headers.ETag!.Tag);
        }
        using (var response = await client.GetAsync("/api/v1/covers/5?size=large"))
        { using var decoded = RasterImages.Open(await response.Content.ReadAsByteArrayAsync()); Check.Equal(CoverThumbnails.LargeWidth, decoded.Width); }
        using (var response = await client.GetAsync("/api/v1/source-covers/70?size=thumb"))
        { using var decoded = RasterImages.Open(await response.Content.ReadAsByteArrayAsync()); Check.Equal(CoverThumbnails.ThumbWidth, decoded.Width); }
        // No size and an unknown size are the original, with their own validator.
        foreach (var path in new[] { "/api/v1/covers/5", "/api/v1/covers/5?size=huge" })
            using (var response = await client.GetAsync(path))
            { Check.True((await response.Content.ReadAsByteArrayAsync()).SequenceEqual(original)); Check.True(response.Headers.ETag!.Tag != thumbTag); }
        Check.Equal(1, f.Calls);
        // The copies leave with their cover: on a clear and when the cover is written again.
        Check.True(f.Cache.Read("entry-5-large") is not null && f.Cache.Read("source-70-thumb") is not null);
        f.Cache.ClearKeys(["entry-5"]);
        Check.True(f.Cache.Read("entry-5-thumb") is null && f.Cache.Read("entry-5-large") is null && f.Cache.Read("source-70-thumb") is not null);
        f.Cache.Write("source-70", new CoverData(original, "image/jpeg"));
        Check.True(f.Cache.Read("source-70-thumb") is null && f.Cache.Read("source-70") is not null);
        // An image the decoder refuses is still the cover: it is served unchanged.
        f.Entries[6] = (6, [new CoverHint("s", 60, "", "")]); f.Answers[60] = () => (Png, "image/png");
        using (var response = await client.GetAsync("/api/v1/covers/6?size=thumb"))
        { Check.Equal(HttpStatusCode.OK, response.StatusCode); Check.Equal("image/png", response.Content.Headers.ContentType!.ToString()); Check.True((await response.Content.ReadAsByteArrayAsync()).SequenceEqual(Png)); }
    }

    private sealed class Fixture : IDisposable
    {
        private readonly Sandbox _temp = new(); private readonly IHost _host; private readonly WholeTaskCoordinator _lanes; private readonly TaskRegistry _tasks = new();
        public readonly Dictionary<long, (long Canonical, IReadOnlyList<CoverHint> Hints)> Entries = [];
        public readonly Dictionary<long, Func<(byte[], string)>> Answers = []; public readonly Dictionary<long, long> Artwork = [];
        public readonly HashSet<long> Records = []; public readonly List<long> Recovered = [];
        public int Calls; public CoverCache Cache { get; } public TestServer Server { get; }
        public Fixture()
        {
            var settings = new AutoSourcarrSettings { AutosourcarrReaderApiToken = "reader", CoverFetchTimeout = 5, CoverInlineWait = 0.35 };
            var io = new BoundedWorkScheduler(2, 32); Cache = new CoverCache(_temp.Path, () => settings, io); _lanes = new(settings, _tasks);
            var services = new CoverV1Services
            {
                Cache = Cache, Io = io, Settings = () => settings,
                Thumbnail = (id, _, _) => { Interlocked.Increment(ref Calls); return Task.FromResult(Answers[id]()); },
                EntryHints = id => Entries.TryGetValue(id, out var entry) ? entry : throw new KeyNotFoundException(),
                SourceHint = id => Records.Contains(id) || Entries.Values.Any(entry => entry.Hints.Any(hint => hint.SourceMangaId == id)) ? new CoverHint("s", id, "", "") : null,
                Artwork = id => Artwork.TryGetValue(id, out var record) ? record : null, Recover = id => { Recovered.Add(id); return true; },
            };
            _host = new HostBuilder().ConfigureWebHost(builder => builder.UseTestServer().ConfigureServices(s => s.AddRouting()).Configure(app =>
            {
                app.UseAutoSourcarrHttp("cover-fixture", () => settings, (_, _) => "unexpected-cover", new RequestAdmissionGate(), _lanes, _tasks, new SupportPrivacy(), _ => { });
                app.UseEndpoints(endpoints => endpoints.MapCovers(services));
            })).Build();
            _host.StartAsync().GetAwaiter().GetResult(); Server = _host.GetTestServer();
        }
        public void Dispose()
        {
            _host.Dispose(); _lanes.DisposeAsync().AsTask().GetAwaiter().GetResult(); Cache.DisposeAsync().AsTask().GetAwaiter().GetResult(); _temp.Dispose();
        }
    }
}

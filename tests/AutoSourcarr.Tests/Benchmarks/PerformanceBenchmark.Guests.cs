using System.Collections.Concurrent;
using System.Diagnostics;
using System.Globalization;
using System.Net;
using System.Text;
using System.Text.Json.Nodes;
using AutoSourcarr.Api;
using AutoSourcarr.Api.Security;
using AutoSourcarr.Core.Catalogue;
using AutoSourcarr.Core.Guests;
using AutoSourcarr.Core.Guests.Reports;
using AutoSourcarr.Core.Guests.Requests;
using AutoSourcarr.Core.Guests.Votes;
using AutoSourcarr.Core.Persistence;
using AutoSourcarr.Core.Reader;
using AutoSourcarr.Core.Settings;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;

namespace AutoSourcarr.Tests.Benchmarks;

/// <summary>
/// 0.6.2 (PIPE-8 / PERF-11): the guest load of the benchmark, twice.
/// <list type="bullet">
/// <item><see cref="GuestLoad"/>, at the level of the stores: 50 guests at about 60 actions a second each (far more
/// than the guest limits allow), so the snapshot cache, the catalogue's read gate and the database's writer turn are
/// pushed as hard as this process can push them.</item>
/// <item><see cref="GuestLoadHttp"/>, over HTTP against the whole app in process (the test host, no network): 50 guest
/// devices at about 4 requests a second each, inside the real guest limits, through the real access check, the
/// snapshot middleware and the routes, while an admin's first page and search are timed on the admin route.</item>
/// </list>
/// What a guest does in both: the catalogue list, an entry, its chapters (all three from snapshots), the own list,
/// votes on duplicate pairs, one title request and one report. The live source search is not part of the load: it is
/// source work, there is no source here, and a benchmark must not ask one.
/// </summary>
public static partial class PerformanceBenchmark
{
    /// <summary>Entries 1 to this many get chapters and form the duplicate pairs (1, 2), (3, 4), ... the guests vote on.</summary>
    private const int Busy = 40;

    /// <summary>
    /// The guest load at the level of the stores: <paramref name="guests"/> simulated guests while change events arrive
    /// four times a second, and an admin's first page and title search (the same queries, read directly) are timed
    /// during it. Writes page_first_under_guests_p95_ms and search_under_guests_p95_ms (budgets: the same as without
    /// guests), guest_read_p95_ms, guest_write_p95_ms and guest_failures (budgeted), and the counts guest_reads,
    /// guest_builds, guest_concurrent_builds_max, guest_own_reads, guest_votes, guest_requests, guest_reports,
    /// guest_refused and guest_busy into <paramref name="result"/>.
    /// </summary>
    public static void GuestLoad(JsonObject result, int entries = 50_000, int guests = 50, int seconds = 5)
    {
        using var sandbox = new Sandbox();
        using var database = new SqliteDatabase(new AutoSourcarrSettings { DataDir = sandbox.Path });
        new SchemaMigrator(database).Initialize();
        Generate(database, entries);
        GuestLoad(result, database, entries, guests, seconds);
    }

    /// <summary>Chapters for the first <see cref="Busy"/> entries (12 each, one copy on source 1), so a guest's chapter read has rows.</summary>
    private static void GenerateChapters(SqliteDatabase database, int entries) =>
        database.Write(DatabaseFile.Origins, origins =>
        {
            for (var entry = 1; entry <= Math.Min(entries, Busy); entry++)
                for (var number = 1; number <= 12; number++)
                {
                    origins.Execute("INSERT INTO virtual_chapters(entry_id,chapter_key,chapter_number,display_name,created_at,updated_at) VALUES($entry,$key,$number,$name,'2026-01-01','2026-01-01')",
                        ("$entry", entry), ("$key", "c" + number.ToString(CultureInfo.InvariantCulture)), ("$number", number), ("$name", "Chapter " + number.ToString(CultureInfo.InvariantCulture)));
                    origins.Execute("INSERT INTO chapter_candidates(virtual_chapter_id,source_id,source_name,source_manga_id,source_chapter_id,name,first_seen,last_seen) VALUES(last_insert_rowid(),'1','Alpha',$manga,$chapter,$name,'2026-01-01','2026-01-01')",
                        ("$manga", entry * 10L + 1), ("$chapter", entry * 1000L + number), ("$name", "Chapter " + number.ToString(CultureInfo.InvariantCulture)));
                }
            return 0;
        });

    private static double Percentile95(List<double> samples)
    {
        if (samples.Count == 0) return double.NaN;
        samples.Sort();
        return Math.Round(samples[Math.Min(samples.Count - 1, (int)Math.Ceiling(samples.Count * 0.95) - 1)], 2);
    }

    /// <summary>A measured p95, or nothing when there was no sample: the gate then reports the key as "not measured".</summary>
    private static JsonNode? Measured(List<double> samples) => samples.Count == 0 ? null : JsonValue.Create(Percentile95(samples));

    private static string SearchTerm(int entries, int index) => "Generated Title " + (1000 + 3_917 * index % Math.Max(1, entries - 1000)).ToString(CultureInfo.InvariantCulture);

    private static void GuestLoad(JsonObject result, SqliteDatabase database, int entries, int guests, int seconds)
    {
        var gate = new object();
        var queries = new CatalogueQueries(database, gate, _ => false);
        var chapters = new ReaderRepository(database, gate);
        GenerateChapters(database, entries);
        var busy = Math.Min(entries, Busy); var pairs = Math.Max(1, busy / 2);
        // The stores as the app builds them, with the default settings: 20 requests in 7 days, 20 reports a day, voting on.
        var requests = new GuestRequests(database, null);
        var reports = new GuestReports(database, () => GuestReports.DefaultDailyLimit);
        var votes = new GuestVotes(database, () => new GuestVoteOptions(true, 5, 3, true));
        bool Listed(long left, long right) => right == left + 1 && left % 2 == 1 && right <= busy;
        queries.ListPage(null, 50); queries.List(SearchTerm(entries, 0), 50);
        using var cache = new GuestSnapshotCache();
        var running = 0; var most = 0;
        long reads = 0, own = 0, voted = 0, requested = 0, reported = 0, refused = 0, waited = 0, failures = 0;
        string? firstFailure = null;
        GuestSnapshot Built(Func<JsonObject> read)
        {
            var now = Interlocked.Increment(ref running);
            int seen; while (now > (seen = Volatile.Read(ref most)) && Interlocked.CompareExchange(ref most, now, seen) != seen) { }
            try { return new GuestSnapshot(200, Encoding.UTF8.GetBytes(read().ToJsonString())); }
            finally { Interlocked.Decrement(ref running); }
        }
        var cursors = new List<string?> { null };
        for (var page = 0; page < 7 && queries.ListPage(cursors[^1], 50).NextCursor is { } next; page++) cursors.Add(next);
        using var stop = new CancellationTokenSource();
        var minute = TimeSpan.FromMinutes(1); var wait = TimeSpan.FromSeconds(10);
        var readTimes = new ConcurrentBag<List<double>>(); var writeTimes = new ConcurrentBag<List<double>>();
        var readers = Enumerable.Range(0, guests).Select(guest => Task.Run(async () =>
        {
            var key = "guest:bench-" + guest.ToString(CultureInfo.InvariantCulture); var name = "Guest " + guest.ToString(CultureInfo.InvariantCulture);
            var requester = new GuestRequester(key, name, []);
            var readTime = new List<double>(); var writeTime = new List<double>();
            readTimes.Add(readTime); writeTimes.Add(writeTime);
            // One write of a guest: timed; "busy" (the writer turn did not come in the store's own wait) and a refusal
            // by a rule (a limit) are answers, counted as such; anything else is a failure.
            void Write(ref long counter, Action<CancellationToken> write)
            {
                var watch = Stopwatch.StartNew();
                try
                {
                    using var writer = new CancellationTokenSource(GuestVotes.WriterWait);
                    write(writer.Token);
                    Interlocked.Increment(ref counter);
                }
                catch (Exception error) when (error is OperationCanceledException or GuestRequestsBusyException) { Interlocked.Increment(ref waited); }
                catch (Exception error) when (error is GuestVoteException or GuestReportException) { Interlocked.Increment(ref refused); }
                catch (Exception error) when (error is not OutOfMemoryException)
                {
                    Interlocked.Increment(ref failures);
                    Interlocked.CompareExchange(ref firstFailure, error.GetType().Name + ": " + error.Message, null);
                }
                writeTime.Add(watch.Elapsed.TotalMilliseconds);
            }
            for (var step = 0; !stop.IsCancellationRequested; step++)
            {
                var round = step + guest;
                if (step == 20)
                    // Ten titles for fifty guests: a new request, or joining the one another guest just sent.
                    Write(ref requested, _ => requests.Submit(requester, [new JsonObject { ["title"] = "Wanted By Guests " + (guest % 10).ToString(CultureInfo.InvariantCulture) }]));
                else if (step == 40)
                    Write(ref reported, token => reports.Commit(reports.Prepare(1 + guest % busy, 0), new GuestReporter(key, name), "The pages are in the wrong order.", token));
                else if (step % 60 == 30)
                {
                    // About one vote a second for each guest (the route's limit): +1, then -1, then taken back, over the pairs.
                    var pair = (step / 60 + guest) % pairs; var vote = (step / 60 % 3) switch { 0 => 1, 1 => -1, _ => 0 };
                    Write(ref voted, token => votes.Commit(votes.Prepare(2 * pair + 1, 2 * pair + 2, Listed), new GuestVoter(key, name), vote, token));
                }
                else if (step % 60 == 50)
                {
                    // "My requests and reports" and the allowance: read directly, per guest (they are not snapshots).
                    var watch = Stopwatch.StartNew();
                    try { requests.Mine(key, false, 50, ""); reports.Mine(key, false, 50, ""); requests.Allowance(requester); Interlocked.Increment(ref own); }
                    catch (Exception error) when (error is not OutOfMemoryException)
                    {
                        Interlocked.Increment(ref failures);
                        Interlocked.CompareExchange(ref firstFailure, error.GetType().Name + ": " + error.Message, null);
                    }
                    readTime.Add(watch.Elapsed.TotalMilliseconds);
                }
                else
                {
                    var watch = Stopwatch.StartNew();
                    GuestSnapshot? snapshot;
                    if (round % 3 == 0)
                    {
                        var cursor = cursors[round % cursors.Count];
                        snapshot = await cache.GetAsync("list|" + cursor, minute, _ => Task.FromResult(Built(() =>
                        {
                            var page = queries.ListPage(cursor, 50);
                            return GuestProjection.List(new JsonObject { ["items"] = new JsonArray(page.Items.Select(row => (JsonNode)row).ToArray()), ["next_cursor"] = page.NextCursor, ["has_more"] = page.NextCursor is not null });
                        })), wait, CancellationToken.None).ConfigureAwait(false);
                    }
                    else
                    {
                        var id = 1 + (long)(round * 7919L % busy);
                        var text = id.ToString(CultureInfo.InvariantCulture);
                        snapshot = round % 3 == 1
                            ? await cache.GetAsync("entry|" + text, minute, _ => Task.FromResult(Built(() => GuestProjection.Entry(queries.Entry(id)))), wait, CancellationToken.None).ConfigureAwait(false)
                            : await cache.GetAsync("chapters|" + text, minute, _ => Task.FromResult(Built(() => GuestProjection.Chapters(chapters.ListChapters(id)))), wait, CancellationToken.None).ConfigureAwait(false);
                    }
                    readTime.Add(watch.Elapsed.TotalMilliseconds);
                    // No snapshot in the cache's wait is the guest's "preparing, retry": an answer, not an error.
                    if (snapshot is null) Interlocked.Increment(ref waited); else Interlocked.Increment(ref reads);
                }
                try { await Task.Delay(15, stop.Token).ConfigureAwait(false); } catch (OperationCanceledException) { }
            }
        })).ToArray();
        var changes = Task.Run(async () =>
        {
            while (!stop.IsCancellationRequested)
            {
                cache.Changed();
                try { await Task.Delay(250, stop.Token).ConfigureAwait(false); } catch (OperationCanceledException) { }
            }
        });
        var first = new List<double>(); var search = new List<double>();
        var total = Stopwatch.StartNew();
        for (var turn = 0; total.Elapsed.TotalSeconds < seconds; turn++)
        {
            var watch = Stopwatch.StartNew(); queries.ListPage(null, 50); first.Add(watch.Elapsed.TotalMilliseconds);
            if (turn % 4 == 0) { watch.Restart(); queries.List(SearchTerm(entries, turn / 4), 50); search.Add(watch.Elapsed.TotalMilliseconds); }
            Thread.Sleep(10);
        }
        stop.Cancel();
        if (!Task.WaitAll([.. readers, changes], TimeSpan.FromSeconds(30))) { Interlocked.Increment(ref failures); firstFailure ??= "the guests did not stop in 30 seconds"; }
        foreach (var reader in readers.Where(reader => reader.IsFaulted))
        {
            failures++; firstFailure ??= reader.Exception!.GetBaseException().GetType().Name + ": " + reader.Exception.GetBaseException().Message;
        }
        result["guests"] = guests;
        result["page_first_under_guests_p95_ms"] = Measured(first);
        result["search_under_guests_p95_ms"] = Measured(search);
        result["page_first_under_guests_max_ms"] = first.Count == 0 ? null : Math.Round(first.Max(), 2);
        result["search_under_guests_max_ms"] = search.Count == 0 ? null : Math.Round(search.Max(), 2);
        result["guest_read_p95_ms"] = Measured([.. readTimes.SelectMany(times => times)]);
        result["guest_write_p95_ms"] = Measured([.. writeTimes.SelectMany(times => times)]);
        result["guest_reads"] = Interlocked.Read(ref reads);
        result["guest_builds"] = cache.Builds;
        result["guest_concurrent_builds_max"] = most;
        result["guest_own_reads"] = own; result["guest_votes"] = voted; result["guest_requests"] = requested; result["guest_reports"] = reported;
        result["guest_refused"] = refused; result["guest_busy"] = waited;
        result["guest_failures"] = failures;
        if (firstFailure is not null) result["guest_first_failure"] = firstFailure;
    }

    /// <summary>
    /// The guest load over HTTP, against the whole app in process: <paramref name="guests"/> guest devices (real invites,
    /// exchanged like the join page, each from its own address) read the guest catalogue list, a second page, a
    /// catalogue search, entries, chapters, the duplicates list and "My requests and reports", vote, and send one
    /// request and one report each, at about 4 requests a second, inside the guest limits. Meanwhile the admin route
    /// GET /api/v1/catalogue/entries is timed for the first page and a title search (admin token). Writes
    /// http_page_first_p95_ms and http_search_p95_ms (before the guests, for comparison),
    /// http_page_first_under_guests_p95_ms, http_search_under_guests_p95_ms, http_guest_read_p95_ms,
    /// http_guest_write_p95_ms, http_failures (all five budgeted) and the counts http_guest_requests, http_guest_writes,
    /// http_guest_refused (429 or 503: "slow down" and "busy, retry", answers by design) into <paramref name="result"/>.
    /// A failure is an answer that is neither a success nor one of those two, or an admin read that was not 200.
    /// </summary>
    public static void GuestLoadHttp(JsonObject result, int entries = 50_000, int guests = 50, int seconds = 8) =>
        GuestLoadHttpAsync(result, entries, guests, seconds).GetAwaiter().GetResult();

    private static async Task GuestLoadHttpAsync(JsonObject result, int entries, int guests, int seconds)
    {
        const string AdminToken = "benchmark-admin-token";
        using var sandbox = new Sandbox();
        var settings = new AutoSourcarrSettings
        {
            DataDir = Path.Combine(sandbox.Path, "data"), SettingsConfigDir = Path.Combine(sandbox.Path, "config"), SourceEngineMode = "external",
            SourceSuwayomiUrl = "http://127.0.0.1:1", AdminToken = AdminToken, AutosourcarrReaderApiToken = "benchmark-reader-token", AuthMethod = "forms", GuestAccess = "invite",
        };
        var runtime = await ApplicationRuntime.CreateExternalForTestsAsync(settings, settings.SettingsConfigDir).ConfigureAwait(false);
        await using var disposeRuntime = runtime.ConfigureAwait(false);
        var assets = Path.Combine(sandbox.Path, "assets"); Directory.CreateDirectory(assets);
        File.WriteAllText(Path.Combine(assets, "index.html"), "app-page"); File.WriteAllText(Path.Combine(assets, "login.html"), "login-page");
        using var host = new HostBuilder().ConfigureWebHost(web => web.UseTestServer().ConfigureServices(services => services.AddRouting())
            .Configure(app =>
            {
                // The test server has no network peer: X-Test-Peer stands in for the connection's remote address, so
                // every guest has its own (the per-address guest limit is then what it is for 50 homes, not for one).
                app.Use(next => context =>
                {
                    if (IPAddress.TryParse(context.Request.Headers["X-Test-Peer"].ToString(), out var peer)) context.Connection.RemoteIpAddress = peer;
                    return next(context);
                });
                runtime.ConfigureHttp(app, assets);
            })).Build();
        await host.StartAsync().ConfigureAwait(false);
        HttpClient Client(params (string Name, string Value)[] headers)
        {
            var client = host.GetTestClient();
            client.DefaultRequestHeaders.TryAddWithoutValidation("Sec-Fetch-Site", "same-origin");
            foreach (var (name, value) in headers) client.DefaultRequestHeaders.TryAddWithoutValidation(name, value);
            return client;
        }
        static StringContent Json(JsonObject value) => new(value.ToJsonString(), Encoding.UTF8, "application/json");

        Generate(runtime.Database, entries);
        GenerateChapters(runtime.Database, entries);
        var busy = Math.Min(entries, Busy); var pairs = Math.Max(1, busy / 2);
        // The duplicates list the guests vote on: the completed review snapshot, as the scan would have left it.
        if (runtime.VotesForTests is { } votes)
        {
            var groups = new JsonArray(Enumerable.Range(0, pairs).Select(pair => (JsonNode)new JsonObject
            {
                ["group_id"] = (2 * pair + 1) + "-" + (2 * pair + 2), ["entry_ids"] = new JsonArray(2 * pair + 1, 2 * pair + 2),
                ["pairs"] = new JsonArray(new JsonObject { ["left_id"] = 2 * pair + 1, ["right_id"] = 2 * pair + 2, ["title_score"] = 0.95, ["merge_score"] = 0.95, ["eligible"] = false }),
            }).ToArray());
            votes.Groups = () => groups;
            votes.ListChanged();
        }

        long failures = 0; string? firstFailure = null;
        void Failed(string what)
        {
            Interlocked.Increment(ref failures);
            Interlocked.CompareExchange(ref firstFailure, what, null);
        }
        using var admin = Client(("X-Admin-Token", AdminToken));
        async Task<double> AdminRead(string query)
        {
            var watch = Stopwatch.StartNew();
            using var answer = await admin.GetAsync("/api/v1/catalogue/entries?limit=50" + query).ConfigureAwait(false);
            await answer.Content.ReadAsByteArrayAsync().ConfigureAwait(false);
            var took = watch.Elapsed.TotalMilliseconds;
            if (answer.StatusCode != HttpStatusCode.OK) Failed("admin GET /catalogue/entries" + query + ": " + (int)answer.StatusCode);
            return took;
        }
        static string SearchQuery(int entries, int index) => "&search=" + Uri.EscapeDataString(SearchTerm(entries, index));

        // The guests: an invite each, exchanged for a device token like the join page does.
        var tokens = new List<string>();
        for (var guest = 0; guest < guests; guest++)
        {
            using var made = await admin.PostAsync("/api/v1/guests/invites", Json(new JsonObject { ["label"] = "Guest " + guest.ToString(CultureInfo.InvariantCulture) })).ConfigureAwait(false);
            var path = made.StatusCode == HttpStatusCode.Created ? (await made.Content.ReadAsStringAsync().ConfigureAwait(false)) is { } text && JsonNode.Parse(text)?["link"]?["path"]?.GetValue<string>() is { } link ? link : "" : "";
            if (path.IndexOf('#', StringComparison.Ordinal) < 0) { Failed("invite: " + (int)made.StatusCode); continue; }
            using var visitor = Client(("X-Test-Peer", Peer(guest)));
            using var exchanged = await visitor.PostAsync("/api/v1/guests/exchange", Json(new JsonObject { ["code"] = path[(path.IndexOf('#', StringComparison.Ordinal) + 1)..], ["device"] = "Phone" })).ConfigureAwait(false);
            var cookie = exchanged.Headers.TryGetValues("Set-Cookie", out var cookies) ? cookies.FirstOrDefault(value => value.StartsWith(AccessControlMiddleware.GuestCookie + "=", StringComparison.Ordinal)) : null;
            if (exchanged.StatusCode != HttpStatusCode.OK || cookie is null) { Failed("exchange: " + (int)exchanged.StatusCode); continue; }
            tokens.Add(cookie[(AccessControlMiddleware.GuestCookie.Length + 1)..].Split(';')[0]);
        }

        // The app's own start-up work first. Ten seconds after a start the catalogue maintenance of an upgrade runs once
        // (here: on the library that was just generated), and while it holds the catalogue an admin's page waits with
        // or without guests. That is not guest load, so it is not part of the gate: it is waited for, and how long it
        // took and the slowest first page during it are reported on their own (not budgeted).
        var startup = Stopwatch.StartNew(); var during = new List<double>(); string? state = null;
        while (startup.Elapsed.TotalSeconds < 300)
        {
            state = (runtime.Tasks.Snapshot()["items"] as JsonArray ?? []).OfType<JsonObject>()
                .Where(item => item["kind"]?.GetValue<string>() == "startup-catalogue-maintenance").Select(item => item["state"]?.GetValue<string>()).FirstOrDefault();
            if (state is not (null or "running") || state is null && startup.Elapsed.TotalSeconds > 30) break;
            during.Add(await AdminRead("").ConfigureAwait(false));
            await Task.Delay(50).ConfigureAwait(false);
        }
        result["http_startup_maintenance"] = state ?? "not seen";
        result["http_startup_wait_seconds"] = Math.Round(startup.Elapsed.TotalSeconds, 1);
        result["http_page_first_during_startup_max_ms"] = during.Count == 0 ? null : Math.Round(during.Max(), 2);

        // Before the guests: the same two admin reads, warmed up, for comparison in the report.
        await AdminRead("").ConfigureAwait(false); await AdminRead(SearchQuery(entries, 0)).ConfigureAwait(false);
        var alone = new List<double>(); var aloneSearch = new List<double>();
        for (var run = 0; run < 30; run++) alone.Add(await AdminRead("").ConfigureAwait(false));
        for (var run = 0; run < 10; run++) aloneSearch.Add(await AdminRead(SearchQuery(entries, run)).ConfigureAwait(false));
        result["http_page_first_p95_ms"] = Measured(alone);
        result["http_search_p95_ms"] = Measured(aloneSearch);

        using var stop = new CancellationTokenSource();
        long sent = 0, written = 0, refused = 0;
        var readTimes = new ConcurrentBag<List<double>>(); var writeTimes = new ConcurrentBag<List<double>>();
        var devices = tokens.Select((token, guest) => Task.Run(async () =>
        {
            using var client = Client(("Cookie", AccessControlMiddleware.GuestCookie + "=" + token), ("X-Test-Peer", Peer(guest)));
            var readTime = new List<double>(); var writeTime = new List<double>();
            readTimes.Add(readTime); writeTimes.Add(writeTime);
            string? second = null;
            // Spread the guests over the first quarter second, so they do not all ask in the same millisecond for ever.
            try { await Task.Delay(guest * 250 / Math.Max(1, guests), stop.Token).ConfigureAwait(false); } catch (OperationCanceledException) { }
            for (var step = 0; !stop.IsCancellationRequested; step++)
            {
                var round = step + guest;
                var id = (1 + round * 7919L % busy).ToString(CultureInfo.InvariantCulture);
                var pair = (step / 12 + guest) % pairs;
                JsonObject? body = null; string path;
                if (step == 3) { path = "/api/v1/guest/requests"; body = new JsonObject { ["title"] = "Wanted By Guests " + (guest % 10).ToString(CultureInfo.InvariantCulture) }; }
                else if (step == 5) { path = "/api/v1/guest/reports"; body = new JsonObject { ["entry_id"] = 1 + guest % busy, ["note"] = "The pages are in the wrong order." }; }
                else if (step % 12 == 9) { path = "/api/v1/guest/duplicates/vote"; body = new JsonObject { ["left_entry_id"] = 2 * pair + 1, ["right_entry_id"] = 2 * pair + 2, ["vote"] = (step / 12 % 3) switch { 0 => 1, 1 => -1, _ => 0 } }; }
                else path = (step % 8) switch
                {
                    0 => "/api/v1/guest/catalogue/entries?limit=50",
                    1 or 5 => "/api/v1/entries/" + id,
                    2 or 7 => "/api/v1/entries/" + id + "/chapters",
                    3 => second is null || round % 2 == 0 ? "/api/v1/guest/catalogue/entries?limit=50&search=" + Uri.EscapeDataString("Generated Title " + (100 + round % 5).ToString(CultureInfo.InvariantCulture))
                        : "/api/v1/guest/catalogue/entries?limit=50&cursor=" + Uri.EscapeDataString(second),
                    4 => "/api/v1/guest/duplicates",
                    _ => "/api/v1/guest/mine",
                };
                var watch = Stopwatch.StartNew();
                try
                {
                    using var answer = body is null ? await client.GetAsync(path).ConfigureAwait(false) : await client.PostAsync(path, Json(body)).ConfigureAwait(false);
                    var text = await answer.Content.ReadAsStringAsync().ConfigureAwait(false);
                    (body is null ? readTime : writeTime).Add(watch.Elapsed.TotalMilliseconds);
                    Interlocked.Increment(ref sent);
                    var status = (int)answer.StatusCode;
                    // "Slow down" and "busy or preparing, retry" are answers the app gives by design; they are counted, and
                    // they say nothing about a source or a title.
                    if (status is 429 or 503) Interlocked.Increment(ref refused);
                    else if (status is < 200 or > 299) Failed((body is null ? "GET " : "POST ") + path + ": " + status + " " + (text.Length > 200 ? text[..200] : text));
                    else if (body is not null) Interlocked.Increment(ref written);
                    else if (step % 8 == 0 && second is null) second = JsonNode.Parse(text)?["next_cursor"]?.GetValue<string>();
                }
                catch (Exception error) when (error is not OutOfMemoryException) { Failed(path + ": " + error.GetType().Name + ": " + error.Message); }
                try { await Task.Delay(250, stop.Token).ConfigureAwait(false); } catch (OperationCanceledException) { }
            }
        })).ToArray();

        var first = new List<double>(); var search = new List<double>();
        var total = Stopwatch.StartNew();
        for (var turn = 0; total.Elapsed.TotalSeconds < seconds; turn++)
        {
            first.Add(await AdminRead("").ConfigureAwait(false));
            if (turn % 4 == 0) search.Add(await AdminRead(SearchQuery(entries, turn / 4)).ConfigureAwait(false));
            await Task.Delay(10).ConfigureAwait(false);
        }
        stop.Cancel();
        try { await Task.WhenAll(devices).WaitAsync(TimeSpan.FromSeconds(30)).ConfigureAwait(false); }
        catch (Exception error) when (error is not OutOfMemoryException) { Failed("the guests did not stop: " + error.GetType().Name + ": " + error.Message); }
        result["http_guests"] = tokens.Count;
        result["http_page_first_under_guests_p95_ms"] = Measured(first);
        result["http_search_under_guests_p95_ms"] = Measured(search);
        // The slowest single answers: reported, not budgeted (one pause of a shared runner would fail a release).
        result["http_page_first_under_guests_max_ms"] = first.Count == 0 ? null : Math.Round(first.Max(), 2);
        result["http_search_under_guests_max_ms"] = search.Count == 0 ? null : Math.Round(search.Max(), 2);
        result["http_guest_read_max_ms"] = readTimes.SelectMany(times => times).DefaultIfEmpty(0).Max() is var slowest ? Math.Round(slowest, 2) : 0;
        result["http_guest_read_p95_ms"] = Measured([.. readTimes.SelectMany(times => times)]);
        result["http_guest_write_p95_ms"] = Measured([.. writeTimes.SelectMany(times => times)]);
        result["http_guest_requests"] = Interlocked.Read(ref sent);
        result["http_guest_writes"] = Interlocked.Read(ref written);
        result["http_guest_refused"] = Interlocked.Read(ref refused);
        result["http_failures"] = Interlocked.Read(ref failures);
        if (firstFailure is not null) result["http_first_failure"] = firstFailure;
        await host.StopAsync().ConfigureAwait(false);
    }

    private static string Peer(int guest) => "10.77." + (guest / 250).ToString(CultureInfo.InvariantCulture) + "." + (1 + guest % 250).ToString(CultureInfo.InvariantCulture);
}

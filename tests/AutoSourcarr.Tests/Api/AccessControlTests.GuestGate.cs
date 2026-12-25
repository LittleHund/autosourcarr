using System.Net;
using System.Net.Http.Json;
using System.Text.Json.Nodes;
using AutoSourcarr.Api.Security;
using AutoSourcarr.Core.Accounts;
using AutoSourcarr.Core.Guests.FindMerge;
using AutoSourcarr.Core.Guests.Reports;
using AutoSourcarr.Core.Guests.Requests;
using AutoSourcarr.Core.Jobs;
using AutoSourcarr.Core.Persistence;
using AutoSourcarr.Core.Settings;
using AutoSourcarr.Tests.Benchmarks;

namespace AutoSourcarr.Tests.Api;

/// <summary>
/// 0.6.2 (audit g12; PIPE-8 / PERF-11 and the follow-ups of the votes package): the guest load gate of the benchmark
/// fails on a number over its budget; a guest's requests and live searches are one count on both sides; the report
/// limit is set by admins like the other guest allowances; and the guest writes' paths that had no test of their own
/// (a busy catalogue, two guests starting one search, a search cancelled in the queue).
/// </summary>
public static partial class AccessControlTests
{
    private static void RegisterGuestGate(TestSuite suite)
    {
        suite.Add("performance gate: a number over its budget, a failure count above zero or a budgeted number that was not measured fails the gate (exit code 1), and the guest load keys have budgets", GateFailsOverBudget);
        suite.Add("performance gate: the guest load over HTTP runs against the whole app with real guest devices, every answer is a success or a designed retry, and its numbers are inside the budgets (small run)", GuestLoadOverHttp);
        suite.Add("guest requests: requests and live searches are one count, decided in the write: either is refused at the limit whichever came first, the shown allowance includes searches, and parallel requests and searches never pass the limit together", RequestsAndSearchesOneCount);
        suite.Add("guest live search: a search cancelled in the queue before it ran is unavailable, never \"nothing found\", and what it cost the guest is given back", () => SearchCancelledInQueue().GetAwaiter().GetResult());
        suite.Add("guest find-and-merge routes: the allowance a guest reads counts searches, a request landing just before the search's write is seen by it, and two guests asking at the same moment start one search that one of them pays", () => SearchAndRequestRoutes().GetAwaiter().GetResult());
        suite.Add("guest vote routes: while the catalogue is busy with a long write a vote, a suggestion and a live search answer 503 with Retry-After, store and start nothing, and work again afterwards", () => GuestWritesWhileBusy().GetAwaiter().GetResult());
        suite.Add("guest report routes: GUEST_REPORTS_PER_DAY is changed by an admin account or the admin token, not by a script key with admin rights", () => ReportLimitNeedsAdmin().GetAwaiter().GetResult());
    }

    // ---- the gate -----------------------------------------------------------------------------------------------------

    private static void GateFailsOverBudget()
    {
        var budgets = PerformanceBenchmark.Budgets;
        static string Measured(string budget) => budget.EndsWith("_min", StringComparison.Ordinal) ? budget[..^4] : budget;
        // The keys of PIPE-8 for the guest load, and the rule of the requirement: under guests the same budgets as without them.
        foreach (var key in new[] { "page_first_under_guests_p95_ms", "search_under_guests_p95_ms", "guest_read_p95_ms", "guest_write_p95_ms", "guest_failures",
            "http_page_first_under_guests_p95_ms", "http_search_under_guests_p95_ms", "http_guest_read_p95_ms", "http_guest_write_p95_ms", "http_failures" })
            Check.True(budgets.ContainsKey(key), key + " has a budget");
        Check.True(budgets["page_first_under_guests_p95_ms"] == budgets["page_first_p95_ms"] && budgets["http_page_first_under_guests_p95_ms"] == budgets["page_first_p95_ms"]
            && budgets["search_under_guests_p95_ms"] == budgets["search_p95_ms"] && budgets["http_search_under_guests_p95_ms"] == budgets["search_p95_ms"], "under guests: the existing budgets");
        Check.True(budgets["guest_failures"] == 0 && budgets["http_failures"] == 0, "nothing a guest did may fail");

        // Every number exactly at its budget: inside.
        JsonObject AtBudget() => new(budgets.Select(pair => KeyValuePair.Create(Measured(pair.Key), (JsonNode?)JsonValue.Create(pair.Value))));
        Check.Equal(0, PerformanceBenchmark.OverBudget(AtBudget()).Count);
        Check.Equal(0, PerformanceBenchmark.Finish(AtBudget(), gate: true, TextWriter.Null));

        // One number over (or, for a minimum, under) its budget fails the gate, whichever key it is, and names it.
        foreach (var (name, budget) in budgets)
        {
            var result = AtBudget();
            var minimum = name.EndsWith("_min", StringComparison.Ordinal);
            // A count (failures) as the whole number the benchmark writes; a time as a fraction just past the budget.
            result[Measured(name)] = budget == 0 ? JsonValue.Create(1L) : JsonValue.Create(minimum ? budget - 0.5 : budget + 0.5);
            using var printed = new StringWriter();
            Check.Equal(1, PerformanceBenchmark.Finish(result, gate: true, printed));
            var over = result["over_budget"]!.AsArray();
            Check.True(over.Count == 1 && over[0]!.GetValue<string>().StartsWith(Measured(name) + " ", StringComparison.Ordinal) && over[0]!.GetValue<string>().Contains("vs budget", StringComparison.Ordinal), name + ": " + over.ToJsonString());
            Check.True(printed.ToString().Contains("\"over_budget\"", StringComparison.Ordinal) && result["budgets"]![name]!.GetValue<double>() == budget, "the report carries the budgets and what is over them");
            // Without --gate the same run is only reported.
            Check.Equal(0, PerformanceBenchmark.Finish(result, gate: false, TextWriter.Null));
        }
        var slow = AtBudget();
        slow["page_first_under_guests_p95_ms"] = 251.0;
        Check.Equal("page_first_under_guests_p95_ms 251 vs budget 250", PerformanceBenchmark.OverBudget(slow).Single()!.GetValue<string>());

        // A budgeted number that is missing (or is not a number) is not passed over: the gate fails and says so.
        var lost = AtBudget();
        lost.Remove("http_search_under_guests_p95_ms"); lost["guest_read_p95_ms"] = null;
        var missing = PerformanceBenchmark.OverBudget(lost).Select(node => node!.GetValue<string>()).ToArray();
        Check.True(missing.Length == 2 && missing.All(line => line.Contains("not measured", StringComparison.Ordinal)), string.Join("; ", missing));
        Check.Equal(1, PerformanceBenchmark.Finish(lost, gate: true, TextWriter.Null));

        // Hard rule 3: a slow run is a number over its budget in the report, nothing else: no word of a source or a title.
        var text = string.Join(' ', PerformanceBenchmark.OverBudget(slow).Select(node => node!.GetValue<string>()));
        Check.True(!text.Contains("source", StringComparison.OrdinalIgnoreCase) && !text.Contains("missing", StringComparison.OrdinalIgnoreCase) && !text.Contains("outage", StringComparison.OrdinalIgnoreCase), text);
    }

    private static void GuestLoadOverHttp()
    {
        var result = new JsonObject();
        PerformanceBenchmark.GuestLoadHttp(result, entries: 400, guests: 8, seconds: 2);
        var text = result.ToJsonString();
        Check.True(result["http_guests"]!.GetValue<int>() == 8 && result["http_failures"]!.GetValue<long>() == 0, "eight guest devices, nothing failed: " + text);
        // Each guest read the catalogue and sent at least its request and its report; a refusal (429, 503) is counted apart.
        Check.True(result["http_guest_requests"]!.GetValue<long>() >= 8 * 6 && result["http_guest_writes"]!.GetValue<long>() + result["http_guest_refused"]!.GetValue<long>() >= 16, text);
        var http = PerformanceBenchmark.Budgets.Where(pair => pair.Key.StartsWith("http_", StringComparison.Ordinal)).ToDictionary(pair => pair.Key, pair => pair.Value);
        Check.True(http.Count == 5, "five budgets of the HTTP run");
        Check.Equal("[]", PerformanceBenchmark.OverBudget(result, http).ToJsonString());
    }

    // ---- one count for requests and searches (follow-up a) -------------------------------------------------------------

    private static void RequestsAndSearchesOneCount()
    {
        using var temp = new Sandbox();
        using var database = new SqliteDatabase(new AutoSourcarrSettings { DataDir = temp.Path });
        new SchemaMigrator(database).Initialize();
        var limit = 3;
        var requests = new GuestRequests(database, null) { Options = () => GuestRequestOptions.Default with { Limit = limit } };
        var search = new GuestLiveSearch(database);
        var sam = new GuestRequester("guest:sam", "Sam", []); var kim = new GuestRequester("guest:kim", "Kim", []);
        static JsonObject Wanted(string title) => new() { ["title"] = title };
        // The search's count as the route takes it: the limit and everything used, asked inside the write.
        long Charge(GuestRequester who, string title) =>
            search.Charge(who.Key, who.Name, "1001", title, catalog => { var now = requests.Used(catalog, who); return (now.Limit, now.Used); }, CancellationToken.None);
        long Used(GuestRequester who) => requests.Allowance(who)["used"]!.GetValue<long>();

        // Searches first: two searches leave one request.
        Check.True(Charge(sam, "First") > 0 && Charge(sam, "Second") > 0, "two searches");
        Check.True(Used(sam) == 2 && requests.Allowance(sam)["remaining"]!.GetValue<long>() == 1, "the allowance shows the searches: " + requests.Allowance(sam).ToJsonString());
        var sent = requests.Submit(sam, [Wanted("Wanted One"), Wanted("Wanted Two")]);
        Check.Equal("requested,over-limit", string.Join(',', sent.Outcomes.Select(outcome => outcome.State)));
        Check.True(sent.Used == 3 && Used(sam) == 3, "used after the submit counts both");
        Check.True(Charge(sam, "Third") == 0 && search.Used(sam.Key, 0) == 2, "a search at the limit is refused and not counted");
        // Requests first: three requests leave no search. Another guest's count is their own.
        Check.Equal("requested,requested,requested", string.Join(',', requests.Submit(kim, [Wanted("K One"), Wanted("K Two"), Wanted("K Three")]).Outcomes.Select(outcome => outcome.State)));
        Check.True(Charge(kim, "Any") == 0 && Used(kim) == 3, "a search after three requests is refused");
        // A search that is given back is a request again.
        database.Write(DatabaseFile.Catalog, catalog => catalog.Execute("DELETE FROM " + GuestLiveSearch.Table + " WHERE searcher_key='guest:sam' AND query='Second'"));
        Check.True(Used(sam) == 2 && requests.Submit(sam, [Wanted("Wanted Two")]).Outcomes.Single().State == "requested", "given back");
        // No limit (0): nothing is refused; searches are still written.
        limit = 0;
        Check.True(Charge(kim, "Unlimited") > 0 && requests.Allowance(kim)["remaining"] is null, "no limit");

        // Requests and searches of one guest at the same moment: each decides inside its own write, so together they
        // stop exactly at the limit, whatever the order.
        limit = 5;
        var pat = new GuestRequester("guest:pat", "Pat", []);
        using var go = new ManualResetEventSlim();
        var taken = 0;
        var work = Enumerable.Range(0, 16).Select(index => Task.Run(() =>
        {
            go.Wait(TimeSpan.FromSeconds(20));
            var took = index % 2 == 0 ? requests.Submit(pat, [Wanted("Parallel " + index)]).Outcomes.Single().State == "requested" : Charge(pat, "Parallel " + index) > 0;
            if (took) Interlocked.Increment(ref taken);
        })).ToArray();
        go.Set();
        Task.WaitAll(work, TimeSpan.FromSeconds(60));
        var stored = ReportScalar(database, DatabaseFile.Catalog, "SELECT (SELECT COUNT(*) FROM guest_request_requesters WHERE requester_key='guest:pat' AND counted=1) + (SELECT COUNT(*) FROM guest_live_searches WHERE searcher_key='guest:pat')");
        Check.True(taken == 5 && stored == 5 && Used(pat) == 5, "exactly the limit: " + taken + " taken, " + stored + " stored");
    }

    // ---- the search paths that had no test (follow-up d) ---------------------------------------------------------------

    private static async Task SearchCancelledInQueue()
    {
        using var rig = new VoteRig(1);
        await using var queue = new JobQueue(new TaskRegistry(), options: new JobQueueOptions { Workers = 1 });
        var calls = new List<string>();
        var search = new GuestLiveSearch(rig.Database, () => DateTimeOffset.FromUnixTimeSeconds(rig.Now)) { Jobs = queue, Search = FakeSource(calls) };
        // The one worker is busy, so the guest's search waits in the queue.
        using var release = new ManualResetEventSlim();
        using var started = new ManualResetEventSlim();
        var blocker = queue.Enqueue(new JobType("test-blocker", "Blocker"), "", _ => { started.Set(); release.Wait(TimeSpan.FromSeconds(30)); return Task.CompletedTask; });
        Check.True(started.Wait(TimeSpan.FromSeconds(20)), "the worker is busy");
        var id = GuestLiveSearch.Id("1001", "Title 0");
        Check.True(search.Reserve(id, "1001", "Source 1001", "Title 0"), "taken");
        var charge = search.Charge("guest:sam", "sam", "1001", "Title 0", limit: 3, days: 7, requestsUsed: 0, CancellationToken.None);
        Check.True(charge > 0 && search.Start(id, charge, admin: false) && search.Used("guest:sam", 0) == 1, "queued and counted");
        // A reset (or a shutdown) empties the queue: the search never ran.
        var stopping = queue.StopBackgroundAsync("a reset", TimeSpan.FromSeconds(20));
        var ended = await Settled(search, id);
        Check.True(ended["status"]!.GetValue<string>() == GuestLiveSearch.Unavailable && ended["results"] is null && ended["found"] is null && ended["retry_after_seconds"]!.GetValue<long>() >= 1, ended.ToJsonString());
        Check.True(calls.Count == 0, "the source was never asked");
        // What it cost is given back (the refund follows the state by a moment).
        for (var round = 0; round < 200 && search.Used("guest:sam", 0) != 0; round++) await Task.Delay(25);
        Check.Equal(0L, search.Used("guest:sam", 0));
        release.Set();
        await stopping; await blocker.Completion;
        // Forgotten after the retry time, so it can be asked again; never kept as an answer.
        rig.Now += (long)search.RetryAfter.TotalSeconds + 1;
        Check.True(search.Peek(id) is null && search.Reserve(id, "1001", "Source 1001", "Title 0"), "it can be searched again");
    }

    private static async Task SearchAndRequestRoutes()
    {
        using var temp = new Sandbox();
        await using var app = await Start(temp.Path, Settings(temp.Path) with { GuestAccess = "invite", GuestRequestLimit = 3 });
        var database = app.Runtime.Database;
        var votes = app.Runtime.VotesForTests!;
        var search = votes.Search;
        var calls = new List<string>();
        var source = FakeSource(calls);
        var hold = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        search.Search = async (id, title, token) =>
        {
            if (title.StartsWith("Shared", StringComparison.OrdinalIgnoreCase)) { lock (calls) calls.Add(title); await hold.Task.WaitAsync(token); return new JsonObject { ["mangas"] = new JsonArray() }; }
            return await source(id, title, token);
        };
        votes.SearchBurst = new(1_000_000, TimeSpan.FromMinutes(1));
        ReportEntry(database, "Title 0", ("1001", 500));
        var (samToken, samInvite, _) = await Join(app, "Sam");
        var (kimToken, kimInvite, _) = await Join(app, "Kim");
        var (patToken, patInvite, _) = await Join(app, "Pat");
        using var sam = app.Client(Site(GuestCookie(samToken)));
        using var kim = app.Client(Site(GuestCookie(kimToken)));
        using var pat = app.Client(Site(GuestCookie(patToken)));
        const string Search = "/api/v1/guest/find-merge/search", Requests = "/api/v1/guest/requests";
        long Rows(string where) => ReportScalar(database, DatabaseFile.Catalog, "SELECT COUNT(*) FROM guest_live_searches WHERE " + where);
        async Task<JsonObject> Allowance(HttpClient client) => (await client.GetFromJsonAsync<JsonObject>(Requests))!["allowance"]!.AsObject();

        // A search counts in the allowance the guest reads, on both pages that show it.
        var first = await Send(sam, Search, new() { ["source_id"] = "1001", ["title"] = "Title 0" });
        Check.Equal(HttpStatusCode.Accepted, first.Status);
        await Settled(search, first.Body["id"]!.GetValue<string>());
        var allowance = await Allowance(sam);
        Check.True(allowance["used"]!.GetValue<long>() == 1 && allowance["remaining"]!.GetValue<long>() == 2 && allowance["limit"]!.GetValue<int>() == 3, allowance.ToJsonString());
        var mine = (await sam.GetFromJsonAsync<JsonObject>("/api/v1/guest/mine"))!["limits"]!["requests"]!;
        Check.True(mine["used"]!.GetValue<long>() == 1 && mine["remaining"]!.GetValue<long>() == 2, mine.ToJsonString());
        // A request after it: the answer of the submit counts both.
        var asked = await Send(sam, Requests, new() { ["title"] = "Wanted One" });
        Check.True(asked.Status == HttpStatusCode.Created && asked.Body["limit"]!["used"]!.GetValue<int>() == 2 && asked.Body["limit"]!["remaining"]!.GetValue<int>() == 1, asked.Body.ToJsonString());

        // Class A: the limit is read in the search's own write. A request of the same guest that lands after the route
        // looked at everything else and just before that write (the hook) takes the last place, and the search sees it.
        var requester = new GuestRequester("guest:" + samInvite, "Sam", []);
        var searches = calls.Count;
        votes.BeforeWrite = () => Check.Equal("requested", app.Runtime.RequestStoreForTests!.Submit(requester, [new JsonObject { ["title"] = "Wanted Two" }]).Outcomes.Single().State);
        using (var over = await sam.PostAsync(Search, Json(new() { ["source_id"] = "1001", ["title"] = "Just too late" })))
            Check.True(over.StatusCode == HttpStatusCode.TooManyRequests && over.Headers.RetryAfter is not null, "the search that would be the fourth: " + over.StatusCode);
        votes.BeforeWrite = null;
        Check.True(calls.Count == searches && search.Peek(GuestLiveSearch.Id("1001", "Just too late")) is null && Rows("searcher_key='guest:" + samInvite + "'") == 1, "nothing started, nothing counted, nothing left behind");
        Check.Equal(3L, (await Allowance(sam))["used"]!.GetValue<long>());
        // And the other way round: at the limit (two requests and one search) a further request is over the limit.
        var late = await Send(sam, Requests, new() { ["title"] = "Wanted Three" });
        Check.True(late.Status == HttpStatusCode.OK && late.Body["counts"]!["over_limit"]!.GetValue<int>() == 1 && late.Body["counts"]!["requested"]!.GetValue<int>() == 0, late.Body.ToJsonString());

        // Two guests ask for the same title on the same source at the same moment: one search, paid by one of them.
        var both = await Task.WhenAll(Send(kim, Search, new() { ["source_id"] = "1001", ["title"] = "Shared title" }), Send(pat, Search, new() { ["source_id"] = "1001", ["title"] = "shared  TITLE" }));
        Check.True(both.All(answer => answer.Status == HttpStatusCode.Accepted && answer.Body["status"]!.GetValue<string>() == "searching") && both[0].Body["id"]!.GetValue<string>() == both[1].Body["id"]!.GetValue<string>(),
            both[0].Status + " " + both[0].Body.ToJsonString() + " / " + both[1].Status + " " + both[1].Body.ToJsonString());
        hold.SetResult();
        var shared = await Settled(search, both[0].Body["id"]!.GetValue<string>());
        Check.True(shared["status"]!.GetValue<string>() == GuestLiveSearch.Done && calls.Count(title => title.StartsWith("Shared", StringComparison.OrdinalIgnoreCase)) == 1, "the source was asked once: " + string.Join(", ", calls));
        Check.Equal(1L, Rows("searcher_key IN ('guest:" + kimInvite + "','guest:" + patInvite + "')"));
        Check.Equal(1L, (await Allowance(kim))["used"]!.GetValue<long>() + (await Allowance(pat))["used"]!.GetValue<long>());
    }

    private static async Task GuestWritesWhileBusy()
    {
        using var temp = new Sandbox();
        await using var app = await Start(temp.Path, Settings(temp.Path) with { GuestAccess = "invite" });
        var database = app.Runtime.Database;
        var votes = app.Runtime.VotesForTests!;
        var calls = new List<string>();
        votes.Search.Search = FakeSource(calls);
        var a = ReportEntry(database, "Solo Story", ("1001", 501));
        var b = ReportEntry(database, "Solo Story (Colour)", ("1002", 502));
        var c = ReportEntry(database, "Other Story", ("1001", 601));
        votes.Groups = () => Snapshot((a, b, 0.97));
        votes.ListChanged();
        var (samToken, samInvite, _) = await Join(app, "Sam");
        using var sam = app.Client(Site(GuestCookie(samToken)));
        const string Vote = "/api/v1/guest/duplicates/vote", Suggest = "/api/v1/guest/duplicates/suggest", Search = "/api/v1/guest/find-merge/search";
        long Rows(string table) => ReportScalar(database, DatabaseFile.Catalog, "SELECT COUNT(*) FROM " + table);
        JsonObject VoteBody() => new() { ["left_entry_id"] = a, ["right_entry_id"] = b, ["vote"] = 1 };
        JsonObject SuggestBody() => new() { ["picks"] = new JsonArray(new JsonObject { ["entry_id"] = a }, new JsonObject { ["entry_id"] = c }) };
        JsonObject SearchBody() => new() { ["source_id"] = "1001", ["title"] = "Busy title" };

        // A long write holds the catalogue's writer turn (a reset, a big import step).
        using var release = new ManualResetEventSlim();
        using var holding = new ManualResetEventSlim();
        var writer = Task.Run(() => database.Write(DatabaseFile.Catalog, _ => { holding.Set(); release.Wait(TimeSpan.FromSeconds(60)); return 0; }));
        Check.True(holding.Wait(TimeSpan.FromSeconds(20)), "the long write holds the writer turn");
        foreach (var (path, body) in new[] { (Vote, VoteBody()), (Suggest, SuggestBody()), (Search, SearchBody()) })
        {
            // Each of the three waits its own second for the writer (the "answer at once for five seconds" mark is cleared in between).
            Interlocked.Exchange(ref votes.BusyUntil, 0);
            using var busy = await sam.PostAsync(path, Json(body));
            Check.True(busy.StatusCode == HttpStatusCode.ServiceUnavailable && busy.Headers.RetryAfter is not null, path + " while the catalogue is busy: " + busy.StatusCode);
            Check.True((await busy.Content.ReadAsStringAsync()).Contains("Nothing was stored", StringComparison.Ordinal), path + ": says that nothing was stored");
        }
        // After one of them waited, the next is refused at once: guests do not queue up on the account lock.
        var quick = System.Diagnostics.Stopwatch.StartNew();
        using (var again = await sam.PostAsync(Vote, Json(VoteBody())))
            Check.True(again.StatusCode == HttpStatusCode.ServiceUnavailable && quick.ElapsedMilliseconds < 900, "refused at once: " + again.StatusCode + " after " + quick.ElapsedMilliseconds + " ms");
        // The sign-in still answers, and reads are not held up by the guest writes.
        Check.Equal("guest", (await sam.GetFromJsonAsync<JsonObject>("/api/v1/auth/me"))!["role"]!.GetValue<string>());
        release.Set(); await writer;
        // Nothing was stored, nothing was started, and the search is not left behind as running.
        Check.True(Rows("guest_votes") == 0 && Rows("guest_vote_pairs") == 0 && Rows("guest_live_searches") == 0 && calls.Count == 0, "nothing stored while busy");
        Check.True(votes.Search.Peek(GuestLiveSearch.Id("1001", "Busy title")) is null, "the refused search was given back");
        // Afterwards the same three writes work.
        Interlocked.Exchange(ref votes.BusyUntil, 0);
        Check.Equal(HttpStatusCode.OK, (await Send(sam, Vote, VoteBody())).Status);
        Check.Equal(HttpStatusCode.OK, (await Send(sam, Suggest, SuggestBody())).Status);
        var started = await Send(sam, Search, SearchBody());
        Check.Equal(HttpStatusCode.Accepted, started.Status);
        await Settled(votes.Search, started.Body["id"]!.GetValue<string>());
        Check.True(Rows("guest_votes") == 2 && Rows("guest_live_searches WHERE searcher_key='guest:" + samInvite + "'") == 1 && calls.Count == 1, "stored after the long write ended");
    }

    // ---- who changes the report limit (follow-up b) --------------------------------------------------------------------

    private static async Task ReportLimitNeedsAdmin()
    {
        using var temp = new Sandbox();
        await using var app = await Start(temp.Path, Settings(temp.Path) with { GuestAccess = "invite" });
        var accounts = app.Runtime.Access!.Accounts;
        var owner = accounts.CreateOwner("owner", "owner-password");
        var (_, robotKey) = accounts.CreateKey("Robot", "script", Role.Admin);
        using var robot = app.Client(Site(("X-Api-Key", robotKey)));
        using var token = app.Client(Site(("X-Admin-Token", "configured-admin-token")));
        using var person = app.Client(Site(("Cookie", AccessControlMiddleware.SessionCookie + "=" + accounts.IssueSession(owner.Id))));
        async Task<JsonObject> Current(HttpClient client) => (await client.GetFromJsonAsync<JsonObject>("/api/v1/settings"))!;
        async Task<HttpResponseMessage> Put(HttpClient client, int value) =>
            await client.PutAsync("/api/v1/settings", Json(new() { ["revision"] = (await Current(client))["revision"]!.GetValue<string>(), ["values"] = new JsonObject { [GuestReports.DailyLimitKey] = value } }));
        // The value in force, as the report route applies it (read anew: it is remembered for five seconds).
        string Saved() { app.Runtime.ForgetReportLimitForTests(); return app.Runtime.ReportsForTests!.Store.Usage("guest:nobody").Limit.ToString(System.Globalization.CultureInfo.InvariantCulture); }

        // A script key with admin rights reads the settings but does not change how many reports guests may send.
        var before = Saved();
        using (var refused = await Put(robot, 500))
        {
            Check.Equal(HttpStatusCode.Forbidden, refused.StatusCode);
            Check.True((await refused.Content.ReadAsStringAsync()).Contains(GuestReports.DailyLimitKey, StringComparison.Ordinal), "the refusal names the setting");
        }
        using (var refused = await Put(robot, 0)) Check.Equal(HttpStatusCode.Forbidden, refused.StatusCode); // nor switch guest reports off
        Check.Equal(before, Saved());
        // Sending the value in force is no change: nothing to refuse (the key may save its other settings in the same request).
        using (var same = await Put(robot, GuestReports.DefaultDailyLimit)) Check.Equal(HttpStatusCode.OK, same.StatusCode);
        // The admin token and a signed-in admin account do.
        using (var saved = await Put(token, 7)) Check.Equal(HttpStatusCode.OK, saved.StatusCode);
        Check.Equal("7", Saved());
        using (var saved = await Put(person, 9)) Check.Equal(HttpStatusCode.OK, saved.StatusCode);
        Check.Equal("9", Saved());
    }
}

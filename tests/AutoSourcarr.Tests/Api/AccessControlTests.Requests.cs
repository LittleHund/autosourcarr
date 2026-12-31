using System.Net;
using System.Net.Http.Json;
using System.Text;
using System.Text.Json.Nodes;
using AutoSourcarr.Api.Security;
using AutoSourcarr.Core.Accounts;
using AutoSourcarr.Core.Guests;
using AutoSourcarr.Core.Guests.Requests;
using AutoSourcarr.Core.Imports;
using AutoSourcarr.Core.Imports.Backup;
using AutoSourcarr.Core.Matching;
using AutoSourcarr.Core.Matching.Decisions;
using AutoSourcarr.Core.Matching.Ingest;
using AutoSourcarr.Core.Matching.Manual;
using AutoSourcarr.Core.Notifications;
using AutoSourcarr.Core.Persistence;
using AutoSourcarr.Core.Settings;
using AutoSourcarr.Tests.Matching;

namespace AutoSourcarr.Tests.Api;

/// <summary>
/// 0.6.2 (GST-3, GST-4, GST-1 "import a backup"): guest requests. The store tests run the real import pipeline over a
/// database of their own, with a main library and sources that only record what they were asked; the route tests run
/// the whole app like the route matrix.
/// </summary>
public static partial class AccessControlTests
{
    private static void RegisterRequests(TestSuite suite)
    {
        suite.Add("guest requests: a guest's backup and typed titles become requests and start no search, no source request, no library read and no import run", RequestsStartNothing);
        suite.Add("guest requests: two guests asking for one title share one request; approving runs the normal import with the admin as actor, completes the request and names every requester in the notification", RequestsApprove);
        suite.Add("guest requests: an auto-approved guest's titles pass only what the import's automatic gate passes (nothing below the title floor, no title without an agreeing creator, no edition conflict); the rest waits for an admin", RequestsAutoApprove);
        suite.Add("guest requests: the 21st title in a week is refused with the default limit, parallel submits cannot pass it, the window moves, and exempt users, groups and auto-approved guests are not limited", RequestsLimit);
        suite.Add("guest requests: a declined request stays declined for the same guest and title without a new request, another guest may ask, and an admin can take the decline back", RequestsDeclined);
        suite.Add("guest requests: a source that does not answer never declines or completes a request, a skipped row declines it, and a run cleared from the history can be approved again", RequestsFollowTheImport);
        suite.Add("guest requests: the settings name guests by identity or portal group and never by a name (a colliding name grants nothing), unreadable values give nobody more, and the approval file reads back as the same rows without a source, an address or a cover address", RequestsOptionsAndFile);
        suite.Add("guest requests: requests travel in a backup's catalogue copy, and neither a catalogue reset nor a full reset clears them", RequestsBackupAndReset);
        suite.Add("guest requests: a row supplied by a guest who is not auto-approved is never approved automatically; an auto-approved guest who joins replaces it with its own row first", RequestsPayloadOwner);
        suite.Add("guest requests: a source id or source address in a guest's backup cannot pick an entry; the request is matched by its title through the gate or waits", RequestsNoSourceAddress);
        suite.Add("guest requests: a guest's backup is cut down before it is decoded: too many titles and too much unpacked data are refused, chapters are skipped, source and addresses dropped", RequestsBackupReduced);
        suite.Add("guest requests: my requests and reports: open and archived pages with a cursor, only the guest's own, nothing that names another guest", RequestsOwnItems);
        suite.Add("guest requests: finished requests are bounded to the newest 2,000 of 180 days; open ones and ones that still count toward a limit stay; a declined title can be asked again only after its row is gone", RequestsPruned);
        suite.Add("guest request routes: GET /guest/mine answers reports and requests of the caller only, pages each section, and the admin list has the archive", () => RequestsMineRoute().GetAwaiter().GetResult());
        suite.Add("guest request routes: a guest sends titles and a backup and reads only its own requests; admins see all with their requesters; keys, the admin token and other guests are refused where they should be", () => RequestRoutes().GetAwaiter().GetResult());
        suite.Add("guest request routes: a request that waits while the invite is revoked or GUEST_ACCESS is switched off stores nothing (asked again with the write), and GUEST_REQUESTS off refuses guests", () => RequestHeldWrites().GetAwaiter().GetResult());
        suite.Add("guest request routes: a guest of the sign-in portal is limited by its group, and only an admin (never a script key) changes the request rules", () => RequestExternalAndRules().GetAwaiter().GetResult());
    }

    private const string RequestHarbor = "9101", RequestQuill = "-4611686018427387904";

    /// <summary>The main library as the import sees it; it only records what it was asked.</summary>
    private sealed class RequestLibrary : IImportLibrary
    {
        public List<long> Added { get; } = [];
        public int Reads, Adds;
        public Task<IReadOnlySet<long>> SubscribedAsync(CancellationToken cancellationToken)
        {
            Interlocked.Increment(ref Reads);
            lock (Added) return Task.FromResult<IReadOnlySet<long>>(Added.ToHashSet());
        }
        public Task<ImportLibraryOutcome> AddAsync(long entryId, IReadOnlyList<string> titles, Func<bool> superseded, CancellationToken cancellationToken)
        {
            Interlocked.Increment(ref Adds);
            lock (Added)
            {
                if (Added.Contains(entryId)) return Task.FromResult(new ImportLibraryOutcome("existing", "Already in main Suwayomi library"));
                Added.Add(entryId);
            }
            return Task.FromResult(new ImportLibraryOutcome("added", "Added to main Suwayomi library"));
        }
        public Task<ImportLibraryOutcome> RemoveAsync(long entryId, IReadOnlyList<string> titles, Func<bool> superseded, CancellationToken cancellationToken) =>
            Task.FromResult(new ImportLibraryOutcome("preserved", "not removed in this test"));
    }

    private sealed class RequestSources : IImportSourceSearch
    {
        private readonly Dictionary<string, List<(string Query, JsonObject Manga)>> _answers = new(StringComparer.Ordinal);
        public List<(string Source, string Query)> Searched { get; } = [];
        public bool TimesOut;
        public void Answer(string sourceId, long id, string title, string url, string author)
        {
            if (!_answers.TryGetValue(sourceId, out var list)) _answers[sourceId] = list = [];
            list.Add((TextMatcher.NormalizeTitle(title), new JsonObject { ["id"] = id, ["title"] = title, ["url"] = url, ["author"] = author, ["artist"] = author, ["description"] = "", ["thumbnailUrl"] = "", ["initialized"] = true }));
        }
        public Task<IReadOnlyList<JsonObject>> SearchAsync(string sourceId, string query, CancellationToken cancellationToken)
        {
            lock (Searched) Searched.Add((sourceId, query));
            if (TimesOut) throw new TimeoutException("Source request timed out after 8s of execution");
            var key = TextMatcher.NormalizeTitle(query);
            IReadOnlyList<JsonObject> found = _answers.TryGetValue(sourceId, out var list) ? list.Where(answer => answer.Query == key).Select(answer => (JsonObject)answer.Manga.DeepClone()).ToList() : [];
            return Task.FromResult(found);
        }
        public Task<JsonObject?> DetailsAsync(long mangaId, CancellationToken cancellationToken) => Task.FromResult<JsonObject?>(null);
    }

    private sealed class RequestRig : IDisposable
    {
        private readonly Sandbox _temp = new();
        public SqliteDatabase Database { get; }
        public InMemoryDecisionLog Log { get; } = new();
        public RequestLibrary Library { get; } = new();
        public RequestSources Sources { get; } = new();
        public ImportRuns Runs { get; }
        public GuestRequests Requests { get; }
        public long Now = 1_800_000_000;
        public GuestRequestOptions Options = GuestRequestOptions.Default;
        public List<(string Kind, string Text)> Notices { get; } = [];
        public string DataDirectory => _temp.Path;

        public RequestRig()
        {
            Database = new SqliteDatabase(new AutoSourcarrSettings { DataDir = _temp.Path });
            new SchemaMigrator(Database).Initialize();
            MatchingFixtures.Source(Database, RequestHarbor, "Harborlight (EN)", "en");
            MatchingFixtures.Source(Database, RequestQuill, "Quillfeed", "en");
            Sources.Answer(RequestHarbor, 501, "Lantern Keeper of the Ninth Harbor", "/series/lantern-keeper-ninth-harbor", "Mirela Tov");
            Sources.Answer(RequestQuill, 601, "The Clockwork Orchard (Colored)", "/title/clockwork-orchard-colored", "Ansel Brightwater");
            var gate = new object();
            Runs = new ImportRuns(Database, gate, Log, new EntryIngest(Database, gate, Log))
            {
                Manual = new ManualDecisions(Database, gate, Log), Library = Library, Sources = Sources, History = Log, DataDirectory = _temp.Path,
                SourceCooldown = TimeSpan.FromMilliseconds(30),
            };
            Requests = new GuestRequests(Database, Runs, () => DateTimeOffset.FromUnixTimeSeconds(Now))
            {
                Options = () => Options, Notify = (kind, text) => { lock (Notices) Notices.Add((kind, text)); }, SyncDelay = TimeSpan.FromMilliseconds(20),
            };
            // What the app does (ApplicationRuntime.Requests.cs): every change of an import run is offered to the requests.
            Runs.Changed = Requests.ImportChanged;
        }

        /// <summary>Waits until the import and what the requests read from it have settled.</summary>
        public void Settle()
        {
            for (var round = 0; round < 3; round++)
            {
                Runs.Idle().GetAwaiter().GetResult();
                Requests.Idle().GetAwaiter().GetResult();
            }
        }

        public long Count(string sql) => Database.Read(DatabaseFile.Catalog, c => Convert.ToInt64(c.Scalar(sql), System.Globalization.CultureInfo.InvariantCulture));
        public DatabaseRow Request(long id) => Database.Read(DatabaseFile.Catalog, c => c.Query("SELECT * FROM guest_requests WHERE id=$id", ("$id", id)).Single());
        public JsonObject[] Open() => Requests.List()["requests"]!.AsArray().Select(node => node!.AsObject()).ToArray();
        public void Dispose() { Settle(); Database.Dispose(); _temp.Dispose(); }
    }

    private static readonly GuestRequester Sam = new("guest:invite-sam", "Sam", []), Kim = new("guest:invite-kim", "Kim", []);
    private static readonly DecisionActor Admin = DecisionActor.User("owner");
    private static JsonObject Wanted(string title, string author = "") => new() { ["title"] = title, ["author"] = author };
    private static List<JsonObject> BackupRows() =>
        MihonBackupReader.Read(File.ReadAllBytes(Path.Combine(AppContext.BaseDirectory, "Fixtures", "backups", "mihon-0.21.tachibk"))).Manga.Select(manga => manga.ToJson()).ToList();
    private static string[] States(GuestSubmitResult result) => result.Outcomes.Select(outcome => outcome.State).ToArray();

    private static void RequestsStartNothing()
    {
        using var rig = new RequestRig();
        // The sample backup: two library titles and one that is not in the guest's library.
        var sent = rig.Requests.Submit(Sam, BackupRows(), "backup");
        Check.Equal("requested,requested", string.Join(',', States(sent)));
        var typed = rig.Requests.Submit(Sam, [Wanted("Salt Road Couriers", "Ines Varga"), Wanted("   "), Wanted("salt road couriers")]);
        Check.Equal("requested,invalid", string.Join(',', States(typed)));
        Check.Equal(3L, rig.Count("SELECT COUNT(*) FROM guest_requests WHERE status='pending'"));
        Check.True(sent.AutoApprove.Count == 0 && sent.Limit == 20 && typed.Used == 3, "nobody is auto-approved by default; three titles counted");

        // Nothing else happened: no search, no library read, no import run or row, no decision, no kept upload.
        Check.True(rig.Sources.Searched.Count == 0 && rig.Library.Reads == 0 && rig.Library.Adds == 0, "no source request and no main library call");
        Check.Equal(0L, rig.Count("SELECT (SELECT COUNT(*) FROM import_runs)+(SELECT COUNT(*) FROM import_items)+(SELECT COUNT(*) FROM entries)"));
        Check.True(rig.Log.Entries.Count == 0 && !Directory.Exists(Path.Combine(rig.DataDirectory, "imports")), "no decision and no stored upload");
        rig.Settle();
        Check.True(rig.Sources.Searched.Count == 0 && rig.Count("SELECT COUNT(*) FROM import_runs") == 0, "and nothing was queued for later");

        // What is kept of a guest's row: the fields the import reads, never the cover address of the guest's file.
        var raw = rig.Database.Read(DatabaseFile.Catalog, c => c.QueryAs<string>("SELECT raw_json FROM guest_requests ORDER BY id"));
        Check.True(raw.All(text => !text.Contains("thumbnail", StringComparison.OrdinalIgnoreCase)) && raw.All(text => !text.Contains("\"url\"", StringComparison.Ordinal) && !text.Contains("\"source", StringComparison.Ordinal)) && raw[0].Contains("\"author\":\"Mirela Tov\"", StringComparison.Ordinal), raw[0]);
        Check.True(GuestRequests.Clean(new JsonObject { ["title"] = "A\u0007B\r\nC", ["thumbnailUrl"] = "http://10.0.0.1/x", ["description"] = new string('d', 9000) }) is { } clean
            && clean["title"]!.GetValue<string>() == "AB C" && !clean.ContainsKey("thumbnailUrl") && clean["description"]!.GetValue<string>().Length == 4000, "a row is cleaned and bounded");
        // Hard rule 2: a guest's row cannot carry what the import treats as evidence or as "already in the library": only the listed fields are kept.
        var forged = GuestRequests.Clean(JsonNode.Parse("""{"title":"Forged","_autosourcarr_metadata_identity":{"accepted":[{"provider":"anilist","id":"1"}]},"_autosourcarr_import_kind":"suwayomi","suwayomi_manga_id":7,"realUrl":"http://10.0.0.1/","favorite":true}""")!.AsObject())!;
        Check.Equal(string.Join(',', GuestRequestBackup.RowKeys.Order(StringComparer.Ordinal)), string.Join(',', forged.Select(pair => pair.Key).Order(StringComparer.Ordinal)));
        Check.True(GuestRequests.Clean(new JsonObject { ["title"] = "Not in the library", ["favorite"] = false }) is null, "a backup row that is not a library entry is not asked for");

        // The admins are told once per submit; the guest sees only its own requests.
        Check.True(rig.Notices.Count == 2 && rig.Notices.All(notice => notice.Kind == NotificationKinds.RequestNew) && rig.Notices[0].Text.StartsWith("\"Sam\" asked for 2 titles.", StringComparison.Ordinal), string.Join(" | ", rig.Notices));
        Check.Equal(3, rig.Requests.Mine(Sam)["requests"]!.AsArray().Count);
        Check.Equal(0, rig.Requests.Mine(Kim)["requests"]!.AsArray().Count);
        Check.Throws<ArgumentException>(() => rig.Requests.Submit(Sam, Enumerable.Range(0, GuestRequests.MaxRowsPerSubmit + 1).Select(index => Wanted("T" + index)).ToList()));
    }

    private static void RequestsApprove()
    {
        using var rig = new RequestRig();
        // The catalogue knows both works; the import finds them by title and creator (a guest's row has no source address).
        MatchingFixtures.Entry(rig.Database, "Lantern Keeper of the Ninth Harbor", "Mirela Tov");
        MatchingFixtures.Entry(rig.Database, "The Clockwork Orchard (Colored)", "Ansel Brightwater");
        var sam = rig.Requests.Submit(Sam, BackupRows(), "backup");
        // Kim types the same title in another spelling: one request, two requesters; nothing new for the admin to decide.
        var kim = rig.Requests.Submit(Kim, [Wanted("lantern keeper of the ninth harbor")]);
        Check.Equal("joined", States(kim).Single());
        Check.Equal(sam.Outcomes[0].RequestId, kim.Outcomes[0].RequestId);
        Check.Equal(2L, rig.Count("SELECT COUNT(*) FROM guest_requests"));
        var open = rig.Open();
        Check.Equal("Sam,Kim", string.Join(',', open[0]["requesters"]!.AsArray().Select(row => row!["name"]!.GetValue<string>())));
        Check.True(rig.Requests.Submit(Kim, [Wanted("Lantern Keeper of the Ninth Harbor")]).Outcomes.Single() is { State: "already", Status: GuestRequests.Pending }, "the guest's own open request");
        Check.Equal(1, rig.Requests.Mine(Kim)["requests"]!.AsArray().Count);
        Check.Equal(1, rig.Requests.Mine(Kim)["requests"]![0]!["other_requesters"]!.GetValue<long>());
        Check.True(!rig.Requests.Mine(Kim).ToJsonString().Contains("Sam", StringComparison.Ordinal), "a guest never reads who else asked");

        var ids = open.Select(row => row["id"]!.GetValue<long>()).ToArray();
        var approved = rig.Requests.Approve(ids, Admin, "owner");
        Check.Equal(2, approved["approved"]!.GetValue<int>());
        var importId = approved["import_id"]!.GetValue<string>();
        // A second approval of the same requests takes nothing (the claim is one write).
        Check.Equal(0, rig.Requests.Approve(ids, Admin, "owner")["approved"]!.GetValue<int>());
        rig.Settle();

        // The normal import ran: one run, the upload decision with the admin as actor, the rows matched by the import's own rules.
        var run = rig.Runs.ListRuns()["runs"]!.AsArray().Single()!.AsObject();
        Check.True(run["id"]!.GetValue<string>() == importId && run["state"]!.GetValue<string>() == "completed" && run["added"]!.GetValue<long>() == 2
            && run["filename"]!.GetValue<string>() == "guest-requests-approved-by-owner-2.tachibk", run.ToJsonString());
        var upload = rig.Log.Entries.Single(entry => entry.Kind == "import.upload");
        Check.True(upload.Actor == Admin, "the admin is the actor of the import: " + upload.Actor);
        Check.Equal(2, rig.Log.Kinds.Count(kind => kind == "import.match.automatic"));
        Check.Equal(2, rig.Library.Added.Count);
        foreach (var id in ids)
        {
            var row = rig.Request(id);
            Check.True(row.Text("status") == GuestRequests.Completed && row["entry_id"] is long entry && rig.Library.Added.Contains(entry) && row.Text("decided_by") == "owner" && !row.Flag("auto_approved"), row.Text("status") + " " + row.Text("detail"));
        }
        // Everyone who asked is named in the one notification of the finished request, and each guest sees it in its own list.
        var done = rig.Notices.Where(notice => notice.Kind == NotificationKinds.RequestDone).Select(notice => notice.Text).ToArray();
        Check.True(done.Length == 2 && done.Any(text => text == "\"Lantern Keeper of the Ninth Harbor\" is in the library. Requested by Sam, Kim."), string.Join(" | ", done));
        var mine = rig.Requests.Mine(Kim)["requests"]![0]!.AsObject();
        Check.True(mine["status"]!.GetValue<string>() == "completed" && mine["entry_id"] is JsonValue && mine["finished_at"]!.GetValue<long>() == rig.Now, mine.ToJsonString());
        // Asking again for a title that is in the library is answered at once and makes no request.
        Check.True(rig.Requests.Submit(Kim, [Wanted("The Clockwork Orchard (Colored)")]).Outcomes.Single() is { State: "available", Status: GuestRequests.Completed }, "in the library already");
        Check.True(rig.Count("SELECT COUNT(*) FROM guest_requests") == 2 && rig.Count("SELECT COUNT(*) FROM guest_requests WHERE status IN ('pending','approved')") == 0, "no new request");

        // A host without the import: requests are still taken, approving says so and changes nothing.
        var alone = new GuestRequests(rig.Database, null) { Options = () => rig.Options };
        var waiting = alone.Submit(Sam, [Wanted("Ember Atlas")]).Outcomes.Single().RequestId!.Value;
        Check.Throws<ImportUnavailableException>(() => alone.Approve([waiting], Admin, "owner"));
        Check.Equal(GuestRequests.Pending, rig.Request(waiting).Text("status"));
    }

    private static void RequestsAutoApprove()
    {
        using var rig = new RequestRig();
        rig.Options = GuestRequestOptions.From(new Dictionary<string, string?> { ["GUEST_REQUEST_AUTO_APPROVE"] = Sam.Key });
        var couriers = MatchingFixtures.Entry(rig.Database, "Salt Road Couriers", "Ines Varga");
        MatchingFixtures.Entry(rig.Database, "Glass Harbor Chronicle", "Tomas Reed");
        MatchingFixtures.Entry(rig.Database, "Ember Atlas", "Noor Halden", colorMode: "monochrome");
        MatchingFixtures.Entry(rig.Database, "Paper Lantern Atelier", "Odile Marsh");
        var sent = rig.Requests.Submit(Sam,
        [
            Wanted("Salt Road Couriers", "Ines Varga"),            // the full title with an agreeing creator: the gate passes it
            Wanted("Glass Harbor Chronicles of the Deep", "Tomas Reed"), // below the 0.94 title floor, whatever the creator says
            Wanted("Paper Lantern Atelier"),                       // the full title alone: no identity evidence
            Wanted("Ember Atlas (Colored)", "Noor Halden"),        // an edition conflict (colored against monochrome)
        ]);
        Check.Equal(4, sent.AutoApprove.Count);
        Check.True(sent.Limit == 0, "auto-approved guests are exempt from the limit by default");
        Check.True(rig.Notices.Count == 0, "no \"waiting for you\" message for requests that skip the queue");
        var approved = rig.Requests.ApproveAutomatic(sent.AutoApprove, Sam);
        Check.Equal(4, approved["approved"]!.GetValue<int>());
        rig.Settle();

        var rows = sent.Outcomes.Select(outcome => rig.Request(outcome.RequestId!.Value)).ToArray();
        Check.True(rows[0].Text("status") == GuestRequests.Completed && rows[0].Integer("entry_id") == couriers && rows[0].Flag("auto_approved"), rows[0].Text("status") + ": " + rows[0].Text("detail"));
        foreach (var row in rows.Skip(1))
            Check.True(row.Text("status") == GuestRequests.Approved && row["entry_id"] is null && row.Text("detail") == GuestRequests.DetailReview, row.Text("title") + ": " + row.Text("status") + " " + row.Text("detail"));
        // Only what the gate passed reached the main library; the others wait in the Imports review as unresolved rows.
        Check.Equal(couriers, rig.Library.Added.Single());
        var items = rig.Runs.Items(approved["import_id"]!.GetValue<string>())["items"]!.AsArray().Select(node => node!.AsObject()).ToArray();
        Check.Equal("added,unresolved,unresolved,unresolved", string.Join(',', items.Select(item => item["state"]!.GetValue<string>())));
        Check.True(rig.Log.Entries.Count(entry => entry.Kind == "import.match.automatic") == 1 && rig.Log.Entries.Single(entry => entry.Kind == "import.upload").Actor == DecisionActor.Automatic, string.Join(',', rig.Log.Kinds));
        Check.True(rig.Runs.ListRuns()["runs"]![0]!["filename"]!.GetValue<string>() == "guest-requests-auto-approved-Sam-4.tachibk", "the run names the guest");
        Check.Equal(1, rig.Notices.Count(notice => notice.Kind == NotificationKinds.RequestDone));

        // An admin's Match in the Imports review finishes such a request like any other.
        var atelier = rig.Count("SELECT id FROM entries WHERE preferred_title='Paper Lantern Atelier'");
        rig.Runs.ScheduleMatch(approved["import_id"]!.GetValue<string>(), items[2]["id"]!.GetValue<long>(), atelier, Admin);
        rig.Settle();
        Check.True(rig.Request(sent.Outcomes[2].RequestId!.Value) is { } matched && matched.Text("status") == GuestRequests.Completed && matched.Integer("entry_id") == atelier, "completed by the admin's match");

        // Kim is not auto-approved: the same kind of title waits in the request queue and nothing runs.
        var searches = rig.Sources.Searched.Count; var runs = rig.Count("SELECT COUNT(*) FROM import_runs");
        var kim = rig.Requests.Submit(Kim, [Wanted("Glass Harbor Chronicle", "Tomas Reed")]);
        rig.Settle();
        Check.True(kim.AutoApprove.Count == 0 && kim.Limit == 20 && rig.Sources.Searched.Count == searches && rig.Count("SELECT COUNT(*) FROM import_runs") == runs, "a guest who is not named waits for an admin");
        // Sam joining Kim's pending request takes it out of the queue as well.
        Check.Equal(kim.Outcomes[0].RequestId!.Value, rig.Requests.Submit(Sam, [Wanted("Glass Harbor Chronicle")]).AutoApprove.Single());
    }

    private static void RequestsLimit()
    {
        using var rig = new RequestRig();
        var requests = new GuestRequests(rig.Database, null, () => DateTimeOffset.FromUnixTimeSeconds(rig.Now)) { Options = () => rig.Options };
        List<JsonObject> Titles(string prefix, int count) => Enumerable.Range(1, count).Select(index => Wanted(prefix + " volume " + index.ToString(System.Globalization.CultureInfo.InvariantCulture))).ToList();

        // Default: 20 titles in 7 days. The 21st is refused, the 20 before it are taken.
        var first = requests.Submit(Sam, Titles("Alpha", 21));
        Check.True(first.Limit == 20 && first.LimitDays == 7 && first.Used == 20 && States(first).Take(20).All(state => state == "requested") && States(first)[20] == "over-limit", string.Join(',', States(first)));
        Check.Equal("over-limit", States(requests.Submit(Sam, [Wanted("One more")])).Single());
        Check.Equal(20L, rig.Count("SELECT COUNT(*) FROM guest_requests"));
        var allowance = requests.Allowance(Sam);
        Check.True(allowance["limit"]!.GetValue<int>() == 20 && allowance["used"]!.GetValue<long>() == 20 && allowance["remaining"]!.GetValue<long>() == 0 && !allowance["unlimited"]!.GetValue<bool>(), allowance.ToJsonString());
        // Joining somebody's request counts like a new one; asking again for an own title does not.
        Check.Equal("already", States(requests.Submit(Sam, [Wanted("Alpha volume 1")])).Single());
        // Another guest has a count of its own.
        Check.Equal("joined,requested", string.Join(',', States(requests.Submit(Kim, [Wanted("Alpha volume 1"), Wanted("Kim's own")]))));
        // The window moves: one second before the week is over still refused, after it the count starts again.
        rig.Now += 7 * 86400 - 1;
        Check.Equal("over-limit", States(requests.Submit(Sam, [Wanted("Later")])).Single());
        rig.Now += 2;
        Check.True(requests.Submit(Sam, [Wanted("Later")]) is { Used: 1 } later && States(later).Single() == "requested", "a title stops counting 7 days after it was requested");

        // Two submits of one guest at the same time cannot both pass the limit: it is counted in the write that stores.
        var lee = new GuestRequester("guest:invite-lee", "Lee", []);
        var parallel = Enumerable.Range(0, 4).Select(batch => Task.Run(() => requests.Submit(lee, Titles("Batch " + batch, 12)))).ToArray();
        Task.WaitAll(parallel);
        Check.Equal(20, parallel.Sum(task => States(task.Result).Count(state => state == "requested")));
        Check.Equal(20L, rig.Count("SELECT COALESCE(SUM(counted),0) FROM guest_request_requesters WHERE requester_key='guest:invite-lee'"));

        // Exempt: a user with limit 0, a portal group with its own limit, and an auto-approved guest (unless switched off).
        rig.Now += 30 * 86400;
        var ana = new GuestRequester("authelia:ana", "Ana", ["users", "Family"]);
        rig.Options = GuestRequestOptions.From(new Dictionary<string, string?> { ["GUEST_REQUEST_LIMIT"] = "2", ["GUEST_REQUEST_LIMITS"] = "guest:invite-kim=0, group:family=3", ["GUEST_REQUEST_AUTO_APPROVE"] = "guest:invite-lee" });
        Check.True(States(requests.Submit(Kim, Titles("Exempt", 30))).All(state => state == "requested"), "a user with limit 0 is not limited");
        Check.Equal("requested,requested,requested,over-limit", string.Join(',', States(requests.Submit(ana, Titles("Group", 4)))));
        Check.Equal("requested,requested,over-limit", string.Join(',', States(requests.Submit(Sam, Titles("General", 3)))));
        Check.True(requests.Submit(lee, Titles("Trusted", 25)) is { Limit: 0 } trusted && States(trusted).All(state => state == "requested"), "auto-approved guests are exempt");
        rig.Now += 30 * 86400;
        rig.Options = rig.Options with { AutoApproveUnlimited = false };
        Check.Equal("requested,requested,over-limit", string.Join(',', States(requests.Submit(lee, Titles("Counted", 3)))));
        // A guest's write is made under the account lock, so it never waits long for the database: busy is answered, nothing is stored.
        var quick = new GuestRequests(rig.Database, null) { Options = () => GuestRequestOptions.Default, WriteWait = TimeSpan.FromMilliseconds(150) };
        using (var holding = new ManualResetEventSlim())
        using (var release = new ManualResetEventSlim())
        {
            var writer = Task.Run(() => rig.Database.Write(DatabaseFile.Catalog, _ => { holding.Set(); release.Wait(TimeSpan.FromSeconds(20)); return 0; }));
            Check.True(holding.Wait(TimeSpan.FromSeconds(20)), "the long write holds the writer turn");
            var stored = rig.Count("SELECT COUNT(*) FROM guest_requests");
            Check.Throws<GuestRequestsBusyException>(() => quick.Submit(Kim, [Wanted("While the database is busy")]));
            release.Set(); writer.GetAwaiter().GetResult();
            Check.Equal(stored, rig.Count("SELECT COUNT(*) FROM guest_requests"));
        }
        // Switched off: nothing is taken.
        rig.Options = rig.Options with { Enabled = false };
        Check.Throws<GuestRequestsOffException>(() => requests.Submit(Kim, [Wanted("Off")]));
        Check.True(!requests.Allowance(Kim)["enabled"]!.GetValue<bool>());
    }

    private static void RequestsDeclined()
    {
        using var rig = new RequestRig();
        var id = rig.Requests.Submit(Sam, [Wanted("Ember Atlas", "Noor Halden")]).Outcomes.Single().RequestId!.Value;
        var declined = rig.Requests.Decline([id, 999], "owner", "Not  on any source\u0007 we use");
        Check.True(declined["declined"]!.GetValue<int>() == 1 && declined["not_open"]!.AsArray().Single()!.GetValue<long>() == 999, declined.ToJsonString());
        var notices = rig.Notices.Count; var used = rig.Requests.Allowance(Sam)["used"]!.GetValue<long>();

        // The same guest and title again (any spelling, also inside a backup): answered "declined", nothing queued, nobody told.
        foreach (var again in new[] { "Ember Atlas", "ember  atlas", "EMBER ATLAS" })
        {
            var result = rig.Requests.Submit(Sam, [Wanted(again)]);
            Check.True(States(result).Single() == "declined" && result.Outcomes[0].RequestId == id && result.Outcomes[0].Note == "Not  on any source we use" && result.AutoApprove.Count == 0, result.Outcomes[0].State);
        }
        Check.True(rig.Count("SELECT COUNT(*) FROM guest_requests") == 1 && rig.Count("SELECT COUNT(*) FROM guest_requests WHERE status='pending'") == 0, "no new request for a declined title");
        Check.True(rig.Notices.Count == notices && rig.Requests.Allowance(Sam)["used"]!.GetValue<long>() == used, "and no notification, no count");
        var mine = rig.Requests.Mine(Sam)["requests"]!.AsArray().Single()!.AsObject();
        Check.True(mine["status"]!.GetValue<string>() == "declined" && mine["note"]!.GetValue<string>() == "Not  on any source we use", mine.ToJsonString());
        // Even an auto-approved guest does not get a declined title back into the import.
        rig.Options = GuestRequestOptions.From(new Dictionary<string, string?> { ["GUEST_REQUEST_AUTO_APPROVE"] = Sam.Key });
        Check.True(rig.Requests.Submit(Sam, [Wanted("Ember Atlas")]) is { AutoApprove.Count: 0 } stays && States(stays).Single() == "declined");
        rig.Options = GuestRequestOptions.Default;

        // Another guest may ask: a new request. Sam stays declined and does not join it.
        var other = rig.Requests.Submit(Kim, [Wanted("Ember Atlas")]).Outcomes.Single();
        Check.True(other.State == "requested" && other.RequestId != id);
        Check.Equal("declined", States(rig.Requests.Submit(Sam, [Wanted("Ember Atlas")])).Single());
        Check.Equal("Kim", rig.Open().Single()["requesters"]!.AsArray().Single()!["name"]!.GetValue<string>());
        // Taking the decline back: refused while the title has an open request, possible after that one is decided.
        Check.Equal(0, rig.Requests.Reopen([id], "owner")["reopened"]!.GetValue<int>());
        rig.Requests.Decline([other.RequestId!.Value], "owner", "");
        Check.Equal(1, rig.Requests.Reopen([id], "owner")["reopened"]!.GetValue<int>());
        Check.True(rig.Request(id).Text("status") == GuestRequests.Pending && States(rig.Requests.Submit(Sam, [Wanted("Ember Atlas")])).Single() == "already", "pending again for its requester");
        // A finished request cannot be declined or reopened.
        Check.Throws<ArgumentException>(() => rig.Requests.Decline([], "owner", ""));
        Check.Throws<ArgumentException>(() => rig.Requests.List("nonsense"));
        Check.Equal(1, rig.Requests.List("declined")["requests"]!.AsArray().Count);
        Check.True(rig.Sources.Searched.Count == 0 && rig.Count("SELECT COUNT(*) FROM import_runs") == 0, "declining and reopening start nothing");
    }

    private static void RequestsFollowTheImport()
    {
        using var rig = new RequestRig();
        rig.Sources.TimesOut = true; // every source request of this import times out locally
        var sent = rig.Requests.Submit(Sam, BackupRows(), "backup");
        var ids = sent.Outcomes.Select(outcome => outcome.RequestId!.Value).ToArray();
        var importId = rig.Requests.Approve(ids, Admin, "owner")["import_id"]!.GetValue<string>();
        rig.Settle();
        // Hard rule 3: a source that did not answer says nothing about the title. The requests stay approved, never declined or done.
        Check.True(rig.Sources.Searched.Count > 0, "the import did ask the source");
        foreach (var id in ids)
            Check.True(rig.Request(id) is { } row && row.Text("status") == GuestRequests.Approved && row.Text("detail") == GuestRequests.DetailReview && row.Text("note").Length == 0, rig.Request(id).Text("status") + ": " + rig.Request(id).Text("detail"));
        Check.True(rig.Library.Added.Count == 0 && rig.Notices.All(notice => notice.Kind != NotificationKinds.RequestDone), "nothing was added and nobody was told it is done");
        Check.Equal("approved", rig.Requests.Mine(Sam)["requests"]![0]!["status"]!.GetValue<string>());

        // The admin skips one row in the Imports review: that request is declined, and stays declined for the guest.
        var items = rig.Runs.Items(importId)["items"]!.AsArray().Select(node => node!.AsObject()).ToArray();
        rig.Runs.Skip(importId, items[0]["id"]!.GetValue<long>(), Admin);
        rig.Settle();
        Check.True(rig.Request(ids[0]) is { } skipped && skipped.Text("status") == GuestRequests.Declined && skipped.Text("note") == GuestRequests.NoteSkipped, rig.Request(ids[0]).Text("status"));
        Check.Equal("declined", States(rig.Requests.Submit(Sam, [Wanted("Lantern Keeper of the Ninth Harbor")])).Single());

        // The run is cleared from the import history while the other request is unfinished: it says so and can be approved again.
        rig.Runs.ClearHistory(Admin);
        Check.Equal(1, rig.Requests.Sync(importId));
        Check.True(rig.Request(ids[1]) is { } cleared && cleared.Text("status") == GuestRequests.Approved && cleared.Text("detail") == GuestRequests.DetailCleared);
        rig.Sources.TimesOut = false;
        MatchingFixtures.Entry(rig.Database, "The Clockwork Orchard (Colored)", "Ansel Brightwater");
        var again = rig.Requests.Approve(ids, Admin, "owner");
        Check.True(again["approved"]!.GetValue<int>() == 1 && again["not_pending"]!.AsArray().Single()!.GetValue<long>() == ids[0], again.ToJsonString());
        rig.Settle();
        Check.True(rig.Request(ids[1]).Text("status") == GuestRequests.Completed && rig.Library.Added.Count == 1, rig.Request(ids[1]).Text("status") + ": " + rig.Request(ids[1]).Text("detail"));

        // A decline of an approved request leaves the import as it is (it never changes an import decision).
        var third = rig.Requests.Submit(Kim, [Wanted("Glass Harbor Chronicle")]).Outcomes.Single().RequestId!.Value;
        var run = rig.Requests.Approve([third], Admin, "owner")["import_id"]!.GetValue<string>();
        rig.Settle();
        var before = rig.Runs.Items(run)["items"]![0]!["state"]!.GetValue<string>();
        rig.Requests.Decline([third], "owner", "no");
        rig.Settle();
        Check.True(rig.Request(third).Text("status") == GuestRequests.Declined && rig.Runs.Items(run)["items"]![0]!["state"]!.GetValue<string>() == before, "the import row is untouched");
    }

    private static void RequestsOptionsAndFile()
    {
        static GuestRequestOptions Read(params (string, string)[] values) => GuestRequestOptions.From(values.ToDictionary(pair => pair.Item1, pair => (string?)pair.Item2));
        var defaults = Read();
        Check.True(defaults is { Enabled: true, Limit: 20, LimitDays: 7, AutoApproveUnlimited: true } && defaults.Limits.Count == 0 && defaults.AutoApprove.Count == 0, "the defaults");
        Check.Equal(6, GuestRequestOptions.Keys.Count);
        foreach (var key in GuestRequestOptions.Keys) Check.True(AutoSourcarrSettings.Definitions.Any(definition => definition.Key == key) && SettingsSchema.ByKey.ContainsKey(key) && !SettingsSchema.OwnerOnly.Contains(key), key + " is a setting with an environment variable");
        // Values that cannot be read give nobody more than the defaults.
        var broken = Read(("GUEST_REQUEST_LIMIT", "-5"), ("GUEST_REQUEST_LIMIT_DAYS", "0"), ("GUEST_REQUEST_LIMITS", "guest:a, guest:b=many, =4, group:=3, lee=7, guest:=9, guest:lee=7"), ("GUEST_REQUESTS", "maybe"), ("GUEST_REQUEST_AUTO_APPROVE", "lee, group:, authelia:"));
        Check.True(broken is { Limit: 20, LimitDays: 7, Enabled: true } && broken.Limits.Count == 1 && broken.Limits["guest:lee"] == 7 && broken.AutoApprove.Count == 0, "unreadable entries and plain names are ignored");

        var options = Read(("GUEST_REQUEST_LIMITS", "Guest:XYZ=50, group:Family=10, group:vip=0, account:7=5, Pat=900"), ("GUEST_REQUEST_AUTO_APPROVE", " GUEST:xyz , group:trusted, authelia:ana, guest:abc, Pat, Sam's Tablet"));
        var tablet = new GuestRequester("guest:xyz", "Sam's Tablet", []);
        Check.True(options.AutoApproved(tablet) && options.LimitFor(tablet) == 0, "named by the identity, without case");
        // A name grants nothing, whoever carries it: the invite labelled like a portal user is not that user (and the other way round).
        Check.True(!options.AutoApproved(new GuestRequester("guest:other", "Sam's Tablet", [])) && !options.AutoApproved(new GuestRequester("guest:p", "Pat", [])) && !options.AutoApproved(new GuestRequester("authelia:pat", "Pat", []))
            && options.LimitFor(new GuestRequester("guest:p", "Pat", [])) == 20 && !options.AutoApproved(new GuestRequester("guest:ana", "Ana", [])) && !options.AutoApproved(new GuestRequester("account:ana", "ana", [])), "a colliding name grants nothing");
        Check.True(options.LimitFor(new GuestRequester("authelia:pat", "Pat", ["FAMILY"])) == 10 && options.LimitFor(new GuestRequester("authelia:pat", "Pat", ["family", "VIP"])) == 0, "a group; the most generous of several");
        Check.True(options.LimitFor(new GuestRequester("authelia:pat", "Pat", [])) == 20 && !options.AutoApproved(new GuestRequester("authelia:pat", "Pat", ["family"])), "everyone else: the general limit, no auto-approval");
        Check.True(options.AutoApproved(new GuestRequester("authelia:ana", "Ana Maria", [])) && options.AutoApproved(new GuestRequester("guest:abc", "Someone", [])) && options.AutoApproved(new GuestRequester("authelia:x", "X", ["Trusted"])), "by identity and by group");
        // A shown name that reads like a group or like somebody's identity gives nothing.
        Check.True(!options.AutoApproved(new GuestRequester("guest:1", "group:trusted", [])) && !options.AutoApproved(new GuestRequester("guest:2", "authelia:ana", [])) && !options.AutoApproved(new GuestRequester("guest:3", "guest:abc", [])), "names cannot pose as a group or an identity");
        Check.True(options.LimitFor(new GuestRequester("account:7", "Jo", [])) == 5 && options.LimitFor(new GuestRequester("guest:4", "account:7", [])) == 20, "the same for limits");
        var counted = options with { AutoApproveUnlimited = false };
        Check.Equal(50, counted.LimitFor(tablet));
        // What the settings page refuses.
        Check.True(GuestRequestOptions.NumberProblem("GUEST_REQUEST_LIMIT", -1) is not null && GuestRequestOptions.NumberProblem("GUEST_REQUEST_LIMIT", 0) is null && GuestRequestOptions.NumberProblem("GUEST_REQUEST_LIMIT_DAYS", 0) is not null
            && GuestRequestOptions.NumberProblem("GUEST_REQUEST_LIMIT_DAYS", 366) is not null && GuestRequestOptions.NumberProblem("OTHER", -1) is null);
        Check.True(GuestRequestOptions.TextProblem("GUEST_REQUEST_LIMITS", "guest:sam=5, kim") is { } problem && problem.Contains("kim", StringComparison.Ordinal) && GuestRequestOptions.TextProblem("GUEST_REQUEST_LIMITS", "authelia:sam=5,group:family=0") is null
            && GuestRequestOptions.TextProblem("GUEST_REQUEST_LIMITS", "sam=5") is not null && GuestRequestOptions.TextProblem("GUEST_REQUEST_AUTO_APPROVE", "sam") is { } plain && plain.Contains("plain name", StringComparison.Ordinal)
            && GuestRequestOptions.TextProblem("GUEST_REQUEST_AUTO_APPROVE", "guest:sam, group:") is not null && GuestRequestOptions.TextProblem("GUEST_REQUEST_AUTO_APPROVE", "guest:a, account:b, authelia:c, group:d") is null && GuestRequestOptions.TextProblem("GUEST_REQUEST_AUTO_APPROVE", "") is null && GuestRequestOptions.TextProblem("OTHER", "x") is null);

        // The file an approval hands to the import reads back, through the import's own reader, as the same rows in order.
        var rows = BackupRows().Where(row => row["favorite"]!.GetValue<bool>()).Select(row => GuestRequests.Clean(row)!).Append(GuestRequests.Clean(Wanted("Typed Title Ünïcode", "An Author"))!).ToList();
        var back = MihonBackupReader.Read(GuestRequestBackup.Write(rows));
        Check.True(back.Compression == "gzip" && back.Manga.Count == 3 && back.FavoriteCount == 3, "three library entries");
        for (var index = 0; index < rows.Count; index++)
        {
            var manga = back.Manga[index].ToJson();
            foreach (var key in new[] { "title", "author", "description", "status" })
                Check.True((rows[index][key]?.ToJsonString() ?? "\"\"") == (manga[key]?.ToJsonString() is { } text && text != "null" ? text : "\"\""), index + " " + key + ": " + rows[index][key]?.ToJsonString() + " / " + manga[key]?.ToJsonString());
            Check.Equal(rows[index]["genre"]!.ToJsonString(), manga["genre"]!.ToJsonString());
            Check.True(manga["thumbnailUrl"] is null, "no cover address");
        }
        Check.True(back.Manga.All(manga => manga.Source == 0 && manga.Url.Length == 0 && manga.SourceName.Length == 0), "no source and no address in the file an approval imports");
    }

    private static void RequestsBackupAndReset()
    {
        using var rig = new RequestRig();
        var id = rig.Requests.Submit(Sam, [Wanted("Ember Atlas")]).Outcomes.Single().RequestId!.Value;
        rig.Requests.Decline([id], "owner", "no");
        rig.Requests.Submit(Kim, [Wanted("Salt Road Couriers")]);
        // The backup's catalogue file is a whole copy of catalog.sqlite (BackupDatabases.Snapshot): the requests are in it.
        var copy = Path.Combine(rig.DataDirectory, "copy.sqlite");
        AutoSourcarr.Core.Backup.BackupDatabases.Snapshot(rig.Database.Paths.Catalog, copy);
        AutoSourcarr.Core.Backup.BackupDatabases.ScrubSecrets(copy);
        using (var connection = new Microsoft.Data.Sqlite.SqliteConnection(new Microsoft.Data.Sqlite.SqliteConnectionStringBuilder { DataSource = copy, Pooling = false }.ToString()))
        {
            connection.Open();
            using var command = connection.CreateCommand();
            command.CommandText = "SELECT (SELECT COUNT(*) FROM guest_requests)*10+(SELECT COUNT(*) FROM guest_request_requesters WHERE requester_name IN ('Sam','Kim'))";
            Check.Equal(22L, Convert.ToInt64(command.ExecuteScalar(), System.Globalization.CultureInfo.InvariantCulture));
        }
        // Owner decision Q6: requests are kept over a reset. They are keyed by title, not by entry, so nothing in them goes stale.
        foreach (var table in new[] { "guest_requests", "guest_request_requesters" })
            Check.True(!AutoSourcarr.Core.Catalogue.Maintenance.CatalogueMaintenance.ResetCatalogTables.Contains(table) && !AutoSourcarr.Core.Catalogue.Maintenance.CatalogueMaintenance.FullResetCatalogTables.Contains(table), table + " is not cleared by a reset");
        // A completed request whose entry is gone (a reset) no longer answers "available": the title can be asked for again.
        var entry = MatchingFixtures.Entry(rig.Database, "Glass Harbor Chronicle");
        var done = rig.Requests.Submit(Sam, [Wanted("Glass Harbor Chronicle")]).Outcomes.Single().RequestId!.Value;
        rig.Database.Write(DatabaseFile.Catalog, c => c.Execute("UPDATE guest_requests SET status='completed',entry_id=$entry,completed_at=1 WHERE id=$id", ("$entry", entry), ("$id", done)));
        Check.Equal("available", States(rig.Requests.Submit(Kim, [Wanted("Glass Harbor Chronicle")])).Single());
        rig.Database.Write(DatabaseFile.Catalog, c => c.Execute("DELETE FROM entries"));
        Check.True(rig.Requests.Mine(Sam)["requests"]!.AsArray().Select(row => row!.AsObject()).Single(row => row["id"]!.GetValue<long>() == done)["entry_id"] is null, "no link to an entry that is gone");
        Check.Equal("requested", States(rig.Requests.Submit(Kim, [Wanted("Glass Harbor Chronicle")])).Single());
    }

    private static void RequestsPayloadOwner()
    {
        using var rig = new RequestRig();
        rig.Options = GuestRequestOptions.From(new Dictionary<string, string?> { ["GUEST_REQUEST_AUTO_APPROVE"] = Sam.Key });
        var atlas = MatchingFixtures.Entry(rig.Database, "Ember Atlas", "Noor Halden");
        // Kim (not auto-approved) asks first. Her row claims a creator of her own choosing.
        var kim = rig.Requests.Submit(Kim, [new JsonObject { ["title"] = "Ember Atlas", ["author"] = "Somebody Else", ["description"] = "Kim's words" }]);
        var id = kim.Outcomes.Single().RequestId!.Value;
        Check.True(kim.AutoApprove.Count == 0 && rig.Request(id).Text("payload_by") == Kim.Key, "the row is Kim's");
        // No automatic approval takes Kim's row: not in Kim's name, not in Sam's, not through the old call.
        Check.Equal(0, rig.Requests.ApproveAutomatic([id], Kim)["approved"]!.GetValue<int>());
        Check.Equal(0, rig.Requests.ApproveAutomatic([id], Sam)["approved"]!.GetValue<int>());
        Check.Throws<ArgumentException>(() => rig.Requests.Approve([id], DecisionActor.Automatic, "Sam", automatic: true));
        // Nor does a guest who only says it is somebody (the settings in force decide), or a row from before the column existed.
        Check.Equal(0, rig.Requests.ApproveAutomatic([id], new GuestRequester("guest:other", "Sam", []))["approved"]!.GetValue<int>());
        rig.Settle();
        Check.True(rig.Request(id).Text("status") == GuestRequests.Pending && rig.Count("SELECT COUNT(*) FROM import_runs") == 0 && rig.Library.Adds == 0, "Kim's request still waits for an admin; nothing ran");

        // Sam (auto-approved) joins with a row of his own: it replaces Kim's in the same write, and that is what is imported.
        var sam = rig.Requests.Submit(Sam, [new JsonObject { ["title"] = "EMBER ATLAS", ["author"] = "Noor Halden" }]);
        Check.True(States(sam).Single() == "joined" && sam.AutoApprove.Single() == id, "joined and to be approved");
        var row = rig.Request(id);
        Check.True(row.Text("payload_by") == Sam.Key && row.Text("title") == "EMBER ATLAS" && !row.Text("raw_json").Contains("Somebody Else", StringComparison.Ordinal) && !row.Text("raw_json").Contains("Kim's words", StringComparison.Ordinal), row.Text("raw_json"));
        Check.Equal(1, rig.Requests.ApproveAutomatic(sam.AutoApprove, Sam)["approved"]!.GetValue<int>());
        rig.Settle();
        Check.True(rig.Request(id) is { } done && done.Text("status") == GuestRequests.Completed && done.Integer("entry_id") == atlas && done.Flag("auto_approved"), rig.Request(id).Text("status") + " " + rig.Request(id).Text("detail"));
        Check.Equal("Kim,Sam", string.Join(',', rig.Requests.List("completed")["requests"]![0]!["requesters"]!.AsArray().Select(node => node!["name"]!.GetValue<string>())));

        // A stored row without a supplier (made before the column) is never approved automatically; an admin approves it as always.
        var old = rig.Requests.Submit(Sam, [Wanted("Salt Road Couriers")]).Outcomes.Single().RequestId!.Value;
        rig.Database.Write(DatabaseFile.Catalog, c => c.Execute("UPDATE guest_requests SET payload_by='' WHERE id=$id", ("$id", old)));
        Check.Equal(0, rig.Requests.ApproveAutomatic([old], Sam)["approved"]!.GetValue<int>());
        // Sam taken off the list between his send and the approval: nothing is approved.
        var late = rig.Requests.Submit(Sam, [Wanted("Glass Harbor Chronicle")]);
        rig.Options = GuestRequestOptions.Default;
        Check.Equal(0, rig.Requests.ApproveAutomatic(late.AutoApprove, Sam)["approved"]!.GetValue<int>());
        Check.Equal(1, rig.Requests.Approve([old], Admin, "owner")["approved"]!.GetValue<int>());
        // The admin list shows whose row a request holds and everything the approval hands to the import.
        var listed = rig.Requests.List()["requests"]!.AsArray().Select(node => node!.AsObject()).Single(item => item["id"]!.GetValue<long>() == late.Outcomes[0].RequestId);
        Check.True(listed["supplied_by"]!.GetValue<string>() == Sam.Key && GuestRequestBackup.RowKeys.All(key => key is "title" or "status" ? true : listed.ContainsKey(key)) && listed.ContainsKey("publication_status") && !listed.ContainsKey("source_name"), listed.ToJsonString());
    }

    private static void RequestsNoSourceAddress()
    {
        using var rig = new RequestRig();
        // An entry with a record on the Harborlight source at a known address.
        var victim = MatchingFixtures.Entry(rig.Database, "The Quiet Archivist", "Lena Voss");
        rig.Database.Write(DatabaseFile.Catalog, c => c.Execute("""
            INSERT INTO source_matches(entry_id,source_id,source_manga_id,source_manga_url,source_title,author,match_type,last_checked)
            VALUES($entry,$source,777,'/series/quiet-archivist','The Quiet Archivist','Lena Voss','auto','2026-01-01')
            """, ("$entry", victim), ("$source", RequestHarbor)));
        // The import's exact-address shortcut is real: an ADMIN's own backup row with that address resolves the entry whatever its title says.
        var admins = rig.Runs.AcceptUpload(Shortcut(), "admin.tachibk", null, Admin)["import_id"]!.GetValue<string>();
        rig.Settle();
        Check.True(rig.Runs.Items(admins)["items"]![0]!["entry_id"]!.GetValue<long>() == victim, "the shortcut the guest rows must not reach");
        rig.Library.Added.Clear();

        // A guest's backup row with the same source and address under another title: neither is kept, so nothing is picked.
        var forged = new JsonObject { ["title"] = "Something Else Entirely", ["source"] = long.Parse(RequestHarbor, System.Globalization.CultureInfo.InvariantCulture), ["sourceName"] = "Harborlight (EN)", ["url"] = "/series/quiet-archivist", ["favorite"] = true };
        rig.Options = GuestRequestOptions.From(new Dictionary<string, string?> { ["GUEST_REQUEST_AUTO_APPROVE"] = Sam.Key });
        var sent = rig.Requests.Submit(Sam, [forged], "backup");
        var id = sent.Outcomes.Single().RequestId!.Value;
        Check.True(!rig.Request(id).Text("raw_json").Contains("quiet-archivist", StringComparison.Ordinal) && !rig.Request(id).Text("raw_json").Contains("9101", StringComparison.Ordinal), rig.Request(id).Text("raw_json"));
        var run = rig.Requests.ApproveAutomatic(sent.AutoApprove, Sam)["import_id"]!.GetValue<string>();
        rig.Settle();
        var item = rig.Runs.Items(run)["items"]![0]!.AsObject();
        Check.True(item["state"]!.GetValue<string>() == "unresolved" && item["entry_id"] is null && item["source_url"]!.GetValue<string>().Length == 0, item["state"] + " " + item["reason"]);
        Check.True(rig.Library.Added.Count == 0 && rig.Request(id).Text("status") == GuestRequests.Approved && rig.Request(id)["entry_id"] is null, "the entry was not picked by the address; the request waits for an admin");
        // Even a row stored by an earlier build with the address in it is cleaned on the way to the import.
        var legacy = rig.Requests.Submit(Kim, [Wanted("Another Name")]).Outcomes.Single().RequestId!.Value;
        rig.Database.Write(DatabaseFile.Catalog, c => c.Execute("UPDATE guest_requests SET raw_json=$raw WHERE id=$id", ("$raw", forged.ToJsonString()), ("$id", legacy)));
        var second = rig.Requests.Approve([legacy], Admin, "owner")["import_id"]!.GetValue<string>();
        rig.Settle();
        Check.True(rig.Runs.Items(second)["items"]![0]!["entry_id"] is null && rig.Library.Added.Count == 0, "cleaned again at approval");

        static byte[] Shortcut()
        {
            // field 1 manga { 1 source, 2 url, 3 title }, as Mihon writes it.
            using var manga = new MemoryStream();
            manga.Write([0x08, 0x8d, 0x47]); // source 9101
            var url = Encoding.UTF8.GetBytes("/series/quiet-archivist"); manga.Write([0x12, (byte)url.Length]); manga.Write(url);
            var title = Encoding.UTF8.GetBytes("Something Else Entirely"); manga.Write([0x1a, (byte)title.Length]); manga.Write(title);
            using var body = new MemoryStream();
            body.Write([0x0a, (byte)manga.Length]); manga.WriteTo(body);
            return body.ToArray();
        }
    }

    private static void RequestsBackupReduced()
    {
        var sample = File.ReadAllBytes(Path.Combine(AppContext.BaseDirectory, "Fixtures", "backups", "mihon-0.21.tachibk"));
        var whole = MihonBackupReader.Read(sample);
        var reduced = MihonBackupReader.Read(GuestRequestBackup.Reduce(sample, 5000));
        // The same titles, people and library flags; no chapters, tracking, source or address reach the decoder.
        Check.Equal(string.Join('|', whole.Manga.Select(manga => manga.Title + "/" + manga.Author + "/" + manga.Favorite + "/" + string.Join(',', manga.Genre))),
            string.Join('|', reduced.Manga.Select(manga => manga.Title + "/" + manga.Author + "/" + manga.Favorite + "/" + string.Join(',', manga.Genre))));
        Check.True(whole.Manga[0].Chapters == 2 && whole.Manga[0].Source != 0 && whole.Manga[0].Url.Length > 0, "the sample carries chapters, a source and an address");
        Check.True(reduced.Manga.All(manga => manga.Chapters == 0 && manga.Tracking == 0 && manga.Source == 0 && manga.Url.Length == 0 && manga.ThumbnailUrl is null && manga.SourceName.Length == 0) && reduced.Sources.Count == 0, "all skipped");
        foreach (var file in Directory.GetFiles(Path.Combine(AppContext.BaseDirectory, "Fixtures", "backups")).Where(path => path.EndsWith(".tachibk", StringComparison.Ordinal) || path.EndsWith(".gz", StringComparison.Ordinal)))
            Check.Equal(MihonBackupReader.Read(File.ReadAllBytes(file)).Manga.Count, MihonBackupReader.Read(GuestRequestBackup.Reduce(File.ReadAllBytes(file), 5000)).Manga.Count);

        // Too many titles: refused while scanning, at the first title over the count.
        var six = GuestRequestBackup.Write(Enumerable.Range(1, 6).Select(index => Wanted("Title " + index)).ToList());
        Check.True(Check.Throws<BackupDecodeException>(() => GuestRequestBackup.Reduce(six, 5)).Message.Contains("more than 5 titles", StringComparison.Ordinal));
        Check.Equal(6, MihonBackupReader.Read(GuestRequestBackup.Reduce(six, 6)).Manga.Count);
        // A small upload that unpacks to more than the guest limit: refused while unpacking (the admin reader would take it).
        var bomb = GuestRequestBackup.Write([new JsonObject { ["title"] = "Big", ["description"] = new string('a', GuestRequestBackup.GuestDecodedBytes + 10) }]);
        Check.True(bomb.Length < 1024 * 1024, "the upload itself is small: " + bomb.Length);
        Check.True(Check.Throws<BackupDecodeException>(() => GuestRequestBackup.Reduce(bomb, 5000)).Message.Contains("too large", StringComparison.Ordinal));
        // Since the backup is read by the matching core library in windows (blood/README.md, "File parsing"), the admin
        // reader takes the same amount only when no single title is larger than a window of 8 MiB: 0.6.2 read this one.
        Check.True(Check.Throws<BackupDecodeException>(() => MihonBackupReader.Read(bomb)).Message.Contains("larger than 8 MiB", StringComparison.Ordinal));
        var spread = GuestRequestBackup.Write(Enumerable.Range(1, 5).Select(index => new JsonObject { ["title"] = "Big " + index, ["description"] = new string('a', GuestRequestBackup.GuestDecodedBytes / 5 + 10) }).ToList());
        Check.True(Check.Throws<BackupDecodeException>(() => GuestRequestBackup.Reduce(spread, 5000)).Message.Contains("too large", StringComparison.Ordinal));
        Check.Equal(5, MihonBackupReader.Read(spread).Manga.Count);
        // One oversized text inside the limit is left out, the title stays.
        var wide = MihonBackupReader.Read(GuestRequestBackup.Reduce(GuestRequestBackup.Write([new JsonObject { ["title"] = "Wide", ["description"] = new string('b', GuestRequestBackup.GuestTextBytes + 1) }]), 10));
        Check.True(wide.Manga.Single() is { Title: "Wide", Description: null }, "a text over 64 KiB is skipped");
        // What is not a backup is refused in plain words.
        Check.Throws<BackupDecodeException>(() => GuestRequestBackup.Reduce([], 10));
        Check.Throws<BackupDecodeException>(() => GuestRequestBackup.Reduce(Encoding.UTF8.GetBytes(" {\"backupManga\":[]}"), 10));
        Check.Throws<BackupDecodeException>(() => GuestRequestBackup.Reduce([0x1f, 0x8b, 0x08, 0x00, 0x01, 0x02], 10));
        Check.Throws<BackupDecodeException>(() => GuestRequestBackup.Reduce([0x0a, 0x7f, 0x01], 10));
        Check.Throws<BackupDecodeException>(() => GuestRequestBackup.Reduce([0x12, 0x02, 0x0a, 0x00], 10));
    }

    private static void RequestsOwnItems()
    {
        using var rig = new RequestRig();
        IGuestOwnItems source = rig.Requests;
        Check.Equal("requests", source.Name);
        // Sam asks for seven titles at different times; Kim joins one and has one of her own.
        var ids = new List<long>();
        for (var index = 1; index <= 7; index++) { rig.Now += 10; ids.Add(rig.Requests.Submit(Sam, [Wanted("Title " + index)]).Outcomes.Single().RequestId!.Value); }
        rig.Requests.Submit(Kim, [Wanted("Title 3"), Wanted("Kim's Own")]);
        var entry = MatchingFixtures.Entry(rig.Database, "Title 1");
        rig.Requests.Decline([ids[1]], "owner", "not this one");
        rig.Database.Write(DatabaseFile.Catalog, c => c.Execute("UPDATE guest_requests SET status='completed',entry_id=$entry,completed_at=$now WHERE id=$id", ("$entry", entry), ("$now", rig.Now), ("$id", ids[0])));
        rig.Database.Write(DatabaseFile.Catalog, c => c.Execute("UPDATE guest_requests SET status='approved',detail=$detail WHERE id=$id", ("$detail", GuestRequests.DetailReview), ("$id", ids[2])));

        // Open: pending and approved, newest first, paged with the cursor.
        var first = source.Mine(Sam.Key, archived: false, 2, "");
        Check.True(Items(first).Count == 2 && first["has_more"]!.GetValue<bool>() && Items(first)[0]!["title"]!.GetValue<string>() == "Title 7", first.ToJsonString());
        var titles = new List<string>(); var cursor = ""; var pages = 0;
        do
        {
            var page = source.Mine(Sam.Key, false, 2, cursor);
            titles.AddRange(Items(page).Select(item => item!["title"]!.GetValue<string>()));
            cursor = page["next_cursor"]?.GetValue<string>() ?? ""; pages++;
        } while (cursor.Length > 0);
        Check.True(pages == 3 && string.Join(',', titles) == "Title 7,Title 6,Title 5,Title 4,Title 3", string.Join(',', titles));
        var approved = Items(source.Mine(Sam.Key, false, 50, "")).Single(item => item!["id"]!.GetValue<long>() == ids[2])!.AsObject();
        Check.Equal("entry_id,finished,id,progress,reply,sent,status,title,type", string.Join(',', approved.Select(pair => pair.Key).Order(StringComparer.Ordinal)));
        Check.True(approved["type"]!.GetValue<string>() == "request" && approved["status"]!.GetValue<string>() == "approved" && approved["progress"]!.GetValue<string>() == GuestRequests.DetailReview && approved["finished"] is null, approved.ToJsonString());
        // Archived: completed and declined, with the entry and the admin's reply.
        var archive = Items(source.Mine(Sam.Key, archived: true, 50, "")).Select(item => item!.AsObject()).ToArray();
        Check.Equal("declined,completed", string.Join(',', archive.Select(item => item["status"]!.GetValue<string>())));
        Check.True(archive[0]["reply"]!.GetValue<string>() == "not this one" && archive[0]["entry_id"] is null && archive[1]["entry_id"]!.GetValue<long>() == entry && archive[1]["finished"]!.GetValue<long>() == rig.Now, archive[1].ToJsonString());
        // Only the own: Kim sees her two, nothing of Sam, and no name or count of anybody; a stranger sees nothing.
        var kim = source.Mine(Kim.Key, false, 50, "");
        Check.Equal("Kim's Own,Title 3", string.Join(',', Items(kim).Select(item => item!["title"]!.GetValue<string>()).Order(StringComparer.Ordinal)));
        var everything = kim.ToJsonString() + source.Mine(Sam.Key, false, 50, "").ToJsonString() + source.Mine(Sam.Key, true, 50, "").ToJsonString();
        Check.True(!everything.Contains("Sam", StringComparison.Ordinal) && !everything.Contains("Kim\"", StringComparison.Ordinal) && !everything.Contains("owner", StringComparison.Ordinal) && !everything.Contains("requesters", StringComparison.Ordinal) && !everything.Contains("guest:", StringComparison.Ordinal), "no name, no identity, no count, no admin");
        Check.Equal(0, Items(source.Mine("guest:nobody", false, 50, "")).Count);
        Check.Equal(0, Items(source.Mine(Kim.Key, true, 50, "")).Count);
        // Bounds and bad cursors.
        Check.Equal(5, Items(source.Mine(Sam.Key, false, 5000, "")).Count);
        foreach (var bad in new[] { "abc", "5", "0-1", "5-0", "-1-2", new string('9', 50) }) Check.Throws<ArgumentException>(() => source.Mine(Sam.Key, false, 2, bad));
        // The detailed view is unchanged (it is the one that says how many others asked).
        Check.Equal(1L, rig.Requests.Mine(Sam)["requests"]!.AsArray().Single(item => item!["id"]!.GetValue<long>() == ids[2])!["other_requesters"]!.GetValue<long>());
    }

    private static void RequestsPruned()
    {
        using var rig = new RequestRig();
        var requests = new GuestRequests(rig.Database, null, () => DateTimeOffset.FromUnixTimeSeconds(rig.Now)) { Options = () => rig.Options };
        Check.True(GuestRequests.ArchiveItems == 2000 && GuestRequests.ArchiveDays == 180, "the bounds of the report archive");
        long Rows() => rig.Count("SELECT COUNT(*) FROM guest_requests");
        var declined = requests.Submit(Sam, [Wanted("Declined Long Ago")]).Outcomes.Single().RequestId!.Value;
        var open = requests.Submit(Sam, [Wanted("Still Waiting")]).Outcomes.Single().RequestId!.Value;
        requests.Decline([declined], "owner", "no");
        // Inside the limit window (7 days) a finished request counts toward the limit and stays, whatever its age rule says.
        rig.Now += 6 * 86400;
        Check.True(requests.Prune() == 0 && Rows() == 2, "nothing to remove yet");
        // 179 days after it was declined: still there, and still declined for Sam.
        rig.Now += 173 * 86400;
        Check.True(requests.Prune() == 0 && States(requests.Submit(Sam, [Wanted("Declined Long Ago")])).Single() == "declined", "kept for 180 days");
        // Past 180 days: the declined request and its requester row are removed; the open one stays, however old.
        rig.Now += 2 * 86400;
        Check.Equal(1, requests.Prune());
        Check.True(Rows() == 1 && rig.Request(open).Text("status") == GuestRequests.Pending && rig.Count("SELECT COUNT(*) FROM guest_request_requesters") == 1, "open requests are never removed");
        rig.Now += 400 * 86400;
        Check.True(requests.Prune() == 0 && Rows() == 1, "an open request of over a year ago is still there");
        // What "archived away" means: the title can be asked for again, by the same guest; an admin decides again.
        Check.Equal("requested", States(requests.Submit(Sam, [Wanted("Declined Long Ago")])).Single());

        // The count bound: more than 2,000 finished requests. The oldest finished ones go, but never one that still counts toward a limit.
        rig.Database.Write(DatabaseFile.Catalog, c =>
        {
            for (var index = 1; index <= GuestRequests.ArchiveItems + 50; index++)
            {
                c.Execute("INSERT INTO guest_requests(title_key,title,status,origin,raw_json,payload_by,created_at,updated_at,decided_at) VALUES($key,$key,'declined','title','{}','guest:bulk',$at,$at,$at)",
                    ("$key", "bulk " + index), ("$at", rig.Now - 30 * 86400 + index));
                c.Execute("INSERT INTO guest_request_requesters(request_id,requester_key,requester_name,requested_at,counted) VALUES(last_insert_rowid(),'guest:bulk','Bulk',$at,1)", ("$at", rig.Now - 30 * 86400 + index));
            }
            return 0;
        });
        var recent = requests.Submit(Kim, [Wanted("Recently Declined")]).Outcomes.Single().RequestId!.Value;
        // Made the oldest finished one on purpose: its requester row is inside the limit window, so it must stay.
        rig.Database.Write(DatabaseFile.Catalog, c => c.Execute("UPDATE guest_requests SET status='declined',decided_at=$at WHERE id=$id", ("$at", rig.Now - 100 * 86400), ("$id", recent)));
        var before = requests.Allowance(Kim)["used"]!.GetValue<long>();
        Check.Equal(50, requests.Prune());
        Check.Equal(GuestRequests.ArchiveItems, (int)rig.Count("SELECT COUNT(*) FROM guest_requests WHERE status='declined' AND title_key LIKE 'bulk %'"));
        Check.Equal(0L, rig.Count("SELECT COUNT(*) FROM guest_requests WHERE title_key IN ('bulk 1','bulk 50')"));
        Check.Equal(0L, rig.Count("SELECT COUNT(*) FROM guest_request_requesters WHERE request_id NOT IN (SELECT id FROM guest_requests)"));
        Check.True(rig.Request(recent).Text("status") == GuestRequests.Declined && requests.Allowance(Kim)["used"]!.GetValue<long>() == before && States(requests.Submit(Kim, [Wanted("Recently Declined")])).Single() == "declined",
            "a finished request that counts toward a limit is kept, so pruning never gives back requests");
        // Finishing a request prunes by itself (Decline here; the import's completion does the same), and the admin list has the archive.
        rig.Now += 8 * 86400;
        requests.Decline([open], "owner", "");
        Check.True(rig.Count("SELECT COUNT(*) FROM guest_requests WHERE status IN ('completed','declined')") == GuestRequests.ArchiveItems, "bounded after a decline: " + rig.Count("SELECT COUNT(*) FROM guest_requests WHERE status IN ('completed','declined')"));
        var archive = requests.List("archived", 3);
        Check.True(archive["status"]!.GetValue<string>() == "archived" && archive["has_more"]!.GetValue<bool>() && archive["archive"]!["items"]!.GetValue<int>() == 2000 && archive["archive"]!["days"]!.GetValue<int>() == 180
            && archive["requests"]!.AsArray().All(item => item!["status"]!.GetValue<string>() is "declined" or "completed"), archive["archive"]!.ToJsonString());
    }

    // ---- routes ---------------------------------------------------------------------------------------------------------

    private static async Task<JsonObject> Sent(HttpResponseMessage response, HttpStatusCode expected = HttpStatusCode.Created)
    {
        var text = await response.Content.ReadAsStringAsync();
        Check.True(response.StatusCode == expected, (int)response.StatusCode + " " + text);
        return JsonNode.Parse(text)!.AsObject();
    }

    private static async Task RequestRoutes()
    {
        using var temp = new Sandbox();
        await using var app = await Start(temp.Path, Settings(temp.Path) with { GuestAccess = "invite" });
        var accounts = app.Runtime.Access!.Accounts;
        accounts.CreateOwner("owner", "owner-password");
        accounts.CreateUser("visitor", "visitor-password", Role.Guest);
        var (_, scriptViewer) = accounts.CreateKey("Viewer", "script", Role.Guest);
        var (_, readerKey) = accounts.CreateKey("Phone", "reader", Role.Reader);
        var (samToken, samInvite, _) = await Join(app, "Sam");
        var (kimToken, _, _) = await Join(app, "Kim");
        using var sam = app.Client(Site(GuestCookie(samToken)));
        using var kim = app.Client(Site(GuestCookie(kimToken)));
        using var admin = app.Client(Site(("X-Admin-Token", "configured-admin-token")));
        var runs = app.Runtime.ApiV1!.Imports!.Runs;

        // A guest sends typed titles: stored as requests, answered per title.
        var first = await Sent(await sam.PostAsync("/api/v1/guest/requests", Json(new() { ["titles"] = new JsonArray("Salt Road Couriers", new JsonObject { ["title"] = "Ember Atlas", ["author"] = "Noor Halden", ["thumbnailUrl"] = "http://10.0.0.1/x", ["url"] = "/x", ["source"] = 5 }, "Glass Harbor Chronicle") })));
        Check.True(first["counts"]!["requested"]!.GetValue<int>() == 3 && first["auto_approved"]!.GetValue<int>() == 0 && first["limit"]!["remaining"]!.GetValue<int>() == 17
            && first["titles"]!.AsArray().All(row => row!["status"]!.GetValue<string>() == "pending"), first.ToJsonString());
        Check.Equal("joined", (await Sent(await kim.PostAsync("/api/v1/guest/requests", Json(new() { ["title"] = "ember atlas" }))))["titles"]![0]!["result"]!.GetValue<string>());
        Check.Equal(HttpStatusCode.BadRequest, (await sam.PostAsync("/api/v1/guest/requests", Json(new()))).StatusCode);
        Check.Equal(HttpStatusCode.BadRequest, (await sam.PostAsync("/api/v1/guest/requests", Json(new() { ["titles"] = new JsonArray(Enumerable.Range(0, 51).Select(index => (JsonNode?)JsonValue.Create("T" + index)).ToArray()) }))).StatusCode);

        // And a Mihon backup: its two library titles become requests; the file is not kept and no import run exists.
        using (var upload = new ByteArrayContent(File.ReadAllBytes(Path.Combine(AppContext.BaseDirectory, "Fixtures", "backups", "mihon-0.21.tachibk"))))
        {
            upload.Headers.Add("X-Filename", "library.tachibk");
            var backup = await Sent(await sam.PostAsync("/api/v1/guest/requests/mihon-backup", upload));
            Check.True(backup["counts"]!["requested"]!.GetValue<int>() == 2 && backup["limit"]!["used"]!.GetValue<int>() == 5, backup.ToJsonString());
        }
        using (var wrong = new ByteArrayContent(Encoding.UTF8.GetBytes("{\"not\":\"a backup\"}")))
        {
            wrong.Headers.Add("X-Filename", "library.tachibk");
            Check.Equal(HttpStatusCode.BadRequest, (await sam.PostAsync("/api/v1/guest/requests/mihon-backup", wrong)).StatusCode);
        }
        Check.True(runs.ListRuns()["runs"]!.AsArray().Count == 0 && !Directory.Exists(Path.Combine(temp.Path, "data", "imports")), "a guest's send starts no import and keeps no file");
        var stored = app.Runtime.Database.Read(DatabaseFile.Catalog, c => c.QueryAs<string>("SELECT raw_json FROM guest_requests WHERE title='Ember Atlas'")).Single();
        Check.True(!stored.Contains("10.0.0.1", StringComparison.Ordinal) && !stored.Contains("\"url\"", StringComparison.Ordinal) && !stored.Contains("\"source", StringComparison.Ordinal), "a typed title carries no address or source of the guest's choosing: " + stored);

        // Each guest reads its own requests only.
        var samList = await sam.GetStringAsync("/api/v1/guest/requests");
        var kimList = (await kim.GetFromJsonAsync<JsonObject>("/api/v1/guest/requests"))!;
        Check.True(JsonNode.Parse(samList)!["requests"]!.AsArray().Count == 5 && !samList.Contains("Kim", StringComparison.Ordinal) && samList.Contains("\"other_requesters\":1", StringComparison.Ordinal), samList);
        Check.True(kimList["requests"]!.AsArray().Single()!["title"]!.GetValue<string>() == "Ember Atlas" && !kimList.ToJsonString().Contains("Salt Road", StringComparison.Ordinal)
            && kimList["allowance"]!["used"]!.GetValue<int>() == 1 && kimList["allowance"]!["limit"]!.GetValue<int>() == 20, kimList.ToJsonString());
        // The admin routes are not a guest's, with a device token or a guest account.
        using var visitor = app.Client(Site(("Cookie", AccessControlMiddleware.SessionCookie + "=" + accounts.IssueSession(accounts.FindByName("visitor")!.Id))));
        foreach (var guest in new[] { sam, visitor })
        {
            Check.Equal(HttpStatusCode.Forbidden, (await guest.GetAsync("/api/v1/requests")).StatusCode);
            foreach (var path in new[] { "/api/v1/requests/list", "/api/v1/requests/approve", "/api/v1/requests/decline", "/api/v1/requests/reopen" })
                Check.Equal(HttpStatusCode.Forbidden, (await guest.PostAsync(path, Json(new() { ["ids"] = new JsonArray(1) }))).StatusCode);
        }
        // A guest account sends requests as itself; keys and the admin token do not send requests at all.
        var visitorSent = await Sent(await visitor.PostAsync("/api/v1/guest/requests", Json(new() { ["title"] = "Paper Lantern Atelier" })));
        Check.Equal("requested", visitorSent["titles"]![0]!["result"]!.GetValue<string>());
        foreach (var header in new[] { ("X-Api-Key", scriptViewer), ("X-Api-Key", readerKey), ("X-Admin-Token", "configured-admin-token") })
        {
            using var other = app.Client(Site(header));
            Check.Equal(HttpStatusCode.Forbidden, (await other.PostAsync("/api/v1/guest/requests", Json(new() { ["title"] = "By a key" }))).StatusCode);
            Check.Equal(HttpStatusCode.Forbidden, (await other.GetAsync("/api/v1/guest/requests")).StatusCode);
        }
        using (var anonymous = app.Client(Site()))
            Check.Equal(HttpStatusCode.Unauthorized, (await anonymous.PostAsync("/api/v1/guest/requests", Json(new() { ["title"] = "Nobody" }))).StatusCode);
        using (var foreign = app.Client(GuestCookie(samToken), ("Sec-Fetch-Site", "cross-site")))
            Check.Equal(HttpStatusCode.Forbidden, (await foreign.PostAsync("/api/v1/guest/requests", Json(new() { ["title"] = "From another site" }))).StatusCode);
        Check.Equal(6L, app.Runtime.Database.Read(DatabaseFile.Catalog, c => Convert.ToInt64(c.Scalar("SELECT COUNT(*) FROM guest_requests"), System.Globalization.CultureInfo.InvariantCulture)));

        // Admins see every request with who asked, by name and identity.
        var all = (await admin.GetFromJsonAsync<JsonObject>("/api/v1/requests"))!;
        var ember = all["requests"]!.AsArray().Select(row => row!.AsObject()).Single(row => row["title"]!.GetValue<string>() == "Ember Atlas");
        Check.True(all["counts"]!["pending"]!.GetValue<long>() == 6 && all["rules"]!["limit"]!.GetValue<int>() == 20 && !all["rules"]!["import_ready"]!.GetValue<bool>(), all["rules"]!.ToJsonString());
        Check.Equal("Sam=guest:" + samInvite + ",Kim", string.Join(',', ember["requesters"]!.AsArray().Select((row, index) => row!["name"]!.GetValue<string>() + (index == 0 ? "=" + row["identity"]!.GetValue<string>() : ""))));
        Check.True(all["requests"]!.AsArray().Any(row => row!["requesters"]![0]!["identity"]!.GetValue<string>() == "account:" + accounts.FindByName("visitor")!.Id), "a guest account is its account identity");

        // Decline with a note: the guest reads it, and the title is not queued for that guest again.
        var emberId = ember["id"]!.GetValue<long>();
        var declined = await Sent(await admin.PostAsync("/api/v1/requests/decline", Json(new() { ["ids"] = new JsonArray(emberId), ["note"] = "Licensed here; please buy it" })), HttpStatusCode.OK);
        Check.Equal(1, declined["declined"]!.GetValue<int>());
        var again = await Sent(await sam.PostAsync("/api/v1/guest/requests", Json(new() { ["title"] = "Ember Atlas" })), HttpStatusCode.OK);
        Check.True(again["titles"]![0]!["result"]!.GetValue<string>() == "declined" && again["titles"]![0]!["note"]!.GetValue<string>() == "Licensed here; please buy it" && again["counts"]!["requested"]!.GetValue<int>() == 0, again.ToJsonString());
        Check.True((await kim.GetStringAsync("/api/v1/guest/requests")).Contains("\"status\":\"declined\"", StringComparison.Ordinal));
        var page = await Sent(await admin.PostAsync("/api/v1/requests/list", Json(new() { ["status"] = "declined" })), HttpStatusCode.OK);
        Check.True(page["requests"]!.AsArray().Single()!["decided_by"]!.GetValue<string>() == "admin-token" && page["status"]!.GetValue<string>() == "declined", page.ToJsonString());
        Check.Equal(HttpStatusCode.BadRequest, (await admin.PostAsync("/api/v1/requests/list", Json(new() { ["status"] = "nonsense" }))).StatusCode);
        Check.Equal(1, (await Sent(await admin.PostAsync("/api/v1/requests/reopen", Json(new() { ["ids"] = new JsonArray(emberId) })), HttpStatusCode.OK))["reopened"]!.GetValue<int>());

        // Approving needs the import. This host has no main library configured: 503, and the requests are pending as before.
        var approve = await admin.PostAsync("/api/v1/requests/approve", Json(new() { ["ids"] = new JsonArray(emberId) }));
        Check.True(approve.StatusCode == HttpStatusCode.ServiceUnavailable && (await approve.Content.ReadAsStringAsync()).Contains("nothing was approved", StringComparison.Ordinal), (int)approve.StatusCode + "");
        Check.True(app.Runtime.RequestStoreForTests!.List()["counts"]!["pending"]!.GetValue<long>() == 6 && runs.ListRuns()["runs"]!.AsArray().Count == 0, "the claim was taken back");
        Check.Equal(HttpStatusCode.BadRequest, (await admin.PostAsync("/api/v1/requests/approve", Json(new()))).StatusCode);

        // Sends are limited per guest (10 in 10 minutes), counted before the body is looked at.
        app.Runtime.ApiV1.Requests!.Submits = new GuestRateLimiter(2, TimeSpan.FromMinutes(10));
        Check.Equal(HttpStatusCode.OK, (await kim.PostAsync("/api/v1/guest/requests", Json(new() { ["title"] = "Ember Atlas" }))).StatusCode);
        Check.Equal(HttpStatusCode.BadRequest, (await kim.PostAsync("/api/v1/guest/requests", Json(new()))).StatusCode);
        var limited = await kim.PostAsync("/api/v1/guest/requests", Json(new() { ["title"] = "Third" }));
        Check.True(limited.StatusCode == HttpStatusCode.TooManyRequests && limited.Headers.Contains("Retry-After"), (int)limited.StatusCode + "");

        // Who sent and who decided is in the security log, with the address; the live topic carries no title and no name.
        var log = app.Runtime.Access.Log;
        Check.True(log.Snapshot("guest-request-sent")["items"]!.AsArray().Any(row => row!["user"]!.GetValue<string>() == "Sam" && row["detail"]!.GetValue<string>() == "2 title(s) requested from a backup"), log.Snapshot("guest-request-sent").ToJsonString());
        Check.True(log.Snapshot("guest-request-decided")["items"]!.AsArray().Select(row => row!["detail"]!.GetValue<string>()).Order(StringComparer.Ordinal).SequenceEqual(["declined 1 request(s)", "reopened 1 request(s)"]), log.Snapshot("guest-request-decided").ToJsonString());
    }

    private static async Task RequestsMineRoute()
    {
        using var temp = new Sandbox();
        await using var app = await Start(temp.Path, Settings(temp.Path) with { GuestAccess = "invite" });
        var accounts = app.Runtime.Access!.Accounts;
        accounts.CreateOwner("owner", "owner-password");
        var (samToken, samInvite, _) = await Join(app, "Sam");
        var (kimToken, _, _) = await Join(app, "Kim");
        using var sam = app.Client(Site(GuestCookie(samToken)));
        using var kim = app.Client(Site(GuestCookie(kimToken)));
        using var admin = app.Client(Site(("X-Admin-Token", "configured-admin-token")));
        var database = app.Runtime.Database;
        // The request store is one of the sources of "My requests and reports", once, whatever was built first.
        Check.Equal("reports,requests", string.Join(',', app.Runtime.ReportsForTests!.Own.Select(source => source.Name)));

        // Sam: five requests and one report. Kim: one request of her own, one joined, one report.
        Check.Equal(HttpStatusCode.Created, (await sam.PostAsync("/api/v1/guest/requests", Json(new() { ["titles"] = new JsonArray("Wish 1", "Wish 2", "Wish 3", "Wish 4", "Wish 5") }))).StatusCode);
        Check.Equal(HttpStatusCode.Created, (await kim.PostAsync("/api/v1/guest/requests", Json(new() { ["titles"] = new JsonArray("Wish 2", "Kim's Wish") }))).StatusCode);
        var entry = ReportEntry(database, "Reported Story", ("2001", 900));
        Check.Equal(HttpStatusCode.Created, (await sam.PostAsync("/api/v1/guest/reports", Json(new() { ["entry_id"] = entry, ["note"] = "words of sam" }))).StatusCode);
        Check.True((await kim.PostAsync("/api/v1/guest/reports", Json(new() { ["entry_id"] = entry, ["note"] = "words of kim" }))).IsSuccessStatusCode, "kim reports the same entry");
        // An admin declines one of Sam's with a reply; another is finished by its import (set here: this host has no main library).
        var all = (await admin.GetFromJsonAsync<JsonObject>("/api/v1/requests"))!["requests"]!.AsArray().Select(node => node!.AsObject()).ToArray();
        long Id(string title) => all.Single(row => row["title"]!.GetValue<string>() == title)["id"]!.GetValue<long>();
        Check.Equal(HttpStatusCode.OK, (await admin.PostAsync("/api/v1/requests/decline", Json(new() { ["ids"] = new JsonArray(Id("Wish 1")), ["note"] = "reply to sam" }))).StatusCode);
        database.Write(DatabaseFile.Catalog, c => c.Execute("UPDATE guest_requests SET status='completed',entry_id=$entry,completed_at=1800000000 WHERE id=$id", ("$entry", entry), ("$id", Id("Wish 5"))));

        // Both sections in one answer, the caller's own items only.
        var mine = (await sam.GetFromJsonAsync<JsonObject>("/api/v1/guest/mine"))!;
        var sections = mine["sections"]!.AsObject();
        Check.Equal("reports,requests", string.Join(',', sections.Select(pair => pair.Key)));
        Check.Equal("Wish 2,Wish 3,Wish 4", string.Join(',', Items(sections["requests"]!.AsObject()).Select(item => item!["title"]!.GetValue<string>()).Order(StringComparer.Ordinal)));
        Check.True(Items(sections["reports"]!.AsObject()).Single()!["note"]!.GetValue<string>() == "words of sam" && Items(sections["requests"]!.AsObject()).All(item => item!["type"]!.GetValue<string>() == "request" && item["status"]!.GetValue<string>() == "pending" && item["sent"]!.GetValue<long>() > 0), mine.ToJsonString());
        Check.True(mine["limits"]!["requests"]!["used"]!.GetValue<long>() == 5 && mine["limits"]!["requests"]!["limit"]!.GetValue<int>() == 20 && mine["limits"]!["reports_per_day"]!.GetValue<int>() > 0, mine["limits"]!.ToJsonString());
        var text = mine.ToJsonString() + await sam.GetStringAsync("/api/v1/guest/mine?archived=true");
        Check.True(!text.Contains("Kim", StringComparison.Ordinal) && !text.Contains("words of kim", StringComparison.Ordinal) && !text.Contains("guest:", StringComparison.Ordinal) && !text.Contains("admin-token", StringComparison.Ordinal) && !text.Contains("requesters", StringComparison.Ordinal),
            "nothing that names another guest or the admin: " + text);
        // The archive: the declined one with the admin's reply and the completed one with its entry.
        var archived = Items((await sam.GetFromJsonAsync<JsonObject>("/api/v1/guest/mine?archived=true&only=requests"))!["sections"]!["requests"]!.AsObject()).Select(item => item!.AsObject()).ToArray();
        Check.Equal("completed,declined", string.Join(',', archived.Select(item => item["status"]!.GetValue<string>()).Order(StringComparer.Ordinal)));
        Check.True(archived.Single(item => item["status"]!.GetValue<string>() == "declined")["reply"]!.GetValue<string>() == "reply to sam"
            && archived.Single(item => item["status"]!.GetValue<string>() == "completed")["entry_id"]!.GetValue<long>() == entry, archived[0].ToJsonString());
        // Paging one section with its cursor: every open request once.
        var seen = new List<string>(); var cursor = "";
        for (var round = 0; round < 5; round++)
        {
            var page = (await sam.GetFromJsonAsync<JsonObject>("/api/v1/guest/mine?only=requests&limit=2" + (cursor.Length > 0 ? "&cursor=" + cursor : "")))!;
            Check.Equal("requests", string.Join(',', page["sections"]!.AsObject().Select(pair => pair.Key)));
            var section = page["sections"]!["requests"]!.AsObject();
            seen.AddRange(Items(section).Select(item => item!["title"]!.GetValue<string>()));
            if (!section["has_more"]!.GetValue<bool>()) break;
            cursor = section["next_cursor"]!.GetValue<string>();
        }
        Check.Equal("Wish 2,Wish 3,Wish 4", string.Join(',', seen.Order(StringComparer.Ordinal)));
        Check.Equal(HttpStatusCode.BadRequest, (await sam.GetAsync("/api/v1/guest/mine?only=requests&cursor=abc")).StatusCode);
        Check.Equal(HttpStatusCode.BadRequest, (await sam.GetAsync("/api/v1/guest/mine?only=requests&cursor=7")).StatusCode); // a report cursor is not a request cursor
        // Kim: her two requests and her report; nothing of Sam's, also when she names him.
        foreach (var path in new[] { "/api/v1/guest/mine", "/api/v1/guest/mine?identity=guest:" + samInvite })
        {
            var hers = (await kim.GetFromJsonAsync<JsonObject>(path))!;
            Check.Equal("Kim's Wish,Wish 2", string.Join(',', Items(hers["sections"]!["requests"]!.AsObject()).Select(item => item!["title"]!.GetValue<string>()).Order(StringComparer.Ordinal)));
            Check.True(!hers.ToJsonString().Contains("Sam", StringComparison.Ordinal) && !hers.ToJsonString().Contains("Wish 3", StringComparison.Ordinal) && hers["limits"]!["requests"]!["used"]!.GetValue<long>() == 2, hers.ToJsonString());
        }
        // The same reach as GET /guest/requests: an admin has no items (empty sections), keys and anonymous callers are refused.
        var asAdmin = (await admin.GetFromJsonAsync<JsonObject>("/api/v1/guest/mine"))!;
        Check.True(Items(asAdmin["sections"]!["requests"]!.AsObject()).Count == 0 && asAdmin["limits"] is null, asAdmin.ToJsonString());
        var (_, scriptViewer) = accounts.CreateKey("Viewer", "script", Role.Guest);
        using (var keyed = app.Client(Site(("X-Api-Key", scriptViewer))))
            Check.True((await keyed.GetAsync("/api/v1/guest/mine?only=requests")).StatusCode == HttpStatusCode.Forbidden && (await keyed.GetAsync("/api/v1/guest/requests")).StatusCode == HttpStatusCode.Forbidden);
        using (var anonymous = app.Client(Site()))
            Check.True((await anonymous.GetAsync("/api/v1/guest/mine?only=requests")).StatusCode == HttpStatusCode.Unauthorized && (await anonymous.GetAsync("/api/v1/guest/requests")).StatusCode == HttpStatusCode.Unauthorized);
        // A revoked guest reads neither.
        Check.Equal(HttpStatusCode.OK, (await admin.DeleteAsync("/api/v1/guests/invites/" + samInvite)).StatusCode);
        Check.True((await sam.GetAsync("/api/v1/guest/mine")).StatusCode == HttpStatusCode.Unauthorized && (await sam.GetAsync("/api/v1/guest/requests")).StatusCode == HttpStatusCode.Unauthorized);

        // The admins' archive: finished requests together, with what is kept of them.
        var archive = await Sent(await admin.PostAsync("/api/v1/requests/list", Json(new() { ["status"] = "archived" })), HttpStatusCode.OK);
        Check.True(archive["requests"]!.AsArray().Count == 2 && archive["archive"]!["items"]!.GetValue<int>() == 2000 && archive["archive"]!["days"]!.GetValue<int>() == 180, archive.ToJsonString());

        // A guest's backup is cut down before it is decoded: one over the count is refused and nothing is stored.
        long Stored() => database.Read(DatabaseFile.Catalog, c => Convert.ToInt64(c.Scalar("SELECT COUNT(*) FROM guest_requests"), System.Globalization.CultureInfo.InvariantCulture));
        var before = Stored();
        async Task<HttpResponseMessage> Upload(byte[] file)
        {
            var content = new ByteArrayContent(file);
            content.Headers.Add("X-Filename", "library.tachibk");
            return await kim.PostAsync("/api/v1/guest/requests/mihon-backup", content);
        }
        var many = await Upload(GuestRequestBackup.Write(Enumerable.Range(1, GuestRequests.MaxRowsPerSubmit + 1).Select(index => Wanted("Bulk " + index)).ToList()));
        Check.True(many.StatusCode == HttpStatusCode.BadRequest && (await many.Content.ReadAsStringAsync()).Contains("more than 5000 titles", StringComparison.Ordinal), (int)many.StatusCode + "");
        var bomb = await Upload(GuestRequestBackup.Write([new JsonObject { ["title"] = "Big", ["description"] = new string('a', GuestRequestBackup.GuestDecodedBytes + 10) }]));
        Check.True(bomb.StatusCode == HttpStatusCode.BadRequest && (await bomb.Content.ReadAsStringAsync()).Contains("too large", StringComparison.Ordinal), (int)bomb.StatusCode + "");
        Check.Equal(before, Stored());
        // With GUEST_REQUESTS off the answer is 409 whatever the body is: it is not looked at.
        var revision = (await admin.GetFromJsonAsync<JsonObject>("/api/v1/settings"))!["revision"]!.GetValue<string>();
        Check.Equal(HttpStatusCode.OK, (await admin.PutAsync("/api/v1/settings", Json(new() { ["revision"] = revision, ["values"] = new JsonObject { ["GUEST_REQUESTS"] = false } }))).StatusCode);
        Check.Equal(HttpStatusCode.Conflict, (await Upload(Encoding.UTF8.GetBytes("not a backup at all"))).StatusCode);
        Check.Equal(HttpStatusCode.Conflict, (await kim.PostAsync("/api/v1/guest/requests", new StringContent("{not json", Encoding.UTF8, "application/json"))).StatusCode);
        Check.Equal(before, Stored());
    }

    /// <summary>A request body that is sent only when the test says so (a slow upload).</summary>
    private sealed class HeldContent : HttpContent
    {
        private readonly byte[] _body; private readonly Task _release;
        public HeldContent(string json, Task release)
        {
            _body = Encoding.UTF8.GetBytes(json); _release = release;
            Headers.ContentType = new("application/json");
        }
        protected override async Task SerializeToStreamAsync(Stream stream, TransportContext? context) { await _release.ConfigureAwait(false); await stream.WriteAsync(_body).ConfigureAwait(false); }
        protected override bool TryComputeLength(out long length) { length = _body.Length; return true; }
    }

    private static async Task RequestHeldWrites()
    {
        using var temp = new Sandbox();
        await using var app = await Start(temp.Path, Settings(temp.Path) with { GuestAccess = "invite" });
        var accounts = app.Runtime.Access!.Accounts;
        accounts.CreateOwner("owner", "owner-password");
        using var admin = app.Client(Site(("X-Admin-Token", "configured-admin-token")));
        using var owner = app.Client(Site(("Cookie", AccessControlMiddleware.SessionCookie + "=" + accounts.IssueSession(accounts.Accounts().Single(account => account.Role == Role.Owner).Id))));
        long Stored() => app.Runtime.Database.Read(DatabaseFile.Catalog, c => Convert.ToInt64(c.Scalar("SELECT COUNT(*) FROM guest_requests"), System.Globalization.CultureInfo.InvariantCulture));

        // The request arrives while the guest stands (it is authenticated and counted), then its body is held. What ends
        // the guest meanwhile: (1) an admin revokes the invite, (2) the owner switches GUEST_ACCESS off.
        foreach (var ending in new[] { "revoke", "off" })
        {
            var (token, inviteId, _) = await Join(app, "Guest " + ending);
            using var guest = app.Client(Site(GuestCookie(token)));
            Check.Equal(HttpStatusCode.Created, (await guest.PostAsync("/api/v1/guest/requests", Json(new() { ["title"] = "Before " + ending }))).StatusCode);
            var before = Stored();
            var counted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            app.Runtime.ApiV1!.Requests!.Submits = new GuestRateLimiter(100, TimeSpan.FromMinutes(10), clock: () => { counted.TrySetResult(); return DateTimeOffset.UtcNow; });
            var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var held = guest.PostAsync("/api/v1/guest/requests", new HeldContent("{\"title\":\"Held during " + ending + "\"}", release.Task));
            await counted.Task.WaitAsync(TimeSpan.FromSeconds(20));
            if (ending == "revoke") Check.Equal(HttpStatusCode.OK, (await admin.DeleteAsync("/api/v1/guests/invites/" + inviteId)).StatusCode);
            else
            {
                var revision = (await admin.GetFromJsonAsync<JsonObject>("/api/v1/settings"))!["revision"]!.GetValue<string>();
                Check.Equal(HttpStatusCode.OK, (await owner.PutAsync("/api/v1/settings", Json(new() { ["revision"] = revision, ["values"] = new JsonObject { ["GUEST_ACCESS"] = "off" } }))).StatusCode);
            }
            release.SetResult();
            using var answer = await held.WaitAsync(TimeSpan.FromSeconds(20));
            Check.True(answer.StatusCode == HttpStatusCode.Forbidden && (await answer.Content.ReadAsStringAsync()).Contains("Nothing was requested", StringComparison.Ordinal), ending + ": " + (int)answer.StatusCode);
            Check.Equal(before, Stored());
            // And from then on the token is nobody.
            Check.Equal(HttpStatusCode.Unauthorized, (await guest.PostAsync("/api/v1/guest/requests", Json(new() { ["title"] = "After " + ending }))).StatusCode);
            Check.Equal(HttpStatusCode.Unauthorized, (await guest.GetAsync("/api/v1/guest/requests")).StatusCode);
            Check.Equal(before, Stored());
        }

        // GUEST_REQUESTS off (an admin's setting): a guest account, which does not depend on GUEST_ACCESS, is refused in plain words and still reads its list.
        accounts.CreateUser("visitor", "visitor-password", Role.Guest);
        using var visitor = app.Client(Site(("Cookie", AccessControlMiddleware.SessionCookie + "=" + accounts.IssueSession(accounts.FindByName("visitor")!.Id))));
        Check.Equal(HttpStatusCode.Created, (await visitor.PostAsync("/api/v1/guest/requests", Json(new() { ["title"] = "While on" }))).StatusCode);
        var at = (await admin.GetFromJsonAsync<JsonObject>("/api/v1/settings"))!["revision"]!.GetValue<string>();
        Check.Equal(HttpStatusCode.OK, (await admin.PutAsync("/api/v1/settings", Json(new() { ["revision"] = at, ["values"] = new JsonObject { ["GUEST_REQUESTS"] = false } }))).StatusCode);
        var off = await visitor.PostAsync("/api/v1/guest/requests", Json(new() { ["title"] = "While off" }));
        Check.True(off.StatusCode == HttpStatusCode.Conflict && (await off.Content.ReadAsStringAsync()).Contains("GUEST_REQUESTS", StringComparison.Ordinal), (int)off.StatusCode + "");
        var list = (await visitor.GetFromJsonAsync<JsonObject>("/api/v1/guest/requests"))!;
        Check.True(list["requests"]!.AsArray().Count == 1 && !list["allowance"]!["enabled"]!.GetValue<bool>(), list.ToJsonString());
        // A guest account that is removed while its request waits stores nothing either.
        at = (await admin.GetFromJsonAsync<JsonObject>("/api/v1/settings"))!["revision"]!.GetValue<string>();
        Check.Equal(HttpStatusCode.OK, (await admin.PutAsync("/api/v1/settings", Json(new() { ["revision"] = at, ["values"] = new JsonObject { ["GUEST_REQUESTS"] = true } }))).StatusCode);
        var reached = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        app.Runtime.ApiV1!.Requests!.Submits = new GuestRateLimiter(100, TimeSpan.FromMinutes(10), clock: () => { reached.TrySetResult(); return DateTimeOffset.UtcNow; });
        var go = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var waiting = visitor.PostAsync("/api/v1/guest/requests", new HeldContent("{\"title\":\"Held while removed\"}", go.Task));
        await reached.Task.WaitAsync(TimeSpan.FromSeconds(20));
        var stored = Stored();
        accounts.DeleteUser(accounts.FindByName("visitor")!.Id);
        go.SetResult();
        using var refused = await waiting.WaitAsync(TimeSpan.FromSeconds(20));
        Check.True(refused.StatusCode == HttpStatusCode.Forbidden && Stored() == stored, "removed account: " + (int)refused.StatusCode);
    }

    private static async Task RequestExternalAndRules()
    {
        const string Proxy = "172.18.0.9";
        using var temp = new Sandbox();
        await using var app = await Start(temp.Path, Settings(temp.Path, "external") with { AuthOwnerExternalUser = "boss", AuthTrustedProxies = "172.18.0.0/16" });
        var accounts = app.Runtime.Access!.Accounts;
        var (_, scriptAdmin) = accounts.CreateKey("Automation", "script", Role.Admin);
        using var boss = app.Client(Site(("Remote-User", "boss"), ("X-Test-Peer", Proxy)));
        using var script = app.Client(Site(("X-Api-Key", scriptAdmin)));
        async Task<HttpResponseMessage> Save(HttpClient client, JsonObject values)
        {
            var revision = (await boss.GetFromJsonAsync<JsonObject>("/api/v1/settings"))!["revision"]!.GetValue<string>();
            return await client.PutAsync("/api/v1/settings", Json(new() { ["revision"] = revision, ["values"] = values }));
        }

        // The request rules are set by admins: a script key with admin rights reads the requests but does not change the rules.
        Check.Equal(HttpStatusCode.OK, (await script.GetAsync("/api/v1/requests")).StatusCode);
        foreach (var (key, value) in new (string, JsonNode)[] { ("GUEST_REQUEST_AUTO_APPROVE", "authelia:pat"), ("GUEST_REQUEST_LIMIT", 500), ("GUEST_REQUEST_LIMITS", "authelia:pat=0"), ("GUEST_REQUESTS", false), ("GUEST_REQUEST_LIMIT_DAYS", 1), ("GUEST_REQUEST_AUTO_APPROVE_UNLIMITED", false) })
            Check.Equal(HttpStatusCode.Forbidden, (await Save(script, new JsonObject { [key] = value.DeepClone() })).StatusCode);
        // What cannot be understood is refused, not silently ignored.
        Check.Equal(HttpStatusCode.BadRequest, (await Save(boss, new JsonObject { ["GUEST_REQUEST_LIMITS"] = "family" })).StatusCode);
        // A plain name is refused at save: "pat" could be the portal user, an invite labelled Pat or an account.
        Check.Equal(HttpStatusCode.BadRequest, (await Save(boss, new JsonObject { ["GUEST_REQUEST_AUTO_APPROVE"] = "pat" })).StatusCode);
        Check.Equal(HttpStatusCode.BadRequest, (await Save(boss, new JsonObject { ["GUEST_REQUEST_LIMITS"] = "pat=500" })).StatusCode);
        Check.Equal(HttpStatusCode.BadRequest, (await Save(boss, new JsonObject { ["GUEST_REQUEST_LIMIT_DAYS"] = 0 })).StatusCode);
        Check.Equal(HttpStatusCode.OK, (await Save(boss, new JsonObject { ["GUEST_REQUEST_LIMITS"] = "group:family=1, group:vip=0" })).StatusCode);
        var rules = (await boss.GetFromJsonAsync<JsonObject>("/api/v1/requests"))!["rules"]!.AsObject();
        Check.True(rules["limits"]!["group:family"]!.GetValue<int>() == 1 && rules["enabled"]!.GetValue<bool>(), rules.ToJsonString());
        Check.True(app.Runtime.Access.Log.Snapshot("guest-requests-changed")["items"]!.AsArray().Single()!["detail"]!.GetValue<string>() == "GUEST_REQUEST_LIMITS = group:family=1, group:vip=0", "the change is in the security log");

        // A guest of the portal is named by the portal and limited by the group the proxy names for this request.
        using var pat = app.Client(Site(("Remote-User", "Pat"), ("Remote-Groups", "users,family"), ("X-Test-Peer", Proxy)));
        var sent = await Sent(await pat.PostAsync("/api/v1/guest/requests", Json(new() { ["titles"] = new JsonArray("First Wish", "Second Wish") })));
        Check.True(sent["counts"]!["requested"]!.GetValue<int>() == 1 && sent["counts"]!["over_limit"]!.GetValue<int>() == 1 && sent["limit"]!["limit"]!.GetValue<int>() == 1, sent.ToJsonString());
        var listed = (await boss.GetFromJsonAsync<JsonObject>("/api/v1/requests"))!["requests"]!.AsArray().Single()!["requesters"]![0]!.AsObject();
        Check.True(listed["name"]!.GetValue<string>() == "Pat" && listed["identity"]!.GetValue<string>() == "authelia:pat", listed.ToJsonString());
        using var vip = app.Client(Site(("Remote-User", "Vic"), ("Remote-Groups", "family, VIP"), ("X-Test-Peer", Proxy)));
        Check.True((await Sent(await vip.PostAsync("/api/v1/guest/requests", Json(new() { ["titles"] = new JsonArray("A", "B", "C") }))))["limit"]!["unlimited"]!.GetValue<bool>(), "the most generous group counts");
        // Auto-approve by group: the requests go to the import at once. This host has no main library, so the import
        // cannot start: nothing is lost, the requests wait for an admin like everyone's.
        Check.Equal(HttpStatusCode.OK, (await Save(boss, new JsonObject { ["GUEST_REQUEST_AUTO_APPROVE"] = "group:vip" })).StatusCode);
        var trusted = await Sent(await vip.PostAsync("/api/v1/guest/requests", Json(new() { ["title"] = "Trusted Wish" })));
        Check.True(trusted["auto_approved"]!.GetValue<int>() == 0 && trusted["titles"]![0]!["status"]!.GetValue<string>() == "pending" && trusted["limit"]!["unlimited"]!.GetValue<bool>(), trusted.ToJsonString());
        Check.True((await vip.GetFromJsonAsync<JsonObject>("/api/v1/guest/requests"))!["allowance"]!["auto_approve"]!.GetValue<bool>() && !(await pat.GetFromJsonAsync<JsonObject>("/api/v1/guest/requests"))!["allowance"]!["auto_approve"]!.GetValue<bool>(), "only the named group");
        Check.Equal(0, app.Runtime.ApiV1!.Imports!.Runs.ListRuns()["runs"]!.AsArray().Count);
        // Group headers from anywhere but the trusted proxy are nobody's (no guest, no request).
        using (var direct = app.Client(Site(("Remote-User", "Pat"), ("Remote-Groups", "family,vip"), ("X-Test-Peer", "192.168.1.20"))))
            Check.Equal(HttpStatusCode.Unauthorized, (await direct.PostAsync("/api/v1/guest/requests", Json(new() { ["title"] = "Direct" }))).StatusCode);
        // An admin of the portal does not send requests; a user who left the guest group is nobody.
        using (var left = app.Client(Site(("Remote-User", "Pat"), ("Remote-Groups", "users"), ("X-Test-Peer", Proxy))))
            Check.Equal(HttpStatusCode.Unauthorized, (await left.GetAsync("/api/v1/guest/requests")).StatusCode);
        Check.Equal(HttpStatusCode.Forbidden, (await boss.PostAsync("/api/v1/guest/requests", Json(new() { ["title"] = "As the owner" }))).StatusCode);
    }
}

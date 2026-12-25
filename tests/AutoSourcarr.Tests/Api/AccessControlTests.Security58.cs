using System.Net;
using System.Net.Http.Json;
using System.Text;
using System.Text.Json.Nodes;
using AutoSourcarr.Api;
using AutoSourcarr.Api.Security;
using AutoSourcarr.Core.Accounts;
using AutoSourcarr.Core.Settings;

namespace AutoSourcarr.Tests.Api;

/// <summary>
/// 0.6.2: the findings of the security read of guest access (report 58), each replayed over HTTP against the whole
/// app with the three kinds of guest (a device by invite, a guest account, a guest of the sign-in portal).
/// </summary>
public static partial class AccessControlTests
{
    private static void RegisterSecurity58(TestSuite suite)
    {
        suite.Add("security read 58 (1): an entry id in another spelling (+5, a space, leading zeros, 19 digits, an encoded slash) answers 404 for every kind of guest, never the unprojected entry or chapter list, and queues nothing", () => Sec58EntrySpellings().GetAwaiter().GetResult());
        suite.Add("security read 58 (1): the guest read rule fails closed: only the written routes are guest reads, and a guest read no snapshot answers is refused, not handed to its handler", () => Sec58FailClosed().GetAwaiter().GetResult());
        suite.Add("security read 58 (3): the reader's chapter and page routes, raw tags, metadata and source covers are refused for every kind of guest; what the guest pages call still answers and a reader key keeps its routes", () => Sec58ServingRoutes().GetAwaiter().GetResult());
        suite.Add("security read 58 (2): a guest backup with a million genres keeps 50 of them, the report's 7.5 million are refused while scanning, both allocate little; repeated single fields keep the last one; too much kept text is refused", Sec58BackupFields);
        suite.Add("security read 58 (2): one guest backup per guest and two in all are read at a time; the next is told to retry (429 for the same guest, 503 for another) and nothing of it is read", () => Sec58BackupTurns().GetAwaiter().GetResult());
        suite.Add("security read 58 (4): one guest holds at most 3 of the 8 guest slots; its further requests answer 429 while another guest is served at once, and the 9th of all answers 503", () => Sec58SlotsPerGuest().GetAwaiter().GetResult());
        suite.Add("security read 58 (4): 300 different searches of one guest do not push another guest's pages out of the snapshot cache", () => Sec58CacheChurn().GetAwaiter().GetResult());
        suite.Add("security read 58 (4): one guest has at most 4 snapshot builds waiting and 32 snapshots held; another guest's build is still taken", () => Sec58BuildsPerGuest().GetAwaiter().GetResult());
        suite.Add("security read 58 (5): failed invite tries from many addresses write a few security-log lines a minute in all, and behind an untrusted proxy the admins are told to set AUTH_TRUSTED_PROXIES", () => Sec58ExchangeLimits().GetAwaiter().GetResult());
        suite.Add("security read 58 (5): the invite exchange and the sign-in read a small JSON body only (413 past it)", () => Sec58BodyLimits().GetAwaiter().GetResult());
        suite.Add("security read 58 (6): the request notifications carry the requester and a count, and the catalogue's title of a finished request; never the text a guest typed", Sec58NotificationText);
        suite.Add("security read 58 (7): two guest queries whose parts contain | do not share a snapshot key", () => Sec58CacheKeys().GetAwaiter().GetResult());
        suite.Add("security read 58 (8): approve, decline and reopen of a request do nothing for an admin whose sign-in ended while the body was on its way", () => Sec58AdminHeldWrites().GetAwaiter().GetResult());
        suite.Add("security read 58 (8): an automatic approval asks the guest's standing again directly before the import and approves nothing for a guest who no longer stands", Sec58AutomaticStanding);
        suite.Add("security read 58 (hard rule 2): a title that stands only in a guest's description (\"Alternative titles: ...\") is not evidence for the import's automatic gate; the request's own title is", Sec58DescriptionAliases);
    }

    private const string Sec58Proxy = "172.18.0.9";

    /// <summary>The app with a small catalogue and one guest of the given kind (device, account, portal), signed in.</summary>
    private static async Task<(App App, HttpClient Guest)> Sec58Guest(string root, string kind, int entries = 6)
    {
        var settings = kind == "portal"
            ? Settings(root, "external") with { AuthOwnerExternalUser = "boss", AuthTrustedProxies = "172.18.0.0/16", GuestAccess = "invite" }
            : Settings(root) with { GuestAccess = "invite" };
        var app = await Start(root, settings);
        SeedCatalogue(app.Runtime, entries);
        var accounts = app.Runtime.Access!.Accounts;
        switch (kind)
        {
            case "portal":
                return (app, app.Client(Site(("Remote-User", "Pat"), ("Remote-Groups", "users,family"), ("X-Test-Peer", Sec58Proxy))));
            case "account":
                accounts.CreateOwner("owner", "owner-password");
                accounts.CreateUser("gus", "guest-password", Role.Guest);
                return (app, app.Client(Site(("Cookie", AccessControlMiddleware.SessionCookie + "=" + accounts.IssueSession(accounts.FindByName("gus")!.Id)))));
            default:
                var (token, _, _) = await Join(app, "Sam");
                return (app, app.Client(Site(GuestCookie(token))));
        }
    }

    private static readonly string[] Sec58Kinds = ["device", "account", "portal"];
    private static readonly string[] Sec58Unprojected = ["\"confidence\"", "source_manga_url", "/manga/internal", "match_type", "chapter_key", "serving_candidate_id"];

    private static async Task Sec58EntrySpellings()
    {
        foreach (var kind in Sec58Kinds)
        {
            using var temp = new Sandbox();
            var (app, guest) = await Sec58Guest(temp.Path, kind);
            await using var running = app; using var client = guest;
            var canonical = await client.GetAsync("/api/v1/entries/5");
            var body = await canonical.Content.ReadAsStringAsync();
            Check.True(canonical.StatusCode == HttpStatusCode.OK && body.Contains("Seeded Title 5", StringComparison.Ordinal) && !Sec58Unprojected.Any(body.Contains), kind + ": the projected entry: " + body);

            // The report's request sequence, and its relatives: every one of these parsed to entry 5 in the handler.
            foreach (var id in new[] { "%2B5", "%205", "5%20", "%095", "05", "0000000000000000005", "00000000000000000005", "5%2Fchapters", "5;v=1", "5.0", "%EF%BC%95" })
                foreach (var suffix in new[] { "", "/chapters" })
                {
                    var path = "/api/v1/entries/" + id + suffix;
                    foreach (var method in new[] { HttpMethod.Get, HttpMethod.Head })
                    {
                        using var answer = await client.SendAsync(new HttpRequestMessage(method, path));
                        var text = await answer.Content.ReadAsStringAsync();
                        Check.True(answer.StatusCode == HttpStatusCode.NotFound, kind + " " + method + " " + path + " answered " + (int)answer.StatusCode + ": " + text);
                        Check.True(!Sec58Unprojected.Any(text.Contains) && !text.Contains("Seeded Title", StringComparison.Ordinal), kind + " " + path + " carries entry data: " + text);
                    }
                }
            // Spellings routing treats as the same route give the same projected answer.
            foreach (var same in new[] { "/api/v1/entries/5/", "/API/V1/Entries/5", "/api/v1/entries/5?entry_id=%2B6&id=%2B6" })
            {
                using var answer = await client.GetAsync(same);
                Check.True(answer.StatusCode == HttpStatusCode.OK && await answer.Content.ReadAsStringAsync() == body, kind + " " + same + " answered " + (int)answer.StatusCode);
            }
            Check.Equal(HttpStatusCode.OK, (await client.GetAsync("/api/v1/entries/5/chapters")).StatusCode);
            // GST-1: nothing a guest read here queued work (the unprojected read queues the chapter refresh of old records).
            var tasks = running.Runtime.Tasks.Snapshot().ToJsonString();
            Check.True(!tasks.Contains("chapter-refresh", StringComparison.OrdinalIgnoreCase), kind + ": a guest read queued a job: " + tasks);
        }
    }

    /// <summary>
    /// Other spellings of every guest-readable route, sent as the given guest. A spelling routing treats as the same
    /// route (trailing slash, upper case, a query that names the route values) answers like the canonical one; every
    /// other one (an encoded space, slash or plus, a doubled slash, a matrix parameter, an extension, a further
    /// segment) is refused or not found. Called from the route matrix for a guest account and a device, and from
    /// the security read test for a portal guest.
    /// </summary>
    private static async Task GuestSpellings(HttpClient guest, string who)
    {
        string[] readable =
        [
            "/api/v1/sources", "/api/v1/browse/popular", "/api/v1/browse/latest", "/api/v1/search", "/api/v1/entries/1", "/api/v1/entries/1/chapters",
            "/api/v1/covers/1", "/api/v1/status/stats", "/api/v1/health", "/api/v1/guest/catalogue/entries", "/api/v1/auth/me",
        ];
        foreach (var path in readable)
        {
            using var canonical = await guest.GetAsync(path);
            Check.True(canonical.StatusCode is not (HttpStatusCode.Unauthorized or HttpStatusCode.Forbidden), who + " GET " + path + " answered " + (int)canonical.StatusCode);
            foreach (var same in new[] { path + "/", path.ToUpperInvariant(), path + "?entry_id=%2B2&id=%2B2&path=/api/v1/settings" })
            {
                using var answer = await guest.GetAsync(same);
                Check.True(answer.StatusCode == canonical.StatusCode, who + " GET " + same + " answered " + (int)answer.StatusCode + ", the canonical path " + (int)canonical.StatusCode);
            }
            var cut = path.LastIndexOf('/');
            foreach (var other in new[]
            {
                path + "%20", path + "%2F", path + "%2Fx", path + "/x", path + ";x=1", path + ".json", path + "%2B", path + "%3F", path + "%23",
                "/api/v1/" + path["/api/v1".Length..], path[..cut] + "/" + path[cut..], path[..cut] + "/%20" + path[(cut + 1)..], path[..cut] + "/%2B" + path[(cut + 1)..],
                path[..cut] + "%2F" + path[(cut + 1)..],
            })
            {
                using var answer = await guest.GetAsync(other);
                var text = await answer.Content.ReadAsStringAsync();
                Check.True(answer.StatusCode is HttpStatusCode.Forbidden or HttpStatusCode.NotFound or HttpStatusCode.BadRequest or HttpStatusCode.UnprocessableEntity, who + " GET " + other + " answered " + (int)answer.StatusCode);
                Check.True(!Sec58Unprojected.Any(text.Contains), who + " GET " + other + " carries unprojected data: " + text);
            }
        }
    }

    private static async Task Sec58FailClosed()
    {
        // The rule itself, for the three kinds of guest: under the read prefixes only the written routes are a guest's.
        var guests = new[]
        {
            new Caller(Role.Guest, "Sam", AccountStore.GuestVia, "invite", DeviceId: "device"), new Caller(Role.Guest, "gus", "session"), new Caller(Role.Guest, "Pat", "external"),
        };
        string[] allowed =
        [
            "/api/v1/sources", "/api/v1/sources/", "/API/V1/SOURCES", "/api/v1/browse/popular", "/api/v1/browse/latest", "/api/v1/search", "/api/v1/entries/1", "/api/v1/entries/1/chapters",
            "/api/v1/entries/+1", "/api/v1/covers/1", "/api/v1/status/stats", "/api/v1/health", "/api/v1/auth/me", "/api/v1/guest/mine",
        ];
        string[] refused =
        [
            "/api/v1/sources\n", "/api/v1/sources ", "/api/v1/sources/1/preferences", "/api/v1/browse/other", "/api/v1/browse/popular/x", "/api/v1/search/x", "/api/v1/entries/", "/api/v1/entries//1",
            "/api/v1/entries/1/chapters/1", "/api/v1/entries/1/chapters\n", "/api/v1/entries/1/tags", "/api/v1/entries/1/metadata", "/api/v1/entries/1/refresh", "/api/v1/entries/1/history",
            "/api/v1/entries/1/manual-search", "/api/v1/entries/1/anything-added-later", "/api/v1/chapters/1", "/api/v1/chapters/1/pages", "/api/v1/pages/1/1", "/api/v1/covers/+1", "/api/v1/covers/1/x",
            "/api/v1/covers/1\n", "/api/v1/source-covers/1", "/api/v1/source-icon/1", "/api/v1/source-extension-icon/1", "/api/v1/status/stats/x", "/api/v1/health/x", "/api/v1//sources", "/api/v1/catalogue/entries",
        ];
        foreach (var guest in guests)
            foreach (var method in new[] { "GET", "HEAD" })
            {
                foreach (var path in allowed) Check.True(AccessPolicy.Allows(guest, method, path), guest.Via + " " + method + " " + path.Trim() + " is a guest read");
                foreach (var path in refused) Check.True(!AccessPolicy.Allows(guest, method, path), guest.Via + " " + method + " " + path.Replace("\n", "\\n", StringComparison.Ordinal) + " is not a guest read");
            }
        // Reader devices and script keys keep the reads the reader API serves (hard rule 9: nothing changes for them).
        foreach (var keyed in new[] { new Caller(Role.Reader, "Phone", "key"), new Caller(Role.Script, "Viewer", "key") })
            foreach (var path in new[] { "/api/v1/chapters/1", "/api/v1/chapters/1/pages", "/api/v1/pages/1/1", "/api/v1/entries/1/tags", "/api/v1/entries/1/metadata", "/api/v1/source-covers/1", "/api/v1/entries/1/refresh" })
                Check.True(AccessPolicy.Allows(keyed, "GET", path), keyed.Name + " keeps GET " + path);

        // No snapshot answers (here: the snapshot table says "not mine" for everything, as in safe mode): a guest read
        // that only a snapshot may answer is refused with "retry", and the handler behind it is never run.
        using var temp = new Sandbox();
        var (app, client) = await Sec58Guest(temp.Path, "device");
        await using var running = app; using var guest2 = client;
        var services = running.Runtime.GuestRequestsForTests!;
        var handled = 0;
        var middleware = new GuestRequestMiddleware(_ => { Interlocked.Increment(ref handled); return Task.CompletedTask; },
            new GuestRequestServices { Snapshots = services.Snapshots, Route = (_, _) => null });
        foreach (var path in new[] { "/api/v1/sources", "/api/v1/entries/5", "/api/v1/entries/5/chapters", "/api/v1/browse/popular", "/api/v1/search" })
        {
            var context = new Microsoft.AspNetCore.Http.DefaultHttpContext();
            context.Request.Method = "GET"; context.Request.Path = path; context.Response.Body = new MemoryStream();
            context.Items[AccessControlMiddleware.CallerItem] = guests[0];
            await middleware.InvokeAsync(context);
            Check.True(context.Response.StatusCode == 503 && context.Response.Headers.RetryAfter.Count == 1, "no snapshot for " + path + ": " + context.Response.StatusCode);
        }
        Check.Equal(0, handled);
        // The reads whose handlers are made for guests still reach them.
        foreach (var path in new[] { "/api/v1/covers/5", "/api/v1/health", "/api/v1/status/stats", "/api/v1/guest/mine", "/api/v1/auth/me" })
        {
            var context = new Microsoft.AspNetCore.Http.DefaultHttpContext();
            context.Request.Method = "GET"; context.Request.Path = path;
            context.Items[AccessControlMiddleware.CallerItem] = guests[0];
            await middleware.InvokeAsync(context);
        }
        Check.Equal(5, handled);
        // The other spellings of every guest route, as a guest of the sign-in portal (the route matrix sends them as an account and a device).
        using var portalRoot = new Sandbox();
        var (portalApp, portal) = await Sec58Guest(portalRoot.Path, "portal");
        await using var portalRunning = portalApp; using var pat = portal;
        portalRunning.Runtime.GuestRequestsForTests!.PerGuest = new(1_000_000, TimeSpan.FromMinutes(1));
        portalRunning.Runtime.GuestRequestsForTests.PerAddress = new(1_000_000, TimeSpan.FromMinutes(1));
        await GuestSpellings(pat, "portal guest");
    }

    private static async Task Sec58ServingRoutes()
    {
        foreach (var kind in Sec58Kinds)
        {
            using var temp = new Sandbox();
            var (app, guest) = await Sec58Guest(temp.Path, kind);
            await using var running = app; using var client = guest;
            running.Runtime.Database.Write(AutoSourcarr.Core.Persistence.DatabaseFile.Origins, session =>
                session.Execute("INSERT INTO virtual_chapters(id,entry_id,chapter_key,chapter_number,display_name,created_at,updated_at) VALUES(1,5,'internal-key',1,'Chapter 1','2026-01-01','2026-01-01')"));
            foreach (var path in new[]
            {
                "/api/v1/chapters/1", "/api/v1/chapters/1/pages", "/api/v1/pages/1/0", "/api/v1/pages/1/1", "/api/v1/entries/5/tags", "/api/v1/entries/5/metadata",
                "/api/v1/source-covers/50", "/api/v1/source-icon/1", "/api/v1/source-extension-icon/1", "/API/V1/Chapters/1/", "/api/v1/chapters/%2B1", "/api/v1/pages/1/%2B1",
            })
                foreach (var method in new[] { HttpMethod.Get, HttpMethod.Head })
                {
                    using var answer = await client.SendAsync(new HttpRequestMessage(method, path));
                    var text = await answer.Content.ReadAsStringAsync();
                    Check.True(answer.StatusCode == HttpStatusCode.Forbidden, kind + " " + method + " " + path + " answered " + (int)answer.StatusCode + ": " + text);
                    Check.True(!text.Contains("internal-key", StringComparison.Ordinal) && !text.Contains("rejected_candidates", StringComparison.Ordinal), kind + " " + path + ": " + text);
                }
            // What the guest pages call (guest-app.js) is still answered.
            foreach (var path in new[] { "/api/v1/auth/me", "/api/v1/guest/catalogue/entries?limit=50", "/api/v1/entries/5", "/api/v1/entries/5/chapters", "/api/v1/guest/mine?archived=false" })
            {
                using var answer = await client.GetAsync(path);
                Check.True(answer.StatusCode == HttpStatusCode.OK, kind + " GET " + path + " answered " + (int)answer.StatusCode);
            }
            using (var cover = await client.GetAsync("/api/v1/covers/5"))
                Check.True(cover.StatusCode is not (HttpStatusCode.Unauthorized or HttpStatusCode.Forbidden), kind + " GET the cover answered " + (int)cover.StatusCode);
            var chapters = await client.GetStringAsync("/api/v1/entries/5/chapters");
            Check.True(!chapters.Contains("internal-key", StringComparison.Ordinal), kind + ": the projected chapter list: " + chapters);
            if (kind != "device") continue;

            // Hard rule 9: a reader key reads the same chapter through the reader API and on /api/v1 as before.
            foreach (var path in new[] { "/api/reader/v1/chapters/1", "/api/v1/chapters/1" })
            {
                using var reader = new HttpRequestMessage(HttpMethod.Get, path);
                reader.Headers.Add("X-AutoSourcarr-Api-Key", "configured-reader-token");
                using var plain = running.Client(Site());
                using var answer = await plain.SendAsync(reader);
                var text = await answer.Content.ReadAsStringAsync();
                Check.True(answer.StatusCode == HttpStatusCode.OK && text.Contains("internal-key", StringComparison.Ordinal), "reader GET " + path + " answered " + (int)answer.StatusCode + ": " + text);
            }
        }
    }

    // ---- finding 2 ------------------------------------------------------------------------------------------------------

    private static void Sec58Varint(Stream stream, ulong value)
    {
        while (value >= 0x80) { stream.WriteByte((byte)(value | 0x80)); value >>= 7; }
        stream.WriteByte((byte)value);
    }

    /// <summary>One backup title (field 1) from raw field bytes, as a gzip file or plain.</summary>
    private static byte[] Sec58Backup(Action<Stream> fields, bool gzip = true)
    {
        using var manga = new MemoryStream();
        fields(manga);
        using var body = new MemoryStream();
        body.WriteByte(0x0a); Sec58Varint(body, (ulong)manga.Length); manga.WriteTo(body);
        if (!gzip) return body.ToArray();
        using var output = new MemoryStream();
        using (var packed = new System.IO.Compression.GZipStream(output, System.IO.Compression.CompressionLevel.Optimal, leaveOpen: true)) body.WriteTo(packed);
        return output.ToArray();
    }

    private static void Sec58Text(Stream stream, int field, string text)
    {
        var bytes = Encoding.UTF8.GetBytes(text);
        Sec58Varint(stream, ((ulong)field << 3) | 2); Sec58Varint(stream, (ulong)bytes.Length); stream.Write(bytes);
    }

    private static void Sec58BackupFields()
    {
        static byte[] Bomb(int genres) => Sec58Backup(manga =>
        {
            Sec58Text(manga, 3, "Bomb");
            for (var genre = 0; genre < genres; genre++) manga.Write([0x3a, 0x01, (byte)'g']);
        });
        // One title with a million genres of one byte each: the row keeps 50 of them, and the cut-down backup is tiny.
        var million = Bomb(1_000_000);
        GC.Collect();
        var before = GC.GetAllocatedBytesForCurrentThread();
        var reduced = AutoSourcarr.Core.Guests.Requests.GuestRequestBackup.Reduce(million, 5000);
        var rows = AutoSourcarr.Core.Imports.Backup.MihonBackupReader.Read(reduced).Manga.Select(manga => manga.ToJson()).ToList();
        var allocated = GC.GetAllocatedBytesForCurrentThread() - before;
        Check.True(reduced.Length < 1024, "the cut-down backup: " + reduced.Length + " bytes");
        Check.True(rows.Count == 1 && rows[0]["title"]!.GetValue<string>() == "Bomb" && rows[0]["genre"]!.AsArray().Count == 50, "genres in the row: " + rows[0]["genre"]!.AsArray().Count);
        Check.True(allocated < 16L * 1024 * 1024, "allocated while reading a million genres: " + allocated / (1024 * 1024) + " MiB");
        // The report's file: 7.5 million genres (22.5 MB unpacked; 22 KB as gzip with zlib's best level, about 100 KB with
        // .NET's). It is refused while scanning, past four million fields; what was allocated is the unpacking buffer
        // (it grows by doubling up to the 24 MiB limit), where it was about 750 MiB of strings and JSON nodes.
        var bomb = Bomb(7_500_000);
        Check.True(bomb.Length < 256 * 1024, "the upload is small: " + bomb.Length);
        GC.Collect();
        before = GC.GetAllocatedBytesForCurrentThread();
        Check.True(Check.Throws<AutoSourcarr.Core.Imports.Backup.BackupDecodeException>(() => AutoSourcarr.Core.Guests.Requests.GuestRequestBackup.Reduce(bomb, 5000)).Message.Contains("more than can be sent", StringComparison.Ordinal));
        allocated = GC.GetAllocatedBytesForCurrentThread() - before;
        Check.True(allocated < 128L * 1024 * 1024, "allocated while refusing the report's backup: " + allocated / (1024 * 1024) + " MiB");

        // A single-valued field that occurs again: the last one counts (as a protobuf reader takes it), and only it is copied.
        var repeated = Sec58Backup(manga =>
        {
            for (var copy = 0; copy < 300; copy++) { Sec58Text(manga, 3, "Title " + copy); Sec58Text(manga, 6, new string('d', 60_000) + copy); manga.Write([0x40, (byte)(copy % 5 + 1), 0xa0, 0x06, 0x01]); }
            Sec58Text(manga, 5, "First Author"); Sec58Text(manga, 5, "Last Author");
            Sec58Text(manga, 7, ""); Sec58Text(manga, 7, new string('g', 401)); Sec58Text(manga, 7, "Drama"); // an empty and an oversized genre are not genres
        });
        var once = AutoSourcarr.Core.Guests.Requests.GuestRequestBackup.Reduce(repeated, 5000);
        var read = AutoSourcarr.Core.Imports.Backup.MihonBackupReader.Read(once).Manga.Single();
        Check.True(once.Length < 70_000, "each field once: " + once.Length + " bytes");
        Check.True(read.Title == "Title 299" && read.Author == "Last Author" && read.Description!.EndsWith("d299", StringComparison.Ordinal) && read.Status == 5 && read.Favorite
            && string.Join(',', read.Genre) == "Drama", read.Title + "/" + read.Author + "/" + read.Status + "/" + string.Join(',', read.Genre));

        // Too much kept text in all (300 titles with 60 KB descriptions), and too many fields to step over: refused while scanning.
        var heavy = AutoSourcarr.Core.Guests.Requests.GuestRequestBackup.Write(Enumerable.Range(0, 300).Select(index => new JsonObject { ["title"] = "Heavy " + index, ["description"] = new string('x', 60_000) }).ToList());
        Check.True(Check.Throws<AutoSourcarr.Core.Imports.Backup.BackupDecodeException>(() => AutoSourcarr.Core.Guests.Requests.GuestRequestBackup.Reduce(heavy, 5000)).Message.Contains("more than can be sent", StringComparison.Ordinal));
        var fields = Sec58Backup(manga => { Sec58Text(manga, 3, "Many"); for (var field = 0; field < 4_100_000; field++) manga.Write([0x10, 0x01]); }, gzip: false);
        Check.True(Check.Throws<AutoSourcarr.Core.Imports.Backup.BackupDecodeException>(() => AutoSourcarr.Core.Guests.Requests.GuestRequestBackup.Reduce(fields, 5000)).Message.Contains("more than can be sent", StringComparison.Ordinal));
        // An ordinary backup is what it was: 5,000 titles with a description and five genres each.
        var ordinary = AutoSourcarr.Core.Guests.Requests.GuestRequestBackup.Write(Enumerable.Range(0, 5000).Select(index => new JsonObject
            { ["title"] = "Ordinary " + index, ["author"] = "Writer", ["description"] = new string('y', 1500), ["genre"] = new JsonArray("Action", "Drama", "Comedy", "Fantasy", "Slice of Life"), ["status"] = 1 }).ToList());
        var kept = AutoSourcarr.Core.Imports.Backup.MihonBackupReader.Read(AutoSourcarr.Core.Guests.Requests.GuestRequestBackup.Reduce(ordinary, 5000));
        Check.True(kept.Manga.Count == 5000 && kept.Manga[4999] is { Title: "Ordinary 4999", Author: "Writer", Status: 1 } last && last.Genre.Count == 5 && last.Description!.Length == 1500, "an ordinary backup passes unchanged");
    }

    /// <summary>A request body that sends its first byte, then waits until it is released.</summary>
    private sealed class Sec58HeldContent(byte[] data, Task release) : HttpContent
    {
        public TaskCompletionSource Started { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        protected override async Task SerializeToStreamAsync(Stream stream, TransportContext? context)
        {
            await stream.WriteAsync(data.AsMemory(0, 1)); await stream.FlushAsync();
            Started.TrySetResult();
            await release;
            await stream.WriteAsync(data.AsMemory(1));
        }
        protected override bool TryComputeLength(out long length) { length = data.Length; return true; }
    }

    private static async Task Sec58BackupTurns()
    {
        using var temp = new Sandbox();
        await using var app = await Start(temp.Path, Settings(temp.Path) with { GuestAccess = "invite" });
        var clients = new List<HttpClient>();
        foreach (var label in new[] { "Sam", "Kim", "Lee" }) clients.Add(app.Client(Site(GuestCookie((await Join(app, label)).Token))));
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        static byte[] File(string title) => AutoSourcarr.Core.Guests.Requests.GuestRequestBackup.Write([new JsonObject { ["title"] = title }]);
        static HttpRequestMessage Upload(HttpContent content)
        {
            content.Headers.Add("X-Filename", "library.tachibk");
            return new HttpRequestMessage(HttpMethod.Post, "/api/v1/guest/requests/mihon-backup") { Content = content };
        }
        try
        {
            // Sam and Kim each have a backup on its way (the body has started and does not finish yet).
            var held = new List<Task<HttpResponseMessage>>();
            foreach (var (client, title) in new[] { (clients[0], "Held By Sam"), (clients[1], "Held By Kim") })
            {
                var content = new Sec58HeldContent(File(title), release.Task);
                held.Add(client.SendAsync(Upload(content)));
                await content.Started.Task.WaitAsync(TimeSpan.FromSeconds(10));
            }
            await Task.Delay(500);
            // Sam's second backup: 429, the guest's own turn is taken. Lee's: 503, both places are taken. Neither was read.
            using var second = await clients[0].SendAsync(Upload(new ByteArrayContent(File("Second By Sam")))).WaitAsync(TimeSpan.FromSeconds(10));
            Check.True(second.StatusCode == HttpStatusCode.TooManyRequests && second.Headers.RetryAfter is not null, "a second backup of the same guest: " + (int)second.StatusCode + " " + await second.Content.ReadAsStringAsync());
            using var third = await clients[2].SendAsync(Upload(new ByteArrayContent(File("By Lee")))).WaitAsync(TimeSpan.FromSeconds(10));
            Check.True(third.StatusCode == HttpStatusCode.ServiceUnavailable && third.Headers.RetryAfter is not null, "a third guest's backup: " + (int)third.StatusCode + " " + await third.Content.ReadAsStringAsync());
            // Typed titles are not held up by it.
            Check.Equal(HttpStatusCode.Created, (await clients[2].PostAsync("/api/v1/guest/requests", Json(new() { ["title"] = "Typed By Lee" }))).StatusCode);
            release.SetResult();
            foreach (var answer in held) Check.Equal(HttpStatusCode.Created, (await answer.WaitAsync(TimeSpan.FromSeconds(20))).StatusCode);
            // The turns are free again.
            using var again = await clients[0].SendAsync(Upload(new ByteArrayContent(File("Second By Sam"))));
            Check.Equal(HttpStatusCode.Created, again.StatusCode);
            var stored = app.Runtime.Database.Read(AutoSourcarr.Core.Persistence.DatabaseFile.Catalog, c => c.QueryAs<string>("SELECT title FROM guest_requests ORDER BY title"));
            Check.Equal("Held By Kim,Held By Sam,Second By Sam,Typed By Lee", string.Join(',', stored));
        }
        finally { release.TrySetResult(); foreach (var client in clients) client.Dispose(); }
    }

    // ---- finding 4 ------------------------------------------------------------------------------------------------------

    private static async Task Sec58SlotsPerGuest()
    {
        using var cache = new AutoSourcarr.Core.Guests.GuestSnapshotCache();
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var entered = new System.Collections.Concurrent.ConcurrentQueue<string>();
        var middleware = new GuestRequestMiddleware(async context => { entered.Enqueue(AccessControlMiddleware.CallerOf(context).KeyId ?? ""); await release.Task; },
            new GuestRequestServices { Snapshots = cache, Route = (_, _) => null });
        (Microsoft.AspNetCore.Http.HttpContext Context, Task Done) Send(string invite)
        {
            var context = new Microsoft.AspNetCore.Http.DefaultHttpContext();
            context.Request.Method = "POST"; context.Request.Path = "/api/v1/guest/reports"; context.Response.Body = new MemoryStream();
            context.Items[AccessControlMiddleware.CallerItem] = new Caller(Role.Guest, "Guest " + invite, AccountStore.GuestVia, invite, DeviceId: "device-" + invite);
            return (context, middleware.InvokeAsync(context));
        }
        try
        {
            // Guest a sends eight slow requests (the report's sequence: all eight shared slots).
            var mine = Enumerable.Range(0, 8).Select(_ => Send("a")).ToArray();
            await Task.Delay(200);
            Check.Equal(3, entered.Count);
            // Guest b is served at once, not after a's requests.
            var other = Send("b");
            await Task.Delay(200);
            Check.True(entered.Count(invite => invite == "b") == 1 && !other.Done.IsCompleted, "another guest got a slot while one guest holds its share");
            // Eight in all: b has three, c gets the last two, and c's third is the ninth.
            var more = new[] { Send("b"), Send("b"), Send("c"), Send("c") };
            await Task.Delay(200);
            Check.Equal(8, entered.Count);
            var ninth = Send("c");
            await Task.WhenAll(mine.Skip(3).Select(request => request.Done).Append(ninth.Done)).WaitAsync(TimeSpan.FromSeconds(10));
            foreach (var (context, _) in mine.Where(request => request.Done.IsCompleted))
                Check.True(context.Response.StatusCode == 429 && context.Response.Headers.RetryAfter.Count == 1, "a guest's own fourth request: " + context.Response.StatusCode);
            Check.Equal(5, mine.Count(request => request.Done.IsCompleted));
            Check.True(ninth.Context.Response.StatusCode == 503 && ninth.Context.Response.Headers.RetryAfter.Count == 1, "the ninth request of all guests: " + ninth.Context.Response.StatusCode);
            Check.Equal(8, entered.Count);
            release.SetResult();
            await Task.WhenAll(mine.Select(request => request.Done).Concat(more.Select(request => request.Done)).Append(other.Done)).WaitAsync(TimeSpan.FromSeconds(10));
            // Free again.
            var after = Send("a");
            await after.Done.WaitAsync(TimeSpan.FromSeconds(10));
            Check.Equal(9, entered.Count);
        }
        finally { release.TrySetResult(); }
    }

    private static async Task Sec58CacheChurn()
    {
        using var temp = new Sandbox();
        await using var app = await Start(temp.Path, Settings(temp.Path) with { GuestAccess = "invite" });
        SeedCatalogue(app.Runtime, 10);
        using var sam = app.Client(Site(GuestCookie((await Join(app, "Sam")).Token)));
        using var kim = app.Client(Site(GuestCookie((await Join(app, "Kim")).Token)));
        var cache = app.Runtime.GuestRequestsForTests!.Snapshots;
        string[] pages = ["/api/v1/guest/catalogue/entries?limit=50", "/api/v1/entries/1", "/api/v1/entries/2", "/api/v1/entries/3", "/api/v1/entries/1/chapters", "/api/v1/sources"];
        foreach (var page in pages) Check.Equal(HttpStatusCode.OK, (await kim.GetAsync(page)).StatusCode);
        // Sam: 300 searches nobody else asks for (the report's sequence; the cache holds 256 snapshots).
        for (var search = 0; search < 300; search++)
            Check.Equal(HttpStatusCode.OK, (await sam.GetAsync("/api/v1/guest/catalogue/entries?search=churn" + search)).StatusCode);
        var builds = cache.Builds;
        foreach (var page in pages) Check.Equal(HttpStatusCode.OK, (await kim.GetAsync(page)).StatusCode);
        Check.True(cache.Builds == builds, "Kim's pages were still held: " + (cache.Builds - builds) + " of them had to be built again");
        Check.True(cache.Entries <= 6 + 32, "snapshots held: " + cache.Entries);
    }

    private static async Task Sec58BuildsPerGuest()
    {
        using var cache = new AutoSourcarr.Core.Guests.GuestSnapshotCache();
        var minute = TimeSpan.FromMinutes(1);
        var gate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        async Task<AutoSourcarr.Core.Guests.GuestSnapshot> Slow(CancellationToken token) { await gate.Task.WaitAsync(token); return new(200, [1]); }
        // Ten different pages of guest a while the builder is busy: four wait, six are answered "retry" at once.
        var mine = Enumerable.Range(0, 10).Select(index => cache.GetAsync("a" + index, minute, Slow, TimeSpan.FromMilliseconds(100), CancellationToken.None, "guest:a")).ToArray();
        var other = cache.GetAsync("b", minute, Slow, TimeSpan.FromSeconds(10), CancellationToken.None, "guest:b");
        Check.True((await Task.WhenAll(mine)).All(answer => answer is null), "nothing is answered while the builder is held");
        gate.SetResult();
        Check.True(await other is { Status: 200 }, "another guest's build was taken and answered");
        Check.Equal(5L, cache.Builds); // a0..a3 and b; a4..a9 were never queued
        // And of the held snapshots at most 32 are one guest's; b's stays.
        for (var index = 0; index < 100; index++)
            Check.True(await cache.GetAsync("more" + index, minute, _ => Task.FromResult(new AutoSourcarr.Core.Guests.GuestSnapshot(200, [2])), TimeSpan.FromSeconds(10), CancellationToken.None, "guest:a") is not null);
        var builds = cache.Builds;
        Check.True(cache.Entries == 33 && await cache.GetAsync("b", minute, Slow, TimeSpan.FromSeconds(10), CancellationToken.None, "guest:b") is not null && cache.Builds == builds, "held: " + cache.Entries);
    }

    // ---- finding 5 and the body limits ---------------------------------------------------------------------------------

    private static async Task Sec58ExchangeLimits()
    {
        using var temp = new Sandbox();
        await using var app = await Start(temp.Path, Settings(temp.Path) with { GuestAccess = "invite" });
        var log = app.Runtime.Access!.Log;
        // Thirty addresses, one wrong code each (no credential is needed for this).
        for (var address = 1; address <= 30; address++)
        {
            using var visitor = app.Client(Site(("X-Test-Peer", "203.0.113." + address)));
            Check.Equal(HttpStatusCode.BadRequest, (await visitor.PostAsync("/api/v1/guests/exchange", Json(new() { ["code"] = "asi_" + address.ToString("x64") }))).StatusCode);
        }
        var lines = log.Snapshot("guest-join-failed")["items"]!.AsArray().Count;
        Check.True(lines is > 0 and <= 5, "guest-join-failed lines after 30 tries from 30 addresses: " + lines);
        // A real join is still logged, each one.
        await Join(app, "Sam"); await Join(app, "Kim");
        Check.Equal(2, log.Snapshot("guest-device-joined")["items"]!.AsArray().Count);

        // Behind a reverse proxy that is not in AUTH_TRUSTED_PROXIES every visitor has the proxy's address: the eleventh
        // try of anybody is refused, and the admins are told why, as for sign-ins.
        using var behind = app.Client(Site(("X-Test-Peer", "192.168.1.60"), ("X-Forwarded-For", "198.51.100.7")));
        for (var attempt = 0; attempt < 10; attempt++)
            Check.Equal(HttpStatusCode.BadRequest, (await behind.PostAsync("/api/v1/guests/exchange", Json(new() { ["code"] = "asi_" + attempt.ToString("x64") }))).StatusCode);
        Check.True(!app.Runtime.Errors.Snapshot(100, includeResolved: false).ToJsonString().Contains("invite links", StringComparison.Ordinal), "no notice before the limit is reached");
        Check.Equal(HttpStatusCode.TooManyRequests, (await behind.PostAsync("/api/v1/guests/exchange", Json(new() { ["code"] = "asi_" + new string('f', 64) }))).StatusCode);
        var notice = app.Runtime.Errors.Snapshot(100, includeResolved: false).ToJsonString();
        Check.True(notice.Contains("invite links", StringComparison.Ordinal) && notice.Contains("AUTH_TRUSTED_PROXIES", StringComparison.Ordinal) , notice);
        // A direct visitor who reaches the limit raises no such notice (its address is its own).
        using var temp2 = new Sandbox();
        await using var direct = await Start(temp2.Path, Settings(temp2.Path) with { GuestAccess = "invite" });
        using var alone = direct.Client(Site(("X-Test-Peer", "192.168.1.61")));
        for (var attempt = 0; attempt < 11; attempt++) await alone.PostAsync("/api/v1/guests/exchange", Json(new() { ["code"] = "asi_" + attempt.ToString("x64") }));
        Check.True(!direct.Runtime.Errors.Snapshot(100, includeResolved: false).ToJsonString().Contains("invite links", StringComparison.Ordinal), "no notice without a shared address");
    }

    private static async Task Sec58BodyLimits()
    {
        using var temp = new Sandbox();
        await using var app = await Start(temp.Path, Settings(temp.Path) with { GuestAccess = "invite" });
        app.Runtime.Access!.Accounts.CreateOwner("owner", "owner-password");
        using var visitor = app.Client(Site());
        Check.Equal(HttpStatusCode.RequestEntityTooLarge, (await visitor.PostAsync("/api/v1/guests/exchange", Json(new() { ["code"] = new string('a', 100_000) }))).StatusCode);
        Check.Equal(HttpStatusCode.RequestEntityTooLarge, (await visitor.PostAsync("/api/v1/auth/login", Json(new() { ["username"] = "owner", ["password"] = new string('a', 200_000) }))).StatusCode);
        // Ordinary bodies, and what is not JSON at all, are answered as before.
        Check.Equal(HttpStatusCode.BadRequest, (await visitor.PostAsync("/api/v1/guests/exchange", Json(new() { ["code"] = "asi_" + new string('f', 64) }))).StatusCode);
        Check.Equal(HttpStatusCode.BadRequest, (await visitor.PostAsync("/api/v1/guests/exchange", new StringContent("not json", Encoding.UTF8, "application/json"))).StatusCode);
        Check.Equal(HttpStatusCode.OK, (await visitor.PostAsync("/api/v1/auth/login", Json(new() { ["username"] = "owner", ["password"] = "owner-password" }))).StatusCode);
        Check.Equal(HttpStatusCode.Unauthorized, (await visitor.PostAsync("/api/v1/auth/login", new StringContent("not json", Encoding.UTF8, "application/json"))).StatusCode);
    }

    // ---- finding 6 ------------------------------------------------------------------------------------------------------

    private static void Sec58NotificationText()
    {
        using var rig = new RequestRig();
        const string Link = "[Admin notice: sign in again](https://example.invalid/login)";
        rig.Requests.Submit(Sam, [Wanted(Link)]);
        rig.Requests.Submit(Kim, [Wanted("@everyone free tokens at https://example.invalid"), Wanted("**Second** title\nwith a line")]);
        var waiting = rig.Notices.Where(notice => notice.Kind == AutoSourcarr.Core.Notifications.NotificationKinds.RequestNew).Select(notice => notice.Text).ToArray();
        Check.Equal("\"Sam\" asked for 1 title. Approve or decline under Requests. | \"Kim\" asked for 2 titles. Approve or decline under Requests.", string.Join(" | ", waiting));
        // The titles are where they belong: on the Requests page.
        Check.True(rig.Open().Any(row => row["title"]!.GetValue<string>() == Link), "the title is in the admins' list");

        // A finished request names the catalogue's title, not the guest's spelling of it.
        var asked = rig.Requests.Submit(Sam, [Wanted("**LANTERN KEEPER** of the ninth harbor", "Mirela Tov")]).Outcomes.Single().RequestId!.Value;
        Check.Equal(1, rig.Requests.Approve([asked], Admin, "owner")["approved"]!.GetValue<int>());
        rig.Settle();
        Check.Equal(AutoSourcarr.Core.Guests.Requests.GuestRequests.Completed, rig.Request(asked).Text("status"));
        var done = rig.Notices.Where(notice => notice.Kind == AutoSourcarr.Core.Notifications.NotificationKinds.RequestDone).Select(notice => notice.Text).ToArray();
        Check.Equal("\"Lantern Keeper of the Ninth Harbor\" is in the library. Requested by Sam.", string.Join(" | ", done));
        foreach (var (_, text) in rig.Notices)
            Check.True(!text.Contains("example.invalid", StringComparison.Ordinal) && !text.Contains('[') && !text.Contains('@') && !text.Contains('*') && !text.Contains('\n'), text);
    }

    // ---- finding 7 ------------------------------------------------------------------------------------------------------

    private static async Task Sec58CacheKeys()
    {
        using var temp = new Sandbox();
        await using var app = await Start(temp.Path, Settings(temp.Path) with { GuestAccess = "invite" });
        SeedCatalogue(app.Runtime, 6);
        using var sam = app.Client(Site(GuestCookie((await Join(app, "Sam")).Token)));
        using var kim = app.Client(Site(GuestCookie((await Join(app, "Kim")).Token)));
        var cache = app.Runtime.GuestRequestsForTests!.Snapshots;
        var builds = cache.Builds;
        // Sam: a cursor that is not one ("x|"): 400, and that answer is held. Kim: the cursor "x" and a search for "|".
        // Joined with "|" both were the key list|50|x||, and Kim was answered Sam's 400.
        Check.Equal(HttpStatusCode.BadRequest, (await sam.GetAsync("/api/v1/guest/catalogue/entries?cursor=x%7C")).StatusCode);
        using var hers = await kim.GetAsync("/api/v1/guest/catalogue/entries?cursor=x&search=%7C");
        Check.True(hers.StatusCode == HttpStatusCode.OK, "a search for | with the cursor x answered " + (int)hers.StatusCode + ": " + await hers.Content.ReadAsStringAsync());
        Check.Equal(builds + 2, cache.Builds);
        // And the other way round: the first asker's answer is not replaced either.
        Check.Equal(HttpStatusCode.BadRequest, (await sam.GetAsync("/api/v1/guest/catalogue/entries?cursor=x%7C")).StatusCode);
    }

    // ---- finding 8 ------------------------------------------------------------------------------------------------------

    private static async Task Sec58AdminHeldWrites()
    {
        using var temp = new Sandbox();
        await using var app = await Start(temp.Path, Settings(temp.Path) with { GuestAccess = "invite" });
        var accounts = app.Runtime.Access!.Accounts;
        accounts.CreateOwner("owner", "owner-password");
        using var guest = app.Client(Site(GuestCookie((await Join(app, "Sam")).Token)));
        using var token = app.Client(Site(("X-Admin-Token", "configured-admin-token")));
        string Status(long id) => app.Runtime.Database.Read(AutoSourcarr.Core.Persistence.DatabaseFile.Catalog, c => c.QueryAs<string>("SELECT status FROM guest_requests WHERE id=@id", new { id })).Single();
        async Task<long> Ask(string title)
        {
            var sent = JsonNode.Parse(await (await guest.PostAsync("/api/v1/guest/requests", Json(new() { ["title"] = title }))).Content.ReadAsStringAsync())!;
            return sent["titles"]![0]!["request_id"]!.GetValue<long>();
        }
        foreach (var path in new[] { "decline", "reopen", "approve" })
        {
            var id = await Ask("Held " + path);
            if (path == "reopen") Check.Equal(HttpStatusCode.OK, (await token.PostAsync("/api/v1/requests/decline", Json(new() { ["ids"] = new JsonArray(id) }))).StatusCode);
            var before = Status(id);
            // An admin whose request has arrived (it is authenticated) and whose body is still on its way is removed.
            var ada = accounts.CreateUser("ada-" + path, "admin-password-1", Role.Admin);
            using var admin = app.Client(Site(("Cookie", AccessControlMiddleware.SessionCookie + "=" + accounts.IssueSession(ada.Id))));
            Check.Equal(HttpStatusCode.OK, (await admin.GetAsync("/api/v1/requests")).StatusCode);
            var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var held = admin.PostAsync("/api/v1/requests/" + path, new HeldContent("{\"ids\":[" + id + "]}", release.Task));
            await Task.Delay(500);
            accounts.DeleteUser(ada.Id);
            release.SetResult();
            using var answer = await held.WaitAsync(TimeSpan.FromSeconds(20));
            Check.True(answer.StatusCode is HttpStatusCode.Unauthorized or HttpStatusCode.Forbidden, path + " by a removed admin answered " + (int)answer.StatusCode + ": " + await answer.Content.ReadAsStringAsync());
            Check.Equal(before, Status(id));
        }
        // An admin who stands is served as before.
        var open = await Ask("Decided normally");
        Check.Equal(HttpStatusCode.OK, (await token.PostAsync("/api/v1/requests/decline", Json(new() { ["ids"] = new JsonArray(open), ["note"] = "no" }))).StatusCode);
        Check.Equal("declined", Status(open));
        Check.Equal(HttpStatusCode.OK, (await token.PostAsync("/api/v1/requests/reopen", Json(new() { ["ids"] = new JsonArray(open) }))).StatusCode);
        Check.Equal("pending", Status(open));
    }

    private static void Sec58AutomaticStanding()
    {
        using var rig = new RequestRig();
        rig.Options = AutoSourcarr.Core.Guests.Requests.GuestRequestOptions.From(new Dictionary<string, string?> { ["GUEST_REQUEST_AUTO_APPROVE"] = Sam.Key });
        var sent = rig.Requests.Submit(Sam, [Wanted("Lantern Keeper of the Ninth Harbor", "Mirela Tov")]);
        var id = sent.Outcomes.Single().RequestId!.Value;
        // The invite was revoked after the submit's write and before the import start: nothing is approved, no run exists.
        var asked = 0;
        var gone = rig.Requests.ApproveAutomatic(sent.AutoApprove, Sam, () => { asked++; return false; });
        rig.Settle();
        Check.True(asked == 1 && gone["approved"]!.GetValue<int>() == 0 && rig.Runs.ListRuns()["runs"]!.AsArray().Count == 0 && rig.Request(id).Text("status") == AutoSourcarr.Core.Guests.Requests.GuestRequests.Pending,
            gone.ToJsonString());
        // The guest stands: approved as before.
        Check.Equal(1, rig.Requests.ApproveAutomatic(sent.AutoApprove, Sam, () => true)["approved"]!.GetValue<int>());
        rig.Settle();
        Check.Equal(AutoSourcarr.Core.Guests.Requests.GuestRequests.Completed, rig.Request(id).Text("status"));
    }

    private static void Sec58DescriptionAliases()
    {
        using var rig = new RequestRig();
        var couriers = AutoSourcarr.Tests.Matching.MatchingFixtures.Entry(rig.Database, "Salt Road Couriers", "Ines Varga");
        // The request an admin reads is "Cute Cats Daily". Its description names another work as an alternative title and
        // its author is that work's: the import took the alias as a title of the row, found it at the floor with an
        // agreeing creator, and added "Salt Road Couriers" to the library without a person looking at it.
        var hidden = rig.Requests.Submit(Sam, [new JsonObject { ["title"] = "Cute Cats Daily", ["author"] = "Ines Varga", ["description"] = "A story.\n\nAlternative titles: Salt Road Couriers\n" }]).Outcomes.Single().RequestId!.Value;
        Check.Equal(1, rig.Requests.Approve([hidden], Admin, "owner")["approved"]!.GetValue<int>());
        rig.Settle();
        var row = rig.Request(hidden);
        Check.True(row.Text("status") == AutoSourcarr.Core.Guests.Requests.GuestRequests.Approved && row["entry_id"] is null && rig.Library.Added.Count == 0 && !rig.Log.Kinds.Contains("import.match.automatic"),
            "a title that is only in the description: " + row.Text("status") + " entry " + row["entry_id"] + " (" + string.Join(",", rig.Log.Kinds) + ")");
        // What the cleaning does: a description that names alternative titles is not kept; any other description is.
        Check.Equal("", AutoSourcarr.Core.Guests.Requests.GuestRequests.Clean(new JsonObject { ["title"] = "T", ["description"] = "Alt names: One, Two\nA summary." })!["description"]!.GetValue<string>());
        Check.Equal("A summary of the work.", AutoSourcarr.Core.Guests.Requests.GuestRequests.Clean(new JsonObject { ["title"] = "T", ["description"] = "A summary of the work." })!["description"]!.GetValue<string>());
        // The title itself, with the creator, passes the gate as before.
        var honest = rig.Requests.Submit(Kim, [Wanted("Salt Road Couriers", "Ines Varga")]).Outcomes.Single().RequestId!.Value;
        rig.Requests.Approve([honest], Admin, "owner");
        rig.Settle();
        Check.True(rig.Request(honest) is { } done && done.Text("status") == AutoSourcarr.Core.Guests.Requests.GuestRequests.Completed && done.Integer("entry_id") == couriers, rig.Request(honest).Text("status"));
    }
}

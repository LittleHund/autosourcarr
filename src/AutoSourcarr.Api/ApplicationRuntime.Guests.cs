using System.Globalization;
using System.Text;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using AutoSourcarr.Api.Endpoints;
using AutoSourcarr.Api.Http;
using AutoSourcarr.Api.Security;
using AutoSourcarr.Core.Accounts;
using AutoSourcarr.Core.Guests;
using AutoSourcarr.Core.Reader;
using AutoSourcarr.Core.Settings;
using Microsoft.AspNetCore.Http;

namespace AutoSourcarr.Api;

/// <summary>
/// 0.6.2 (GST-1, GST-2, PERF-11): guest access by invite and the cached guest reads. Built once before the HTTP
/// pipeline (<see cref="OpenGuests"/>): the guest settings as they are in force, what a start does to the stored
/// invites and device tokens, the snapshot cache with its event reader, and the table of guest reads that are
/// answered from snapshots.
/// </summary>
internal sealed partial class ApplicationRuntime
{
    private GuestSnapshotCache? _guestSnapshots;
    private GuestRequestServices? _guestRequests;
    private (long At, GuestOptions Options)? _guestOptions;
    private readonly object _guestOptionsGate = new();
    private long _guestOptionsVersion;

    /// <summary>The change events after which a guest snapshot is rebuilt (entries, records and chapters; the library; the source list; merges).</summary>
    internal static readonly IReadOnlySet<string> GuestSnapshotTopics = new HashSet<string>(StringComparer.Ordinal) { "catalogue", "library", "sources", "duplicates", "imports" };

    /// <summary>For the tests and the benchmark hook: the running cache and limits.</summary>
    internal GuestRequestServices? GuestRequestsForTests => _guestRequests;

    /// <summary>GUEST_ACCESS and GUEST_TOKEN_IDLE_DAYS as saved (a change applies without a restart), read at most every five
    /// seconds; a save through the app drops the remembered value in the same step (GuestsV1Endpoints.SettingsSaved).</summary>
    /// <remarks>A value read before a save is never remembered after it: a reader that started before
    /// <see cref="GuestOptionsChanged"/> and finishes after it does not store what it read. Otherwise "invite" could
    /// stay remembered for five seconds after the owner switched guest access off, and an invite made in that time
    /// would outlive the switch. Every decision about a guest credential asks under the account lock, which the save
    /// holds, so such a decision sees the settings entirely before or entirely after the save.</remarks>
    internal GuestOptions GuestOptionsNow()
    {
        long version;
        lock (_guestOptionsGate)
        {
            if (_guestOptions is { } cached && Environment.TickCount64 - cached.At is >= 0 and < 5000) return cached.Options;
            version = _guestOptionsVersion;
        }
        var options = new GuestOptions(Settings.GuestAccess == GuestOptions.ModeInvite, Math.Clamp(Settings.GuestTokenIdleDays, GuestOptions.MinimumIdleDays, GuestOptions.MaximumIdleDays));
        try { if (_apiV1 is { } api) options = GuestOptions.From(api.Editor.Effective()); }
        // Settings that cannot be read give nobody guest access (fail closed) until they can be read again.
        catch (Exception error) when (error is ConfigurationException or IOException or UnauthorizedAccessException) { options = GuestOptions.Off; }
        lock (_guestOptionsGate)
            if (version == _guestOptionsVersion) _guestOptions = (Environment.TickCount64, options);
        return options;
    }

    private void GuestOptionsChanged()
    {
        lock (_guestOptionsGate) { _guestOptionsVersion++; _guestOptions = null; }
    }

    /// <summary>Called once, before the HTTP pipeline is built (normal start and safe mode).</summary>
    private GuestRequestServices? OpenGuests()
    {
        if (_access is not { } access || _apiV1 is not { } api) return null;
        access.Accounts.GuestPolicy = GuestOptionsNow;
        // What a start means for the stored invites and tokens: with guest access off (the setting, or a Compose variable
        // that overrides it) every one of them ends for good; otherwise the ones past their time are removed.
        try
        {
            if (!GuestOptionsNow().Enabled)
            {
                var (invites, devices) = access.Accounts.EndGuestAccess();
                if (invites + devices > 0)
                    access.Log.Record("guest-access-changed", "", "", "started with GUEST_ACCESS = off: " + invites.ToString(CultureInfo.InvariantCulture) + " invite(s) and "
                        + devices.ToString(CultureInfo.InvariantCulture) + " device(s) ended");
            }
            else access.Accounts.SweepGuests();
        }
        // Not written: they are still refused at every use while guest access is off, and removed at the next start.
        catch (AccountException error) { _logs?.Record("Guests", "Guest invites could not be cleaned up at start: " + Privacy.Text(error.Message)); }
        _guestSnapshots = new GuestSnapshotCache();
        _ = _guestSnapshots.Follow(Events, GuestSnapshotTopics);
        _guestRequests = new GuestRequestServices { Snapshots = _guestSnapshots, Route = GuestRoute };
        access.Guests = _guestRequests; // the access check counts a guest's requests before it decides or logs anything
        api.Guests = new GuestsV1Services { Options = GuestOptionsNow, Refresh = GuestOptionsChanged, Requests = _guestRequests };
        return _guestRequests;
    }

    /// <summary>0.6.2 (security read 58, finding 7): a snapshot key from its parts, each with its length in front. Joined
    /// with "|" and "," two different queries that contain those characters had the same key, and one guest's query
    /// answered another's.</summary>
    internal static string GuestKey(params string?[] parts)
    {
        var key = new StringBuilder();
        foreach (var part in parts) key.Append((part ?? "").Length.ToString(CultureInfo.InvariantCulture)).Append(':').Append(part);
        return key.ToString();
    }

    private static GuestSnapshot GuestJson(JsonObject value, int status = 200) => new(status, Encoding.UTF8.GetBytes(value.ToJsonString()));
    private static GuestSnapshot GuestProblem(int status, string detail) => GuestJson(new JsonObject { ["detail"] = detail }, status);

    // 0.6.2 (security read 58, finding 1): every path of this shape is a guest snapshot route, whatever stands in the id
    // segment. The pattern used to take 1 to 18 digits only, and "+5", " 5" or a number with leading zeros went on to
    // the handler, which parsed it and answered without the projection (and queued the chapter refresh).
    private static readonly Regex GuestEntryPath = new(@"^/api/v1/entries/([^/]+)(/chapters)?\z", RegexOptions.CultureInvariant | RegexOptions.Compiled);

    /// <summary>
    /// The guest reads that are answered from snapshots, by canonical path: the guest catalogue list, the source list,
    /// one entry and its chapter list, Popular, Latest and search, and the two status reads. Each build is one stored
    /// read through the same queries the admin routes use (never a source request, never a job: an entry read here does
    /// not queue the chapter refresh, a missing feed does not queue the crawl), reduced by <see cref="GuestProjection"/>
    /// or the counts-only status projection. A build holds catalogue admission like any catalogue read, so a database
    /// reset waits for it and it waits for none. Null: no snapshot answers this path now; the request goes on to its
    /// handler only where the handler is made for guests (AccessPolicy.GuestHandlerRead), else it is refused.
    /// </summary>
    private GuestSnapshotRoute? GuestRoute(HttpRequest request, string path)
    {
        if (_upgrade?.SafeMode == true || _catalogue is not { } catalogue || _apiV1 is not { } api) return null;
        var minute = TimeSpan.FromMinutes(1);
        GuestSnapshotRoute Route(string key, Func<CancellationToken, Task<GuestSnapshot>> build, TimeSpan? age = null) => new(key, age ?? minute, async token =>
        {
            using var admitted = Admission.Enter();
            return await build(token).ConfigureAwait(false);
        });
        static string Last(HttpRequest request, string name) => request.Query[name].LastOrDefault() ?? "";

        switch (path)
        {
            case AccessPolicy.GuestPrefix + "catalogue/entries":
            {
                if (api.CatalogueViews?.Queries is not { } queries) return null;
                var limit = ApiQuery.Integer(request, "limit", 50, 1, 100);
                var search = Last(request, "search").Trim(); var cursor = Last(request, "cursor");
                if (search.Length > 200) throw new ApiProblem(422, "The search text is too long");
                if (cursor.Length > 20) throw new ApiProblem(400, "The page cursor is not valid; start again from the first page.");
                return Route(GuestKey("list", limit.ToString(CultureInfo.InvariantCulture), cursor, search), _ => Task.Run(() =>
                {
                    if (search.Length > 0)
                        return GuestJson(GuestProjection.List(new JsonObject { ["items"] = new JsonArray(queries.List(search, limit).Select(row => (JsonNode)row).ToArray()), ["next_cursor"] = null, ["has_more"] = false }));
                    try
                    {
                        var page = queries.ListPage(cursor, limit);
                        return GuestJson(GuestProjection.List(new JsonObject { ["items"] = new JsonArray(page.Items.Select(row => (JsonNode)row).ToArray()), ["next_cursor"] = page.NextCursor, ["has_more"] = page.NextCursor is not null }));
                    }
                    catch (ArgumentException error) { return GuestProblem(400, error.Message); }
                }));
            }
            case "/api/v1/sources":
                return Route(GuestKey("sources"), async token => GuestJson(GuestProjection.Sources(await catalogue.ReaderRead.SourcesAsync(token).ConfigureAwait(false))));
            case "/api/v1/status/stats" when api.Status is { } status:
                return Route(GuestKey("stats"), async token => GuestJson(ApiV1Endpoints.GuestStats(await status.SnapshotAsync(token).ConfigureAwait(false))), TimeSpan.FromSeconds(15));
            case "/api/v1/health" when api.Health is { } health:
                return Route(GuestKey("health"), async token => GuestJson(ApiV1Endpoints.GuestHealth(await health(token).ConfigureAwait(false))), TimeSpan.FromSeconds(15));
            case "/api/v1/browse/popular" or "/api/v1/browse/latest" or "/api/v1/search" when catalogue.Browse is { } browse:
            {
                var mode = path.EndsWith("/popular", StringComparison.Ordinal) ? "POPULAR" : path.EndsWith("/latest", StringComparison.Ordinal) ? "LATEST" : "SEARCH";
                var sort = request.Query.ContainsKey("sort") ? Last(request, "sort") : "relevance";
                if (sort is not ("relevance" or "sources" or "title")) throw new ApiProblem(422, "Invalid sort");
                var query = Last(request, "q");
                if (query.Length > 200) throw new ApiProblem(422, "The search text is too long");
                var sources = request.Query.TryGetValue("sources", out var named) ? named.Select(item => item ?? "").Where(item => item.Length is > 0 and <= 64).Take(20).Order(StringComparer.Ordinal).ToArray() : null;
                int? exact = request.Query.ContainsKey("match_count") ? ApiQuery.Integer(request, "match_count", 0, 0, 10_000) : null;
                var specification = new ReaderBrowseRequest(mode, ApiQuery.Integer(request, "page", 1, 1, 1000), query, sources, ApiQuery.Integer(request, "min_matches", 1, 0, 10_000), exact, sort);
                var key = GuestKey(["browse", mode, specification.Page.ToString(CultureInfo.InvariantCulture), sort, specification.MinimumMatches.ToString(CultureInfo.InvariantCulture),
                    exact?.ToString(CultureInfo.InvariantCulture), query, sources is null ? "all" : "named", .. sources ?? []]);
                // A feed that is not stored yet fails the build: the guest reads "preparing, retry" and nothing is queued.
                return Route(key, async token => GuestJson(GuestProjection.List(await browse.BrowseStoredAsync(specification, token).ConfigureAwait(false))));
            }
        }
        if (GuestEntryPath.Match(path) is { Success: true } entry)
        {
            // Only the one canonical spelling of an id (plain digits, no sign, space or leading zero) is an entry.
            var text = entry.Groups[1].Value;
            if (text.Length > 18 || !long.TryParse(text, NumberStyles.None, CultureInfo.InvariantCulture, out var id) || id.ToString(CultureInfo.InvariantCulture) != text)
                throw new ApiProblem(404, "Entry not found");
            if (entry.Groups[2].Success)
                return Route(GuestKey("chapters", text), async token =>
                {
                    try { return GuestJson(GuestProjection.Chapters(await Io.RunAsync(() => catalogue.Repository.ListChapters(id), token).ConfigureAwait(false))); }
                    catch (KeyNotFoundException) { return GuestProblem(404, "Entry not found"); }
                });
            return Route(GuestKey("entry", text), async token =>
            {
                try { return GuestJson(GuestProjection.Entry(await catalogue.ReaderRead.EntryAsync(id, token).ConfigureAwait(false))); }
                catch (KeyNotFoundException) { return GuestProblem(404, "Entry not found"); }
            });
        }
        return null;
    }
}

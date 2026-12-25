using System.Globalization;
using System.Text.Json.Nodes;
using AutoSourcarr.Api.Http;
using AutoSourcarr.Api.Security;
using AutoSourcarr.Core.Accounts;
using AutoSourcarr.Core.Guests;
using AutoSourcarr.Core.Guests.FindMerge;
using AutoSourcarr.Core.Guests.Votes;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;

namespace AutoSourcarr.Api.Endpoints;

/// <summary>What the vote and find-and-merge routes need from the running app (null answers 503: safe mode, or a host without a catalogue).</summary>
public sealed class VotesV1Services
{
    public required GuestVotes Store { get; init; }
    public required GuestLiveSearch Search { get; init; }
    /// <summary>The settings in force (GUEST_VOTES, the two scores, GUEST_LIVE_SEARCH).</summary>
    public required Func<GuestVoteOptions> Options { get; init; }
    /// <summary>The completed duplicate review snapshot (DuplicateMatching.GroupsCached); null before the first scan. Read only: a guest read never starts a scan.</summary>
    public Func<JsonArray?>? Groups { get; set; }
    /// <summary>Tries of one guest identity in a minute, counted before the body is read and whatever comes of them.</summary>
    public GuestRateLimiter VoteBurst { get; set; } = new(GuestVotes.VotesPerMinute, TimeSpan.FromMinutes(1));
    public GuestRateLimiter SuggestBurst { get; set; } = new(GuestVotes.SuggestionsPerMinute, TimeSpan.FromMinutes(1));
    public GuestRateLimiter SearchBurst { get; set; } = new(GuestLiveSearch.StartsPerMinute, TimeSpan.FromMinutes(1));
    /// <summary>A pair's score reached GUEST_VOTE_NOTIFY_SCORE for the first time: the admins' notification, once per pair.</summary>
    public Action<GuestVoteReceipt>? Passed { get; set; }
    /// <summary>Something changed for a pair (left entry, right entry, what): the live update of the admins' pages. Carries no guest.</summary>
    public Action<long, long, string>? Changed { get; init; }
    /// <summary>Environment.TickCount64 until which guest writes answer "busy" at once: set when one waited for the catalogue's
    /// writer in vain, so guests cannot keep the account lock taken while a long catalogue write runs.</summary>
    internal long BusyUntil;
    /// <summary>For tests: runs after the read and before the write asks again whether the guest stands.</summary>
    internal Action? BeforeWrite { get; set; }

    private readonly object _listedGate = new();
    private long _listedVersion, _listedBuilt = -1, _listedAt;
    private IReadOnlyList<GuestListedPair> _listed = [];
    private Dictionary<(long, long), JsonObject> _evidence = [];

    /// <summary>The duplicates list changed: the pairs are read anew at the next request.</summary>
    public void ListChanged() => Interlocked.Increment(ref _listedVersion);

    /// <summary>
    /// The pairs of the duplicates list, taken from the snapshot when it changed (and at least once a minute), so a
    /// guest's read costs no copy of the whole snapshot. <c>Evidence</c> is the snapshot's own pair row, for admins.
    /// </summary>
    internal (IReadOnlyList<GuestListedPair> Pairs, IReadOnlyDictionary<(long, long), JsonObject> Evidence) Listed()
    {
        var version = Interlocked.Read(ref _listedVersion);
        lock (_listedGate)
        {
            if (_listedBuilt == version && Environment.TickCount64 - _listedAt is >= 0 and < 60_000) return (_listed, _evidence);
            var pairs = new List<GuestListedPair>(); var evidence = new Dictionary<(long, long), JsonObject>();
            // The snapshot is made in the app or read back from its saved copy: the numbers are read as they are written.
            static long Id(JsonNode? node) => node is JsonValue value && long.TryParse(value.ToJsonString(), NumberStyles.AllowLeadingSign, CultureInfo.InvariantCulture, out var id) ? id : 0;
            static double Score(JsonNode? node) => node is JsonValue value && double.TryParse(value.ToJsonString(), NumberStyles.Float, CultureInfo.InvariantCulture, out var score) ? score : 0;
            foreach (var pair in (Groups?.Invoke() ?? []).OfType<JsonObject>().SelectMany(group => group["pairs"] is JsonArray all ? all.OfType<JsonObject>() : []))
            {
                var (left, right) = (Id(pair["left_id"]), Id(pair["right_id"]));
                if (left > right) (left, right) = (right, left);
                if (left <= 0 || left == right || pairs.Count >= GuestVotes.MaxListed || !evidence.TryAdd((left, right), pair)) continue;
                pairs.Add(new(left, right, Math.Max(Score(pair["title_score"]), Score(pair["merge_score"]))));
            }
            (_listed, _evidence, _listedBuilt, _listedAt) = (pairs, evidence, version, Environment.TickCount64);
            return (_listed, _evidence);
        }
    }

    internal bool OnList(long left, long right) => Listed().Evidence.ContainsKey((left, right));
}

/// <summary>
/// 0.6.2 (GST-6, GST-7 server part; GST-9 reads). Guests read the duplicates list, vote on a pair, suggest pairs and
/// search one title on one source; admins read the tally, the voters and each voter's accuracy.
/// <list type="bullet">
/// <item>No route here merges, rejects or writes a review. A vote and a suggestion write the vote tables and nothing
/// else (hard rule 1). The admin's decision is POST /api/v1/duplicates/review (and the other existing merge paths):
/// it closes voting for the pair inside its own transaction and logs the tally with the decision
/// (<c>DuplicateMatching.VotesClosing</c>).</item>
/// <item>The three guest writes are refused before the body for a caller who is not a guest and over the per-minute
/// limits, and each runs inside <c>AccountStore.WhileGuest</c>, which asks again under the account lock whether this
/// guest still stands. What decides a vote (the setting, the entries, a rejection) is asked in the same transaction
/// as the write.</item>
/// <item>A guest is never shown who voted, who suggested a pair or who decided it; the identity is the profile key of
/// the request (<see cref="RequestProfile.Of"/>), never something the request names.</item>
/// <item>A live search is a job of the lowest priority; a search a guest starts counts against the guest's request
/// limit (GST-4) in the write that takes it; a search that did not finish is "unavailable", never "nothing found".</item>
/// </list>
/// </summary>
internal static class VotesV1Endpoints
{
    internal const string GuestGone = "Your guest access ended while this was being sent. Nothing was stored.";
    internal const string Busy = "AutoSourcarr is busy with a long change. Nothing was stored; try again in a moment.";
    internal const string GuestsOnly = "This is for guests. As an admin, merge or reject the pair under Duplicates.";

    internal static void Map(RouteGroupBuilder group, ApiV1Services services, ApiJsonContext json)
    {
        IResult Problem(int status, string detail) => Results.Json(new ProblemResponse(detail), json.ProblemResponse, statusCode: status);
        IResult Answer(JsonObject value, int status = 200) => Results.Json(value, json.JsonObject, statusCode: status);
        IResult Unavailable() => Problem(503, "Votes are not available right now.");
        IResult Retry(HttpContext context, int status, TimeSpan after, string detail)
        {
            context.Response.Headers.RetryAfter = Math.Max(1, (int)Math.Ceiling(after.TotalSeconds)).ToString(CultureInfo.InvariantCulture);
            return Problem(status, detail);
        }
        static string Text(JsonNode? node) => node is JsonValue value && value.TryGetValue<string>(out var text) ? text : "";
        static long Whole(JsonNode? node) => node is JsonValue value && value.TryGetValue<long>(out var number) && number > 0 ? number : 0;
        // The caller as a guest with an identity, or why not. Counted against <paramref name="burst"/> before anything is read.
        (Caller Caller, string Key, IResult? Refused) Guest(HttpContext context, VotesV1Services votes, GuestRateLimiter burst)
        {
            var caller = AccessControlMiddleware.CallerOf(context);
            if (caller.Role != Role.Guest) return (caller, "", Problem(403, GuestsOnly));
            if (RequestProfile.Of(context, services.Settings()) is not { Key.Length: > 0 } profile) return (caller, "", Problem(403, "This sign-in has no guest identity."));
            if (burst.Hit(profile.Key) is { } wait) return (caller, "", Retry(context, 429, wait, "Too many tries in a short time; wait a minute."));
            if (Environment.TickCount64 < Interlocked.Read(ref votes.BusyUntil)) return (caller, "", Retry(context, 503, TimeSpan.FromSeconds(5), Busy));
            return (caller, profile.Key, null);
        }
        // The short write of a guest, under the account lock and only while the guest still stands. Null: it ran.
        async Task<IResult?> WhileGuest(HttpContext context, VotesV1Services votes, AccessControlServices access, Caller caller, Action<CancellationToken> write)
        {
            votes.BeforeWrite?.Invoke();
            var recheck = context.Items.TryGetValue(AccessControlMiddleware.RecheckItem, out var value) ? value as CredentialRecheck : null;
            var busy = false;
            var stood = await Task.Run(() => access.Accounts.WhileGuest(caller, caller.SessionEpoch, recheck?.PortalStands, () =>
            {
                using var writer = new CancellationTokenSource(GuestVotes.WriterWait);
                try { write(writer.Token); }
                catch (OperationCanceledException) { busy = true; }
            }), CancellationToken.None).ConfigureAwait(false);
            if (!stood) return Problem(403, GuestGone);
            if (!busy) return null;
            Interlocked.Exchange(ref votes.BusyUntil, Environment.TickCount64 + 5000);
            return Retry(context, 503, TimeSpan.FromSeconds(5), Busy);
        }
        // What a guest learns of a pair after a write: its place, the tally and the own vote. Never a voter.
        static JsonObject Pair(GuestVoteReceipt receipt, string status) => new()
        {
            ["left_entry_id"] = receipt.Left, ["right_entry_id"] = receipt.Right, ["status"] = status,
            ["my_vote"] = receipt.Written ? receipt.Vote : 0, ["score"] = receipt.Written ? receipt.Score : 0, ["votes"] = receipt.Written ? receipt.Up + receipt.Down : 0,
        };
        void Told(VotesV1Services votes, GuestVoteReceipt receipt)
        {
            if (!receipt.Written) return;
            if (receipt.Passed) votes.Passed?.Invoke(receipt);
            votes.Changed?.Invoke(receipt.Left, receipt.Right, receipt.Created ? "created" : "voted");
        }

        // ---- guests: the duplicates list ---------------------------------------------------------------------------------

        group.MapGet("/guest/duplicates", (Func<HttpContext, Task<IResult>>)(async context =>
            {
                context.Response.Headers.CacheControl = "no-store";
                if (services.Votes is not { } votes) return Unavailable();
                var caller = AccessControlMiddleware.CallerOf(context);
                try
                {
                    var limit = ApiQuery.Integer(context.Request, "limit", 50, 1, GuestVotes.MaxPage);
                    var offset = ApiQuery.Integer(context.Request, "offset", 0, 0, GuestVotes.MaxOffset);
                    var unvoted = context.Request.Query.ContainsKey("unvoted") && ApiQuery.Boolean(context.Request, "unvoted", false);
                    var state = context.Request.Query["state"].LastOrDefault() ?? "open";
                    var sort = context.Request.Query["sort"].LastOrDefault() ?? "similarity";
                    // The caller's own identity, as the access check resolved it. An admin has no votes: the list without them.
                    var identity = caller.Role == Role.Guest ? RequestProfile.Of(context, services.Settings())?.Key : null;
                    var listed = votes.Listed().Pairs;
                    var answer = await Task.Run(() => votes.Store.GuestList(identity, listed, state, sort, unvoted, limit, offset), context.RequestAborted).ConfigureAwait(false);
                    answer["voting"] = votes.Options().Votes;
                    answer["list_ready"] = votes.Groups?.Invoke() is not null;
                    return Answer(answer);
                }
                catch (ApiProblem problem) { return Problem(problem.StatusCode, problem.Message); }
                catch (ArgumentException error) { return Problem(400, error.Message); }
            }))
            .WithName("listGuestDuplicates")
            .WithSummary("0.6.2, for guests: the duplicates list to vote on. state=open (default): the pairs of the duplicate review and the pairs guests suggested; state=rejected: pairs an admin called different works (they cannot be voted on); state=mine: the pairs the caller voted on, newest vote first, also closed ones. sort=similarity (default), score-desc or score-asc (state=open only); unvoted=true leaves out pairs the caller voted on (quick review: limit=1). Pages of limit (default 50, at most 100) from offset. An item: left and right {id, title, author, sources, cover_url}, status (open, rejected, merged), can_vote, suggested, similarity, score (votes for minus against), votes (how many), my_vote (1, -1, 0) and for a closed pair matched (whether the caller's vote matched the decision). my_accuracy = {closed, matched, share}. Never who voted, suggested or decided. voting says whether GUEST_VOTES is on; list_ready is false until the first duplicate scan finished. There is no live stream for guests: read it again.")
            .Produces<JsonObject>(StatusCodes.Status200OK)
            .Produces<ProblemResponse>(StatusCodes.Status400BadRequest)
            .Produces<ProblemResponse>(StatusCodes.Status422UnprocessableEntity)
            .Produces<ProblemResponse>(StatusCodes.Status503ServiceUnavailable);

        group.MapGet("/guest/duplicates/pair", (Func<HttpContext, Task<IResult>>)(async context =>
            {
                context.Response.Headers.CacheControl = "no-store";
                if (services.Votes is not { } votes) return Unavailable();
                var caller = AccessControlMiddleware.CallerOf(context);
                int left, right;
                try { left = ApiQuery.Integer(context.Request, "left", 0, 0, int.MaxValue); right = ApiQuery.Integer(context.Request, "right", 0, 0, int.MaxValue); }
                catch (ApiProblem problem) { return Problem(problem.StatusCode, problem.Message); }
                if (left <= 0 || right <= 0) return Problem(400, "left and right are the two entry ids.");
                var identity = caller.Role == Role.Guest ? RequestProfile.Of(context, services.Settings())?.Key : null;
                return await Task.Run(() => votes.Store.GuestPair(identity, left, right, votes.OnList), context.RequestAborted).ConfigureAwait(false) is { } pair ? Answer(pair) : Problem(404, "Entry not found");
            }))
            .WithName("getGuestDuplicatePair")
            .WithSummary("0.6.2, for the find-and-merge page: where the pair of entries ?left=&right= stands. status: open (it can be voted on), rejected (an admin called them different works; no vote, no suggestion), merged (they are one entry already) or not-listed (it can be suggested); with can_vote, can_suggest, score, votes and my_vote. 404 when an entry does not exist.")
            .Produces<JsonObject>(StatusCodes.Status200OK)
            .Produces<ProblemResponse>(StatusCodes.Status400BadRequest)
            .Produces<ProblemResponse>(StatusCodes.Status404NotFound)
            .Produces<ProblemResponse>(StatusCodes.Status503ServiceUnavailable);

        group.MapPost("/guest/duplicates/vote", (Func<HttpContext, Task<IResult>>)(async context =>
            {
                context.Response.Headers.CacheControl = "no-store";
                if (services.Votes is not { } votes || services.Access is not { } access) return Unavailable();
                var (caller, key, refused) = Guest(context, votes, votes.VoteBurst);
                if (refused is not null) return refused;
                JsonObject body;
                try { body = await ApiJson.ReadObjectAsync(context.Request, 2048).ConfigureAwait(false); }
                catch (ApiProblem problem) { return Problem(problem.StatusCode, problem.Message); }
                var (left, right) = (Whole(body["left_entry_id"]), Whole(body["right_entry_id"]));
                if (left == 0 || right == 0 || left == right) return Problem(400, "left_entry_id and right_entry_id are the two entries of the pair, as positive numbers.");
                if (body["vote"] is not JsonValue given || !given.TryGetValue<int>(out var vote) || vote is not (1 or -1 or 0)) return Problem(400, "vote is 1 (the same work), -1 (different works) or 0 (take the vote back).");
                try
                {
                    // The reads (they may wait) come first; the write is short and runs under the account lock.
                    var draft = await Task.Run(() => votes.Store.Prepare(left, right, votes.OnList), context.RequestAborted).ConfigureAwait(false);
                    GuestVoteReceipt? receipt = null;
                    if (await WhileGuest(context, votes, access, caller, wait => receipt = votes.Store.Commit(draft, new GuestVoter(key, caller.Name), vote, wait)).ConfigureAwait(false) is { } ended) return ended;
                    if (receipt is not { } done) return Unavailable();
                    Told(votes, done);
                    return done.Status switch
                    {
                        GuestVotes.Voted or GuestVotes.Removed => Answer(Pair(done, GuestVotes.Open)),
                        GuestVotes.Rejected => Problem(409, "An admin decided that these are different works. This pair is rejected and cannot be voted on."),
                        GuestVotes.SameEntry => Problem(409, "These two are one entry already."),
                        GuestVotes.NotListed => Problem(404, "This pair is not on the duplicates list. Suggest it on the find-and-merge page."),
                        GuestVotes.Gone => Problem(404, "Entry not found"),
                        GuestVotes.Off => Problem(409, "Voting by guests is switched off (" + GuestVoteOptions.VotesKey + ")."),
                        _ => Retry(context, 503, TimeSpan.FromHours(1), "Too many pairs are waiting for an admin. Try again when some were decided."),
                    };
                }
                catch (GuestVoteException error) { return Problem(error.Status, error.Message); }
            }))
            .Accepts<JsonObject>("application/json")
            .WithName("voteGuestDuplicate")
            .WithSummary("0.6.2, for guests: vote on a duplicate pair. Body {left_entry_id, right_entry_id, vote}: 1 = the same work, -1 = different works, 0 = take the own vote back. One vote per guest and pair; voting again replaces it. A vote never merges or separates anything: an admin decides, and that decision closes voting for the pair. Answers the pair with my_vote, score and votes (never who voted). 403 for a caller who is not a guest or whose guest access ended meanwhile, 404 for an entry that does not exist or a pair that is not on the duplicates list, 409 for a rejected pair, a pair that is one entry already, or while GUEST_VOTES is off, 429 over 60 tries a minute, 503 with Retry-After while the catalogue is busy.")
            .Produces<JsonObject>(StatusCodes.Status200OK)
            .Produces<ProblemResponse>(StatusCodes.Status400BadRequest)
            .Produces<ProblemResponse>(StatusCodes.Status403Forbidden)
            .Produces<ProblemResponse>(StatusCodes.Status404NotFound)
            .Produces<ProblemResponse>(StatusCodes.Status409Conflict)
            .Produces<ProblemResponse>(StatusCodes.Status429TooManyRequests)
            .Produces<ProblemResponse>(StatusCodes.Status503ServiceUnavailable);

        // ---- guests: find and merge --------------------------------------------------------------------------------------

        group.MapPost("/guest/duplicates/suggest", (Func<HttpContext, Task<IResult>>)(async context =>
            {
                context.Response.Headers.CacheControl = "no-store";
                if (services.Votes is not { } votes || services.Access is not { } access) return Unavailable();
                var (caller, key, refused) = Guest(context, votes, votes.SuggestBurst);
                if (refused is not null) return refused;
                JsonObject body;
                try { body = await ApiJson.ReadObjectAsync(context.Request, 4096).ConfigureAwait(false); }
                catch (ApiProblem problem) { return Problem(problem.StatusCode, problem.Message); }
                if (body["picks"] is not JsonArray picks || picks.Count < 2 || picks.Count > GuestVotes.MaxPicks)
                    return Problem(400, "picks lists 2 to " + GuestVotes.MaxPicks.ToString(CultureInfo.InvariantCulture) + " entries or source copies: {entry_id} or {source_id, source_manga_id}.");
                var named = new List<(long Entry, string Source, long Manga)>();
                foreach (var pick in picks)
                {
                    if (pick is not JsonObject item) return Problem(400, "Each pick is {entry_id} or {source_id, source_manga_id}.");
                    var (entry, source, manga) = (Whole(item["entry_id"]), Text(item["source_id"]), Whole(item["source_manga_id"]));
                    if (entry == 0 && (source.Length is 0 or > 100 || manga == 0)) return Problem(400, "Each pick is {entry_id} or {source_id, source_manga_id}.");
                    named.Add((entry, source, manga));
                }
                try
                {
                    var drafts = await Task.Run(() =>
                    {
                        var entries = new List<long>();
                        foreach (var (entry, source, manga) in named)
                        {
                            // Only what is in the catalogue can be merged: a source copy that is not there yet is asked for as a request.
                            if (votes.Store.EntryOf(entry, source, manga) is not (> 0 and var found))
                                throw new GuestVoteException(404, entry > 0 ? "Entry not found" : "This source copy is not in the catalogue yet, so it cannot be merged. Ask for the title as a request.");
                            if (!entries.Contains(found)) entries.Add(found);
                        }
                        if (entries.Count < 2) throw new GuestVoteException(409, "These are one entry already.");
                        var pairs = new List<GuestVoteDraft>();
                        for (var i = 0; i < entries.Count; i++)
                            for (var j = i + 1; j < entries.Count; j++) pairs.Add(votes.Store.Prepare(entries[i], entries[j], null, suggested: true));
                        return pairs;
                    }, context.RequestAborted).ConfigureAwait(false);
                    IReadOnlyList<GuestVoteReceipt>? receipts = null;
                    if (await WhileGuest(context, votes, access, caller, wait => receipts = votes.Store.Suggest(drafts, new GuestVoter(key, caller.Name), wait)).ConfigureAwait(false) is { } ended) return ended;
                    if (receipts is not { } done) return Unavailable();
                    if (done.All(receipt => receipt.Status == GuestVotes.Off)) return Problem(409, "Voting by guests is switched off (" + GuestVoteOptions.VotesKey + ").");
                    foreach (var receipt in done) Told(votes, receipt);
                    return Answer(new JsonObject
                    {
                        // suggested: it joined the list with the caller's +1. voted: it was there already, the +1 is set.
                        ["pairs"] = new JsonArray(done.Select(receipt => (JsonNode)Pair(receipt, receipt.Status switch
                        {
                            GuestVotes.Voted => receipt.Created ? "suggested" : "voted", GuestVotes.Rejected => "rejected", GuestVotes.SameEntry => "merged", GuestVotes.Gone => "gone",
                            GuestVotes.Limit => "limit", _ => "full",
                        })).ToArray()),
                        ["suggested"] = done.Count(receipt => receipt.Written && receipt.Created), ["voted"] = done.Count(receipt => receipt.Written && !receipt.Created),
                        ["rejected"] = done.Count(receipt => receipt.Status == GuestVotes.Rejected),
                    });
                }
                catch (GuestVoteException error) { return Problem(error.Status, error.Message); }
            }))
            .Accepts<JsonObject>("application/json")
            .WithName("suggestGuestMerge")
            .WithSummary("0.6.2, for guests (find and merge): suggest that two or more entries are one work. Body {picks: [{entry_id} or {source_id, source_manga_id}, ...]} with 2 to 6 picks; a source copy is taken as the entry it belongs to. Every pair among them joins the duplicates list with the caller's +1; nothing is merged. Answers pairs [{left_entry_id, right_entry_id, status, my_vote, score, votes}] with status suggested (new on the list), voted (it was on the list), rejected (an admin called them different works: shown as rejected, no vote), merged (one entry already), limit (30 new suggestions in 24 hours) or full. 403 for a caller who is not a guest or whose guest access ended meanwhile, 404 for a pick that is not in the catalogue, 409 when all picks are one entry or GUEST_VOTES is off, 429 over 6 tries a minute, 503 while the catalogue is busy.")
            .Produces<JsonObject>(StatusCodes.Status200OK)
            .Produces<ProblemResponse>(StatusCodes.Status400BadRequest)
            .Produces<ProblemResponse>(StatusCodes.Status403Forbidden)
            .Produces<ProblemResponse>(StatusCodes.Status404NotFound)
            .Produces<ProblemResponse>(StatusCodes.Status409Conflict)
            .Produces<ProblemResponse>(StatusCodes.Status429TooManyRequests)
            .Produces<ProblemResponse>(StatusCodes.Status503ServiceUnavailable);

        group.MapPost("/guest/find-merge/search", (Func<HttpContext, Task<IResult>>)(async context =>
            {
                context.Response.Headers.CacheControl = "no-store";
                if (services.Votes is not { } votes) return Unavailable();
                var caller = AccessControlMiddleware.CallerOf(context);
                var guest = caller.Role == Role.Guest;
                var key = "";
                if (guest)
                {
                    // An admin searches without a count; a guest is counted before the body is read.
                    var (_, identity, refused) = Guest(context, votes, votes.SearchBurst);
                    if (refused is not null) return refused;
                    key = identity;
                }
                JsonObject body;
                try { body = await ApiJson.ReadObjectAsync(context.Request, 2048).ConfigureAwait(false); }
                catch (ApiProblem problem) { return Problem(problem.StatusCode, problem.Message); }
                var sourceId = Text(body["source_id"]);
                var title = GuestLiveSearch.Normalize(Text(body["title"]));
                if (sourceId.Length is 0 or > 100) return Problem(400, "source_id names the source to search.");
                if (title.Length is < GuestLiveSearch.MinTitle or > GuestLiveSearch.MaxTitle)
                    return Problem(400, "title is the title to search for: " + GuestLiveSearch.MinTitle.ToString(CultureInfo.InvariantCulture) + " to " + GuestLiveSearch.MaxTitle.ToString(CultureInfo.InvariantCulture) + " characters.");
                if (guest && !votes.Options().LiveSearch) return Problem(409, "Live source search for guests is switched off (" + GuestVoteOptions.LiveSearchKey + "). Search the catalogue instead.");
                var id = GuestLiveSearch.Id(sourceId, title);
                // Known already (kept, running, or just failed): shared, and it costs nothing.
                if (votes.Search.Peek(id) is { } known) return Answer(known, Text(known["status"]) == GuestLiveSearch.Searching ? 202 : 200);
                if (!votes.Search.Available) return Problem(503, "Live source search is not available right now.");
                if (await Task.Run(() => votes.Search.SourceName(sourceId), context.RequestAborted).ConfigureAwait(false) is not { } sourceName) return Problem(404, "No such source, or it cannot be searched right now.");
                long charge = 0;
                if (!guest)
                {
                    if (!votes.Search.Reserve(id, sourceId, sourceName, title)) return votes.Search.Peek(id) is { } raced ? Answer(raced, Text(raced["status"]) == GuestLiveSearch.Searching ? 202 : 200) : Unavailable();
                }
                else
                {
                    if (services.Access is not { } access || services.Requests is not { } requests || RequestsV1Endpoints.Requester(context, services) is not { } requester) return Unavailable();
                    // 0.6.2 (audit g12): the limit in force and what the guest used of it, requests and searches (GST-4), are
                    // read INSIDE the write that counts this search, not before it: a title request of the same guest
                    // landing meanwhile is seen here, or sees this search.
                    var limit = 0; var days = 1;
                    var taken = false; var over = false; var off = false;
                    if (await WhileGuest(context, votes, access, caller, wait =>
                        {
                            // The setting, asked again with the write: a search waiting here while it is switched off starts nothing.
                            if (off = !votes.Options().LiveSearch) return;
                            // Taken first, so two guests asking at the same moment start one search; then counted. A refusal gives it back.
                            if (!(taken = votes.Search.Reserve(id, sourceId, sourceName, title))) return;
                            try
                            {
                                charge = votes.Search.Charge(key, caller.Name, sourceId, title, catalog =>
                                {
                                    var now = requests.Requests.Used(catalog, requester);
                                    limit = now.Limit; days = Math.Max(1, now.Days);
                                    return (now.Limit, now.Used);
                                }, wait);
                            }
                            catch { votes.Search.Release(id); taken = false; throw; }
                            if (charge == 0) { votes.Search.Release(id); taken = false; over = true; }
                        }).ConfigureAwait(false) is { } ended) return ended;
                    if (off) return Problem(409, "Live source search for guests is switched off (" + GuestVoteOptions.LiveSearchKey + "). Search the catalogue instead.");
                    if (over)
                        return Retry(context, 429, TimeSpan.FromHours(1), "You have used your " + limit.ToString(CultureInfo.InvariantCulture) + " requests and searches of the last " + days.ToString(CultureInfo.InvariantCulture)
                            + (days == 1 ? " day" : " days") + ". Search the catalogue instead, or try again later.");
                    // Somebody else took it in the same moment: this guest joins that search and pays nothing.
                    if (!taken) return votes.Search.Peek(id) is { } raced ? Answer(raced, Text(raced["status"]) == GuestLiveSearch.Searching ? 202 : 200) : Unavailable();
                }
                // The search itself is long work: it is queued after the lock, at the lowest priority for a guest.
                if (!votes.Search.Start(id, charge, admin: !guest)) return Problem(503, "The job queue is not running; nothing was started and nothing was counted.");
                return votes.Search.Peek(id) is { } started ? Answer(started, 202) : Unavailable();
            }))
            .Accepts<JsonObject>("application/json")
            .WithName("startFindMergeSearch")
            .WithSummary("0.6.2 (find and merge): search one title on one chosen source, also a title that is not in the catalogue. Body {source_id, title}. The search never runs inside the request: it is a background job (for a guest of the lowest priority, one at a time, never ahead of admin work). 202 with {id, status: searching}: read GET /guest/find-merge/searches/{id} until status is done. 200 when the answer is kept already (six hours, shared by everyone who asks for the same title on the same source): {status: done, results: [{source_id, source_manga_id, title, author, artist, in_catalogue, entry_id, entry_title}], found}. status unavailable means the search did not finish here (a timeout or a busy source host): it says nothing about the title, is not kept, and can be asked again after retry_after_seconds. For a guest each search that starts counts as one title against GUEST_REQUEST_LIMIT (a kept answer, a search somebody else started and an unavailable one cost nothing): 429 when the limit is used up. 403 when guest access ended meanwhile, 404 for an unknown or switched-off source, 409 while GUEST_LIVE_SEARCH is off, 429 over 6 starts a minute, 503 when the queue is not running. Admins use it without a count.")
            .Produces<JsonObject>(StatusCodes.Status200OK)
            .Produces<JsonObject>(StatusCodes.Status202Accepted)
            .Produces<ProblemResponse>(StatusCodes.Status400BadRequest)
            .Produces<ProblemResponse>(StatusCodes.Status403Forbidden)
            .Produces<ProblemResponse>(StatusCodes.Status404NotFound)
            .Produces<ProblemResponse>(StatusCodes.Status409Conflict)
            .Produces<ProblemResponse>(StatusCodes.Status429TooManyRequests)
            .Produces<ProblemResponse>(StatusCodes.Status503ServiceUnavailable);

        group.MapGet("/guest/find-merge/searches/{searchId}", (Func<HttpContext, IResult>)(context =>
            {
                context.Response.Headers.CacheControl = "no-store";
                if (services.Votes is not { } votes) return Unavailable();
                var id = context.Request.RouteValues["searchId"]?.ToString() ?? "";
                if (id.Length != 32 || !id.All(char.IsAsciiHexDigitLower)) return Problem(400, "Invalid search id.");
                return votes.Search.Peek(id) is { } known ? Answer(known) : Problem(404, "This search is not known any more. Start it again.");
            }))
            .WithName("getFindMergeSearch")
            .WithSummary("0.6.2 (find and merge): where a live search stands, as POST /guest/find-merge/search answers it: status searching (ask again in retry_after_seconds), done (results, found, searched_at) or unavailable (not finished here; never \"nothing found\"). 404 when the search is not known any more (answers are kept six hours).")
            .Produces<JsonObject>(StatusCodes.Status200OK)
            .Produces<ProblemResponse>(StatusCodes.Status400BadRequest)
            .Produces<ProblemResponse>(StatusCodes.Status404NotFound)
            .Produces<ProblemResponse>(StatusCodes.Status503ServiceUnavailable);

        // ---- admins ------------------------------------------------------------------------------------------------------

        group.MapGet("/duplicates/votes", (Func<HttpContext, Task<IResult>>)(async context =>
            {
                context.Response.Headers.CacheControl = "no-store";
                if (services.Votes is not { } votes) return Unavailable();
                try
                {
                    var limit = ApiQuery.Integer(context.Request, "limit", 50, 1, GuestVotes.MaxPage);
                    var offset = ApiQuery.Integer(context.Request, "offset", 0, 0, GuestVotes.MaxOffset);
                    var state = context.Request.Query["state"].LastOrDefault() ?? "open";
                    var sort = context.Request.Query["sort"].LastOrDefault() ?? "score-desc";
                    var answer = await Task.Run(() => votes.Store.AdminList(state, sort, limit, offset), context.RequestAborted).ConfigureAwait(false);
                    // The side-by-side evidence of the duplicate review, for the pairs that are on its list.
                    var evidence = votes.Listed().Evidence;
                    foreach (var item in answer["items"]!.AsArray().OfType<JsonObject>())
                        item["evidence"] = evidence.TryGetValue((item["left"]!["id"]!.GetValue<long>(), item["right"]!["id"]!.GetValue<long>()), out var pair) ? pair.DeepClone() : null;
                    return Answer(answer);
                }
                catch (ApiProblem problem) { return Problem(problem.StatusCode, problem.Message); }
                catch (ArgumentException error) { return Problem(400, error.Message); }
            }))
            .WithName("listDuplicateVotes")
            .WithSummary("0.6.2: the duplicate pairs guests voted on or suggested. state=open (default) or closed; sort=score-desc (default: high to low), score-asc (low to high) or recent; pages of limit (default 50, at most 100) from offset. An item: id, left and right {id, title, exists}, origin (list or suggested), suggested_by, target (ok, or gone when an entry no longer exists: it needs a look), score, up, down, passed (the score reached GUEST_VOTE_NOTIFY_SCORE), probably_different (at or below minus GUEST_VOTE_DIFFERENT_SCORE: a candidate for quick rejection), voters (identity, name, vote, at; the first 50), evidence (the pair's row of the duplicate review, null when it is not on that list) and for a closed pair closed {at, by, decision}. Votes change nothing: decide with POST /duplicates/review (left_entry_id, right_entry_id, decision), which closes voting for the pair and writes the tally into the decision log.")
            .Produces<JsonObject>(StatusCodes.Status200OK)
            .Produces<ProblemResponse>(StatusCodes.Status400BadRequest)
            .Produces<ProblemResponse>(StatusCodes.Status503ServiceUnavailable);

        group.MapGet("/duplicates/votes/voters", (Func<HttpContext, Task<IResult>>)(async context =>
            {
                context.Response.Headers.CacheControl = "no-store";
                if (services.Votes is not { } votes) return Unavailable();
                try
                {
                    var limit = ApiQuery.Integer(context.Request, "limit", 50, 1, GuestVotes.MaxPage);
                    var offset = ApiQuery.Integer(context.Request, "offset", 0, 0, GuestVotes.MaxOffset);
                    var sort = context.Request.Query["sort"].LastOrDefault() ?? "accuracy-desc";
                    return Answer(await Task.Run(() => votes.Store.Voters(sort, limit, offset), context.RequestAborted).ConfigureAwait(false));
                }
                catch (ApiProblem problem) { return Problem(problem.StatusCode, problem.Message); }
                catch (ArgumentException error) { return Problem(400, error.Message); }
            }))
            .WithName("listDuplicateVoters")
            .WithSummary("0.6.2: every guest who voted, with their accuracy: identity, name, votes (all), closed (votes on pairs that were decided), matched (of those, how many agreed with the decision), accuracy (matched / closed; null without a decided pair) and last_vote. Open pairs never count. sort=accuracy-desc (default), accuracy-asc or votes; pages of limit (default 50, at most 100) from offset.")
            .Produces<JsonObject>(StatusCodes.Status200OK)
            .Produces<ProblemResponse>(StatusCodes.Status400BadRequest)
            .Produces<ProblemResponse>(StatusCodes.Status503ServiceUnavailable);
    }
}

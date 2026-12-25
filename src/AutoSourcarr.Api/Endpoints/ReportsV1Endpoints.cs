using System.Globalization;
using System.Text.Json.Nodes;
using AutoSourcarr.Api.Http;
using AutoSourcarr.Api.Security;
using AutoSourcarr.Core.Accounts;
using AutoSourcarr.Core.Catalogue.Chapters;
using AutoSourcarr.Core.Catalogue.Structure;
using AutoSourcarr.Core.Guests;
using AutoSourcarr.Core.Guests.Reports;
using AutoSourcarr.Core.Matching.Duplicates;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;

namespace AutoSourcarr.Api.Endpoints;

/// <summary>What the report routes need from the running app (null answers 503: safe mode, or a host without a catalogue).</summary>
public sealed class ReportsV1Services
{
    public required GuestReports Store { get; init; }
    /// <summary>The two existing operations a confirmation calls. Null: that fix answers 503.</summary>
    public ChapterCandidateReview? Review { get; init; }
    public DuplicateMatching? Duplicates { get; init; }
    /// <summary>Tries of one guest identity in a minute, counted before the body is read and whatever comes of them.</summary>
    public GuestRateLimiter Burst { get; set; } = new(GuestReports.BurstPerMinute, TimeSpan.FromMinutes(1));
    /// <summary>A new item (not a repeated report of one): the admins' notification, once per item.</summary>
    public Action<GuestReportReceipt, string>? Created { get; set; }
    /// <summary>Something changed (report id, what): the live update of the admins' Reports page. Carries no guest.</summary>
    public Action<long, string>? Changed { get; init; }
    /// <summary>
    /// 0.6.2 (GST-8), the seam for "My requests and reports": what GET /api/v1/guest/mine answers, one section per source.
    /// Reports are in it from the start; requests (GST-3) join with <c>Own.Add(theirSource)</c> when the app is put together.
    /// </summary>
    public List<IGuestOwnItems> Own { get; } = [];
    /// <summary>One confirmation or dismissal at a time, so two admins cannot both fix one report.</summary>
    internal SemaphoreSlim Resolving { get; } = new(1, 1);
    /// <summary>Environment.TickCount64 until which guest reports answer "busy" at once: set when one waited for the
    /// catalogue's writer in vain, so guests cannot keep the account lock taken while a long catalogue write runs.</summary>
    internal long BusyUntil;
    /// <summary>For tests: runs after the target was checked and before the write asks again whether the guest stands.</summary>
    internal Action? BeforeWrite { get; set; }
}

/// <summary>
/// 0.6.2 (GST-5, GST-8 server part, GST-2). Guests send reports and read their own; admins read all of them, confirm
/// one through an existing operation, or dismiss it.
/// <list type="bullet">
/// <item>POST /api/v1/guest/reports is the only write a guest has. It writes one row of the report tables and nothing
/// else: no catalogue row, no decision, no job (hard rule 1). It is refused before the body for a caller who is not a
/// guest and over the per-minute limit, and its insert runs inside <c>AccountStore.WhileGuest</c>, which asks again
/// under the account lock whether this guest still stands (guest access on, invite and device not revoked or expired,
/// account still a guest and signed in, the portal still naming a guest).</item>
/// <item>GET /api/v1/guest/mine answers the caller's own items only; the identity is the profile key of the request
/// (<see cref="RequestProfile.Of"/>), never something the request names.</item>
/// <item>The admin routes have the reach of the operations they call (POST /candidates/{id}/reject and
/// POST /entries/{id}/unmatch-duplicates: any caller with admin reach), asked again after the body. A confirmation
/// calls exactly that operation with the admin as actor; the operation writes its one decision-log entry, and this
/// file writes none.</item>
/// </list>
/// </summary>
internal static class ReportsV1Endpoints
{
    internal const string GuestGone = "Your guest access ended while this report was being sent. Nothing was sent.";
    internal const string Busy = "AutoSourcarr is busy with a long change. Your report was not sent; try again in a moment.";

    internal static void Map(RouteGroupBuilder group, ApiV1Services services, ApiJsonContext json)
    {
        IResult Problem(int status, string detail) => Results.Json(new ProblemResponse(detail), json.ProblemResponse, statusCode: status);
        IResult Answer(JsonObject value, int status = 200) => Results.Json(value, json.JsonObject, statusCode: status);
        IResult Unavailable() => Problem(503, "Reports are not available right now.");
        IResult Retry(HttpContext context, int status, TimeSpan after, string detail)
        {
            context.Response.Headers.RetryAfter = Math.Max(1, (int)Math.Ceiling(after.TotalSeconds)).ToString(CultureInfo.InvariantCulture);
            return Problem(status, detail);
        }
        static string Text(JsonNode? node) => node is JsonValue value && value.TryGetValue<string>(out var text) ? text : "";
        static bool Whole(JsonNode? node, out long number)
        {
            number = 0;
            return node is null || node is JsonValue value && value.TryGetValue(out number) && number > 0;
        }

        // ---- guests ---------------------------------------------------------------------------------------------------

        group.MapPost("/guest/reports", (Func<HttpContext, Task<IResult>>)(async context =>
            {
                context.Response.Headers.CacheControl = "no-store";
                if (services.Reports is not { } reports || services.Access is not { } access) return Unavailable();
                var caller = AccessControlMiddleware.CallerOf(context);
                // An admin has the routes that fix it; a report is what somebody without them sends.
                if (caller.Role != Role.Guest) return Problem(403, "Reports are sent by guests. As an admin, correct the chapter or the entry directly.");
                if (RequestProfile.Of(context, services.Settings()) is not { Key.Length: > 0 } profile) return Problem(403, "This sign-in has no guest identity to send a report with.");
                // Counted before the body is read and before anything is looked at, so refused tries count too.
                if (reports.Burst.Hit(profile.Key) is { } wait) return Retry(context, 429, wait, "Too many reports in a short time; wait a minute.");
                if (Environment.TickCount64 < Interlocked.Read(ref reports.BusyUntil)) return Retry(context, 503, TimeSpan.FromSeconds(5), Busy);
                JsonObject body;
                try { body = await ApiJson.ReadObjectAsync(context.Request, 8192).ConfigureAwait(false); }
                catch (ApiProblem problem) { return Problem(problem.StatusCode, problem.Message); }
                if (!Whole(body["entry_id"], out var entryId) || !Whole(body["chapter_id"], out var chapterId) || entryId == 0 && chapterId == 0)
                    return Problem(400, "A report names what is incorrect: entry_id (a whole entry) or chapter_id (one chapter), as positive numbers.");
                if (body["note"] is not (null or JsonValue) || body["note"] is JsonValue given && !given.TryGetValue<string>(out _)) return Problem(400, "note is text.");
                var note = GuestReports.Plain(Text(body["note"]), lines: true);
                if (note.Length > GuestReports.MaxNoteLength) return Problem(400, "The note is too long: at most " + GuestReports.MaxNoteLength.ToString(CultureInfo.InvariantCulture) + " characters.");
                try
                {
                    // The reads (they may wait) come first; the write is short and runs under the account lock.
                    var draft = await Task.Run(() => reports.Store.Prepare(entryId, chapterId), context.RequestAborted).ConfigureAwait(false);
                    reports.BeforeWrite?.Invoke();
                    var recheck = context.Items.TryGetValue(AccessControlMiddleware.RecheckItem, out var value) ? value as CredentialRecheck : null;
                    GuestReportReceipt? receipt = null; GuestReportException? refused = null; var busy = false;
                    var stood = await Task.Run(() => access.Accounts.WhileGuest(caller, caller.SessionEpoch, recheck?.PortalStands, () =>
                    {
                        using var writer = new CancellationTokenSource(GuestReports.WriterWait);
                        try { receipt = reports.Store.Commit(draft, new GuestReporter(profile.Key, caller.Name), note, writer.Token); }
                        catch (GuestReportException error) { refused = error; }
                        catch (OperationCanceledException) { busy = true; }
                    }), CancellationToken.None).ConfigureAwait(false);
                    if (!stood) return Problem(403, GuestGone);
                    if (busy)
                    {
                        Interlocked.Exchange(ref reports.BusyUntil, Environment.TickCount64 + 5000);
                        return Retry(context, 503, TimeSpan.FromSeconds(5), Busy);
                    }
                    if (refused is not null) throw refused;
                    if (receipt is not { } sent) return Unavailable();
                    if (sent.Created) reports.Created?.Invoke(sent, caller.Name);
                    if (sent.Added) reports.Changed?.Invoke(sent.Id, sent.Created ? "created" : "joined");
                    // What the guest learns: it is noted, and whether they had sent it before. Not who else did, or how many.
                    return Answer(new JsonObject { ["id"] = sent.Id, ["status"] = GuestReports.Pending, ["kind"] = sent.Kind, ["already_reported_by_you"] = !sent.Added }, sent.Added ? 201 : 200);
                }
                catch (GuestReportException error)
                {
                    return error.RetryAfter is { } after ? Retry(context, error.Status, after, error.Message) : Problem(error.Status, error.Message);
                }
            }))
            .Accepts<JsonObject>("application/json")
            .WithName("sendGuestReport")
            .WithSummary("0.6.2, for guests: mark a chapter or a whole entry as incorrect. Body {chapter_id} for one chapter or {entry_id} for the entry, and an optional note (plain text, at most 500 characters; it is shown to admins as text and never trusted). A report changes nothing by itself: an admin confirms or dismisses it. Reports of the same item by several guests are one item; reporting it again yourself answers 200 with already_reported_by_you. 201 when the report was added. 403 for a caller who is not a guest or whose guest access ended meanwhile, 404 for an entry or chapter that does not exist, 409 while GUEST_REPORTS_PER_DAY is 0, 429 over the limits (5 tries a minute; GUEST_REPORTS_PER_DAY new reports in 24 hours), 503 with Retry-After while the catalogue is busy.")
            .Produces<JsonObject>(StatusCodes.Status201Created)
            .Produces<JsonObject>(StatusCodes.Status200OK)
            .Produces<ProblemResponse>(StatusCodes.Status400BadRequest)
            .Produces<ProblemResponse>(StatusCodes.Status403Forbidden)
            .Produces<ProblemResponse>(StatusCodes.Status404NotFound)
            .Produces<ProblemResponse>(StatusCodes.Status409Conflict)
            .Produces<ProblemResponse>(StatusCodes.Status429TooManyRequests)
            .Produces<ProblemResponse>(StatusCodes.Status503ServiceUnavailable);

        group.MapGet("/guest/mine", (Func<HttpContext, Task<IResult>>)(async context =>
            {
                context.Response.Headers.CacheControl = "no-store";
                if (services.Reports is not { } reports) return Unavailable();
                var caller = AccessControlMiddleware.CallerOf(context);
                int limit; bool archived;
                try { limit = ApiQuery.Integer(context.Request, "limit", 50, 1, GuestReports.MaxPage); archived = context.Request.Query.ContainsKey("archived") && ApiQuery.Boolean(context.Request, "archived", false); }
                catch (ApiProblem problem) { return Problem(problem.StatusCode, problem.Message); }
                var only = context.Request.Query["only"].LastOrDefault() ?? "";
                var cursor = context.Request.Query["cursor"].LastOrDefault() ?? "";
                if (cursor.Length > 0 && only.Length == 0) return Problem(400, "A cursor continues one section: name it with only=.");
                var sources = reports.Own.Where(source => only.Length == 0 || source.Name == only).ToArray();
                if (only.Length > 0 && sources.Length == 0) return Problem(400, "There is no section '" + (only.Length > 32 ? only[..32] : only) + "'.");
                // The identity is the caller's own, as the access check resolved it. An admin has no items of their own:
                // the sections are there and empty.
                var identity = caller.Role == Role.Guest ? RequestProfile.Of(context, services.Settings())?.Key : null;
                var answer = new JsonObject { ["archived"] = archived, ["name"] = identity is null ? null : caller.Name };
                var sections = new JsonObject();
                try
                {
                    foreach (var source in sources)
                        sections[source.Name] = identity is null ? new JsonObject { ["items"] = new JsonArray(), ["next_cursor"] = null, ["has_more"] = false }
                            : await Task.Run(() => source.Mine(identity, archived, limit, cursor), context.RequestAborted).ConfigureAwait(false);
                    if (identity is not null)
                    {
                        var (used, allowed) = await Task.Run(() => reports.Store.Usage(identity), context.RequestAborted).ConfigureAwait(false);
                        answer["limits"] = new JsonObject { ["reports_per_day"] = allowed, ["reports_sent_today"] = used, ["report_note_length"] = GuestReports.MaxNoteLength };
                        // 0.6.2 (GST-4): what is left of the caller's request limit, as GET /guest/requests answers it (same identity rule).
                        if (services.Requests is { } requests && RequestsV1Endpoints.Requester(context, services) is { } requester)
                            answer["limits"]!["requests"] = await Task.Run(() => requests.Requests.Allowance(requester), context.RequestAborted).ConfigureAwait(false);
                    }
                }
                catch (ArgumentException error) { return Problem(400, error.Message); }
                answer["sections"] = sections;
                return Answer(answer);
            }))
            .WithName("listMyGuestItems")
            .WithSummary("0.6.2, for guests: \"My requests and reports\". sections.reports = {items, next_cursor, has_more}: the caller's own reports, newest first, the open ones or with archived=true the finished ones. An item has type, id, kind (chapter or entry), status (pending, fixed, declined), sent, entry {id, title}, chapter {id, label}, the caller's own note, finished, outcome and the admin's reply (plain text). sections.requests has the same shape: the caller's own requests (GST-3), open = pending or approved, archived = completed or declined; an item has type, id, status, sent, title, finished, the admin's reply to a decline, progress while approved and entry_id once the title is in the library. Never another guest's items, names or counts. limit (default 50, at most 100); to continue one section pass only=<section> (reports or requests) and cursor=<its next_cursor>. limits says how many reports a day are allowed and how many were sent in the last 24 hours, and limits.requests what is left of the request limit (as GET /guest/requests answers it). There is no live stream for guests: read it again to see a status change.")
            .Produces<JsonObject>(StatusCodes.Status200OK)
            .Produces<ProblemResponse>(StatusCodes.Status400BadRequest)
            .Produces<ProblemResponse>(StatusCodes.Status503ServiceUnavailable);

        // ---- admins ---------------------------------------------------------------------------------------------------

        group.MapGet("/reports", (Func<HttpContext, Task<IResult>>)(async context =>
            {
                context.Response.Headers.CacheControl = "no-store";
                if (services.Reports is not { } reports) return Unavailable();
                var state = context.Request.Query["state"].LastOrDefault() ?? "open";
                if (state is not ("open" or "archive")) return Problem(400, "state is open or archive.");
                try
                {
                    var limit = ApiQuery.Integer(context.Request, "limit", 50, 1, GuestReports.MaxPage);
                    var cursor = context.Request.Query["cursor"].LastOrDefault() ?? "";
                    return Answer(await Task.Run(() => reports.Store.List(state == "archive", limit, cursor), context.RequestAborted).ConfigureAwait(false));
                }
                catch (ApiProblem problem) { return Problem(problem.StatusCode, problem.Message); }
                catch (ArgumentException error) { return Problem(400, error.Message); }
            }))
            .WithName("listGuestReports")
            .WithSummary("0.6.2: what guests marked as incorrect, newest first: state=open (waiting for an admin, the default) or state=archive (finished; the newest 2,000 of the last 180 days). An item: id, kind (chapter or entry), status, target (ok, or gone when the entry or chapter no longer exists: it can only be dismissed), entry {id, title}, chapter {id, label}, reporters (how many guests; repeated reports of one item are one item), reporter_names (the first ten), created, updated, declined_before (earlier reports of the same target that were declined) and finished {at, by, outcome, reply}. open and archived are the totals. Pages of limit (default 50, at most 100) continued with cursor.")
            .Produces<JsonObject>(StatusCodes.Status200OK)
            .Produces<ProblemResponse>(StatusCodes.Status400BadRequest)
            .Produces<ProblemResponse>(StatusCodes.Status503ServiceUnavailable);

        group.MapGet("/reports/{reportId}", (Func<HttpContext, Task<IResult>>)(async context =>
            {
                context.Response.Headers.CacheControl = "no-store";
                if (services.Reports is not { } reports) return Unavailable();
                if (!ManualDecisionsV1Endpoints.TryRouteLong(context, "reportId", out var id)) return Problem(400, "Invalid report id.");
                return await Task.Run(() => reports.Store.Get(id), context.RequestAborted).ConfigureAwait(false) is { } item ? Answer(item) : Problem(404, "No such report.");
            }))
            .WithName("getGuestReport")
            .WithSummary("0.6.2: one report as in the list, with reports (every guest who sent it: identity, name, note, sent; a note is plain text from a guest, show it as text only) and, for an open report whose target exists, what a confirmation can name: records (the source records of the entry: source_id, source_manga_id, source_name, title, match_type, locked) and for a chapter report candidates (the source copies of the chapter: id, source_name, name, scanlator, active, rejected, served).")
            .Produces<JsonObject>(StatusCodes.Status200OK)
            .Produces<ProblemResponse>(StatusCodes.Status404NotFound)
            .Produces<ProblemResponse>(StatusCodes.Status503ServiceUnavailable);

        // What the two existing routes ask (admin reach), asked again after the body: a credential that ended while the
        // body was on its way does nothing. Null: the caller still stands.
        IResult? Ended(HttpContext context, long? epoch)
        {
            if (services.Access is not { } access || !context.Items.ContainsKey(AccessControlMiddleware.CallerItem)) return null; // a host without accounts: the admin token was checked
            var caller = AccessControlMiddleware.CallerOf(context);
            var recheck = context.Items.TryGetValue(AccessControlMiddleware.RecheckItem, out var value) ? value as CredentialRecheck : null;
            return caller.AdminReach && access.Accounts.WhileValid(caller, epoch, ownerOnly: false, recheck?.ConfiguredAdminToken, recheck?.PortalStands, () => { }) ? null
                : Problem(MaintenanceV1Endpoints.RefusalStatus(context), MaintenanceV1Endpoints.RefusalText(context, MaintenanceV1Endpoints.NoLongerAdmin));
        }
        static string By(HttpContext context) => ManualDecisionsV1Endpoints.Actor(context).Name;
        // Asked under the gate that lets one admin finish a report at a time. Null with a problem: nothing to act on.
        (GuestReportTarget? Target, IResult? Refused) Open(ReportsV1Services reports, long id)
        {
            if (reports.Store.Target(id) is not { } target) return (null, Problem(404, "No such report."));
            return target.Status == GuestReports.Pending ? (target, null)
                : (null, Problem(409, "This report was already handled" + (target.ResolvedBy.Length > 0 ? " by " + target.ResolvedBy : "") + " (" + target.Status + "). Nothing was changed."));
        }

        group.MapPost("/reports/{reportId}/confirm", (Func<HttpContext, Task<IResult>>)(async context =>
            {
                context.Response.Headers.CacheControl = "no-store";
                if (services.Reports is not { } reports) return Unavailable();
                if (!ManualDecisionsV1Endpoints.TryRouteLong(context, "reportId", out var id)) return Problem(400, "Invalid report id.");
                var epoch = MaintenanceV1Endpoints.ArrivalEpoch(context, services.Access?.Accounts);
                JsonObject body;
                try { body = await ManualDecisionsV1Endpoints.Body(context).ConfigureAwait(false); }
                catch (ApiProblem problem) { return Problem(problem.StatusCode, problem.Message); }
                var fix = Text(body["fix"]);
                if (fix is not ("reject-chapter-source" or "split-entry")) return Problem(400, "fix is reject-chapter-source (with candidate_id) or split-entry (with records).");
                var candidateId = ManualDecisionsV1Endpoints.BodyLong(body, "candidate_id");
                var records = new List<NativeSourceRecord>();
                if (fix == "reject-chapter-source" && candidateId <= 0) return Problem(400, "candidate_id names the source copy of the chapter to reject.");
                if (fix == "split-entry")
                {
                    // The body of POST /entries/{id}/unmatch-duplicates, read the same way.
                    if (body["records"] is not JsonArray items || items.Count == 0 || items.Count > 500) return Problem(400, "records must list 1-500 {source_id, source_manga_id}");
                    foreach (var item in items)
                    {
                        if (item is not JsonObject record || record["source_id"] is not JsonValue source || !source.TryGetValue<string>(out var sourceId) || sourceId.Length == 0
                            || record["source_manga_id"] is not JsonValue manga || !manga.TryGetValue<long>(out var mangaId) || mangaId <= 0)
                            return Problem(400, "Each record needs source_id and source_manga_id");
                        records.Add(new NativeSourceRecord(sourceId, mangaId));
                    }
                }
                var reply = GuestReports.Plain(Text(body["reply"]), lines: true);
                if (reply.Length > GuestReports.MaxNoteLength) return Problem(400, "The reply is too long: at most " + GuestReports.MaxNoteLength.ToString(CultureInfo.InvariantCulture) + " characters.");
                if (fix == "reject-chapter-source" ? reports.Review is null : reports.Duplicates is null) return Unavailable();
                var actor = fix == "reject-chapter-source" ? ManualDecisionsV1Endpoints.Actor(context) : DuplicatesV1Endpoints.Actor(context);
                await reports.Resolving.WaitAsync(context.RequestAborted).ConfigureAwait(false);
                try
                {
                    // After every wait of this request (the body, the gate) and immediately before the effect.
                    if (Ended(context, epoch) is { } ended) return ended;
                    return await Task.Run(() =>
                    {
                        var (found, refused) = Open(reports, id);
                        if (found is not { } target) return refused!;
                        if (!target.Attached) return Problem(409, "What this report is about no longer exists (the entry or the chapter is gone). Nothing can be fixed; dismiss the report.");
                        var evidence = "confirmed guest report #" + id.ToString(CultureInfo.InvariantCulture) + ", " + target.Reporters.ToString(CultureInfo.InvariantCulture) + (target.Reporters == 1 ? " reporter" : " reporters");
                        JsonObject result;
                        try
                        {
                            if (fix == "reject-chapter-source")
                            {
                                if (reports.Store.CandidateProblem(target, candidateId) is { } problem) return Problem(409, problem + " Nothing was changed.");
                                result = reports.Review!.Reject(candidateId, actor, evidence);
                            }
                            // The split checks its own input (the records are on the entry, one stays); it is the reported entry's.
                            else result = reports.Duplicates!.UnmatchRecords(target.EntryId, records, actor, evidence);
                        }
                        catch (KeyNotFoundException) { return Problem(404, "The chapter copy or the entry was not found. Nothing was changed."); }
                        catch (InvalidOperationException failure) { return Problem(409, failure.Message + " Nothing was changed."); }
                        catch (ArgumentException failure) { return Problem(400, failure.Message); }
                        var outcome = fix == "reject-chapter-source" ? GuestReports.ChapterSourceRejected : GuestReports.EntrySplit;
                        // The fix is made and logged by its operation. Should this last row fail, the report stays open and
                        // is closed with "dismiss" and outcome fixed; the fix is not made twice (a rejected copy is refused above).
                        reports.Store.Finish(id, GuestReports.Fixed, outcome, actor.Name, reply);
                        reports.Changed?.Invoke(id, "fixed");
                        return Answer(new JsonObject { ["id"] = id, ["status"] = GuestReports.Fixed, ["outcome"] = outcome, ["result"] = result });
                    }, CancellationToken.None).ConfigureAwait(false);
                }
                finally { reports.Resolving.Release(); }
            }))
            .Accepts<JsonObject>("application/json")
            .WithName("confirmGuestReport")
            .WithSummary("0.6.2: confirm a guest report by making its fix, as the caller and through the existing operation, which writes its one decision-log entry (the reason names the report). Body {fix: \"reject-chapter-source\", candidate_id}: reject one source copy of the reported chapter, exactly POST /candidates/{id}/reject (for an entry report: a copy of one of the entry's chapters). Body {fix: \"split-entry\", records: [{source_id, source_manga_id}]}: split those source records off the reported entry into a new entry, exactly POST /entries/{id}/unmatch-duplicates. Optional reply (plain text, at most 500 characters) is shown to the guests who reported it. The report becomes fixed and moves to the archive. 409 when the report was handled already, its target is gone, or the fix does not belong to it; nothing is changed then. Same callers as the two operations.")
            .Produces<JsonObject>(StatusCodes.Status200OK)
            .Produces<ProblemResponse>(StatusCodes.Status400BadRequest)
            .Produces<ProblemResponse>(StatusCodes.Status403Forbidden)
            .Produces<ProblemResponse>(StatusCodes.Status404NotFound)
            .Produces<ProblemResponse>(StatusCodes.Status409Conflict)
            .Produces<ProblemResponse>(StatusCodes.Status503ServiceUnavailable);

        group.MapPost("/reports/{reportId}/dismiss", (Func<HttpContext, Task<IResult>>)(async context =>
            {
                context.Response.Headers.CacheControl = "no-store";
                if (services.Reports is not { } reports) return Unavailable();
                if (!ManualDecisionsV1Endpoints.TryRouteLong(context, "reportId", out var id)) return Problem(400, "Invalid report id.");
                var epoch = MaintenanceV1Endpoints.ArrivalEpoch(context, services.Access?.Accounts);
                JsonObject body;
                try { body = await ManualDecisionsV1Endpoints.Body(context).ConfigureAwait(false); }
                catch (ApiProblem problem) { return Problem(problem.StatusCode, problem.Message); }
                var outcome = body["outcome"] is null ? "declined" : Text(body["outcome"]);
                if (outcome is not ("declined" or "fixed")) return Problem(400, "outcome is declined (nothing is wrong; the default) or fixed (it was corrected another way).");
                var reply = GuestReports.Plain(Text(body["reply"]), lines: true);
                if (reply.Length > GuestReports.MaxNoteLength) return Problem(400, "The reply is too long: at most " + GuestReports.MaxNoteLength.ToString(CultureInfo.InvariantCulture) + " characters.");
                var by = By(context);
                await reports.Resolving.WaitAsync(context.RequestAborted).ConfigureAwait(false);
                try
                {
                    if (Ended(context, epoch) is { } ended) return ended;
                    return await Task.Run(() =>
                    {
                        var (found, refused) = Open(reports, id);
                        if (found is null) return refused!;
                        var status = outcome == "fixed" ? GuestReports.Fixed : GuestReports.Declined;
                        var how = outcome == "fixed" ? GuestReports.AlreadyFixed : GuestReports.NotAProblem;
                        // Only the report's own row: no chapter, entry, match or decision is touched.
                        if (!reports.Store.Finish(id, status, how, by, reply)) return Problem(409, "This report was already handled. Nothing was changed.");
                        reports.Changed?.Invoke(id, status);
                        return Answer(new JsonObject { ["id"] = id, ["status"] = status, ["outcome"] = how });
                    }, CancellationToken.None).ConfigureAwait(false);
                }
                finally { reports.Resolving.Release(); }
            }))
            .Accepts<JsonObject>("application/json")
            .WithName("dismissGuestReport")
            .WithSummary("0.6.2: close a guest report without changing anything in the library. Body {outcome: \"declined\"} (nothing is wrong; the default) or {outcome: \"fixed\"} (you corrected it another way), and an optional reply (plain text, at most 500 characters) that the guests who reported it can read. The report moves to the archive; the same item can be reported anew later. 409 when it was handled already. Same callers as confirming.")
            .Produces<JsonObject>(StatusCodes.Status200OK)
            .Produces<ProblemResponse>(StatusCodes.Status400BadRequest)
            .Produces<ProblemResponse>(StatusCodes.Status403Forbidden)
            .Produces<ProblemResponse>(StatusCodes.Status404NotFound)
            .Produces<ProblemResponse>(StatusCodes.Status409Conflict)
            .Produces<ProblemResponse>(StatusCodes.Status503ServiceUnavailable);
    }
}

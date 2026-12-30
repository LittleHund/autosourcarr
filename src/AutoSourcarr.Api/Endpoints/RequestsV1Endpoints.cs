using System.Globalization;
using System.Text.Json.Nodes;
using AutoSourcarr.Api.Http;
using AutoSourcarr.Api.Security;
using AutoSourcarr.Core.Accounts;
using AutoSourcarr.Core.Guests;
using AutoSourcarr.Core.Guests.Requests;
using AutoSourcarr.Core.Imports;
using AutoSourcarr.Core.Imports.Backup;
using AutoSourcarr.Core.Matching.Decisions;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Http.Features;
using Microsoft.AspNetCore.Routing;

namespace AutoSourcarr.Api.Endpoints;

/// <summary>What the request routes need from the running app (null answers 503).</summary>
public sealed class RequestsV1Services
{
    public required GuestRequests Requests { get; init; }
    /// <summary>Submits (a backup or a title list) of one guest identity, counted before the body is read.</summary>
    public GuestRateLimiter Submits { get; set; } = new(10, TimeSpan.FromMinutes(10));
    /// <summary>0.6.2 (security read 58, finding 2): guest backups that are read and decoded at the same time: two for all
    /// guests, one per guest identity. A backup is up to 16 MiB of body and 24 MiB unpacked, held in memory while it is
    /// cut down; the ten sends in ten minutes of one guest could all be in flight at once before.</summary>
    public GuestSlots Backups { get; set; } = new(2, 1);
    /// <summary>Drops the remembered request settings, so the next read takes the saved ones (called inside a settings save).</summary>
    public Action Refresh { get; init; } = () => { };
}

/// <summary>
/// 0.6.2 (GST-3, GST-4, GST-1 "import a backup"): guest requests. Two groups of routes, one effect each:
/// <list type="bullet">
/// <item><c>/api/v1/guest/requests…</c>: a guest sends titles (typed, or a Mihon/Tachiyomi backup) and reads its OWN
/// requests. A send only stores requests: no search, no source request, no import run. These two POST routes are the
/// only writes a guest has; the policy names them (<see cref="AccessPolicy.GuestWrites"/>). The guest's credential is
/// asked again under the account lock together with the write (<c>AccountStore.WhileGuest</c>), after the body was
/// read, so a revoked invite, a removed device, GUEST_ACCESS switched off, a sign-out or a removed account ends the
/// request before anything is stored.</item>
/// <item><c>/api/v1/requests…</c>: admins read every request with its requesters and approve, decline or reopen. An
/// approval is the same effect as an admin uploading that backup on the Imports page, so it has the same rule (admin
/// reach) and the caller as the actor of the import.</item>
/// </list>
/// Filters travel in the body: the generated client has no query parameters.
/// </summary>
internal static class RequestsV1Endpoints
{
    /// <summary>A guest's backup may be this large (an admin's: 64 MiB). Mihon backups of a few thousand titles are a few MiB.</summary>
    internal const int GuestBackupBytes = 16 * 1024 * 1024;
    private const string Ended = "Your guest access has ended or changed while this request was waiting. Nothing was requested.";
    private const string GuestsOnly = "Requests are sent by guests. As an admin, import on the Imports page.";

    /// <summary>Who is asking, as requests keep it: the profile key of the request (the one rule, <see cref="RequestProfile.Of"/>),
    /// the caller's name, and the portal's groups for a guest of the sign-in portal. Null: not a guest.</summary>
    internal static GuestRequester? Requester(HttpContext context, ApiV1Services services)
    {
        var caller = AccessControlMiddleware.CallerOf(context);
        if (caller.Role != Role.Guest || RequestProfile.Of(context, services.Settings()) is not { } profile) return null;
        var trusted = context.Items.TryGetValue(AccessControlMiddleware.TrustedProxyItem, out var proxy) && proxy is true;
        IReadOnlyList<string> groups = caller.Via == "external" && trusted ? [.. AccessControlMiddleware.PortalGroups(context.Request, services.Settings())] : [];
        return new(profile.Key, caller.Name, groups);
    }

    /// <summary>Who changed a request rule is written to the security log: GUEST_REQUEST_AUTO_APPROVE lets the named
    /// guests start imports, and the limits decide how much a guest may ask for. Called by the settings save.</summary>
    internal static void SettingsLog(HttpContext context, ApiV1Services services, IReadOnlyCollection<string> changed)
    {
        if (!changed.Any(key => GuestRequestOptions.Keys.Contains(key, StringComparer.Ordinal))) return;
        services.Requests?.Refresh();
        if (services.Access is not { } access) return;
        var now = services.Editor.Effective();
        access.Log.Record("guest-requests-changed", AccessControlMiddleware.CallerOf(context).Name, AccessControlMiddleware.Address(context),
            string.Join(", ", GuestRequestOptions.Keys.Where(key => changed.Contains(key, StringComparer.Ordinal)).Select(key => key + " = " + (now.GetValueOrDefault(key) is { Length: > 0 } value ? value : "(empty)"))));
    }

    internal static void Map(RouteGroupBuilder group, ApiV1Services services, ApiJsonContext json)
    {
        IResult Problem(int status, string detail) => Results.Json(new ProblemResponse(detail), json.ProblemResponse, statusCode: status);
        IResult Answer(JsonObject value, int status = 200) => Results.Json(value, json.JsonObject, statusCode: status);
        IResult Unavailable() => Problem(503, "Requests are not available in this host.");
        async Task<IResult> Guard(HttpContext context, Func<RequestsV1Services, Task<IResult>> action)
        {
            context.Response.Headers.CacheControl = "no-store";
            if (services.Requests is not { } requests) return Unavailable();
            try { return await action(requests).ConfigureAwait(false); }
            catch (ApiProblem error) { return Problem(error.StatusCode, error.Message); }
            catch (BackupDecodeException error) { return Problem(400, error.Message); }
            catch (GuestRequestsOffException error) { return Problem(409, error.Message); }
            catch (GuestRequestsBusyException error) { context.Response.Headers.RetryAfter = "5"; return Problem(503, error.Message); }
            catch (ImportUnavailableException error) { return Problem(503, error.Message); }
            catch (ArgumentException error) { return Problem(400, error.Message); }
            catch (BadHttpRequestException error) { return Problem(error.StatusCode is >= 400 and < 500 ? error.StatusCode : 400, error.Message); }
            catch (InvalidDataException error)
            {
                return error.Message.Contains("limit", StringComparison.OrdinalIgnoreCase)
                    ? Problem(413, "Backup file is larger than 16 MiB") : Problem(400, "The multipart upload could not be read: " + error.Message);
            }
        }
        static IReadOnlyCollection<long> BodyIds(JsonObject body) => (body["ids"] as JsonArray ?? [])
            .Select(node => node is JsonValue value && value.TryGetValue<long>(out var id) ? id : 0).Where(id => id > 0).ToArray();

        // What a submit answers: counts per outcome, the first 200 titles with what became of them, and the allowance left.
        static JsonObject Submitted(GuestSubmitResult result, IReadOnlySet<long> approved)
        {
            var counts = new JsonObject();
            foreach (var state in new[] { "requested", "joined", "already", "available", "declined", "over-limit", "queue-full", "invalid" })
                counts[state.Replace('-', '_')] = result.Outcomes.Count(outcome => outcome.State == state);
            return new JsonObject
            {
                ["counts"] = counts,
                ["auto_approved"] = approved.Count,
                ["titles"] = new JsonArray(result.Outcomes.Where(outcome => outcome.Title.Length > 0).Take(200).Select(outcome => (JsonNode)new JsonObject
                {
                    ["title"] = outcome.Title, ["result"] = outcome.State, ["request_id"] = outcome.RequestId,
                    ["status"] = outcome.RequestId is { } id && approved.Contains(id) ? GuestRequests.Approved : outcome.Status.Length > 0 ? outcome.Status : null,
                    ["note"] = outcome.Note,
                }).ToArray()),
                ["limit"] = new JsonObject
                {
                    ["limit"] = result.Limit, ["days"] = result.LimitDays, ["used"] = result.Used, ["unlimited"] = result.Limit == 0,
                    ["remaining"] = result.Limit == 0 ? null : Math.Max(0, result.Limit - result.Used),
                },
            };
        }

        // The one way a guest's titles are stored. Order: who (403), the submit count (429, before the body), the body,
        // then the guest's credential asked again under the account lock WITH the write. Auto-approved requests are
        // handed to the import after the lock is released (an import start is not a short write).
        async Task<IResult> Send(HttpContext context, RequestsV1Services requests, string origin, Func<Task<IReadOnlyList<JsonObject>>> read)
        {
            if (services.Access is not { } access) return Unavailable();
            var caller = AccessControlMiddleware.CallerOf(context);
            if (Requester(context, services) is not { } requester) return Problem(403, GuestsOnly);
            if (requests.Submits.Hit(requester.Key) is { } retry)
            {
                context.Response.Headers.RetryAfter = Math.Max(1, (int)Math.Ceiling(retry.TotalSeconds)).ToString(CultureInfo.InvariantCulture);
                return Problem(429, "Too many requests were sent from this guest; wait a few minutes.");
            }
            var recheck = context.Items.TryGetValue(AccessControlMiddleware.RecheckItem, out var value) ? value as CredentialRecheck : null;
            // 0.6.2 (review of f86ee4b): nothing of the body (up to 16 MiB of a backup) is read for a send that cannot be
            // stored anyway: requests switched off, or a guest who no longer stands. Both are asked again with the write.
            if (!requests.Requests.Options().Enabled) return Problem(409, new GuestRequestsOffException().Message);
            if (!access.Accounts.WhileGuest(caller, caller.SessionEpoch, recheck?.PortalStands, () => { })) return Problem(403, Ended);
            var rows = await read().ConfigureAwait(false);
            GuestSubmitResult? result = null;
            if (!access.Accounts.WhileGuest(caller, caller.SessionEpoch, recheck?.PortalStands, () => result = requests.Requests.Submit(requester, rows, origin)) || result is null)
                return Problem(403, Ended);
            var asked = result.Outcomes.Count(outcome => outcome.State is "requested" or "joined");
            if (asked > 0)
                access.Log.Record("guest-request-sent", requester.Name, AccessControlMiddleware.Address(context), asked.ToString(CultureInfo.InvariantCulture) + " title(s) requested"
                    + (origin == "backup" ? " from a backup" : "") + (result.AutoApprove.Count > 0 ? ", auto-approved" : ""));
            var approved = new HashSet<long>();
            // GST-3: an auto-approved guest's requests skip the admin queue. The import decides each title by its own
            // automatic gate; when the import cannot start they simply stay pending for an admin.
            foreach (var batch in result.AutoApprove.Chunk(GuestRequests.MaxBatch))
            {
                try
                {
                    // 0.6.2 (security read 58, finding 8): the guest is asked again directly before each batch is handed over.
                    var done = requests.Requests.ApproveAutomatic(batch, requester, () => access.Accounts.WhileGuest(caller, caller.SessionEpoch, recheck?.PortalStands, () => { }));
                    foreach (var id in (done["ids"] as JsonArray ?? []).Select(node => node!.GetValue<long>())) approved.Add(id);
                }
                catch (Exception error) when (error is ImportUnavailableException or IOException or UnauthorizedAccessException) { break; }
            }
            return Answer(Submitted(result, approved), asked > 0 ? 201 : 200);
        }

        // ---- guests -----------------------------------------------------------------------------------------------------

        group.MapGet("/guest/requests", (Func<HttpContext, Task<IResult>>)(context => Guard(context, requests =>
                Task.FromResult(Requester(context, services) is { } requester ? Answer(requests.Requests.Mine(requester)) : Problem(403, GuestsOnly)))))
            .WithName("listMyGuestRequests")
            .WithSummary("0.6.2, for a guest: the guest's OWN requests, newest first (id, title, status pending / approved / completed / declined, requested_at, updated_at, finished_at, an admin's note on a decline, progress while approved, entry_id once it is in the library, other_requesters as a number) and allowance (enabled, limit, days, used, remaining, unlimited, auto_approve). Never another guest's request or name. Admins read all requests at /api/v1/requests.")
            .Produces<JsonObject>(StatusCodes.Status200OK)
            .Produces<ProblemResponse>(StatusCodes.Status403Forbidden)
            .Produces<ProblemResponse>(StatusCodes.Status503ServiceUnavailable);

        group.MapPost("/guest/requests", (Func<HttpContext, Task<IResult>>)(context => Guard(context, requests => Send(context, requests, "title", async () =>
            {
                var body = await ManualDecisionsV1Endpoints.Body(context).ConfigureAwait(false);
                var titles = body["titles"] as JsonArray ?? (body["title"] is JsonValue ? new JsonArray(body.DeepClone()) : new JsonArray());
                if (titles.Count == 0) throw new ApiProblem(400, "Send {\"title\": \"...\"} or {\"titles\": [{\"title\": \"...\", \"author\": \"...\"}]}.");
                if (titles.Count > 50) throw new ApiProblem(400, "Send at most 50 titles at a time, or import a backup.");
                // A typed title carries its name, people and description only: no source and no address of the guest's choosing.
                return titles.Select(node => node switch
                {
                    JsonValue text when text.TryGetValue<string>(out var title) => new JsonObject { ["title"] = title },
                    JsonObject item => new JsonObject { ["title"] = item["title"]?.DeepClone(), ["author"] = item["author"]?.DeepClone(), ["artist"] = item["artist"]?.DeepClone(), ["description"] = item["description"]?.DeepClone() },
                    _ => new JsonObject(),
                }).ToList();
            }))))
            .Accepts<JsonObject>("application/json")
            .WithName("sendGuestRequests")
            .WithSummary("0.6.2, for a guest: ask for titles (body {title} or {titles: [{title, author, description} or \"title\"]}, at most 50). Only stores requests; nothing is searched or imported until an admin approves (or the guest is auto-approved, GUEST_REQUEST_AUTO_APPROVE). The answer says per title: requested, joined (somebody asked already; you are listed too), already, available (in the library), declined (an admin declined it for you; not queued again), over-limit (GUEST_REQUEST_LIMIT) or queue-full, with the counts and what is left of the limit. 409 while GUEST_REQUESTS is off, 429 after 10 sends in 10 minutes, 403 when the guest access ended meanwhile.")
            .Produces<JsonObject>(StatusCodes.Status200OK)
            .Produces<JsonObject>(StatusCodes.Status201Created)
            .Produces<ProblemResponse>(StatusCodes.Status400BadRequest)
            .Produces<ProblemResponse>(StatusCodes.Status403Forbidden)
            .Produces<ProblemResponse>(StatusCodes.Status409Conflict)
            .Produces<ProblemResponse>(StatusCodes.Status429TooManyRequests)
            .Produces<ProblemResponse>(StatusCodes.Status503ServiceUnavailable);

        group.MapPost("/guest/requests/mihon-backup", (Func<HttpContext, Task<IResult>>)(context => Guard(context, requests => Send(context, requests, "backup", async () =>
            {
                var request = context.Request;
                // Before a byte of the body is read: one backup per guest and two in all at a time; the rest is told to retry.
                using var turn = requests.Backups.TryEnter(Requester(context, services)?.Key ?? "", out var own);
                if (turn is null)
                {
                    context.Response.Headers.RetryAfter = own ? "10" : "5";
                    throw own ? new ApiProblem(429, "A backup of yours is still being read. Wait until it has finished, then send the next one.")
                        : new ApiProblem(503, "AutoSourcarr is reading other guests' backups. Retry shortly.");
                }
                string? filename; byte[] data;
                if (request.HasFormContentType)
                {
                    if (context.Features.Get<IHttpMaxRequestBodySizeFeature>() is { IsReadOnly: false } limit) limit.MaxRequestBodySize = GuestBackupBytes + 1024 * 1024;
                    // A slow form upload must not hold a backup turn (one per guest, two in all) for longer than the
                    // raw upload may take: the same 45 seconds, then 408.
                    using var deadline = CancellationTokenSource.CreateLinkedTokenSource(context.RequestAborted);
                    deadline.CancelAfter(TimeSpan.FromSeconds(45));
                    try
                    {
                        var form = await request.ReadFormAsync(new FormOptions { MultipartBodyLengthLimit = GuestBackupBytes + 1024 * 1024 }, deadline.Token).ConfigureAwait(false);
                        var file = form.Files["file"] ?? form.Files.FirstOrDefault() ?? throw new ApiProblem(400, "Choose a .tachibk or .proto.gz backup file.");
                        if (file.Length > GuestBackupBytes) throw new ApiProblem(413, "Backup file is larger than 16 MiB");
                        filename = file.FileName;
                        using var buffer = new MemoryStream();
                        await using (var stream = file.OpenReadStream()) await stream.CopyToAsync(buffer, deadline.Token).ConfigureAwait(false);
                        data = buffer.ToArray();
                    }
                    catch (OperationCanceledException) when (!context.RequestAborted.IsCancellationRequested)
                    {
                        throw new ApiProblem(408, "The backup upload did not finish in time; choose the file again");
                    }
                }
                else
                {
                    var encoded = request.Headers["X-Filename-Utf8"].ToString();
                    try { filename = encoded.Length > 0 ? Uri.UnescapeDataString(encoded) : request.Headers["X-Filename"].ToString(); }
                    catch (UriFormatException) { throw new ApiProblem(400, "Invalid UTF-8 backup filename"); }
                    data = await ApiJson.ReadUploadAsync(request, GuestBackupBytes, "Backup file is larger than 16 MiB", "The backup upload did not finish in time; choose the file again").ConfigureAwait(false);
                }
                if (data.Length == 0) throw new ApiProblem(400, "Backup file is empty");
                ImportRuns.CheckedFilename(filename);
                // Cut down before it is decoded (GuestRequestBackup.Reduce): unpacked up to 24 MiB, refused at title 5,001
                // while scanning, and only the fields a request keeps reach the decoder; chapters, history and tracking
                // are never built. Then dropped: the file is not kept, only the titles that become requests.
                var library = MihonBackupReader.Read(GuestRequestBackup.Reduce(data, GuestRequests.MaxRowsPerSubmit));
                return library.Manga.Select(manga => manga.ToJson()).ToList();
            }))))
            .WithMetadata(ApiJson.BoundedUploadMetadata)
            .WithName("sendGuestBackupRequests")
            .WithSummary("0.6.2, for a guest: send a Mihon .tachibk or Tachiyomi .proto.gz backup (raw body with X-Filename / X-Filename-Utf8, or multipart field \"file\"; at most 16 MiB and 5,000 titles). Every library title of it becomes a request; the file is not kept and nothing is searched or imported until an admin approves (or the guest is auto-approved). Same answer and refusals as sending titles.")
            .Produces<JsonObject>(StatusCodes.Status200OK)
            .Produces<JsonObject>(StatusCodes.Status201Created)
            .Produces<ProblemResponse>(StatusCodes.Status400BadRequest)
            .Produces<ProblemResponse>(StatusCodes.Status403Forbidden)
            .Produces<ProblemResponse>(StatusCodes.Status409Conflict)
            .Produces<ProblemResponse>(StatusCodes.Status413PayloadTooLarge)
            .Produces<ProblemResponse>(StatusCodes.Status429TooManyRequests)
            .Produces<ProblemResponse>(StatusCodes.Status503ServiceUnavailable);

        // ---- admins -----------------------------------------------------------------------------------------------------

        // 0.6.2 (security read 58, finding 8): what the report routes ask (ReportsV1Endpoints.Ended): admin reach, asked
        // again after the body and directly before the effect. A session, key or token that ended while the body was on
        // its way approves, declines and reopens nothing. Null: the caller still stands.
        IResult? AdminEnded(HttpContext context, long? epoch)
        {
            if (services.Access is not { } access || !context.Items.ContainsKey(AccessControlMiddleware.CallerItem)) return null; // a host without accounts: the admin token was checked
            var caller = AccessControlMiddleware.CallerOf(context);
            var recheck = context.Items.TryGetValue(AccessControlMiddleware.RecheckItem, out var value) ? value as CredentialRecheck : null;
            return caller.AdminReach && access.Accounts.WhileValid(caller, epoch, ownerOnly: false, recheck?.ConfiguredAdminToken, recheck?.PortalStands, () => { }) ? null
                : Problem(MaintenanceV1Endpoints.RefusalStatus(context), MaintenanceV1Endpoints.RefusalText(context, MaintenanceV1Endpoints.NoLongerAdmin));
        }

        JsonObject Rules(RequestsV1Services requests)
        {
            var options = requests.Requests.Options();
            return new JsonObject
            {
                ["enabled"] = options.Enabled, ["limit"] = options.Limit, ["days"] = options.LimitDays,
                ["limits"] = new JsonObject(options.Limits.Select(pair => KeyValuePair.Create(pair.Key, (JsonNode?)JsonValue.Create(pair.Value)))),
                ["auto_approve"] = new JsonArray(options.AutoApprove.Order(StringComparer.Ordinal).Select(entry => (JsonNode?)JsonValue.Create(entry)).ToArray()),
                ["auto_approve_unlimited"] = options.AutoApproveUnlimited, ["import_ready"] = services.Imports?.Runs.Library is not null,
            };
        }

        group.MapGet("/requests", (Func<HttpContext, Task<IResult>>)(context => Guard(context, requests =>
            {
                var answer = requests.Requests.List();
                answer["rules"] = Rules(requests);
                return Task.FromResult(Answer(answer));
            })))
            .WithName("listGuestRequests")
            .WithSummary("0.6.2, for admins: the open guest requests (pending first, oldest first; at most 200), each with every requester (identity, name, requested_at), everything an approval hands to the import (title, author, artist, description, genre, publication_status; never a source or an address) and supplied_by (the identity whose row it is), its import run once approved, counts per status, and rules: the request settings in force (GUEST_REQUESTS, GUEST_REQUEST_LIMIT, _LIMIT_DAYS, _LIMITS, _AUTO_APPROVE, _AUTO_APPROVE_UNLIMITED) and import_ready (false: MAIN_SUWAYOMI_URL is not set, so nothing can be approved).")
            .Produces<JsonObject>(StatusCodes.Status200OK)
            .Produces<ProblemResponse>(StatusCodes.Status503ServiceUnavailable);

        group.MapPost("/requests/list", (Func<HttpContext, Task<IResult>>)(context => Guard(context, async requests =>
            {
                var body = await ManualDecisionsV1Endpoints.Body(context).ConfigureAwait(false);
                var limit = ManualDecisionsV1Endpoints.BodyLong(body, "limit");
                return Answer(requests.Requests.List(ManualDecisionsV1Endpoints.BodyText(body, "status"), limit > 0 ? (int)Math.Min(limit, 500) : 200,
                    (int)Math.Min(int.MaxValue, Math.Max(0, ManualDecisionsV1Endpoints.BodyLong(body, "offset")))));
            })))
            .Accepts<JsonObject>("application/json")
            .WithName("pageGuestRequests")
            .WithSummary("0.6.2, for admins: one page of guest requests ({status: open, archived (completed and declined together), pending, approved, completed or declined; limit up to 500; offset} in the body). Finished ones newest first. archive says what is kept of them: the newest 2,000 finished requests of the last 180 days (open requests, and finished ones that still count toward a guest's limit, are never removed).")
            .Produces<JsonObject>(StatusCodes.Status200OK)
            .Produces<ProblemResponse>(StatusCodes.Status400BadRequest);

        group.MapPost("/requests/approve", (Func<HttpContext, Task<IResult>>)(context => Guard(context, async requests =>
            {
                var epoch = AccessControlMiddleware.CallerOf(context).SessionEpoch;
                var body = await ManualDecisionsV1Endpoints.Body(context).ConfigureAwait(false);
                var caller = AccessControlMiddleware.CallerOf(context);
                var actor = ManualDecisionsV1Endpoints.Actor(context);
                if (AdminEnded(context, epoch) is { } ended) return ended;
                var result = requests.Requests.Approve(BodyIds(body), actor, actor.Name);
                if (result["approved"]!.GetValue<int>() == 0) return Problem(409, "None of these requests is waiting for approval any more (somebody decided them already).");
                services.Access?.Log.Record("guest-request-decided", caller.Name, AccessControlMiddleware.Address(context),
                    "approved " + result["approved"]!.GetValue<int>().ToString(CultureInfo.InvariantCulture) + " request(s), import " + result["import_id"]!.GetValue<string>());
                return Answer(result, 202);
            })))
            .Accepts<JsonObject>("application/json")
            .WithName("approveGuestRequests")
            .WithSummary("0.6.2, for admins: approve pending guest requests (body {ids: [..]}, at most 500). They go to the normal backup import as one run with you as its actor (import_id, task_id): titles the import's automatic rules accept are added to the main library, the others wait in the Imports review like any import. Each request follows its row: completed when it is in the library, declined when you skip the row. 409 when none was pending, 503 when the import cannot start (MAIN_SUWAYOMI_URL not set); then nothing was approved.")
            .Produces<JsonObject>(StatusCodes.Status202Accepted)
            .Produces<ProblemResponse>(StatusCodes.Status400BadRequest)
            .Produces<ProblemResponse>(StatusCodes.Status409Conflict)
            .Produces<ProblemResponse>(StatusCodes.Status503ServiceUnavailable);

        foreach (var (path, name, summary, change) in new (string, string, string, Func<GuestRequests, JsonObject, string, JsonObject>)[]
        {
            ("decline", "declineGuestRequests", "decline guest requests that are pending, or approved and not finished (body {ids: [..], note: a short reason the guest reads}). The request stays declined for its requesters: the same title is not queued for them again. An import run that was already started is left as it is.",
                (requests, body, by) => requests.Decline(BodyIds(body), by, ManualDecisionsV1Endpoints.BodyText(body, "note"))),
            ("reopen", "reopenGuestRequests", "take a decline back (body {ids: [..]}): the requests are pending again for all their requesters, unless the same title has an open request meanwhile.",
                (requests, body, by) => requests.Reopen(BodyIds(body), by)),
        })
        {
            group.MapPost("/requests/" + path, (Func<HttpContext, Task<IResult>>)(context => Guard(context, async requests =>
                {
                    var epoch = AccessControlMiddleware.CallerOf(context).SessionEpoch;
                    var body = await ManualDecisionsV1Endpoints.Body(context).ConfigureAwait(false);
                    var caller = AccessControlMiddleware.CallerOf(context);
                    if (AdminEnded(context, epoch) is { } ended) return ended;
                    var result = change(requests.Requests, body, ManualDecisionsV1Endpoints.Actor(context).Name);
                    var count = result[path == "decline" ? "declined" : "reopened"]!.GetValue<int>();
                    if (count > 0)
                        services.Access?.Log.Record("guest-request-decided", caller.Name, AccessControlMiddleware.Address(context),
                            (path == "decline" ? "declined " : "reopened ") + count.ToString(CultureInfo.InvariantCulture) + " request(s)");
                    return Answer(result);
                })))
                .Accepts<JsonObject>("application/json")
                .WithName(name)
                .WithSummary("0.6.2, for admins: " + summary)
                .Produces<JsonObject>(StatusCodes.Status200OK)
                .Produces<ProblemResponse>(StatusCodes.Status400BadRequest);
        }
    }
}

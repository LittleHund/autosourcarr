using System.Globalization;
using System.Text.Json.Nodes;
using AutoSourcarr.Api.Http;
using AutoSourcarr.Api.Security;
using AutoSourcarr.Core.Accounts;
using AutoSourcarr.Core.Catalogue.Maintenance;
using AutoSourcarr.Core.Jobs;
using AutoSourcarr.Core.Matching.Manual;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using static AutoSourcarr.Api.Endpoints.ManualDecisionsV1Endpoints;

namespace AutoSourcarr.Api.Endpoints;

/// <summary>What the maintenance routes need (null answers 503).</summary>
public sealed class MaintenanceV1Services
{
    public required CatalogueMaintenance Maintenance { get; init; }
    public required ManualDecisions Manual { get; init; }
    /// <summary>cached_subbed_payload: the last main-library snapshot (entry deletion refuses subscribed entries unless forced).</summary>
    public Func<JsonObject>? SubbedPayload { get; init; }
    /// <summary>Asks for a background refresh of the main-library snapshot when it is missing or stale.</summary>
    public Action? RefreshSubbed { get; init; }
    /// <summary>Clears every cached cover (reset-covers); answers the files removed.</summary>
    public Func<CancellationToken, Task<int>>? ClearCovers { get; init; }
}

/// <summary>
/// Phase 8 catalogue maintenance under /api/v1: previewed and confirmed manual resets (reset-all-manual-actions,
/// reset-manual-groups, reset-manual-matches), the database resets (as exclusive jobs), cover reset, and entry
/// maintenance (delete, detach or promote records, clear a source match). Resets are owner/admin only; cross-site
/// writes are refused for all /api/v1 writes by CrossSiteWritePolicy.
/// </summary>
internal static class MaintenanceV1Endpoints
{
    /// <summary>
    /// Not cancellable; nothing else writes while the catalogue is cleared: the job stops background work itself
    /// (StopBackgroundAsync pauses the queue). 0.5.3: long-running instead of exclusive, so it starts at once instead of
    /// waiting for long background jobs (continuous discovery) that never finish on their own.
    /// </summary>
    private static readonly SemaphoreSlim ResetGate = new(1, 1);
    public static readonly JobType DatabaseResetJob = new("database-reset", "Reset database", JobPriority.High,
        JobFlags.LongRunning, StallTimeout: TimeSpan.FromHours(2), Cancellable: false);
    public static readonly JobType FullResetJob = new("database-full-reset", "Full reset", JobPriority.High,
        JobFlags.LongRunning, StallTimeout: TimeSpan.FromHours(2), Cancellable: false);

    /// <summary>Resets need an owner or admin account (not a script key); without accounts the admin token was already checked.</summary>
    internal static bool OwnerOrAdmin(HttpContext context) => !context.Items.ContainsKey(AccessControlMiddleware.CallerItem)
        || AccessControlMiddleware.CallerOf(context).Role is Role.Owner or Role.Admin;

    /// <summary>
    /// 0.6.1 (audit s41): the session epoch this request was authenticated under, to be read before the body. For a
    /// session or Basic caller it is the one the access check saw; the owner behind a sign-in portal has no session, so
    /// the account's epoch is read here (a changed owner or an owner reset raises it). Null for keys, tokens and an
    /// admin the portal's groups name: nothing of theirs is tied to an account.
    /// </summary>
    internal static long? ArrivalEpoch(HttpContext context, AutoSourcarr.Core.Accounts.AccountStore? accounts)
    {
        var caller = AccessControlMiddleware.CallerOf(context);
        return caller.SessionEpoch ?? (caller is { Via: "external", KeyId: not null } ? accounts?.EpochOf(caller.KeyId) : null);
    }

    /// <summary>
    /// 0.6.1 (audit s41): <see cref="OwnerOrAdmin"/> decided together with the write. The first check ran when the request
    /// arrived; the body came after it (a body can be sent slowly). For an account the role and the sign-in
    /// (<paramref name="epoch"/> from <see cref="ArrivalEpoch"/>) are checked again under the account lock and
    /// <paramref name="write"/> runs under it, so a role change, a handover, a password change or a sign-out happens
    /// completely before it or after it. The admin token, an admin key and an admin named by the portal's groups have
    /// no account to check again. False: refused, nothing ran. Only for a short write.
    /// </summary>
    /// <remarks>0.6.1 (audit s42): no caller just writes any more. The admin token, an admin key and a user of the sign-in
    /// portal are asked again under the same lock (<c>AccountStore.WhileValid</c>: the token by its proof, the key by its
    /// row, the portal user by what this side decides); a token regenerated or a key revoked while the request waited
    /// is refused (<see cref="RefusalStatus"/>, <see cref="CredentialGone"/>).</remarks>
    internal static bool AsOwnerOrAdmin(HttpContext context, AutoSourcarr.Core.Accounts.AccountStore? accounts, long? epoch, Action write) =>
        OwnerOrAdmin(context) && WhileValid(context, accounts, epoch, ownerOnly: false, write);

    /// <summary>0.6.1 (audit s42): the same gate for what only the owner account does (owner-only settings, the permanent
    /// admin key): the owner lock is held too. The caller's role was already compared by the route.</summary>
    internal static bool AsOwner(HttpContext context, AutoSourcarr.Core.Accounts.AccountStore? accounts, long? epoch, Action write) =>
        WhileValid(context, accounts, epoch, ownerOnly: true, write);

    // The one place a gated write asks "does this caller's credential still stand" (every caller kind, one rule).
    private static bool WhileValid(HttpContext context, AutoSourcarr.Core.Accounts.AccountStore? accounts, long? epoch, bool ownerOnly, Action write)
    {
        // A host without accounts or without the access check (tests, tools): there is no credential of ours to ask again.
        if (accounts is null || !context.Items.ContainsKey(AccessControlMiddleware.CallerItem)) { write(); return true; }
        var recheck = context.Items.TryGetValue(AccessControlMiddleware.RecheckItem, out var value) ? value as CredentialRecheck : null;
        return accounts.WhileValid(AccessControlMiddleware.CallerOf(context), epoch, ownerOnly, recheck?.ConfiguredAdminToken, recheck?.PortalStands, write);
    }

    internal const string CredentialGone = "This credential is no longer valid: the admin token was regenerated, or the key was revoked, while this request was waiting. Nothing was done.";

    /// <summary>0.6.1 (audit s42): how a refused gate is answered. A token or key that passed the role rule and was refused
    /// has stopped being valid: 401 and <see cref="CredentialGone"/>. Everyone else: 403 and the route's own text.</summary>
    internal static bool CredentialRefused(HttpContext context) =>
        context.Items.ContainsKey(AccessControlMiddleware.CallerItem) && AccessControlMiddleware.CallerOf(context) is { Via: "admin-token" or "key", Role: Role.Admin };
    internal static int RefusalStatus(HttpContext context) => CredentialRefused(context) ? 401 : 403;
    internal static string RefusalText(HttpContext context, string otherwise) => CredentialRefused(context) ? CredentialGone : otherwise;

    /// <summary>0.6.1 (audit s41): the owner-or-admin rule asked again after a request body or another wait, immediately before the effect.</summary>
    internal static bool StillOwnerOrAdmin(HttpContext context, AutoSourcarr.Core.Accounts.AccountStore? accounts, long? epoch) => AsOwnerOrAdmin(context, accounts, epoch, () => { });

    internal const string NoLongerAdmin = "Your account is no longer an admin, or your sign-in changed while this request was waiting. Nothing was done. Sign in again.";

    internal static void Map(RouteGroupBuilder group, ApiV1Services services, ApiJsonContext json, MaintenanceV1Services? maintenance)
    {
        IResult Problem(int status, string detail) => Results.Json(new ProblemResponse(detail), json.ProblemResponse, statusCode: status);
        IResult Unavailable() => Problem(503, "Catalogue maintenance is not available in this host.");
        IResult Answer(JsonObject value, int status = 200) => Results.Json(value, json.JsonObject, statusCode: status);
        IResult Forbidden() => Problem(403, "Only the owner or an admin account can reset decisions or the database.");
        IResult Guard(Func<IResult> action)
        {
            try { return action(); }
            catch (KeyNotFoundException error) { return Problem(404, error.Message); }
            catch (StaleManualPreviewException error) { return Problem(409, error.Message); }
            catch (ManualDecisionUnavailableException error) { return Problem(503, error.Message); }
            catch (ManualDecisionConflictException error) { return Problem(409, error.Message); }
            catch (ArgumentException error) { return Problem(400, error.Message); }
        }

        foreach (var (path, scope, name, title) in new[]
        {
            ("reset-all-manual-actions", ManualResetScope.All, "AllManualActions", "every saved manual decision (matches, groups, titles, separate rules, reviews, rejected chapters and imports, deleted-record suppression)"),
            ("reset-manual-groups", ManualResetScope.Groups, "ManualGroups", "the manual groups (matches stay attached and bound)"),
            ("reset-manual-matches", ManualResetScope.Matches, "ManualMatches", "the manual matches and groups (records stay attached as automatic ones)"),
        })
        {
            group.MapGet("/maintenance/" + path, (Func<HttpContext, IResult>)(context =>
                {
                    context.Response.Headers.CacheControl = "no-store";
                    if (maintenance is null) return Unavailable();
                    return OwnerOrAdmin(context) ? Guard(() => Answer(maintenance.Manual.PreviewReset(scope))) : Forbidden();
                }))
                .WithName("preview" + name + "Reset")
                .WithSummary("Preview of resetting " + title + ": counts per kind and the preview_token the confirmation must send back.")
                .Produces<JsonObject>(StatusCodes.Status200OK)
                .Produces<ProblemResponse>(StatusCodes.Status403Forbidden);

            group.MapPost("/maintenance/" + path, (Func<HttpContext, Task<IResult>>)(async context =>
                {
                    if (maintenance is null) return Unavailable();
                    if (!OwnerOrAdmin(context)) return Forbidden();
                    var arrived = ArrivalEpoch(context, services.Access?.Accounts);
                    JsonObject body;
                    try { body = await Body(context).ConfigureAwait(false); }
                    catch (ApiProblem error) { return Problem(error.StatusCode, error.Message); }
                    // 0.6.1 (audit s41): the body came after the owner-or-admin check; asked again for the sign-in the request arrived with.
                    if (!StillOwnerOrAdmin(context, services.Access?.Accounts, arrived)) return Problem(RefusalStatus(context), RefusalText(context, NoLongerAdmin));
                    // Never automatic: an explicit confirm plus the token of the preview the user saw (0.4.5 sent it as revision).
                    var token = BodyText(body, "preview_token") is { Length: > 0 } given ? given : BodyText(body, "revision");
                    if (!BodyFlag(body, "confirm") || token.Length == 0)
                        return Problem(400, "Confirm the reset: send {\"confirm\": true, \"preview_token\": \"...\"} from its preview.");
                    var actor = Actor(context);
                    return Guard(() => Answer(maintenance.Manual.Reset(scope, token, actor)));
                }))
                .Accepts<JsonObject>("application/json")
                .WithName("reset" + name)
                .WithSummary("Forget " + title + " after the preview was confirmed: body {confirm: true, preview_token}. Refused (409) when the decisions changed since the preview.")
                .Produces<JsonObject>(StatusCodes.Status200OK)
                .Produces<ProblemResponse>(StatusCodes.Status400BadRequest)
                .Produces<ProblemResponse>(StatusCodes.Status409Conflict);
        }

        foreach (var (path, full, name) in new[] { ("reset-database", false, "resetDatabase"), ("full-reset", true, "fullResetDatabase") })
        {
            // Hard rule 1: a database reset is previewed too. The preview counts the saved manual decisions (a full reset
            // forgets them; a normal reset restores them, those whose work is not back yet wait for it) and its token is
            // their content revision, so a reset never runs over decisions changed after the preview the user saw.
            group.MapGet("/maintenance/" + path, (Func<HttpContext, IResult>)(context =>
                {
                    context.Response.Headers.CacheControl = "no-store";
                    if (maintenance is null) return Unavailable();
                    if (!OwnerOrAdmin(context)) return Forbidden();
                    return Guard(() =>
                    {
                        var preview = maintenance.Manual.PreviewReset(ManualResetScope.All);
                        preview["scope"] = full ? "full-reset" : "reset-database";
                        preview["manual_decisions"] = full ? "forgotten" : "restored; those whose work is not back yet stay saved and are re-attached when it returns";
                        // 0.5.3: what the reset clears besides decisions, so the confirmation can say it in numbers.
                        preview["clears"] = maintenance.Maintenance.ResetImpact();
                        return Answer(preview);
                    });
                }))
                .WithName("preview" + char.ToUpperInvariant(name[0]) + name[1..])
                .WithSummary("Preview of " + (full ? "a full reset" : "a database reset") + ": the saved manual decisions per kind and the preview_token the confirmation must send back.")
                .Produces<JsonObject>(StatusCodes.Status200OK)
                .Produces<ProblemResponse>(StatusCodes.Status403Forbidden);

            group.MapPost("/maintenance/" + path, (Func<HttpContext, Task<IResult>>)(async context =>
                {
                    if (maintenance is null) return Unavailable();
                    if (!OwnerOrAdmin(context)) return Forbidden();
                    var arrived = ArrivalEpoch(context, services.Access?.Accounts);
                    JsonObject body;
                    try { body = await Body(context).ConfigureAwait(false); }
                    catch (ApiProblem error) { return Problem(error.StatusCode, error.Message); }
                    // 0.6.1 (audit s41): the body came after the owner-or-admin check; asked again for the sign-in the request arrived with.
                    if (!StillOwnerOrAdmin(context, services.Access?.Accounts, arrived)) return Problem(RefusalStatus(context), RefusalText(context, NoLongerAdmin));
                    var token = BodyText(body, "preview_token");
                    if (!BodyFlag(body, "confirm") || token.Length == 0)
                        return Problem(400, "Confirm the reset: send {\"confirm\": true, \"preview_token\": \"...\"} from its preview.");
                    string current;
                    try { current = maintenance.Manual.PreviewReset(ManualResetScope.All)["preview_token"]?.GetValue<string>() ?? ""; }
                    catch (ManualDecisionUnavailableException error) { return Problem(503, error.Message); }
                    if (current != token) return Problem(409, "The saved decisions changed since the preview; open the preview again before resetting.");
                    if (services.Jobs is not { } jobs) return Problem(503, "The job queue is not available in this host; nothing was reset.");
                    var actor = Actor(context); var catalogue = maintenance.Maintenance;
                    JobHandle handle;
                    try
                    {
                        handle = jobs.Enqueue(full ? FullResetJob : DatabaseResetJob, "", async job =>
                        {
                            // 0.4.x stop_background_tasks: queued work is cancelled and running work drained first; the queue
                            // resumes afterwards (the reset's own rebuild jobs start then).
                            // 0.5.3: one reset at a time (a normal and a full reset are different job types and would both
                            // start), and the reset waits until running work really stopped: it no longer waits as an exclusive job.
                            if (!ResetGate.Wait(0)) throw new InvalidOperationException("Another reset is already running; nothing was reset.");
                            try
                            {
                            job.Report(message: "Stopping background work");
                            var stopped = false;
                            for (var attempt = 0; attempt < 20 && !stopped; attempt++)
                                stopped = await jobs.StopBackgroundAsync(full ? "Full reset" : "Database reset", keep: job.Id).ConfigureAwait(false);
                            try
                            {
                                if (!stopped)
                                    throw new InvalidOperationException((full ? "Full reset" : "Database reset") + " not started: background work did not stop within 10 minutes; nothing was reset. Try again later.");
                                // Hard rule 1: draining can take long and decisions can change meanwhile; the preview the
                                // person confirmed must still be current when the reset starts.
                                if ((maintenance.Manual.PreviewReset(ManualResetScope.All)["preview_token"]?.GetValue<string>() ?? "") != token)
                                    throw new InvalidOperationException((full ? "Full reset" : "Database reset") + " not started: the saved decisions changed after the preview; nothing was reset. Open the preview again.");
                                // 0.6.0: the token is checked once more under the write gate, right before the clearing.
                                var result = await catalogue.ResetAsync(full, actor, message => job.Report(message: message), CancellationToken.None, token).ConfigureAwait(false);
                                job.Result((full ? "Full reset done" : "Database reset done") + ": " + result.ToJsonString());
                            }
                            finally { jobs.ResumeBackground(); }
                            }
                            finally { ResetGate.Release(); }
                        }, origin: "manual", title: full ? "Full reset" : "Reset database");
                    }
                    catch (Exception error) when (error is ObjectDisposedException or ArgumentException)
                    { return Problem(503, "The job queue is stopping; nothing was reset."); }
                    return Answer(new JsonObject { ["queued"] = true, ["task_id"] = handle.Id, ["merged"] = handle.Merged, ["full_reset"] = full }, 202);
                }))
                .Accepts<JsonObject>("application/json")
                .WithName(name)
                .WithSummary(full
                    ? "Full reset as an exclusive job (body {confirm: true, preview_token}): clears the catalogue and every decision, keeps configuration and main-library subscriptions."
                    : "Database reset as an exclusive job (body {confirm: true, preview_token}): clears entries, automatic matches and titles, merge/split history and caches; keeps subscriptions, manual matches and groups (restored), deleted-record suppression and mixed-entry reviews; re-attaches different-works reviews, separate rules, manual titles, scopes and aliases to the restored works; those whose work is not back yet stay saved and re-attach when it returns.")
                .Produces<JsonObject>(StatusCodes.Status202Accepted)
                .Produces<ProblemResponse>(StatusCodes.Status400BadRequest)
                .Produces<ProblemResponse>(StatusCodes.Status403Forbidden)
                .Produces<ProblemResponse>(StatusCodes.Status409Conflict);
        }

        group.MapPost("/maintenance/reset-covers", (Func<HttpContext, Task<IResult>>)(async context =>
            {
                if (maintenance?.ClearCovers is not { } clear) return Unavailable();
                if (!OwnerOrAdmin(context)) return Forbidden();
                var removed = await clear(context.RequestAborted).ConfigureAwait(false);
                return Answer(new JsonObject { ["ok"] = true, ["removed_files"] = removed });
            }))
            .WithName("resetCovers")
            .WithSummary("Invalidate every cached cover; source thumbnails are fetched again when shown.")
            .Produces<JsonObject>(StatusCodes.Status200OK);

        group.MapDelete("/entries/{entryId}", (Func<HttpContext, Task<IResult>>)(async context =>
            {
                if (maintenance is null) return Unavailable();
                if (!OwnerOrAdmin(context)) return Problem(403, "Only the owner or an admin account can delete an entry.");
                if (!TryRouteLong(context, "entryId", out var entryId)) return Problem(400, "Invalid entry id.");
                var arrived = ArrivalEpoch(context, services.Access?.Accounts);
                JsonObject body;
                try { body = await Body(context).ConfigureAwait(false); }
                catch (ApiProblem error) { return Problem(error.StatusCode, error.Message); }
                // 0.6.1 (audit s41): the body came after the owner-or-admin check; asked again for the sign-in the request arrived with.
                if (!StillOwnerOrAdmin(context, services.Access?.Accounts, arrived)) return Problem(RefusalStatus(context), RefusalText(context, NoLongerAdmin));
                if (!BodyFlag(body, "force"))
                {
                    // Deleting must not walk main Suwayomi: use the completed snapshot, refresh it when stale and fail safely.
                    var snapshot = maintenance.SubbedPayload?.Invoke();
                    var age = snapshot?["cache_age_seconds"] is JsonValue value && value.TryGetValue<double>(out var seconds) ? seconds : double.MaxValue;
                    var limit = Math.Max(5.0, services.Settings().SubbedCacheTtlSeconds);
                    if (snapshot is not null && (snapshot["ok"] is not JsonValue ok || !ok.TryGetValue<bool>(out var fresh) || !fresh || age > limit))
                    {
                        maintenance.RefreshSubbed?.Invoke();
                        return Problem(409, "Main Suwayomi library state is refreshing. Wait a moment and retry, or confirm with force to delete anyway.");
                    }
                    if (snapshot?["entry_ids"] is JsonArray subscribed && subscribed.OfType<JsonValue>().Any(id => id.TryGetValue<long>(out var subscribedId) && subscribedId == entryId))
                        return Problem(409, "This entry is in the main Suwayomi library. Repeat with force to delete it anyway.");
                }
                return Guard(() => Answer(maintenance.Maintenance.DeleteEntry(entryId, Actor(context))));
            }))
            .Accepts<JsonObject>("application/json")
            .WithName("deleteCatalogueEntry")
            .WithSummary("Delete an entry and suppress its source records so a refresh does not bring it back (owner or admin). Refused for main-library subscriptions unless the body says {force: true}.")
            .Produces<JsonObject>(StatusCodes.Status200OK)
            .Produces<ProblemResponse>(StatusCodes.Status403Forbidden)
            .Produces<ProblemResponse>(StatusCodes.Status404NotFound)
            .Produces<ProblemResponse>(StatusCodes.Status409Conflict);

        group.MapDelete("/entries/{entryId}/variants/{sourceId}/{sourceMangaId}", (Func<HttpContext, IResult>)(context =>
            {
                if (maintenance is null) return Unavailable();
                if (!TryRouteLong(context, "entryId", out var entryId) || !TryRouteLong(context, "sourceMangaId", out var mangaId)) return Problem(400, "Invalid entry or source manga id.");
                return Guard(() => Answer(maintenance.Maintenance.ClearSourceVariant(entryId, Route(context, "sourceId"), mangaId, Actor(context))));
            }))
            .WithName("clearSourceVariant")
            .WithSummary("Remove an additional source record from an entry.")
            .Produces<JsonObject>(StatusCodes.Status200OK)
            .Produces<ProblemResponse>(StatusCodes.Status404NotFound);

        group.MapPost("/entries/{entryId}/variants/{sourceId}/{sourceMangaId}/promote", (Func<HttpContext, IResult>)(context =>
            {
                if (maintenance is null) return Unavailable();
                if (!TryRouteLong(context, "entryId", out var entryId) || !TryRouteLong(context, "sourceMangaId", out var mangaId)) return Problem(400, "Invalid entry or source manga id.");
                return Guard(() => Answer(maintenance.Maintenance.PromoteVariantToPrimary(entryId, Route(context, "sourceId"), mangaId, Actor(context))));
            }))
            .WithName("promoteSourceVariant")
            .WithSummary("Use an additional record as the primary record of its source; the old primary stays as an additional record.")
            .Produces<JsonObject>(StatusCodes.Status200OK)
            .Produces<ProblemResponse>(StatusCodes.Status404NotFound);

        group.MapDelete("/entries/{entryId}/matches/{sourceId}", (Func<HttpContext, IResult>)(context =>
            {
                if (maintenance is null) return Unavailable();
                if (!TryRouteLong(context, "entryId", out var entryId)) return Problem(400, "Invalid entry id.");
                return Guard(() => Answer(maintenance.Maintenance.ClearMatch(entryId, Route(context, "sourceId"), Actor(context))));
            }))
            .WithName("clearSourceMatch")
            .WithSummary("Detach every record of one source from the entry (their manual bindings are forgotten).")
            .Produces<JsonObject>(StatusCodes.Status200OK)
            .Produces<ProblemResponse>(StatusCodes.Status404NotFound);
    }
}

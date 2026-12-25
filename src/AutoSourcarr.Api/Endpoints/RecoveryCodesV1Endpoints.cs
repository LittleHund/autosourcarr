using System.Globalization;
using System.Text;
using System.Text.Json.Nodes;
using AutoSourcarr.Api.Http;
using AutoSourcarr.Api.Security;
using AutoSourcarr.Core.Accounts;
using AutoSourcarr.Core.Backup;
using AutoSourcarr.Core.Matching.Decisions;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using static AutoSourcarr.Api.Endpoints.ManualDecisionsV1Endpoints;

namespace AutoSourcarr.Api.Endpoints;

/// <summary>
/// 0.6.1 (SET-12, AUTH-2): the backup recovery codes under /api/v1/recovery-codes. Every route is owner-only in
/// AccessPolicy and checks the owner again here, so an admin, the admin token and every key are refused. Each action
/// that shows, replaces, locks or uses the codes asks for the owner's password again (and a code from the
/// authenticator app when the owner uses two-factor sign-in); an owner who signs in through the sign-in portal and
/// has no password is taken on the portal's word. Every action is written to the security log and the decision log
/// with the account that did it. The codes leave the server only in the answers of generate, view and regenerate.
/// </summary>
internal static class RecoveryCodesV1Endpoints
{
    /// <summary>Security-log kinds of these actions (the fallback is used until SecurityLog.Kinds lists them).</summary>
    internal const string LogPrefix = "backup-codes-", FallbackKind = "recovery-codes-regenerated";
    private const string ThrottleName = "(backup recovery code)";
    /// <summary>0.6.1 (audit s40): what a backup made with older codes carried and new codes do not replace, by name.</summary>
    internal static readonly string[] CarriedSecrets =
        ["account passwords (as hashes)", "authenticator secrets of accounts with two-factor sign-in", "API keys (as fingerprints)", "ADMIN_TOKEN", "the reader token", "other secret settings", "connection secrets"];
    internal const string CarriedStaysValid = "New codes do not change what a backup made with the old codes carried: the passwords (as hashes) and authenticator secrets of every account, "
        + "ADMIN_TOKEN, the reader token, the other secret settings and the connection secrets were in those backups and stay valid. If somebody else may hold an old code and a backup file: "
        + "every account changes its password and sets two-factor sign-in up again (off, then on), and you replace ADMIN_TOKEN, the reader token and the connection secrets.";
    /// <summary>0.6.1 (audit s40): the answer when the caller stopped being the owner (or their sign-in changed) while the request was waiting.</summary>
    internal const string NoLongerOwner = "You are no longer the owner, or your sign-in changed while this request was waiting. Nothing was done. Sign in again.";

    internal static void Map(RouteGroupBuilder group, ApiV1Services services, ApiJsonContext json, BackupV1Services? backups)
    {
        IResult Problem(int status, string detail) => Results.Json(new ProblemResponse(detail), json.ProblemResponse, statusCode: status);
        IResult Answer(JsonObject value) => Results.Json(value, json.JsonObject);
        var codes = group.MapGroup("/recovery-codes");

        // Who did what: the security log (always) and the decision log (MAT-10; absent in safe mode).
        void Record(HttpContext context, string action, string detail)
        {
            var caller = AccessControlMiddleware.CallerOf(context);
            if (services.Access is { } access)
            {
                var kind = LogPrefix + action;
                var known = SecurityLog.Kinds.Contains(kind);
                access.Log.Record(known ? kind : FallbackKind, caller.Name, AccessControlMiddleware.Address(context), known ? detail : "backup recovery codes " + action + ": " + detail);
            }
            try { backups?.Decisions?.Invoke()?.Record(new DecisionEvent("recovery-codes." + action, Actor(context), [], [], detail)); }
            catch (Exception error) when (error is Microsoft.Data.Sqlite.SqliteException or InvalidOperationException or IOException) { services.Errors?.Record("Backup", "The decision log entry for a recovery-code action could not be written: " + error.Message, "recovery-codes-log"); }
        }

        // The owner, signed in as a person. Null when allowed; otherwise the refusal.
        IResult? Owner(HttpContext context, out Account? account)
        {
            account = null;
            if (backups is null || services.Access is not { } access) return Problem(503, "Recovery codes are not available in this host.");
            var caller = AccessControlMiddleware.CallerOf(context);
            if (caller.Role != Role.Owner || caller.KeyId is null || caller.Via is not ("session" or "basic" or "external"))
                return Problem(403, "Only the owner, signed in with their own account, can use the backup recovery codes.");
            account = access.Accounts.Accounts().FirstOrDefault(item => item.Id == caller.KeyId && item.Role == Role.Owner);
            // 0.6.1 (audit s41): the sign-in the request was authenticated under, not one read a few instructions later
            // (the owner behind a sign-in portal has no session: the account's epoch as read here stands for it).
            if (account is not null && caller.SessionEpoch is { } arrived) account = account with { SessionEpoch = arrived };
            return account is null ? Problem(403, "Only the owner can use the backup recovery codes.") : null;
        }

        // The fresh check: password (and code with two-factor) under the sign-in slow-down. One answer for both, so it
        // does not say which was wrong. Answers the password for the lock, or null for an owner the portal vouches for.
        async Task<(IResult? Refused, string? Password)> Fresh(HttpContext context, Account account, JsonObject body, string what)
        {
            var access = services.Access!;
            var caller = AccessControlMiddleware.CallerOf(context);
            if (caller.Via == "external") return (null, null);
            var password = body["password"] is JsonValue value && value.TryGetValue<string>(out var text) ? text : "";
            var address = AccessControlMiddleware.Address(context);
            var wait = access.Throttle.Before(address, account.Name);
            if (wait is null) return (Problem(429, "Too many attempts; wait 15 minutes."), null);
            if (wait > TimeSpan.Zero) await Task.Delay(wait.Value, context.RequestAborted).ConfigureAwait(false);
            var right = access.Accounts.VerifyPassword(account.Name, password) is { } verified && verified.Id == account.Id;
            // The code is spent only together with the right password; a recovery code of the account does not count here.
            if (right && account.TwoFactor)
            {
                try { right = access.Accounts.VerifySecondFactor(account.Id, BodyText(body, "code"), allowRecoveryCode: false, access.Throttle.KnownGood(address, account.Name)) == SecondFactor.Code; }
                catch (AccountException error) { return (Problem(409, error.Message), null); }
            }
            if (!right)
            {
                access.Log.Record("login-failed", account.Name, address, what);
                if (access.Throttle.Failed()) access.Burst?.Invoke("Many failed sign-ins in the last minutes (latest from " + address + ").");
                return (Problem(400, account.TwoFactor ? "The password or the code is wrong. Enter your password and the 6 digits your authenticator app shows now."
                    : "The password is wrong."), null);
            }
            access.Throttle.Succeeded(address, account.Name);
            return (null, password);
        }

        async Task<IResult> Guard(Func<Task<IResult>> action)
        {
            try { return await action().ConfigureAwait(false); }
            catch (BackupRefusedException error) { return Problem(error.Status, error.Message); }
            catch (ApiProblem error) { return Problem(error.StatusCode, error.Message); }
        }

        // 0.6.1 (audit s40): "the caller is the owner" was decided before the body was read and before the fresh check
        // waited in the sign-in slow-down (up to 30 s). A request that was waiting while ownership was handed over woke
        // up as the old owner and was answered the new owner's codes. Every action therefore runs through here: the
        // owner role and the session epoch of the account the request came with are checked again immediately before
        // the action, under the lock a handover, owner recovery and the owner reset take (AccountStore.AsOwner), so the
        // action runs completely before one of them or not at all. Null when it ran; otherwise the refusal.
        async Task<IResult?> AsOwner(Account account, Action action) =>
            await Task.Run(() => services.Access!.Accounts.AsOwner(account.Id, account.SessionEpoch, action)).ConfigureAwait(false) ? null : Problem(403, NoLongerOwner);

        JsonObject Status(HttpContext context, Account account)
        {
            var store = backups!.Store;
            var status = store.Codes.Status();
            var set = status["set"]?.GetValue<string>();
            var list = store.List();
            status["backups"] = new JsonObject
            {
                ["with_these_codes"] = list.Count(row => row.Secrets && row.SecretsSet == set),
                ["with_older_codes"] = list.Count(row => row.Secrets && row.SecretsSet != set),
                ["without_secrets"] = list.Count(row => !row.Secrets),
            };
            var external = AccessControlMiddleware.CallerOf(context).Via == "external";
            status["password_required"] = !external; status["two_factor"] = !external && account.TwoFactor;
            return status;
        }

        JsonObject Shown(IReadOnlyList<string> list, JsonObject status)
        {
            var text = new StringBuilder("AutoSourcarr backup recovery codes\n")
                .Append("Made: ").Append(status["created_at"]?.GetValue<string>() ?? "").Append("\n\n")
                .Append("Any ONE of these codes opens the accounts, keys and secret settings in a backup that was made while the codes were valid,\n")
                .Append("and can set a new owner password on the login page. Keep this file outside the server (a password manager or on paper):\n")
                .Append("whoever has a backup file and one code can read its secrets.\n\n");
            for (var index = 0; index < list.Count; index++) text.Append(index + 1).Append(". ").Append(list[index]).Append('\n');
            status["codes"] = new JsonArray(list.Select(code => (JsonNode?)code).ToArray());
            status["file_name"] = "autosourcarr-recovery-codes.txt";
            status["text"] = text.ToString();
            return status;
        }

        codes.MapGet("", (Func<HttpContext, IResult>)(context =>
            {
                context.Response.Headers.CacheControl = "no-store";
                if (Owner(context, out var account) is { } refused) return refused;
                try { return Answer(Status(context, account!)); }
                catch (BackupRefusedException error) { return Problem(error.Status, error.Message); }
            }))
            .WithName("getRecoveryCodes")
            .WithSummary("0.6.1, owner only: whether this instance has backup recovery codes (exists, created_at, locked, viewable, rewrap_pending), how many kept backups carry secrets for these codes, for older codes or none, and what a fresh check asks for (password_required, two_factor). Never a code.")
            .Produces<JsonObject>(StatusCodes.Status200OK)
            .Produces<ProblemResponse>(StatusCodes.Status403Forbidden);

        codes.MapPost("/generate", (Func<HttpContext, Task<IResult>>)(context => Guard(async () =>
            {
                context.Response.Headers.CacheControl = "no-store";
                if (Owner(context, out var account) is { } refused) return refused;
                var body = await Body(context).ConfigureAwait(false);
                if ((await Fresh(context, account!, body, "backup recovery codes: generate").ConfigureAwait(false)).Refused is { } wrong) return wrong;
                IReadOnlyList<string> list = [];
                if (await AsOwner(account!, () => list = backups!.Store.Codes.Generate()).ConfigureAwait(false) is { } gone) return gone;
                Record(context, "generated", "8 backup recovery codes were made; backups carry the secrets from now on");
                services.Events?.Publish("backups", new JsonObject { ["change"] = "recovery-codes" });
                return Answer(Shown(list, Status(context, account!)));
            })))
            .Accepts<JsonObject>("application/json")
            .WithName("generateRecoveryCodes")
            .WithSummary("0.6.1, owner only: make this instance's 8 backup recovery codes (body {password, code?}: the owner's password and, with two-factor sign-in, a code from the app). Answers the codes and a text file to keep outside the server. From then on every backup carries accounts, keys and secret settings, encrypted for these codes. 409 when codes exist.")
            .Produces<JsonObject>(StatusCodes.Status200OK)
            .Produces<ProblemResponse>(StatusCodes.Status400BadRequest)
            .Produces<ProblemResponse>(StatusCodes.Status403Forbidden)
            .Produces<ProblemResponse>(StatusCodes.Status409Conflict)
            .Produces<ProblemResponse>(StatusCodes.Status429TooManyRequests);

        codes.MapPost("/view", (Func<HttpContext, Task<IResult>>)(context => Guard(async () =>
            {
                context.Response.Headers.CacheControl = "no-store";
                if (Owner(context, out var account) is { } refused) return refused;
                var body = await Body(context).ConfigureAwait(false);
                if ((await Fresh(context, account!, body, "backup recovery codes: view").ConfigureAwait(false)).Refused is { } wrong) return wrong;
                IReadOnlyList<string> list = [];
                if (await AsOwner(account!, () => list = backups!.Store.Codes.View()).ConfigureAwait(false) is { } gone) return gone;
                var download = BodyFlag(body, "download");
                Record(context, download ? "downloaded" : "viewed", download ? "the backup recovery codes were downloaded as a text file" : "the backup recovery codes were shown");
                return Answer(Shown(list, Status(context, account!)));
            })))
            .Accepts<JsonObject>("application/json")
            .WithName("viewRecoveryCodes")
            .WithSummary("0.6.1, owner only: show the 8 backup recovery codes again (body {password, code?, download?}; download: true is logged as a download). Answers codes, file_name and text. 409 while the codes are locked.")
            .Produces<JsonObject>(StatusCodes.Status200OK)
            .Produces<ProblemResponse>(StatusCodes.Status400BadRequest)
            .Produces<ProblemResponse>(StatusCodes.Status403Forbidden)
            .Produces<ProblemResponse>(StatusCodes.Status409Conflict)
            .Produces<ProblemResponse>(StatusCodes.Status429TooManyRequests);

        codes.MapPost("/regenerate", (Func<HttpContext, Task<IResult>>)(context => Guard(async () =>
            {
                context.Response.Headers.CacheControl = "no-store";
                if (Owner(context, out var account) is { } refused) return refused;
                var body = await Body(context).ConfigureAwait(false);
                if (!BodyFlag(body, "confirm")) return Problem(400, "Confirm: send {\"confirm\": true}. The old codes stop working for new backups and for the backups kept here.");
                if ((await Fresh(context, account!, body, "backup recovery codes: regenerate").ConfigureAwait(false)).Refused is { } wrong) return wrong;
                var store = backups!.Store;
                // New codes wrap the kept backups again at once (only their key slots); a busy store finishes it after its backup.
                IReadOnlyList<string> list = [];
                (string AdminToken, string? Session) rotated = ("", null);
                var bySession = AccessControlMiddleware.CallerOf(context).Via == "session";
                string? rotationFailed = null;
                if (await AsOwner(account!, () =>
                {
                    list = store.Codes.RegenerateCodes();
                    // 0.6.1 (audit s41): the codes are new from here and are shown only in this answer. When the session key and
                    // the admin token cannot be saved with them, that is said in the answer, the log and a notification;
                    // it is not an error that hides the new codes, and not a rotation skipped without a word.
                    try { rotated = services.Access!.Accounts.RotateInstanceSecrets(account!.Id, account.SessionEpoch, bySession); }
                    catch (Exception error) when (error is IOException or UnauthorizedAccessException or InvalidOperationException) { rotationFailed = error.GetType().Name; }
                    // 0.6.1 (audit s42): a failed write of the accounts file arrives as this now, and nothing changed in memory either:
                    // the old session key and the old admin token stay in force at once, not only after a restart.
                    catch (AccountException error) when (error.NotSaved) { rotationFailed = (error.InnerException ?? error).GetType().Name; }
                }).ConfigureAwait(false) is { } gone) return gone;
                if (rotationFailed is not null)
                {
                    const string Unsaved = "The new backup recovery codes were made, but the new session key and the new automatic admin token could not be saved";
                    services.Access!.Log.Record("admin-token-regenerated", account!.Name, AccessControlMiddleware.Address(context), "NOT saved with the new backup recovery codes (" + rotationFailed + "): the old token and the old sessions still work");
                    Record(context, "regenerated", "new backup recovery codes; the session key and the admin token could not be saved (" + rotationFailed + ")");
                    services.Access.Burst?.Invoke(Unsaved + " (" + rotationFailed + "). The old sessions and the old admin token still work. Check that the config folder is writable, then regenerate the admin token under Settings, Security.");
                    services.Events?.Publish("backups", new JsonObject { ["change"] = "recovery-codes" });
                    var partial = Shown(list, Status(context, account));
                    partial["rotation_failed"] = true;
                    partial["message"] = Unsaved + " (" + rotationFailed + "). Keep these codes. The old sessions and the old admin token still work: check that the config folder is writable, "
                        + "then regenerate the admin token under Settings, Security, and sign out to end the other sessions. " + CarriedStaysValid;
                    return Answer(partial);
                }
                // 0.6.1 (audit p5b): new codes are for the moment somebody else may hold the old ones, and with them what an
                // earlier backup carried. The key that signs sessions is replaced too, so every session ends, everybody's;
                // the owner who did this keeps theirs (a new one, signed with the new key).
                // The automatic admin token goes with it, in the same write. The owner's new session is bound to the account
                // state their password was just checked under.
                services.Access!.RegisterSecret?.Invoke(rotated.AdminToken);
                services.Access.Log.Record("admin-token-regenerated", account!.Name, AccessControlMiddleware.Address(context), "replaced with the new backup recovery codes");
                if (rotated.Session is { } renewed) AccessControlMiddleware.IssueCookie(context, renewed);
                var status = Status(context, account!);
                var waiting = status["backups"]!["with_older_codes"]!.GetValue<int>();
                Record(context, "regenerated", "new backup recovery codes; " + status["backups"]!["with_these_codes"]!.GetValue<int>().ToString(CultureInfo.InvariantCulture)
                    + " kept backups now open with the new codes" + (waiting > 0 ? ", " + waiting.ToString(CultureInfo.InvariantCulture) + " still wait" : ""));
                services.Events?.Publish("backups", new JsonObject { ["change"] = "recovery-codes" });
                var answer = Shown(list, status);
                answer["message"] = "New codes were made. The backups kept by AutoSourcarr open with the new codes" + (waiting > 0 ? " (" + waiting.ToString(CultureInfo.InvariantCulture) + " are finished after the running backup)" : "")
                    + ". Copies you downloaded earlier still need the old codes: keep those with the old copies, or download the backups again."
                    + " Everyone else was signed out and signs in again."
                    // 0.6.1 (audit s40): new codes are for "somebody may hold an old code and a backup". What that backup carried is not replaced by this.
                    + " " + CarriedStaysValid;
                answer["still_valid"] = new JsonArray(CarriedSecrets.Select(name => (JsonNode?)name).ToArray());
                services.Access.Burst?.Invoke("New backup recovery codes were made by " + account.Name + " (from " + AccessControlMiddleware.Address(context) + "). Everyone was signed out and the automatic admin token was replaced. " + CarriedStaysValid);
                return Answer(answer);
            })))
            .Accepts<JsonObject>("application/json")
            .WithName("regenerateBackupRecoveryCodes")
            .WithSummary("0.6.1, owner only: replace the 8 backup recovery codes (body {password, code?, confirm: true}). The backups kept by AutoSourcarr are wrapped for the new codes (only their key slots are rewritten; an interrupted pass is finished later); copies downloaded earlier still need the old codes. Everyone is signed out and the automatic admin token is replaced; still_valid names what a backup made with the old codes carried and this does not replace (passwords, authenticator secrets, tokens, connection secrets). rotation_failed: true (with message) when the codes were made but the new session key and admin token could not be saved. 403 when the caller stopped being the owner while the request waited. 409 while locked.")
            .Produces<JsonObject>(StatusCodes.Status200OK)
            .Produces<ProblemResponse>(StatusCodes.Status400BadRequest)
            .Produces<ProblemResponse>(StatusCodes.Status403Forbidden)
            .Produces<ProblemResponse>(StatusCodes.Status409Conflict)
            .Produces<ProblemResponse>(StatusCodes.Status429TooManyRequests);

        codes.MapPost("/lock", (Func<HttpContext, Task<IResult>>)(context => Guard(async () =>
            {
                if (Owner(context, out var account) is { } refused) return refused;
                var body = await Body(context).ConfigureAwait(false);
                var fresh = await Fresh(context, account!, body, "backup recovery codes: lock").ConfigureAwait(false);
                if (fresh.Refused is { } wrong) return wrong;
                if (await AsOwner(account!, () => backups!.Store.Codes.Lock(fresh.Password)).ConfigureAwait(false) is { } gone) return gone;
                Record(context, "locked", "the backup recovery codes were locked: no view, download or regenerate until the owner unlocks them; backups are still made");
                services.Events?.Publish("backups", new JsonObject { ["change"] = "recovery-codes" });
                return Answer(Status(context, account!));
            })))
            .Accepts<JsonObject>("application/json")
            .WithName("lockRecoveryCodes")
            .WithSummary("0.6.1, owner only: lock the backup recovery codes (body {password, code?}). They cannot be viewed, downloaded or regenerated until unlocked; backups still carry the secrets. With a password the stored codes are also encrypted under it.")
            .Produces<JsonObject>(StatusCodes.Status200OK)
            .Produces<ProblemResponse>(StatusCodes.Status400BadRequest)
            .Produces<ProblemResponse>(StatusCodes.Status403Forbidden)
            .Produces<ProblemResponse>(StatusCodes.Status409Conflict)
            .Produces<ProblemResponse>(StatusCodes.Status429TooManyRequests);

        codes.MapPost("/unlock", (Func<HttpContext, Task<IResult>>)(context => Guard(async () =>
            {
                if (Owner(context, out var account) is { } refused) return refused;
                var body = await Body(context).ConfigureAwait(false);
                var fresh = await Fresh(context, account!, body, "backup recovery codes: unlock").ConfigureAwait(false);
                if (fresh.Refused is { } wrong) return wrong;
                var shown = false;
                if (await AsOwner(account!, () => shown = backups!.Store.Codes.Unlock(fresh.Password)).ConfigureAwait(false) is { } gone) return gone;
                Record(context, "unlocked", shown ? "the backup recovery codes were unlocked" : "the backup recovery codes were unlocked; they can no longer be shown (the owner's password changed while they were locked)");
                services.Events?.Publish("backups", new JsonObject { ["change"] = "recovery-codes" });
                var status = Status(context, account!);
                if (!shown) status["message"] = "Unlocked. These codes can no longer be shown, because your password changed while they were locked. They still open the backups made with them; regenerate to get codes you can see.";
                return Answer(status);
            })))
            .Accepts<JsonObject>("application/json")
            .WithName("unlockRecoveryCodes")
            .WithSummary("0.6.1, owner only: unlock the backup recovery codes (body {password, code?}).")
            .Produces<JsonObject>(StatusCodes.Status200OK)
            .Produces<ProblemResponse>(StatusCodes.Status400BadRequest)
            .Produces<ProblemResponse>(StatusCodes.Status403Forbidden)
            .Produces<ProblemResponse>(StatusCodes.Status409Conflict)
            .Produces<ProblemResponse>(StatusCodes.Status429TooManyRequests);

        codes.MapPost("/restore-unlock", (Func<HttpContext, Task<IResult>>)(context => Guard(async () =>
            {
                context.Response.Headers.CacheControl = "no-store";
                if (Owner(context, out var account) is { } refused) return refused;
                var access = services.Access!;
                var body = await Body(context).ConfigureAwait(false);
                var stage = BodyText(body, "stage_id"); var token = BodyText(body, "preview_token");
                if (stage.Length == 0 || token.Length == 0) return Problem(400, "Send {stage_id, preview_token, recovery_code} from the restore preview.");
                var take = BodyFlag(body, "take_accounts");
                // Taking the accounts of a backup replaces everyone who can sign in: the owner proves it is them, now.
                if (take && (await Fresh(context, account!, body, "restore with the accounts of a backup").ConfigureAwait(false)).Refused is { } wrong) return wrong;
                var address = AccessControlMiddleware.Address(context);
                var wait = access.Throttle.Before(address, ThrottleName);
                if (wait is null) return Problem(429, "Too many attempts; wait 15 minutes.");
                if (wait > TimeSpan.Zero) await Task.Delay(wait.Value, context.RequestAborted).ConfigureAwait(false);
                JsonObject opened;
                // 0.6.1 (audit s40): decided again by the store after the wait and the slow code check, under its lock, immediately
                // before the opened secrets are kept: the caller is still the owner, with the sign-in the request came with.
                try { opened = await Task.Run(() => backups!.Store.UnlockSecrets(stage, token, BodyText(body, "recovery_code"), take, () => access.Accounts.StillOwner(account!.Id, account.SessionEpoch))).ConfigureAwait(false); }
                catch (BackupRefusedException error) when (error.Status is 400 or 429)
                {
                    access.Log.Record("login-failed", account!.Name, address, "wrong backup recovery code for a restore");
                    if (access.Throttle.Failed()) access.Burst?.Invoke("Many failed sign-ins in the last minutes (latest from " + address + ").");
                    throw;
                }
                access.Throttle.Succeeded(address, ThrottleName);
                Record(context, "used", "a backup recovery code opened the secrets of a backup for a restore (" + (take ? "accounts, keys and secret settings" : "secret settings; this instance's accounts stay") + ")");
                return Answer(opened);
            })))
            .Accepts<JsonObject>("application/json")
            .WithName("unlockBackupRestoreSecrets")
            .WithSummary("0.6.1, owner only: open the secrets part of a previewed backup with one recovery code (body {stage_id, preview_token, recovery_code, take_accounts?, password?, code?}). The restore then also brings back the secret settings; with take_accounts (needs the owner's password again) the backup's accounts and keys replace this instance's, with the passwords and two-factor state of the backup's date (accounts_changes names the accounts this turns back). differs_from_current names the secrets of the backup that differ from the current ones (never a value): they stay as they are unless POST /backups/restore/apply names them in restore_settings. The opened secrets wait 30 minutes for the apply and are dropped when the owner or the owner's sign-in changes. A wrong code changes nothing (400); after 5 the preview must be opened again (429). Without this call a restore leaves the secrets out, as before.")
            .Produces<JsonObject>(StatusCodes.Status200OK)
            .Produces<ProblemResponse>(StatusCodes.Status400BadRequest)
            .Produces<ProblemResponse>(StatusCodes.Status403Forbidden)
            .Produces<ProblemResponse>(StatusCodes.Status409Conflict)
            .Produces<ProblemResponse>(StatusCodes.Status429TooManyRequests);
    }
}

using System.Globalization;
using System.Text.Json.Nodes;
using AutoSourcarr.Api.Security;
using AutoSourcarr.Core.Accounts;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;

namespace AutoSourcarr.Api.Endpoints;

/// <summary>
/// 0.6.1 (AUTH-7, AUTH-9): two-factor sign-in (the second login step, an account's own set-up, the owner's reset of
/// another account), owner transfer and owner recovery by backup code. No answer and no log line of these routes
/// carries a secret, except the two that show one once to its owner: the new authenticator secret and the new recovery codes.
/// </summary>
internal static partial class AccountsV1Endpoints
{
    private const string ExternalOwnerRule = "With external sign-in the owner is the account named in AUTH_OWNER_EXTERNAL_USER. To hand ownership over, the owner "
        + "changes that setting to the new owner's name in the sign-in portal and restarts AutoSourcarr.";
    private const string NoRecoveryCodes = "Recovery with a backup recovery code is not available on this instance. Reset the owner sign-in on the server instead: "
        + "start AutoSourcarr once with AUTH_RESET_OWNER=true, then enter the setup code from the server log on the login page.";

    private static void MapTwoFactor(RouteGroupBuilder auth, RouteGroupBuilder admin, ApiV1Services services, ApiJsonContext json)
    {
        auth.MapPost("/login/two-factor", (Func<HttpContext, Task<IResult>>)(async context =>
            {
                context.Response.Headers.CacheControl = "no-store";
                if (services.Access is not { } access) return Unavailable();
                if (!AccessControlMiddleware.UsesLoginPage(context)) return Problem(409, "This instance does not use the login page.");
                var body = await Body(context).ConfigureAwait(false);
                var token = Text(body["challenge"]);
                const string restart = "This sign-in step is over (it lasts 5 minutes). Enter your name and password again.";
                if (access.Challenges.Find(token) is not { } challenge) return Problem(410, restart);
                var address = AccessControlMiddleware.Address(context);
                // The same slow-down as for passwords, under the same name: wrong codes and wrong passwords add up.
                var wait = access.Throttle.Before(address, challenge.Name);
                if (wait is null)
                {
                    access.Log.Record("login-slowed", challenge.Name, address, "refused: too many failed sign-ins in 15 minutes (two-factor step)");
                    return Problem(429, "Too many attempts; wait 15 minutes and sign in again.");
                }
                if (wait > TimeSpan.Zero)
                {
                    access.Log.Record("login-slowed", challenge.Name, address, "waited " + wait.Value.TotalSeconds.ToString(CultureInfo.InvariantCulture) + " s (two-factor step)");
                    await Task.Delay(wait.Value, context.RequestAborted).ConfigureAwait(false);
                }
                var account = access.Accounts.Accounts().FirstOrDefault(item => item.Id == challenge.AccountId);
                // Removed, or its two-factor was switched off in between: the password step decides again.
                if (account is not { Disabled: false, TwoFactor: true, HasPassword: true }) { access.Challenges.Spend(token); return Problem(410, restart); }
                // 0.6.1 (audit a8): the attempt is reserved here, after the wait and immediately before the check, so requests
                // sent at once cannot all be checked before one of them is counted: a challenge takes 5 codes, then it is gone.
                if (!access.Challenges.TryAttempt(token)) return Problem(410, "Too many codes for this sign-in step, or it is over. Enter your name and password again.");
                SecondFactor? checkedCode;
                // 0.6.1 (audit s40): wrong codes are bounded per account over all addresses (AccountStore.WrongCodeLimit); an
                // address the account signed in from before is counted on its own.
                try { checkedCode = access.Accounts.SecondStep(account.Id, challenge.Epoch, Text(body["code"]), access.Throttle.KnownGood(address, challenge.Name)); }
                catch (AccountException error)
                {
                    if (error.Paused) access.Log.Record("login-failed", account.Name, address, "two-factor step refused: codes from the app are paused for this account after too many wrong ones");
                    return Problem(error.Paused ? 429 : 409, error.Message);
                }
                // The password, two-factor or role changed after the password step: that password no longer signs in.
                if (checkedCode is not { } used)
                {
                    access.Challenges.Spend(token);
                    access.Log.Record("login-failed", account.Name, address, "two-factor step refused: the account's sign-in changed after the password was entered");
                    return Problem(410, "The sign-in of this account changed since you entered the password. Sign in again.");
                }
                if (used == SecondFactor.None)
                {
                    access.Log.Record("login-failed", account.Name, address, "wrong two-factor code");
                    if (access.Throttle.Failed()) access.Burst?.Invoke("Many failed sign-ins in the last minutes (latest from " + address + ").");
                    return access.Challenges.Wrong(token)
                        ? Problem(401, "That code is not right. Enter the 6 digits your authenticator app shows now, or one of your recovery codes.")
                        : Problem(410, "Too many wrong codes. Enter your name and password again.");
                }
                // One session per challenge: of two right codes sent at once, only the request that spends it goes on; and
                // the session is made only while the account's sign-in is still the one the password was checked under.
                if (!access.Challenges.Spend(token) || access.Accounts.IssueSession(account.Id, challenge.Epoch) is not { } session) return Problem(410, restart);
                access.Throttle.Succeeded(address, challenge.Name);
                var left = access.Accounts.TwoFactor(account.Id).RecoveryCodesLeft;
                access.Log.Record("login", account.Name, address, (services.Settings().AuthMethod == "forms" ? "forms" : "forms (fallback, not through the sign-in proxy)")
                    + (used == SecondFactor.RecoveryCode ? ", recovery code (" + left.ToString(CultureInfo.InvariantCulture) + " left)" : ", two-factor code"));
                AccessControlMiddleware.IssueCookie(context, session);
                return Results.Json(new JsonObject
                {
                    ["user"] = account.Name, ["role"] = Roles.Name(account.Role),
                    ["recovery_code_used"] = used == SecondFactor.RecoveryCode, ["recovery_codes_left"] = left,
                }, json.JsonObject);
            }))
            .Accepts<JsonObject>("application/json")
            .WithName("loginTwoFactor")
            .WithSummary("0.6.1: the second sign-in step of an account with two-factor sign-in. Send the challenge the login answer gave and the code from the authenticator app (or a recovery code); the session starts only here. 401: wrong code. 429: too many wrong codes for this account from all addresses together (10 in 15 minutes); codes from the app are paused, a recovery code still signs in. 410: the challenge is over (5 minutes, 5 codes tried, or the account's password or two-factor sign-in changed since the password step); sign in with the password again.")
            .Produces<JsonObject>(StatusCodes.Status200OK)
            .Produces<ProblemResponse>(StatusCodes.Status401Unauthorized)
            .Produces<ProblemResponse>(StatusCodes.Status410Gone)
            .Produces<ProblemResponse>(StatusCodes.Status429TooManyRequests);

        auth.MapGet("/two-factor", (Func<HttpContext, IResult>)(context =>
            {
                context.Response.Headers.CacheControl = "no-store";
                if (services.Access is not { } access) return Unavailable();
                var caller = AccessControlMiddleware.CallerOf(context);
                var reason = TwoFactorRefusal(caller);
                var status = reason is null ? access.Accounts.TwoFactor(caller.KeyId!) : null;
                return Results.Json(new JsonObject
                {
                    ["available"] = reason is null, ["reason"] = reason,
                    ["enabled"] = status?.Enabled ?? false, ["pending"] = status?.Pending ?? false,
                    ["recovery_codes_left"] = status?.RecoveryCodesLeft ?? 0, ["recovery_codes_total"] = AccountStore.RecoveryCodeCount,
                    ["since"] = status is { Enabled: true } ? status.Since : null,
                }, json.JsonObject);
            }))
            .WithName("getTwoFactor")
            .WithSummary("0.6.1: your own two-factor sign-in: whether it can be used with the way you signed in (available, reason), whether it is on, and how many recovery codes are unused. Never the secret or the codes.")
            .Produces<JsonObject>(StatusCodes.Status200OK);

        auth.MapPost("/two-factor/setup", (Func<HttpContext, Task<IResult>>)(async context =>
            {
                context.Response.Headers.CacheControl = "no-store";
                if (services.Access is not { } access) return Unavailable();
                var caller = AccessControlMiddleware.CallerOf(context);
                if (TwoFactorRefusal(caller) is { } reason) return Problem(409, reason);
                var epoch = caller.SessionEpoch;
                var body = await Body(context).ConfigureAwait(false);
                (string Secret, string Uri) made = default;
                if (await Guarded(access, context, caller, epoch, "two-factor set-up", _ => made = access.Accounts.BeginTwoFactor(caller.KeyId!, Text(body["password"]))).ConfigureAwait(false) is { } refused) return refused;
                return Results.Json(new JsonObject { ["secret"] = made.Secret, ["uri"] = made.Uri, ["account"] = caller.Name, ["valid_minutes"] = (int)AccountStore.PendingSecretLifetime.TotalMinutes }, json.JsonObject);
            }))
            .Accepts<JsonObject>("application/json")
            .WithName("beginTwoFactor")
            .WithSummary("0.6.1: start switching two-factor sign-in on for your own account (send your password). Answers the new secret and its otpauth address for the authenticator app, once. Sign-in does not ask for a code until the set-up is confirmed with a code.")
            .Produces<JsonObject>(StatusCodes.Status200OK)
            .Produces<ProblemResponse>(StatusCodes.Status400BadRequest)
            .Produces<ProblemResponse>(StatusCodes.Status409Conflict);

        auth.MapPost("/two-factor/confirm", (Func<HttpContext, Task<IResult>>)(async context =>
            {
                context.Response.Headers.CacheControl = "no-store";
                if (services.Access is not { } access) return Unavailable();
                var caller = AccessControlMiddleware.CallerOf(context);
                if (TwoFactorRefusal(caller) is { } reason) return Problem(409, reason);
                var epoch = caller.SessionEpoch;
                var body = await Body(context).ConfigureAwait(false);
                IReadOnlyList<string> codes = [];
                var session = "";
                if (await Guarded(access, context, caller, epoch, "two-factor set-up: wrong code", _ => { codes = access.Accounts.ConfirmTwoFactor(caller.KeyId!, Text(body["code"])); session = access.Accounts.IssueSession(caller.KeyId!); }).ConfigureAwait(false) is { } refused) return refused;
                access.Log.Record("two-factor-enabled", caller.Name, AccessControlMiddleware.Address(context));
                // Sessions made before two-factor was on have ended; this one goes on (made under the lock that switched it on).
                AccessControlMiddleware.IssueCookie(context, session);
                return Results.Json(new JsonObject { ["enabled"] = true, ["recovery_codes"] = new JsonArray(codes.Select(code => (JsonNode)JsonValue.Create(code)!).ToArray()) }, json.JsonObject);
            }))
            .Accepts<JsonObject>("application/json")
            .WithName("confirmTwoFactor")
            .WithSummary("0.6.1: finish the set-up with the code the authenticator app shows. Two-factor sign-in is on from here; the answer holds the 8 recovery codes, shown only this once. Other sessions of the account end.")
            .Produces<JsonObject>(StatusCodes.Status200OK)
            .Produces<ProblemResponse>(StatusCodes.Status400BadRequest)
            .Produces<ProblemResponse>(StatusCodes.Status409Conflict);

        auth.MapPost("/two-factor/disable", (Func<HttpContext, Task<IResult>>)(async context =>
            {
                if (services.Access is not { } access) return Unavailable();
                var caller = AccessControlMiddleware.CallerOf(context);
                if (TwoFactorRefusal(caller) is { } reason) return Problem(409, reason);
                var epoch = caller.SessionEpoch;
                var body = await Body(context).ConfigureAwait(false);
                var session = "";
                if (await Guarded(access, context, caller, epoch, "switching two-factor off", known => { access.Accounts.DisableTwoFactor(caller.KeyId!, Text(body["password"]), Text(body["code"]), known); session = access.Accounts.IssueSession(caller.KeyId!); }).ConfigureAwait(false) is { } refused) return refused;
                access.Log.Record("two-factor-disabled", caller.Name, AccessControlMiddleware.Address(context));
                // 0.6.1 (audit a8): the change ended the account's sessions and open login steps; this session goes on.
                if (caller.Via == "session") AccessControlMiddleware.IssueCookie(context, session);
                return Results.Json(new JsonObject { ["enabled"] = false }, json.JsonObject);
            }))
            .Accepts<JsonObject>("application/json")
            .WithName("disableTwoFactor")
            .WithSummary("0.6.1: switch your own two-factor sign-in off. Needs your password and a code from the app, or a recovery code. The recovery codes stop working; other sessions of the account end.")
            .Produces<JsonObject>(StatusCodes.Status200OK)
            .Produces<ProblemResponse>(StatusCodes.Status400BadRequest)
            .Produces<ProblemResponse>(StatusCodes.Status409Conflict);

        auth.MapPost("/two-factor/recovery-codes", (Func<HttpContext, Task<IResult>>)(async context =>
            {
                context.Response.Headers.CacheControl = "no-store";
                if (services.Access is not { } access) return Unavailable();
                var caller = AccessControlMiddleware.CallerOf(context);
                if (TwoFactorRefusal(caller) is { } reason) return Problem(409, reason);
                var epoch = caller.SessionEpoch;
                var body = await Body(context).ConfigureAwait(false);
                IReadOnlyList<string> codes = [];
                var session = "";
                if (await Guarded(access, context, caller, epoch, "new recovery codes", known => { codes = access.Accounts.RegenerateRecoveryCodes(caller.KeyId!, Text(body["password"]), Text(body["code"]), known); session = access.Accounts.IssueSession(caller.KeyId!); }).ConfigureAwait(false) is { } refused) return refused;
                access.Log.Record("recovery-codes-regenerated", caller.Name, AccessControlMiddleware.Address(context));
                if (caller.Via == "session") AccessControlMiddleware.IssueCookie(context, session);
                return Results.Json(new JsonObject { ["recovery_codes"] = new JsonArray(codes.Select(code => (JsonNode)JsonValue.Create(code)!).ToArray()) }, json.JsonObject);
            }))
            .Accepts<JsonObject>("application/json")
            .WithName("regenerateRecoveryCodes")
            .WithSummary("0.6.1: replace your 8 two-factor recovery codes; the old ones stop working. Needs your password and a code from the app (not a recovery code). The new codes are shown only in this answer. Other sessions of the account end.")
            .Produces<JsonObject>(StatusCodes.Status200OK)
            .Produces<ProblemResponse>(StatusCodes.Status400BadRequest)
            .Produces<ProblemResponse>(StatusCodes.Status409Conflict);

        admin.MapPost("/accounts/{accountId}/two-factor/reset", (Func<HttpContext, IResult>)(context =>
            {
                if (services.Access is not { } access) return Unavailable();
                var caller = AccessControlMiddleware.CallerOf(context);
                if (caller.Role != Role.Owner) return Problem(403, "Only the owner manages accounts.");
                var id = context.Request.RouteValues["accountId"]?.ToString() ?? "";
                var target = access.Accounts.Accounts().FirstOrDefault(account => account.Id == id);
                if (target is null) return Problem(404, "No such account.");
                var had = false;
                // 0.6.1 (audit s40): the owner role is checked again under the lock an owner handover takes.
                try { if (OwnerOnly(access, caller, MaintenanceV1Endpoints.ArrivalEpoch(context, access.Accounts), () => had = access.Accounts.ResetTwoFactor(id)) is { } gone) return gone; }
                catch (AccountException error) { return Problem(409, error.Message); }
                if (!had) return Problem(409, target.Name + " has no two-factor sign-in.");
                access.Log.Record("two-factor-reset", caller.Name, AccessControlMiddleware.Address(context), "for " + target.Name + " (" + Roles.Name(target.Role) + "); its sessions ended");
                return Results.Json(new JsonObject { ["reset"] = id }, json.JsonObject);
            }))
            .WithName("resetAccountTwoFactor")
            .WithSummary("0.6.1, owner only: switch another account's two-factor sign-in off (lost phone, no recovery codes). The account signs in with its password alone again and its sessions end. Not for the owner's own account.")
            .Produces<JsonObject>(StatusCodes.Status200OK)
            .Produces<ProblemResponse>(StatusCodes.Status404NotFound)
            .Produces<ProblemResponse>(StatusCodes.Status409Conflict);

        auth.MapGet("/owner-transfer", (Func<HttpContext, IResult>)(context =>
            {
                context.Response.Headers.CacheControl = "no-store";
                if (services.Access is not { } access) return Unavailable();
                var caller = AccessControlMiddleware.CallerOf(context);
                var reason = TransferRefusal(caller, services.Settings());
                var pending = reason is null ? access.Accounts.PendingOwnerTransfer() : null;
                // Only the two people it concerns read it.
                if (pending is not null && pending.FromId != caller.KeyId && pending.ToId != caller.KeyId) pending = null;
                return Results.Json(new JsonObject
                {
                    ["available"] = reason is null, ["reason"] = reason,
                    ["pending"] = pending is null ? null : new JsonObject
                    {
                        ["from"] = pending.FromName, ["to"] = pending.ToName, ["yours_to_confirm"] = pending.ToId == caller.KeyId,
                        ["expires_in_seconds"] = Math.Max(0, pending.Expires - DateTimeOffset.UtcNow.ToUnixTimeSeconds()),
                    },
                }, json.JsonObject);
            }))
            .WithName("getOwnerTransfer")
            .WithSummary("0.6.1: an ownership handover that waits for its confirmation, for the owner who started it and the admin who is to confirm it; pending is null for everyone else. available is false with external sign-in (the owner follows AUTH_OWNER_EXTERNAL_USER there).")
            .Produces<JsonObject>(StatusCodes.Status200OK);

        auth.MapPost("/owner-transfer", (Func<HttpContext, Task<IResult>>)(async context =>
            {
                if (services.Access is not { } access) return Unavailable();
                var caller = AccessControlMiddleware.CallerOf(context);
                if (TransferRefusal(caller, services.Settings()) is { } reason) return Problem(409, reason);
                if (caller.Role != Role.Owner) return Problem(403, "Only the owner hands ownership over.");
                var epoch = caller.SessionEpoch;
                var body = await Body(context).ConfigureAwait(false);
                OwnerTransfer? started = null;
                if (await Guarded(access, context, caller, epoch, "owner handover",
                    known => started = access.Accounts.StartOwnerTransfer(caller.KeyId!, Text(body["account_id"]), Text(body["password"]), Text(body["code"]), known)).ConfigureAwait(false) is { } refused) return refused;
                access.Log.Record("owner-transfer-started", caller.Name, AccessControlMiddleware.Address(context), "to " + started!.ToName + "; waits 15 minutes for their confirmation");
                return Results.Json(new JsonObject { ["started"] = true, ["to"] = started.ToName, ["expires_in_seconds"] = (long)AccountStore.OwnerTransferLifetime.TotalSeconds }, json.JsonObject);
            }))
            .Accepts<JsonObject>("application/json")
            .WithName("startOwnerTransfer")
            .WithSummary("0.6.1, owner only: start handing ownership to an admin (account_id), with your password and, when you use two-factor sign-in, a code. Nothing changes until that admin confirms within 15 minutes. Refused with external sign-in.")
            .Produces<JsonObject>(StatusCodes.Status200OK)
            .Produces<ProblemResponse>(StatusCodes.Status400BadRequest)
            .Produces<ProblemResponse>(StatusCodes.Status403Forbidden)
            .Produces<ProblemResponse>(StatusCodes.Status409Conflict);

        auth.MapPost("/owner-transfer/confirm", (Func<HttpContext, Task<IResult>>)(async context =>
            {
                if (services.Access is not { } access) return Unavailable();
                var caller = AccessControlMiddleware.CallerOf(context);
                if (TransferRefusal(caller, services.Settings()) is { } reason) return Problem(409, reason);
                var body = await Body(context).ConfigureAwait(false);
                OwnerTransfer? done = null;
                var rotated = "";
                // AUTH-9: the instance's backup recovery codes belonged to the old owner and are replaced with the handover.
                // 0.6.1 (audit s40): inside the handover's own step (under the owner lock), not after it: a request of the old
                // owner that was waiting, or an owner recovery with an old code, cannot run between the role swap and the new
                // codes. The confirmation is not bound to this request's session epoch here: the handover itself is (it ends
                // when the sign-in of either account changes), and it takes this account's current password.
                // 0.6.1 (audit s41): and not after the role swap either, where a failure left the handover standing with the old
                // owner's codes valid. The codes are prepared under the owner lock and saved inside the swap, before the roles
                // are written: when they cannot be replaced the handover is refused (409) and nothing changed.
                var regenerated = false;
                RecoveryCodeRotation? NewCodes()
                {
                    if (access.RecoveryCodes?.PrepareRotation() is not { } prepared) return null;
                    // 0.6.1 (audit s42): the rotation keeps its id and its way back (Undo, Settle); taken back means not regenerated.
                    return prepared with { Commit = () => { prepared.Commit(); regenerated = true; }, Undo = prepared.Undo is { } undo ? () => { undo(); regenerated = false; } : null };
                }
                if (await Guarded(access, context, caller, null, HandoverConfirmation,
                    known => done = access.Accounts.CompleteOwnerTransfer(caller.KeyId!, Text(body["password"]), Text(body["code"]), out rotated, null, known, NewCodes)).ConfigureAwait(false) is { } refused) return refused;
                var address = AccessControlMiddleware.Address(context);
                access.Log.Record("owner-transfer-completed", caller.Name, address,
                    done!.ToName + " is the owner now; " + done.FromName + " is an admin. Both were signed out everywhere.");
                // 0.6.1 (audit a8): the old owner could read the automatic admin token; it was replaced with the role swap. The
                // new value is not answered here (this caller is being signed out): the new owner reads it under Settings > Keys.
                access.RegisterSecret?.Invoke(rotated);
                var configured = services.Settings().AdminToken.Trim().Length > 0;
                access.Log.Record("admin-token-regenerated", caller.Name, address, "owner handover: the old owner knew the automatic admin token; the old one stopped working"
                    + (configured ? ". ADMIN_TOKEN is set in the configuration and was not changed: the new owner replaces it there." : ""));
                // 0.6.1 (audit s40): the admins hear of it at once (urgent), through the channel the failed sign-in burst uses.
                access.Burst?.Invoke("Ownership was handed over: " + done.ToName + " is the owner now, " + done.FromName + " is an admin (confirmed from " + address + "). Everyone was signed out; the automatic admin token"
                    + (regenerated ? " and the backup recovery codes were" : " was") + " replaced. " + HandoverStaysValid);
                AccessControlMiddleware.ClearCookie(context);
                return Results.Json(new JsonObject { ["transferred"] = true, ["owner"] = done.ToName, ["admin"] = done.FromName, ["backup_recovery_codes_regenerated"] = regenerated,
                    ["admin_token_regenerated"] = true, ["configured_admin_token"] = configured,
                    ["note"] = "The automatic admin token was replaced; the old one stopped working. Scripts that use it need the new one from Settings > Keys. API keys keep working: none of them has owner rights."
                        + (configured ? " ADMIN_TOKEN is set in the configuration (Compose or config.json) and was not changed: replace it there, the previous owner may know it." : "")
                        + " " + HandoverStaysValid }, json.JsonObject);
            }))
            .Accepts<JsonObject>("application/json")
            .WithName("confirmOwnerTransfer")
            .WithSummary("0.6.1: the admin the owner chose confirms the handover with their own password (and code, with two-factor sign-in). They become owner, the old owner becomes an admin, and every account is signed out everywhere. The automatic admin token is replaced in the same step (admin_token_regenerated; the new owner reads the new one under Keys); a token set as ADMIN_TOKEN in the configuration is not (configured_admin_token). The backup recovery codes are replaced inside the same step: when they cannot be saved the handover is refused (409) and nothing changed.")
            .Produces<JsonObject>(StatusCodes.Status200OK)
            .Produces<ProblemResponse>(StatusCodes.Status400BadRequest)
            .Produces<ProblemResponse>(StatusCodes.Status409Conflict);

        auth.MapDelete("/owner-transfer", (Func<HttpContext, IResult>)(context =>
            {
                if (services.Access is not { } access) return Unavailable();
                var caller = AccessControlMiddleware.CallerOf(context);
                if (caller.KeyId is null || caller.Via is not ("session" or "basic") || access.Accounts.CancelOwnerTransfer(caller.KeyId) is not { } cancelled)
                    return Problem(404, "There is no handover of yours to cancel.");
                access.Log.Record("owner-transfer-cancelled", caller.Name, AccessControlMiddleware.Address(context), "handover from " + cancelled.FromName + " to " + cancelled.ToName);
                return Results.Json(new JsonObject { ["cancelled"] = true }, json.JsonObject);
            }))
            .WithName("cancelOwnerTransfer")
            .WithSummary("0.6.1: the owner withdraws a handover that is not confirmed yet, or the chosen admin declines it.")
            .Produces<JsonObject>(StatusCodes.Status200OK)
            .Produces<ProblemResponse>(StatusCodes.Status404NotFound);

        auth.MapPost("/owner-recovery", (Func<HttpContext, Task<IResult>>)(async context =>
            {
                if (services.Access is not { } access) return Unavailable();
                if (services.Settings().AuthMethod == "external") return Problem(409, "With external sign-in the owner is the account named in AUTH_OWNER_EXTERNAL_USER; its password and two-factor sign-in are the sign-in portal's.");
                if (access.RecoveryCodes is not { Available: true } recovery) return Problem(409, NoRecoveryCodes);
                var body = await Body(context).ConfigureAwait(false);
                // Checked first, so a code is not spent on a password that is refused anyway.
                if (PasswordHashing.Problem(Text(body["password"])) is { } problem) return Problem(400, problem);
                var address = AccessControlMiddleware.Address(context);
                const string name = "(owner recovery)";
                var wait = access.Throttle.Before(address, name);
                if (wait is null)
                {
                    access.Log.Record("login-slowed", name, address, "refused: too many failed attempts in 15 minutes");
                    return Problem(429, "Too many attempts; wait 15 minutes.");
                }
                if (wait > TimeSpan.Zero) await Task.Delay(wait.Value, context.RequestAborted).ConfigureAwait(false);
                // 0.6.1 (audit s40): the code is checked under the lock an owner handover replaces the codes under, so a code of the
                // old owner that was valid a moment ago cannot reset the new owner. Null: not (or no longer) a valid code.
                Account? owner;
                var rotatedToken = "";
                var code = Text(body["recovery_code"]).Trim();
                try { owner = await Task.Run(() => access.Accounts.RecoverOwner(Text(body["password"]), () => recovery.Verify(code), out rotatedToken)).ConfigureAwait(false); }
                catch (AccountException error) { return Problem(409, error.Message); }
                if (owner is null)
                {
                    access.Log.Record("login-failed", name, address, "wrong backup recovery code");
                    if (access.Throttle.Failed()) access.Burst?.Invoke("Many failed sign-ins in the last minutes (latest from " + address + ").");
                    return Problem(401, "That is not one of this instance's backup recovery codes.");
                }
                access.RegisterSecret?.Invoke(rotatedToken);
                access.Throttle.Succeeded(address, name);
                recovery.UsedForRecovery();
                // 0.6.1 (audit s40): recovery is for "somebody took the owner account". What that person may have made or read
                // is not ended by it, so the answer, the security log and an urgent notification name it (counts and names, no secret).
                var keys = access.Accounts.Keys().Count(key => !key.Revoked);
                var admins = access.Accounts.Accounts().Where(account => account.Role == Role.Admin && !account.Disabled).Select(account => account.Name).ToArray();
                var configured = services.Settings().AdminToken.Trim().Length > 0;
                // 0.6.2: guest invites are credentials too (read-only reach); whoever held the owner account could have made one.
                var guestInvites = access.Accounts.Guests().Invites.Count;
                var stays = keys.ToString(CultureInfo.InvariantCulture) + " API key" + (keys == 1 ? "" : "s") + ", " + admins.Length.ToString(CultureInfo.InvariantCulture) + " other admin account" + (admins.Length == 1 ? "" : "s")
                    + (admins.Length > 0 ? " (" + string.Join(", ", admins.Take(10)) + ")" : "") + " and all 8 backup recovery codes (the one used too) still work"
                    + (configured ? ", and so does the ADMIN_TOKEN set in the configuration" : "")
                    + (guestInvites > 0 ? ", and so " + (guestInvites == 1 ? "does 1 guest invite" : "do " + guestInvites.ToString(CultureInfo.InvariantCulture) + " guest invites") + " (read-only)" : "");
                access.Log.Record("owner-recovered", owner.Name, address, "a backup recovery code set a new owner password and switched the owner's two-factor sign-in off. Not ended by this: " + stays + ".");
                access.Log.Record("admin-token-regenerated", owner.Name, address, "replaced with the owner recovery");
                access.Burst?.Invoke("The owner sign-in (" + owner.Name + ") was recovered with a backup recovery code from " + address + ": a new password was set and the owner's two-factor sign-in is off. "
                    + "If this was not the owner, somebody holds a backup recovery code. " + stays + ": review them and make new recovery codes under Settings, Backup & restore.");
                return Results.Json(new JsonObject
                {
                    ["recovered"] = true, ["user"] = owner.Name,
                    ["still_valid"] = new JsonObject { ["api_keys"] = keys, ["admin_accounts"] = new JsonArray(admins.Select(item => (JsonNode?)item).ToArray()), ["backup_recovery_codes"] = 8, ["configured_admin_token"] = configured, ["guest_invites"] = guestInvites },
                    ["next_steps"] = new JsonArray("Sign in with the new password.", "Settings > Security: remove API keys, admin accounts and guest invites you do not know.",
                        "Settings > Backup & restore: make new backup recovery codes (the old ones can repeat this recovery).", "Switch two-factor sign-in on again."),
                    ["message"] = "Every account is signed out and the automatic admin token was replaced: scripts need the new one from Settings → Security. An ADMIN_TOKEN set in your Compose file or settings is not changed by this; replace it yourself. "
                        + "Not ended by the recovery: " + stays + ". After signing in, remove the keys and admin accounts you do not know, and make new backup recovery codes: whoever holds one of the old codes can repeat this recovery.",
                }, json.JsonObject);
            }))
            .Accepts<JsonObject>("application/json")
            .WithName("recoverOwner")
            .WithSummary("0.6.1: a backup recovery code of this instance (recovery_code) sets a new owner password and switches the owner's two-factor sign-in off; the owner then signs in on the login page. The answer names what the recovery does not end (still_valid: API keys, other admin accounts, the 8 backup recovery codes, a configured ADMIN_TOKEN) and next_steps; the admins get an urgent notification. Answers 409 while the instance has no backup recovery codes (use AUTH_RESET_OWNER then) and with external sign-in.")
            .Produces<JsonObject>(StatusCodes.Status200OK)
            .Produces<ProblemResponse>(StatusCodes.Status400BadRequest)
            .Produces<ProblemResponse>(StatusCodes.Status401Unauthorized)
            .Produces<ProblemResponse>(StatusCodes.Status409Conflict)
            .Produces<ProblemResponse>(StatusCodes.Status429TooManyRequests);
    }

    /// <summary>Why this caller cannot use two-factor sign-in, or null: it belongs to an account signed in on the login page.</summary>
    private static string? TwoFactorRefusal(Caller caller) => caller switch
    {
        { Via: "session", KeyId: not null } => null,
        { Via: "basic" } => "The browser sign-in window (AUTH_METHOD=basic) cannot ask for a code. Two-factor sign-in needs the login page (AUTH_METHOD=forms).",
        { Via: "external" } => "You signed in through your sign-in portal. Two-factor sign-in is set up there; AutoSourcarr does not add a second one.",
        _ => "Two-factor sign-in belongs to an account that signs in with a password. Keys and tokens do not use it.",
    };

    private const string HandoverConfirmation = "owner handover: confirmation";
    /// <summary>0.6.1 (audit s40): what the previous owner could read and a handover does not replace.</summary>
    private const string HandoverStaysValid = "Not replaced by the handover: what the previous owner could read in backups and settings stays valid, that is every account's password and authenticator secret, "
        + "ADMIN_TOKEN, the reader token, API keys and connection secrets. Where the previous owner must not keep access, change the passwords, set two-factor sign-in up again and replace those tokens and keys.";

    /// <summary>0.6.1 (audit s40): an owner-only action, decided again under the lock an owner handover, owner recovery and the
    /// owner reset take (the first check was made when the request arrived). Null when it ran.</summary>
    internal static IResult? OwnerOnly(AccessControlServices access, Caller caller, long? epoch, Action action) =>
        caller.KeyId is { } id && epoch is { } at && access.Accounts.AsOwner(id, at, action) ? null : Problem(403, RecoveryCodesV1Endpoints.NoLongerOwner);

    private static string? TransferRefusal(Caller caller, AutoSourcarr.Core.Settings.AutoSourcarrSettings settings) =>
        settings.AuthMethod == "external" ? ExternalOwnerRule
        : caller is { Via: "session" or "basic", KeyId: not null } ? null
        : "An ownership handover is made by people signed in with their account's password, not with a key or a token.";

    /// <summary>
    /// Runs something that checks a password or a code under the sign-in slow-down (the same counts as the login page).
    /// Null when it went through; otherwise the refusal to answer.
    /// </summary>
    /// <param name="epoch">0.6.1 (audit s40): the caller's session epoch, read before the request body and before the wait.
    /// The action runs under the account lock only while it is still the account's epoch: a request that was waiting (the
    /// slow-down holds it up to 30 s) while the account's password or sign-in changed is refused, although its session
    /// was valid when it arrived. Null only for the handover's confirmation, which is bound to the handover instead.</param>
    /// <param name="action">Gets whether the address is one the account signed in from before (for the per-account bound on wrong codes).</param>
    private static async Task<IResult?> Guarded(AccessControlServices access, HttpContext context, Caller caller, long? epoch, string what, Action<bool> action)
    {
        var address = AccessControlMiddleware.Address(context);
        var name = caller.Name;
        var wait = access.Throttle.Before(address, name);
        if (wait is null) return Problem(429, "Too many attempts; wait 15 minutes.");
        if (wait > TimeSpan.Zero) await Task.Delay(wait.Value, context.RequestAborted).ConfigureAwait(false);
        try
        {
            var known = access.Throttle.KnownGood(address, name);
            if (epoch is { } at && caller.KeyId is { } id) access.Accounts.Unchanged(id, at, () => { action(known); return 0; });
            else if (what == HandoverConfirmation) action(known);
            else throw new AccountException("Your account is gone or cannot be read. Sign in again.");
        }
        catch (AccountException error) when (error.Credentials)
        {
            access.Log.Record("login-failed", name, address, what);
            if (access.Throttle.Failed()) access.Burst?.Invoke("Many failed sign-ins in the last minutes (latest from " + address + ").");
            return Problem(400, error.Message);
        }
        catch (AccountException error) { return Problem(409, error.Message); }
        access.Throttle.Succeeded(address, name);
        return null;
    }
}

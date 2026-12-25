using System.Text.Json.Nodes;
using AutoSourcarr.Api.Security;
using AutoSourcarr.Core.Accounts;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;

namespace AutoSourcarr.Api.Endpoints;

/// <summary>
/// Phase 5 accounts: sign-in (status, first-boot owner, login, logout, me, password), Keys page (automatic admin
/// token, permanent admin key, reader and script keys), accounts (owner only) and the security log.
/// Who may call what is decided by AccessPolicy; handlers check owner-only actions again.
/// </summary>
internal static partial class AccountsV1Endpoints
{
    internal static void Map(IEndpointRouteBuilder endpoints, RouteGroupBuilder admin, ApiV1Services services, ApiJsonContext json)
    {
        // Sign-in routes are public (or any signed-in role): not behind the admin filter.
        var auth = endpoints.MapGroup("/api/v1/auth").WithMetadata(ApiContractMetadata.Instance);

        auth.MapGet("/status", (Func<HttpContext, IResult>)(context =>
            {
                context.Response.Headers.CacheControl = "no-store";
                if (services.Access is not { } access) return Unavailable();
                var caller = AccessControlMiddleware.CallerOf(context);
                var settings = services.Settings();
                var configured = settings.AuthMethod;
                // 0.6.0 (AUTH_FALLBACK_METHOD): a request the fallback applies to reads "forms" and fallback=true, so the login
                // page shows its form; it learns nothing else of the configuration (no proxy problem, no addresses).
                var fallback = configured == "external" && AccessControlMiddleware.UsesLoginPage(context);
                var method = fallback ? "forms" : configured;
                // 0.6.0: this route is public and the detailed problem quotes the configured proxy entries, so only
                // admins get it; everyone else reads which setting to look at and nothing of its value.
                var problem = configured == "external" ? AutoSourcarr.Core.Settings.TrustedProxies.Problems(settings.AuthTrustedProxies, external: true).FirstOrDefault() : null;
                if (problem is not null && caller.Role < Role.Admin) problem = fallback ? null : AutoSourcarr.Core.Settings.TrustedProxies.PublicMessage;
                // 0.6.1 (audit a8): basic sign-in cannot ask for a code, so an owner with two-factor on is refused. Admins read why and
                // what to do; a visitor does not learn who uses two-factor.
                if (BasicOwnerTwoFactorProblem(access.Accounts, settings) is { } basic && Roles.IsAdmin(caller.Role)) problem = basic;
                // 0.6.0: the setup's Owner account step says who the owner is and, with external sign-in, whether one is
                // bound at all (AUTH_OWNER_EXTERNAL_USER; a password owner does not count there). The name is for the
                // owner and admins only, the yes/no for anyone signed in; a visitor learns neither.
                var owner = access.Accounts.Accounts().FirstOrDefault(account => account.Role == Role.Owner && (configured != "external" || account.Source == "external"));
                var answer = new JsonObject
                {
                    ["method"] = method,
                    ["fallback"] = fallback,
                    // Owner setup stays closed with external sign-in, with the fallback too: the owner is the bound account.
                    ["setup_required"] = access.Accounts.SetupRequired && configured != "external",
                    ["setup_code_required"] = access.Accounts.SetupCodeRequired,
                    ["signed_in"] = caller.Role != Role.None,
                    ["user"] = caller.Name, ["role"] = Roles.Name(caller.Role),
                    // 0.6.2 (GST-2): this device is a guest by invite. The login page still shows its form then: an account
                    // that signs in on a guest device wins over the guest cookie, and nobody is locked into being a guest.
                    ["guest_device"] = caller.Via == AccountStore.GuestVia,
                    // Phase 13 audit: external sign-in without AUTH_TRUSTED_PROXIES trusts nobody; the login page says why.
                    ["notice"] = problem,
                    ["owner"] = Roles.IsAdmin(caller.Role) ? owner?.Name : null,
                    ["owner_bound"] = configured == "external" && caller.Role != Role.None ? JsonValue.Create(owner is not null) : null,
                    // 0.6.1 (AUTH-9): whether the login page offers owner recovery by backup recovery code (SET-12 brings the codes).
                    ["owner_recovery"] = configured != "external" && access.RecoveryCodes is { Available: true },
                };
                // 0.6.0, admins only (never a visitor): where this request came from as the app sees it, whether that address
                // is a trusted proxy and whether it sent the identity header (never what the header says), so the owner
                // can see which address to trust. gateway is the resolved keyword ("gateway = 172.18.0.1").
                if (configured == "external" && caller.AdminReach)
                {
                    var header = settings.AutheliaUserHeader.Trim() is { Length: > 0 } named ? named : "Remote-User";
                    answer["request"] = new JsonObject
                    {
                        ["address"] = context.Connection.RemoteIpAddress is { } peer ? (peer.IsIPv4MappedToIPv6 ? peer.MapToIPv4() : peer).ToString() : null,
                        ["trusted_proxy"] = context.Items.TryGetValue(AccessControlMiddleware.TrustedProxyItem, out var trusted) && trusted is true,
                        ["identity_header_sent"] = context.Request.Headers.ContainsKey(header),
                        ["gateway"] = AutoSourcarr.Core.Settings.TrustedProxies.GatewayNote(settings.AuthTrustedProxies),
                        // 0.6.0 (AUTH_PROXY_SECRET): whether a secret is set and whether this request came from a trusted
                        // address with the matching header; never the value. With a secret set, trusted_proxy needs both.
                        ["proxy_secret_configured"] = settings.AuthProxySecret.Trim().Length > 0,
                        ["proxy_secret_matched"] = context.Items.TryGetValue(AccessControlMiddleware.ProxySecretItem, out var secret) && secret is true,
                    };
                }
                return Results.Json(answer, json.JsonObject);
            }))
            .WithName("getAuthStatus")
            .WithSummary("Sign-in method, whether the owner account still has to be created, and who is signed in. fallback: this request gets the login page although sign-in is external (AUTH_FALLBACK_METHOD). 0.6.2: guest_device says that this device is a guest by invite (the login page still offers its form). Admins also get request: the address this request came from, whether it is a trusted proxy, whether it sent the identity header, and whether a proxy secret (AUTH_PROXY_SECRET) is set and this request carried it (never the value).")
            .Produces<JsonObject>(StatusCodes.Status200OK);

        auth.MapPost("/setup", (Func<HttpContext, Task<IResult>>)(async context =>
            {
                if (services.Access is not { } access) return Unavailable();
                var body = await Body(context).ConfigureAwait(false);
                if (services.Settings().AuthMethod == "external")
                    return Problem(409, "With external sign-in the owner is the account named in AUTH_OWNER_EXTERNAL_USER.");
                Account owner;
                try { owner = access.Accounts.CreateOwner(Text(body["username"]), Text(body["password"]), Text(body["setup_code"])); }
                catch (AccountException error) { return Problem(error.Message.Contains("already", StringComparison.Ordinal) ? 409 : 400, error.Message); }
                access.Log.Record("owner-created", owner.Name, AccessControlMiddleware.Address(context));
                AccessControlMiddleware.IssueCookie(context, access.Accounts.IssueSession(owner.Id));
                return Results.Json(new JsonObject { ["user"] = owner.Name, ["role"] = "owner" }, json.JsonObject, statusCode: 201);
            }))
            .Accepts<JsonObject>("application/json")
            .WithName("createOwner")
            .WithSummary("First boot: create the owner account (the first admin) and sign in. Refused once an owner exists.")
            .Produces<JsonObject>(StatusCodes.Status201Created)
            .Produces<ProblemResponse>(StatusCodes.Status400BadRequest)
            .Produces<ProblemResponse>(StatusCodes.Status409Conflict);

        auth.MapPost("/login", (Func<HttpContext, Task<IResult>>)(async context =>
            {
                if (services.Access is not { } access) return Unavailable();
                // 0.6.0: also for a request the forms fallback applies to (external sign-in, not from a trusted proxy).
                if (!AccessControlMiddleware.UsesLoginPage(context)) return Problem(409, "This instance does not use the login page.");
                var body = await Body(context).ConfigureAwait(false);
                var name = Text(body["username"]);
                var account = await AccessControlMiddleware.SignInAsync(access, context, name, Text(body["password"])).ConfigureAwait(false);
                if (account is null) return Problem(401, "Wrong name or password, or too many attempts; wait and try again.");
                // 0.6.1 (AUTH-7): the password was right, but the account also asks for a code. No session yet: the answer
                // carries a challenge for the second step (5 minutes, good for nothing else). "login" is logged after it.
                if (account.TwoFactor)
                {
                    context.Response.Headers.CacheControl = "no-store";
                    return Results.Json(new JsonObject
                    {
                        // 0.6.1 (audit a8): bound to the sign-in the password was checked under; a change of it ends the step.
                        ["two_factor"] = true, ["challenge"] = access.Challenges.Issue(account.Id, name, account.SessionEpoch),
                        ["expires_in_seconds"] = (int)LoginChallenges.Lifetime.TotalSeconds,
                    }, json.JsonObject);
                }
                // Bound to the sign-in state the password was checked under: a change during the check ends this sign-in.
                if (access.Accounts.IssueSession(account.Id, account.SessionEpoch) is not { } session)
                    return Problem(401, "This sign-in is no longer valid because the account changed. Sign in again.");
                access.Log.Record("login", account.Name, AccessControlMiddleware.Address(context), services.Settings().AuthMethod == "forms" ? "forms" : "forms (fallback, not through the sign-in proxy)");
                AccessControlMiddleware.IssueCookie(context, session);
                return Results.Json(new JsonObject { ["user"] = account.Name, ["role"] = Roles.Name(account.Role) }, json.JsonObject);
            }))
            .Accepts<JsonObject>("application/json")
            .WithName("login")
            .WithSummary("Sign in with name and password (login page). Failed attempts slow down and are logged. 0.6.1: for an account with two-factor sign-in the answer is two_factor=true with a challenge and no session; send the challenge with the code to POST /api/v1/auth/login/two-factor.")
            .Produces<JsonObject>(StatusCodes.Status200OK)
            .Produces<ProblemResponse>(StatusCodes.Status401Unauthorized)
            .Produces<ProblemResponse>(StatusCodes.Status409Conflict);

        auth.MapPost("/logout", (Func<HttpContext, IResult>)(context =>
            {
                var caller = AccessControlMiddleware.CallerOf(context);
                if (services.Access is { } access && caller.Role != Role.None)
                {
                    // Sessions are signed tokens: signing out ends every session of the account (a copied cookie stops working).
                    if (caller.Via == "session" && caller.KeyId is not null) access.Accounts.EndSessions(caller.KeyId);
                    // 0.6.2 (GST-2): a guest who signs out forgets this device: its token is removed (the invite and the
                    // guest's other devices stay), so a copied cookie stops working too.
                    if (caller is { Via: AccountStore.GuestVia, DeviceId: { } device })
                    {
                        try { if (access.Accounts.RevokeGuestDevice(device) is { } gone) access.Log.Record("guest-device-revoked", caller.Name, AccessControlMiddleware.Address(context), gone.DeviceName + " (signed out on the device)"); }
                        catch (AccountException error) { return Problem(503, error.Message); }
                        AccessControlMiddleware.ClearGuestCookie(context);
                    }
                    access.Log.Record("logout", caller.Name, AccessControlMiddleware.Address(context));
                }
                AccessControlMiddleware.ClearCookie(context);
                return Results.Json(new JsonObject { ["signed_in"] = false }, json.JsonObject);
            }))
            .WithName("logout")
            .WithSummary("Sign out. Ends every session of the account, on all devices. 0.6.2: a guest device is forgotten (its token is removed; the invite and the guest's other devices stay).")
            .Produces<JsonObject>(StatusCodes.Status200OK);

        auth.MapGet("/me", (Func<HttpContext, IResult>)(context =>
            {
                var caller = AccessControlMiddleware.CallerOf(context);
                return Results.Json(new JsonObject
                {
                    ["user"] = caller.Name, ["role"] = Roles.Name(caller.Role), ["via"] = caller.Via,
                    // 0.6.2 (GST-2): who a guest is in requests and reports: guest:<invite id> for a device token; null for everyone else here.
                    ["guest_identity"] = caller is { Via: AccountStore.GuestVia, KeyId: { } invite } ? RequestProfile.GuestPrefix + invite : null,
                    // 0.6.0: the externally signed-in owner may set the password the fallback login page asks for.
                    ["can_set_password"] = ExternalOwnerSetsPassword(caller, services.Settings()),
                }, json.JsonObject);
            }))
            .WithName("getMe")
            .WithSummary("Who is calling: name, role and how they signed in (via: session, basic, external, admin-token, key, or guest for a guest device token; then user is the invite's label and guest_identity is guest:<invite id>).")
            .Produces<JsonObject>(StatusCodes.Status200OK);

        auth.MapPost("/password", (Func<HttpContext, Task<IResult>>)(async context =>
            {
                if (services.Access is not { } access) return Unavailable();
                var caller = AccessControlMiddleware.CallerOf(context);
                // 0.6.0 (AUTH_FALLBACK_METHOD=forms): the owner, signed in through the trusted proxy, sets the password for the
                // login page. No current password: the account may have none, and this sign-in already reaches everything.
                if (ExternalOwnerSetsPassword(caller, services.Settings()))
                {
                    try { access.Accounts.SetExternalOwnerPassword(caller.KeyId!, Text((await Body(context).ConfigureAwait(false))["password"])); }
                    catch (AccountException error) { return Problem(400, error.Message); }
                    access.Log.Record("password-changed", caller.Name, AccessControlMiddleware.Address(context), "set through external sign-in, for the login page (AUTH_FALLBACK_METHOD)");
                    return Results.Json(new JsonObject { ["changed"] = true }, json.JsonObject);
                }
                if (caller.Via is not ("session" or "basic") || caller.KeyId is null) return Problem(409, "Only accounts with a password can change it here.");
                // 0.6.1 (audit s40): the sign-in the request came with; checked again after the body and the wait, under the lock that changes the password.
                var epoch = caller.SessionEpoch;
                var body = await Body(context).ConfigureAwait(false);
                var address = AccessControlMiddleware.Address(context);
                var wait = access.Throttle.Before(address, caller.Name);
                if (wait is null) return Problem(429, "Too many attempts; wait 15 minutes.");
                if (wait > TimeSpan.Zero) await Task.Delay(wait.Value, context.RequestAborted).ConfigureAwait(false);
                // 0.6.1 (audit a8): with two-factor on, code (from the app, or a recovery code) is needed too.
                string session;
                try
                {
                    var known = access.Throttle.KnownGood(address, caller.Name);
                    session = access.Accounts.Unchanged(caller.KeyId, epoch ?? -1, () =>
                    {
                        access.Accounts.ChangePassword(caller.KeyId, Text(body["current"]), Text(body["password"]), Text(body["code"]), known);
                        return access.Accounts.IssueSession(caller.KeyId);
                    });
                }
                catch (AccountException error)
                {
                    if (error.Credentials) access.Log.Record("login-failed", caller.Name, address, "password change");
                    if (error.Credentials && access.Throttle.Failed()) access.Burst?.Invoke("Many failed sign-ins in the last minutes (latest from " + address + ").");
                    return Problem(400, error.Message);
                }
                access.Throttle.Succeeded(address, caller.Name);
                access.Log.Record("password-changed", caller.Name, AccessControlMiddleware.Address(context));
                AccessControlMiddleware.IssueCookie(context, session);
                return Results.Json(new JsonObject { ["changed"] = true }, json.JsonObject);
            }))
            .Accepts<JsonObject>("application/json")
            .WithName("changePassword")
            .WithSummary("Change your own password (current, password); other sessions of the account end. 0.6.1: an account with two-factor sign-in also sends code (from the authenticator app, or a recovery code). 0.6.0: with AUTH_FALLBACK_METHOD=forms the owner, signed in through the sign-in proxy, sets the login-page password here (password only, no current one).")
            .Produces<JsonObject>(StatusCodes.Status200OK)
            .Produces<ProblemResponse>(StatusCodes.Status400BadRequest);

        // Keys page (admin; regenerating the automatic token is owner-only).
        admin.MapGet("/keys", (Func<HttpContext, IResult>)(context =>
            {
                context.Response.Headers.CacheControl = "no-store";
                if (services.Access is not { } access) return Unavailable();
                // Rule 11: the automatic admin token is a secret; only the owner sees it (an admin or script key that copied
                // it would keep admin rights after the owner removed their account or key). Others see that it is set.
                var owner = AccessControlMiddleware.CallerOf(context).Role == Role.Owner;
                return Results.Json(new JsonObject
                {
                    ["admin_token"] = owner ? access.Accounts.AutomaticAdminToken : null,
                    ["admin_token_set"] = access.Accounts.AutomaticAdminToken.Length > 0,
                    ["configured_admin_token"] = services.Settings().AdminToken.Trim().Length > 0,
                    ["reader_token_configured"] = services.Settings().AutosourcarrReaderApiToken.Trim().Length > 0,
                    ["keys"] = new JsonArray(access.Accounts.Keys().Select(KeyJson).ToArray())
                }, json.JsonObject);
            }))
            .WithName("getKeys")
            .WithSummary("Keys page: the automatic admin token, the permanent admin key, reader keys (one per device) and script keys.")
            .Produces<JsonObject>(StatusCodes.Status200OK);

        admin.MapPost("/keys", (Func<HttpContext, Task<IResult>>)(async context =>
            {
                if (services.Access is not { } access) return Unavailable();
                var epoch = MaintenanceV1Endpoints.ArrivalEpoch(context, access.Accounts);
                var body = await Body(context).ConfigureAwait(false);
                try
                {
                    (ApiKey Key, string Secret) made = default!;
                    if (KeyChange(access, context, epoch, Text(body["kind"]) == "admin", () => made = access.Accounts.CreateKey(Text(body["name"]), Text(body["kind"]), Roles.Parse(Text(body["role"])))) is { } refused) return refused;
                    var key = made.Key!; var secret = made.Secret;
                    access.Log.Record("key-created", AccessControlMiddleware.CallerOf(context).Name, AccessControlMiddleware.Address(context), key.Kind + " key " + key.Name);
                    var result = KeyJson(key).AsObject();
                    result["secret"] = secret;
                    return Results.Json(result, json.JsonObject, statusCode: 201);
                }
                catch (AccountException error) { return Problem(error.Message.Contains("already", StringComparison.Ordinal) ? 409 : 400, error.Message); }
            }))
            .Accepts<JsonObject>("application/json")
            .WithName("createKey")
            .WithSummary("Create a key (kind admin, reader or script; scripts are admin or guest). The secret is shown only in this answer. 0.6.1: for the owner or an admin who is signed in, or the admin token; never with a key (403). Only the owner makes the permanent admin key.")
            .Produces<JsonObject>(StatusCodes.Status201Created)
            .Produces<ProblemResponse>(StatusCodes.Status400BadRequest)
            .Produces<ProblemResponse>(StatusCodes.Status403Forbidden);

        admin.MapDelete("/keys/{keyId}", (Func<HttpContext, IResult>)(context =>
            {
                if (services.Access is not { } access) return Unavailable();
                var id = context.Request.RouteValues["keyId"]?.ToString() ?? "";
                var revoked = false;
                var adminKey = access.Accounts.Keys().Any(key => key.Id == id && key.Kind == "admin");
                if (KeyChange(access, context, MaintenanceV1Endpoints.ArrivalEpoch(context, access.Accounts), adminKey, () => revoked = access.Accounts.RevokeKey(id)) is { } refused) return refused;
                if (!revoked) return Problem(404, "No such live key.");
                access.Log.Record("key-revoked", AccessControlMiddleware.CallerOf(context).Name, AccessControlMiddleware.Address(context), id);
                return Results.Json(new JsonObject { ["revoked"] = id }, json.JsonObject);
            }))
            .WithName("revokeKey")
            .WithSummary("Revoke a key at once (a lost phone is cut off without touching other devices). 0.6.1: for the owner or an admin who is signed in, or the admin token; never with a key (403). Only the owner revokes the permanent admin key.")
            .Produces<JsonObject>(StatusCodes.Status200OK)
            .Produces<ProblemResponse>(StatusCodes.Status403Forbidden)
            .Produces<ProblemResponse>(StatusCodes.Status404NotFound);

        admin.MapPost("/keys/admin-token/regenerate", (Func<HttpContext, IResult>)(context =>
            {
                if (services.Access is not { } access) return Unavailable();
                if (AccessControlMiddleware.CallerOf(context).Role != Role.Owner) return Problem(403, "Only the owner can regenerate the admin token.");
                var token = "";
                var asked = AccessControlMiddleware.CallerOf(context);
                if (OwnerOnly(access, asked, MaintenanceV1Endpoints.ArrivalEpoch(context, access.Accounts), () => token = access.Accounts.RegenerateAdminToken()) is { } gone) return gone;
                access.RegisterSecret?.Invoke(token);
                access.Log.Record("admin-token-regenerated", AccessControlMiddleware.CallerOf(context).Name, AccessControlMiddleware.Address(context));
                return Results.Json(new JsonObject { ["admin_token"] = token }, json.JsonObject);
            }))
            .WithName("regenerateAdminToken")
            .WithSummary("Owner only: replace the automatic admin token; the old one stops working at once.")
            .Produces<JsonObject>(StatusCodes.Status200OK)
            .Produces<ProblemResponse>(StatusCodes.Status403Forbidden);

        // Accounts (owner only).
        admin.MapGet("/accounts", (Func<HttpContext, IResult>)(context =>
            {
                if (services.Access is not { } access) return Unavailable();
                if (AccessControlMiddleware.CallerOf(context).Role != Role.Owner) return Problem(403, "Only the owner manages accounts.");
                return Results.Json(new JsonObject { ["items"] = new JsonArray(access.Accounts.Accounts().Select(AccountJson).ToArray()) }, json.JsonObject);
            }))
            .WithName("getAccounts")
            .WithSummary("Owner only: accounts with role and sign-in source (no password data). 0.6.1: two_factor says whether the account uses two-factor sign-in.")
            .Produces<JsonObject>(StatusCodes.Status200OK);

        admin.MapPost("/accounts", (Func<HttpContext, Task<IResult>>)(async context =>
            {
                if (services.Access is not { } access) return Unavailable();
                var caller = AccessControlMiddleware.CallerOf(context);
                if (caller.Role != Role.Owner) return Problem(403, "Only the owner manages accounts.");
                // 0.6.1 (audit s40): a body can be sent slowly; the owner role is checked again when the account is made.
                var epoch = MaintenanceV1Endpoints.ArrivalEpoch(context, access.Accounts);
                var body = await Body(context).ConfigureAwait(false);
                try
                {
                    Account account = null!;
                    if (OwnerOnly(access, caller, epoch, () => account = access.Accounts.CreateUser(Text(body["username"]), Text(body["password"]), Roles.Parse(Text(body["role"])))) is { } gone) return gone;
                    access.Log.Record("user-created", caller.Name, AccessControlMiddleware.Address(context), account.Name + " (" + Roles.Name(account.Role) + ")");
                    return Results.Json(AccountJson(account).AsObject(), json.JsonObject, statusCode: 201);
                }
                catch (AccountException error) { return Problem(400, error.Message); }
            }))
            .Accepts<JsonObject>("application/json")
            .WithName("createAccount")
            .WithSummary("Owner only: add an admin or guest account with a password.")
            .Produces<JsonObject>(StatusCodes.Status201Created)
            .Produces<ProblemResponse>(StatusCodes.Status400BadRequest);

        admin.MapDelete("/accounts/{accountId}", (Func<HttpContext, IResult>)(context =>
            {
                if (services.Access is not { } access) return Unavailable();
                var caller = AccessControlMiddleware.CallerOf(context);
                if (caller.Role != Role.Owner) return Problem(403, "Only the owner manages accounts.");
                var id = context.Request.RouteValues["accountId"]?.ToString() ?? "";
                try
                {
                    var deleted = false;
                    if (OwnerOnly(access, caller, MaintenanceV1Endpoints.ArrivalEpoch(context, access.Accounts), () => { deleted = access.Accounts.DeleteUser(id); if (deleted) access.Accounts.EndSessions(id); }) is { } gone) return gone;
                    if (!deleted) return Problem(404, "No such account.");
                }
                catch (AccountException error) { return Problem(409, error.Message); }
                access.Log.Record("user-deleted", caller.Name, AccessControlMiddleware.Address(context), id);
                return Results.Json(new JsonObject { ["deleted"] = id }, json.JsonObject);
            }))
            .WithName("deleteAccount")
            .WithSummary("Owner only: remove an account (not the owner); its sessions end.")
            .Produces<JsonObject>(StatusCodes.Status200OK)
            .Produces<ProblemResponse>(StatusCodes.Status404NotFound);

        MapTwoFactor(auth, admin, services, json);

        admin.MapGet("/security/events", (Func<HttpContext, IResult>)(context =>
            {
                context.Response.Headers.CacheControl = "no-store";
                if (services.Access is not { } access) return Unavailable();
                var kind = context.Request.Query["kind"].ToString();
                var limit = int.TryParse(context.Request.Query["limit"].ToString(), out var parsed) ? parsed : 200;
                return Results.Json(access.Log.Snapshot(kind.Length == 0 ? null : kind, limit), json.JsonObject);
            }))
            .WithName("getSecurityEvents")
            .WithSummary("Security log: sign-ins, failed sign-ins, slow-downs, key, token and account events, newest first; filter with ?kind=.")
            .Produces<JsonObject>(StatusCodes.Status200OK);
    }

    /// <summary>0.6.1 (audit a8): AUTH_METHOD=basic while the owner has two-factor sign-in: the owner cannot sign in. Null otherwise.</summary>
    internal static string? BasicOwnerTwoFactorProblem(AccountStore accounts, AutoSourcarr.Core.Settings.AutoSourcarrSettings settings) =>
        settings.AuthMethod == "basic" && accounts.Accounts().FirstOrDefault(account => account.Role == Role.Owner) is { TwoFactor: true } owner
            ? "The owner (" + owner.Name + ") has two-factor sign-in, and the browser sign-in window (AUTH_METHOD=basic) cannot ask for a code, so the owner cannot sign in. "
                + "Set AUTH_METHOD=forms and restart: the login page asks for the code. To stay with basic sign-in, the owner first switches two-factor off under "
                + "Settings > Security while AUTH_METHOD=forms is set; with the phone lost, start once with AUTH_RESET_OWNER=true."
            : null;

    /// <summary>
    /// 0.6.1 (audit s41): who makes and revokes keys. A key is a credential: a script key with admin rights that could
    /// call these routes minted itself a permanent admin key (which passes every "owner or admin account, not a script
    /// key" gate), or revoked the keys of everyone else. The rule: the owner or an admin who is signed in (login page,
    /// browser sign-in window or sign-in portal), or the admin token; never a key of any kind (admin, script, reader).
    /// The permanent admin key (kind admin: an admin's full reach, belonging to no account) is made and revoked by the
    /// owner only. Decided again together with the write, for the sign-in the request arrived with. Null when it ran.
    /// </summary>
    internal static IResult? KeyChange(AccessControlServices access, HttpContext context, long? epoch, bool adminKey, Action change)
    {
        var caller = AccessControlMiddleware.CallerOf(context);
        if (caller.Via is not ("session" or "basic" or "external" or "admin-token") || !Roles.IsAdmin(caller.Role))
            return Problem(403, "Keys are made and revoked by the owner or an admin who is signed in, or with the admin token: not with a key. Nothing was changed.");
        if (adminKey)
            return caller.Role != Role.Owner ? Problem(403, "Only the owner makes or revokes the permanent admin key: it has an admin's full reach and belongs to no account. Nothing was changed.")
                : MaintenanceV1Endpoints.AsOwner(context, access.Accounts, epoch, change) ? null : Problem(403, RecoveryCodesV1Endpoints.NoLongerOwner);
        return MaintenanceV1Endpoints.AsOwnerOrAdmin(context, access.Accounts, epoch, change) ? null
            : Problem(MaintenanceV1Endpoints.RefusalStatus(context), MaintenanceV1Endpoints.RefusalText(context, MaintenanceV1Endpoints.NoLongerAdmin));
    }

    private static bool ExternalOwnerSetsPassword(Caller caller, AutoSourcarr.Core.Settings.AutoSourcarrSettings settings) =>
        caller is { Via: "external", Role: Role.Owner, KeyId: not null } && settings.AuthMethod == "external" && settings.AuthFallbackMethod == "forms";

    private static JsonNode KeyJson(ApiKey key) => new JsonObject
    {
        ["id"] = key.Id, ["name"] = key.Name, ["kind"] = key.Kind, ["role"] = Roles.Name(key.Role), ["prefix"] = key.Prefix,
        ["created"] = key.Created, ["last_used"] = key.LastUsed, ["revoked"] = key.Revoked
    };

    private static JsonNode AccountJson(Account account) => new JsonObject
    {
        ["id"] = account.Id, ["name"] = account.Name, ["role"] = Roles.Name(account.Role), ["source"] = account.Source,
        ["created"] = account.Created, ["has_password"] = account.HasPassword, ["two_factor"] = account.TwoFactor
    };

    // 0.6.2 (security read 58): at most 64 KiB of body (names, passwords, codes), 413 past it. Sign-in, setup and owner
    // recovery need no sign-in, and the server's own limit is 30 MB. What is not a JSON object is an empty one, as before.
    private static async Task<JsonObject> Body(HttpContext context)
    {
        try { return await AutoSourcarr.Api.Http.ApiJson.ReadObjectAsync(context.Request, 65536).ConfigureAwait(false); }
        catch (AutoSourcarr.Api.Http.ApiProblem problem) when (problem.StatusCode == 400) { return new JsonObject(); }
    }

    private static string Text(JsonNode? node) => node is JsonValue value && value.TryGetValue<string>(out var text) ? text : "";
    private static IResult Unavailable() => Problem(503, "Accounts are not available in this host.");
    private static IResult Problem(int status, string detail) =>
        Results.Json(new ProblemResponse(detail), ApiJsonContext.Default.ProblemResponse, statusCode: status);
}

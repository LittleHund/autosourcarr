using System.Globalization;
using System.Text.Json.Nodes;
using AutoSourcarr.Api.Security;
using AutoSourcarr.Core.Accounts;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;

namespace AutoSourcarr.Api.Endpoints;

/// <summary>What the guest routes need from the running app (null answers 503).</summary>
public sealed class GuestsV1Services
{
    /// <summary>GUEST_ACCESS and GUEST_TOKEN_IDLE_DAYS as they are in force.</summary>
    public required Func<GuestOptions> Options { get; init; }
    /// <summary>Drops the remembered options, so the next read takes the saved settings (called right after a save).</summary>
    public required Action Refresh { get; init; }
    public required GuestRequestServices Requests { get; init; }
}

/// <summary>
/// 0.6.2 (GST-1, GST-2; owner decision: invite only). The admin side under /api/v1/guests (mode, invites, devices), the
/// public exchange of an invite link for a device token, and the first route made for guests (the cached catalogue
/// list under /api/v1/guest/).
/// Invites are credentials for somebody else, so they follow the rule of the keys (AccountsV1Endpoints.KeyChange):
/// made, renewed and revoked by the owner or an admin who is signed in, or with the admin token; never with a key,
/// decided again together with the write. No answer but the one that makes a link carries its code, no answer at all
/// carries a device token (it goes into an HttpOnly cookie), and the list shows labels, device names and times only.
/// </summary>
internal static class GuestsV1Endpoints
{
    internal const string InvalidLink = "This invite link does not work: it was used already, replaced by a newer one, revoked, or it is older than 7 days. Ask for a new link.";
    private const string NoLoginPage = "Guest invites are used on the login page of AutoSourcarr, and this address has none. With sign-in through a portal (AUTH_METHOD=external) the guests are the members of "
        + "AUTH_GUEST_GROUPS; an invite link only works at the address that shows the AutoSourcarr login page (AUTH_FALLBACK_METHOD=forms, usually the LAN address). With AUTH_METHOD=basic there are no guest invites.";

    internal static void Map(RouteGroupBuilder group, ApiV1Services services, ApiJsonContext json)
    {
        IResult Problem(int status, string detail) => Results.Json(new ProblemResponse(detail), json.ProblemResponse, statusCode: status);
        IResult Answer(JsonObject value, int status = 200) => Results.Json(value, json.JsonObject, statusCode: status);
        IResult Unavailable() => Problem(503, "Guest access is not available in this host.");
        static string Text(JsonNode? node) => node is JsonValue value && value.TryGetValue<string>(out var text) ? text : "";
        // 0.6.2 (security read 58): at most 16 KiB of body (a label, a code and a device name), 413 past it. The exchange
        // needs no sign-in, and the server's own limit is 30 MB. What is not a JSON object is an empty one, as before.
        static async Task<JsonObject> Body(HttpContext context)
        {
            try { return await AutoSourcarr.Api.Http.ApiJson.ReadObjectAsync(context.Request).ConfigureAwait(false); }
            catch (AutoSourcarr.Api.Http.ApiProblem problem) when (problem.StatusCode == 400) { return new JsonObject(); }
        }
        // Where a device token can be used at all: the login page exists for somebody (forms sign-in, or the forms fallback).
        string Where()
        {
            var settings = services.Settings();
            return settings.AuthMethod == "forms" ? "login-page" : settings.AuthMethod == "external" && settings.AuthFallbackMethod == "forms" ? "fallback-login-page" : "none";
        }
        static JsonObject InviteJson(GuestInvite invite) => new()
        {
            ["id"] = invite.Id, ["label"] = invite.Label, ["identity"] = RequestProfile.GuestPrefix + invite.Id, ["created"] = invite.Created, ["created_by"] = invite.CreatedBy,
            ["link_pending"] = invite.LinkExpires is not null, ["link_expires"] = invite.LinkExpires, ["devices"] = invite.Devices,
        };
        static JsonObject Link(string code) => new() { ["path"] = AccessPolicy.GuestJoinPage + "#" + code, ["valid_days"] = (int)AccountStore.GuestLinkLifetime.TotalDays };

        group.MapGet("/guests", (Func<HttpContext, IResult>)(context =>
            {
                context.Response.Headers.CacheControl = "no-store";
                if (services.Access is not { } access || services.Guests is not { } guests) return Unavailable();
                var options = guests.Options();
                var settings = services.Settings();
                var (invites, devices) = access.Accounts.Guests();
                return Answer(new JsonObject
                {
                    ["mode"] = options.Enabled ? GuestOptions.ModeInvite : GuestOptions.ModeOff, ["idle_days"] = options.IdleDays,
                    // Where invite links work with the sign-in in force, and who is a guest through the sign-in portal.
                    ["invites_work"] = Where(), ["sign_in"] = settings.AuthMethod,
                    ["portal_guest_groups"] = settings.AuthMethod == "external" ? settings.AuthGuestGroups : null,
                    ["max_invites"] = AccountStore.MaxGuestInvites, ["max_devices_per_invite"] = AccountStore.MaxGuestDevicesPerInvite,
                    ["link_valid_days"] = (int)AccountStore.GuestLinkLifetime.TotalDays,
                    ["invites"] = new JsonArray(invites.Select(invite => (JsonNode)InviteJson(invite)).ToArray()),
                    ["devices"] = new JsonArray(devices.Select(device => (JsonNode)new JsonObject
                    {
                        ["id"] = device.Id, ["invite_id"] = device.InviteId, ["label"] = device.Label, ["name"] = device.Name,
                        ["created"] = device.Created, ["last_used"] = device.LastUsed, ["expires"] = device.Expires,
                    }).ToArray()),
                });
            }))
            .WithName("getGuests")
            .WithSummary("0.6.2: guest access by invite. mode (off or invite: GUEST_ACCESS), idle_days (GUEST_TOKEN_IDLE_DAYS), invites_work (login-page, fallback-login-page or none: where an invite link can be used with the sign-in in force), portal_guest_groups (external sign-in: AUTH_GUEST_GROUPS), the invites (id, label, identity guest:<id>, created, created_by, link_pending, link_expires, devices) and the guest devices (id, invite_id, label, name, created, last_used, expires). Never a link code or a device token.")
            .Produces<JsonObject>(StatusCodes.Status200OK)
            .Produces<ProblemResponse>(StatusCodes.Status503ServiceUnavailable);

        group.MapPost("/guests/invites", (Func<HttpContext, Task<IResult>>)(async context =>
            {
                context.Response.Headers.CacheControl = "no-store";
                if (services.Access is not { } access || services.Guests is null) return Unavailable();
                var epoch = MaintenanceV1Endpoints.ArrivalEpoch(context, access.Accounts);
                var body = await Body(context).ConfigureAwait(false);
                if (Where() == "none") return Problem(409, NoLoginPage);
                var caller = AccessControlMiddleware.CallerOf(context);
                try
                {
                    (GuestInvite Invite, string Code)? created = null;
                    if (AccountsV1Endpoints.KeyChange(access, context, epoch, adminKey: false, () => created = access.Accounts.CreateGuestInvite(Text(body["label"]), caller.Name)) is { } refused) return refused;
                    if (created is not { } made) return Unavailable();
                    access.Log.Record("guest-invite-created", caller.Name, AccessControlMiddleware.Address(context), made.Invite.Label);
                    var answer = InviteJson(made.Invite);
                    answer["link"] = Link(made.Code);
                    return Answer(answer, 201);
                }
                catch (AccountException error) { return Problem(error.NotSaved ? 503 : error.Message.Contains("already", StringComparison.Ordinal) || error.Message == AccountStore.GuestsOff ? 409 : 400, error.Message); }
            }))
            .Accepts<JsonObject>("application/json")
            .WithName("createGuestInvite")
            .WithSummary("0.6.2: make a guest invite for one person or device (body {label}: who it is for, 1 to 64 characters, unique). The answer carries link.path, the one-time link (/guest/join#code, valid 7 days), only here: put the address of the AutoSourcarr login page in front of it and give it to the guest as a link or QR code. For the owner or an admin who is signed in, or the admin token; never with a key (403). 409 while GUEST_ACCESS is off or the sign-in has no login page.")
            .Produces<JsonObject>(StatusCodes.Status201Created)
            .Produces<ProblemResponse>(StatusCodes.Status400BadRequest)
            .Produces<ProblemResponse>(StatusCodes.Status403Forbidden)
            .Produces<ProblemResponse>(StatusCodes.Status409Conflict);

        group.MapPost("/guests/invites/{inviteId}/link", (Func<HttpContext, IResult>)(context =>
            {
                context.Response.Headers.CacheControl = "no-store";
                if (services.Access is not { } access || services.Guests is null) return Unavailable();
                if (Where() == "none") return Problem(409, NoLoginPage);
                var id = context.Request.RouteValues["inviteId"]?.ToString() ?? "";
                var caller = AccessControlMiddleware.CallerOf(context);
                try
                {
                    string? code = null;
                    if (AccountsV1Endpoints.KeyChange(access, context, MaintenanceV1Endpoints.ArrivalEpoch(context, access.Accounts), adminKey: false, () => code = access.Accounts.RenewGuestInviteLink(id)) is { } refused) return refused;
                    if (code is null) return Problem(404, "No such guest invite.");
                    access.Log.Record("guest-invite-created", caller.Name, AccessControlMiddleware.Address(context), "new link for invite " + id);
                    return Answer(new JsonObject { ["id"] = id, ["link"] = Link(code) }, 201);
                }
                catch (AccountException error) { return Problem(error.NotSaved ? 503 : 409, error.Message); }
            }))
            .WithName("renewGuestInviteLink")
            .WithSummary("0.6.2: a new one-time link for an invite that exists (another device of the same person, at most 5, or a link that was lost or is older than 7 days). An unused older link of the invite stops working. Same callers as creating an invite.")
            .Produces<JsonObject>(StatusCodes.Status201Created)
            .Produces<ProblemResponse>(StatusCodes.Status403Forbidden)
            .Produces<ProblemResponse>(StatusCodes.Status404NotFound)
            .Produces<ProblemResponse>(StatusCodes.Status409Conflict);

        group.MapDelete("/guests/invites/{inviteId}", (Func<HttpContext, IResult>)(context =>
            {
                if (services.Access is not { } access || services.Guests is null) return Unavailable();
                var id = context.Request.RouteValues["inviteId"]?.ToString() ?? "";
                var caller = AccessControlMiddleware.CallerOf(context);
                try
                {
                    (string Label, int Devices)? revoked = null;
                    if (AccountsV1Endpoints.KeyChange(access, context, MaintenanceV1Endpoints.ArrivalEpoch(context, access.Accounts), adminKey: false, () => revoked = access.Accounts.RevokeGuestInvite(id)) is { } refused) return refused;
                    if (revoked is not { } gone) return Problem(404, "No such guest invite.");
                    access.Log.Record("guest-invite-revoked", caller.Name, AccessControlMiddleware.Address(context), gone.Label + " (" + gone.Devices.ToString(CultureInfo.InvariantCulture) + " device" + (gone.Devices == 1 ? "" : "s") + " ended)");
                    return Answer(new JsonObject { ["revoked"] = id, ["devices_ended"] = gone.Devices });
                }
                catch (AccountException error) { return Problem(503, error.Message); }
            }))
            .WithName("revokeGuestInvite")
            .WithSummary("0.6.2: revoke a guest invite at once: its unused link and every device made from it stop working. Same callers as creating an invite.")
            .Produces<JsonObject>(StatusCodes.Status200OK)
            .Produces<ProblemResponse>(StatusCodes.Status403Forbidden)
            .Produces<ProblemResponse>(StatusCodes.Status404NotFound);

        group.MapDelete("/guests/devices/{deviceId}", (Func<HttpContext, IResult>)(context =>
            {
                if (services.Access is not { } access || services.Guests is null) return Unavailable();
                var id = context.Request.RouteValues["deviceId"]?.ToString() ?? "";
                var caller = AccessControlMiddleware.CallerOf(context);
                try
                {
                    GuestIdentity? revoked = null;
                    if (AccountsV1Endpoints.KeyChange(access, context, MaintenanceV1Endpoints.ArrivalEpoch(context, access.Accounts), adminKey: false, () => revoked = access.Accounts.RevokeGuestDevice(id)) is { } refused) return refused;
                    if (revoked is null) return Problem(404, "No such guest device.");
                    access.Log.Record("guest-device-revoked", caller.Name, AccessControlMiddleware.Address(context), revoked.Label + ": " + revoked.DeviceName);
                    return Answer(new JsonObject { ["revoked"] = id });
                }
                catch (AccountException error) { return Problem(503, error.Message); }
            }))
            .WithName("revokeGuestDevice")
            .WithSummary("0.6.2: revoke one guest device at once (a lost phone); the invite and its other devices stay. Same callers as creating an invite.")
            .Produces<JsonObject>(StatusCodes.Status200OK)
            .Produces<ProblemResponse>(StatusCodes.Status403Forbidden)
            .Produces<ProblemResponse>(StatusCodes.Status404NotFound);

        // Public like /api/v1/auth/login (AccessPolicy.GuestExchangePath): the code is the credential.
        group.MapPost("/guests/exchange", (Func<HttpContext, Task<IResult>>)(async context =>
            {
                context.Response.Headers.CacheControl = "no-store";
                if (services.Access is not { } access || services.Guests is not { } guests) return Unavailable();
                // Only where the login page is: never on a request from the trusted proxy (there the portal says who is a guest).
                if (!AccessControlMiddleware.UsesLoginPage(context)) return Problem(409, NoLoginPage);
                var address = AccessControlMiddleware.Address(context);
                // Counted before the body is read and before the code is looked at, right or wrong.
                if (guests.Requests.Exchange.Hit(address) is { } retry)
                {
                    context.Response.Headers.RetryAfter = Math.Max(1, (int)Math.Ceiling(retry.TotalSeconds)).ToString(CultureInfo.InvariantCulture);
                    // 0.6.2 (security read 58, finding 5): behind a proxy that is not trusted every visitor has the proxy's
                    // address, so ten tries of anybody refuse every invite link. The admins are told, as for sign-ins.
                    if (AccessControlMiddleware.SharedAddress(context))
                        access.Burst?.Invoke("Guest invite links are opened through a reverse proxy at " + address + " that is not in AUTH_TRUSTED_PROXIES, so every visitor shares its address and "
                            + "the tries of one refuse the others' invite links for 15 minutes. Set AUTH_TRUSTED_PROXIES to the proxy's address.");
                    return Problem(429, "Too many invite links were tried from this address; wait 15 minutes.");
                }
                var body = await Body(context).ConfigureAwait(false);
                (GuestDevice Device, string Token)? joined;
                // Everything is decided inside the exchange, under the account lock, together with the write (after the body).
                try { joined = access.Accounts.ExchangeGuestInvite(Text(body["code"]), Text(body["device"])); }
                catch (AccountException error) { return Problem(503, error.Message); }
                if (joined is not { } made)
                {
                    // A few lines a minute in all (finding 5): failed tries need no credential and must not fill the log.
                    if (guests.Requests.JoinFailedLog.Hit("all") is null)
                        access.Log.Record("guest-join-failed", "", address, guests.Options().Enabled ? "an invite link that does not work (used, replaced, revoked or expired)" : "guest access is switched off");
                    return Problem(400, InvalidLink);
                }
                AccessControlMiddleware.IssueGuestCookie(context, made.Token);
                access.Log.Record("guest-device-joined", made.Device.Label, address, made.Device.Name);
                return Answer(new JsonObject { ["joined"] = true, ["label"] = made.Device.Label, ["device"] = made.Device.Name, ["idle_days"] = guests.Options().IdleDays });
            }))
            .Accepts<JsonObject>("application/json")
            .WithName("exchangeGuestInvite")
            .WithSummary("0.6.2, no sign-in needed: exchange the code of a guest invite link (body {code, device: a short name for this device}) for a guest device token. The token is set as an HttpOnly cookie and is in no answer; the code works once. 400 for a link that does not work, 409 where there is no login page, 429 after 10 tries in 15 minutes from one address.")
            .Produces<JsonObject>(StatusCodes.Status200OK)
            .Produces<ProblemResponse>(StatusCodes.Status400BadRequest)
            .Produces<ProblemResponse>(StatusCodes.Status409Conflict)
            .Produces<ProblemResponse>(StatusCodes.Status429TooManyRequests);

        // Guests are answered from the snapshot cache before routing (GuestRequestMiddleware). This handler is what an admin
        // gets (the same answer, read directly), and what a guest gets when the cache is not there (safe mode): 503.
        group.MapGet("/guest/catalogue/entries", (Func<HttpContext, Task<IResult>>)(async context =>
            {
                context.Response.Headers.CacheControl = "no-store";
                if (services.Guests is not { } guests) return Unavailable();
                GuestSnapshotRoute? route;
                try { route = guests.Requests.Route(context.Request, AccessPolicy.Canonical(context.Request.Path.Value ?? "")); }
                catch (Http.ApiProblem problem) { return Problem(problem.StatusCode, problem.Message); }
                if (route is null) return Problem(503, "The guest catalogue is not available right now.");
                var snapshot = await route.Build(context.RequestAborted).ConfigureAwait(false);
                return new SnapshotResult(snapshot);
            }))
            .WithName("listGuestCatalogueEntries")
            .WithSummary("0.6.2: the catalogue list as guests read it: cards (title, description, people, genre, status, kind, cover address, source names) newest first in pages of 'limit' (default 50, at most 100) continued with 'cursor', or matching 'search' (local titles, one page). Guests are answered from a cached snapshot that is rebuilt after a change; nothing about matching, source addresses or settings is in it. For guests and admins; not for reader or script keys.")
            .Produces<JsonObject>(StatusCodes.Status200OK)
            .Produces<ProblemResponse>(StatusCodes.Status503ServiceUnavailable);
    }

    private sealed class SnapshotResult(AutoSourcarr.Core.Guests.GuestSnapshot snapshot) : IResult
    {
        public Task ExecuteAsync(HttpContext httpContext)
        {
            httpContext.Response.StatusCode = snapshot.Status;
            httpContext.Response.ContentType = "application/json; charset=utf-8";
            httpContext.Response.ContentLength = snapshot.Body.Length;
            return httpContext.Response.Body.WriteAsync(snapshot.Body, httpContext.RequestAborted).AsTask();
        }
    }

    /// <summary>
    /// What a settings save did to guest access, to be called inside the gated save (under the owner lock and the account
    /// lock), right after the settings were written. Switching GUEST_ACCESS off removes every invite and device token in
    /// the same step, so no request can use one after the save; a shorter GUEST_TOKEN_IDLE_DAYS removes the devices that
    /// are now past it. Returns the line for the security log (written by the caller after the locks), or null.
    /// </summary>
    internal static string? SettingsSaved(ApiV1Services services, GuestOptions before)
    {
        if (services.Access is not { } access || services.Guests is not { } guests) return null;
        guests.Refresh();
        var now = guests.Options();
        try
        {
            // Asked for what is in force now, not for what changed: with guest access off nothing may be left, whatever
            // this side remembered from before the save.
            if (!now.Enabled)
            {
                var (invites, devices) = access.Accounts.EndGuestAccess();
                return before.Enabled || invites + devices > 0
                    ? "GUEST_ACCESS = off: " + invites.ToString(CultureInfo.InvariantCulture) + " invite(s) and " + devices.ToString(CultureInfo.InvariantCulture) + " device(s) ended" : null;
            }
            if (now.IdleDays != before.IdleDays) access.Accounts.SweepGuests();
        }
        // The settings are saved; only accounts.json could not be written. Nothing is usable meanwhile: every use asks the
        // settings in force (off refuses, the idle time is compared again), and the next start removes the rows.
        catch (AccountException error) when (error.NotSaved)
        { return "the guest settings changed, but the invites and devices they end could not be removed from accounts.json yet; they are refused at every use and removed at the next start"; }
        if (now == before) return null;
        return (now.Enabled != before.Enabled ? "GUEST_ACCESS = invite" : "") + (now.Enabled != before.Enabled && now.IdleDays != before.IdleDays ? ", " : "")
            + (now.IdleDays != before.IdleDays ? "GUEST_TOKEN_IDLE_DAYS = " + now.IdleDays.ToString(CultureInfo.InvariantCulture) : "");
    }
}

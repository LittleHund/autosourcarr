using System.Globalization;
using System.Text.Json.Nodes;
using AutoSourcarr.Api.Http;
using AutoSourcarr.Core.Notifications;
using AutoSourcarr.Core.Notifications.Push;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;

namespace AutoSourcarr.Api.Endpoints;

/// <summary>What the push routes need from the running app (null answers 503).</summary>
public sealed class PushV1Services
{
    public required WebPushChannel Channel { get; init; }
    /// <summary>The hub the channel is part of: a new device's owner becomes a recipient, and the cached targets are dropped.</summary>
    public required NotificationHub Hub { get; init; }
    /// <summary>AUTOSOURCARR_PUBLIC_URL as it is in force.</summary>
    public required Func<string> PublicAddress { get; init; }
    /// <summary>0.6.1 (audit p11b): the name to show for a profile in the owner's list of all devices (an account's name; the sign-in portal's user name).</summary>
    public Func<string, string>? UserName { get; init; }
}

/// <summary>
/// 0.6.1 (UI-15, SET-11 part 2): web push under /api/v1/push, and the two files a browser needs to install the app
/// and receive push (the web manifest and the service worker). Admin and owner only, like the Notifications tab
/// (the default of the access policy for /api/). A caller lists, adds and removes only their own devices: the
/// profile is the one of the request, never a name from the body. No answer carries a subscription's address or
/// keys, and the VAPID private key never leaves the server.
/// 0.6.1 (audit p11b): a device is tied to the sign-in that enabled it, and the owner alone can list every user's
/// devices (user name and device name, nothing else) and revoke one.
/// </summary>
internal static class PushV1Endpoints
{
    public const string WorkerPath = "/service-worker.js", WorkerFile = "service-worker.js";
    /// <summary>The worker runs with this policy: it may only load and fetch from this app.</summary>
    public const string WorkerPolicy = "default-src 'self'; worker-src 'self'";
    /// <summary>
    /// Served in place of the worker when PUSH_ENABLED is off: a browser that still has the worker fetches this on its
    /// next check, and it removes itself (and its push subscription goes with it).
    /// </summary>
    public const string RetiredWorker = "/* AutoSourcarr: push is switched off (PUSH_ENABLED). This worker removes itself. */\n"
        + "self.addEventListener('install',()=>self.skipWaiting());\n"
        + "self.addEventListener('activate',event=>event.waitUntil(self.registration.unregister()));\n";

    internal static void Map(RouteGroupBuilder group, ApiV1Services api, ApiJsonContext json)
    {
        IResult Problem(int status, string detail) => Results.Json(new ProblemResponse(detail), json.ProblemResponse, statusCode: status);
        IResult Answer(JsonObject value) => Results.Json(value, json.JsonObject);
        IResult Unavailable() => Problem(503, "Push notifications are not available in this host.");
        const string NoProfile = "Reader and script keys have no push devices.";
        // 0.6.1 (audit p11c): a device is tied to a sign-in, which ends it (sign-out, new password, removal, the sign-in
        // portal). The admin token and keys have no sign-in to end: a device enabled with one would keep receiving
        // after the token is regenerated or the key revoked. They cannot have devices; the other notification
        // channels are not personal and stay open to them. 0.6.1 (audit p11d): who that is, is RequestProfile.HoldsDevices.
        const string NoSignIn = "Push devices belong to a signed-in user. Sign in with your account, not with the admin token or an API key, to use notifications on a device.";

        group.MapGet("/push", (Func<HttpContext, IResult>)(context =>
            {
                context.Response.Headers.CacheControl = "no-store";
                if (api.Push is not { } services) return Unavailable();
                if (Security.RequestProfile.For(context, api.Settings()) is not { } profile) return Problem(403, NoProfile);
                if (!profile.HoldsDevices) return Problem(403, NoSignIn);
                var answer = Overview(services, profile.Key);
                // The owner's page also offers the list of every user's devices (GET /push/devices).
                answer["all_devices"] = Security.AccessControlMiddleware.CallerOf(context).Role == Core.Accounts.Role.Owner;
                return Answer(answer);
            }))
            .WithName("getPush")
            .WithSummary("Push to this user's devices: whether push is on (PUSH_ENABLED), the public key a browser subscribes with, profile (an opaque tag of the signed-in user), your devices (id, short name, when added, last send, last problem), your choice to hide details on the lock screen, and whether the public address allows install and push (https). No device address or key is returned.")
            .Produces<JsonObject>(StatusCodes.Status200OK)
            .Produces<ProblemResponse>(StatusCodes.Status403Forbidden)
            .Produces<ProblemResponse>(StatusCodes.Status503ServiceUnavailable);

        group.MapPost("/push/subscriptions", (Func<HttpContext, Task<IResult>>)(async context =>
            {
                if (api.Push is not { } services) return Unavailable();
                if (Security.RequestProfile.For(context, api.Settings()) is not { } profile) return Problem(403, NoProfile);
                if (!profile.HoldsDevices) return Problem(403, NoSignIn);
                JsonObject body;
                try { body = await ApiJson.ReadObjectAsync(context.Request, 8192).ConfigureAwait(false); }
                catch (ApiProblem error) { return Problem(error.StatusCode, error.Message); }
                if (!services.Channel.Enabled) return Problem(409, "Push is switched off (PUSH_ENABLED).");
                var keys = body["keys"] as JsonObject;
                PushDevice device;
                // 0.6.1 (audit p11c): the device is tied to the sign-in this request was authenticated with (the epoch the
                // access check validated), not one read now: a session ended while the request was on its way must not
                // leave a device under the new epoch. An account profile without that value is refused the same way.
                // 0.6.1 (audit p11d): a user of the sign-in portal has no epoch; theirs is the revocation stamp taken
                // before the access check (NotificationSeenAsync). Without one (a host without that step) nothing is saved.
                var session = NotificationAccess.IsAccount(profile.Key) ? Security.AccessControlMiddleware.CallerOf(context).SessionEpoch ?? long.MinValue : 0;
                var stamp = context.Items.TryGetValue(Security.RequestProfile.StampItem, out var taken) && taken is long at ? at : long.MinValue;
                try
                {
                    device = services.Channel.Subscriptions.Add(profile.Key, Text(body, "endpoint"), Text(keys, "p256dh"), Text(keys, "auth"),
                        PushSubscriptions.DeviceName(context.Request.Headers.UserAgent.ToString()), DateTimeOffset.UtcNow, session,
                        services.Channel.Access is { } access ? () => access.SignInStands(profile.Key, session, stamp) : null);
                    // Whose choices count is the admin accounts plus everyone who saved choices. A user without an account
                    // (external sign-in) who never saved any would get nothing, not even the urgent kinds that are on by
                    // default: saving their (unchanged, default) choices makes them a recipient.
                    if (!services.Hub.Preferences.SavedUsers().Contains(profile.Key, StringComparer.Ordinal))
                        services.Hub.Preferences.Save(profile.Key, NotificationPreferences.Json(services.Hub.Preferences.Of(profile.Key)));
                }
                catch (ArgumentException error) { return Problem(400, error.Message); }
                catch (PushSignInEndedException error) { return Problem(409, error.Message); }
                catch (Exception error) when (error is IOException or UnauthorizedAccessException) { return Problem(500, "The device could not be saved (" + error.GetType().Name + ")."); }
                services.Hub.InvalidateTargets();
                var answer = Overview(services, profile.Key);
                answer["device"] = device.Id;
                return Answer(answer);
            }))
            .Accepts<JsonObject>("application/json")
            .WithName("addPushSubscription")
            .WithSummary("Add or refresh this browser as one of your push devices: {endpoint, keys: {p256dh, auth}} exactly as the browser's PushSubscription gives them. The endpoint must be an https address at a browser's push service (Chrome, Firefox, Edge, Safari), anything else answers 400; the device is named from the User-Agent (for example \"Chrome on Android\"). Answers the overview plus device, the id of this one.")
            .Produces<JsonObject>(StatusCodes.Status200OK)
            .Produces<ProblemResponse>(StatusCodes.Status400BadRequest)
            .Produces<ProblemResponse>(StatusCodes.Status403Forbidden)
            .Produces<ProblemResponse>(StatusCodes.Status409Conflict)
            .Produces<ProblemResponse>(StatusCodes.Status503ServiceUnavailable);

        group.MapDelete("/push/subscriptions/{deviceId}", (Func<HttpContext, IResult>)(context =>
            {
                if (api.Push is not { } services) return Unavailable();
                if (Security.RequestProfile.For(context, api.Settings()) is not { } profile) return Problem(403, NoProfile);
                if (!profile.HoldsDevices) return Problem(403, NoSignIn);
                try
                {
                    // Another user's device answers exactly like one that does not exist.
                    if (!services.Channel.Subscriptions.Remove(profile.Key, context.Request.RouteValues["deviceId"]?.ToString() ?? "")) return Problem(404, "You have no such device.");
                }
                catch (Exception error) when (error is IOException or UnauthorizedAccessException) { return Problem(500, "The device could not be removed (" + error.GetType().Name + ")."); }
                services.Hub.InvalidateTargets();
                return Answer(Overview(services, profile.Key));
            }))
            .WithName("removePushSubscription")
            .WithSummary("Remove one of your own push devices by its id. It gets no more notifications; the browser's own permission stays until it is switched off there.")
            .Produces<JsonObject>(StatusCodes.Status200OK)
            .Produces<ProblemResponse>(StatusCodes.Status403Forbidden)
            .Produces<ProblemResponse>(StatusCodes.Status404NotFound)
            .Produces<ProblemResponse>(StatusCodes.Status503ServiceUnavailable);

        group.MapPut("/push/preferences", (Func<HttpContext, Task<IResult>>)(async context =>
            {
                if (api.Push is not { } services) return Unavailable();
                if (Security.RequestProfile.For(context, api.Settings()) is not { } profile) return Problem(403, NoProfile);
                if (!profile.HoldsDevices) return Problem(403, NoSignIn);
                JsonObject body;
                try { body = await ApiJson.ReadObjectAsync(context.Request, 1024).ConfigureAwait(false); }
                catch (ApiProblem error) { return Problem(error.StatusCode, error.Message); }
                if (body["hide_details"] is not JsonValue value || !value.TryGetValue<bool>(out var hide)) return Problem(400, "hide_details must be true or false.");
                try { services.Channel.Subscriptions.SetHideDetails(profile.Key, hide); }
                catch (ArgumentException error) { return Problem(400, error.Message); }
                catch (Exception error) when (error is IOException or UnauthorizedAccessException) { return Problem(500, "Your choice could not be saved (" + error.GetType().Name + ")."); }
                return Answer(Overview(services, profile.Key));
            }))
            .Accepts<JsonObject>("application/json")
            .WithName("savePushPreferences")
            .WithSummary("Your own push choice: {hide_details}. True (the default) shows only the kind of event and \"Open AutoSourcarr for details.\" on the device; false shows the message text.")
            .Produces<JsonObject>(StatusCodes.Status200OK)
            .Produces<ProblemResponse>(StatusCodes.Status400BadRequest)
            .Produces<ProblemResponse>(StatusCodes.Status403Forbidden)
            .Produces<ProblemResponse>(StatusCodes.Status503ServiceUnavailable);

        group.MapGet("/push/devices", (Func<HttpContext, IResult>)(context =>
            {
                context.Response.Headers.CacheControl = "no-store";
                if (api.Push is not { } services) return Unavailable();
                if (Security.AccessControlMiddleware.CallerOf(context).Role != Core.Accounts.Role.Owner) return Problem(403, OwnerOnly);
                return Answer(AllDevices(services));
            }))
            .WithName("getAllPushDevices")
            .WithSummary("Owner only: the push devices of every user, as {devices: [{ref, user, name, created, last_sent, receiving}]}. user is the account or sign-in name, name the short device name; receiving is false while the user is not a current admin. No device address, key or profile key is returned.")
            .Produces<JsonObject>(StatusCodes.Status200OK)
            .Produces<ProblemResponse>(StatusCodes.Status403Forbidden)
            .Produces<ProblemResponse>(StatusCodes.Status503ServiceUnavailable);

        group.MapDelete("/push/devices/{deviceRef}", (Func<HttpContext, IResult>)(context =>
            {
                if (api.Push is not { } services) return Unavailable();
                if (Security.AccessControlMiddleware.CallerOf(context).Role != Core.Accounts.Role.Owner) return Problem(403, OwnerOnly);
                var wanted = context.Request.RouteValues["deviceRef"]?.ToString() ?? "";
                try
                {
                    var found = services.Channel.Subscriptions.All().FirstOrDefault(item => DeviceRef(item.User, item.Device) == wanted);
                    if (found.Device is null || !services.Channel.Subscriptions.Remove(found.User, found.Device.Id)) return Problem(404, "No such device.");
                }
                catch (Exception error) when (error is IOException or UnauthorizedAccessException) { return Problem(500, "The device could not be removed (" + error.GetType().Name + ")."); }
                services.Hub.InvalidateTargets();
                return Answer(AllDevices(services));
            }))
            .WithName("revokePushDevice")
            .WithSummary("Owner only: revoke one push device of any user by its ref from the list. It gets no more notifications until its user enables it again.")
            .Produces<JsonObject>(StatusCodes.Status200OK)
            .Produces<ProblemResponse>(StatusCodes.Status403Forbidden)
            .Produces<ProblemResponse>(StatusCodes.Status404NotFound)
            .Produces<ProblemResponse>(StatusCodes.Status503ServiceUnavailable);
    }

    private const string OwnerOnly = "Only the owner sees and revokes the devices of other users.";

    private static string DeviceRef(string user, PushDevice device) => PushSubscriptions.UserTag(user) + "-" + device.Id;

    /// <summary>Every user's devices for the owner: who and which device, never an address, a key or the profile key.</summary>
    internal static JsonObject AllDevices(PushV1Services services)
    {
        var channel = services.Channel;
        string Name(string user) => services.UserName?.Invoke(user) is { Length: > 0 } name ? name : user.Contains(':', StringComparison.Ordinal) && !NotificationAccess.IsAccount(user) ? user[(user.IndexOf(':') + 1)..] : "Unknown user";
        return new JsonObject
        {
            ["devices"] = new JsonArray(channel.Subscriptions.All().Select(found => (JsonNode?)new JsonObject
            {
                ["ref"] = DeviceRef(found.User, found.Device), ["user"] = Name(found.User), ["name"] = found.Device.Name, ["created"] = Stamp(found.Device.Created),
                ["last_sent"] = found.Device.LastSent is { } sent ? Stamp(sent) : null, ["receiving"] = channel.Access?.MayReceive(found.User) ?? true,
            }).ToArray()),
        };
    }

    internal static JsonObject Overview(PushV1Services services, string user)
    {
        var channel = services.Channel;
        // What may not stay goes before the list is read (a device of a sign-in that has ended, a refused address).
        if (channel.Enabled) channel.Sweep();
        string key = "", keyProblem = "";
        // The keys are made on first use; without a usable config.key the tab says so instead of failing.
        try { if (channel.Enabled) key = channel.Keys.PublicKey(); }
        catch (Exception error) when (error is Core.Settings.ConfigurationException or IOException or UnauthorizedAccessException or System.Security.Cryptography.CryptographicException)
        { keyProblem = "The push keys could not be read or made (" + error.GetType().Name + "). Check that the config folder is writable and config.key is in place."; }
        return new JsonObject
        {
            ["enabled"] = channel.Enabled, ["public_key"] = key, ["key_problem"] = keyProblem,
            ["hide_details"] = channel.Subscriptions.HideDetails(user), ["channel"] = WebPushChannel.Choice,
            // A tag of the signed-in profile (not its name): the page notes it with a device it enabled, so another
            // user who signs in on the same browser does not take that device over without asking.
            ["profile"] = PushSubscriptions.UserTag(user),
            ["max_devices"] = PushSubscriptions.MaxDevicesPerUser,
            ["devices"] = new JsonArray(channel.Subscriptions.Devices(user).Select(device => (JsonNode?)new JsonObject
            {
                ["id"] = device.Id, ["name"] = device.Name, ["created"] = Stamp(device.Created),
                ["last_sent"] = device.LastSent is { } sent ? Stamp(sent) : null, ["last_error"] = device.LastError,
            }).ToArray()),
            ["install"] = InstallCheck(services.PublicAddress()),
        };
    }

    /// <summary>
    /// UI-15: what the server knows about "can this be installed, can push work": the public address must be set and
    /// use https (browsers allow install and push only on https, or on localhost for a test). Whether the page the
    /// user has open is itself secure is known to the browser only and is added by the UI.
    /// </summary>
    internal static JsonObject InstallCheck(string? address)
    {
        var url = Uri.TryCreate((address ?? "").Trim(), UriKind.Absolute, out var parsed) && parsed.Scheme is "http" or "https" ? parsed : null;
        // The built-in default (http://127.0.0.1:8282) is nobody's choice, and no phone reaches a loopback address.
        var set = url is not null && !url.IsLoopback;
        var https = set && url?.Scheme == Uri.UriSchemeHttps;
        var message = !set || url is null ? "No public address is set (AUTOSOURCARR_PUBLIC_URL). Installing the app and push notifications need the https address you open AutoSourcarr at; set it under Settings, Application settings or in setup."
            : !https ? "The public address " + url.GetLeftPart(UriPartial.Authority) + " uses http. Phones only install an app and allow push notifications from an https address: put AutoSourcarr behind a reverse proxy with a certificate and set AUTOSOURCARR_PUBLIC_URL to the https address."
            : "The public address " + url.GetLeftPart(UriPartial.Authority) + " uses https: installing the app and push notifications can work when you open AutoSourcarr at that address.";
        return new JsonObject { ["public_address"] = set && url is not null ? url.GetLeftPart(UriPartial.Authority) : "", ["public_address_set"] = set && url is not null, ["https"] = https, ["ready"] = https, ["message"] = message };
    }

    /// <summary>
    /// The web manifest and the service worker, both at the top of the site so the worker's scope is the whole app
    /// without a Service-Worker-Allowed header. Neither is public: a signed-in browser fetches them (the manifest
    /// link says crossorigin="use-credentials"), so no bypass rule is needed on a sign-in proxy (decision Q9).
    /// </summary>
    internal static void MapInstall(IEndpointRouteBuilder endpoints, string staticRoot, Func<string?> iconSet, Func<bool> pushEnabled)
    {
        endpoints.MapMethods(AppIcons.ManifestPath, ["GET", "HEAD"], (Func<HttpContext, IResult>)(context => AppIcons.ManifestResult(context, staticRoot, iconSet())));
        endpoints.MapMethods(WorkerPath, ["GET", "HEAD"], (Func<HttpContext, IResult>)(context => Worker(context, staticRoot, pushEnabled())));
    }

    /// <summary>
    /// The service worker script. "no-cache": the browser asks again at every check, so a new version of the app
    /// brings its worker without anyone clearing a cache. The script itself keeps no copy of any page or API answer.
    /// </summary>
    internal static IResult Worker(HttpContext context, string staticRoot, bool enabled)
    {
        context.Response.Headers.CacheControl = "no-cache";
        context.Response.Headers.ContentSecurityPolicy = WorkerPolicy;
        var path = Path.Combine(staticRoot, WorkerFile);
        var script = enabled && File.Exists(path) ? File.ReadAllText(path) : RetiredWorker;
        return Results.Text(script, "text/javascript; charset=utf-8");
    }

    private static string Text(JsonObject? row, string name) => row?[name] is JsonValue value && value.TryGetValue<string>(out var text) ? text : "";
    private static string Stamp(DateTimeOffset value) => value.ToUniversalTime().ToString("O", CultureInfo.InvariantCulture);
}

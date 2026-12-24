using System.Globalization;
using System.Text.Json.Nodes;
using AutoSourcarr.Api.Http;
using AutoSourcarr.Core.Notifications;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;

namespace AutoSourcarr.Api.Endpoints;

/// <summary>What the notification routes need from the running app (null answers 503).</summary>
public sealed class NotificationsV1Services
{
    public required NotificationHub Hub { get; init; }
    /// <summary>The instance settings in force (NOTIFICATIONS_ENABLED, NOTIFICATION_GROUP_SECONDS, NOTIFICATION_QUIET_HOURS).</summary>
    public required Func<NotificationOptions> Options { get; init; }
}

/// <summary>
/// 0.6.1 (SET-11): Settings, Notifications under /api/v1/notifications. Admin and owner only (the default of the access
/// policy for /api/). The choices read and saved are always those of the caller: the same profile as the UI
/// preferences (the signed-in account, else the proxy identity). No answer carries a secret: channels are listed by
/// the connection's label and type, and history texts were scrubbed when they were recorded.
/// </summary>
internal static class NotificationsV1Endpoints
{
    internal static void Map(RouteGroupBuilder group, ApiV1Services api, ApiJsonContext json)
    {
        IResult Problem(int status, string detail) => Results.Json(new ProblemResponse(detail), json.ProblemResponse, statusCode: status);
        IResult Answer(JsonObject value) => Results.Json(value, json.JsonObject);
        IResult Unavailable() => Problem(503, "Notifications are not available in this host.");
        const string NoProfile = "Reader and script keys have no notification choices.";

        group.MapGet("/notifications", (Func<HttpContext, IResult>)(context =>
            {
                context.Response.Headers.CacheControl = "no-store";
                if (api.Notifications is not { } services) return Unavailable();
                if (UiPreferencesV1Endpoints.Resolve(context, api.Settings()) is not { } profile) return Problem(403, NoProfile);
                return Answer(Overview(services, profile.Key, profile.User));
            }))
            .WithName("getNotifications")
            .WithSummary("The Notifications tab: the event kinds (id, title, urgent), the channels you can choose (the enabled Discord, webhook and email connections, by label), your own choices per kind and your quiet hours, the instance settings, what waits in the queue and the last sent or failed messages. No secrets.")
            .Produces<JsonObject>(StatusCodes.Status200OK)
            .Produces<ProblemResponse>(StatusCodes.Status403Forbidden)
            .Produces<ProblemResponse>(StatusCodes.Status503ServiceUnavailable);

        group.MapPut("/notifications/preferences", (Func<HttpContext, Task<IResult>>)(async context =>
            {
                if (api.Notifications is not { } services) return Unavailable();
                if (UiPreferencesV1Endpoints.Resolve(context, api.Settings()) is not { } profile) return Problem(403, NoProfile);
                JsonObject body;
                try { body = await ApiJson.ReadObjectAsync(context.Request, 65536).ConfigureAwait(false); }
                catch (ApiProblem error) { return Problem(error.StatusCode, error.Message); }
                try { services.Hub.Preferences.Save(profile.Key, body); }
                catch (ArgumentException error) { return Problem(400, error.Message); }
                catch (Exception error) when (error is IOException or UnauthorizedAccessException) { return Problem(500, "Your choices could not be saved (" + error.GetType().Name + ")."); }
                return Answer(Overview(services, profile.Key, profile.User));
            }))
            .Accepts<JsonObject>("application/json")
            .WithName("saveNotificationPreferences")
            .WithSummary("Save your own choices: {kinds: {<event kind>: [<channel id>, ...]}, quiet_hours}. A kind you leave out follows the default (urgent kinds on every channel, the others off); an empty list turns a kind off. quiet_hours is \"\" (the instance default), \"off\" or two times such as \"22:00-07:00\" in the server's time zone.")
            .Produces<JsonObject>(StatusCodes.Status200OK)
            .Produces<ProblemResponse>(StatusCodes.Status400BadRequest)
            .Produces<ProblemResponse>(StatusCodes.Status403Forbidden)
            .Produces<ProblemResponse>(StatusCodes.Status503ServiceUnavailable);

        group.MapPost("/notifications/test", (Func<HttpContext, Task<IResult>>)(async context =>
            {
                if (api.Notifications is not { } services) return Unavailable();
                if (UiPreferencesV1Endpoints.Resolve(context, api.Settings()) is not { } profile) return Problem(403, NoProfile);
                JsonObject body;
                try { body = await ApiJson.ReadObjectAsync(context.Request, 4096).ConfigureAwait(false); }
                catch (ApiProblem error) { return Problem(error.StatusCode, error.Message); }
                string? channel = null;
                if (body["channel"] is not null && (body["channel"] is not JsonValue value || !value.TryGetValue(out channel) || string.IsNullOrEmpty(channel)))
                    return Problem(400, "channel must be the id of one of your channels, or left out for all of them.");
                if (!services.Options().Enabled) return Problem(409, "Notifications are switched off (NOTIFICATIONS_ENABLED).");
                if (channel is not null && services.Hub.TargetsFor(profile.Key).All(target => target.Choice != channel)) return Problem(404, "No such channel.");
                // 0.6.1 (audit p11b): the button sends at once, past the queue; it is not a way to flood a channel.
                if (!services.Hub.TryStartTest(profile.Key)) return Problem(429, "A test was sent a moment ago. Wait a few seconds and try again.");
                var results = await services.Hub.SendTestAsync(profile.Key, channel, context.RequestAborted).ConfigureAwait(false);
                return Answer(new JsonObject
                {
                    ["sent"] = results.Count(result => result.Result.Ok),
                    ["results"] = new JsonArray(results.Select(result => (JsonNode?)new JsonObject
                    {
                        ["channel"] = result.Target.Choice, ["label"] = result.Target.Label, ["type"] = result.Target.Type, ["ok"] = result.Result.Ok,
                        ["message"] = result.Result.Ok ? "Sent." : result.Result.Error,
                    }).ToArray()),
                    ["history"] = services.Hub.History(profile.Key),
                });
            }))
            .Accepts<JsonObject>("application/json")
            .WithName("sendTestNotification")
            .WithSummary("Send a test notification now: {channel?}. Without channel it goes to every enabled channel. It skips grouping, quiet hours and the queue, and the answer says per channel whether it was accepted. At most one test every few seconds per user (429).")
            .Produces<JsonObject>(StatusCodes.Status200OK)
            .Produces<ProblemResponse>(StatusCodes.Status400BadRequest)
            .Produces<ProblemResponse>(StatusCodes.Status403Forbidden)
            .Produces<ProblemResponse>(StatusCodes.Status404NotFound)
            .Produces<ProblemResponse>(StatusCodes.Status409Conflict)
            .Produces<ProblemResponse>(StatusCodes.Status429TooManyRequests)
            .Produces<ProblemResponse>(StatusCodes.Status503ServiceUnavailable);

        group.MapGet("/notifications/history", (Func<HttpContext, IResult>)(context =>
            {
                context.Response.Headers.CacheControl = "no-store";
                if (api.Notifications is not { } services) return Unavailable();
                // A caller without a profile (a script key) sees the instance-wide channels only.
                return Answer(new JsonObject { ["items"] = services.Hub.History(UiPreferencesV1Endpoints.Resolve(context, api.Settings())?.Key), ["status"] = services.Hub.Status() });
            }))
            .WithName("getNotificationHistory")
            .WithSummary("The last notification sends, newest first: at, status (sent, retry, failed), kind, title, channel label and type, attempts and a scrubbed error; plus the queue counts. Sends to push devices are listed for the caller's own devices only.")
            .Produces<JsonObject>(StatusCodes.Status200OK)
            .Produces<ProblemResponse>(StatusCodes.Status503ServiceUnavailable);
    }

    internal static JsonObject Overview(NotificationsV1Services services, string user, string userName)
    {
        var hub = services.Hub; var options = services.Options();
        var targets = hub.TargetsFor(user);
        var choices = hub.Preferences.Of(user);
        // One row per choice: a later push channel offers one choice for all of a user's devices.
        var channels = targets.GroupBy(target => target.Choice, StringComparer.Ordinal).Select(found => found.First()).ToArray();
        var effective = new JsonObject();
        foreach (var kind in NotificationKinds.All)
            effective[kind.Id] = new JsonArray(channels.Where(channel => choices.Wants(kind, channel.Choice)).Select(channel => (JsonNode?)JsonValue.Create(channel.Choice)).ToArray());
        var quiet = choices.QuietHours(options.Quiet);
        return new JsonObject
        {
            ["enabled"] = options.Enabled, ["group_seconds"] = (int)options.GroupWindow.TotalSeconds, ["default_quiet_hours"] = options.Quiet?.ToString() ?? "",
            ["time_zone"] = hub.Zone.Id, ["server_time"] = TimeZoneInfo.ConvertTime(DateTimeOffset.UtcNow, hub.Zone).ToString("HH:mm", CultureInfo.InvariantCulture),
            ["user"] = userName,
            ["kinds"] = new JsonArray(NotificationKinds.All.Select(kind => (JsonNode?)new JsonObject
            {
                ["id"] = kind.Id, ["title"] = kind.Title, ["urgent"] = kind.Urgent, ["description"] = kind.Description,
            }).ToArray()),
            ["channels"] = new JsonArray(channels.Select(channel => (JsonNode?)new JsonObject { ["id"] = channel.Choice, ["label"] = channel.Label, ["type"] = channel.Type }).ToArray()),
            ["preferences"] = NotificationPreferences.Json(choices),
            ["effective"] = effective,
            ["quiet_hours_in_force"] = quiet?.ToString() ?? "",
            ["status"] = hub.Status(),
            ["history"] = hub.History(user),
        };
    }
}

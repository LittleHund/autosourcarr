using System.Globalization;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json.Nodes;

namespace AutoSourcarr.Core.Notifications.Push;

/// <summary>
/// 0.6.1 (SET-11, web push): push messages to each user's own browsers and installed apps (UI-15). A target is one
/// device and belongs to one user, so only that user's choices count for it; all of a user's devices share the one
/// choice <see cref="Choice"/>. Grouping, quiet hours, the queue and retries are the hub's.
/// Outbound rules: the address is the browser vendor's push service (https only, checked when the device is saved);
/// no redirect is followed and no cookie or app credential is sent, only the VAPID signature; 404 and 410 remove the
/// device; 429 waits as long as the service says. The body is encrypted for the device (RFC 8291), so the push
/// service cannot read it.
/// 0.6.1 (audit p11b): the address must be at a browser's push service (<see cref="PushServices.Hosts"/>), checked
/// when saved and again before every send, and the send's own handler only connects to a public address. A device
/// only counts while its user is a current admin or owner and has not signed out since enabling it
/// (<see cref="NotificationAccess"/>); a target names its user, so a message queued for one user never reaches a
/// device that meanwhile belongs to another.
/// </summary>
public sealed class WebPushChannel(PushSubscriptions subscriptions, VapidKeys keys, Func<bool> enabled, Func<string?> publicAddress,
    Func<HttpMessageHandler>? handlers = null, Func<DateTimeOffset>? clock = null, NotificationAccess? access = null, Action<string>? log = null) : INotificationChannel
{
    public const string ChannelType = "push", Choice = "push", TargetPrefix = "push:";
    /// <summary>What a message says when the user hides details (the default): the lock screen shows the kind of event and nothing else.</summary>
    public const string HiddenBody = "Open AutoSourcarr for details.";
    public const int MaxBodyLength = 300;
    private readonly Func<HttpMessageHandler> _handlers = handlers ?? (() => PushServices.Handler());
    private readonly Func<DateTimeOffset> _clock = clock ?? (() => DateTimeOffset.UtcNow);

    public string Type => ChannelType;
    public string Label => "Push";
    public PushSubscriptions Subscriptions => subscriptions;
    public VapidKeys Keys => keys;
    public bool Enabled => enabled();
    /// <summary>Null in tests without the rule: then every stored device counts.</summary>
    public NotificationAccess? Access => access;

    /// <summary>The id of a device's target: it carries a tag of the owner, so what was queued for a previous owner of the same browser is dropped, not delivered to the new one.</summary>
    public static string TargetId(string user, string deviceId) => TargetPrefix + PushSubscriptions.UserTag(user) + ":" + deviceId;

    public IReadOnlyList<NotificationTarget> Targets()
    {
        if (!enabled()) return [];
        Sweep();
        return subscriptions.All().Where(found => access is null || NotificationAccess.HoldsDevices(found.User) && access.MayReceive(found.User))
            .Select(found => new NotificationTarget(TargetId(found.User, found.Device.Id), Choice, ChannelType, "Push (" + found.Device.Name + ")", found.User)).ToArray();
    }

    /// <summary>
    /// Removes what may not stay: saved devices with an address outside the push services, all devices of an account
    /// that is gone, disabled or no longer an admin, and devices enabled under a sign-in that has ended. A profile
    /// without an account that was not seen for a long time is only left out (it counts again when it returns as an
    /// admin); its devices go when it is seen without admin reach. Runs with every listing of the targets.
    /// </summary>
    public void Sweep()
    {
        try
        {
            foreach (var (_, name, reason) in subscriptions.TakeRefused())
                Log("A saved push device (" + name + ") was removed and is not sent to: " + reason);
            if (access is not { Ready: true }) return;
            foreach (var user in subscriptions.Users().Where(user => NotificationAccess.IsAccount(user) && !access.MayReceive(user)))
                if (subscriptions.RemoveUser(user) is > 0 and var count)
                    Log(count.ToString(CultureInfo.InvariantCulture) + (count == 1 ? " push device was" : " push devices were") + " removed: the account was removed, disabled or is no longer an admin.");
            // 0.6.1 (audit p11c): a device saved under the admin token's or a key's profile (possible before this rule) goes.
            foreach (var user in subscriptions.Users().Where(user => !NotificationAccess.HoldsDevices(user)))
                if (subscriptions.RemoveDevices(user) is > 0 and var count)
                    Log(count.ToString(CultureInfo.InvariantCulture) + (count == 1 ? " push device was" : " push devices were") + " removed: enabled with the admin token or an API key, not by a signed-in user. Sign in and enable notifications on the device again.");
            foreach (var (_, device) in subscriptions.RemoveStale(access.Session))
                Log("A push device (" + device.Name + ") was removed: its account signed out or changed its sign-in since the device was enabled. Enable notifications on the device again to keep them.");
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException) { Log("The push devices could not be saved (" + error.GetType().Name + ")."); }
    }

    /// <summary>A profile without an account was seen without admin reach: its devices go.</summary>
    public void Revoke(string user)
    {
        try
        {
            if (subscriptions.RemoveUser(user) is > 0 and var count)
                Log(count.ToString(CultureInfo.InvariantCulture) + (count == 1 ? " push device was" : " push devices were") + " removed: their user no longer has admin rights at the sign-in portal.");
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException) { Log("The push devices could not be saved (" + error.GetType().Name + ")."); }
    }

    private void Log(string line) { try { log?.Invoke(line); } catch (Exception error) when (error is not OutOfMemoryException) { } }

    /// <summary>
    /// What the service worker shows: a title, a short body, the page to open and a tag (equal tags replace each
    /// other on the device). Built from the same scrubbed text as every other channel. With hidden details the body
    /// is the fixed sentence and the title only names the kind of event.
    /// </summary>
    public static JsonObject Payload(NotificationMessage message, bool hideDetails)
    {
        var body = message.Test || !hideDetails ? message.Text.ReplaceLineEndings(" ") : HiddenBody;
        if (body.Length > MaxBodyLength) body = body[..(char.IsHighSurrogate(body[MaxBodyLength - 2]) ? MaxBodyLength - 2 : MaxBodyLength - 1)] + "…";
        var title = message.Title.Length > 120 ? message.Title[..119] + "…" : message.Title;
        return new JsonObject
        {
            ["title"] = title, ["body"] = body, ["url"] = Route(message.Kind), ["tag"] = message.Test ? "test" : message.Kind, ["urgent"] = message.Urgent,
        };
    }

    /// <summary>The page a tap opens, by kind (the app's own routes; anything else opens the Notifications tab with the last messages).</summary>
    public static string Route(string kind) => kind switch
    {
        NotificationKinds.TaskFailed or NotificationKinds.BackupFailed => "/#/activity",
        NotificationKinds.RepairProposal => "/#/activity/repairs",
        NotificationKinds.SourceAttention => "/#/sources/health",
        NotificationKinds.ExtensionIncompatible => "/#/sources/manage",
        NotificationKinds.RequestNew or NotificationKinds.RequestDone => "/#/requests", // 0.6.2: Activity → Requests
        NotificationKinds.GuestReport => "/#/reports", // 0.6.2: Activity → Reports
        NotificationKinds.UpdateAvailable or NotificationKinds.UpdateFinished or NotificationKinds.UpdateFailed
            or NotificationKinds.RestoreFinished or NotificationKinds.RestoreFailed => "/#/system",
        _ => "/#/settings/notifications",
    };

    public async Task<ChannelResult> SendAsync(NotificationTarget target, NotificationMessage message, CancellationToken cancellationToken)
    {
        if (!enabled()) return ChannelResult.Fail("Push is switched off (PUSH_ENABLED).", permanent: true);
        var id = target.Id[(target.Id.LastIndexOf(':') + 1)..];
        var owned = subscriptions.All().FirstOrDefault(found => found.Device.Id == id);
        if (owned.Device is not { } device) return ChannelResult.Fail("This device was removed.", permanent: true);
        // 0.6.1 (audit p11b): the message was made for the target's user. A device that now belongs to someone else gets nothing of it.
        if (target.User != owned.User || target.Id != TargetId(owned.User, id)) return ChannelResult.Fail("This device now belongs to another user.", permanent: true);
        // Checked again at send time, not only when the targets were listed: nothing is removed here, nothing is sent.
        if (access is not null && !(NotificationAccess.HoldsDevices(owned.User) && access.MayReceive(owned.User))) return ChannelResult.Fail("This device's user may no longer receive notifications.", permanent: true);
        if (access is { Ready: true } && device.Session != access.Session(owned.User))
        {
            Sweep();
            return ChannelResult.Fail("This device was removed: its account signed out since it was enabled.", permanent: true);
        }
        // Checked again at send time: the entry may have been changed since it was read.
        if (PushSubscriptions.Problem(device.Endpoint, device.P256dh, device.Auth) is { } problem)
        {
            subscriptions.Expired(device.Id);
            Log("A push device (" + device.Name + ") was removed and is not sent to: " + problem);
            return ChannelResult.Fail(problem + " The device was removed.", permanent: true);
        }
        var endpoint = new Uri(device.Endpoint);
        var now = _clock();
        var body = WebPushCrypto.Encrypt(Encoding.UTF8.GetBytes(Payload(message, subscriptions.HideDetails(owned.User)).ToJsonString()),
            WebPushCrypto.Decode(device.P256dh)!, WebPushCrypto.Decode(device.Auth)!);
        using var request = new HttpRequestMessage(HttpMethod.Post, endpoint) { Content = new ByteArrayContent(body) };
        request.Content.Headers.ContentType = new MediaTypeHeaderValue("application/octet-stream");
        request.Content.Headers.ContentEncoding.Add("aes128gcm");
        // How long the push service keeps the message for a device that is offline: a day, three for an urgent one.
        request.Headers.TryAddWithoutValidation("TTL", (message.Urgent ? 259200 : 86400).ToString(CultureInfo.InvariantCulture));
        request.Headers.TryAddWithoutValidation("Urgency", message.Urgent ? "high" : "normal");
        request.Headers.TryAddWithoutValidation("Authorization", keys.Authorization(endpoint, publicAddress(), now));
        using var handler = _handlers();
        var (status, _, retry, failure) = await NotificationHttp.SendAsync(handler, request, cancellationToken).ConfigureAwait(false);
        var result = Result(device, status, retry, failure);
        if (status is 404 or 410) subscriptions.Expired(device.Id);
        else subscriptions.Result(device.Id, now, result.Ok ? "" : result.Error);
        return result;
    }

    private static ChannelResult Result(PushDevice device, int status, TimeSpan? retryAfter, string? failure)
    {
        var label = "The push service for " + device.Name;
        return status switch
        {
            404 or 410 => ChannelResult.Fail(label + " says this device no longer accepts notifications (HTTP " + status.ToString(CultureInfo.InvariantCulture)
                + "). It was removed; enable notifications on the device again if you still want them.", permanent: true),
            // The signature was refused: the keys changed or the clock is far off. The device stays; enabling it again renews the subscription.
            401 or 403 => ChannelResult.Fail(label + " refused this server's signature (HTTP " + status.ToString(CultureInfo.InvariantCulture)
                + "). Check the server's clock, then switch notifications off and on again on the device.", permanent: true),
            413 => ChannelResult.Fail(label + " found the message too large (HTTP 413).", permanent: true),
            _ => NotificationHttp.Result(label, status, retryAfter, failure),
        };
    }
}

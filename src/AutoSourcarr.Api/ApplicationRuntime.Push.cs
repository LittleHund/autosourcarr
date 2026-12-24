using System.Text.Json.Nodes;
using AutoSourcarr.Api.Endpoints;
using AutoSourcarr.Core.Notifications;
using AutoSourcarr.Core.Notifications.Push;
using AutoSourcarr.Core.Settings;

namespace AutoSourcarr.Api;

/// <summary>
/// 0.6.1 (UI-15, SET-11 part 2): the installed app and web push. The push channel is one more channel of the
/// notification hub (built with it, so it also works in safe mode); its devices live in the data folder and its key
/// pair next to config.json, encrypted with config.key.
/// </summary>
internal sealed partial class ApplicationRuntime
{
    private WebPushChannel? _push;
    private (long At, bool Enabled, string Address)? _pushOptions;

    /// <summary>Called where the hub's channel list is built.</summary>
    private IReadOnlyList<INotificationChannel> PushChannels(string configurationRoot, string directory, NotificationPreferences preferences)
    {
        var subscriptions = new PushSubscriptions(directory);
        // 0.6.1 (audit p11b): who may still receive, for every channel (the hub uses the same rule for saved choices).
        var access = _notificationAccess = new NotificationAccess(directory, NotificationAccountsNow, [.. preferences.SavedUsers(), .. subscriptions.Users()]);
        access.Revoked += user => { _push?.Revoke(user); _notifications?.InvalidateTargets(); };
        subscriptions.Changed += () => _notifications?.InvalidateTargets();
        var keys = new VapidKeys(configurationRoot, replaced: () =>
        {
            _logs?.Record("Notifications", "The push keys could not be read with this config.key, so new ones were made. Every device must enable notifications again (Settings, Notifications, This device).");
            try { subscriptions.Clear(); }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException) { }
        });
        _push = new WebPushChannel(subscriptions, keys, () => PushOptions().Enabled, () => PushOptions().Address, access: access,
            log: line => _logs?.Record("Notifications", line));
        return [_push];
    }

    private PushV1Services? PushServices() => _push is { } channel && _notifications is { } hub
        ? new PushV1Services { Channel = channel, Hub = hub, PublicAddress = () => PushOptions().Address, UserName = NotificationUserName } : null;

    /// <summary>The name shown for a profile in the owner's list of all push devices.</summary>
    private string NotificationUserName(string user) => NotificationAccess.IsAccount(user)
        ? _access?.Accounts.Accounts().FirstOrDefault(account => "account:" + account.Id == user)?.Name ?? "Removed account"
        : user == NotificationHub.DefaultUser ? "Local user" : user[(user.IndexOf(':') + 1)..];

    /// <summary>PUSH_ENABLED and the public address as saved (a change applies without a restart), read at most every five seconds.</summary>
    private (bool Enabled, string Address) PushOptions()
    {
        if (_pushOptions is { } cached && Environment.TickCount64 - cached.At < 5000) return (cached.Enabled, cached.Address);
        var enabled = Settings.PushEnabled; var address = Settings.AutosourcarrPublicUrl;
        try
        {
            if (_apiV1 is { } api)
            {
                var values = api.Editor.Effective();
                if (values.GetValueOrDefault("PUSH_ENABLED") is { Length: > 0 } flag && bool.TryParse(flag, out var on)) enabled = on;
                address = values.GetValueOrDefault("AUTOSOURCARR_PUBLIC_URL") ?? address;
            }
        }
        catch (Exception error) when (error is ConfigurationException or IOException or UnauthorizedAccessException) { }
        _pushOptions = (Environment.TickCount64, enabled, address);
        return (enabled, address);
    }

    /// <summary>The Status page's line "can the app be installed, can push work" (the server's half: the public address).</summary>
    private JsonObject InstallService()
    {
        var (enabled, address) = PushOptions();
        var check = PushV1Endpoints.InstallCheck(address);
        var ready = check["ready"]!.GetValue<bool>();
        return Service("Install as an app and push", ready ? "ready" : "needs HTTPS", check["message"]!.GetValue<string>()
            + (enabled ? "" : " Push notifications are switched off (PUSH_ENABLED)."));
    }

    private void MapInstallRoutes(Microsoft.AspNetCore.Routing.IEndpointRouteBuilder endpoints, Func<string?> iconSet) =>
        PushV1Endpoints.MapInstall(endpoints, _static!.Root, iconSet, () => PushOptions().Enabled);
}

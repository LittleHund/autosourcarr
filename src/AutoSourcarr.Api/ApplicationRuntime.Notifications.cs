using System.Text.Json.Nodes;
using AutoSourcarr.Api.Endpoints;
using AutoSourcarr.Core.Accounts;
using AutoSourcarr.Core.Connections;
using AutoSourcarr.Core.Connections.Types;
using AutoSourcarr.Core.Notifications;
using AutoSourcarr.Core.Persistence;
using AutoSourcarr.Core.Settings;

namespace AutoSourcarr.Api;

/// <summary>
/// 0.6.1 (SET-11): notifications. The hub and its event reader are built before the safe-mode branch of the start, so a
/// failed update or restore (the urgent kinds) is told in safe mode too; there the channels are read from config.json by
/// a small connection store of their own, because the normal one is only built with the source engine.
/// </summary>
internal sealed partial class ApplicationRuntime
{
    private readonly DateTimeOffset _notificationsSince = DateTimeOffset.UtcNow;
    private NotificationHub? _notifications;
    private NotificationAccess? _notificationAccess;
    private NotificationEventPump? _notificationPump;
    private ConnectionStore? _safeModeConnections;
    private (long At, NotificationOptions Options)? _notificationOptions;
    /// <summary>Set where the domain repair is built: the last repair report of a package (for "a repair proposal is waiting").</summary>
    private Func<string, JsonObject?>? _repairReport;
    /// <summary>For the tests of the profile table (audit p11d): the hub and the push channel of the running app.</summary>
    internal NotificationHub? NotificationHubForTests => _notifications;
    internal Core.Notifications.Push.WebPushChannel? PushChannelForTests => _push;

    /// <summary>Called once at the start, after the data folder and the log exist and before the safe-mode decision is acted on.</summary>
    private void OpenNotifications(StartupConfigurationSnapshot startup)
    {
        if (_dataDirectory is null || _notifications is not null) return;
        var safeMode = _upgrade?.SafeMode == true;
        IReadOnlyList<ConnectionConfig> Enabled(string type)
        {
            if (_connections is { } store) return store.Enabled(type);
            if (!safeMode) throw new InvalidOperationException("Connections are not ready yet.");
            _safeModeConnections ??= new ConnectionStore(startup.ConfigurationRoot, new ConnectionTypes([.. SolverConnectionType.All, .. IntegrationConnectionTypes.All]),
                registerSecrets: values => Privacy.Register(values), warn: message => _logs?.Record("Connections", message));
            return _safeModeConnections.Enabled(type);
        }
        var directory = Path.Combine(_dataDirectory, "notifications");
        // Notifications are an extra: nothing here may stop the start.
        try { Build(); }
        catch (Exception error) when (error is not OutOfMemoryException) { _notifications = null; _logs?.Record("Notifications", "Notifications are off for this run: " + Privacy.Text(error.Message)); }
        void Build()
        {
        var preferences = new NotificationPreferences(directory);
        var push = PushChannels(startup.ConfigurationRoot, directory, preferences);
        _notifications = new NotificationHub(directory, [.. ConnectionNotificationChannel.All(Enabled, registerSecrets: values => Privacy.Register(values)), .. push], preferences, Privacy,
            NotificationSettings, NotificationAdmins, log: line => _logs?.Record("Notifications", line)) { MayReceive = _notificationAccess is { } access ? access.MayReceive : null, AccessReady = _notificationAccess is { } known ? () => known.Ready : null };
        _notificationPump = new NotificationEventPump(Events, line => _logs?.Record("Notifications", line))
            .On("tasks", NotificationSources.Tasks(_notifications, Tasks, _notificationsSince))
            .On("errors", NotificationSources.Errors(_notifications, Errors))
            .On("backups", NotificationSources.Backups(_notifications, Version))
            .On("source-health", NotificationSources.Sources(_notifications, SourceResults, SourceName))
            .On("repairs", NotificationSources.Repairs(_notifications, package => _repairReport?.Invoke(package)));
        // The reader subscribes now, so what the start itself raises (a restore, an update, a rollback) is seen. The
        // sender waits for the connections: at once in safe mode, else when the HTTP side is set up.
        _notificationPump.Start();
        if (safeMode) _notifications.Start();
        }
    }

    /// <summary>The routes' view of the hub; also starts the sender and joins the hooks that only exist after the full start.</summary>
    private NotificationsV1Services? NotificationServices()
    {
        if (_notifications is not { } hub) return null;
        if (_connections is { } connections) connections.Changed += _ => hub.InvalidateTargets();
        if (_updates is { } updates)
        {
            var before = updates.NewVersion;
            updates.NewVersion = latest =>
            {
                before?.Invoke(latest);
                hub.Raise(NotificationKinds.UpdateAvailable, "AutoSourcarr " + latest + " is available (this is " + Version + "). What's new at the top of the app shows the changes.");
            };
        }
        hub.Start();
        return new NotificationsV1Services { Hub = hub, Options = NotificationSettings };
    }

    /// <summary>The settings as saved (a change applies without a restart), read at most every five seconds.</summary>
    private NotificationOptions NotificationSettings()
    {
        if (_notificationOptions is { } cached && Environment.TickCount64 - cached.At < 5000) return cached.Options;
        var enabled = Settings.NotificationsEnabled; var seconds = Settings.NotificationGroupSeconds; var quiet = Settings.NotificationQuietHours;
        try
        {
            if (_apiV1 is { } api)
            {
                var values = api.Editor.Effective();
                if (values.GetValueOrDefault("NOTIFICATIONS_ENABLED") is { Length: > 0 } flag && bool.TryParse(flag, out var on)) enabled = on;
                if (int.TryParse(values.GetValueOrDefault("NOTIFICATION_GROUP_SECONDS"), System.Globalization.NumberStyles.Integer, System.Globalization.CultureInfo.InvariantCulture, out var given)) seconds = given;
                quiet = values.GetValueOrDefault("NOTIFICATION_QUIET_HOURS") ?? quiet;
            }
        }
        catch (Exception error) when (error is ConfigurationException or IOException or UnauthorizedAccessException) { }
        var options = new NotificationOptions(enabled, TimeSpan.FromSeconds(Math.Clamp(seconds, 10, 86400)), QuietHours.Parse(quiet));
        _notificationOptions = (Environment.TickCount64, options);
        return options;
    }

    /// <summary>The admin and owner accounts, by the profile key the UI preferences use.</summary>
    private IReadOnlyList<string> NotificationAdmins() =>
        _access?.Accounts.Accounts().Where(account => Roles.IsAdmin(account.Role) && !account.Disabled).Select(account => "account:" + account.Id).ToArray() ?? [];

    /// <summary>
    /// 0.6.1 (audit p11b): the accounts for <see cref="NotificationAccess"/>: every enabled admin and owner account by
    /// profile key with its session epoch, and the profile of an owner who signs in through the sign-in portal (their
    /// choices are saved under the portal name). Null until the accounts are open: then nobody receives and nothing is removed.
    /// </summary>
    private NotificationAccounts? NotificationAccountsNow()
    {
        if (_access is not { } access) return null;
        var accounts = access.Accounts.Accounts();
        return new(accounts.Where(account => Roles.IsAdmin(account.Role) && !account.Disabled).ToDictionary(account => "account:" + account.Id, account => account.SessionEpoch, StringComparer.Ordinal),
            accounts.FirstOrDefault(account => account is { Role: Role.Owner, Source: "external", Disabled: false }) is { } owner ? NotificationAccess.Portal(owner.Name) : null,
            // 0.6.1 (audit p11c): the admin keys that exist now; a revoked key's saved choices stop counting at once.
            access.Accounts.Keys().Where(key => key is { Kind: "admin", Revoked: false }).Select(key => NotificationAccess.KeyPrefix + key.Id).ToHashSet(StringComparer.Ordinal));
    }

    /// <summary>
    /// 0.6.1 (audit p11b): notes, after each request, whether a profile without an account had admin reach: a user of
    /// the sign-in portal (name and role come from the trusted proxy's headers), or the profile of the admin token or
    /// an admin key. Runs around the access check, so a request that was refused is seen too: the first one
    /// that arrives under a name without admin reach ends that name's notifications. Never fails a request.
    /// 0.6.1 (audit p11d): which profile and what is noted is RequestProfile.Of (the one table): only external sign-in
    /// names an "authelia:" profile. The revocation stamp is taken here, before the request is authenticated; a request
    /// that was authenticated before its profile's rights ended neither saves a device nor refreshes the profile.
    /// </summary>
    private async Task NotificationSeenAsync(Microsoft.AspNetCore.Http.HttpContext context, Microsoft.AspNetCore.Http.RequestDelegate next)
    {
        var access = _notificationAccess;
        long stamp = 0;
        try { if (access is not null) context.Items[Security.RequestProfile.StampItem] = stamp = access.Stamp(); }
        catch (Exception error) when (error is not OutOfMemoryException) { }
        try { await next(context).ConfigureAwait(false); }
        finally
        {
            try
            {
                if (access is not null && Security.RequestProfile.Of(context, Settings) is { SeenAdmin: { } admin } profile) access.Seen(profile.Key, admin, stamp);
            }
            catch (Exception error) when (error is not OutOfMemoryException) { }
        }
    }

    private string? SourceName(string sourceId)
    {
        try
        {
            return _database?.Read(DatabaseFile.Catalog, session =>
                session.Query("SELECT name FROM source_config WHERE source_id=$id", ("$id", sourceId)).FirstOrDefault()?.Text("name"));
        }
        catch (Exception error) when (error is not OutOfMemoryException) { return null; }
    }

    private async Task CloseNotificationsAsync()
    {
        if (_notificationPump is { } pump) await pump.DisposeAsync().ConfigureAwait(false);
        if (_notifications is { } hub) await hub.DisposeAsync().ConfigureAwait(false);
    }
}

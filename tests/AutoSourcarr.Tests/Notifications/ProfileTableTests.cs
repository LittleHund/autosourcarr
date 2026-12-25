using System.Net;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json.Nodes;
using AutoSourcarr.Api;
using AutoSourcarr.Api.Security;
using AutoSourcarr.Core.Accounts;
using AutoSourcarr.Core.Notifications;
using AutoSourcarr.Core.Notifications.Push;
using AutoSourcarr.Core.Settings;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;

namespace AutoSourcarr.Tests.Notifications;

/// <summary>
/// 0.6.1 (audit p11d): the one table "which profile does this request act as" (RequestProfile.Of), one row per caller,
/// through the real routes of the full app: UI preferences (/api/v1 and the old /api/admin path), notification
/// choices, the test button, push list/subscribe/remove and the "seen as admin" note. And the revocation generation
/// of a sign-in portal user, with the order of the two requests held by the test.
/// </summary>
public static class ProfileTableTests
{
    private const string AdminToken = "p11d-admin-token-91c7e2a4b6", ReaderToken = "p11d-reader-token-3f8d1b", Proxy = "10.9.9.9", Lan = "192.168.1.50";

    public static void Register(TestSuite suite)
    {
        suite.Add("profile table external: through the trusted proxy the owner keeps today's authelia profile, portal admins and guests get theirs, the admin token stays local:default and a key key:<id> whatever the proxy names; only external sign-in is seen as an authelia admin",
            () => External().GetAwaiter().GetResult());
        suite.Add("profile table accounts: a forms session and Basic sign-in act as account:<id> with or without the proxy; guests have UI preferences only; script and reader keys, the reader token and anonymous have no profile",
            () => Accounts().GetAwaiter().GetResult());
        suite.Add("profile table revocation: a subscribe request of a portal user authenticated before the demotion is refused with 409 and does not refresh the profile; one after it is stored; the generation is per profile and starts again with the process",
            () => Revocation().GetAwaiter().GetResult());
        suite.Add("profile table generation: a stamp older than the profile's latest request without admin reach neither stands nor refreshes; other profiles are untouched; the cap refuses what was on its way", () =>
        {
            using var temp = new Sandbox();
            var now = new DateTimeOffset(2026, 12, 25, 12, 0, 0, TimeSpan.Zero);
            var access = new NotificationAccess(Path.Combine(temp.Path, "n"), () => new NotificationAccounts(new Dictionary<string, long> { ["account:ada"] = 7 }, null), clock: () => now);
            var revoked = new List<string>(); access.Revoked += revoked.Add;
            Check.Equal("authelia:strasse", NotificationAccess.Portal("Straße"));
            var before = access.Stamp();
            access.Seen("authelia:eve", true, before); access.Seen("authelia:fay", true, before);
            Check.True(access.MayReceive("authelia:eve") && access.SignInStands("authelia:eve", 0, before));
            access.Seen("authelia:eve", false, access.Stamp());
            Check.True(!access.MayReceive("authelia:eve") && revoked.SequenceEqual(["authelia:eve"]));
            Check.True(!access.Current("authelia:eve", before) && !access.SignInStands("authelia:eve", 0, before), "authenticated before the demotion");
            Check.True(access.Current("authelia:fay", before) && access.SignInStands("authelia:fay", 0, before), "another profile is not touched");
            access.Seen("authelia:eve", true, before);
            Check.True(!access.MayReceive("authelia:eve"), "a stale request does not bring the rights back");
            // Not known any more, and a second request without admin reach: the generation still moves, no second event.
            var between = access.Stamp();
            access.Seen("authelia:eve", false, between);
            Check.True(!access.Current("authelia:eve", between) && revoked.Count == 1);
            var after = access.Stamp();
            Check.True(access.SignInStands("authelia:eve", 0, after), "promoted again: a request authenticated after the last one without admin reach stands");
            // A device may have been saved by that request: the next request without admin reach raises the event again.
            access.Seen("authelia:eve", false, access.Stamp());
            Check.Equal(2, revoked.Count);
            access.Seen("authelia:eve", true, access.Stamp());
            Check.True(access.MayReceive("authelia:eve"));
            // An account is ordered by its session epoch, not by the stamp.
            Check.True(access.SignInStands("account:ada", 7, long.MinValue) && !access.SignInStands("account:ada", 6, access.Stamp()));
            Check.True(!access.SignInStands("authelia:new", 0, long.MinValue), "no stamp (a host without the step): refused");
            // The cap: the table of generations is dropped, and everything that was on its way is refused once.
            var old = access.Stamp();
            for (var index = 0; index <= NotificationAccess.MaxRevoked; index++) access.Seen("authelia:guest" + index, false);
            Check.True(!access.Current("authelia:fay", old) && access.Current("authelia:fay", access.Stamp()));
            // A new process: the generation starts at 0 (no request outlives the process); what was revoked is in the file.
            var reopened = new NotificationAccess(Path.Combine(temp.Path, "n"), () => new NotificationAccounts(new Dictionary<string, long>(), null), clock: () => now);
            Check.True(reopened.Stamp() == 0 && reopened.MayReceive("authelia:eve") && reopened.MayReceive("authelia:fay") && !reopened.MayReceive("authelia:guest1"));
        });
    }

    private static JsonObject Subscription(string name)
    {
        using var key = ECDiffieHellman.Create(ECCurve.NamedCurves.nistP256);
        return new()
        {
            ["endpoint"] = "https://fcm.googleapis.com/fcm/send/" + name,
            ["keys"] = new JsonObject { ["p256dh"] = WebPushCrypto.Encode(WebPushCrypto.PublicKey(key.ExportParameters(false))), ["auth"] = WebPushCrypto.Encode(RandomNumberGenerator.GetBytes(16)) },
        };
    }

    /// <summary>A request body that is not given to the app until the test says so: the request is authenticated and waits in its route.</summary>
    private sealed class HeldStream(Stream inner, TaskCompletionSource reached, Task release) : Stream
    {
        public override bool CanRead => true; public override bool CanSeek => false; public override bool CanWrite => false;
        public override long Length => throw new NotSupportedException();
        public override long Position { get => throw new NotSupportedException(); set => throw new NotSupportedException(); }
        public override void Flush() { }
        public override int Read(byte[] buffer, int offset, int count) => ReadAsync(buffer.AsMemory(offset, count)).AsTask().GetAwaiter().GetResult();
        public override Task<int> ReadAsync(byte[] buffer, int offset, int count, CancellationToken cancellationToken) => ReadAsync(buffer.AsMemory(offset, count), cancellationToken).AsTask();
        public override async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
        {
            reached.TrySetResult();
            await release.WaitAsync(cancellationToken).ConfigureAwait(false);
            return await inner.ReadAsync(buffer, cancellationToken).ConfigureAwait(false);
        }
        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();
        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
    }

    private sealed class Rig : IAsyncDisposable
    {
        public required Sandbox Temp { get; init; }
        public required ApplicationRuntime Runtime { get; init; }
        public required IHost Host { get; init; }
        /// <summary>Set before a request with X-Test-Hold: reached when the route asks for the body, which it gets after Release.</summary>
        public TaskCompletionSource Reached = new(TaskCreationOptions.RunContinuationsAsynchronously), Release = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public List<string> Candidates { get; } = ["local:default", "authelia:victim", "authelia-email:victim@example.org"];
        public AccountStore Accounts => Runtime.Access!.Accounts;
        public NotificationHub Hub => Runtime.NotificationHubForTests!;
        public WebPushChannel Push => Runtime.PushChannelForTests!;
        public NotificationAccess Access => Push.Access!;
        private int _row;
        private readonly HashSet<string> _pressed = new(StringComparer.Ordinal);

        public static async Task<Rig> Start(Func<AutoSourcarrSettings, AutoSourcarrSettings> change)
        {
            var temp = new Sandbox();
            var settings = change(new AutoSourcarrSettings
            {
                DataDir = Path.Combine(temp.Path, "data"), SettingsConfigDir = Path.Combine(temp.Path, "config"), SourceEngineMode = "external",
                SourceSuwayomiUrl = "http://127.0.0.1:1", AdminToken = AdminToken, AutosourcarrReaderApiToken = ReaderToken, AuthTrustedProxies = Proxy,
                AuthAdminGroups = "admins", AuthGuestGroups = "family", LibraryDir = Path.Combine(temp.Path, "library"),
            });
            var runtime = await ApplicationRuntime.CreateExternalForTestsAsync(settings, settings.SettingsConfigDir);
            var assets = Path.Combine(temp.Path, "assets"); Directory.CreateDirectory(assets);
            File.WriteAllText(Path.Combine(assets, "index.html"), "app-page"); File.WriteAllText(Path.Combine(assets, "login.html"), "login-page");
            Rig? rig = null;
            var host = new HostBuilder().ConfigureWebHost(web => web.UseTestServer().ConfigureServices(services => services.AddRouting()).Configure(app =>
            {
                // The test server has no network peer: X-Test-Peer stands in for the connection's remote address.
                app.Use(next => context =>
                {
                    if (IPAddress.TryParse(context.Request.Headers["X-Test-Peer"].ToString(), out var peer)) context.Connection.RemoteIpAddress = peer;
                    if (context.Request.Headers.ContainsKey("X-Test-Hold")) context.Request.Body = new HeldStream(context.Request.Body, rig!.Reached, rig.Release.Task);
                    return next(context);
                });
                runtime.ConfigureHttp(app, assets);
            })).Build();
            rig = new Rig { Temp = temp, Runtime = runtime, Host = host };
            await host.StartAsync();
            return rig;
        }

        public async Task<(HttpStatusCode Status, JsonObject Body)> Send(HttpMethod method, string path, (string Name, string Value)[] headers, JsonObject? body = null)
        {
            using var client = Host.GetTestClient();
            using var request = new HttpRequestMessage(method, path);
            request.Headers.TryAddWithoutValidation("Sec-Fetch-Site", "same-origin");
            foreach (var (name, value) in headers) request.Headers.TryAddWithoutValidation(name, value);
            if (body is not null) request.Content = new StringContent(body.ToJsonString(), Encoding.UTF8, "application/json");
            using var response = await client.SendAsync(request);
            var text = await response.Content.ReadAsStringAsync();
            JsonObject? parsed = null;
            try { parsed = JsonNode.Parse(text) as JsonObject; } catch (System.Text.Json.JsonException) { }
            return (response.StatusCode, parsed ?? new JsonObject { ["text"] = text });
        }

        public static async Task Eventually(Func<bool> condition, string what)
        {
            for (var tries = 0; tries < 200 && !condition(); tries++) await Task.Delay(25);
            Check.True(condition(), what);
        }

        private string[] ThemeHolders(string marker) => Candidates.Where(key => Runtime.Preferences.UserPreferences(key)["theme"]?.GetValue<string>() == marker).ToArray();
        private string[] DeviceHolders() => Push.Subscriptions.Users().Where(user => Push.Subscriptions.Devices(user).Count > 0).ToArray();
        private static bool Refused(HttpStatusCode status) => status is HttpStatusCode.Unauthorized or HttpStatusCode.Forbidden;

        /// <summary>
        /// One row of the table through every per-user route.
        /// </summary>
        /// <param name="key">The profile the caller must act as; null: none (every route refuses and nothing is stored).</param>
        /// <param name="admin">The caller reaches the admin routes (the old preference path, notification choices, the test button).</param>
        /// <param name="devices">The caller may list, add and remove push devices.</param>
        /// <param name="seen">Whether the profile counts as "seen as admin" afterwards (null: not asked).</param>
        public async Task Row(string row, (string Name, string Value)[] headers, string? key, bool admin, bool devices, bool? seen, string? user = null)
        {
            var n = ++_row;
            string[] expected = key is null ? [] : [key];
            string List(IEnumerable<string> keys) => row + ": [" + string.Join(",", keys) + "]";
            JsonObject Theme(string value) => new() { ["values"] = new JsonObject { ["theme"] = value } };

            // UI preferences, /api/v1: put, then get.
            var marker = "v1-" + n;
            var (status, view) = await Send(HttpMethod.Put, "/api/v1/ui-preferences", headers, Theme(marker));
            Check.True(key is null ? Refused(status) : status == HttpStatusCode.OK, row + " put v1 " + (int)status + " " + view.ToJsonString());
            Check.True(ThemeHolders(marker).SequenceEqual(expected), List(ThemeHolders(marker)));
            (status, view) = await Send(HttpMethod.Get, "/api/v1/ui-preferences", headers);
            Check.True(key is null ? Refused(status) : status == HttpStatusCode.OK && view["values"]!["theme"]!.GetValue<string>() == marker, row + " get v1 " + view.ToJsonString());
            if (key is not null && user is not null) Check.True(view["user"]!.GetValue<string>() == user && view["authelia"]!.GetValue<bool>() == key.StartsWith("authelia:", StringComparison.Ordinal), row + " " + view.ToJsonString());

            // UI preferences, the old /api/admin path: the same profile.
            marker = "old-" + n;
            (status, view) = await Send(HttpMethod.Put, "/api/admin/ui-preferences", headers, Theme(marker));
            Check.True(key is not null && admin ? status == HttpStatusCode.OK : Refused(status), row + " put old " + (int)status + " " + view.ToJsonString());
            Check.True(ThemeHolders(marker).SequenceEqual(key is not null && admin ? expected : []), List(ThemeHolders(marker)));
            (status, view) = await Send(HttpMethod.Get, "/api/admin/ui-preferences", headers);
            Check.True(key is not null && admin ? status == HttpStatusCode.OK && view["values"]!["theme"]!.GetValue<string>() == marker : Refused(status), row + " get old " + view.ToJsonString());

            // Notification choices.
            var quiet = n.ToString("00", System.Globalization.CultureInfo.InvariantCulture) + ":10-" + n.ToString("00", System.Globalization.CultureInfo.InvariantCulture) + ":40";
            (status, view) = await Send(HttpMethod.Put, "/api/v1/notifications/preferences", headers, new JsonObject { ["kinds"] = new JsonObject(), ["quiet_hours"] = quiet });
            Check.True(key is not null && admin ? status == HttpStatusCode.OK : Refused(status), row + " choices " + (int)status + " " + view.ToJsonString());
            var chose = Hub.Preferences.SavedUsers().Where(saved => Hub.Preferences.Of(saved).Quiet == quiet).ToArray();
            Check.True(chose.SequenceEqual(key is not null && admin ? expected : []), List(chose));
            (status, view) = await Send(HttpMethod.Get, "/api/v1/notifications", headers);
            Check.True(key is not null && admin ? status == HttpStatusCode.OK && view["preferences"]!.ToJsonString().Contains(quiet, StringComparison.Ordinal) && (user is null || view["user"]!.GetValue<string>() == user) : Refused(status), row + " overview " + view.ToJsonString());

            // The test button: its limit of one per few seconds is kept per profile, so it tells whose press it was.
            // An earlier row of the same profile already pressed it: this caller is refused for that press (the same profile).
            var pressed = key is not null && !_pressed.Add(key);
            (status, view) = await Send(HttpMethod.Post, "/api/v1/notifications/test", headers, new JsonObject());
            Check.True(key is not null && admin ? status == (pressed ? (HttpStatusCode)429 : HttpStatusCode.OK) : Refused(status), row + " test " + (int)status + " " + view.ToJsonString());
            if (key is not null && admin)
            {
                Check.True(!Hub.TryStartTest(key), row + ": the press was noted for " + key);
                Check.Equal((HttpStatusCode)429, (await Send(HttpMethod.Post, "/api/v1/notifications/test", headers, new JsonObject())).Status);
            }
            else if (key is not null) _pressed.Remove(key);

            // Push: list, subscribe, list, own choice, remove.
            (status, view) = await Send(HttpMethod.Get, "/api/v1/push", headers);
            Check.True(devices ? status == HttpStatusCode.OK && view["profile"]!.GetValue<string>() == PushSubscriptions.UserTag(key!) : Refused(status), row + " push " + (int)status + " " + view.ToJsonString());
            var had = DeviceHolders();
            (status, view) = await Send(HttpMethod.Post, "/api/v1/push/subscriptions", headers, Subscription("row-" + n));
            Check.True(devices ? status == HttpStatusCode.OK : Refused(status), row + " subscribe " + (int)status + " " + view.ToJsonString());
            Check.True(DeviceHolders().Except(had).SequenceEqual(devices ? expected.Except(had) : []), List(DeviceHolders()));
            var hide = await Send(HttpMethod.Put, "/api/v1/push/preferences", headers, new JsonObject { ["hide_details"] = false });
            Check.True(devices ? hide.Status == HttpStatusCode.OK && !Push.Subscriptions.HideDetails(key!) : Refused(hide.Status), row + " push choice " + (int)hide.Status);
            if (devices)
            {
                var id = view["device"]!.GetValue<string>();
                Check.True(Push.Subscriptions.Devices(key!).Any(device => device.Id == id), row + ": the device is the profile's");
                (status, view) = await Send(HttpMethod.Get, "/api/v1/push", headers);
                Check.True(view["devices"]!.AsArray().Any(device => device!["id"]!.GetValue<string>() == id), row + " listed " + view.ToJsonString());
                (status, view) = await Send(HttpMethod.Delete, "/api/v1/push/subscriptions/" + id, headers);
                Check.True(status == HttpStatusCode.OK && Push.Subscriptions.Devices(key!).All(device => device.Id != id), row + " removed " + view.ToJsonString());
            }
            else Check.True(Refused((await Send(HttpMethod.Delete, "/api/v1/push/subscriptions/0123456789abcdef", headers)).Status), row + " remove");

            // The "seen as admin" note: only the row's own profile, and never the user a header names.
            if (seen is { } wanted) await Eventually(() => Access.MayReceive(key!) == wanted, row + ": seen as admin " + wanted);
            await Task.Delay(50);
            Check.True(!Access.MayReceive("authelia:victim") && !Access.MayReceive("authelia-email:victim@example.org"), row + ": the named user was not seen");
            Check.True(Runtime.Preferences.UserPreferences("authelia:victim")["theme"]!.GetValue<string>() == "victim-violet", row + ": the named user's preferences");
            Check.True(Hub.Preferences.Of("authelia:victim").Quiet == "" && Push.Subscriptions.Devices("authelia:victim").Count == 0, row + ": the named user's choices and devices");
        }

        public async ValueTask DisposeAsync() { Host.Dispose(); await Runtime.DisposeAsync(); Temp.Dispose(); }
    }

    private static (string, string)[] H(string peer, params (string, string)[] more) => [("X-Test-Peer", peer), .. more];
    /// <summary>What a sign-in proxy adds for a user (and what anyone else can type).</summary>
    private static (string, string)[] Named(string user, string groups) =>
        [("Remote-User", user), ("Remote-Groups", groups), ("Remote-Email", user + "@example.org"), ("X-Forwarded-User", user), ("Remote-Name", user)];

    private static async Task External()
    {
        // The owner's setup: Authelia in front (AUTH_METHOD=external), the proxy listed in AUTH_TRUSTED_PROXIES.
        await using var rig = await Rig.Start(settings => settings with { AuthMethod = "external", AuthOwnerExternalUser = "boss" });
        var (adminKey, adminSecret) = rig.Accounts.CreateKey("deploy", "admin", Role.Admin);
        var (scriptKey, scriptSecret) = rig.Accounts.CreateKey("cron", "script", Role.Admin);
        var (readerKey, readerSecret) = rig.Accounts.CreateKey("tablet", "reader", Role.Reader);
        rig.Candidates.AddRange(["authelia:boss", "authelia:eve", "authelia:gil", "authelia:nobody", "key:" + adminKey.Id, "key:" + scriptKey.Id, "key:" + readerKey.Id,
            .. rig.Accounts.Accounts().Select(account => "account:" + account.Id)]);
        rig.Runtime.Preferences.SetUserPreferences("authelia:victim", new JsonObject { ["theme"] = "victim-violet" });
        var victim = Named("victim", "admins");

        // The owner through the trusted proxy keeps exactly the profile of today (9eddc42): "authelia:" + the folded name.
        // What was saved under it before this change is what they get: layout, notification choices, push devices.
        rig.Runtime.Preferences.SetUserPreferences("authelia:boss", new JsonObject { ["theme"] = "boss-today", ["browsePageSize"] = 60 });
        rig.Hub.Preferences.Save("authelia:boss", new JsonObject { ["kinds"] = new JsonObject(), ["quiet_hours"] = "23:00-06:00" });
        var phone = Subscription("boss-phone");
        var saved = rig.Push.Subscriptions.Add("authelia:boss", phone["endpoint"]!.GetValue<string>(), phone["keys"]!["p256dh"]!.GetValue<string>(), phone["keys"]!["auth"]!.GetValue<string>(), "Chrome on Android", DateTimeOffset.UtcNow);
        foreach (var name in new[] { "boss", "Boss" })
        {
            var owner = H(Proxy, Named(name, ""));
            var (status, view) = await rig.Send(HttpMethod.Get, "/api/v1/ui-preferences", owner);
            Check.True(status == HttpStatusCode.OK && view["values"]!["theme"]!.GetValue<string>() == "boss-today" && view["values"]!["browsePageSize"]!.GetValue<int>() == 60, view.ToJsonString());
            Check.True(view["user"]!.GetValue<string>() == name && view["authelia"]!.GetValue<bool>() && view["identity_header"]!.GetValue<string>() == "Remote-User", view.ToJsonString());
            (status, view) = await rig.Send(HttpMethod.Get, "/api/v1/notifications", owner);
            Check.True(status == HttpStatusCode.OK && view["preferences"]!.ToJsonString().Contains("23:00-06:00", StringComparison.Ordinal), view.ToJsonString());
            (status, view) = await rig.Send(HttpMethod.Get, "/api/v1/push", owner);
            Check.True(status == HttpStatusCode.OK && view["devices"]!.AsArray().Single()!["id"]!.GetValue<string>() == saved.Id && view["all_devices"]!.GetValue<bool>(), view.ToJsonString());
        }
        Check.True(rig.Runtime.Preferences.UserPreferences("local:default").Count == 0 && rig.Accounts.Accounts().All(account => rig.Runtime.Preferences.UserPreferences("account:" + account.Id).Count == 0), "nothing was copied or moved");

        await rig.Row("external owner, proxy", H(Proxy, Named("boss", "")), "authelia:boss", admin: true, devices: true, seen: true, user: "boss");
        await rig.Row("external admin, proxy", H(Proxy, Named("eve", "admins")), "authelia:eve", admin: true, devices: true, seen: true, user: "eve");
        await rig.Row("external guest, proxy", H(Proxy, Named("gil", "family")), "authelia:gil", admin: false, devices: false, seen: false, user: "gil");
        await rig.Row("external without a role, proxy", H(Proxy, Named("nobody", "strangers")), null, admin: false, devices: false, seen: null);
        Check.True(!rig.Access.MayReceive("authelia:nobody"));
        // Not through the proxy the same headers are anyone's to send: nobody is signed in.
        await rig.Row("external headers, not the proxy", H(Lan, Named("eve", "admins")), null, admin: false, devices: false, seen: null);
        await rig.Row("anonymous, proxy", H(Proxy), null, admin: false, devices: false, seen: null);

        await rig.Row("admin token, LAN", H(Lan, [("X-Admin-Token", AdminToken), .. victim]), "local:default", admin: true, devices: false, seen: true, user: "Local user");
        await rig.Row("admin token, proxy", H(Proxy, [("X-Admin-Token", AdminToken), .. victim]), "local:default", admin: true, devices: false, seen: true, user: "Local user");
        await rig.Row("admin token as bearer, proxy", H(Proxy, [("Authorization", "Bearer " + AdminToken), .. victim]), "local:default", admin: true, devices: false, seen: true, user: "Local user");
        await rig.Row("admin key, LAN", H(Lan, [("X-Api-Key", adminSecret), .. victim]), "key:" + adminKey.Id, admin: true, devices: false, seen: true, user: "deploy");
        await rig.Row("admin key, proxy", H(Proxy, [("X-Api-Key", adminSecret), .. victim]), "key:" + adminKey.Id, admin: true, devices: false, seen: true, user: "deploy");
        // A key with the name of a real portal admin: still the key, and eve's profile is not what it reads or writes.
        await rig.Row("admin key naming a portal admin, proxy", H(Proxy, [("X-Api-Key", adminSecret), .. Named("eve", "admins")]), "key:" + adminKey.Id, admin: true, devices: false, seen: true, user: "deploy");
        await rig.Row("script key, LAN", H(Lan, [("X-Api-Key", scriptSecret), .. victim]), null, admin: false, devices: false, seen: null);
        await rig.Row("script key, proxy", H(Proxy, [("X-Api-Key", scriptSecret), .. victim]), null, admin: false, devices: false, seen: null);
        await rig.Row("reader key, proxy", H(Proxy, [("X-Api-Key", readerSecret), .. victim]), null, admin: false, devices: false, seen: null);
        await rig.Row("reader token, proxy", H(Proxy, [("X-AutoSourcarr-Api-Key", ReaderToken), .. victim]), null, admin: false, devices: false, seen: null);
        Check.True(!rig.Access.MayReceive("key:" + scriptKey.Id) && !rig.Access.MayReceive("key:" + readerKey.Id));

        // A revoked key: no profile left, and its saved choices stop counting.
        rig.Accounts.RevokeKey(adminKey.Id);
        await rig.Row("revoked admin key, proxy", H(Proxy, [("X-Api-Key", adminSecret)]), null, admin: false, devices: false, seen: null);
        Check.True(!rig.Access.MayReceive("key:" + adminKey.Id));
        // The portal admin of the rows above is seen without admin reach: over at once.
        Check.True(rig.Access.MayReceive("authelia:eve"));
        await rig.Send(HttpMethod.Get, "/api/v1/ui-preferences", H(Proxy, Named("eve", "family")));
        await Rig.Eventually(() => !rig.Access.MayReceive("authelia:eve"), "seen without admin reach");
    }

    private static async Task Accounts()
    {
        await using (var rig = await Rig.Start(settings => settings with { AuthMethod = "forms" }))
        {
            var owner = rig.Accounts.CreateOwner("olga", "owner-password-1");
            var admin = rig.Accounts.CreateUser("ada", "admin-password-1", Role.Admin);
            var guest = rig.Accounts.CreateUser("gus", "guest-password-1", Role.Guest);
            rig.Candidates.AddRange(["authelia:olga", "authelia:ada", "authelia:gus", "account:" + owner.Id, "account:" + admin.Id, "account:" + guest.Id]);
            rig.Runtime.Preferences.SetUserPreferences("authelia:victim", new JsonObject { ["theme"] = "victim-violet" });
            var victim = Named("victim", "admins");
            (string, string) Cookie(Account account) => ("Cookie", AccessControlMiddleware.SessionCookie + "=" + rig.Accounts.IssueSession(account.Id));

            await rig.Row("session owner, LAN", H(Lan, [Cookie(owner), .. victim]), "account:" + owner.Id, admin: true, devices: true, seen: true, user: "olga");
            await rig.Row("session owner, proxy", H(Proxy, [Cookie(owner), .. victim]), "account:" + owner.Id, admin: true, devices: true, seen: true, user: "olga");
            await rig.Row("session admin, LAN", H(Lan, [Cookie(admin), .. victim]), "account:" + admin.Id, admin: true, devices: true, seen: true, user: "ada");
            await rig.Row("session admin, proxy", H(Proxy, [Cookie(admin), .. victim]), "account:" + admin.Id, admin: true, devices: true, seen: true, user: "ada");
            await rig.Row("session guest, LAN", H(Lan, [Cookie(guest), .. victim]), "account:" + guest.Id, admin: false, devices: false, seen: false, user: "gus");
            await rig.Row("session guest, proxy", H(Proxy, [Cookie(guest), .. victim]), "account:" + guest.Id, admin: false, devices: false, seen: false, user: "gus");
            // The token wins over a session sent with it (the strongest credential), and is still not a person.
            await rig.Row("admin token with a session, proxy", H(Proxy, [("X-Admin-Token", AdminToken), Cookie(owner), .. victim]), "local:default", admin: true, devices: false, seen: true, user: "Local user");
            await rig.Row("anonymous, LAN", H(Lan, victim), null, admin: false, devices: false, seen: null);
            await rig.Row("anonymous, proxy", H(Proxy, victim), null, admin: false, devices: false, seen: null);
            Check.True(!rig.Access.MayReceive("authelia:olga") && !rig.Access.MayReceive("authelia:ada"), "an account is never noted under a portal name");
        }
        await using (var rig = await Rig.Start(settings => settings with { AuthMethod = "basic" }))
        {
            rig.Accounts.CreateOwner("olga", "owner-password-1");
            var admin = rig.Accounts.CreateUser("ada", "admin-password-1", Role.Admin);
            var guest = rig.Accounts.CreateUser("gus", "guest-password-1", Role.Guest);
            rig.Candidates.AddRange(["authelia:ada", "authelia:gus", "account:" + admin.Id, "account:" + guest.Id]);
            rig.Runtime.Preferences.SetUserPreferences("authelia:victim", new JsonObject { ["theme"] = "victim-violet" });
            var victim = Named("victim", "admins");
            (string, string) Basic(string name, string password) => ("Authorization", "Basic " + Convert.ToBase64String(Encoding.UTF8.GetBytes(name + ":" + password)));
            await rig.Row("basic admin, LAN", H(Lan, [Basic("ada", "admin-password-1"), .. victim]), "account:" + admin.Id, admin: true, devices: true, seen: true, user: "ada");
            await rig.Row("basic admin, proxy", H(Proxy, [Basic("ada", "admin-password-1"), .. victim]), "account:" + admin.Id, admin: true, devices: true, seen: true, user: "ada");
            await rig.Row("basic guest, proxy", H(Proxy, [Basic("gus", "guest-password-1"), .. victim]), "account:" + guest.Id, admin: false, devices: false, seen: false, user: "gus");
        }
    }

    private static async Task Revocation()
    {
        await using var rig = await Rig.Start(settings => settings with { AuthMethod = "external", AuthOwnerExternalUser = "boss" });
        rig.Runtime.Preferences.SetUserPreferences("authelia:victim", new JsonObject { ["theme"] = "victim-violet" });
        var eveAdmin = H(Proxy, Named("eve", "admins"));
        var eveGuest = H(Proxy, Named("eve", "family"));
        var fayAdmin = H(Proxy, Named("fay", "admins"));
        const string Eve = "authelia:eve", Fay = "authelia:fay";
        Check.Equal(HttpStatusCode.OK, (await rig.Send(HttpMethod.Get, "/api/v1/push", eveAdmin)).Status);
        Check.Equal(HttpStatusCode.OK, (await rig.Send(HttpMethod.Get, "/api/v1/push", fayAdmin)).Status);
        await Rig.Eventually(() => rig.Access.MayReceive(Eve) && rig.Access.MayReceive(Fay), "both are seen as admins");

        Task<(HttpStatusCode Status, JsonObject Body)> Held((string, string)[] who, string device)
        {
            rig.Reached = new(TaskCreationOptions.RunContinuationsAsynchronously); rig.Release = new(TaskCreationOptions.RunContinuationsAsynchronously);
            return rig.Send(HttpMethod.Post, "/api/v1/push/subscriptions", [.. who, ("X-Test-Hold", "1")], Subscription(device));
        }

        // 1. Eve's request is authenticated as an admin and waits in the route. Then Eve is demoted at the portal and
        //    her next request arrives without admin reach.
        var stale = Held(eveAdmin, "eve-stale");
        await rig.Reached.Task.WaitAsync(TimeSpan.FromSeconds(20));
        var stamp = rig.Access.Stamp();
        Check.Equal(HttpStatusCode.OK, (await rig.Send(HttpMethod.Get, "/api/v1/ui-preferences", eveGuest)).Status);
        await Rig.Eventually(() => !rig.Access.MayReceive(Eve) && !rig.Access.Current(Eve, stamp), "the demotion is seen");
        rig.Release.SetResult();
        var (status, answer) = await stale;
        Check.True(status == HttpStatusCode.Conflict && answer.ToJsonString().Contains("Sign in again", StringComparison.Ordinal), (int)status + " " + answer.ToJsonString());
        Check.Equal(0, rig.Push.Subscriptions.Devices(Eve).Count);
        // The stale request's own "seen as admin" note is ignored as well: wait for it to have run, then look.
        await Task.Delay(300);
        Check.True(!rig.Access.MayReceive(Eve), "the request from before the demotion did not bring the rights back");
        Check.True(rig.Access.MayReceive(Fay), "another user's profile is not touched");

        // 2. Another user's request that was on its way during Eve's demotion is not affected (the generation is per profile).
        var other = Held(fayAdmin, "fay-phone");
        await rig.Reached.Task.WaitAsync(TimeSpan.FromSeconds(20));
        Check.Equal(HttpStatusCode.OK, (await rig.Send(HttpMethod.Get, "/api/v1/ui-preferences", eveGuest)).Status);
        rig.Release.SetResult();
        (status, answer) = await other;
        Check.True(status == HttpStatusCode.OK && rig.Push.Subscriptions.Devices(Fay).Count == 1, (int)status + " " + answer.ToJsonString());

        // 3. Promoted again: a request authenticated after the demotion is stored and counts.
        var fresh = Held(eveAdmin, "eve-fresh");
        await rig.Reached.Task.WaitAsync(TimeSpan.FromSeconds(20));
        rig.Release.SetResult();
        (status, answer) = await fresh;
        Check.True(status == HttpStatusCode.OK && rig.Push.Subscriptions.Devices(Eve).Count == 1, (int)status + " " + answer.ToJsonString());
        await Rig.Eventually(() => rig.Access.MayReceive(Eve), "seen as an admin again");

        // 4. The other order: stored first, demoted after. The revocation removes the device.
        Check.Equal(HttpStatusCode.OK, (await rig.Send(HttpMethod.Get, "/api/v1/ui-preferences", eveGuest)).Status);
        await Rig.Eventually(() => rig.Push.Subscriptions.Devices(Eve).Count == 0 && !rig.Access.MayReceive(Eve), "the device went with the rights");
        Check.Equal(1, rig.Push.Subscriptions.Devices(Fay).Count);
    }
}

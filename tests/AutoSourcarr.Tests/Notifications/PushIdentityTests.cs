using System.Net;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json.Nodes;
using AutoSourcarr.Api;
using AutoSourcarr.Api.Endpoints;
using AutoSourcarr.Api.Security;
using AutoSourcarr.Core.Accounts;
using AutoSourcarr.Core.Notifications;
using AutoSourcarr.Core.Notifications.Push;
using AutoSourcarr.Core.Settings;
using AutoSourcarr.Tests.Connections;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;

namespace AutoSourcarr.Tests.Notifications;

/// <summary>
/// 0.6.1 (audit p11c): whose profile a request works in, and what a push device is tied to. An identity header names
/// a profile only through the trusted proxy; the admin token and keys have profiles of their own and no push devices;
/// a device is stored with the sign-in the request was authenticated with.
/// </summary>
public static class PushIdentityTests
{
    private const string AdminToken = "p11c-admin-token-5d2c8a71e0", Proxy = "10.9.9.9", Lan = "192.168.1.50";

    private static JsonObject Subscription(string name)
    {
        using var key = ECDiffieHellman.Create(ECCurve.NamedCurves.nistP256);
        return new()
        {
            ["endpoint"] = "https://fcm.googleapis.com/fcm/send/" + name,
            ["keys"] = new JsonObject { ["p256dh"] = WebPushCrypto.Encode(WebPushCrypto.PublicKey(key.ExportParameters(false))), ["auth"] = WebPushCrypto.Encode(RandomNumberGenerator.GetBytes(16)) },
        };
    }

    public static void Register(TestSuite suite)
    {
        suite.Add("push access identity: an admin token or key that sends Remote-User from outside the trusted proxy gets its own profile for ui preferences and notifications, never the named user's, through the trusted proxy too; neither has push devices",
            () => Identity().GetAwaiter().GetResult());

        suite.Add("push access keys: a revoked key's notification choices stop counting at once, and devices saved under the admin token's or a key's profile are removed and never sent to", () =>
        {
            using var temp = new Sandbox();
            var directory = Path.Combine(temp.Path, "notifications");
            var now = new DateTimeOffset(2026, 12, 25, 12, 0, 0, TimeSpan.Zero);
            var keys = new HashSet<string>(StringComparer.Ordinal) { "key:k1" };
            var access = new NotificationAccess(directory, () => new NotificationAccounts(new Dictionary<string, long> { ["account:ada"] = 2 }, null, keys), clock: () => now);
            access.Seen("key:k1", true); access.Seen("key:gone", true); access.Seen("local:default", true);
            Check.True(access.MayReceive("key:k1") && access.MayReceive("local:default"));
            Check.True(!access.MayReceive("key:gone"), "a key that does not exist has no profile");
            keys.Remove("key:k1");
            Check.True(!access.MayReceive("key:k1"), "revoked: at once, whatever was seen");
            keys.Add("key:k1");

            Check.True(NotificationAccess.HoldsDevices("account:ada") && NotificationAccess.HoldsDevices("authelia:eve"));
            Check.True(!NotificationAccess.HoldsDevices("key:k1") && !NotificationAccess.HoldsDevices("local:default") && !NotificationAccess.HoldsDevices("token:admin") && !NotificationAccess.HoldsDevices("authelia-email:e@example.org"));
            var store = new PushSubscriptions(directory);
            var log = new List<string>();
            var sent = 0;
            var channel = new WebPushChannel(store, new VapidKeys(temp.Path), () => true, () => null, () => new StubHandler(_ => { sent++; return new HttpResponseMessage(HttpStatusCode.Created); }), () => now, access, log.Add);
            JsonObject body;
            foreach (var user in new[] { "key:k1", "local:default", "account:ada" })
            {
                body = Subscription(user.Replace(':', '-'));
                store.Add(user, body["endpoint"]!.GetValue<string>(), body["keys"]!["p256dh"]!.GetValue<string>(), body["keys"]!["auth"]!.GetValue<string>(), "Chrome on Android", now, access.Session(user));
            }
            store.SetHideDetails("local:default", false);
            // Sent to directly, before any sweep: refused although both profiles "may receive" on the other channels.
            var target = new NotificationTarget(WebPushChannel.TargetId("key:k1", store.Devices("key:k1")[0].Id), WebPushChannel.Choice, WebPushChannel.ChannelType, "Push", "key:k1");
            var message = new NotificationMessage("m", [new(NotificationKinds.TaskFailed, "A task failed", "Import failed", false, 1, now, now)], now);
            var result = channel.SendAsync(target, message, CancellationToken.None).GetAwaiter().GetResult();
            Check.True(!result.Ok && sent == 0, "nothing leaves for a key's device");
            var targets = channel.Targets();
            Check.Equal("account:ada", targets.Single().User);
            Check.True(store.Devices("key:k1").Count == 0 && store.Devices("local:default").Count == 0 && store.Devices("account:ada").Count == 1);
            Check.True(!store.HideDetails("local:default"), "only the devices go");
            Check.Equal(2, log.Count(line => line.Contains("admin token or an API key", StringComparison.Ordinal)));
            Check.True(new PushSubscriptions(directory).Devices("key:k1").Count == 0, "written");
        });

        suite.Add("push access sign-in: a subscription is stored with the session epoch its request was authenticated with and refused with 409 when the sign-in ended meanwhile", () =>
        {
            using var temp = new Sandbox();
            var directory = Path.Combine(temp.Path, "notifications");
            var now = new DateTimeOffset(2026, 12, 25, 12, 0, 0, TimeSpan.Zero);
            var epoch = 3L;
            var access = new NotificationAccess(directory, () => new NotificationAccounts(new Dictionary<string, long> { ["account:ada"] = epoch }, null), clock: () => now);
            var store = new PushSubscriptions(directory);

            // The store: the check runs with the save, and a refusal changes nothing (an earlier device of that browser stays as it was).
            var first = Subscription("ada-phone");
            string Endpoint(JsonObject body) => body["endpoint"]!.GetValue<string>();
            string Key(JsonObject body, string name) => body["keys"]![name]!.GetValue<string>();
            store.Add("account:ada", Endpoint(first), Key(first, "p256dh"), Key(first, "auth"), "Phone", now, 3, () => epoch == 3);
            epoch = 4;
            try { store.Add("account:ada", Endpoint(first), Key(first, "p256dh"), Key(first, "auth"), "Phone", now, 3, () => epoch == 3); Check.True(false, "refused"); }
            catch (PushSignInEndedException error) { Check.True(error.Message.Contains("Sign in again", StringComparison.Ordinal)); }
            Check.Equal(3L, store.Devices("account:ada").Single().Session);
            Check.Equal(1, store.RemoveStale(access.Session).Count);

            // The route: the epoch is the caller's (what the access check validated), never one read while saving.
            var channel = new WebPushChannel(store, new VapidKeys(temp.Path), () => true, () => "https://manga.example.org", () => new StubHandler(_ => new HttpResponseMessage(HttpStatusCode.Created)), () => now, access);
            var hub = new NotificationHub(directory, [channel], new NotificationPreferences(directory), new Core.Privacy.SupportPrivacy(), () => NotificationOptions.Default, () => ["account:ada"], () => now, TimeZoneInfo.Utc, _ => { })
                { MayReceive = access.MayReceive, AccessReady = () => access.Ready };
            var settings = new AutoSourcarrSettings { AdminToken = "admin" };
            var services = new ApiV1Services(() => settings, temp.Path, null) { Push = new PushV1Services { Channel = channel, Hub = hub, PublicAddress = () => "https://manga.example.org" } };
            using var host = new HostBuilder().ConfigureWebHost(builder => builder.UseTestServer().ConfigureServices(collection => collection.AddRouting()).Configure(app =>
            {
                // Ada, signed in, as the access check would have resolved her: X-Test-Epoch is the epoch of her session cookie.
                app.Use((Func<HttpContext, RequestDelegate, Task>)((context, next) =>
                {
                    var sent = context.Request.Headers["X-Test-Epoch"].ToString();
                    context.Items[AccessControlMiddleware.CallerItem] = new Caller(Role.Admin, "ada", "session", "ada", SessionEpoch: sent.Length > 0 ? long.Parse(sent, System.Globalization.CultureInfo.InvariantCulture) : null);
                    return next(context);
                }));
                app.UseRouting();
                app.UseEndpoints(endpoints => endpoints.MapApiV1(services));
            })).Build();
            host.StartAsync().GetAwaiter().GetResult();
            using var client = host.GetTestServer().CreateClient();
            (HttpStatusCode Status, string Text) Post(string? sessionEpoch, string name)
            {
                using var request = new HttpRequestMessage(HttpMethod.Post, "/api/v1/push/subscriptions") { Content = new StringContent(Subscription(name).ToJsonString(), Encoding.UTF8, "application/json") };
                if (sessionEpoch is not null) request.Headers.Add("X-Test-Epoch", sessionEpoch);
                using var response = client.SendAsync(request).GetAwaiter().GetResult();
                return (response.StatusCode, response.Content.ReadAsStringAsync().GetAwaiter().GetResult());
            }
            var stale = Post("3", "ada-tablet");
            Check.True(stale.Status == HttpStatusCode.Conflict && stale.Text.Contains("Sign in again", StringComparison.Ordinal), stale.Text);
            Check.Equal(HttpStatusCode.Conflict, Post(null, "ada-tablet").Status);
            Check.Equal(0, store.Devices("account:ada").Count);
            var fresh = Post("4", "ada-tablet");
            Check.True(fresh.Status == HttpStatusCode.OK, fresh.Text);
            Check.Equal(4L, store.Devices("account:ada").Single().Session);
            // Signed out after the save: the device has the old epoch and goes with the next listing.
            epoch = 5;
            Check.Equal(0, channel.Targets().Count);
            Check.Equal(0, store.Devices("account:ada").Count);
            host.StopAsync().GetAwaiter().GetResult();
        });
    }

    private static async Task Identity()
    {
        using var temp = new Sandbox();
        var settings = new AutoSourcarrSettings
        {
            DataDir = Path.Combine(temp.Path, "data"), SettingsConfigDir = Path.Combine(temp.Path, "config"), SourceEngineMode = "external",
            SourceSuwayomiUrl = "http://127.0.0.1:1", AdminToken = AdminToken, AuthMethod = "forms", AuthTrustedProxies = Proxy, LibraryDir = Path.Combine(temp.Path, "library"),
        };
        var runtime = await ApplicationRuntime.CreateExternalForTestsAsync(settings, settings.SettingsConfigDir);
        IHost? host = null;
        try
        {
            var assets = Path.Combine(temp.Path, "assets"); Directory.CreateDirectory(assets);
            File.WriteAllText(Path.Combine(assets, "index.html"), "app-page"); File.WriteAllText(Path.Combine(assets, "login.html"), "login-page");
            host = new HostBuilder().ConfigureWebHost(web => web.UseTestServer().ConfigureServices(services => services.AddRouting()).Configure(app =>
            {
                // The test server has no network peer: X-Test-Peer stands in for the connection's remote address.
                app.Use(next => context =>
                {
                    if (IPAddress.TryParse(context.Request.Headers["X-Test-Peer"].ToString(), out var peer)) context.Connection.RemoteIpAddress = peer;
                    return next(context);
                });
                runtime.ConfigureHttp(app, assets);
            })).Build();
            await host.StartAsync();
            var accounts = runtime.Access!.Accounts;
            var owner = accounts.CreateOwner("olga", "owner-password");
            var (key, keySecret) = accounts.CreateKey("deploy script", "admin", Role.Admin);
            // What the named user saved (as the sign-in portal's user), and the shared 0.4.x profile.
            runtime.Preferences.SetUserPreferences("authelia:olga", new JsonObject { ["theme"] = "olga-violet" });
            runtime.Preferences.SetUserPreferences("local:default", new JsonObject { ["theme"] = "shared-amber" });

            async Task<(HttpStatusCode Status, JsonObject Body)> Send(HttpMethod method, string path, string peer, string? token, string? apiKey, string? session, string? remoteUser, JsonObject? body = null)
            {
                using var client = host.GetTestClient();
                using var request = new HttpRequestMessage(method, path);
                request.Headers.TryAddWithoutValidation("Sec-Fetch-Site", "same-origin");
                request.Headers.TryAddWithoutValidation("X-Test-Peer", peer);
                if (token is not null) request.Headers.TryAddWithoutValidation("X-Admin-Token", token);
                if (apiKey is not null) request.Headers.TryAddWithoutValidation("X-Api-Key", apiKey);
                if (session is not null) request.Headers.TryAddWithoutValidation("Cookie", AccessControlMiddleware.SessionCookie + "=" + session);
                if (remoteUser is not null) { request.Headers.TryAddWithoutValidation("Remote-User", remoteUser); request.Headers.TryAddWithoutValidation("Remote-Email", remoteUser + "@example.org"); request.Headers.TryAddWithoutValidation("X-Forwarded-User", remoteUser); }
                if (body is not null) request.Content = new StringContent(body.ToJsonString(), Encoding.UTF8, "application/json");
                using var response = await client.SendAsync(request);
                var text = await response.Content.ReadAsStringAsync();
                return (response.StatusCode, JsonNode.Parse(text) as JsonObject ?? new JsonObject { ["text"] = text });
            }
            string Theme(string profile) => runtime.Preferences.UserPreferences(profile)["theme"]?.GetValue<string>() ?? "";

            foreach (var path in new[] { "/api/v1/ui-preferences", "/api/admin/ui-preferences" })
            {
                // The admin token from the LAN, naming the owner: the shared profile, as without the header.
                var (status, view) = await Send(HttpMethod.Get, path, Lan, AdminToken, null, null, "olga");
                Check.True(status == HttpStatusCode.OK, path + " " + view.ToJsonString());
                Check.Equal("shared-amber", view["values"]!["theme"]!.GetValue<string>());
                Check.True(view["user"]!.GetValue<string>() == "Local user" && !view["authelia"]!.GetValue<bool>(), view.ToJsonString());
                Check.Equal("", view["identity_diagnostics"]!["remote_email"]!.GetValue<string>());
                (status, view) = await Send(HttpMethod.Put, path, Lan, AdminToken, null, null, "olga", new JsonObject { ["values"] = new JsonObject { ["theme"] = "token-green" } });
                Check.True(status == HttpStatusCode.OK, view.ToJsonString());
                Check.Equal("olga-violet", Theme("authelia:olga"));
                Check.Equal("token-green", Theme("local:default"));
                runtime.Preferences.SetUserPreferences("local:default", new JsonObject { ["theme"] = "shared-amber" });
            }

            // An admin key from the LAN, naming the owner: the key's own profile (empty at first), written there only.
            var (keyStatus, keyView) = await Send(HttpMethod.Get, "/api/v1/ui-preferences", Lan, null, keySecret, null, "olga");
            Check.True(keyStatus == HttpStatusCode.OK && keyView["values"]!.AsObject().Count == 0 && keyView["user"]!.GetValue<string>() == "deploy script" && !keyView["authelia"]!.GetValue<bool>(), keyView.ToJsonString());
            await Send(HttpMethod.Put, "/api/v1/ui-preferences", Lan, null, keySecret, null, "olga", new JsonObject { ["values"] = new JsonObject { ["theme"] = "key-red" } });
            Check.Equal("key-red", Theme("key:" + key.Id));
            Check.True(Theme("authelia:olga") == "olga-violet" && Theme("local:default") == "shared-amber");

            // 0.6.1 (audit p11d): through the trusted proxy too. A credential is never a person: the token stays in the
            // shared profile and a key in its own, whatever the proxy names.
            var (proxyStatus, proxyView) = await Send(HttpMethod.Get, "/api/v1/ui-preferences", Proxy, AdminToken, null, null, "olga");
            Check.True(proxyStatus == HttpStatusCode.OK && proxyView["values"]!["theme"]!.GetValue<string>() == "shared-amber" && proxyView["user"]!.GetValue<string>() == "Local user" && !proxyView["authelia"]!.GetValue<bool>(), proxyView.ToJsonString());
            Check.Equal("", proxyView["identity_header"]!.GetValue<string>());
            (_, proxyView) = await Send(HttpMethod.Get, "/api/v1/ui-preferences", Proxy, null, keySecret, null, "olga");
            Check.Equal("key-red", proxyView["values"]!["theme"]!.GetValue<string>());
            (_, proxyView) = await Send(HttpMethod.Get, "/api/admin/ui-preferences", Proxy, AdminToken, null, null, "olga");
            Check.Equal("shared-amber", proxyView["values"]!["theme"]!.GetValue<string>());

            // Notification choices: the same rule (the overview names whose they are).
            var (noteStatus, note) = await Send(HttpMethod.Get, "/api/v1/notifications", Lan, AdminToken, null, null, "olga");
            Check.True(noteStatus == HttpStatusCode.OK && note["user"]!.GetValue<string>() == "Local user", note.ToJsonString());
            (_, note) = await Send(HttpMethod.Get, "/api/v1/notifications", Lan, null, keySecret, null, "olga");
            Check.Equal("deploy script", note["user"]!.GetValue<string>());
            (_, note) = await Send(HttpMethod.Get, "/api/v1/notifications", Proxy, AdminToken, null, null, "olga");
            Check.Equal("Local user", note["user"]!.GetValue<string>());
            // Saved from the LAN with the owner's name: the choices land in the caller's profile, the named user's stay untouched.
            var choices = note["preferences"]?.DeepClone() as JsonObject ?? new JsonObject();
            choices["quiet_hours"] = "22:00-07:00";
            (noteStatus, note) = await Send(HttpMethod.Put, "/api/v1/notifications/preferences", Lan, null, keySecret, null, "olga", choices);
            Check.True(noteStatus == HttpStatusCode.OK, note.ToJsonString());
            var saved = new NotificationPreferences(Path.Combine(settings.DataDir, "notifications")).SavedUsers();
            Check.True(saved.Contains("key:" + key.Id) && !saved.Any(user => user.StartsWith("authelia:", StringComparison.Ordinal)), string.Join(",", saved));

            // Push devices need a signed-in user: the token and keys are refused everywhere, also through the proxy.
            foreach (var (peer, token, apiKey) in new[] { (Lan, AdminToken, (string?)null), (Lan, (string?)null, keySecret), (Proxy, AdminToken, (string?)null) })
            {
                var (pushStatus, push) = await Send(HttpMethod.Get, "/api/v1/push", peer, token, apiKey, null, "olga");
                Check.True(pushStatus == HttpStatusCode.Forbidden && push.ToJsonString().Contains("signed-in user", StringComparison.Ordinal), push.ToJsonString());
                Check.Equal(HttpStatusCode.Forbidden, (await Send(HttpMethod.Post, "/api/v1/push/subscriptions", peer, token, apiKey, null, "olga", Subscription("spoof"))).Status);
                Check.Equal(HttpStatusCode.Forbidden, (await Send(HttpMethod.Put, "/api/v1/push/preferences", peer, token, apiKey, null, "olga", new JsonObject { ["hide_details"] = false })).Status);
                Check.Equal(HttpStatusCode.Forbidden, (await Send(HttpMethod.Delete, "/api/v1/push/subscriptions/0123456789abcdef", peer, token, apiKey, null, "olga")).Status);
            }
            // The signed-in owner enables a device; her session's epoch is the one stored. Signing out ends it.
            var session = accounts.IssueSession(owner.Id);
            var (ownStatus, own) = await Send(HttpMethod.Post, "/api/v1/push/subscriptions", Lan, null, null, session, "someone-else", Subscription("olga-phone"));
            Check.True(ownStatus == HttpStatusCode.OK && own["devices"]!.AsArray().Count == 1, own.ToJsonString());
            var devices = new PushSubscriptions(Path.Combine(settings.DataDir, "notifications"));
            Check.Equal("account:" + owner.Id, devices.Users().Single(user => devices.Devices(user).Count > 0));
            Check.Equal(accounts.Accounts().Single(account => account.Id == owner.Id).SessionEpoch, devices.Devices("account:" + owner.Id).Single().Session);
            accounts.EndSessions(owner.Id);
            (ownStatus, own) = await Send(HttpMethod.Get, "/api/v1/push", Lan, null, null, accounts.IssueSession(owner.Id), null);
            Check.True(ownStatus == HttpStatusCode.OK && own["devices"]!.AsArray().Count == 0, own.ToJsonString());
        }
        finally
        {
            host?.Dispose();
            await runtime.DisposeAsync();
        }
    }
}

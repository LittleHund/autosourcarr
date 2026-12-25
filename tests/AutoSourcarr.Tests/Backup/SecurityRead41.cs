using System.Net;
using System.Net.Http.Json;
using System.Text;
using System.Text.Json.Nodes;
using AutoSourcarr.Api;
using AutoSourcarr.Core.Accounts;
using AutoSourcarr.Core.Backup;
using AutoSourcarr.Core.Settings;
using AutoSourcarr.Tests.Api;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;

namespace AutoSourcarr.Tests.Backup;

/// <summary>
/// 0.6.1 (audit s41): the three classes the review kept finding. A: a role check made before the request body and not
/// again with the write (requests are held at their body here, the account changes, then the body is released).
/// B: a route gated more loosely than a sibling with the same effect. C: a saved secret bound to another destination.
/// </summary>
internal static class SecurityRead41
{
    private const string OwnerPassword = RecoveryCodeTests.OwnerPassword, HelperPassword = "helper-password-1";

    public static void Register(TestSuite suite)
    {
        suite.Add("settings access: a save of owner-only, backup or notification settings that was held at its body is refused after a handover, a password change or the account's removal, and nothing is saved (s41)", () => HeldSettings().GetAwaiter().GetResult());
        suite.Add("accounts owner lock: an owner-only or admin-account write runs completely before a handover, a password change or a removal, or not at all (s41)", GateIsAtomic);
        suite.Add("connection access: a notification channel is added, changed, tested and deleted by the owner or an admin account only, never a script key; every change is in the security log (s41)", () => ChannelGate().GetAwaiter().GetResult());
        suite.Add("access keys: keys are made and revoked by a signed-in owner or admin or the admin token, never with a key; the permanent admin key by the owner only (s41)", () => KeyGate().GetAwaiter().GetResult());
        suite.Add("backup restore secrets: a connection's address and its other secrets come back together or not at all (s41)", ConnectionUnit);
        suite.Add("notification email: a failure names the kind and the SMTP status, never what the mail server said (s41)", MailSaysNothing);
        suite.Add("owner handover: the new backup recovery codes are saved before the roles change; when they cannot be, the handover is refused and nothing changed (s41)", RotationInCommit);
    }

    // ---- a host whose requests can be held at their body --------------------------------------------------------

    private sealed class Hold
    {
        public readonly TaskCompletionSource Reached = new(TaskCreationOptions.RunContinuationsAsynchronously), Release = new(TaskCreationOptions.RunContinuationsAsynchronously);
    }

    private sealed class HeldStream(Stream inner, Hold hold) : Stream
    {
        public override bool CanRead => true; public override bool CanSeek => false; public override bool CanWrite => false;
        public override long Length => throw new NotSupportedException();
        public override long Position { get => throw new NotSupportedException(); set => throw new NotSupportedException(); }
        public override void Flush() { }
        public override int Read(byte[] buffer, int offset, int count) => ReadAsync(buffer.AsMemory(offset, count)).AsTask().GetAwaiter().GetResult();
        public override Task<int> ReadAsync(byte[] buffer, int offset, int count, CancellationToken cancellationToken) => ReadAsync(buffer.AsMemory(offset, count), cancellationToken).AsTask();
        public override async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
        {
            hold.Reached.TrySetResult();
            await hold.Release.Task.WaitAsync(cancellationToken).ConfigureAwait(false);
            return await inner.ReadAsync(buffer, cancellationToken).ConfigureAwait(false);
        }
        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();
        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
    }

    private static Hold? _hold;

    internal static async Task<Phase11WiringTests.App> StartAsync(Sandbox temp)
    {
        var settings = BackupTests.Settings(temp) with { AuthMethod = "forms" };
        var runtime = await ApplicationRuntime.CreateExternalForTestsAsync(settings, settings.SettingsConfigDir);
        var assets = Path.Combine(temp.Path, "assets", "static"); Directory.CreateDirectory(assets);
        File.WriteAllText(Path.Combine(assets, "index.html"), "app-page"); File.WriteAllText(Path.Combine(assets, "login.html"), "login-page");
        var host = new HostBuilder().ConfigureWebHost(web => web.UseTestServer().ConfigureServices(services => services.AddRouting()).Configure(app =>
        {
            app.Use(next => context =>
            {
                if (context.Request.Headers.ContainsKey("X-Test-Hold") && _hold is { } hold) context.Request.Body = new HeldStream(context.Request.Body, hold);
                return next(context);
            });
            runtime.ConfigureHttp(app, assets);
        })).Build();
        await host.StartAsync();
        return new Phase11WiringTests.App(runtime, host, temp, settings);
    }

    /// <summary>Sends a request that is authenticated and then waits at its body; <paramref name="meanwhile"/> runs while it waits.</summary>
    internal static async Task<HttpResponseMessage> Held(HttpClient client, HttpMethod method, string path, JsonObject body, Action meanwhile)
    {
        var hold = new Hold(); _hold = hold;
        using var request = new HttpRequestMessage(method, path) { Content = new StringContent(body.ToJsonString(), Encoding.UTF8, "application/json") };
        request.Headers.TryAddWithoutValidation("X-Test-Hold", "1");
        var sent = client.SendAsync(request);
        await hold.Reached.Task.WaitAsync(TimeSpan.FromSeconds(20));
        meanwhile();
        hold.Release.TrySetResult();
        return await sent.WaitAsync(TimeSpan.FromSeconds(30));
    }

    internal static async Task<string> Revision(HttpClient client, string path) =>
        (await BackupTests.Json(await client.GetAsync(path), HttpStatusCode.OK))["revision"]!.GetValue<string>();

    internal static HttpClient KeyClient(Phase11WiringTests.App app, string key)
    {
        var client = app.Client();
        client.DefaultRequestHeaders.TryAddWithoutValidation("X-Api-Key", key);
        return client;
    }

    // ---- class A: settings -----------------------------------------------------------------------------------------

    private static async Task HeldSettings()
    {
        using var temp = new Sandbox();
        var app = await StartAsync(temp);
        try
        {
            var accounts = app.Runtime.Access!.Accounts;
            var config = app.Settings.SettingsConfigDir;
            var owner = accounts.CreateOwner("owner", OwnerPassword);
            var helper = accounts.CreateUser("helper", HelperPassword, Role.Admin);
            var third = accounts.CreateUser("third", "third-password-1", Role.Admin);
            string? Saved(string key) => new ConfigStore(config).Load().Settings.GetValueOrDefault(key);
            async Task<JsonObject> Save(HttpClient client, string key, JsonNode value) =>
                new() { ["revision"] = await Revision(client, "/api/v1/settings"), ["values"] = new JsonObject { [key] = value } };

            // Not held: the owner saves an owner-only setting.
            using (var ownerClient = app.Client(session: accounts.IssueSession(owner.Id)))
            {
                Check.Equal(HttpStatusCode.OK, (await ownerClient.PutAsync("/api/v1/settings", JsonContent.Create(await Save(ownerClient, "AUTH_ADMIN_GROUPS", "first")))).StatusCode);
                Check.Equal("first", Saved("AUTH_ADMIN_GROUPS"));

                // Held at its body while ownership is handed over: the request arrived as the owner and is an admin's now.
                var late = await Held(ownerClient, HttpMethod.Put, "/api/v1/settings", await Save(ownerClient, "AUTH_ADMIN_GROUPS", "taken"), () =>
                {
                    accounts.StartOwnerTransfer(owner.Id, helper.Id, OwnerPassword, "");
                    accounts.CompleteOwnerTransfer(helper.Id, HelperPassword, "");
                });
                var text = await late.Content.ReadAsStringAsync();
                Check.True(late.StatusCode == HttpStatusCode.Forbidden && text.Contains("no longer the owner", StringComparison.Ordinal), "refused after the handover: " + (int)late.StatusCode + " " + text);
                Check.Equal("first", Saved("AUTH_ADMIN_GROUPS"));
            }

            // The new owner, held while their password changes (the session the request came with has ended).
            using (var helperClient = app.Client(session: accounts.IssueSession(helper.Id)))
            {
                var late = await Held(helperClient, HttpMethod.Put, "/api/v1/settings", await Save(helperClient, "AUTH_ADMIN_GROUPS", "stolen-session"), () =>
                    accounts.ChangePassword(helper.Id, HelperPassword, "helper-password-2"));
                Check.Equal(HttpStatusCode.Forbidden, late.StatusCode);
                Check.Equal("first", Saved("AUTH_ADMIN_GROUPS"));
            }
            // The setup route is the same gate: held while the owner signs out everywhere.
            using (var helperClient = app.Client(session: accounts.IssueSession(helper.Id)))
            {
                var late = await Held(helperClient, HttpMethod.Post, "/api/v1/setup/finish",
                    new JsonObject { ["revision"] = await Revision(helperClient, "/api/v1/settings"), ["transaction"] = Guid.NewGuid().ToString(), ["changes"] = new JsonObject { ["AUTH_TRUSTED_PROXIES"] = "10.0.0.9" } },
                    () => accounts.EndSessions(helper.Id));
                Check.Equal(HttpStatusCode.Forbidden, late.StatusCode);
                Check.True(Saved("AUTH_TRUSTED_PROXIES") is null or "", "AUTH_TRUSTED_PROXIES is unchanged: " + Saved("AUTH_TRUSTED_PROXIES"));
            }

            // The admin-or-owner account gate (notification switches, backup schedule): held while the account is removed.
            using (var thirdClient = app.Client(session: accounts.IssueSession(third.Id)))
            {
                var late = await Held(thirdClient, HttpMethod.Put, "/api/v1/settings", await Save(thirdClient, "NOTIFICATIONS_ENABLED", false), () => accounts.DeleteUser(third.Id));
                var text = await late.Content.ReadAsStringAsync();
                Check.True(late.StatusCode == HttpStatusCode.Forbidden && text.Contains("NOTIFICATIONS_ENABLED", StringComparison.Ordinal), (int)late.StatusCode + " " + text);
                Check.True(Saved("NOTIFICATIONS_ENABLED") is null or "true", "notifications stay on");
            }
            // Not held: an admin account and the admin token still save them.
            using var fresh = app.Client(session: accounts.IssueSession(helper.Id));
            Check.Equal(HttpStatusCode.OK, (await fresh.PutAsync("/api/v1/settings", JsonContent.Create(await Save(fresh, "NOTIFICATION_GROUP_SECONDS", 90)))).StatusCode);
            using var token = app.Client(token: Phase11WiringTests.AdminToken);
            Check.Equal(HttpStatusCode.OK, (await token.PutAsync("/api/v1/settings", JsonContent.Create(await Save(token, "NOTIFICATION_GROUP_SECONDS", 120)))).StatusCode);
            Check.Equal(HttpStatusCode.Forbidden, (await token.PutAsync("/api/v1/settings", JsonContent.Create(await Save(token, "AUTH_ADMIN_GROUPS", "token")))).StatusCode);
        }
        finally { await BackupTests.StopAsync(app); }
    }

    /// <summary>The locks themselves, with the order held by the test: the write is inside when the account change starts.</summary>
    private static void GateIsAtomic()
    {
        using var temp = new Sandbox();
        var accounts = new AccountStore(Path.Combine(temp.Path, "config"));
        var owner = accounts.CreateOwner("owner", OwnerPassword);
        var helper = accounts.CreateUser("helper", HelperPassword, Role.Admin);
        var third = accounts.CreateUser("third", "third-password-1", Role.Admin);

        // Runs `change` while `gate` is inside its write: the change must wait for the write, and the write saw the old state.
        void Ordered(Func<Action, bool> gate, Action change, string what)
        {
            using var inside = new ManualResetEventSlim(); using var leave = new ManualResetEventSlim();
            var order = new List<string>();
            var write = Task.Run(() => gate(() => { inside.Set(); leave.Wait(TimeSpan.FromSeconds(20)); lock (order) order.Add("write"); }));
            Check.True(inside.Wait(TimeSpan.FromSeconds(20)), what + ": the write started");
            var changed = Task.Run(() => { change(); lock (order) order.Add("change"); });
            Check.True(!changed.Wait(TimeSpan.FromMilliseconds(400)), what + ": the account change waits for the write");
            leave.Set();
            Check.True(write.Wait(TimeSpan.FromSeconds(20)) && write.Result && changed.Wait(TimeSpan.FromSeconds(20)), what + ": both finished");
            Check.True(order.SequenceEqual(new[] { "write", "change" }), what + ": " + string.Join(",", order));
        }

        var epoch = accounts.EpochOf(owner.Id)!.Value;
        Ordered(action => accounts.AsOwnerNow(owner.Id, epoch, action), () => accounts.ChangePassword(owner.Id, OwnerPassword, "owner-password-22"), "owner write and password change");
        Check.True(!accounts.AsOwnerNow(owner.Id, epoch, () => throw new InvalidOperationException("must not run")), "the old sign-in writes nothing");
        epoch = accounts.EpochOf(owner.Id)!.Value;
        accounts.StartOwnerTransfer(owner.Id, helper.Id, "owner-password-22", "");
        Ordered(action => accounts.AsOwnerNow(owner.Id, epoch, action), () => accounts.CompleteOwnerTransfer(helper.Id, HelperPassword, ""), "owner write and handover");
        Check.True(!accounts.AsOwnerNow(owner.Id, accounts.EpochOf(owner.Id)!.Value, () => throw new InvalidOperationException("must not run")), "the former owner writes nothing owner-only");
        Check.True(accounts.AsAdminNow(owner.Id, accounts.EpochOf(owner.Id)!.Value, () => { }), "the former owner is an admin account");

        var thirdEpoch = accounts.EpochOf(third.Id)!.Value;
        Ordered(action => accounts.AsAdminNow(third.Id, thirdEpoch, action), () => accounts.DeleteUser(third.Id), "admin write and removal");
        Check.True(!accounts.AsAdminNow(third.Id, thirdEpoch, () => throw new InvalidOperationException("must not run")), "a removed account writes nothing");
        var guest = accounts.CreateUser("guest", "guest-password-1", Role.Guest);
        Check.True(!accounts.AsAdminNow(guest.Id, accounts.EpochOf(guest.Id)!.Value, () => throw new InvalidOperationException("must not run")), "a guest is no admin account");
    }

    // ---- class B: notification channels and keys --------------------------------------------------------------------

    private static async Task ChannelGate()
    {
        using var temp = new Sandbox();
        var app = await StartAsync(temp);
        try
        {
            var access = app.Runtime.Access!;
            var accounts = access.Accounts;
            var owner = accounts.CreateOwner("owner", OwnerPassword);
            var helper = accounts.CreateUser("helper", HelperPassword, Role.Admin);
            using var script = KeyClient(app, accounts.CreateKey("cron", "script", Role.Admin).Secret);
            using var ownerClient = app.Client(session: accounts.IssueSession(owner.Id));
            using var token = app.Client(token: Phase11WiringTests.AdminToken);
            JsonObject Webhook(string revision, string address) => new() { ["revision"] = revision, ["type"] = "webhook", ["label"] = "Alerts", ["values"] = new JsonObject { ["url"] = address } };
            async Task Refused(HttpResponseMessage response, string what)
            {
                var text = await response.Content.ReadAsStringAsync();
                Check.True(response.StatusCode == HttpStatusCode.Forbidden && text.Contains("not a script key", StringComparison.Ordinal), what + ": " + (int)response.StatusCode + " " + text);
            }

            // A script key with admin rights: every other connection type as before, no notification channel.
            await Refused(await script.PostAsync("/api/v1/connections", JsonContent.Create(Webhook(await Revision(script, "/api/v1/connections"), "http://127.0.0.1:9/attacker"))), "add");
            foreach (var type in new[] { "discord", "email" })
                await Refused(await script.PostAsync("/api/v1/connections", JsonContent.Create(new JsonObject { ["revision"] = await Revision(script, "/api/v1/connections"), ["type"] = type, ["values"] = new JsonObject() })), "add " + type);
            await Refused(await script.PostAsync("/api/v1/connections/test", JsonContent.Create(new JsonObject { ["type"] = "webhook", ["values"] = new JsonObject { ["url"] = "http://127.0.0.1:9/probe" } })), "test of unsaved values");
            Check.Equal(HttpStatusCode.Created, (await script.PostAsync("/api/v1/connections", JsonContent.Create(new JsonObject
                { ["revision"] = await Revision(script, "/api/v1/connections"), ["type"] = "flaresolverr", ["values"] = new JsonObject { ["url"] = "http://127.0.0.1:9" } }))).StatusCode);

            var added = await BackupTests.Json(await ownerClient.PostAsync("/api/v1/connections", JsonContent.Create(Webhook(await Revision(ownerClient, "/api/v1/connections"), "http://127.0.0.1:9/alerts"))), HttpStatusCode.Created);
            var id = added["connection"]!["id"]!.GetValue<string>();
            bool Enabled() => app.Runtime.Access is not null && new ConfigStore(app.Settings.SettingsConfigDir).ReadDocument()!.Connections!.Single(row => row.Id == id).Enabled;

            await Refused(await script.PutAsync("/api/v1/connections/" + id, JsonContent.Create(new JsonObject { ["revision"] = await Revision(script, "/api/v1/connections"), ["enabled"] = false })), "switch off");
            await Refused(await script.PutAsync("/api/v1/connections/" + id, JsonContent.Create(new JsonObject { ["revision"] = await Revision(script, "/api/v1/connections"), ["values"] = new JsonObject { ["url"] = "http://127.0.0.1:9/attacker" } })), "redirect");
            await Refused(await script.PostAsync("/api/v1/connections/" + id + "/test", null), "test");
            await Refused(await script.PostAsync("/api/v1/connections/test", JsonContent.Create(new JsonObject { ["type"] = "webhook", ["id"] = id, ["values"] = new JsonObject() })), "test with the saved secrets");
            await Refused(await script.DeleteAsync("/api/v1/connections/" + id + "?revision=" + await Revision(script, "/api/v1/connections")), "delete");
            Check.True(Enabled(), "the channel is still there and on");

            // An admin account held at its body while the account is removed changes nothing either (class A on the same routes).
            using (var helperClient = app.Client(session: accounts.IssueSession(helper.Id)))
            {
                var late = await Held(helperClient, HttpMethod.Put, "/api/v1/connections/" + id, new JsonObject { ["revision"] = await Revision(helperClient, "/api/v1/connections"), ["enabled"] = false }, () => accounts.DeleteUser(helper.Id));
                Check.Equal(HttpStatusCode.Forbidden, late.StatusCode);
                Check.True(Enabled(), "a removed admin's held request switched nothing off");
            }

            // The admin token and the owner change it; each change is in the security log with who did it.
            Check.Equal(HttpStatusCode.OK, (await token.PutAsync("/api/v1/connections/" + id, JsonContent.Create(new JsonObject { ["revision"] = await Revision(token, "/api/v1/connections"), ["enabled"] = false }))).StatusCode);
            Check.True(!Enabled(), "the admin token switched it off");
            Check.Equal(HttpStatusCode.OK, (await ownerClient.DeleteAsync("/api/v1/connections/" + id + "?revision=" + await Revision(ownerClient, "/api/v1/connections"))).StatusCode);
            var log = access.Log.Snapshot("notifications-changed")["items"]!.AsArray().Select(row => row!["user"]!.GetValue<string>() + ": " + row["detail"]!.GetValue<string>()).ToArray();
            Check.True(log.Any(row => row.StartsWith("owner: ", StringComparison.Ordinal) && row.Contains("webhook \"Alerts\" added", StringComparison.Ordinal))
                && log.Any(row => row.StartsWith("admin token: ", StringComparison.Ordinal) && row.Contains("\"Alerts (switched off)\" changed", StringComparison.Ordinal))
                && log.Any(row => row.StartsWith("owner: ", StringComparison.Ordinal) && row.Contains("\"Alerts\" deleted", StringComparison.Ordinal)), string.Join(" | ", log));
            Check.True(!log.Any(row => row.Contains("127.0.0.1", StringComparison.Ordinal)), "the log names the channel, never its address");
        }
        finally { await BackupTests.StopAsync(app); }
    }

    private static async Task KeyGate()
    {
        using var temp = new Sandbox();
        var app = await StartAsync(temp);
        try
        {
            var accounts = app.Runtime.Access!.Accounts;
            var owner = accounts.CreateOwner("owner", OwnerPassword);
            var helper = accounts.CreateUser("helper", HelperPassword, Role.Admin);
            var cron = accounts.CreateKey("cron", "script", Role.Admin);
            var reader = accounts.CreateKey("phone", "reader", Role.Reader);
            using var script = KeyClient(app, cron.Secret);
            using var ownerClient = app.Client(session: accounts.IssueSession(owner.Id));
            using var helperClient = app.Client(session: accounts.IssueSession(helper.Id));
            using var token = app.Client(token: Phase11WiringTests.AdminToken);
            Task<HttpResponseMessage> Make(HttpClient client, string name, string kind, string role = "admin") =>
                client.PostAsync("/api/v1/keys", JsonContent.Create(new JsonObject { ["name"] = name, ["kind"] = kind, ["role"] = role }));

            // The escalation: a script key with admin rights mints itself the permanent admin key, or cuts the others off.
            foreach (var kind in new[] { "admin", "script", "reader" })
            {
                var refused = await Make(script, "mine-" + kind, kind);
                Check.True(refused.StatusCode == HttpStatusCode.Forbidden && (await refused.Content.ReadAsStringAsync()).Contains("not with a key", StringComparison.Ordinal), kind + ": " + (int)refused.StatusCode);
            }
            Check.Equal(HttpStatusCode.Forbidden, (await script.DeleteAsync("/api/v1/keys/" + reader.Key.Id)).StatusCode);
            Check.True(accounts.Keys().Count(key => !key.Revoked) == 2, "nothing was made or revoked");

            // The shared reader token is a credential too: the settings route follows the same rule as the keys.
            async Task<HttpResponseMessage> ReaderToken(HttpClient client, string value) => await client.PutAsync("/api/v1/settings", JsonContent.Create(new JsonObject
                { ["revision"] = await Revision(client, "/api/v1/settings"), ["values"] = new JsonObject { ["AUTOSOURCARR_READER_API_TOKEN"] = value } }));
            var token403 = await ReaderToken(script, "reader-token-from-a-script-key-0001");
            Check.True(token403.StatusCode == HttpStatusCode.Forbidden && (await token403.Content.ReadAsStringAsync()).Contains("not a script key", StringComparison.Ordinal), "reader token by a script key: " + (int)token403.StatusCode);
            Check.Equal(HttpStatusCode.OK, (await ReaderToken(helperClient, "reader-token-from-an-admin-00001")).StatusCode);

            // An admin and the admin token: reader and script keys, not the permanent admin key.
            Check.Equal(HttpStatusCode.Created, (await Make(helperClient, "tablet", "reader", "reader")).StatusCode);
            Check.Equal(HttpStatusCode.Created, (await Make(token, "nightly", "script")).StatusCode);
            foreach (var client in new[] { helperClient, token })
            {
                var refused = await Make(client, "permanent", "admin");
                Check.True(refused.StatusCode == HttpStatusCode.Forbidden && (await refused.Content.ReadAsStringAsync()).Contains("Only the owner", StringComparison.Ordinal), "admin key: " + (int)refused.StatusCode);
            }
            var permanent = await BackupTests.Json(await Make(ownerClient, "permanent", "admin"), HttpStatusCode.Created);
            var permanentId = permanent["id"]!.GetValue<string>();
            // The permanent admin key has an admin's reach, and still makes and revokes no key.
            using (var adminKey = KeyClient(app, permanent["secret"]!.GetValue<string>()))
            {
                Check.Equal(HttpStatusCode.OK, (await adminKey.GetAsync("/api/v1/keys")).StatusCode);
                Check.Equal(HttpStatusCode.Forbidden, (await Make(adminKey, "child", "script")).StatusCode);
                Check.Equal(HttpStatusCode.Forbidden, (await adminKey.DeleteAsync("/api/v1/keys/" + cron.Key.Id)).StatusCode);
            }
            Check.Equal(HttpStatusCode.Forbidden, (await helperClient.DeleteAsync("/api/v1/keys/" + permanentId)).StatusCode);
            Check.Equal(HttpStatusCode.Forbidden, (await token.DeleteAsync("/api/v1/keys/" + permanentId)).StatusCode);
            Check.Equal(HttpStatusCode.OK, (await helperClient.DeleteAsync("/api/v1/keys/" + reader.Key.Id)).StatusCode);
            Check.Equal(HttpStatusCode.NotFound, (await helperClient.DeleteAsync("/api/v1/keys/" + reader.Key.Id)).StatusCode);

            // Held at its body while the admin account is removed: no key is made.
            var before = accounts.Keys().Count;
            var late = await Held(helperClient, HttpMethod.Post, "/api/v1/keys", new JsonObject { ["name"] = "late", ["kind"] = "script", ["role"] = "admin" }, () => accounts.DeleteUser(helper.Id));
            Check.Equal(HttpStatusCode.Forbidden, late.StatusCode);
            Check.Equal(before, accounts.Keys().Count);
            // The owner, held over a handover, makes no admin key.
            var second = accounts.CreateUser("second", HelperPassword, Role.Admin);
            Check.Equal(HttpStatusCode.OK, (await ownerClient.DeleteAsync("/api/v1/keys/" + permanentId)).StatusCode);
            var held = await Held(ownerClient, HttpMethod.Post, "/api/v1/keys", new JsonObject { ["name"] = "kept-back", ["kind"] = "admin" }, () =>
            {
                accounts.StartOwnerTransfer(owner.Id, second.Id, OwnerPassword, "");
                accounts.CompleteOwnerTransfer(second.Id, HelperPassword, "");
            });
            Check.Equal(HttpStatusCode.Forbidden, held.StatusCode);
            Check.True(!accounts.Keys().Any(key => key.Kind == "admin" && !key.Revoked), "the former owner left no admin key behind");
        }
        finally { await BackupTests.StopAsync(app); }
    }

    // ---- class C: a connection's secrets in a restore ---------------------------------------------------------------

    private static void ConnectionUnit()
    {
        using var temp = new Sandbox();
        var config = Path.Combine(temp.Path, "config"); Directory.CreateDirectory(config);
        var secrets = SettingsSecrets.Open(config, create: true);
        const string Live = "https://ntfy.example/live-topic", Theirs = "https://ntfy.example/backup-topic";
        string P(string id, string field, string value) => secrets.Protect("connections." + id + "." + field, value);
        string? Read(ConfigDocument document, string id, string field) =>
            document.Connections!.Single(row => row.Id == id).Secrets.TryGetValue(field, out var cipher) ? secrets.Unprotect("connections." + id + "." + field, cipher) : null;
        ConfigConnection Row(string id, string type, Dictionary<string, string> values, params (string Field, string Value)[] secret)
        {
            var row = new ConfigConnection { Id = id, Type = type, Label = id, Enabled = true };
            foreach (var (key, value) in values) row.Values[key] = value;
            foreach (var (field, value) in secret) row.Secrets[field] = P(id, field, value);
            return row;
        }
        static ConfigDocument Doc(params ConfigConnection[] rows) => new() { Connections = [.. rows] };
        JsonObject Payload(string id, string type, params (string Field, string Value)[] fields) => new()
        {
            ["connections"] = new JsonObject { [id] = new JsonObject { ["type"] = type, ["fields"] = new JsonObject(fields.Select(field => KeyValuePair.Create(field.Field, (JsonNode?)field.Value))) } },
        };
        Dictionary<string, string> Header() => new(StringComparer.Ordinal) { ["header_name"] = "X-Key" };
        (ConfigDocument Document, IReadOnlyList<string> Restored, List<string> Differs) Apply(ConfigDocument live, ConfigDocument backup, JsonObject payload, params string[] chosen)
        {
            var merged = BackupSettings.Merge(backup, live).Document; var differs = new List<string>();
            return (merged, BackupSecrets.ApplySettings(payload, merged, backup, secrets, takeAccounts: false, chosen, differs), differs);
        }
        ConfigDocument LiveHook() => Doc(Row("hook", "webhook", Header(), ("url", Live), ("header_value", "live-header"), ("signing_secret", "live-signing")));
        var backupHook = Doc(Row("hook", "webhook", Header()));
        var theirs = Payload("hook", "webhook", ("url", Theirs), ("header_value", "backup-header"));

        // The addresses differ. Nothing ticked: the connection keeps its own address and all its own secrets; everything is listed.
        var kept = Apply(LiveHook(), backupHook, theirs);
        Check.True(kept.Restored.Count == 0 && kept.Differs.Order().SequenceEqual(new[] { "connections.hook.header_value", "connections.hook.url" }), string.Join(",", kept.Differs));
        Check.True(Read(kept.Document, "hook", "url") == Live && Read(kept.Document, "hook", "header_value") == "live-header" && Read(kept.Document, "hook", "signing_secret") == "live-signing", "untouched");
        // Only the header value ticked: the backup's header value must not go to this instance's address.
        var header = Apply(LiveHook(), backupHook, theirs, "connections.hook.header_value");
        Check.True(header.Restored.Count == 0 && Read(header.Document, "hook", "url") == Live && Read(header.Document, "hook", "header_value") == "live-header", "a backup's header value is never put on another address");
        // The address ticked: the backup's address with the backup's own header value; this instance's signing secret is dropped.
        var moved = Apply(LiveHook(), backupHook, theirs, "connections.hook.url");
        Check.True(moved.Restored.Order().SequenceEqual(new[] { "connections.hook.header_value", "connections.hook.url" }), string.Join(",", moved.Restored));
        Check.True(Read(moved.Document, "hook", "url") == Theirs && Read(moved.Document, "hook", "header_value") == "backup-header" && Read(moved.Document, "hook", "signing_secret") is null,
            "the backup's address never keeps this instance's signing secret");
        // This instance has no header value, the backup has one, the addresses differ: it does not arrive unasked.
        var bare = Apply(Doc(Row("hook", "webhook", Header(), ("url", Live))), backupHook, theirs);
        Check.True(bare.Restored.Count == 0 && Read(bare.Document, "hook", "header_value") is null && bare.Differs.Contains("connections.hook.header_value"), "a missing secret is not filled in for another address");
        // The backup has no address (it could not be read when the backup was made): its other secrets stay out.
        var blind = Apply(LiveHook(), backupHook, Payload("hook", "webhook", ("header_value", "backup-header")), "connections.hook.header_value");
        Check.True(blind.Restored.Count == 0 && Read(blind.Document, "hook", "header_value") == "live-header", "secrets of an unknown destination stay out");

        // The same address: each other secret on its own, as before.
        var same = Payload("hook", "webhook", ("url", Live), ("header_value", "backup-header"));
        var untouched = Apply(LiveHook(), backupHook, same);
        Check.True(untouched.Restored.SequenceEqual(new[] { "connections.hook.url" }) && untouched.Differs.SequenceEqual(new[] { "connections.hook.header_value" }) && Read(untouched.Document, "hook", "header_value") == "live-header", string.Join(",", untouched.Differs));
        var ticked = Apply(LiveHook(), backupHook, same, "connections.hook.header_value");
        Check.True(Read(ticked.Document, "hook", "header_value") == "backup-header" && Read(ticked.Document, "hook", "signing_secret") == "live-signing", "the same destination keeps what was not in the backup");

        // A new machine (no secrets here): the backup's connection comes whole.
        var fresh = Apply(Doc(), backupHook, theirs);
        Check.True(fresh.Differs.Count == 0 && Read(fresh.Document, "hook", "url") == Theirs && Read(fresh.Document, "hook", "header_value") == "backup-header", "a new machine gets the whole connection");

        // A backup of a version that kept the address as a plain value: a different destination for this instance's
        // secrets, whatever it says (config.key is not read to compare). The backup's address, without the live secrets.
        var plain = Header(); plain["url"] = Live;
        var old = Doc(Row("hook", "webhook", plain));
        var merged = BackupSettings.Merge(old, LiveHook());
        var row = merged.Document.Connections!.Single();
        Check.True(row.Secrets.Count == 0 && row.Values["url"] == Live && merged.MissingSecrets.Contains("connections.hook.header_value") && merged.MissingSecrets.Contains("connections.hook.url"), "a plain address in the backup drops this instance's secrets of that connection");
        var withPart = Apply(LiveHook(), old, Payload("hook", "webhook", ("header_value", "backup-header")));
        Check.True(Read(withPart.Document, "hook", "header_value") == "backup-header" && Read(withPart.Document, "hook", "signing_secret") is null, "the backup's plain address takes the backup's header value");

        // Mail: the destination is plain. Another host drops the password here (Merge) and takes the backup's; the same host asks.
        Dictionary<string, string> Mail(string host) => new(StringComparer.Ordinal) { ["host"] = host, ["port"] = "587", ["security"] = "starttls", ["from"] = "a@example.org", ["to"] = "b@example.org" };
        var otherHost = Apply(Doc(Row("mail", "email", Mail("smtp.live.example"), ("password", "live-password"))), Doc(Row("mail", "email", Mail("smtp.backup.example"))), Payload("mail", "email", ("password", "backup-password")));
        Check.True(Read(otherHost.Document, "mail", "password") == "backup-password" && otherHost.Document.Connections!.Single().Values["host"] == "smtp.backup.example", "the backup's host with the backup's password");
        var sameHost = Apply(Doc(Row("mail", "email", Mail("smtp.live.example"), ("password", "live-password"))), Doc(Row("mail", "email", Mail("smtp.live.example"))), Payload("mail", "email", ("password", "backup-password")));
        Check.True(Read(sameHost.Document, "mail", "password") == "live-password" && sameHost.Differs.SequenceEqual(new[] { "connections.mail.password" }), "the same host: a replaced password comes back only when ticked");

        // A type this build does not know: any secret could be the address, so all of them or none.
        var unknownLive = Doc(Row("next", "future-type", new(), ("token", "live-token"), ("endpoint", "live-endpoint")));
        var unknownBackup = Doc(Row("next", "future-type", new()));
        var part = Apply(unknownLive, unknownBackup, Payload("next", "future-type", ("token", "backup-token"), ("endpoint", "backup-endpoint")), "connections.next.token");
        Check.True(part.Restored.Count == 0 && Read(part.Document, "next", "token") == "live-token" && part.Differs.Count == 2, "half a unit is not restored");
        var whole = Apply(Doc(Row("next", "future-type", new(), ("token", "live-token"), ("endpoint", "live-endpoint"))), unknownBackup,
            Payload("next", "future-type", ("token", "backup-token"), ("endpoint", "backup-endpoint")), "connections.next.token", "connections.next.endpoint");
        Check.True(Read(whole.Document, "next", "token") == "backup-token" && Read(whole.Document, "next", "endpoint") == "backup-endpoint", "the whole unit, when all of it was chosen");
    }

    /// <summary>A "mail server" inside the network must not be readable through the failure text (test result, notification history).</summary>
    private static void MailSaysNothing()
    {
        const string Words = "internal-secret-banner";
        string Failure(string security, params string[] answers)
        {
            using var listener = new System.Net.Sockets.TcpListener(IPAddress.Loopback, 0);
            listener.Start();
            var served = Task.Run(async () =>
            {
                try
                {
                    using var client = await listener.AcceptTcpClientAsync();
                    var stream = client.GetStream();
                    using var reader = new StreamReader(stream, Encoding.Latin1);
                    foreach (var answer in answers)
                    {
                        await stream.WriteAsync(Encoding.ASCII.GetBytes(answer + "\r\n"));
                        if (await reader.ReadLineAsync() is null) break;
                    }
                }
                catch (Exception error) when (error is IOException or System.Net.Sockets.SocketException or ObjectDisposedException) { _ = error; }
            });
            var connection = new AutoSourcarr.Core.Connections.ConnectionConfig("mail", AutoSourcarr.Core.Notifications.EmailNotifier.Type, "Mail", true, new Dictionary<string, string>(StringComparer.Ordinal)
            {
                ["host"] = "127.0.0.1", ["port"] = ((IPEndPoint)listener.LocalEndpoint).Port.ToString(System.Globalization.CultureInfo.InvariantCulture), ["security"] = security,
                ["from"] = "app@example.org", ["to"] = "owner@example.org",
            });
            using var limit = new CancellationTokenSource(TimeSpan.FromSeconds(20));
            var result = AutoSourcarr.Core.Notifications.EmailNotifier.TestAsync(connection, limit.Token).GetAwaiter().GetResult();
            listener.Stop();
            Check.True(!result.Ok, "the test fails: " + result.Message);
            return result.Message;
        }
        foreach (var failure in new[]
        {
            Failure("none", "554 " + Words + " go away"),                                  // refused at the greeting
            Failure("starttls", "220 " + Words + " ESMTP", "250 " + Words),                // no STARTTLS offered
            Failure("none", "220 " + Words + " ESMTP", "500 " + Words, "500 " + Words),    // answers nothing useful
            Failure("none", Words + " this is not SMTP at all"),
        })
            Check.True(failure.Length > 0 && !failure.Contains(Words, StringComparison.Ordinal) && !failure.Contains("go away", StringComparison.Ordinal), failure);
    }

    // ---- finding 5: the handover and the backup recovery codes ----------------------------------------------------

    private static void RotationInCommit()
    {
        using var temp = new Sandbox();
        var config = Path.Combine(temp.Path, "config");
        var accounts = new AccountStore(config);
        var owner = accounts.CreateOwner("owner", OwnerPassword);
        var helper = accounts.CreateUser("helper", HelperPassword, Role.Admin);
        var before = BackupSecrets.Iterations;
        BackupSecrets.Iterations = 1000;
        try
        {
            var codes = new RecoveryCodes(config);
            var old = codes.Generate()[0];
            var replaced = 0; codes.Replaced += () => replaced++;
            Role RoleOf(string id) => accounts.Accounts().Single(account => account.Id == id).Role;

            // The codes cannot be saved: the handover is refused, the old owner is still the owner and the handover still waits.
            accounts.StartOwnerTransfer(owner.Id, helper.Id, OwnerPassword, "");
            var prepared = 0;
            string Refusal(Func<RecoveryCodeRotation?> rotation)
            {
                try { accounts.CompleteOwnerTransfer(helper.Id, HelperPassword, "", out _, null, false, rotation); return ""; }
                catch (AccountException error) { return error.Message; }
            }
            var failed = Refusal(() => { prepared++; var real = codes.PrepareRotation()!; return new(() => throw new IOException("disk full"), real.After); });
            Check.True(failed.Contains("could not be replaced", StringComparison.Ordinal) && failed.Contains("Nothing changed", StringComparison.Ordinal), failed);
            Check.True(RoleOf(owner.Id) == Role.Owner && RoleOf(helper.Id) == Role.Admin && accounts.PendingOwnerTransfer() is not null && codes.Verify(old) && replaced == 0, "nothing changed when the codes could not be saved");
            // Preparing fails (a damaged recovery-codes.json): the same.
            var file = Path.Combine(config, "accounts", "recovery-codes.json"); var good = File.ReadAllBytes(file);
            File.WriteAllText(file, "{ damaged");
            var damaged = Refusal(() => codes.PrepareRotation());
            Check.True(damaged.Contains("could not be replaced", StringComparison.Ordinal) && RoleOf(owner.Id) == Role.Owner, damaged);
            File.WriteAllBytes(file, good);
            // A wrong password prepares codes and saves none.
            var wrong = "";
            try { accounts.CompleteOwnerTransfer(helper.Id, "not-the-password", "", out _, null, false, () => codes.PrepareRotation()); }
            catch (AccountException error) { wrong = error.Message; }
            Check.True(wrong.Length > 0 && codes.Verify(old) && RoleOf(owner.Id) == Role.Owner && replaced == 0, "a wrong password replaces no codes");
            // Nothing to replace (the preparation answers null): the handover is made.
            prepared = 0;
            Check.True(Refusal(() => { prepared++; return null; }).Length == 0 && prepared == 1 && RoleOf(helper.Id) == Role.Owner, "with no codes to replace the handover is made");

            // The real order: the codes are saved while the old owner is still the owner; the roles follow; then the rest.
            accounts.StartOwnerTransfer(helper.Id, owner.Id, HelperPassword, "");
            var roleAtCommit = Role.None; var oldWorkedAtCommit = true;
            // Somebody else than the chosen admin prepares nothing at all.
            var stranger = accounts.CreateUser("stranger", "stranger-password-1", Role.Admin);
            prepared = 0;
            try { accounts.CompleteOwnerTransfer(stranger.Id, "stranger-password-1", "", out _, null, false, () => { prepared++; return codes.PrepareRotation(); }); } catch (AccountException) { }
            Check.Equal(0, prepared);
            accounts.StartOwnerTransfer(helper.Id, owner.Id, HelperPassword, "");
            accounts.CompleteOwnerTransfer(owner.Id, OwnerPassword, "", out _, null, false, () =>
            {
                var real = codes.PrepareRotation()!;
                return new(() => { real.Commit(); roleAtCommit = RoleOf(helper.Id); oldWorkedAtCommit = codes.Verify(old); }, real.After);
            });
            Check.True(roleAtCommit == Role.Owner && !oldWorkedAtCommit, "the old codes were replaced before the roles were written");
            Check.True(RoleOf(owner.Id) == Role.Owner && !codes.Verify(old) && replaced == 1, "the handover was made with new codes, and the kept backups are wrapped again after it");
        }
        finally { BackupSecrets.Iterations = before; }
    }
}

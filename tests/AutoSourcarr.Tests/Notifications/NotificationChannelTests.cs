using System.Net;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json.Nodes;
using AutoSourcarr.Api.Endpoints;
using AutoSourcarr.Api.Security;
using AutoSourcarr.Core.Accounts;
using AutoSourcarr.Core.Connections;
using AutoSourcarr.Core.Connections.Types;
using AutoSourcarr.Core.Diagnostics;
using AutoSourcarr.Core.Jobs;
using AutoSourcarr.Core.Notifications;
using AutoSourcarr.Core.Privacy;
using AutoSourcarr.Core.Settings;
using AutoSourcarr.Core.Sources;
using AutoSourcarr.Tests.Connections;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;

namespace AutoSourcarr.Tests.Notifications;

/// <summary>
/// 0.6.1 (SET-11): the three channels against a stub HTTP handler and a stub SMTP listener on loopback, the event
/// sources, and the /api/v1/notifications routes. No real Discord, webhook receiver or mail account is contacted.
/// </summary>
public static class NotificationChannelTests
{
    private const string DiscordSecret = "discord-sentinel-token-1234", HeaderSecret = "header-sentinel-value-5678",
        SigningSecret = "signing-sentinel-secret-9012", MailSecret = "mail-sentinel-password-3456";

    private sealed record Seen(string Method, string Url, Dictionary<string, string> Headers, byte[] Body);

    private static NotificationMessage Message(string kind = NotificationKinds.TaskFailed, bool urgent = false, int count = 1)
    {
        var at = new DateTimeOffset(2026, 12, 24, 12, 0, 0, TimeSpan.Zero);
        return new("message-1", [new(kind, "A task failed", "Library scan (library-scan): the disk is full @everyone", urgent, count, at, at.AddMinutes(4))], at.AddMinutes(5));
    }

    private static ConnectionConfig Connection(string type, params (string Key, string Value)[] values) =>
        new("c-" + type, type, "My " + type, true, values.ToDictionary(pair => pair.Key, pair => pair.Value, StringComparer.Ordinal));

    private static StubHandler Stub(List<Seen> seen, Func<int, HttpResponseMessage> answer) => new(request =>
    {
        var headers = request.Headers.Concat(request.Content?.Headers ?? Enumerable.Empty<KeyValuePair<string, IEnumerable<string>>>())
            .ToDictionary(pair => pair.Key, pair => string.Join(",", pair.Value), StringComparer.OrdinalIgnoreCase);
        var body = request.Content?.ReadAsByteArrayAsync().GetAwaiter().GetResult() ?? [];
        lock (seen) { seen.Add(new(request.Method.Method, request.RequestUri!.ToString(), headers, body)); return answer(seen.Count); }
    });

    private static T Wait<T>(Task<T> task) { Check.True(task.Wait(TimeSpan.FromSeconds(30)), "finished in time"); return task.Result; }

    public static void Register(TestSuite suite)
    {
        suite.Add("notification discord: posts an embed without mentions; 429 honours Retry-After (header or body); a redirect is never followed", () =>
        {
            var seen = new List<Seen>();
            var connection = Connection(DiscordNotifier.Type, (DiscordNotifier.UrlField, "http://127.0.0.1:9/api/webhooks/1/" + DiscordSecret));
            var sent = Wait(DiscordNotifier.SendAsync(connection, Message(urgent: true, count: 3), Stub(seen, _ => new(HttpStatusCode.NoContent)), CancellationToken.None));
            Check.True(sent.Ok, sent.Error);
            Check.Equal("POST", seen[0].Method);
            Check.True(seen[0].Headers["User-Agent"].Contains("notifications; self-hosted", StringComparison.Ordinal), seen[0].Headers["User-Agent"]);
            var body = JsonNode.Parse(seen[0].Body)!.AsObject();
            Check.Equal(0, body["allowed_mentions"]!["parse"]!.AsArray().Count);
            var embed = body["embeds"]!.AsArray().Single()!;
            Check.Equal("A task failed (3 times)", embed["title"]!.GetValue<string>());
            Check.True(embed["description"]!.GetValue<string>().Contains("Happened 3 times between 2026-12-24 12:00 UTC and 2026-12-24 12:04 UTC.", StringComparison.Ordinal), embed["description"]!.GetValue<string>());

            var limited = Wait(DiscordNotifier.SendAsync(connection, Message(), Stub(seen, _ =>
            {
                var response = new HttpResponseMessage(HttpStatusCode.TooManyRequests);
                response.Headers.TryAddWithoutValidation("Retry-After", "7");
                return response;
            }), CancellationToken.None));
            Check.True(!limited.Ok && !limited.Permanent, "retried later");
            Check.Equal(TimeSpan.FromSeconds(7), limited.RetryAfter!.Value);
            var inBody = Wait(DiscordNotifier.SendAsync(connection, Message(), Stub(seen, _ => ConnectionStoreTests.Json(HttpStatusCode.TooManyRequests, """{"message":"You are being rate limited.","retry_after":2.5,"global":false}""")), CancellationToken.None));
            Check.Equal(TimeSpan.FromSeconds(2.5), inBody.RetryAfter!.Value);

            var redirect = Wait(DiscordNotifier.SendAsync(connection, Message(), Stub(seen, _ =>
            {
                var response = new HttpResponseMessage(HttpStatusCode.Found);
                response.Headers.Location = new Uri("http://elsewhere.example/steal");
                return response;
            }), CancellationToken.None));
            Check.True(!redirect.Ok && redirect.Permanent && redirect.Error.Contains("never followed", StringComparison.Ordinal), redirect.Error);
            Check.True(seen.All(request => request.Url.StartsWith("http://127.0.0.1:9/", StringComparison.Ordinal)), "only the configured host was asked");
            var gone = Wait(DiscordNotifier.SendAsync(connection, Message(), Stub(seen, _ => new(HttpStatusCode.NotFound)), CancellationToken.None));
            Check.True(!gone.Ok && gone.Permanent, "a deleted webhook is not retried");
            var bad = Wait(DiscordNotifier.SendAsync(Connection(DiscordNotifier.Type, (DiscordNotifier.UrlField, "http://user:pw@host/x")), Message(), Stub(seen, _ => new(HttpStatusCode.OK)), CancellationToken.None));
            Check.True(!bad.Ok && bad.Permanent, "an address with a user name is refused");
        });

        suite.Add("notification discord: the hub waits the time a 429 names before the next attempt", () =>
        {
            using var rig = new NotificationHubTests.Rig();
            var seen = new List<Seen>();
            var connection = Connection(DiscordNotifier.Type, (DiscordNotifier.UrlField, "http://127.0.0.1:9/api/webhooks/1/" + DiscordSecret));
            var hub = rig.Hub([.. ConnectionNotificationChannel.All(type => type == DiscordNotifier.Type ? [connection] : [], () => Stub(seen, call =>
            {
                var response = new HttpResponseMessage(call == 1 ? HttpStatusCode.TooManyRequests : HttpStatusCode.NoContent);
                if (call == 1) response.Headers.TryAddWithoutValidation("Retry-After", "7");
                return response;
            }))]);
            hub.Raise(NotificationKinds.LoginBurst, "Many failed sign-ins");
            NotificationHubTests.Run(hub.ProcessAsync());
            Check.Equal(1, seen.Count);
            rig.Now += TimeSpan.FromSeconds(6);
            NotificationHubTests.Run(hub.ProcessAsync());
            Check.Equal(1, seen.Count);
            rig.Now += TimeSpan.FromSeconds(1);
            NotificationHubTests.Run(hub.ProcessAsync());
            Check.Equal(2, seen.Count);
            Check.Equal("sent", hub.History(null)[0]!["status"]!.GetValue<string>());
            Check.Equal("My discord", hub.History(null)[0]!["channel"]!.GetValue<string>());
        });

        suite.Add("notification webhook: stable JSON body, the secret header, and a signature that verifies", () =>
        {
            var seen = new List<Seen>();
            var connection = Connection(WebhookNotifier.Type, (WebhookNotifier.UrlField, "http://192.168.1.20:8080/hook"),
                (WebhookNotifier.HeaderNameField, "X-Api-Key"), (WebhookNotifier.HeaderValueField, HeaderSecret), (WebhookNotifier.SigningSecretField, SigningSecret));
            var sent = Wait(WebhookNotifier.SendAsync(connection, Message(count: 30), Stub(seen, _ => new(HttpStatusCode.OK)), CancellationToken.None));
            Check.True(sent.Ok, sent.Error);
            var request = seen.Single();
            Check.Equal("http://192.168.1.20:8080/hook", request.Url); // a private address is the owner's choice
            Check.Equal(HeaderSecret, request.Headers["X-Api-Key"]);
            Check.Equal("task-failed", request.Headers[WebhookNotifier.EventHeader]);
            Check.True(request.Headers["Content-Type"].StartsWith("application/json", StringComparison.Ordinal), request.Headers["Content-Type"]);
            var expected = "sha256=" + Convert.ToHexStringLower(HMACSHA256.HashData(Encoding.UTF8.GetBytes(SigningSecret), request.Body));
            Check.Equal(expected, request.Headers[WebhookNotifier.SignatureHeader]);
            var body = JsonNode.Parse(request.Body)!.AsObject();
            Check.Equal("app,format,id,test,kind,title,text,urgent,sent_at,items", string.Join(',', body.Select(pair => pair.Key)));
            Check.Equal("AutoSourcarr", body["app"]!.GetValue<string>());
            Check.Equal(1, body["format"]!.GetValue<int>());
            Check.Equal(false, body["test"]!.GetValue<bool>());
            var item = body["items"]!.AsArray().Single()!.AsObject();
            Check.Equal("kind,title,text,urgent,count,first_at,last_at", string.Join(',', item.Select(pair => pair.Key)));
            Check.Equal(30, item["count"]!.GetValue<int>());
            Check.Equal("2026-12-24T12:00:00.0000000+00:00", item["first_at"]!.GetValue<string>());
            Check.True(!Encoding.UTF8.GetString(request.Body).Contains(SigningSecret, StringComparison.Ordinal), "the signing secret is not in the body");

            var plain = Connection(WebhookNotifier.Type, (WebhookNotifier.UrlField, "https://hooks.example/x"));
            Wait(WebhookNotifier.SendAsync(plain, Message(), Stub(seen, _ => new(HttpStatusCode.Accepted)), CancellationToken.None));
            Check.True(!seen[1].Headers.ContainsKey(WebhookNotifier.SignatureHeader) && !seen[1].Headers.ContainsKey("X-Api-Key"), "no secret, no headers");
            var failing = Wait(WebhookNotifier.SendAsync(plain, Message(), Stub(seen, _ => new(HttpStatusCode.BadGateway)), CancellationToken.None));
            Check.True(!failing.Ok && !failing.Permanent, "a 502 is retried");
            var header = Connection(WebhookNotifier.Type, (WebhookNotifier.UrlField, "https://hooks.example/x"), (WebhookNotifier.HeaderNameField, "Host"), (WebhookNotifier.HeaderValueField, "x"));
            Check.True(WebhookNotifier.Problem(header) is not null, "a header that redirects the request is refused");
        });

        suite.Add("notification email: a message reaches the stub SMTP server; STARTTLS never falls back to plain text; a wrong password is said plainly", () =>
        {
            using var smtp = new StubSmtpServer("mailer", MailSecret);
            ConnectionConfig Mail(string security, string password) => Connection(EmailNotifier.Type, (EmailNotifier.HostField, "127.0.0.1"),
                (EmailNotifier.PortField, smtp.Port.ToString(System.Globalization.CultureInfo.InvariantCulture)), (EmailNotifier.SecurityField, security),
                (EmailNotifier.UserField, "mailer"), (EmailNotifier.PasswordField, password), (EmailNotifier.FromField, "AutoSourcarr <app@example.org>"),
                (EmailNotifier.ToField, "owner@example.org, second@example.org"));
            var sent = Wait(EmailNotifier.SendAsync(Mail("none", MailSecret), Message(urgent: true), CancellationToken.None));
            Check.True(sent.Ok, sent.Error);
            var mail = smtp.Messages.Single();
            Check.True(mail.Contains("Subject: [AutoSourcarr] Urgent: A task failed", StringComparison.Ordinal), mail);
            Check.True(mail.Contains("the disk is full", StringComparison.Ordinal) && mail.Contains("owner@example.org", StringComparison.Ordinal), mail);
            Check.Equal(2, smtp.Commands.Count(line => line.StartsWith("RCPT TO:", StringComparison.OrdinalIgnoreCase)));
            Check.True(!mail.Contains(MailSecret, StringComparison.Ordinal), "the password is not in the mail");

            smtp.Commands.Clear();
            var refused = Wait(EmailNotifier.SendAsync(Mail("starttls", MailSecret), Message(), CancellationToken.None));
            Check.True(!refused.Ok, "the stub offers no STARTTLS");
            Check.True(!smtp.Commands.Any(line => line.StartsWith("AUTH", StringComparison.OrdinalIgnoreCase) || line.StartsWith("MAIL", StringComparison.OrdinalIgnoreCase)), "no sign-in and no mail in plain text: " + string.Join(" / ", smtp.Commands));
            Check.Equal(1, smtp.Messages.Count);

            var wrong = Wait(EmailNotifier.SendAsync(Mail("none", "not-the-password"), Message(), CancellationToken.None));
            Check.True(!wrong.Ok && wrong.Permanent && wrong.Error.Contains("refused the user name or password", StringComparison.Ordinal), wrong.Error);
            var address = Wait(EmailNotifier.SendAsync(Connection(EmailNotifier.Type, (EmailNotifier.HostField, "127.0.0.1"), (EmailNotifier.FromField, "not an address"), (EmailNotifier.ToField, "")), Message(), CancellationToken.None));
            Check.True(!address.Ok && address.Permanent, "addresses are checked before connecting");
        });

        suite.Add("notification connection types: Discord, webhook and email are in the registry and each passes Test against its stub", () =>
        {
            using var temp = new Sandbox();
            using var smtp = new StubSmtpServer("mailer", MailSecret);
            var seen = new List<Seen>();
            var privacy = new SupportPrivacy();
            Check.Equal("discord,webhook,email", string.Join(',', IntegrationConnectionTypes.All.Where(type => NotificationConnectionTypes.IsNotification(type.Type)).Select(type => type.Type)));
            var store = new ConnectionStore(temp.Path, new ConnectionTypes(IntegrationConnectionTypes.All), Path.Combine(temp.Path, "data"), registerSecrets: privacy.Register,
                handlerFactory: () => Stub(seen, _ => ConnectionStoreTests.Json(HttpStatusCode.OK, """{"id":"1","name":"Captain Hook","channel_id":"2"}""")));
            string Add(string type, JsonObject values) => store.Add(store.Revision(), type, "My " + type, true, values).Connection!.Id;
            var discord = Add("discord", new JsonObject { ["webhook_url"] = "http://127.0.0.1:9/api/webhooks/1/" + DiscordSecret });
            var webhook = Add("webhook", new JsonObject { ["url"] = "http://ntfy.lan/autosourcarr", ["header_name"] = "Authorization", ["header_value"] = HeaderSecret, ["signing_secret"] = SigningSecret });
            var email = Add("email", new JsonObject
            {
                ["host"] = "127.0.0.1", ["port"] = smtp.Port.ToString(System.Globalization.CultureInfo.InvariantCulture), ["security"] = "none", ["user"] = "mailer",
                ["password"] = MailSecret, ["from"] = "app@example.org", ["to"] = "owner@example.org",
            });

            // 0.6.1: the mail host, port and security mode decide where the saved password goes. Changing one of them
            // drops a password that was not sent again; changing something else keeps it.
            var moved = Add("email", new JsonObject { ["host"] = "mail.example.org", ["port"] = "587", ["security"] = "starttls", ["user"] = "mailer", ["password"] = MailSecret, ["from"] = "app@example.org", ["to"] = "owner@example.org" });
            store.Update(moved, store.Revision(), null, null, new JsonObject { ["to"] = "other@example.org", ["password"] = new JsonObject { ["set"] = true } });
            Check.Equal(MailSecret, store.Find(moved)!.Value("password"));
            foreach (var (key, value) in new[] { ("host", "mail.attacker.example"), ("port", "2525"), ("security", "none") })
            {
                var probe = Add("email", new JsonObject { ["host"] = "mail.example.org", ["port"] = "587", ["security"] = "starttls", ["user"] = "mailer", ["password"] = MailSecret, ["from"] = "app@example.org", ["to"] = "owner@example.org" });
                store.Update(probe, store.Revision(), null, null, new JsonObject { [key] = value, ["password"] = new JsonObject { ["set"] = true } });
                Check.Equal("", store.Find(probe)!.Value("password"));
                store.Delete(probe, store.Revision());
            }
            store.Delete(moved, store.Revision());

            var first = Wait(store.TestAsync(discord, CancellationToken.None));
            Check.True(first.Ok && !first.Message.Contains("Captain Hook", StringComparison.Ordinal) && first.Message.Contains("answers like a Discord webhook", StringComparison.Ordinal), first.Message); // 0.6.1 (audit s40): nothing the other side said is quoted
            Check.Equal("GET", seen.Single().Method); // reading the webhook posts nothing
            var second = Wait(store.TestAsync(webhook, CancellationToken.None));
            Check.True(second.Ok && second.Message.Contains("signed", StringComparison.Ordinal), second.Message);
            Check.Equal(true, JsonNode.Parse(seen[1].Body)!["test"]!.GetValue<bool>());
            Check.Equal(HeaderSecret, seen[1].Headers["Authorization"]);
            var third = Wait(store.TestAsync(email, CancellationToken.None));
            Check.True(third.Ok && third.Message.Contains("accepted the sign-in", StringComparison.Ordinal), third.Message);
            Check.Equal(0, smtp.Messages.Count); // the mail test signs in and leaves

            // Secrets: encrypted on disk, markers in the listing, and known to the scrubber.
            Check.Equal(3, ConnectionNotificationChannel.All(store.Enabled, registerSecrets: privacy.Register).Sum(channel => channel.Targets().Count));
            var listing = ConnectionsV1Endpoints.Listing(store).ToJsonString();
            var config = File.ReadAllText(Path.Combine(temp.Path, ConfigStore.FileName));
            foreach (var secret in new[] { DiscordSecret, HeaderSecret, SigningSecret, MailSecret })
            {
                Check.True(!listing.Contains(secret, StringComparison.Ordinal), "not in the listing: " + secret);
                Check.True(!config.Contains(secret, StringComparison.Ordinal), "encrypted in config.json: " + secret);
                Check.True(!privacy.Text("leak " + secret).Contains(secret, StringComparison.Ordinal), "scrubbed: " + secret);
            }
        });

        suite.Add("notification sources: a failed task, a failed restore, a login burst and a paused source raise; a cancelled task, a local deferral or timeout and a locked chapter raise nothing", () =>
        {
            using var rig = new NotificationHubTests.Rig();
            rig.Options = rig.Options with { GroupWindow = TimeSpan.FromSeconds(10) };
            var channel = new FakeChannel("fake", "c1");
            var hub = rig.Hub(channel);
            foreach (var kind in NotificationKinds.All) NotificationHubTests.Choose(hub, NotificationHub.DefaultUser, kind.Id, "c1");
            var tasks = new TaskRegistry();
            var errors = new ErrorRegistry(RuntimeIdentity.Create("test"), rig.Privacy);
            var results = new SourceResultTracker(() => new AutoSourcarrSettings());
            var events = new EventStream();
            var pump = new NotificationEventPump(events)
                .On("tasks", NotificationSources.Tasks(hub, tasks, DateTimeOffset.UtcNow.AddMinutes(-1)))
                .On("errors", NotificationSources.Errors(hub, errors))
                .On("source-health", NotificationSources.Sources(hub, results, id => id == "42" ? "MangaSite" : null))
                .On("backups", NotificationSources.Backups(hub, "0.6.1"))
                .On("repairs", NotificationSources.Repairs(hub, package => package == "pkg.moved"
                    ? new JsonObject { ["needs_confirmation"] = true, ["proposed_new_host"] = "new.example" } : new JsonObject { ["needs_confirmation"] = false }));

            void Fail(string name, string error, string kind = "") => tasks.Fail(tasks.Create(name, kind: kind), error);
            Fail("Library scan", "The disk is full", "library-scan");
            tasks.Cancel(tasks.Create("Cancelled import"));
            Fail("Deferred search", "MangaSite: capacity busy, request deferred before upstream");
            Fail("Locked download", "MangaSite: " + SourceFailures.LockedMarker);
            Fail("Restore at start", "The backup file is damaged", "instance-restore");
            Fail("Update rolled back", "Migration 2026 failed", "instance-rollback");
            Fail("Scheduled backup", "No space left", "instance-backup");
            tasks.Complete(tasks.Create("Restore at start", kind: "instance-restore"), "Restored the backup of 2026-12-20.");
            tasks.Complete(tasks.Create("Plain success"));
            tasks.Create("Still waiting", activity: "waiting"); // a deferred task that waits is not a failure
            tasks.Restore([new TaskRecord { Id = "old-failure", Name = "Old", State = "failed", Error = "from last week", FinishedAt = "2026-01-01T00:00:00Z", UpdatedAt = "2026-01-01T00:00:00Z" },
                new TaskRecord { Id = "was-running", Name = "Interrupted", State = "running" }]);

            errors.Record("Security", "Many failed sign-ins in a short time.", "failed-login-burst", severity: "warning");
            errors.Record("Sources", "MangaSite: This extension needs a newer AutoSourcarr (API 1.6).", "ext-1");
            errors.Record("Sources", "An ordinary error", "other");

            // Hard rule 3: local timeouts, deferrals and locked chapters never pause a source, so they raise nothing.
            for (var index = 0; index < 10; index++)
            {
                results.Record("7", new TimeoutException("local timeout"));
                results.Record("7", new SourceWorkDeferredException("capacity busy"));
                results.Record("7", new ChapterLockedException("LockedSite"));
            }
            results.Record("42", new HttpRequestException("HTTP 403 Forbidden", null, HttpStatusCode.Forbidden));
            Check.True(results.Paused("42") && !results.Paused("7"), "only the real outage pauses");

            pump.Dispatch(null); // look at everything once
            pump.Dispatch(null); // and nothing is reported twice
            pump.Dispatch(new AppEvent(1, "backups", "", new JsonObject { ["change"] = "updated" }));
            pump.Dispatch(new AppEvent(2, "backups", "", new JsonObject { ["change"] = "created" }));
            pump.Dispatch(new AppEvent(3, "repairs", "", new JsonObject { ["change"] = "report", ["packages"] = new JsonArray("pkg.moved", "pkg.fine") }));
            pump.Dispatch(new AppEvent(4, "repairs", "", new JsonObject { ["change"] = "report", ["packages"] = new JsonArray("pkg.moved") }));
            rig.Now += TimeSpan.FromSeconds(10);
            NotificationHubTests.Run(hub.ProcessAsync());
            var raised = channel.Sent.SelectMany(row => row.Message.Items).Select(item => item.Kind + "=" + item.Text + (item.Count > 1 ? " x" + item.Count : "")).Order(StringComparer.Ordinal).ToArray();
            Check.Equal(string.Join('\n',
                "backup-failed=Scheduled backup: No space left",
                "extension-incompatible=MangaSite: This extension needs a newer AutoSourcarr (API 1.6).",
                "login-burst=Many failed sign-ins in a short time.",
                "repair-proposal=pkg.moved: a new address (new.example) was found and waits for your confirmation under Tasks, Repairs.",
                "restore-failed=The backup file is damaged",
                "restore-finished=Restored the backup of 2026-12-20.",
                "source-attention=MangaSite is paused: MangaSite denied access. Inspect this source in WebView; a WAF or access restriction may require manual action.",
                "task-failed=Library scan (library-scan): The disk is full",
                "update-failed=Update rolled back: Migration 2026 failed",
                "update-finished=AutoSourcarr now runs version 0.6.1."), string.Join('\n', raised));

            // The same through the real event stream: nothing polls, the task change event is what triggers it.
            tasks.Changed += () => events.Publish("tasks");
            pump.Start();
            Fail("Second scan", "Still full", "library-scan");
            NotificationHubTests.Until(() => hub.Status()["grouping"]!.GetValue<int>() == 1, "the event stream delivered the failed task");
            pump.DisposeAsync().AsTask().GetAwaiter().GetResult();
        });

        suite.Add("notifications v1: overview, own choices, test button and history through the API; no secret in an answer, a history row, a log line or the queue file", () =>
        {
            using var rig = new NotificationHubTests.Rig();
            var seen = new List<Seen>();
            var store = new ConnectionStore(rig.Temp.Path, new ConnectionTypes(NotificationConnectionTypes.All), Path.Combine(rig.Temp.Path, "data"), registerSecrets: rig.Privacy.Register);
            var discord = store.Add(store.Revision(), "discord", "Owner's Discord", true, new JsonObject { ["webhook_url"] = "http://127.0.0.1:9/api/webhooks/1/" + DiscordSecret }).Connection!.Id;
            var webhook = store.Add(store.Revision(), "webhook", "Home Assistant", true, new JsonObject
            { ["url"] = "http://ha.lan/api/webhook/x", ["header_name"] = "Authorization", ["header_value"] = HeaderSecret, ["signing_secret"] = SigningSecret }).Connection!.Id;
            store.Add(store.Revision(), "webhook", "Switched off", false, new JsonObject { ["url"] = "http://off.lan/hook" });
            // The Discord stub fails with a body that repeats the secret address; the webhook stub accepts.
            var hub = rig.Hub([.. ConnectionNotificationChannel.All(store.Enabled, () => Stub(seen, _ =>
                seen[^1].Url.Contains("/api/webhooks/", StringComparison.Ordinal)
                    ? ConnectionStoreTests.Json(HttpStatusCode.InternalServerError, "{\"message\":\"failed for " + seen[^1].Url + "\"}") : new(HttpStatusCode.OK)), rig.Privacy.Register)]);
            var settings = new AutoSourcarrSettings { AdminToken = "admin" };
            var services = new ApiV1Services(() => settings, rig.Temp.Path, null) { Notifications = new NotificationsV1Services { Hub = hub, Options = () => rig.Options } };
            using var host = new HostBuilder().ConfigureWebHost(builder => builder.UseTestServer().ConfigureServices(collection => collection.AddRouting()).Configure(app =>
            {
                app.Use((Func<HttpContext, RequestDelegate, Task>)((context, next) =>
                {
                    if (context.Request.Headers.ContainsKey("X-Test-Reader")) context.Items[AccessControlMiddleware.CallerItem] = new Caller(Role.Reader, "device", "key");
                    return next(context);
                }));
                app.UseRouting();
                app.UseEndpoints(endpoints => endpoints.MapApiV1(services));
            })).Build();
            host.StartAsync().GetAwaiter().GetResult();
            using var client = host.GetTestServer().CreateClient();
            var answers = new List<string>();
            (HttpStatusCode Status, JsonObject Body) Send(HttpMethod method, string path, JsonObject? body = null, string? header = "X-Admin-Token")
            {
                using var request = new HttpRequestMessage(method, "/api/v1/notifications" + path);
                if (header is not null) request.Headers.Add(header, "admin");
                if (body is not null) request.Content = new StringContent(body.ToJsonString(), Encoding.UTF8, "application/json");
                using var response = client.SendAsync(request).GetAwaiter().GetResult();
                var text = response.Content.ReadAsStringAsync().GetAwaiter().GetResult();
                answers.Add(text);
                return (response.StatusCode, JsonNode.Parse(text)!.AsObject());
            }

            var (status, overview) = Send(HttpMethod.Get, "");
            Check.True(status == HttpStatusCode.OK, overview.ToJsonString());
            Check.Equal(string.Join(',', NotificationKinds.All.Select(kind => kind.Id)), string.Join(',', overview["kinds"]!.AsArray().Select(kind => kind!["id"]!.GetValue<string>())));
            Check.Equal("login-burst,update-failed,restore-failed", string.Join(',', overview["kinds"]!.AsArray().Where(kind => kind!["urgent"]!.GetValue<bool>()).Select(kind => kind!["id"]!.GetValue<string>())));
            Check.Equal("Owner's Discord:discord|Home Assistant:webhook", string.Join('|', overview["channels"]!.AsArray().Select(row => row!["label"]!.GetValue<string>() + ":" + row["type"]!.GetValue<string>())));
            Check.Equal(2, overview["effective"]![NotificationKinds.LoginBurst]!.AsArray().Count); // urgent: every channel
            Check.Equal(0, overview["effective"]![NotificationKinds.TaskFailed]!.AsArray().Count); // others: off until chosen
            Check.Equal(300, overview["group_seconds"]!.GetValue<int>());

            (status, overview) = Send(HttpMethod.Put, "/preferences", new JsonObject
            { ["kinds"] = new JsonObject { [NotificationKinds.TaskFailed] = new JsonArray(webhook), [NotificationKinds.LoginBurst] = new JsonArray() }, ["quiet_hours"] = "22:00-07:00" });
            Check.True(status == HttpStatusCode.OK, overview.ToJsonString());
            Check.Equal(webhook, overview["effective"]![NotificationKinds.TaskFailed]!.AsArray().Single()!.GetValue<string>());
            Check.Equal(0, overview["effective"]![NotificationKinds.LoginBurst]!.AsArray().Count);
            Check.Equal("22:00-07:00", overview["quiet_hours_in_force"]!.GetValue<string>());
            Check.Equal(HttpStatusCode.BadRequest, Send(HttpMethod.Put, "/preferences", new JsonObject { ["kinds"] = new JsonObject { ["guest-request"] = new JsonArray() } }).Status);
            Check.Equal(HttpStatusCode.BadRequest, Send(HttpMethod.Put, "/preferences", new JsonObject { ["quiet_hours"] = "soon" }).Status);
            Check.Equal(HttpStatusCode.Unauthorized, Send(HttpMethod.Get, "", header: null).Status);
            Check.Equal(HttpStatusCode.Forbidden, Send(HttpMethod.Get, "", header: "X-Test-Reader").Status);

            var (_, test) = Send(HttpMethod.Post, "/test", new JsonObject());
            Check.Equal(1, test["sent"]!.GetValue<int>());
            var results = test["results"]!.AsArray().ToDictionary(row => row!["channel"]!.GetValue<string>(), row => row!.AsObject());
            Check.True(!results[discord]["ok"]!.GetValue<bool>() && results[webhook]["ok"]!.GetValue<bool>(), test.ToJsonString());
            Check.Equal(HttpStatusCode.NotFound, Send(HttpMethod.Post, "/test", new JsonObject { ["channel"] = "nope" }).Status);
            // 0.6.1 (audit p11b): one press every few seconds per user.
            Check.Equal(HttpStatusCode.TooManyRequests, Send(HttpMethod.Post, "/test", new JsonObject { ["channel"] = webhook }).Status);
            rig.Now += TimeSpan.FromSeconds(5);
            Check.Equal(1, Send(HttpMethod.Post, "/test", new JsonObject { ["channel"] = webhook }).Body["results"]!.AsArray().Count);

            // A queued message whose text carries secrets, and a failing channel that echoes its address.
            hub.Raise(NotificationKinds.UpdateFailed, "Rolled back; header " + HeaderSecret + " password=" + MailSecret + " at https://user:pw@example.org/x?token=abc");
            hub.Raise(NotificationKinds.TaskFailed, "Import of 'Berserk' failed"); // a manga title is fine
            rig.Now += TimeSpan.FromMinutes(5);
            NotificationHubTests.Run(hub.ProcessAsync());
            hub.Flush();
            var (_, history) = Send(HttpMethod.Get, "/history");
            Check.True(history["items"]!.AsArray().Count >= 4, history.ToJsonString());
            Check.True(history["items"]!.AsArray().Any(row => row!["status"]!.GetValue<string>() == "retry" && row["channel"]!.GetValue<string>() == "Owner's Discord"), history.ToJsonString());
            Send(HttpMethod.Get, "");
            var held = answers.Concat(rig.Log).Concat(Directory.GetFiles(rig.Directory).Select(File.ReadAllText)).ToArray();
            Check.True(held.Length > 8 && rig.Log.Count > 0, "answers, log lines and files were collected");
            foreach (var text in held)
                foreach (var secret in new[] { DiscordSecret, HeaderSecret, SigningSecret, MailSecret, "user:pw@", "token=abc" })
                    Check.True(!text.Contains(secret, StringComparison.Ordinal), secret + " leaked in: " + text);
            Check.True(Encoding.UTF8.GetString(seen.Last(request => request.Url.Contains("ha.lan", StringComparison.Ordinal)).Body).Contains("Berserk", StringComparison.Ordinal), "the title reached the webhook");
            rig.Options = rig.Options with { Enabled = false };
            Check.Equal(HttpStatusCode.Conflict, Send(HttpMethod.Post, "/test", new JsonObject()).Status);
            Check.Equal(false, Send(HttpMethod.Get, "").Body["enabled"]!.GetValue<bool>());
            host.StopAsync().GetAwaiter().GetResult();

            var none = new ApiV1Services(() => settings, rig.Temp.Path, null);
            Check.True(none.Notifications is null, "without the hub the routes answer 503");
        });
    }
}

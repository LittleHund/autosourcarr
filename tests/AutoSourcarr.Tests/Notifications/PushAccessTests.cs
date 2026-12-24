using System.Net;
using System.Security.Cryptography;
using System.Text.Json.Nodes;
using AutoSourcarr.Core.Notifications;
using AutoSourcarr.Core.Notifications.Push;
using AutoSourcarr.Core.Privacy;
using AutoSourcarr.Tests.Connections;

namespace AutoSourcarr.Tests.Notifications;

/// <summary>
/// 0.6.1 (audit p11b): where a push message may go (the browsers' push services by name, public addresses only) and
/// who may still receive notifications (a current admin or owner, a device of the sign-in that enabled it). No real
/// push service is contacted: the name lookup is a stand-in and the refused connections never leave the process.
/// </summary>
public static class PushAccessTests
{
    private static (string P256dh, string Auth) Keys()
    {
        using var key = ECDiffieHellman.Create(ECCurve.NamedCurves.nistP256);
        return (WebPushCrypto.Encode(WebPushCrypto.PublicKey(key.ExportParameters(false))), WebPushCrypto.Encode(RandomNumberGenerator.GetBytes(16)));
    }

    private static T Wait<T>(Task<T> task) { Check.True(task.Wait(TimeSpan.FromSeconds(30)), "finished in time"); return task.Result; }

    private static NotificationMessage Message(DateTimeOffset at) => new("m", [new(NotificationKinds.TaskFailed, "A task failed", "Import failed", false, 1, at, at)], at);

    /// <summary>A hub with one instance-wide channel ("hook") and the push channel, both under the access rule.</summary>
    private sealed class Rig : IDisposable
    {
        public Sandbox Temp { get; } = new();
        public DateTimeOffset Now = new(2026, 12, 25, 12, 0, 0, TimeSpan.Zero);
        public Dictionary<string, long> Admins { get; } = new(StringComparer.Ordinal);
        public string? ExternalOwner;
        public bool Ready = true;
        public List<string> Log { get; } = [];
        public List<string> Sent { get; } = [];
        public FakeChannel Hook { get; } = new("webhook", "hook");
        public PushSubscriptions Store { get; }
        public NotificationAccess Access { get; }
        public WebPushChannel Channel { get; }
        public NotificationHub Hub { get; }
        public string Directory => Path.Combine(Temp.Path, "notifications");

        public Rig(IEnumerable<string>? known = null)
        {
            Store = new PushSubscriptions(Directory);
            Access = new NotificationAccess(Directory, () => Ready ? new NotificationAccounts(new Dictionary<string, long>(Admins, StringComparer.Ordinal), ExternalOwner) : null, known, () => Now);
            Channel = new WebPushChannel(Store, new VapidKeys(Temp.Path), () => true, () => null, () => new StubHandler(request =>
            {
                lock (Sent) Sent.Add(request.RequestUri!.ToString());
                return new HttpResponseMessage(HttpStatusCode.Created);
            }), () => Now, Access, line => { lock (Log) Log.Add(line); });
            Hub = new NotificationHub(Directory, [Hook, Channel], new NotificationPreferences(Directory), new SupportPrivacy(), () => NotificationOptions.Default,
                () => Admins.Keys.ToArray(), () => Now, TimeZoneInfo.Utc, line => { lock (Log) Log.Add(line); }) { MayReceive = Access.MayReceive, AccessReady = () => Access.Ready };
            Store.Changed += Hub.InvalidateTargets;
            Access.Revoked += user => { Channel.Revoke(user); Hub.InvalidateTargets(); };
        }

        public PushDevice Device(string user, string name)
        {
            var (p256dh, auth) = Keys();
            return Store.Add(user, "https://fcm.googleapis.com/fcm/send/" + name, p256dh, auth, name, Now, Access.Session(user));
        }

        /// <summary>One event of a kind that is sent only where a user chose it, past its grouping window.</summary>
        public void TaskFailed(string text)
        {
            Hub.InvalidateTargets();
            Hub.Raise(NotificationKinds.TaskFailed, text);
            Now += TimeSpan.FromMinutes(6);
            NotificationHubTests.Run(Hub.ProcessAsync());
            NotificationHubTests.Run(Hub.ProcessAsync());
        }

        public void Dispose() => Temp.Dispose();
    }

    public static void Register(TestSuite suite)
    {
        suite.Add("push addresses: only the browsers' push services by name on the default port; look-alike names, other ports and anything else are refused", () =>
        {
            var (p256dh, auth) = Keys();
            foreach (var endpoint in new[] { "https://fcm.googleapis.com/fcm/send/a", "https://FCM.GoogleApis.com/fcm/send/a", "https://fcm.googleapis.com./fcm/send/a", "https://fcm.googleapis.com:443/a",
                "https://updates.push.services.mozilla.com/wpush/v2/a", "https://web.push.apple.com/QAbc", "https://api.push.apple.com/a", "https://wns2-db5p.notify.windows.com/w/?token=a%2fb" })
                Check.True(PushServices.Problem(endpoint) is null && PushSubscriptions.Problem(endpoint, p256dh, auth) is null, "accepted: " + endpoint);
            foreach (var endpoint in new[] { "https://push.example.org/a", "https://evilpush.apple.com.attacker.example/a", "https://fcm.googleapis.com.attacker.example/a", "https://evilfcm.googleapis.com/a",
                "https://xpush.apple.com/a", "https://push.apple.com/a", "https://notify.windows.com/a", "https://xnotify.windows.com/a", "https://googleapis.com/a", "https://mozilla.com/a",
                "https://fcm.googleapis.com:8443/a", "https://fcm.googleapis.com:80/a", "https://fcm.googleapis.com@attacker.example/a", "https://user:pw@fcm.googleapis.com/a",
                "https://attacker.example/fcm.googleapis.com", "https://attacker.example/?x=.push.apple.com", "https://fcm.googleapis.com\\@attacker.example/a", "https://fcm.googleapis.com/a b",
                "https://fcm.googleapis.com/a\t", "https://fcm.googleapis.com/a#frag", "http://fcm.googleapis.com/a", "https://127.0.0.1/a", "https://[::ffff:10.0.0.1]/a", "https://192.168.1.10/a",
                "https://localhost/a", "https://nas/a", "//fcm.googleapis.com/a", "" })
            {
                Check.True(PushServices.Problem(endpoint) is not null, "refused: " + endpoint);
                Check.True(PushSubscriptions.Problem(endpoint, p256dh, auth) is not null, "refused with keys: " + endpoint);
            }
            Check.True(PushServices.IsPushHost("web.push.apple.com.") && PushServices.IsPushHost("A.NOTIFY.WINDOWS.COM") && !PushServices.IsPushHost(".push.apple.com") && !PushServices.IsPushHost(""));
            using var temp = new Sandbox();
            var store = new PushSubscriptions(temp.Path);
            Check.Throws<ArgumentException>(() => store.Add("account:a", "https://evilpush.apple.com.attacker.example/a", p256dh, auth, "x", DateTimeOffset.UtcNow));
            Check.Throws<ArgumentException>(() => store.Add("account:a", "https://fcm.googleapis.com:8443/a", p256dh, auth, "x", DateTimeOffset.UtcNow));
            Check.Equal(0, store.All().Count);
        });

        suite.Add("push addresses: the connection only goes to a public address (the name is resolved once and checked), never follows a redirect and uses no proxy", () =>
        {
            foreach (var text in new[] { "127.0.0.1", "127.8.9.10", "10.1.2.3", "172.16.0.1", "172.31.255.255", "192.168.1.1", "169.254.169.254", "100.64.0.1", "100.127.255.255", "0.0.0.0",
                "224.0.0.1", "239.255.255.250", "255.255.255.255", "::1", "::", "fe80::1", "febf::1", "fc00::1", "fd12:3456:789a::1", "ff02::1", "::ffff:127.0.0.1", "::ffff:10.0.0.1",
                "::ffff:172.16.5.5", "::ffff:192.168.0.1", "::ffff:169.254.169.254", "::ffff:100.64.0.1", "::ffff:0.0.0.0", "64:ff9b::a00:1", "2002:a00:1::1" })
                Check.True(!PushServices.IsPublicAddress(IPAddress.Parse(text)), "not public: " + text);
            foreach (var text in new[] { "8.8.8.8", "142.250.74.106", "172.32.0.1", "172.15.255.255", "100.128.0.1", "100.63.255.255", "2a00:1450:4001:81c::200a", "::ffff:8.8.8.8" })
                Check.True(PushServices.IsPublicAddress(IPAddress.Parse(text)), "public: " + text);

            using (var plain = PushServices.Handler())
                Check.True(!plain.AllowAutoRedirect && !plain.UseProxy && !plain.UseCookies && plain.Credentials is null && plain.DefaultProxyCredentials is null && !plain.PreAuthenticate
                    && plain.ConnectTimeout <= TimeSpan.FromSeconds(10) && plain.ConnectCallback is not null, "the push handler's rules");

            // A listed name that leads to the app itself or into the LAN: refused before any connection.
            foreach (var answer in new IPAddress[][] { [IPAddress.Loopback], [IPAddress.Parse("10.0.0.5")], [IPAddress.Parse("8.8.8.8"), IPAddress.Parse("192.168.1.1")],
                [IPAddress.Parse("::ffff:127.0.0.1")], [IPAddress.IPv6Loopback], [IPAddress.Parse("169.254.169.254")], [] })
            {
                var asked = new List<string>();
                using var handler = PushServices.Handler((host, _) => { lock (asked) asked.Add(host); return Task.FromResult(answer); });
                using var client = new HttpClient(handler) { Timeout = TimeSpan.FromSeconds(20) };
                var failure = "";
                try { client.PostAsync("https://fcm.googleapis.com/fcm/send/a", new ByteArrayContent([1])).GetAwaiter().GetResult().Dispose(); }
                catch (HttpRequestException error) { failure = error.ToString(); }
                Check.True(failure.Contains("public addresses only", StringComparison.Ordinal), string.Join(',', answer.Select(address => address.ToString())) + ": " + failure);
                Check.Equal("fcm.googleapis.com", string.Join(',', asked));
            }
            // The handler itself refuses a name outside the list, without looking it up.
            var lookups = 0;
            using (var handler = PushServices.Handler((_, _) => { lookups++; return Task.FromResult<IPAddress[]>([IPAddress.Parse("8.8.8.8")]); }))
            using (var client = new HttpClient(handler))
            {
                var failure = "";
                try { client.GetAsync("https://attacker.example/x").GetAwaiter().GetResult().Dispose(); }
                catch (HttpRequestException error) { failure = error.ToString(); }
                Check.True(failure.Contains("not at a browser's push service", StringComparison.Ordinal) && lookups == 0, failure);
            }

            // Through the channel: the send fails, nothing leaves, and the device's address is in no message.
            using var temp = new Sandbox();
            var (p256dh, auth) = Keys();
            var now = new DateTimeOffset(2026, 12, 25, 12, 0, 0, TimeSpan.Zero);
            var store = new PushSubscriptions(Path.Combine(temp.Path, "notifications"));
            var channel = new WebPushChannel(store, new VapidKeys(temp.Path), () => true, () => null, () => PushServices.Handler((_, _) => Task.FromResult<IPAddress[]>([IPAddress.Loopback])), () => now);
            store.Add("account:a", "https://fcm.googleapis.com/fcm/send/rebound", p256dh, auth, "Chrome on Android", now);
            var result = Wait(channel.SendAsync(channel.Targets().Single(), Message(now), CancellationToken.None));
            Check.True(!result.Ok && !result.Error.Contains("rebound", StringComparison.Ordinal), result.Error);
        });

        suite.Add("push addresses: a saved device with an address outside the push services is removed with a log line and never sent to", () =>
        {
            using var rig = new Rig();
            rig.Admins["account:a"] = 0;
            var (p256dh, auth) = Keys();
            JsonObject Saved(string endpoint, string name) => new() { ["endpoint"] = endpoint, ["p256dh"] = p256dh, ["auth"] = auth, ["name"] = name, ["created"] = "2026-12-01T00:00:00Z", ["session"] = 0 };
            var file = Path.Combine(rig.Directory, "push-subscriptions.json");
            Directory.CreateDirectory(rig.Directory);
            File.WriteAllText(file, new JsonObject
            {
                ["version"] = 1,
                ["users"] = new JsonObject { ["account:a"] = new JsonObject { ["hide_details"] = true, ["devices"] = new JsonArray(
                    Saved("https://nas.attacker.example/inbox", "Old device"), Saved("https://fcm.googleapis.com/fcm/send/kept", "Chrome on Android"), Saved("https://fcm.googleapis.com:8443/x", "Other port")) } },
            }.ToJsonString());
            var log = new List<string>(); var sent = new List<string>();
            var store = new PushSubscriptions(rig.Directory);
            var channel = new WebPushChannel(store, new VapidKeys(rig.Temp.Path), () => true, () => null, () => new StubHandler(request => { sent.Add(request.RequestUri!.ToString()); return new HttpResponseMessage(HttpStatusCode.Created); }),
                () => rig.Now, rig.Access, log.Add);
            Check.Equal("Chrome on Android", string.Join(',', store.Devices("account:a").Select(device => device.Name)));
            var targets = channel.Targets();
            Check.Equal(1, targets.Count);
            Check.True(log.Count == 2 && log.All(line => line.Contains("was removed and is not sent to", StringComparison.Ordinal)) && log[0].Contains("Old device", StringComparison.Ordinal)
                && !string.Join('|', log).Contains("attacker", StringComparison.Ordinal), string.Join('|', log));
            Check.True(!File.ReadAllText(file).Contains("attacker", StringComparison.Ordinal) && !File.ReadAllText(file).Contains("8443", StringComparison.Ordinal), "the file is written without them");
            Check.True(Wait(channel.SendAsync(targets[0], Message(rig.Now), CancellationToken.None)).Ok);
            Check.Equal("https://fcm.googleapis.com/fcm/send/kept", string.Join(',', sent));
            Check.Equal(2, log.Count); // said once
        });

        suite.Add("notification access: a deleted, disabled or demoted account gets nothing on any channel and its push devices are removed", () =>
        {
            using var rig = new Rig();
            rig.Admins["account:a"] = 0; rig.Admins["account:b"] = 0;
            var phoneA = rig.Device("account:a", "phone-a"); rig.Device("account:b", "phone-b"); rig.Device("account:b", "laptop-b");
            NotificationHubTests.Choose(rig.Hub, "account:a", NotificationKinds.TaskFailed, "hook", "push");
            NotificationHubTests.Choose(rig.Hub, "account:b", NotificationKinds.TaskFailed, "hook", "push");
            rig.TaskFailed("one");
            Check.Equal(3, rig.Sent.Count);
            Check.Equal(1, rig.Hook.Sent.Count);

            // The accounts are not readable yet (the start): nobody receives, nothing is removed.
            rig.Ready = false; rig.Sent.Clear(); rig.Hub.InvalidateTargets();
            Check.Equal(0, rig.Channel.Targets().Count);
            Check.True(!rig.Access.MayReceive("account:a") && rig.Store.All().Count == 3);
            // What is raised meanwhile (a failed update at the start) waits and reaches the right users once they are known.
            rig.Hub.Raise(NotificationKinds.UpdateFailed, "Rolled back");
            NotificationHubTests.Run(rig.Hub.ProcessAsync());
            Check.True(rig.Sent.Count == 0 && rig.Hook.Calls == 1, "nothing is routed before the accounts are known");
            rig.Ready = true; rig.Hub.InvalidateTargets();
            NotificationHubTests.Run(rig.Hub.ProcessAsync());
            Check.True(rig.Sent.Count == 3 && rig.Hook.Calls == 2, "then it goes to every admin's devices and the instance-wide channel");
            rig.Sent.Clear();

            // B is removed, disabled or made a guest: to the notifications that is the same, B is no admin account now.
            var targetB = rig.Channel.Targets().First(target => target.User == "account:b");
            rig.Admins.Remove("account:b");
            // Before anything was listed again: a send that was already on its way is refused and removes nothing itself.
            var refused = Wait(rig.Channel.SendAsync(targetB, Message(rig.Now), CancellationToken.None));
            Check.True(!refused.Ok && refused.Permanent && rig.Sent.Count == 0 && rig.Store.Devices("account:b").Count == 2, refused.Error);
            rig.Hook.Sent.Clear();
            rig.TaskFailed("two");
            Check.Equal("https://fcm.googleapis.com/fcm/send/phone-a", string.Join(',', rig.Sent));
            Check.Equal(1, rig.Hook.Sent.Count); // A still chose it
            Check.True(rig.Store.Devices("account:b").Count == 0 && !rig.Store.Users().Contains("account:b"), "B's devices are removed");
            Check.True(rig.Log.Any(line => line.Contains("2 push devices were removed", StringComparison.Ordinal)), string.Join('|', rig.Log));
            Check.True(rig.Hub.TargetsFor("account:b").All(target => target.Type != "push"));

            // A goes too: A's saved choice no longer causes a send on the instance-wide channel either.
            rig.Admins.Remove("account:a"); rig.Sent.Clear(); rig.Hook.Sent.Clear();
            rig.TaskFailed("three");
            Check.True(rig.Sent.Count == 0 && rig.Hook.Sent.Count == 0 && rig.Store.All().Count == 0, "nothing on any channel");
            Check.True(rig.Hub.Preferences.SavedUsers().Contains("account:a"), "the saved choices stay in the file; they just do not count");
            _ = phoneA;
        });

        suite.Add("notification access: signing out ends the push devices of that sign-in, and a device that moved to another user never gets the first user's messages", () =>
        {
            using var rig = new Rig();
            rig.Admins["account:a"] = 3; rig.Admins["account:b"] = 0;
            var phone = rig.Device("account:a", "phone-a");
            Check.Equal(3L, phone.Session);
            Check.Equal(1, rig.Channel.Targets().Count);
            // Sign-out (or a new password) moves the account's session epoch: the device goes at the next listing.
            var before = rig.Channel.Targets().Single();
            rig.Admins["account:a"] = 4;
            var late = Wait(rig.Channel.SendAsync(before, Message(rig.Now), CancellationToken.None));
            Check.True(!late.Ok && late.Permanent && rig.Sent.Count == 0, late.Error);
            Check.Equal(0, rig.Store.Devices("account:a").Count);
            Check.True(rig.Log.Any(line => line.Contains("signed out", StringComparison.Ordinal)), string.Join('|', rig.Log));
            // Enabled again under the new sign-in: it stays, also across a restart of the store.
            rig.Device("account:a", "phone-a");
            Check.Equal(1, rig.Channel.Targets().Count);
            Check.Equal(4L, new PushSubscriptions(rig.Directory).Devices("account:a").Single().Session);

            // The target names its user. A's message waits (quiet hours); meanwhile B enables push in the same browser.
            var targetA = rig.Channel.Targets().Single();
            Check.True(targetA.Id.StartsWith("push:", StringComparison.Ordinal) && targetA.Id.EndsWith(":" + phone.Id, StringComparison.Ordinal) && targetA.Id != WebPushChannel.TargetId("account:b", phone.Id));
            Check.True(!targetA.Id.Contains("account", StringComparison.Ordinal), "the id does not carry the profile key");
            NotificationHubTests.Choose(rig.Hub, "account:a", NotificationKinds.TaskFailed, "push");
            NotificationHubTests.Quiet(rig.Hub, "account:a", "11:00-14:00");
            rig.TaskFailed("for A only");
            Check.Equal(0, rig.Sent.Count);
            rig.Device("account:b", "phone-a"); // the same browser, now B's
            Check.True(rig.Store.Devices("account:a").Count == 0 && rig.Store.Devices("account:b").Count == 1);
            rig.Now = new DateTimeOffset(2026, 12, 25, 14, 30, 0, TimeSpan.Zero);
            NotificationHubTests.Run(rig.Hub.ProcessAsync()); NotificationHubTests.Run(rig.Hub.ProcessAsync());
            Check.Equal(0, rig.Sent.Count);
            Check.Equal(0, rig.Hub.Status()["waiting"]!.GetValue<int>());
            var moved = Wait(rig.Channel.SendAsync(targetA, Message(rig.Now), CancellationToken.None));
            Check.True(!moved.Ok && moved.Permanent && moved.Error.Contains("another user", StringComparison.Ordinal) && rig.Sent.Count == 0, moved.Error);
            Check.True(Wait(rig.Channel.SendAsync(rig.Channel.Targets().Single(), Message(rig.Now), CancellationToken.None)).Ok);

            // The history is per user: B's row is not shown to A or to a caller without a profile, and no row names a user.
            Wait(rig.Hub.SendTestAsync("account:b", "push", CancellationToken.None));
            Wait(rig.Hub.SendTestAsync("account:b", "hook", CancellationToken.None));
            Check.Equal("push,webhook", string.Join(',', rig.Hub.History("account:b").Select(row => row!["type"]!.GetValue<string>()).Order()));
            Check.Equal("webhook", string.Join(',', rig.Hub.History("account:a").Select(row => row!["type"]!.GetValue<string>())));
            Check.Equal("webhook", string.Join(',', rig.Hub.History(null).Select(row => row!["type"]!.GetValue<string>())));
            Check.True(!rig.Hub.History("account:b").ToJsonString().Contains("account:", StringComparison.Ordinal) && rig.Hub.History("account:b").All(row => row!["user"] is null));
            rig.Hub.Flush();
            var again = new NotificationHub(rig.Directory, [rig.Hook, rig.Channel], new NotificationPreferences(rig.Directory), new SupportPrivacy());
            Check.True(again.History("account:b").Count == 2 && again.History("account:a").Count == 1, "kept per user across a restart");
            // The test button: one press every few seconds per user.
            Check.True(rig.Hub.TryStartTest("account:b") && !rig.Hub.TryStartTest("account:b") && rig.Hub.TryStartTest("account:a"));
            rig.Now += TimeSpan.FromSeconds(5);
            Check.True(rig.Hub.TryStartTest("account:b"));
        });

        suite.Add("notification access: a sign-in portal user receives only while seen with admin reach in the last 30 days; seen without it, the push devices go", () =>
        {
            using var rig = new Rig();
            rig.ExternalOwner = "authelia:boss";
            const string eve = "authelia:eve";
            Check.True(rig.Access.MayReceive("authelia:boss") && !rig.Access.MayReceive(eve) && !rig.Access.MayReceive("") && !rig.Access.MayReceive("local:default"));
            // A request without admin reach from a name nobody knows keeps nothing.
            rig.Access.Seen("authelia:guest", admin: false);
            Check.True(!File.Exists(Path.Combine(rig.Directory, "access.json")));
            rig.Access.Seen(eve, admin: true);
            Check.True(rig.Access.MayReceive(eve));
            rig.Device(eve, "phone-eve");
            NotificationHubTests.Choose(rig.Hub, eve, NotificationKinds.TaskFailed, "hook", "push");
            rig.TaskFailed("one");
            Check.True(rig.Sent.Count == 1 && rig.Hook.Sent.Count == 1);

            // Not seen for more than the window: left out everywhere, the devices stay for when she returns as an admin.
            rig.Now += NotificationAccess.Window + TimeSpan.FromHours(1);
            rig.Sent.Clear(); rig.Hook.Sent.Clear();
            Check.True(!rig.Access.MayReceive(eve));
            rig.TaskFailed("two");
            Check.True(rig.Sent.Count == 0 && rig.Hook.Sent.Count == 0 && rig.Store.Devices(eve).Count == 1, "left out, not removed");
            rig.Access.Seen(eve, admin: true);
            rig.TaskFailed("three");
            Check.True(rig.Sent.Count == 1 && rig.Hook.Sent.Count == 1, "back with the next admin request");
            Check.True(new NotificationAccess(rig.Directory, () => new NotificationAccounts(new Dictionary<string, long>(), null), clock: () => rig.Now).MayReceive(eve), "kept across a restart");

            // Seen without admin reach (removed from the admin group at the portal): it ends at once and her devices go.
            rig.Sent.Clear(); rig.Hook.Sent.Clear();
            rig.Access.Seen(eve, admin: false);
            Check.True(!rig.Access.MayReceive(eve) && rig.Store.Devices(eve).Count == 0 && rig.Channel.Targets().Count == 0);
            Check.True(rig.Log.Any(line => line.Contains("no longer has admin rights at the sign-in portal", StringComparison.Ordinal)), string.Join('|', rig.Log));
            rig.TaskFailed("four");
            Check.True(rig.Sent.Count == 0 && rig.Hook.Sent.Count == 0);
            Check.True(!new NotificationAccess(rig.Directory, () => new NotificationAccounts(new Dictionary<string, long>(), null), clock: () => rig.Now).MayReceive(eve));

            // The first start with this rule: profiles that already have choices or devices count as seen then; accounts never by this list.
            using var fresh = new Rig(known: ["authelia:old", "account:x"]);
            Check.True(fresh.Access.MayReceive("authelia:old") && !fresh.Access.MayReceive("account:x") && File.Exists(Path.Combine(fresh.Directory, "access.json")));
            fresh.Now += NotificationAccess.Window + TimeSpan.FromDays(1);
            Check.True(!fresh.Access.MayReceive("authelia:old"));
            Check.True(!new NotificationAccess(fresh.Directory, () => new NotificationAccounts(new Dictionary<string, long>(), null), ["authelia:later"], () => fresh.Now).MayReceive("authelia:later"), "only when there is no file yet");
            Check.Equal(TimeSpan.FromDays(30), NotificationAccess.Window);
        });
    }
}

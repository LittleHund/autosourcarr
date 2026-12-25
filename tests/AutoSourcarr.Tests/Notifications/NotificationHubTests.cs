using System.Text.Json.Nodes;
using AutoSourcarr.Core.Notifications;
using AutoSourcarr.Core.Privacy;

namespace AutoSourcarr.Tests.Notifications;

/// <summary>
/// 0.6.1 (SET-11) notification core with channels in memory and a clock the test moves: grouping, quiet hours, defaults
/// per user, retry and isolation, the queue across a restart and its overflow.
/// </summary>
public static class NotificationHubTests
{
    internal sealed class Rig : IDisposable
    {
        public Sandbox Temp { get; } = new();
        public DateTimeOffset Now = new(2026, 12, 24, 12, 0, 0, TimeSpan.Zero);
        public SupportPrivacy Privacy { get; } = new();
        public List<string> Log { get; } = [];
        public NotificationOptions Options = NotificationOptions.Default;
        public List<string> Admins { get; } = [];
        public string Directory => Path.Combine(Temp.Path, "notifications");

        public NotificationHub Hub(params INotificationChannel[] channels) => Hub(500, channels);

        public NotificationHub Hub(int maxDeliveries, params INotificationChannel[] channels) =>
            new(Directory, channels, new NotificationPreferences(Directory), Privacy, () => Options, () => Admins.ToArray(), () => Now, TimeZoneInfo.Utc,
                line => { lock (Log) Log.Add(line); }) { MaxDeliveries = maxDeliveries };

        public void Dispose() => Temp.Dispose();
    }

    internal static void Choose(NotificationHub hub, string user, string kind, params string[] channels) =>
        hub.Preferences.Save(user, Merge(hub, user, body => ((JsonObject)body["kinds"]!)[kind] = new JsonArray(channels.Select(id => (JsonNode?)JsonValue.Create(id)).ToArray())));

    internal static void Quiet(NotificationHub hub, string user, string quiet) => hub.Preferences.Save(user, Merge(hub, user, body => body["quiet_hours"] = quiet));

    private static JsonObject Merge(NotificationHub hub, string user, Action<JsonObject> change)
    {
        var body = NotificationPreferences.Json(hub.Preferences.Of(user));
        change(body);
        return body;
    }

    internal static void Run(Task task) => Check.True(task.Wait(TimeSpan.FromSeconds(20)), "the sends of this pass ended");

    internal static void Until(Func<bool> condition, string what)
    {
        for (var waited = 0; waited < 400 && !condition(); waited++) Thread.Sleep(25);
        Check.True(condition(), what);
    }

    public static void Register(TestSuite suite)
    {
        suite.Add("notification grouping: 30 equal events give one message with a count and the first and last time", () =>
        {
            using var rig = new Rig();
            var channel = new FakeChannel("fake", "c1");
            var hub = rig.Hub(channel);
            Choose(hub, NotificationHub.DefaultUser, NotificationKinds.TaskFailed, "c1");
            var first = rig.Now;
            for (var index = 0; index < 30; index++) { hub.Raise(NotificationKinds.TaskFailed, "Library scan: the disk is full"); rig.Now += TimeSpan.FromSeconds(1); }
            hub.Raise(NotificationKinds.TaskFailed, "Another task: something else");
            Run(hub.ProcessAsync());
            Check.Equal(0, channel.Sent.Count); // the window is still open
            Check.Equal(2, hub.Status()["grouping"]!.GetValue<int>());
            rig.Now = first + TimeSpan.FromMinutes(5);
            Run(hub.ProcessAsync());
            Check.Equal(1, channel.Sent.Count);
            var item = channel.Sent[0].Message.Items.Single();
            Check.Equal(30, item.Count);
            Check.Equal(first, item.First);
            Check.Equal(first + TimeSpan.FromSeconds(29), item.Last);
            Check.True(channel.Sent[0].Message.Title.Contains("(30 times)", StringComparison.Ordinal), channel.Sent[0].Message.Title);
            Check.True(channel.Sent[0].Message.Text.Contains("Happened 30 times between", StringComparison.Ordinal), channel.Sent[0].Message.Text);
            rig.Now += TimeSpan.FromSeconds(31);
            Run(hub.ProcessAsync());
            Check.Equal(2, channel.Sent.Count);
            Check.Equal(1, channel.Sent[1].Message.Items.Single().Count);
            var history = hub.History(null);
            Check.Equal(2, history.Count);
            Check.Equal("sent", history[1]!["status"]!.GetValue<string>());
            Check.Equal(30, history[1]!["count"]!.GetValue<int>());
        });

        suite.Add("notification grouping: an urgent event goes at once and its repeats follow as one counted message", () =>
        {
            using var rig = new Rig();
            var channel = new FakeChannel("fake", "c1");
            var hub = rig.Hub(channel);
            hub.Raise(NotificationKinds.LoginBurst, "Many failed sign-ins for admin");
            Run(hub.ProcessAsync());
            Check.Equal(1, channel.Sent.Count); // urgent kinds are on for every channel by default
            for (var index = 0; index < 4; index++) hub.Raise(NotificationKinds.LoginBurst, "Many failed sign-ins for admin");
            Run(hub.ProcessAsync());
            Check.Equal(1, channel.Sent.Count);
            rig.Now += TimeSpan.FromMinutes(5);
            Run(hub.ProcessAsync());
            Check.Equal(2, channel.Sent.Count);
            Check.Equal(4, channel.Sent[1].Message.Items.Single().Count);
            Check.True(channel.Sent[1].Message.Urgent, "urgent");
        });

        suite.Add("notification quiet hours: a non-urgent message is sent when they end, an urgent one at once", () =>
        {
            using var rig = new Rig();
            rig.Now = new(2026, 12, 24, 23, 0, 0, TimeSpan.Zero);
            var channel = new FakeChannel("fake", "c1");
            var hub = rig.Hub(channel);
            Choose(hub, NotificationHub.DefaultUser, NotificationKinds.TaskFailed, "c1");
            Quiet(hub, NotificationHub.DefaultUser, "22:00-07:00");
            hub.Raise(NotificationKinds.TaskFailed, "First task: failed");
            hub.Raise(NotificationKinds.TaskFailed, "Second task: failed");
            hub.Raise(NotificationKinds.RestoreFailed, "The backup could not be read");
            Run(hub.ProcessAsync());
            Check.Equal(1, channel.Sent.Count);
            Check.Equal(NotificationKinds.RestoreFailed, channel.Sent[0].Message.Kind);
            rig.Now += TimeSpan.FromMinutes(6);
            Run(hub.ProcessAsync());
            Check.Equal(1, channel.Sent.Count); // grouped, routed, held
            Check.Equal(2, hub.Status()["waiting"]!.GetValue<int>());
            rig.Now = new(2026, 12, 25, 6, 59, 0, TimeSpan.Zero);
            Run(hub.ProcessAsync());
            Check.Equal(1, channel.Sent.Count);
            rig.Now = new(2026, 12, 25, 7, 0, 0, TimeSpan.Zero);
            Run(hub.ProcessAsync());
            Check.Equal(2, channel.Sent.Count); // together, as one message
            Check.Equal(2, channel.Sent[1].Message.Items.Count);
            Check.Equal("digest", channel.Sent[1].Message.Kind);
            Check.Equal("2 notifications", channel.Sent[1].Message.Title);

            // The instance default (NOTIFICATION_QUIET_HOURS) holds for a user without own hours; "off" overrides it.
            rig.Options = rig.Options with { Quiet = QuietHours.Parse("06:00-09:00") };
            Quiet(hub, NotificationHub.DefaultUser, "");
            hub.Raise(NotificationKinds.TaskFailed, "Third task: failed");
            rig.Now += TimeSpan.FromMinutes(5);
            Run(hub.ProcessAsync());
            Check.Equal(2, channel.Sent.Count);
            rig.Now = new(2026, 12, 25, 9, 0, 0, TimeSpan.Zero);
            Run(hub.ProcessAsync());
            Check.Equal(3, channel.Sent.Count);
            Quiet(hub, NotificationHub.DefaultUser, "off");
            rig.Now = new(2026, 12, 26, 6, 30, 0, TimeSpan.Zero);
            hub.Raise(NotificationKinds.TaskFailed, "Fourth task: failed");
            rig.Now += TimeSpan.FromMinutes(5);
            Run(hub.ProcessAsync());
            Check.Equal(4, channel.Sent.Count);

            var night = QuietHours.Parse("22:00-07:00")!;
            Check.Equal(new DateTimeOffset(2026, 12, 25, 7, 0, 0, TimeSpan.Zero), night.EndsAt(new(2026, 12, 25, 1, 0, 0, TimeSpan.Zero), TimeZoneInfo.Utc)!.Value);
            Check.True(night.EndsAt(new(2026, 12, 25, 12, 0, 0, TimeSpan.Zero), TimeZoneInfo.Utc) is null, "not quiet at noon");
            Check.True(QuietHours.Parse("07:00-07:00") is null && QuietHours.Parse("late") is null && QuietHours.Parse("") is null, "no quiet hours");
        });

        suite.Add("notification choices: urgent kinds are on for every channel by default, the others off; each user chooses; a message goes once per channel", () =>
        {
            using var rig = new Rig();
            rig.Admins.AddRange(["account:a", "account:b"]);
            var channel = new FakeChannel("fake", "c1", "c2");
            var hub = rig.Hub(channel);
            hub.Raise(NotificationKinds.TaskFailed, "Nobody chose this");
            rig.Now += TimeSpan.FromMinutes(5);
            Run(hub.ProcessAsync());
            Check.Equal(0, channel.Sent.Count);
            Check.Equal(0, hub.Status()["waiting"]!.GetValue<int>());
            // Both admins want c1: one message there. Only b wants c2.
            Choose(hub, "account:a", NotificationKinds.TaskFailed, "c1");
            Choose(hub, "account:b", NotificationKinds.TaskFailed, "c1", "c2");
            // a opts out of an urgent kind, b keeps the default: it is still sent.
            Choose(hub, "account:a", NotificationKinds.UpdateFailed);
            // A saved profile of an account that is no admin any more counts for nothing.
            Choose(hub, "account:gone", NotificationKinds.UpdateAvailable, "c1");
            hub.Raise(NotificationKinds.TaskFailed, "Chosen");
            hub.Raise(NotificationKinds.UpdateFailed, "Rolled back");
            hub.Raise(NotificationKinds.UpdateAvailable, "0.6.2 is available");
            rig.Now += TimeSpan.FromMinutes(5);
            Run(hub.ProcessAsync());
            var sent = channel.Sent.Select(row => row.Target + ":" + string.Join("+", row.Message.Items.Select(item => item.Kind))).Order(StringComparer.Ordinal).ToArray();
            Check.Equal("c1:update-failed+task-failed|c2:update-failed+task-failed", string.Join('|', sent));
            Check.Throws<ArgumentException>(() => hub.Preferences.Save("account:a", new JsonObject { ["kinds"] = new JsonObject { ["no-such-kind"] = new JsonArray() } }));
            Check.Throws<ArgumentException>(() => hub.Preferences.Save("account:a", new JsonObject { ["quiet_hours"] = "25:00-07:00" }));
            // The choices are kept in a file and read again.
            Check.True(new NotificationPreferences(rig.Directory).Of("account:b").Wants(NotificationKinds.Find(NotificationKinds.TaskFailed)!, "c2"), "saved");
        });

        suite.Add("notification isolation: a failing channel retries with back-off and never blocks the event stream or another channel", () =>
        {
            using var rig = new Rig();
            var bad = new FakeChannel("bad", "b1") { Answer = (call, _) => Task.FromResult(call <= 2 ? ChannelResult.Fail("HTTP 500 from the service") : ChannelResult.Sent) };
            var good = new FakeChannel("good", "g1");
            var release = new TaskCompletionSource<ChannelResult>(TaskCreationOptions.RunContinuationsAsynchronously);
            var slow = new FakeChannel("slow", "s1") { Answer = (_, _) => release.Task };
            var hub = rig.Hub(bad, good, slow);
            Choose(hub, NotificationHub.DefaultUser, NotificationKinds.TaskFailed, "b1", "g1", "s1");
            hub.Raise(NotificationKinds.TaskFailed, "A task: failed");
            rig.Now += TimeSpan.FromMinutes(5);
            var firstPass = hub.ProcessAsync();
            Until(() => good.Sent.Count == 1 && bad.Calls == 1 && slow.Calls == 1, "the good channel got its message while the slow one hangs and the bad one failed");
            Check.True(!firstPass.IsCompleted, "the slow channel is still sending");
            // The event side is not held by the hanging channel.
            var watch = System.Diagnostics.Stopwatch.StartNew();
            for (var index = 0; index < 1000; index++) hub.Raise(NotificationKinds.LoginBurst, "Many failed sign-ins");
            Check.True(watch.ElapsedMilliseconds < 2000, "Raise does not wait for a channel");
            Until(() => hub.History(null).Any(row => row!["status"]!.GetValue<string>() == "retry"), "the failure is in the history");
            rig.Now += TimeSpan.FromSeconds(29);
            Run(hub.ProcessAsync());
            Check.Equal(1, bad.Calls); // back-off: not before 30 s
            Check.Equal(2, good.Sent.Count); // the urgent one went to the good channel meanwhile
            rig.Now += TimeSpan.FromSeconds(1);
            Run(hub.ProcessAsync());
            Check.Equal(2, bad.Calls);
            rig.Now += TimeSpan.FromSeconds(119);
            Run(hub.ProcessAsync());
            Check.Equal(2, bad.Calls); // second wait is 2 min
            rig.Now += TimeSpan.FromSeconds(1);
            Run(hub.ProcessAsync());
            Check.Equal(3, bad.Calls);
            Check.Equal(1, bad.Sent.Count);
            Check.Equal(2, bad.Sent[0].Message.Items.Count); // what waited behind the failure comes with it
            Check.True(rig.Log.Any(line => line.Contains("Label b1", StringComparison.Ordinal) && line.Contains("Next attempt in 30 s", StringComparison.Ordinal)), string.Join(" / ", rig.Log));
            release.SetResult(ChannelResult.Sent);
            Run(firstPass);
            Check.Equal(1, slow.Sent.Count);
        });

        suite.Add("notification retries: given up after the last attempt, a permanent refusal at once, a timeout counts as a failure", () =>
        {
            using var rig = new Rig();
            var bad = new FakeChannel("bad", "b1") { Answer = (_, _) => Task.FromResult(ChannelResult.Fail("still down")) };
            var refused = new FakeChannel("refused", "r1") { Answer = (_, _) => Task.FromResult(ChannelResult.Fail("HTTP 404", permanent: true)) };
            var hanging = new FakeChannel("hanging", "h1") { Answer = (_, _) => new TaskCompletionSource<ChannelResult>().Task };
            var hub = new NotificationHub(null, [bad, refused, hanging], new NotificationPreferences(null), rig.Privacy, clock: () => rig.Now, zone: TimeZoneInfo.Utc)
            { SendTimeout = TimeSpan.FromMilliseconds(200) };
            hub.Raise(NotificationKinds.UpdateFailed, "Rolled back");
            for (var attempt = 0; attempt < 8; attempt++) { Run(hub.ProcessAsync()); rig.Now += TimeSpan.FromHours(1); }
            Check.Equal(5, bad.Calls);
            Check.Equal(1, refused.Calls);
            Check.Equal(5, hanging.Calls);
            Check.Equal(0, hub.Status()["waiting"]!.GetValue<int>());
            var failed = hub.History(null).Where(row => row!["status"]!.GetValue<string>() == "failed").Select(row => row!["channel"]!.GetValue<string>()).Order(StringComparer.Ordinal).ToArray();
            Check.Equal("Label b1|Label h1|Label r1", string.Join('|', failed));
            Check.True(hub.History(null).Any(row => row!["error"]!.GetValue<string>().StartsWith("No answer within", StringComparison.Ordinal)), "timeout recorded");
        });

        suite.Add("notification queue: survives a restart (open groups, waiting messages, history)", () =>
        {
            using var rig = new Rig();
            var down = new FakeChannel("fake", "c1") { Answer = (_, _) => Task.FromResult(ChannelResult.Fail("down")) };
            var first = rig.Hub(down);
            Choose(first, NotificationHub.DefaultUser, NotificationKinds.TaskFailed, "c1");
            first.Raise(NotificationKinds.UpdateFailed, "Rolled back to 0.6.0");
            Run(first.ProcessAsync()); // tried once, failed, waits
            first.Raise(NotificationKinds.TaskFailed, "A task: failed");
            first.Raise(NotificationKinds.TaskFailed, "A task: failed");
            first.DisposeAsync().AsTask().GetAwaiter().GetResult(); // writes the queue
            Check.True(File.Exists(Path.Combine(rig.Directory, "state.json")), "queue file");

            var up = new FakeChannel("fake", "c1");
            var second = rig.Hub(up);
            Check.Equal(1, second.Status()["waiting"]!.GetValue<int>());
            Check.Equal(1, second.Status()["grouping"]!.GetValue<int>());
            Check.Equal("retry", second.History(null)[0]!["status"]!.GetValue<string>());
            rig.Now += TimeSpan.FromMinutes(5);
            Run(second.ProcessAsync());
            Check.Equal(1, up.Sent.Count);
            var kinds = up.Sent[0].Message.Items.Select(item => item.Kind + "x" + item.Count).ToArray();
            Check.Equal("update-failedx1|task-failedx2", string.Join('|', kinds));
            // A damaged queue file starts empty instead of stopping the app.
            second.Flush();
            File.WriteAllText(Path.Combine(rig.Directory, "state.json"), "{ not json");
            Check.Equal(0, rig.Hub(up).Status()["waiting"]!.GetValue<int>());
        });

        suite.Add("notification queue: overflow drops the oldest and says how many were dropped", () =>
        {
            using var rig = new Rig();
            var answer = ChannelResult.Fail("down");
            var channel = new FakeChannel("fake", "c1") { Answer = (_, _) => Task.FromResult(answer) };
            var hub = rig.Hub(5, channel);
            Choose(hub, NotificationHub.DefaultUser, NotificationKinds.TaskFailed, "c1");
            for (var index = 1; index <= 8; index++) hub.Raise(NotificationKinds.TaskFailed, "Task " + index + ": failed");
            rig.Now += TimeSpan.FromMinutes(5);
            Run(hub.ProcessAsync());
            Check.Equal(5, hub.Status()["waiting"]!.GetValue<int>());
            Check.Equal(3, hub.Status()["dropped"]!.GetValue<int>());
            answer = ChannelResult.Sent;
            rig.Now += TimeSpan.FromSeconds(30);
            Run(hub.ProcessAsync());
            var items = channel.Sent.Single().Message.Items;
            Check.Equal("Task 4: failed|Task 5: failed|Task 6: failed|Task 7: failed|Task 8: failed", string.Join('|', items.Take(5).Select(item => item.Text)));
            Check.Equal(NotificationKinds.Dropped, items[5].Kind);
            Check.Equal("3 notifications were dropped because too many were waiting.", items[5].Text);
            Check.Equal(0, hub.Status()["dropped"]!.GetValue<int>());
            Check.Equal(0, hub.Status()["waiting"]!.GetValue<int>());
        });

        suite.Add("notification loop: the background loop groups, sends and retries by itself on the real clock, and stops cleanly", () =>
        {
            using var rig = new Rig();
            var channel = new FakeChannel("fake", "c1") { Answer = (call, _) => Task.FromResult(call == 1 ? ChannelResult.Fail("once") : ChannelResult.Sent) };
            var hub = new NotificationHub(rig.Directory, [channel], new NotificationPreferences(rig.Directory), rig.Privacy,
                () => new NotificationOptions(true, TimeSpan.FromMilliseconds(150), null), zone: TimeZoneInfo.Utc) { Backoff = _ => TimeSpan.FromMilliseconds(100) };
            Choose(hub, NotificationHub.DefaultUser, NotificationKinds.TaskFailed, "c1");
            hub.Start();
            for (var index = 0; index < 5; index++) hub.Raise(NotificationKinds.TaskFailed, "A task: failed");
            Until(() => channel.Sent.Count == 1, "sent after the window and one retry");
            Check.Equal(5, channel.Sent[0].Message.Items.Single().Count);
            Check.Equal(2, channel.Calls);
            hub.DisposeAsync().AsTask().GetAwaiter().GetResult();
            Check.Equal(0, new NotificationHub(rig.Directory, [channel], new NotificationPreferences(rig.Directory), rig.Privacy).Status()["waiting"]!.GetValue<int>());
        });

        suite.Add("notification switch: NOTIFICATIONS_ENABLED off keeps nothing; a removed channel loses its waiting messages; the test button skips queue and quiet hours", () =>
        {
            using var rig = new Rig();
            rig.Now = new(2026, 12, 24, 23, 0, 0, TimeSpan.Zero);
            var channel = new FakeChannel("fake", "c1", "c2");
            var hub = rig.Hub(channel);
            Quiet(hub, NotificationHub.DefaultUser, "22:00-07:00");
            rig.Options = rig.Options with { Enabled = false };
            hub.Raise(NotificationKinds.LoginBurst, "Many failed sign-ins");
            Run(hub.ProcessAsync());
            Check.Equal(0, channel.Sent.Count);
            rig.Options = rig.Options with { Enabled = true };
            var results = hub.SendTestAsync(NotificationHub.DefaultUser, "c2", CancellationToken.None).GetAwaiter().GetResult();
            Check.Equal(1, results.Count);
            Check.True(results[0].Result.Ok && channel.Sent.Single().Target == "c2" && channel.Sent[0].Message.Test, "test message to the one channel, during quiet hours");
            Check.Equal(true, hub.History(null)[0]!["test"]!.GetValue<bool>());
            Choose(hub, NotificationHub.DefaultUser, NotificationKinds.TaskFailed, "c1");
            hub.Raise(NotificationKinds.TaskFailed, "A task: failed");
            rig.Now += TimeSpan.FromMinutes(5);
            Run(hub.ProcessAsync());
            Check.Equal(1, hub.Status()["waiting"]!.GetValue<int>()); // held by quiet hours
            channel.List.RemoveAll(target => target.Id == "c1");
            hub.InvalidateTargets();
            Run(hub.ProcessAsync());
            Check.Equal(0, hub.Status()["waiting"]!.GetValue<int>());
        });
    }
}

using System.Globalization;

namespace AutoSourcarr.Core.Notifications;

/// <summary>One kind of event a user can be told about (SET-11): a stable id, a plain title and whether it is urgent.</summary>
public sealed record NotificationKind(string Id, string Title, bool Urgent, string Description);

/// <summary>
/// 0.6.1 (SET-11): the event kinds the app raises today. Ids are stable (they are stored in each user's choices and sent in
/// the webhook body). Urgent kinds (owner decision Q14: failed-login burst, failed update, failed restore) are sent at
/// once, also during quiet hours, and are on for every channel until a user turns them off. 0.6.2 added the guest
/// report (GST-5), the two kinds of guest requests (GST-3) and the duplicate pair guests voted up (GST-6). A kind in this list shows on the Notifications tab,
/// in the guide and in the tests, so a kind is added only when something can raise it.
/// </summary>
public static class NotificationKinds
{
    public const string TaskFailed = "task-failed", BackupFailed = "backup-failed", RestoreFailed = "restore-failed",
        RestoreFinished = "restore-finished", UpdateFailed = "update-failed", UpdateFinished = "update-finished",
        UpdateAvailable = "update-available", SourceAttention = "source-attention", LoginBurst = "login-burst",
        ExtensionIncompatible = "extension-incompatible", RepairProposal = "repair-proposal", GuestReport = "guest-report",
        // 0.6.2 (GST-3): a guest sent requests that wait for an admin; a request is finished (its title is in the library).
        RequestNew = "request-new", RequestDone = "request-done",
        // 0.6.2 (GST-6): guests voted a duplicate pair up to GUEST_VOTE_NOTIFY_SCORE.
        DuplicateVotes = "duplicate-votes";
    /// <summary>Not selectable: the "Send a test notification" button and the count of dropped notifications.</summary>
    public const string Test = "test", Dropped = "dropped";

    public static IReadOnlyList<NotificationKind> All { get; } =
    [
        new(LoginBurst, "Many failed sign-ins", true, "Someone tried many wrong passwords in a short time."),
        new(UpdateFailed, "An update failed", true, "An update was rolled back or could not start; AutoSourcarr runs in safe mode."),
        new(RestoreFailed, "A restore failed", true, "A backup could not be restored."),
        new(RestoreFinished, "A restore finished", false, "A backup was restored at the start."),
        new(UpdateFinished, "AutoSourcarr was updated", false, "A new version started and its database update finished."),
        new(UpdateAvailable, "A new version is available", false, "A newer AutoSourcarr version was published."),
        new(BackupFailed, "A backup failed", false, "A scheduled or automatic backup could not be made."),
        new(TaskFailed, "A task failed", false, "A background task ended with an error (not one you cancelled)."),
        new(SourceAttention, "A source needs attention", false, "A source was paused after real failures (a block, a CAPTCHA or repeated errors). Local timeouts and locked chapters never count."),
        new(ExtensionIncompatible, "An extension needs a newer AutoSourcarr", false, "An installed extension cannot run on this version."),
        new(RepairProposal, "A repair proposal is waiting", false, "A source repair found a new address and waits for your confirmation under Tasks, Repairs."),
        new(GuestReport, "A guest reported something as incorrect", false, "A guest marked a chapter or an entry as incorrect. Once per reported item, not per guest who reports it again; nothing changes until an admin confirms or dismisses it."),
        new(RequestNew, "A guest request is waiting", false, "A guest asked for titles; approve or decline them under Requests. Not sent for guests whose requests are auto-approved."),
        new(RequestDone, "A guest request is finished", false, "A requested title is in the library; the message names everyone who asked for it."),
        new(DuplicateVotes, "Guests voted a duplicate pair up", false, "The votes of guests on a duplicate pair reached the score set in GUEST_VOTE_NOTIFY_SCORE. Once per pair; nothing is merged until an admin decides under Duplicates."),
    ];

    public static NotificationKind? Find(string? id) => All.FirstOrDefault(kind => kind.Id == id);
}

/// <summary>One line of a message: an event, or equal events of one grouping window with their count and first/last time.</summary>
public sealed record NotificationItem(string Kind, string Title, string Text, bool Urgent, int Count, DateTimeOffset First, DateTimeOffset Last);

/// <summary>What a channel sends: one item, or several that waited together (quiet hours, a channel that was down).</summary>
public sealed record NotificationMessage(string Id, IReadOnlyList<NotificationItem> Items, DateTimeOffset SentAt, bool Test = false)
{
    public bool Urgent => Items.Any(item => item.Urgent);
    public string Kind => Items.Count == 1 ? Items[0].Kind : "digest";
    public string Title => Items.Count == 1 ? Line(Items[0], text: false) : Items.Count.ToString(CultureInfo.InvariantCulture) + " notifications";
    /// <summary>Plain text body: the item's text, or one line per item.</summary>
    public string Text => Items.Count == 1 ? Body(Items[0]) : string.Join("\n", Items.Select(item => "- " + Line(item, text: true)));

    private static string Line(NotificationItem item, bool text) =>
        item.Title + (item.Count > 1 ? " (" + item.Count.ToString(CultureInfo.InvariantCulture) + " times)" : "") + (text && item.Text.Length > 0 ? ": " + item.Text : "");

    private static string Body(NotificationItem item) => item.Count <= 1 ? item.Text
        : item.Text + (item.Text.Length > 0 ? "\n" : "") + "Happened " + item.Count.ToString(CultureInfo.InvariantCulture) + " times between "
            + Stamp(item.First) + " and " + Stamp(item.Last) + ".";

    internal static string Stamp(DateTimeOffset value) => value.UtcDateTime.ToString("yyyy-MM-dd HH:mm", CultureInfo.InvariantCulture) + " UTC";
}

/// <summary>
/// One address a channel can send to. <see cref="Choice"/> is what a user ticks per event kind (a connection's id; a
/// later push channel uses one choice "push" for all of a user's devices). <see cref="User"/> is set when the address
/// belongs to one user only (a push device): then only that user's choices count for it.
/// </summary>
public sealed record NotificationTarget(string Id, string Choice, string Type, string Label, string? User = null);

/// <summary>Result of one send. <see cref="RetryAfter"/>: the service asked to wait (Discord 429). <see cref="Permanent"/>: retrying cannot help.</summary>
public sealed record ChannelResult(bool Ok, string Error = "", TimeSpan? RetryAfter = null, bool Permanent = false)
{
    public static ChannelResult Sent { get; } = new(true);
    public static ChannelResult Fail(string error, TimeSpan? retryAfter = null, bool permanent = false) => new(false, error, retryAfter, permanent);
}

/// <summary>
/// A way to deliver messages. The hub knows nothing else about a channel: Discord, webhook and email list their enabled
/// connections as targets; a push channel (next package) lists each user's devices. <see cref="SendAsync"/> must honour
/// cancellation; the hub also bounds it with a timeout and runs it away from the event stream.
/// </summary>
public interface INotificationChannel
{
    string Type { get; }
    string Label { get; }
    IReadOnlyList<NotificationTarget> Targets();
    Task<ChannelResult> SendAsync(NotificationTarget target, NotificationMessage message, CancellationToken cancellationToken);
}

/// <summary>Quiet hours as two times of day in the server's time zone; the end may be on the next day (22:00 to 07:00).</summary>
public sealed record QuietHours(TimeOnly Start, TimeOnly End)
{
    /// <summary>"HH:mm-HH:mm"; null for empty, "off", equal times or anything else.</summary>
    public static QuietHours? Parse(string? text)
    {
        var parts = (text ?? "").Trim().Split('-');
        if (parts.Length != 2 || !Time(parts[0], out var start) || !Time(parts[1], out var end) || start == end) return null;
        return new(start, end);
    }

    private static bool Time(string text, out TimeOnly time) =>
        TimeOnly.TryParseExact(text.Trim(), ["HH:mm", "H:mm"], CultureInfo.InvariantCulture, DateTimeStyles.None, out time);

    public override string ToString() => Start.ToString("HH:mm", CultureInfo.InvariantCulture) + "-" + End.ToString("HH:mm", CultureInfo.InvariantCulture);

    /// <summary>When the quiet hours that hold at <paramref name="now"/> end; null when it is not quiet now.</summary>
    public DateTimeOffset? EndsAt(DateTimeOffset now, TimeZoneInfo zone)
    {
        var local = TimeZoneInfo.ConvertTime(now, zone);
        var time = TimeOnly.FromDateTime(local.DateTime);
        var quiet = Start < End ? time >= Start && time < End : time >= Start || time < End;
        if (!quiet) return null;
        var day = Start < End || time < End ? local.Date : local.Date.AddDays(1);
        var end = DateTime.SpecifyKind(day + End.ToTimeSpan(), DateTimeKind.Unspecified);
        // A clock change can skip the end time: the next valid hour ends the quiet hours then.
        while (zone.IsInvalidTime(end)) end = end.AddMinutes(30);
        var result = new DateTimeOffset(end, zone.GetUtcOffset(end));
        return result > now ? result : now;
    }
}

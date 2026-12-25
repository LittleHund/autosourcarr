using System.Globalization;
using AutoSourcarr.Core.Unicode;

namespace AutoSourcarr.Core.Guests.Requests;

/// <summary>
/// Who sent a request (GST-2): the identity everything per guest is counted on (<c>guest:&lt;invite id&gt;</c>,
/// <c>account:&lt;id&gt;</c>, <c>authelia:&lt;name&gt;</c>), the name shown for it, and the groups the sign-in portal named
/// for this request (empty for an invite or a guest account).
/// </summary>
public sealed record GuestRequester(string Key, string Name, IReadOnlyList<string> Groups);

/// <summary>
/// 0.6.2 (GST-3, GST-4): the six request settings as they are in force. Lists name a guest by its identity
/// (<c>guest:…</c>, <c>account:…</c>, <c>authelia:…</c>) or, for guests of the sign-in portal, by a group
/// (<c>group:family</c>), compared without case; never by the name shown, which is not unique across guest kinds. A value that cannot be read gives nobody more than the defaults (fail closed): no auto-approval,
/// the general limit.
/// </summary>
/// <param name="Limit">Titles a guest may request in <paramref name="LimitDays"/> days; 0 = no limit.</param>
/// <param name="Limits">Per user or group: the entry as written (folded) and its limit (0 = no limit).</param>
/// <param name="AutoApprove">Users and groups whose requests skip the queue (folded).</param>
/// <param name="AutoApproveUnlimited">Auto-approved guests have no request limit.</param>
public sealed record GuestRequestOptions(bool Enabled, int Limit, int LimitDays, IReadOnlyDictionary<string, int> Limits, IReadOnlySet<string> AutoApprove, bool AutoApproveUnlimited)
{
    public const string EnabledKey = "GUEST_REQUESTS", LimitKey = "GUEST_REQUEST_LIMIT", LimitDaysKey = "GUEST_REQUEST_LIMIT_DAYS",
        LimitsKey = "GUEST_REQUEST_LIMITS", AutoApproveKey = "GUEST_REQUEST_AUTO_APPROVE", AutoApproveUnlimitedKey = "GUEST_REQUEST_AUTO_APPROVE_UNLIMITED";
    /// <summary>Every request setting. They are set by admins (GST-4), not by a script key: the settings gate asks here.</summary>
    public static readonly IReadOnlyList<string> Keys = [EnabledKey, LimitKey, LimitDaysKey, LimitsKey, AutoApproveKey, AutoApproveUnlimitedKey];
    public const int DefaultLimit = 20, MaximumLimit = 100_000, DefaultLimitDays = 7, MinimumLimitDays = 1, MaximumLimitDays = 365;
    public const string GroupPrefix = "group:";
    private static readonly string[] IdentityPrefixes = ["guest:", "account:", "authelia:"];

    public static GuestRequestOptions Default { get; } = new(true, DefaultLimit, DefaultLimitDays, new Dictionary<string, int>(), new HashSet<string>(), true);

    public static GuestRequestOptions From(IReadOnlyDictionary<string, string?> values)
    {
        ArgumentNullException.ThrowIfNull(values);
        static bool Flag(string? text, bool fallback) => bool.TryParse(text?.Trim(), out var flag) ? flag : fallback;
        static int Number(string? text, int fallback, int minimum, int maximum) =>
            int.TryParse(text?.Trim(), NumberStyles.None, CultureInfo.InvariantCulture, out var number) && number >= minimum && number <= maximum ? number : fallback;
        var limits = new Dictionary<string, int>(StringComparer.Ordinal);
        foreach (var entry in Entries(values.GetValueOrDefault(LimitsKey)))
            if (LimitEntry(entry) is { } parsed) limits[parsed.Who] = parsed.Limit;
        return new(Flag(values.GetValueOrDefault(EnabledKey), true),
            Number(values.GetValueOrDefault(LimitKey), DefaultLimit, 0, MaximumLimit),
            Number(values.GetValueOrDefault(LimitDaysKey), DefaultLimitDays, MinimumLimitDays, MaximumLimitDays),
            limits, Entries(values.GetValueOrDefault(AutoApproveKey)).Select(Fold).Where(Bound).ToHashSet(StringComparer.Ordinal),
            Flag(values.GetValueOrDefault(AutoApproveUnlimitedKey), true));
    }

    private static IEnumerable<string> Entries(string? text) => (text ?? "").Split(',').Select(entry => entry.Trim()).Where(entry => entry.Length > 0);
    private static string Fold(string text) => UnicodeCaseFold.Fold(text.Trim());

    private static (string Who, int Limit)? LimitEntry(string entry)
    {
        var cut = entry.LastIndexOf('=');
        if (cut <= 0 || !int.TryParse(entry[(cut + 1)..].Trim(), NumberStyles.None, CultureInfo.InvariantCulture, out var limit) || limit > MaximumLimit) return null;
        var who = Fold(entry[..cut]);
        return Bound(who) ? (who, limit) : null;
    }

    /// <summary>
    /// Whether a list entry names this guest. <c>group:x</c> is compared with the portal's groups only, and an entry that
    /// is written as an identity (<c>guest:</c>, <c>account:</c>, <c>authelia:</c>) with the identity only: a guest whose
    /// shown name happens to read like a group or like somebody's identity never matches by that name.
    /// </summary>
    private static bool Names(string entry, GuestRequester requester)
    {
        if (entry.StartsWith(GroupPrefix, StringComparison.Ordinal))
            return entry.Length > GroupPrefix.Length && requester.Groups.Any(group => Fold(group) == entry[GroupPrefix.Length..].Trim());
        // 0.6.2 (review of f86ee4b): never by the name shown. An invite's label, an account name and a portal user name
        // can be equal, so a name would give one guest what was meant for another; the identity cannot collide.
        return Bound(entry) && entry == Fold(requester.Key);
    }

    /// <summary>An entry (folded) that is bound to one guest or one group: <c>guest:x</c>, <c>account:x</c>, <c>authelia:x</c> or <c>group:x</c>.</summary>
    private static bool Bound(string entry) => IdentityPrefixes.Append(GroupPrefix).Any(prefix => entry.StartsWith(prefix, StringComparison.Ordinal) && entry.Length > prefix.Length);

    private const string HowToName = "Name a guest by its identity as the Guests and Requests lists show it (guest:..., account:..., authelia:name) or a portal group as group:name; a plain name is not accepted, because an invite, an account and a portal user can share one.";

    /// <summary>GST-3: this guest's requests skip the queue (the import itself still accepts only what its automatic gate passes).</summary>
    public bool AutoApproved(GuestRequester requester)
    {
        ArgumentNullException.ThrowIfNull(requester);
        return AutoApprove.Any(entry => Names(entry, requester));
    }

    /// <summary>
    /// GST-4: the titles this guest may request in <see cref="LimitDays"/> days; 0 = no limit. An entry for the user wins
    /// over entries for groups; of several groups the most generous one counts; without an entry the general limit.
    /// </summary>
    public int LimitFor(GuestRequester requester)
    {
        ArgumentNullException.ThrowIfNull(requester);
        if (AutoApproveUnlimited && AutoApproved(requester)) return 0;
        var own = Limits.Where(pair => !pair.Key.StartsWith(GroupPrefix, StringComparison.Ordinal) && Names(pair.Key, requester)).Select(pair => pair.Value).ToArray();
        if (own.Length > 0) return own.Contains(0) ? 0 : own.Max();
        var groups = Limits.Where(pair => pair.Key.StartsWith(GroupPrefix, StringComparison.Ordinal) && Names(pair.Key, requester)).Select(pair => pair.Value).ToArray();
        return groups.Length == 0 ? Limit : groups.Contains(0) ? 0 : groups.Max();
    }

    /// <summary>The limit check of the two numbers for the settings editor (they are not wizard fields); null when fine or another key.</summary>
    public static string? NumberProblem(string key, double number) => key switch
    {
        LimitKey when number is < 0 or > MaximumLimit => FormattableString.Invariant($"Guest request limit: use 0 (no limit) to {MaximumLimit}."),
        LimitDaysKey when number is < MinimumLimitDays or > MaximumLimitDays => FormattableString.Invariant($"Guest request limit, days: use {MinimumLimitDays} to {MaximumLimitDays}."),
        _ => null,
    };

    /// <summary>The check of the two lists for the settings editor: an entry that would be ignored is refused in plain words; null when fine or another key.</summary>
    public static string? TextProblem(string key, string text)
    {
        if (key == LimitsKey)
            foreach (var entry in Entries(text))
                if (LimitEntry(entry) is null)
                    return "Guest request limits per user or group: write each entry as identity=number or group:name=number (0 = no limit), separated by commas. " + HowToName + " Not understood: " + entry;
        if (key == AutoApproveKey)
            foreach (var entry in Entries(text))
                if (!Bound(Fold(entry))) return "Auto-approved guests: " + HowToName + " Not understood: " + entry;
        return null;
    }
}

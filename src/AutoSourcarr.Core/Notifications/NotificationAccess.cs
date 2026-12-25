using System.Globalization;
using System.Text.Json.Nodes;

namespace AutoSourcarr.Core.Notifications;

/// <summary>The accounts as the notifications need them: the profile key of every enabled admin and owner account with
/// its session epoch, and the profile key of an owner who signs in through the sign-in portal (else null).</summary>
/// <param name="Keys">0.6.1 (audit p11c): the profile keys ("key:id") of the admin keys that are not revoked; null in a host without keys.</param>
public sealed record NotificationAccounts(IReadOnlyDictionary<string, long> Admins, string? ExternalOwner, IReadOnlySet<string>? Keys = null);

/// <summary>
/// 0.6.1 (audit p11b): who may still receive notifications. A notification tells of failed tasks, sign-in attempts
/// and sources, so a user's saved choices and push devices only count while that user is an admin or the owner now:
/// <list type="bullet">
/// <item>An account ("account:id"): it exists, is enabled and its role is admin or owner. Asked from the account
/// store at every use, so deleting, disabling or demoting an account ends it at once.</item>
/// <item>The owner who signs in through the sign-in portal: as long as that account is the owner.</item>
/// <item>Every other profile (a user of the sign-in portal, who has no account row; the shared profile of the admin
/// token): the last time a request of theirs had admin reach is kept in <c>notifications/access.json</c>. They
/// receive while that is at most <see cref="Window"/> old; the first request that arrives under their name without
/// admin reach ends it at once and raises <see cref="Revoked"/> (their push devices are removed).</item>
/// </list>
/// While the accounts are not open yet (<see cref="Ready"/> false) nobody may receive and nothing is removed.
/// </summary>
public sealed class NotificationAccess
{
    /// <summary>How long a profile without an account keeps receiving after its last request with admin reach. A user
    /// removed at the sign-in portal simply never comes back, so this is what ends their notifications; the same 30
    /// days an account's sign-in lasts without a visit.</summary>
    public static readonly TimeSpan Window = TimeSpan.FromDays(30);
    /// <summary>A profile's time is refreshed in memory at most this often, and written when the saved one is older than <see cref="WriteEvery"/>.</summary>
    public static readonly TimeSpan RefreshEvery = TimeSpan.FromMinutes(1), WriteEvery = TimeSpan.FromHours(1);
    public const int MaxProfiles = 500;
    private readonly string? _path;
    private readonly Func<NotificationAccounts?> _accounts;
    private readonly Func<DateTimeOffset> _clock;
    private readonly object _gate = new();
    private readonly Dictionary<string, (DateTimeOffset Seen, DateTimeOffset Written)> _seen = new(StringComparer.Ordinal);

    /// <param name="known">Profiles that already have saved choices or devices. When there is no access file yet (the
    /// first start with this rule) they count as seen now, so nobody loses notifications by the update itself; the
    /// 30 days start then.</param>
    public NotificationAccess(string? directory, Func<NotificationAccounts?> accounts, IEnumerable<string>? known = null, Func<DateTimeOffset>? clock = null)
    {
        _path = directory is null ? null : Path.Combine(directory, "access.json");
        _accounts = accounts; _clock = clock ?? (() => DateTimeOffset.UtcNow);
        if (NotificationFiles.Read(_path) is { } saved)
        {
            foreach (var (key, value) in saved["seen"] as JsonObject ?? [])
                if (_seen.Count < MaxProfiles && value is JsonValue text && text.TryGetValue<string>(out var stamp)
                    && DateTimeOffset.TryParse(stamp, CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal, out var at)) _seen[key] = (at, at);
            return;
        }
        var now = _clock();
        foreach (var key in known ?? [])
            if (_seen.Count < MaxProfiles && !IsAccount(key)) _seen[key] = (now, now);
        if (_seen.Count > 0) try { Write(); } catch (Exception error) when (error is IOException or UnauthorizedAccessException) { }
    }

    /// <summary>A profile without an account lost its admin reach (seen without it).</summary>
    public event Action<string>? Revoked;

    public bool Ready => Accounts() is not null;

    public static bool IsAccount(string user) => user.StartsWith("account:", StringComparison.Ordinal);

    /// <summary>0.6.1 (audit p11c): the profile of an API key (the prefix and the key's id).</summary>
    public const string KeyPrefix = "key:";

    /// <summary>
    /// 0.6.1 (audit p11c): only a person's profile holds push devices: an account, or a user of the sign-in portal.
    /// The admin token and keys are credentials that can be regenerated or revoked without any sign-in to end, so a
    /// device enabled under them would keep receiving; they cannot enable one, and one saved earlier is removed.
    /// </summary>
    public static bool HoldsDevices(string user) => IsAccount(user) || user.StartsWith("authelia:", StringComparison.Ordinal);

    /// <summary>True only for a current admin or owner (see the class text). Never throws.</summary>
    public bool MayReceive(string user)
    {
        if (string.IsNullOrEmpty(user) || Accounts() is not { } accounts) return false;
        if (IsAccount(user)) return accounts.Admins.ContainsKey(user);
        if (user == accounts.ExternalOwner) return true;
        // A key's profile ends with the key (revoked or removed), whatever was seen of it.
        if (user.StartsWith(KeyPrefix, StringComparison.Ordinal) && accounts.Keys?.Contains(user) != true) return false;
        lock (_gate) return _seen.TryGetValue(user, out var found) && _clock() - found.Seen <= Window;
    }

    /// <summary>The sign-in generation a push device is tied to: the account's session epoch (it moves on sign-out, a new
    /// password, removal), 0 for a profile without an account.</summary>
    public long Session(string user) => IsAccount(user) && Accounts() is { } accounts && accounts.Admins.TryGetValue(user, out var epoch) ? epoch : 0;

    /// <summary>
    /// Called for requests of a profile without an account, with whether the request had admin reach. Cheap: a
    /// dictionary look-up; the time moves at most once a minute and the file is written at most once an hour per
    /// profile (and when a profile is new or ends).
    /// </summary>
    public void Seen(string user, bool admin)
    {
        if (string.IsNullOrEmpty(user) || user.Length > 300 || IsAccount(user)) return;
        var now = _clock(); var write = false; var revoked = false;
        lock (_gate)
        {
            var known = _seen.TryGetValue(user, out var found);
            if (!admin)
            {
                if (!known) return;
                _seen.Remove(user); write = revoked = true;
            }
            else if (!known || now - found.Seen >= RefreshEvery || now < found.Seen)
            {
                if (!known && _seen.Count >= MaxProfiles) _seen.Remove(_seen.MinBy(pair => pair.Value.Seen).Key);
                write = !known || now - found.Written >= WriteEvery || now < found.Written;
                _seen[user] = (now, write ? now : found.Written);
            }
            if (write) try { Write(); } catch (Exception error) when (error is IOException or UnauthorizedAccessException) { }
        }
        if (revoked) Revoked?.Invoke(user);
    }

    private NotificationAccounts? Accounts()
    {
        try { return _accounts(); }
        catch (Exception error) when (error is not OutOfMemoryException) { return null; }
    }

    private void Write()
    {
        var seen = new JsonObject();
        foreach (var (key, value) in _seen) seen[key] = value.Seen.ToUniversalTime().ToString("O", CultureInfo.InvariantCulture);
        NotificationFiles.Write(_path, new JsonObject { ["version"] = 1, ["seen"] = seen });
    }
}

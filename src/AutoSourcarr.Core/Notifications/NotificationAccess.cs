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
    // 0.6.1 (audit p11d): the revocation generation. _revocations counts every request seen without admin reach;
    // _revokedAt is the count at a profile's latest one; _floor stands in for the entries dropped at the cap.
    // _swept: the profiles whose devices went at such a request and that had no sign-in standing since (the event is not raised again for them).
    private readonly Dictionary<string, long> _revokedAt = new(StringComparer.Ordinal);
    private readonly HashSet<string> _swept = new(StringComparer.Ordinal);
    private long _revocations, _floor;
    public const int MaxRevoked = 2000;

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
    public static bool HoldsDevices(string user) => IsAccount(user) || user.StartsWith(PortalPrefix, StringComparison.Ordinal);

    public const string PortalPrefix = "authelia:";

    /// <summary>0.6.1 (audit p11d): the profile key of a user of the sign-in portal, by the name the trusted proxy gave (the key 0.4.x used).</summary>
    public static string Portal(string name) => PortalPrefix + Unicode.UnicodeCaseFold.Fold(name);

    /// <summary>
    /// 0.6.1 (audit p11d): taken for a request before it is authenticated. A profile without an account has no session
    /// epoch, so this is what orders a request against a revocation: <see cref="Current"/> is false for a stamp taken
    /// before the profile was last seen without admin reach. Kept in memory only: a request does not outlive the
    /// process, and what a revocation removed (the profile's time, its devices) is in the files.
    /// </summary>
    public long Stamp() { lock (_gate) return _revocations; }

    /// <summary>False when <paramref name="user"/> was seen without admin reach after <paramref name="stamp"/> was taken:
    /// the request was authenticated before the rights ended and may not add a device or refresh the profile's time.</summary>
    public bool Current(string user, long stamp) { lock (_gate) return CurrentLocked(user, stamp); }

    private bool CurrentLocked(string user, long stamp) => stamp >= Math.Max(_floor, _revokedAt.GetValueOrDefault(user));

    /// <summary>Asked inside the save lock of a new push device: the sign-in its request was authenticated with still
    /// stands. An account: its session epoch is <paramref name="session"/>. Any other profile: <see cref="Current"/>.</summary>
    public bool SignInStands(string user, long session, long stamp)
    {
        if (IsAccount(user)) return Session(user) == session;
        lock (_gate)
        {
            if (!CurrentLocked(user, stamp)) return false;
            // A device is about to be saved: the next request without admin reach removes it again.
            _swept.Remove(user);
            return true;
        }
    }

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
    /// <param name="stamp">0.6.1 (audit p11d): <see cref="Stamp"/> as taken before the request was authenticated. A request
    /// with admin reach whose stamp is older than the profile's latest revocation is ignored: it was authenticated
    /// before the rights ended and must not bring them back. Null (tests, the first start) counts as taken now.</param>
    public void Seen(string user, bool admin, long? stamp = null)
    {
        if (string.IsNullOrEmpty(user) || user.Length > 300 || IsAccount(user)) return;
        var now = _clock(); var write = false; var revoked = false;
        lock (_gate)
        {
            var known = _seen.TryGetValue(user, out var found);
            if (!admin)
            {
                // Every such request moves the generation, also for a profile that has no time saved (a request with
                // admin reach may still be on its way); the first one since a sign-in stood removes whatever devices are left.
                var at = ++_revocations;
                if (!_revokedAt.ContainsKey(user) && _revokedAt.Count >= MaxRevoked) { _revokedAt.Clear(); _swept.Clear(); _floor = at; }
                _revokedAt[user] = at;
                if (!_swept.Add(user) && !known) return;
                if (known) { _seen.Remove(user); write = true; }
                revoked = true;
            }
            else if (stamp is { } taken && !CurrentLocked(user, taken)) return;
            else if (!known || now - found.Seen >= RefreshEvery || now < found.Seen)
            {
                _swept.Remove(user);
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

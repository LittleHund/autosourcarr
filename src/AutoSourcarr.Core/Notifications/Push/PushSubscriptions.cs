using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json.Nodes;

namespace AutoSourcarr.Core.Notifications.Push;

/// <summary>One browser or installed app that asked for push messages. <see cref="Id"/> is derived from the endpoint, so a device can find itself in the list.</summary>
public sealed record PushDevice(string Id, string Endpoint, string P256dh, string Auth, string Name, DateTimeOffset Created)
{
    public DateTimeOffset? LastSent { get; init; }
    public string LastError { get; init; } = "";
    /// <summary>0.6.1 (audit p11b): the sign-in generation of the account that enabled the device (its session epoch; 0
    /// for a profile without an account). When the account signs out, changes its password or is removed, the epoch
    /// moves and the device goes: a shared computer does not keep receiving after "Sign out".</summary>
    public long Session { get; init; }
}

/// <summary>0.6.1 (audit p11c): the sign-in a subscription was sent with ended before it was saved.</summary>
public sealed class PushSignInEndedException() : Exception("Your sign-in ended while the device was being enabled. Sign in again and enable notifications once more.");

/// <summary>
/// 0.6.1 (SET-11, web push): each user's push devices in <c>notifications/push-subscriptions.json</c> under the data
/// folder, keyed by the same profile key as the notification choices. A file for the same reasons as those choices
/// (readable in safe mode, no migration). An entry is an address at the browser vendor's push service plus the two
/// public values the browser made for encryption; nobody can send to it without this instance's VAPID private key,
/// which is why the file is not encrypted. Also holds the per-user choice "hide details on the lock screen" (on
/// until switched off).
/// </summary>
public sealed class PushSubscriptions
{
    public const int MaxUsers = 500, MaxDevicesPerUser = 20, MaxEndpointLength = 2048;
    private readonly string? _path;
    private readonly object _gate = new();
    private readonly Dictionary<string, UserDevices> _users = new(StringComparer.Ordinal);
    private readonly List<(string User, string Name, string Reason)> _refused = [];

    public PushSubscriptions(string? directory)
    {
        _path = directory is null ? null : Path.Combine(directory, "push-subscriptions.json");
        if (NotificationFiles.Read(_path)?["users"] is not JsonObject users) return;
        foreach (var (key, value) in users)
        {
            if (value is not JsonObject row || _users.Count >= MaxUsers) continue;
            var user = new UserDevices { HideDetails = row["hide_details"] is not JsonValue flag || !flag.TryGetValue<bool>(out var hide) || hide };
            foreach (var saved in (row["devices"] as JsonArray ?? []).OfType<JsonObject>())
            {
                // 0.6.1 (audit p11b): an entry from before the push-service rule, or typed into the file by hand, is
                // not kept: it is never sent to, and the next listing says so and writes the file without it.
                if (Problem(Text(saved, "endpoint"), Text(saved, "p256dh"), Text(saved, "auth")) is { } problem) { if (_refused.Count < 50) _refused.Add((key, DeviceLabel(Text(saved, "name")), problem)); }
                else if (user.Devices.Count < MaxDevicesPerUser)
                    user.Devices.Add(new(DeviceId(Text(saved, "endpoint")), Text(saved, "endpoint"), Text(saved, "p256dh"), Text(saved, "auth"), DeviceLabel(Text(saved, "name")), Time(saved, "created") ?? DateTimeOffset.UnixEpoch)
                    { LastSent = Time(saved, "last_sent"), LastError = Text(saved, "last_error"), Session = saved["session"] is JsonValue number && number.TryGetValue<long>(out var session) ? session : 0 });
            }
            _users[key] = user;
        }
    }

    /// <summary>The saved devices that were refused when the file was read (once): who, the device's name and why. The file is written without them.</summary>
    public IReadOnlyList<(string User, string Name, string Reason)> TakeRefused()
    {
        lock (_gate)
        {
            if (_refused.Count == 0) return [];
            var refused = _refused.ToArray(); _refused.Clear();
            try { Write(); } catch (Exception failure) when (failure is IOException or UnauthorizedAccessException) { }
            return refused;
        }
    }

    /// <summary>The users that have a row here (devices or the hide-details choice).</summary>
    public IReadOnlyList<string> Users() { lock (_gate) return _users.Keys.ToArray(); }

    /// <summary>A short tag of a user for a target id and the owner's device list: it says nothing about the profile key.</summary>
    public static string UserTag(string user) => Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes("push-user\n" + user)))[..12];

    private static string DeviceLabel(string name) => name.Length > 60 ? name[..60] : name;

    /// <summary>Raised after a device was added or removed (the hub forgets its cached targets).</summary>
    public event Action? Changed;

    public static string DeviceId(string endpoint) => Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(endpoint)))[..16];

    /// <summary>
    /// What is wrong with a subscription a browser sent, or null. The endpoint is chosen by the browser and is always
    /// at its vendor's push service: only https on the default port at one of <see cref="PushServices.Hosts"/>
    /// (0.6.1, audit p11b: by name, because any other name could lead into the LAN or to the app itself).
    /// </summary>
    public static string? Problem(string endpoint, string p256dh, string auth)
    {
        if (PushServices.Problem(endpoint) is { } address) return address;
        try
        {
            if (WebPushCrypto.Decode(p256dh) is not { Length: WebPushCrypto.PublicKeyLength } key) return "The subscription's public key (p256dh) is not a P-256 key.";
            // Importing the key checks that the point is on the curve.
            using var point = WebPushCrypto.Import(key);
        }
        catch (CryptographicException) { return "The subscription's public key (p256dh) is not a P-256 key."; }
        return WebPushCrypto.Decode(auth) is { Length: WebPushCrypto.AuthSecretLength } ? null : "The subscription's authentication secret must be 16 bytes.";
    }

    public IReadOnlyList<PushDevice> Devices(string user) { lock (_gate) return _users.TryGetValue(user, out var found) ? found.Devices.ToArray() : []; }

    public IReadOnlyList<(string User, PushDevice Device)> All()
    {
        lock (_gate) return _users.SelectMany(pair => pair.Value.Devices.Select(device => (pair.Key, device))).ToArray();
    }

    /// <summary>On until the user switches it off: a message then says only what kind of event it is.</summary>
    public bool HideDetails(string user) { lock (_gate) return !_users.TryGetValue(user, out var found) || found.HideDetails; }

    public void SetHideDetails(string user, bool hide)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(user);
        lock (_gate) { Of(user).HideDetails = hide; Write(); }
    }

    /// <summary>
    /// Adds the device to the user, or refreshes it. An endpoint is one browser profile: when another user subscribes
    /// in that same browser the device moves to them, so nobody keeps receiving on a device someone else now uses.
    /// </summary>
    /// <param name="session">The sign-in generation the device is tied to: the one the request was authenticated with.</param>
    /// <param name="stands">0.6.1 (audit p11c, p11d): asked inside the save lock: the sign-in the request was authenticated with
    /// still stands (an account: its session epoch is still <paramref name="session"/>; a user of the sign-in portal: not
    /// seen without admin reach since). False: it ended while the request was on its way, nothing is saved and
    /// <see cref="PushSignInEndedException"/> is thrown. A sign-in that ends after this check removes the device itself
    /// (the revocation waits for this lock) or leaves one with the old generation, which the next sweep removes.</param>
    public PushDevice Add(string user, string endpoint, string p256dh, string auth, string name, DateTimeOffset now, long session = 0, Func<bool>? stands = null)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(user);
        if (Problem(endpoint, p256dh, auth) is { } problem) throw new ArgumentException(problem);
        var id = DeviceId(endpoint);
        PushDevice device;
        lock (_gate)
        {
            if (stands is not null && !stands()) throw new PushSignInEndedException();
            var own = Of(user);
            var before = own.Devices.FirstOrDefault(item => item.Id == id);
            if (before is null && own.Devices.Count >= MaxDevicesPerUser) throw new ArgumentException("You already have " + MaxDevicesPerUser.ToString(CultureInfo.InvariantCulture) + " devices. Remove one first.");
            foreach (var other in _users.Values) other.Devices.RemoveAll(item => item.Id == id);
            device = new(id, endpoint, p256dh, auth, DeviceLabel(name), before?.Created ?? now) { LastSent = before?.LastSent, Session = session };
            own.Devices.Add(device);
            Write();
        }
        Changed?.Invoke();
        return device;
    }

    /// <summary>Removes one of the user's own devices; false when they have none with this id.</summary>
    public bool Remove(string user, string id)
    {
        lock (_gate)
        {
            if (!_users.TryGetValue(user, out var found) || found.Devices.RemoveAll(item => item.Id == id) == 0) return false;
            Write();
        }
        Changed?.Invoke();
        return true;
    }

    /// <summary>The push service said the subscription is gone (404 or 410): it is removed whoever owns it.</summary>
    public void Expired(string id)
    {
        lock (_gate)
        {
            if (_users.Values.Sum(user => user.Devices.RemoveAll(item => item.Id == id)) == 0) return;
            Write();
        }
        Changed?.Invoke();
    }

    /// <summary>0.6.1 (audit p11b): all devices of one user go (the account was removed, disabled or demoted, or a
    /// sign-in portal user was seen without admin reach). Their hide-details choice goes too. Returns how many devices.</summary>
    public int RemoveUser(string user)
    {
        int removed;
        lock (_gate)
        {
            if (!_users.Remove(user, out var found)) return 0;
            removed = found.Devices.Count;
            Write();
        }
        Changed?.Invoke();
        return removed;
    }

    /// <summary>0.6.1 (audit p11c): the devices of one user go, their hide-details choice stays. Returns how many.</summary>
    public int RemoveDevices(string user)
    {
        int removed;
        lock (_gate)
        {
            if (!_users.TryGetValue(user, out var found) || found.Devices.Count == 0) return 0;
            removed = found.Devices.Count; found.Devices.Clear();
            Write();
        }
        Changed?.Invoke();
        return removed;
    }

    /// <summary>0.6.1 (audit p11b): removes the devices whose sign-in generation is not the user's current one (signed
    /// out, new password). Returns the removed ones.</summary>
    public IReadOnlyList<(string User, PushDevice Device)> RemoveStale(Func<string, long> session)
    {
        var removed = new List<(string, PushDevice)>();
        lock (_gate)
        {
            foreach (var (key, user) in _users)
            {
                if (user.Devices.Count == 0) continue;
                var current = session(key);
                foreach (var device in user.Devices.Where(device => device.Session != current).ToArray()) { user.Devices.Remove(device); removed.Add((key, device)); }
            }
            if (removed.Count == 0) return [];
            Write();
        }
        Changed?.Invoke();
        return removed;
    }

    /// <summary>Every device goes: the VAPID keys were replaced, so no saved subscription can be sent to any more.</summary>
    public void Clear()
    {
        lock (_gate) { foreach (var user in _users.Values) user.Devices.Clear(); Write(); }
        Changed?.Invoke();
    }

    /// <summary>Notes the result of a send for the device list ("last sent", "last problem"). A full disk never fails a send.</summary>
    public void Result(string id, DateTimeOffset now, string error)
    {
        lock (_gate)
        {
            foreach (var user in _users.Values)
                for (var index = 0; index < user.Devices.Count; index++)
                    if (user.Devices[index].Id == id)
                        user.Devices[index] = user.Devices[index] with { LastSent = error.Length == 0 ? now : user.Devices[index].LastSent, LastError = error };
            try { Write(); } catch (Exception failure) when (failure is IOException or UnauthorizedAccessException) { }
        }
    }

    private UserDevices Of(string user)
    {
        if (_users.TryGetValue(user, out var found)) return found;
        if (_users.Count >= MaxUsers) throw new ArgumentException("Too many users have push devices.");
        return _users[user] = new UserDevices();
    }

    private void Write()
    {
        var users = new JsonObject();
        foreach (var (key, user) in _users)
            users[key] = new JsonObject
            {
                ["hide_details"] = user.HideDetails,
                ["devices"] = new JsonArray(user.Devices.Select(device => (JsonNode?)new JsonObject
                {
                    ["endpoint"] = device.Endpoint, ["p256dh"] = device.P256dh, ["auth"] = device.Auth, ["name"] = device.Name, ["created"] = Stamp(device.Created), ["session"] = device.Session,
                    ["last_sent"] = device.LastSent is { } sent ? Stamp(sent) : null, ["last_error"] = device.LastError,
                }).ToArray()),
            };
        NotificationFiles.Write(_path, new JsonObject { ["version"] = 1, ["users"] = users });
    }

    /// <summary>A short name for the device list from the browser's User-Agent: "Chrome on Android", "Safari on iPhone". Never the whole header.</summary>
    public static string DeviceName(string? userAgent)
    {
        var agent = userAgent ?? "";
        bool Has(string word) => agent.Contains(word, StringComparison.OrdinalIgnoreCase);
        var browser = Has("Edg/") || Has("EdgA/") || Has("EdgiOS/") ? "Edge" : Has("OPR/") ? "Opera" : Has("SamsungBrowser/") ? "Samsung Internet"
            : Has("Firefox/") || Has("FxiOS/") ? "Firefox" : Has("Chrome/") || Has("CriOS/") ? "Chrome" : Has("Safari/") ? "Safari" : "Browser";
        var system = Has("iPhone") ? "iPhone" : Has("iPad") ? "iPad" : Has("Android") ? "Android" : Has("Windows") ? "Windows" : Has("CrOS") ? "ChromeOS"
            : Has("Mac OS X") || Has("Macintosh") ? "Mac" : Has("Linux") ? "Linux" : "";
        return system.Length > 0 ? browser + " on " + system : browser;
    }

    private static string Text(JsonObject row, string name) => row[name] is JsonValue value && value.TryGetValue<string>(out var text) ? text : "";
    private static DateTimeOffset? Time(JsonObject row, string name) =>
        DateTimeOffset.TryParse(Text(row, name), CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal, out var time) ? time : null;
    private static string Stamp(DateTimeOffset value) => value.ToUniversalTime().ToString("O", CultureInfo.InvariantCulture);

    private sealed class UserDevices
    {
        public bool HideDetails { get; set; } = true;
        public List<PushDevice> Devices { get; } = [];
    }
}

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
}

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

    public PushSubscriptions(string? directory)
    {
        _path = directory is null ? null : Path.Combine(directory, "push-subscriptions.json");
        if (NotificationFiles.Read(_path)?["users"] is not JsonObject users) return;
        foreach (var (key, value) in users)
        {
            if (value is not JsonObject row || _users.Count >= MaxUsers) continue;
            var user = new UserDevices { HideDetails = row["hide_details"] is not JsonValue flag || !flag.TryGetValue<bool>(out var hide) || hide };
            foreach (var saved in (row["devices"] as JsonArray ?? []).OfType<JsonObject>())
                if (user.Devices.Count < MaxDevicesPerUser && Problem(Text(saved, "endpoint"), Text(saved, "p256dh"), Text(saved, "auth")) is null)
                    user.Devices.Add(new(DeviceId(Text(saved, "endpoint")), Text(saved, "endpoint"), Text(saved, "p256dh"), Text(saved, "auth"), Text(saved, "name"), Time(saved, "created") ?? DateTimeOffset.UnixEpoch)
                    { LastSent = Time(saved, "last_sent"), LastError = Text(saved, "last_error") });
            _users[key] = user;
        }
    }

    /// <summary>Raised after a device was added or removed (the hub forgets its cached targets).</summary>
    public event Action? Changed;

    public static string DeviceId(string endpoint) => Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(endpoint)))[..16];

    /// <summary>
    /// What is wrong with a subscription a browser sent, or null. The endpoint is chosen by the browser and is always
    /// at its vendor's push service on the internet: only https, no sign-in part, no IP address and no name without a
    /// dot, so a made-up subscription cannot point the app at the LAN or at itself.
    /// </summary>
    public static string? Problem(string endpoint, string p256dh, string auth)
    {
        if (endpoint.Length is 0 or > MaxEndpointLength || !Uri.TryCreate(endpoint, UriKind.Absolute, out var url) || url.Scheme != Uri.UriSchemeHttps)
            return "The push address must be a full https:// address.";
        if (url.UserInfo.Length > 0 || url.HostNameType != UriHostNameType.Dns || !url.Host.Contains('.', StringComparison.Ordinal) || url.IsLoopback || url.Fragment.Length > 0)
            return "The push address must be at a push service on the internet.";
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
    public PushDevice Add(string user, string endpoint, string p256dh, string auth, string name, DateTimeOffset now)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(user);
        if (Problem(endpoint, p256dh, auth) is { } problem) throw new ArgumentException(problem);
        var id = DeviceId(endpoint);
        PushDevice device;
        lock (_gate)
        {
            var own = Of(user);
            var before = own.Devices.FirstOrDefault(item => item.Id == id);
            if (before is null && own.Devices.Count >= MaxDevicesPerUser) throw new ArgumentException("You already have " + MaxDevicesPerUser.ToString(CultureInfo.InvariantCulture) + " devices. Remove one first.");
            foreach (var other in _users.Values) other.Devices.RemoveAll(item => item.Id == id);
            device = new(id, endpoint, p256dh, auth, name.Length > 60 ? name[..60] : name, before?.Created ?? now) { LastSent = before?.LastSent };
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
                    ["endpoint"] = device.Endpoint, ["p256dh"] = device.P256dh, ["auth"] = device.Auth, ["name"] = device.Name, ["created"] = Stamp(device.Created),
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

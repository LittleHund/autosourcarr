using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json.Nodes;

namespace AutoSourcarr.Core.Accounts;

/// <summary>0.6.2 (GST-2): the two guest settings as they are in force. <see cref="Enabled"/> is GUEST_ACCESS=invite.</summary>
public sealed record GuestOptions(bool Enabled, int IdleDays)
{
    public const string ModeKey = "GUEST_ACCESS", IdleDaysKey = "GUEST_TOKEN_IDLE_DAYS";
    public const string ModeOff = "off", ModeInvite = "invite";
    public const int DefaultIdleDays = 30, MinimumIdleDays = 1, MaximumIdleDays = 365;
    public static readonly GuestOptions Off = new(false, DefaultIdleDays);

    /// <summary>From the effective settings; an unknown mode is off and an idle time outside the limits is the default (fail closed).</summary>
    public static GuestOptions From(IReadOnlyDictionary<string, string?> values) => new(
        string.Equals(values.GetValueOrDefault(ModeKey)?.Trim(), ModeInvite, StringComparison.Ordinal),
        int.TryParse(values.GetValueOrDefault(IdleDaysKey), NumberStyles.None, CultureInfo.InvariantCulture, out var days)
            && days is >= MinimumIdleDays and <= MaximumIdleDays ? days : DefaultIdleDays);

    /// <summary>The limit check of GUEST_TOKEN_IDLE_DAYS for the settings editor (it is not a wizard field); null when fine or another key.</summary>
    public static string? IdleDaysProblem(string key, double number) => key == IdleDaysKey && number is < MinimumIdleDays or > MaximumIdleDays
        ? FormattableString.Invariant($"Guest device expiry: use {MinimumIdleDays} to {MaximumIdleDays} days.") : null;
}

/// <param name="LinkExpires">When the unused one-time link stops working (Unix seconds); null when there is none (used, replaced or expired).</param>
public sealed record GuestInvite(string Id, string Label, long Created, string CreatedBy, long? LinkExpires, int Devices);

/// <param name="Expires">Last use plus the idle time in force (Unix seconds).</param>
public sealed record GuestDevice(string Id, string InviteId, string Label, string Name, long Created, long LastUsed, long Expires);

/// <summary>Who a device token is: the invite is the identity (<c>guest:&lt;invite id&gt;</c>), its label the name shown.</summary>
public sealed record GuestIdentity(string InviteId, string Label, string DeviceId, string DeviceName);

/// <summary>
/// 0.6.2 (GST-1, GST-2; owner decision: invite only): guest invites and guest device tokens. They live in accounts.json
/// next to the accounts and keys (<c>guests.invites</c>, <c>guests.devices</c>), under the account lock, so a check and
/// the change it guards are one step and a failed write changes nothing (<c>Save</c>).
/// <list type="bullet">
/// <item>An admin makes an invite with a label (who it is for). The invite carries ONE unused link code at a time
/// (256 random bits, kept as its SHA-256 only, good for <see cref="LinkLifetime"/>).</item>
/// <item>Opening the link on a device exchanges the code for a device token (256 random bits, kept as its SHA-256
/// only). The code is spent in the same write that stores the device, so it works once.</item>
/// <item>A device token stops working: when it was not used for GUEST_TOKEN_IDLE_DAYS (checked at every use, with the
/// value in force; the row is removed), when it or its invite is revoked (rows removed), and when GUEST_ACCESS is not
/// "invite" (refused at every use; the rows are removed when the setting is switched off and at a start with it off).</item>
/// <item>Removed is final: nothing here can make a removed token or link valid again.</item>
/// </list>
/// Guest tokens are credentials of nobody's account: no session epoch, no two-factor, no profile of a person. They never
/// pass <see cref="WhileValid"/> (admin and owner writes).
/// </summary>
public sealed partial class AccountStore
{
    /// <summary><see cref="Caller.Via"/> of a guest device token.</summary>
    public const string GuestVia = "guest";
    public const string GuestTokenPrefix = "asg_", GuestInvitePrefix = "asi_";
    public const int MaxGuestInvites = 200, MaxGuestDevicesPerInvite = 5;
    public static readonly TimeSpan GuestLinkLifetime = TimeSpan.FromDays(7);
    public const string GuestsOff = "Guest access is switched off (GUEST_ACCESS). The owner switches it to \"invite\" under Settings, Security.";

    /// <summary>GUEST_ACCESS and GUEST_TOKEN_IDLE_DAYS as they are in force now. Called under the account lock: it must not
    /// call back into this store. Null (a host without settings): guest access is off.</summary>
    public Func<GuestOptions>? GuestPolicy { get; set; }

    private long _guestFlush;

    private GuestOptions GuestNow() => GuestPolicy?.Invoke() ?? GuestOptions.Off;

    // Under _gate. A missing or damaged "guests" part is an empty one: nobody is a guest (fail closed).
    private JsonArray GuestRows(string list)
    {
        if (_data["guests"] is not JsonObject guests) _data["guests"] = guests = new JsonObject();
        if (guests[list] is not JsonArray rows) guests[list] = rows = new JsonArray();
        return rows;
    }

    private static long Number(JsonObject row, string key) => row[key] is JsonValue value && value.TryGetValue<long>(out var number) ? number : 0;

    private static bool SameFingerprint(string stored, string fingerprint) => stored.Length > 0
        && CryptographicOperations.FixedTimeEquals(Encoding.ASCII.GetBytes(stored), Encoding.ASCII.GetBytes(fingerprint));

    private static string DeviceName(string? name)
    {
        name = new string((name ?? "").Where(character => !char.IsControl(character)).ToArray()).Trim();
        return name.Length == 0 ? "Device" : name.Length > 40 ? name[..40] : name;
    }

    private static bool Idle(JsonObject device, GuestOptions options, long now) => now - Number(device, "last_used") >= options.IdleDays * 86400L;

    // Under _gate, without Save. Devices past their idle time, devices without an invite, and link codes past their time.
    private bool SweepGuestRows(GuestOptions options, long now)
    {
        var changed = false;
        var invites = GuestRows("invites"); var devices = GuestRows("devices");
        var known = invites.OfType<JsonObject>().Select(row => Text(row, "id")).ToHashSet(StringComparer.Ordinal);
        foreach (var device in devices.OfType<JsonObject>().Where(row => Idle(row, options, now) || !known.Contains(Text(row, "invite"))).ToArray())
        { devices.Remove(device); changed = true; }
        foreach (var invite in invites.OfType<JsonObject>().Where(row => Text(row, "link").Length > 0 && Number(row, "link_expires") <= now))
        { invite["link"] = ""; invite["link_expires"] = 0; changed = true; }
        return changed;
    }

    // Under _gate. What the sweep removed is written; when that fails the rows stay in the file (and in memory again) and
    // are refused where they are used: a device by its idle time, a link by its time. Never a reason to fail the caller.
    private void SweepGuestsNow(GuestOptions options, long now)
    {
        if (!SweepGuestRows(options, now)) return;
        try { Save(credentials: false); } catch (AccountException error) when (error.NotSaved) { }
    }

    /// <summary>The invites and devices as an admin lists them: never a code, a token or a fingerprint.</summary>
    public (IReadOnlyList<GuestInvite> Invites, IReadOnlyList<GuestDevice> Devices) Guests()
    {
        lock (_gate)
        {
            var options = GuestNow(); var now = _clock();
            SweepGuestsNow(options, now);
            var devices = GuestRows("devices").OfType<JsonObject>().ToArray();
            var labels = GuestRows("invites").OfType<JsonObject>().ToDictionary(row => Text(row, "id"), row => Text(row, "label"), StringComparer.Ordinal);
            return (GuestRows("invites").OfType<JsonObject>().Select(row => ToInvite(row, devices)).ToArray(),
                devices.Select(row => new GuestDevice(Text(row, "id"), Text(row, "invite"), labels.GetValueOrDefault(Text(row, "invite"), ""), Text(row, "name"),
                    Number(row, "created"), Number(row, "last_used"), Number(row, "last_used") + options.IdleDays * 86400L)).ToArray());
        }
    }

    private static GuestInvite ToInvite(JsonObject row, IEnumerable<JsonObject> devices) => new(Text(row, "id"), Text(row, "label"), Number(row, "created"), Text(row, "created_by"),
        Text(row, "link").Length > 0 ? Number(row, "link_expires") : null, devices.Count(device => Text(device, "invite") == Text(row, "id")));

    /// <summary>A new invite for one person or device. The code of its one-time link is returned only here.</summary>
    public (GuestInvite Invite, string Code) CreateGuestInvite(string label, string createdBy)
    {
        label = CleanName(label);
        lock (_gate)
        {
            var options = GuestNow(); var now = _clock();
            if (!options.Enabled) throw new AccountException(GuestsOff);
            SweepGuestRows(options, now);
            var invites = GuestRows("invites");
            if (invites.Count >= MaxGuestInvites) throw new AccountException("There are already " + MaxGuestInvites.ToString(CultureInfo.InvariantCulture) + " guest invites; revoke one first.");
            if (invites.OfType<JsonObject>().Any(row => string.Equals(Text(row, "label"), label, StringComparison.OrdinalIgnoreCase)))
                throw new AccountException("A guest invite with this label already exists. Make a new link for it, or use another label.");
            var code = PasswordHashing.NewSecret(GuestInvitePrefix);
            var row = new JsonObject
            {
                ["id"] = Convert.ToHexStringLower(RandomNumberGenerator.GetBytes(8)), ["label"] = label, ["created"] = now,
                ["created_by"] = createdBy.Length > 64 ? createdBy[..64] : createdBy,
                ["link"] = PasswordHashing.Fingerprint(code), ["link_expires"] = now + (long)GuestLinkLifetime.TotalSeconds,
            };
            invites.Add(row);
            Save();
            return (ToInvite(row, []), code);
        }
    }

    /// <summary>A new one-time link for an invite that exists (another device of the same person, or a link that was lost
    /// or expired); an unused older link of the invite stops working. Null: no such invite.</summary>
    public string? RenewGuestInviteLink(string inviteId)
    {
        lock (_gate)
        {
            var options = GuestNow(); var now = _clock();
            if (!options.Enabled) throw new AccountException(GuestsOff);
            SweepGuestRows(options, now);
            if (GuestRows("invites").OfType<JsonObject>().FirstOrDefault(row => Text(row, "id") == inviteId) is not { } invite) return null;
            if (GuestRows("devices").OfType<JsonObject>().Count(row => Text(row, "invite") == inviteId) >= MaxGuestDevicesPerInvite)
                throw new AccountException("This invite already has " + MaxGuestDevicesPerInvite.ToString(CultureInfo.InvariantCulture) + " devices; revoke one first.");
            var code = PasswordHashing.NewSecret(GuestInvitePrefix);
            invite["link"] = PasswordHashing.Fingerprint(code); invite["link_expires"] = now + (long)GuestLinkLifetime.TotalSeconds;
            Save();
            return code;
        }
    }

    /// <summary>
    /// Exchanges the code of an invite link for a device token (returned only here). One step under the account lock:
    /// guest access is on, the code is the invite's unused one and not past its time, the invite has room; then the code
    /// is spent and the device stored in the same write. Null: refused (the caller answers one text for every reason).
    /// </summary>
    public (GuestDevice Device, string Token)? ExchangeGuestInvite(string? code, string? deviceName)
    {
        if (string.IsNullOrEmpty(code) || code.Length > 256 || !code.StartsWith(GuestInvitePrefix, StringComparison.Ordinal)) return null;
        var fingerprint = PasswordHashing.Fingerprint(code);
        lock (_gate)
        {
            var options = GuestNow(); var now = _clock();
            if (!options.Enabled) return null;
            SweepGuestsNow(options, now);
            JsonObject? invite = null;
            foreach (var row in GuestRows("invites").OfType<JsonObject>()) if (SameFingerprint(Text(row, "link"), fingerprint)) invite = row;
            // The time is asked here too: the sweep above may not have been written (then its rows are back).
            if (invite is null || Number(invite, "link_expires") <= now) return null;
            var devices = GuestRows("devices");
            if (devices.OfType<JsonObject>().Count(row => Text(row, "invite") == Text(invite, "id")) >= MaxGuestDevicesPerInvite) return null;
            var token = PasswordHashing.NewSecret(GuestTokenPrefix);
            var device = new JsonObject
            {
                ["id"] = Convert.ToHexStringLower(RandomNumberGenerator.GetBytes(8)), ["invite"] = Text(invite, "id"), ["name"] = DeviceName(deviceName),
                ["fingerprint"] = PasswordHashing.Fingerprint(token), ["created"] = now, ["last_used"] = now,
            };
            invite["link"] = ""; invite["link_expires"] = 0;
            devices.Add(device);
            var result = new GuestDevice(Text(device, "id"), Text(invite, "id"), Text(invite, "label"), Text(device, "name"), now, now, now + options.IdleDays * 86400L);
            Save();
            return (result, token);
        }
    }

    /// <summary>
    /// The guest of a device token, or null. Decided again at every use: guest access is on, the device row exists, its
    /// invite exists and it was used within the idle time in force. A token past its idle time is removed here. Last use
    /// moves at most once a minute and is written at most every five minutes (no account version change: a guest's
    /// reads must not drop the remembered Basic sign-ins of admins).
    /// </summary>
    public GuestIdentity? FindGuestDevice(string? token)
    {
        if (string.IsNullOrEmpty(token) || token.Length > 256 || !token.StartsWith(GuestTokenPrefix, StringComparison.Ordinal)) return null;
        var fingerprint = PasswordHashing.Fingerprint(token);
        lock (_gate)
        {
            var options = GuestNow();
            if (!options.Enabled) return null;
            JsonObject? device = null;
            foreach (var row in GuestRows("devices").OfType<JsonObject>()) if (SameFingerprint(Text(row, "fingerprint"), fingerprint)) device = row;
            if (device is null) return null;
            var now = _clock();
            var invite = GuestRows("invites").OfType<JsonObject>().FirstOrDefault(row => Text(row, "id") == Text(device, "invite"));
            if (invite is null || Idle(device, options, now))
            {
                GuestRows("devices").Remove(device);
                // A failed write leaves the row in the file; it is still refused at every use.
                try { Save(credentials: false); } catch (AccountException) { }
                return null;
            }
            var identity = new GuestIdentity(Text(invite, "id"), Text(invite, "label"), Text(device, "id"), Text(device, "name"));
            if (now - Number(device, "last_used") >= 60)
            {
                device["last_used"] = now;
                if (now - _guestFlush > 300)
                {
                    _guestFlush = now;
                    try { Save(credentials: false); } catch (AccountException) { } // the last-use time is lost, nothing else
                }
            }
            return identity;
        }
    }

    /// <summary>Revokes an invite and every device made from it, at once. Null: no such invite.</summary>
    public (string Label, int Devices)? RevokeGuestInvite(string inviteId)
    {
        lock (_gate)
        {
            if (GuestRows("invites").OfType<JsonObject>().FirstOrDefault(row => Text(row, "id") == inviteId) is not { } invite) return null;
            var label = Text(invite, "label");
            var devices = GuestRows("devices");
            var mine = devices.OfType<JsonObject>().Where(row => Text(row, "invite") == inviteId).ToArray();
            foreach (var device in mine) devices.Remove(device);
            GuestRows("invites").Remove(invite);
            Save();
            return (label, mine.Length);
        }
    }

    /// <summary>Revokes one device, at once; its invite and the invite's other devices stay. Null: no such device.</summary>
    public GuestIdentity? RevokeGuestDevice(string deviceId)
    {
        lock (_gate)
        {
            var devices = GuestRows("devices");
            if (devices.OfType<JsonObject>().FirstOrDefault(row => Text(row, "id") == deviceId) is not { } device) return null;
            var invite = GuestRows("invites").OfType<JsonObject>().FirstOrDefault(row => Text(row, "id") == Text(device, "invite"));
            var identity = new GuestIdentity(Text(device, "invite"), invite is null ? "" : Text(invite, "label"), deviceId, Text(device, "name"));
            devices.Remove(device);
            Save();
            return identity;
        }
    }

    /// <summary>Ends guest access by invite for good: every invite, link code and device token is removed (GUEST_ACCESS
    /// was switched off, or the app started with it off). Switching it on again starts with no invites.</summary>
    public (int Invites, int Devices) EndGuestAccess()
    {
        lock (_gate)
        {
            var invites = GuestRows("invites"); var devices = GuestRows("devices");
            var ended = (invites.Count, devices.Count);
            if (ended == (0, 0)) return ended;
            invites.Clear(); devices.Clear();
            Save();
            return ended;
        }
    }

    /// <summary>Removes devices past the idle time in force and link codes past their time (after GUEST_TOKEN_IDLE_DAYS was lowered, and at start).</summary>
    public void SweepGuests()
    {
        lock (_gate) SweepGuestsNow(GuestNow(), _clock());
    }

    // Under _gate: the device of this caller is still a guest device (the rule of FindGuestDevice, without the last-use time).
    private bool GuestDeviceStands(Caller caller)
    {
        var options = GuestNow();
        return options.Enabled && caller is { DeviceId: { Length: > 0 } deviceId, KeyId: { Length: > 0 } inviteId }
            && GuestRows("devices").OfType<JsonObject>().FirstOrDefault(row => Text(row, "id") == deviceId) is { } device
            && Text(device, "invite") == inviteId && !Idle(device, options, _clock())
            && GuestRows("invites").OfType<JsonObject>().Any(row => Text(row, "id") == inviteId);
    }

    /// <summary>
    /// "Is this caller still a guest, then run the write", under the account lock, for what a guest writes as a guest
    /// (their own rows: a later package's requests, reports and votes; in 0.6.2 nothing but forgetting the own device).
    /// The same idea as <see cref="WhileValid"/> for admins, one rule for the three kinds of guest:
    /// <list type="bullet">
    /// <item>A device token: its row exists, belongs to the invite the request was authenticated as, is inside the idle
    /// time, and GUEST_ACCESS is "invite" now.</item>
    /// <item>A guest account (session, Basic): exists, enabled, still a guest, sign-in <paramref name="epoch"/>.</item>
    /// <item>A guest the sign-in portal names: <paramref name="portalStands"/> (the request would be authenticated the same
    /// way under the settings in force now; the portal itself cannot be asked again).</item>
    /// </list>
    /// False: no longer a guest; nothing ran. Only for a short write that never calls back into a route.
    /// </summary>
    public bool WhileGuest(Caller caller, long? epoch, Func<bool>? portalStands, Action write)
    {
        lock (_gate)
        {
            var stands = caller.Role == Role.Guest && caller.Via switch
            {
                GuestVia => GuestDeviceStands(caller),
                "session" or "basic" => caller.KeyId is { } id && epoch is { } at && Users().FirstOrDefault(row => Text(row, "id") == id) is { } user
                    && user["disabled"]?.GetValue<bool>() != true && Epoch(user) == at && Roles.Parse(Text(user, "role")) == Role.Guest,
                "external" => portalStands is not null && portalStands(),
                _ => false,
            };
            if (!stands) return false;
            write();
            return true;
        }
    }
}

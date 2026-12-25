using System.Diagnostics;
using System.Net;
using System.Net.Http.Json;
using System.Text;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using AutoSourcarr.Api;
using AutoSourcarr.Api.Security;
using AutoSourcarr.Core.Accounts;
using AutoSourcarr.Core.Guests;
using AutoSourcarr.Core.Jobs;
using AutoSourcarr.Core.Persistence;
using AutoSourcarr.Core.Settings;

namespace AutoSourcarr.Tests.Api;

/// <summary>
/// 0.6.2 (GST-1, GST-2, PERF-11): guest invites and device tokens, what a guest reaches, and the cached guest reads.
/// The store tests use a clock of their own; the route tests run the whole app like the route matrix.
/// </summary>
public static partial class AccessControlTests
{
    private static void RegisterGuests(TestSuite suite)
    {
        suite.Add("guest access: an invite link works once, tokens and codes are stored as hashes only, a new link replaces the unused one, and the limits hold", GuestInvites);
        suite.Add("guest access: a device token expires after the idle time (fake clock), its last use moves at most once a minute, and a shorter idle time ends devices past it", GuestExpiry);
        suite.Add("guest access: revoking an invite ends its devices, revoking a device leaves the others, guest mode off refuses and ends all, and nothing comes back", GuestRevocation);
        suite.Add("guest access: a held guest write cannot outlive its revocation (device token, guest account, portal guest), and a guest token never passes an admin gate", GuestHeldWrites);
        suite.Add("guest access: guest invites and device tokens are not in the backup secrets part, and a restore with the accounts ends them", GuestBackup);
        suite.Add("guest access: a failed write of accounts.json leaves a link unspent and no half-made device, and what is past its time is refused although it could not be removed", GuestFailedWrites);
        suite.Add("guest access: the rate limiter counts before it looks, refuses over the limit, forgets after the window and stays bounded", GuestLimiter);
        suite.Add("guest access routes: an admin makes an invite (never a script key), the link is exchanged once for an HttpOnly cookie, and the token is refused on reader routes, write routes and as a key", () => GuestRoutes().GetAwaiter().GetResult());
        suite.Add("guest access routes: revoking ends a device at once, sign-out forgets it, switching GUEST_ACCESS off by the owner ends every invite and device in the save, and off is the default", () => GuestModeRoutes().GetAwaiter().GetResult());
        suite.Add("guest access routes: with external sign-in the portal's guest group gives the guest and its name, device tokens and the exchange are not taken from the proxy, and the LAN login page follows the invite rule", () => GuestExternal().GetAwaiter().GetResult());
        suite.Add("guest access routes: invite exchanges and guest requests are rate-limited per address and per guest", () => GuestRouteLimits().GetAwaiter().GetResult());
        suite.Add("guest snapshot: a projection contains only allowed fields (asserted on the JSON keys), whatever the catalogue rows carry", GuestProjectionKeys);
        suite.Add("guest snapshot: a fresh snapshot is served without a build, a change event refreshes it, builds run one at a time and the cache stays bounded", () => GuestSnapshots().GetAwaiter().GetResult());
        suite.Add("guest snapshot routes: guests read the cached catalogue list and entry with allowed fields only, and 50 readers are answered while the catalogue write gate is held", () => GuestSnapshotRoutes().GetAwaiter().GetResult());
        suite.Add("performance: 50 simulated guest readers do not raise an admin page's read time beyond the page budget (guest load hook)", GuestLoadHook);
    }

    // ---- the written expectation of the route matrix -----------------------------------------------------------------

    private static readonly Regex[] GuestReads = new[]
    {
        "^/api/v1/auth/me$", "^/api/v1/sources$", "^/api/v1/browse/(popular|latest)$", "^/api/v1/search$",
        // 0.6.2 (security read 58): not /entries/1/metadata, /entries/1/tags, /chapters/..., /pages/..., /source-covers/1 or
        // the source icons: the guest pages call none of them, and the chapter and page routes fetch at the sources.
        "^/api/v1/entries/1$", "^/api/v1/entries/1/chapters$", "^/api/v1/covers/1$",
        "^/api/v1/status/stats$", "^/api/v1/health$", "^/api/v1/guest/catalogue/entries$",
        "^/api/v1/guest/mine$", // 0.6.2 (GST-8): the caller's own requests and reports
        "^/api/v1/guest/requests$", // 0.6.2 (GST-3): a guest's own requests
        // 0.6.2 (GST-6, GST-7): the duplicates list to vote on, one pair, and where a live search stands
        "^/api/v1/guest/duplicates$", "^/api/v1/guest/duplicates/pair$", "^/api/v1/guest/find-merge/searches/1$",
    }.Select(pattern => new Regex(pattern, RegexOptions.CultureInvariant)).ToArray();

    /// <summary>
    /// What a guest may use besides the public routes, written out route by route and not taken from the policy code.
    /// A guest device token: pages, GET or HEAD of the reads above, and the two POST routes that send requests (0.6.2,
    /// GST-3); nothing else. A guest account also has what
    /// belongs to a person's own sign-in: the own password, two-factor sign-in, an owner handover addressed to it (the
    /// routes refuse a guest themselves) and its UI preferences. Neither may GET /entries/{id}/refresh (it starts work
    /// at the sources), /history or /manual-search, nor the reader's serving routes (/chapters/, /pages/), tags or metadata.
    /// </summary>
    private static bool GuestMay(string method, string path, bool device)
    {
        var read = method is "GET" or "HEAD";
        if (!path.StartsWith("/api/", StringComparison.Ordinal)) return true; // pages (the policy has no stricter page level)
        if (read && GuestReads.Any(pattern => pattern.IsMatch(path))) return true;
        if (method == "POST" && path == "/api/v1/guest/reports") return true; // 0.6.2 (GST-5): the one guest write, also for a device
        // 0.6.2 (GST-3): the only writes a guest has, with a device token too: sending requests (typed titles, a backup).
        if (method == "POST" && path is "/api/v1/guest/requests" or "/api/v1/guest/requests/mihon-backup") return true;
        // 0.6.2 (GST-6, GST-7): a vote on a duplicate pair, a suggested pair, and the start of a live source search; also for a device.
        if (method == "POST" && path is "/api/v1/guest/duplicates/vote" or "/api/v1/guest/duplicates/suggest" or "/api/v1/guest/find-merge/search") return true;
        if (device) return false;
        return path == "/api/v1/auth/password" || path.StartsWith("/api/v1/auth/two-factor", StringComparison.Ordinal) || path.StartsWith("/api/v1/auth/owner-transfer", StringComparison.Ordinal)
            || path == "/api/v1/ui-preferences" && method is "GET" or "HEAD" or "PUT";
    }

    // ---- the store ----------------------------------------------------------------------------------------------------

    private sealed class GuestStore : IDisposable
    {
        public Sandbox Temp { get; } = new();
        public long Now = 1_800_000_000;
        public GuestOptions Options = new(true, 30);
        public AccountStore Store { get; }
        public GuestStore() { Store = Open(); }
        public AccountStore Open() => new(Temp.Path, () => Now) { GuestPolicy = () => Options };
        public string File => System.IO.File.ReadAllText(Path.Combine(Temp.Path, "accounts", "accounts.json"));
        public string Device(string label, string name = "Phone")
        {
            var (_, code) = Store.CreateGuestInvite(label, "owner");
            return Store.ExchangeGuestInvite(code, name)!.Value.Token;
        }
        public void Dispose() => Temp.Dispose();
    }

    private static void GuestInvites()
    {
        using var rig = new GuestStore();
        var store = rig.Store;
        var (invite, code) = store.CreateGuestInvite("  Sam's tablet ", "owner");
        Check.Equal("Sam's tablet", invite.Label);
        Check.True(code.StartsWith("asi_", StringComparison.Ordinal) && code.Length == 4 + 64 && invite.LinkExpires == rig.Now + 7 * 86400, "256 random bits, good for 7 days");
        Check.True(!rig.File.Contains(code, StringComparison.Ordinal) && rig.File.Contains(PasswordHashing.Fingerprint(code), StringComparison.Ordinal), "the code is stored as its hash only");
        Check.True(store.ExchangeGuestInvite("asi_" + new string('0', 64), "x") is null && store.ExchangeGuestInvite("", "x") is null && store.ExchangeGuestInvite(null, "x") is null
            && store.ExchangeGuestInvite(code[4..], "x") is null && store.ExchangeGuestInvite(new string('a', 300), "x") is null, "wrong codes are refused");
        var joined = store.ExchangeGuestInvite(code, " Sam\u0007's\r\n tablet with a name that is far too long to keep ")!.Value;
        Check.True(joined.Token.StartsWith("asg_", StringComparison.Ordinal) && joined.Token.Length == 4 + 64, "the device token has 256 random bits");
        Check.True(joined.Device.Name.Length <= 40 && !joined.Device.Name.Any(char.IsControl), "the device name is cleaned and short: " + joined.Device.Name);
        Check.True(!rig.File.Contains(joined.Token, StringComparison.Ordinal) && rig.File.Contains(PasswordHashing.Fingerprint(joined.Token), StringComparison.Ordinal), "the token is stored as its hash only");
        Check.True(store.ExchangeGuestInvite(code, "second") is null, "the link works once");
        var guest = store.FindGuestDevice(joined.Token)!;
        Check.True(guest.InviteId == invite.Id && guest.Label == "Sam's tablet" && guest.DeviceId == joined.Device.Id, "the token is bound to its invite and device");
        Check.True(store.FindGuestDevice(code) is null && store.FindGuestDevice(joined.Token + "0") is null && store.FindGuestDevice("asg_") is null && store.FindKey(joined.Token) is null, "nothing else is a device token, and a device token is no key");
        // The list shows labels, names and times; never a code, a token or a fingerprint.
        var (invites, devices) = store.Guests();
        Check.True(invites.Single() is { Devices: 1, LinkExpires: null, CreatedBy: "owner" } && devices.Single() is { Label: "Sam's tablet" } listed && listed.Expires == rig.Now + 30 * 86400, "listed with its expiry");
        // The same store opened again (a restart) reads the same guests.
        Check.True(rig.Open().FindGuestDevice(joined.Token) is { Label: "Sam's tablet" }, "device tokens survive a restart");

        // A new link for the same invite (a second device): the older unused link stops working.
        var second = store.RenewGuestInviteLink(invite.Id)!;
        var third = store.RenewGuestInviteLink(invite.Id)!;
        Check.True(store.ExchangeGuestInvite(second, "Laptop") is null, "a replaced link is dead");
        Check.True(store.ExchangeGuestInvite(third, "Laptop") is { Device.InviteId: var same } && same == invite.Id, "the new link gives a second device of the same guest");
        Check.True(store.RenewGuestInviteLink("nope") is null, "no link for an unknown invite");
        // A link older than 7 days is dead and does not come back when the clock moves back.
        var old = store.RenewGuestInviteLink(invite.Id)!;
        rig.Now += 7 * 86400;
        Check.True(store.ExchangeGuestInvite(old, "Late") is null, "expired link");
        rig.Now -= 7 * 86400;
        Check.True(store.ExchangeGuestInvite(old, "Late") is null, "an expired link was removed, not only refused");
        // Limits: 5 devices per invite, unique labels, 200 invites.
        for (var index = 2; index < AccountStore.MaxGuestDevicesPerInvite; index++) Check.True(store.ExchangeGuestInvite(store.RenewGuestInviteLink(invite.Id)!, "d" + index) is not null);
        Check.True(Check.Throws<AccountException>(() => store.RenewGuestInviteLink(invite.Id)).Message.Contains("5 devices", StringComparison.Ordinal));
        Check.True(Check.Throws<AccountException>(() => store.CreateGuestInvite("SAM'S TABLET", "owner")).Message.Contains("already", StringComparison.Ordinal));
        Check.Throws<AccountException>(() => store.CreateGuestInvite("", "owner"));
        for (var index = 1; index < AccountStore.MaxGuestInvites; index++) store.CreateGuestInvite("guest " + index, "owner");
        Check.True(Check.Throws<AccountException>(() => store.CreateGuestInvite("one too many", "owner")).Message.Contains("200", StringComparison.Ordinal));
    }

    private static void GuestExpiry()
    {
        using var rig = new GuestStore();
        var store = rig.Store;
        var token = rig.Device("Sam");
        var start = rig.Now;
        // Last use: not moved inside a minute, moved after it.
        rig.Now += 59; Check.True(store.FindGuestDevice(token) is not null); Check.Equal(start, store.Guests().Devices.Single().LastUsed);
        rig.Now += 1; Check.True(store.FindGuestDevice(token) is not null); Check.Equal(start + 60, store.Guests().Devices.Single().LastUsed);
        // Used on day 29: the 30 days start again. Not used for 30 days: refused and removed.
        rig.Now = start + 60 + 30 * 86400 - 1; Check.True(store.FindGuestDevice(token) is not null, "one second before the idle time");
        var used = rig.Now;
        rig.Now = used + 30 * 86400 - 1; Check.True(store.FindGuestDevice(token) is not null, "every use starts the idle time again");
        rig.Now += 30 * 86400; Check.True(store.FindGuestDevice(token) is null, "idle for 30 days");
        rig.Now = used; Check.True(store.FindGuestDevice(token) is null && store.Guests().Devices.Count == 0, "an expired token was removed: turning the clock back does not revive it");
        Check.True(rig.Open().FindGuestDevice(token) is null, "and it is gone from the file");

        // A shorter GUEST_TOKEN_IDLE_DAYS ends devices that are past it, for good; a longer one does not bring them back.
        var idle = rig.Device("Kim"); var active = rig.Device("Ana");
        rig.Now += 10 * 86400; Check.True(store.FindGuestDevice(active) is not null);
        rig.Options = new(true, 7);
        store.SweepGuests();
        rig.Options = new(true, 365);
        Check.True(store.FindGuestDevice(idle) is null && store.FindGuestDevice(active) is not null, "the idle device ended with the shorter time and stays ended");
        // Without the sweep the same holds at the next use (the idle time in force is asked at every use).
        var lazy = rig.Device("Lee");
        rig.Now += 3 * 86400; rig.Options = new(true, 2);
        Check.True(store.FindGuestDevice(lazy) is null, "refused at use under the shorter idle time");
        rig.Options = new(true, 365);
        Check.True(store.FindGuestDevice(lazy) is null, "and removed by that refusal");
    }

    private static void GuestRevocation()
    {
        using var rig = new GuestStore();
        var store = rig.Store;
        var (invite, code) = store.CreateGuestInvite("Sam", "owner");
        var first = store.ExchangeGuestInvite(code, "Phone")!.Value;
        var second = store.ExchangeGuestInvite(store.RenewGuestInviteLink(invite.Id)!, "Tablet")!.Value;
        var pending = store.RenewGuestInviteLink(invite.Id)!;
        var other = rig.Device("Kim");
        // One device: the others stay.
        Check.True(store.RevokeGuestDevice(first.Device.Id) is { Label: "Sam", DeviceName: "Phone" } && store.RevokeGuestDevice(first.Device.Id) is null);
        Check.True(store.FindGuestDevice(first.Token) is null && store.FindGuestDevice(second.Token) is not null && store.FindGuestDevice(other) is not null, "only the revoked device ended");
        // The invite: its devices and its unused link end, other invites stay.
        Check.True(store.RevokeGuestInvite(invite.Id) is { Label: "Sam", Devices: 1 } && store.RevokeGuestInvite(invite.Id) is null);
        Check.True(store.FindGuestDevice(second.Token) is null && store.ExchangeGuestInvite(pending, "Late") is null && store.FindGuestDevice(other) is not null, "the invite's devices and link ended at once");
        Check.True(rig.Open().FindGuestDevice(second.Token) is null && !rig.File.Contains(PasswordHashing.Fingerprint(second.Token), StringComparison.Ordinal), "revoked rows are removed from the file");

        // Guest mode off: refused at every use even before anything is removed, and nothing can be made.
        var (kept, keptCode) = store.CreateGuestInvite("Ana", "owner");
        rig.Options = GuestOptions.Off;
        Check.True(store.FindGuestDevice(other) is null && store.ExchangeGuestInvite(keptCode, "Phone") is null, "off refuses tokens and links at once");
        Check.Equal(AccountStore.GuestsOff, Check.Throws<AccountException>(() => store.CreateGuestInvite("New", "owner")).Message);
        Check.Equal(AccountStore.GuestsOff, Check.Throws<AccountException>(() => store.RenewGuestInviteLink(kept.Id)).Message);
        // What the settings save does: every invite and device is removed. Switching on again starts empty.
        Check.Equal((2, 1), store.EndGuestAccess());
        Check.Equal((0, 0), store.EndGuestAccess());
        rig.Options = new(true, 30);
        Check.True(store.FindGuestDevice(other) is null && store.ExchangeGuestInvite(keptCode, "Phone") is null && store.Guests() is { Invites.Count: 0, Devices.Count: 0 }, "switched on again: nothing came back");
        // A host that never set the policy has no guests (fail closed).
        var plain = new AccountStore(new Sandbox().Path);
        Check.Equal(AccountStore.GuestsOff, Check.Throws<AccountException>(() => plain.CreateGuestInvite("Sam", "owner")).Message);
        // The defaults and the limits of the two settings.
        Check.True(GuestOptions.From(new Dictionary<string, string?>()) == GuestOptions.Off && GuestOptions.From(new Dictionary<string, string?> { ["GUEST_ACCESS"] = "open" }) is { Enabled: false }, "off is the default and an unknown mode is off");
        Check.True(GuestOptions.From(new Dictionary<string, string?> { ["GUEST_ACCESS"] = "invite", ["GUEST_TOKEN_IDLE_DAYS"] = "9999" }) is { Enabled: true, IdleDays: 30 }, "an idle time outside 1..365 is the default");
        Check.True(GuestOptions.IdleDaysProblem("GUEST_TOKEN_IDLE_DAYS", 0) is not null && GuestOptions.IdleDaysProblem("GUEST_TOKEN_IDLE_DAYS", 366) is not null
            && GuestOptions.IdleDaysProblem("GUEST_TOKEN_IDLE_DAYS", 365) is null && GuestOptions.IdleDaysProblem("OTHER", 0) is null);
    }

    private static void GuestHeldWrites()
    {
        using var rig = new GuestStore();
        var store = rig.Store;
        store.CreateOwner("owner", "owner-password");
        var (invite, code) = store.CreateGuestInvite("Sam", "owner");
        var joined = store.ExchangeGuestInvite(code, "Phone")!.Value;
        var caller = new Caller(Role.Guest, "Sam", AccountStore.GuestVia, invite.Id, DeviceId: joined.Device.Id);
        var ran = 0;
        Check.True(store.WhileGuest(caller, null, null, () => ran++) && ran == 1, "a standing device writes");
        // Authenticated, then held; meanwhile each event that ends the token. The write must not run.
        foreach (var end in new Action[]
        {
            () => rig.Now += 31 * 86400L,                         // the idle time passed
            () => rig.Options = GuestOptions.Off,                  // guest mode switched off
            () => store.RevokeGuestDevice(joined.Device.Id),       // device revoked
        })
        {
            var now = rig.Now; var options = rig.Options;
            end();
            Check.True(!store.WhileGuest(caller, null, null, () => ran++) && ran == 1, "a held guest write does not outlive the end of its token");
            rig.Now = now; rig.Options = options;
        }
        var again = store.ExchangeGuestInvite(store.RenewGuestInviteLink(invite.Id)!, "Phone")!.Value;
        var renewed = caller with { DeviceId = again.Device.Id };
        Check.True(store.WhileGuest(renewed, null, null, () => ran++) && ran == 2);
        Check.True(!store.WhileGuest(renewed with { KeyId = "another-invite" }, null, null, () => ran++), "a device does not write as another invite");
        store.RevokeGuestInvite(invite.Id);
        Check.True(!store.WhileGuest(renewed, null, null, () => ran++) && ran == 2, "invite revoked");

        // A guest account: sign-in epoch and role; a guest of the portal: what this side can ask again.
        var account = store.CreateUser("gus", "guest-password", Role.Guest);
        var session = new Caller(Role.Guest, "gus", "session", account.Id, SessionEpoch: account.SessionEpoch);
        Check.True(store.WhileGuest(session, account.SessionEpoch, null, () => ran++) && ran == 3);
        store.EndSessions(account.Id);
        Check.True(!store.WhileGuest(session, account.SessionEpoch, null, () => ran++), "signed out meanwhile");
        store.DeleteUser(account.Id);
        Check.True(!store.WhileGuest(session, account.SessionEpoch + 1, null, () => ran++), "account removed meanwhile");
        var portal = new Caller(Role.Guest, "pat", "external");
        Check.True(store.WhileGuest(portal, null, () => true, () => ran++) && !store.WhileGuest(portal, null, () => false, () => ran++) && !store.WhileGuest(portal, null, null, () => ran++) && ran == 4);
        Check.True(!store.WhileGuest(new Caller(Role.Admin, "admin token", "admin-token"), null, null, () => ran++) && !store.WhileGuest(new Caller(Role.Reader, "Phone", "key", "k"), null, null, () => ran++), "only guests");

        // The other way round: a guest token never passes the gate of admin and owner writes, whatever the record claims.
        var fresh = rig.Device("Kim");
        var kim = store.FindGuestDevice(fresh)!;
        foreach (var claimed in new[] { Role.Guest, Role.Admin, Role.Owner })
            foreach (var ownerOnly in new[] { false, true })
                Check.True(!store.WhileValid(new Caller(claimed, kim.Label, AccountStore.GuestVia, kim.InviteId, DeviceId: kim.DeviceId), 0, ownerOnly, () => "", () => true, () => ran++) && ran == 4, "a guest token is no admin");
    }

    private static void GuestBackup()
    {
        using var rig = new GuestStore();
        var store = rig.Store;
        store.CreateOwner("owner", "owner-password");
        var token = rig.Device("Sam");
        var (_, pending) = store.CreateGuestInvite("Kim", "owner");
        // What a backup's secrets part is made from (BackupSecrets.Collect reads accounts.json): the document it would carry.
        var secrets = SettingsSecrets.Open(rig.Temp.Path, create: true);
        var codes = new AutoSourcarr.Core.Backup.RecoveryCodes(rig.Temp.Path);
        codes.Generate();
        var notes = new List<string>();
        var part = AutoSourcarr.Core.Backup.BackupSecrets.Collect(rig.Temp.Path, codes, notes);
        var text = Encoding.UTF8.GetString(part);
        foreach (var secret in new[] { token, pending, PasswordHashing.Fingerprint(token), PasswordHashing.Fingerprint(pending) })
            Check.True(!text.Contains(secret, StringComparison.Ordinal), "no guest token, code or fingerprint in the secrets part");
        // A restore with the accounts writes the backup's accounts: the guests of this instance are gone with it, and a
        // "guests" part in a hand-made document is not taken.
        var live = JsonNode.Parse(rig.File)!.AsObject();
        var payload = new JsonObject { ["accounts"] = live.DeepClone() };
        Check.True(payload["accounts"]!["guests"]!["devices"]!.AsArray().Count == 1, "the test document carries a guests part");
        AutoSourcarr.Core.Backup.BackupSecrets.ApplyAccounts(payload, rig.Temp.Path, secrets);
        Check.True(!rig.File.Contains("\"guests\"", StringComparison.Ordinal), "accounts.json after the restore has no guests part");
        var restored = rig.Open();
        Check.True(restored.FindGuestDevice(token) is null && restored.ExchangeGuestInvite(pending, "Phone") is null && restored.Guests() is { Invites.Count: 0, Devices.Count: 0 }, "a restore with the accounts ends guest access until new invites are made");
        Check.True(restored.Accounts().Any(account => account.Role == Role.Owner), "the accounts themselves came back");
    }

    private static void GuestFailedWrites()
    {
        using var rig = new GuestStore();
        var store = rig.Store;
        var (invite, code) = store.CreateGuestInvite("Sam", "owner");
        // The write fails (a full disk): nothing is half done. The link is not spent, no device exists, no invite was made.
        store.BeforeWrite = () => throw new IOException("disk full");
        Check.True(Check.Throws<AccountException>(() => store.ExchangeGuestInvite(code, "Phone")).NotSaved);
        Check.True(Check.Throws<AccountException>(() => store.CreateGuestInvite("Kim", "owner")).NotSaved);
        Check.True(Check.Throws<AccountException>(() => store.RenewGuestInviteLink(invite.Id)).NotSaved);
        store.BeforeWrite = null;
        Check.True(store.Guests() is { Invites.Count: 1, Devices.Count: 0 } && rig.Open().Guests() is { Invites.Count: 1, Devices.Count: 0 }, "memory and file agree: one invite, no device");
        var joined = store.ExchangeGuestInvite(code, "Phone")!.Value;
        Check.True(store.FindGuestDevice(joined.Token) is not null, "the link was still unspent and works now");
        // A revocation that cannot be written is reported, and the device is as it was (not half revoked).
        store.BeforeWrite = () => throw new IOException("disk full");
        Check.True(Check.Throws<AccountException>(() => store.RevokeGuestDevice(joined.Device.Id)).NotSaved);
        Check.True(Check.Throws<AccountException>(() => store.RevokeGuestInvite(invite.Id)).NotSaved);
        Check.True(Check.Throws<AccountException>(() => store.EndGuestAccess()).NotSaved);
        Check.True(store.FindGuestDevice(joined.Token) is not null, "a revocation that was not saved did not happen; the admin was told");
        // Past its idle time while nothing can be written: refused at every use, and listing does not fail.
        rig.Now += 31 * 86400L;
        Check.True(store.FindGuestDevice(joined.Token) is null && store.FindGuestDevice(joined.Token) is null, "an expired device is refused although its row could not be removed");
        _ = store.Guests();
        store.SweepGuests();
        // The same for a link past its 7 days.
        store.BeforeWrite = null;
        var link = store.RenewGuestInviteLink(invite.Id)!;
        rig.Now += 8 * 86400L;
        store.BeforeWrite = () => throw new IOException("disk full");
        Check.True(store.ExchangeGuestInvite(link, "Late") is null, "an expired link is refused although it could not be removed");
        store.BeforeWrite = null;
        Check.True(store.ExchangeGuestInvite(link, "Late") is null && store.Guests() is { Devices.Count: 0 });
    }

    private static void GuestLimiter()
    {
        var now = new DateTimeOffset(2026, 12, 25, 10, 0, 0, TimeSpan.Zero);
        var limiter = new GuestRateLimiter(3, TimeSpan.FromMinutes(1), maxKeys: 4, clock: () => now);
        for (var index = 0; index < 3; index++) Check.True(limiter.Hit("guest:a") is null, "inside the limit");
        Check.True(limiter.Hit("guest:a") is { TotalSeconds: > 59 and <= 60 }, "the 4th in the window is refused with the time left");
        Check.True(limiter.Hit("guest:b") is null, "another key has its own count");
        now += TimeSpan.FromSeconds(61);
        Check.True(limiter.Hit("guest:a") is null, "a new window");
        // Bounded: with 4 live keys a 5th is refused; nobody's count is dropped for it; after the window there is room.
        limiter.Hit("c"); limiter.Hit("d"); limiter.Hit("b");
        Check.True(limiter.Keys == 4 && limiter.Hit("e") is not null && limiter.Keys == 4, "the table does not grow past its bound");
        for (var index = 0; index < 2; index++) limiter.Hit("guest:a");
        Check.True(limiter.Hit("guest:a") is not null, "a held key keeps its count while the table is full");
        now += TimeSpan.FromSeconds(61);
        Check.True(limiter.Hit("e") is null && limiter.Keys <= 4, "expired keys make room");
    }

    // ---- the routes ---------------------------------------------------------------------------------------------------

    private static (string, string)[] Site(params (string, string)[] headers) => [("Sec-Fetch-Site", "same-origin"), .. headers];
    private static (string, string) GuestCookie(string token) => ("Cookie", AccessControlMiddleware.GuestCookie + "=" + token);

    /// <summary>Makes an invite with the admin token and exchanges its link like the join page; the device token is read from the Set-Cookie header.</summary>
    private static async Task<(string Token, string InviteId, string Path)> Join(App app, string label, params (string, string)[] headers)
    {
        using var admin = app.Client(Site(("X-Admin-Token", "configured-admin-token")));
        var made = await admin.PostAsync("/api/v1/guests/invites", Json(new() { ["label"] = label }));
        Check.Equal(HttpStatusCode.Created, made.StatusCode);
        var invite = (await made.Content.ReadFromJsonAsync<JsonObject>())!;
        var path = invite["link"]!["path"]!.GetValue<string>();
        Check.True(path.StartsWith("/guest/join#asi_", StringComparison.Ordinal), "the link carries its code in the fragment: " + path);
        using var visitor = app.Client(Site(headers));
        var exchanged = await visitor.PostAsync("/api/v1/guests/exchange", Json(new() { ["code"] = path[(path.IndexOf('#') + 1)..], ["device"] = "Phone" }));
        Check.Equal(HttpStatusCode.OK, exchanged.StatusCode);
        var cookie = exchanged.Headers.GetValues("Set-Cookie").Single(value => value.StartsWith(AccessControlMiddleware.GuestCookie + "=", StringComparison.Ordinal));
        Check.True(cookie.Contains("httponly", StringComparison.OrdinalIgnoreCase) && cookie.Contains("samesite=lax", StringComparison.OrdinalIgnoreCase) && cookie.Contains("path=/", StringComparison.OrdinalIgnoreCase), cookie);
        var token = cookie.Split(';')[0][(AccessControlMiddleware.GuestCookie.Length + 1)..];
        var body = await exchanged.Content.ReadAsStringAsync();
        Check.True(!body.Contains(token, StringComparison.Ordinal) && !body.Contains("asg_", StringComparison.Ordinal), "the token is in no answer: " + body);
        return (token, invite["id"]!.GetValue<string>(), path);
    }

    private static async Task GuestRoutes()
    {
        using var temp = new Sandbox();
        await using var app = await Start(temp.Path, Settings(temp.Path) with { GuestAccess = "invite" });
        var accounts = app.Runtime.Access!.Accounts;
        accounts.CreateOwner("owner", "owner-password");
        var (_, scriptAdmin) = accounts.CreateKey("Automation", "script", Role.Admin);
        var (_, adminKey) = accounts.CreateKey("Permanent", "admin", Role.Admin);

        // Who makes an invite: a signed-in admin or the admin token; never a key (the rule of key creation), never a guest.
        foreach (var key in new[] { scriptAdmin, adminKey })
        {
            using var keyed = app.Client(Site(("X-Api-Key", key)));
            Check.Equal(HttpStatusCode.Forbidden, (await keyed.PostAsync("/api/v1/guests/invites", Json(new() { ["label"] = "By a key" }))).StatusCode);
            Check.Equal(HttpStatusCode.OK, (await keyed.GetAsync("/api/v1/guests")).StatusCode);
        }
        Check.Equal(0, accounts.Guests().Invites.Count);
        using var admin = app.Client(Site(("X-Admin-Token", "configured-admin-token")));
        Check.Equal(HttpStatusCode.BadRequest, (await admin.PostAsync("/api/v1/guests/invites", Json(new() { ["label"] = "" }))).StatusCode);

        var (token, inviteId, path) = await Join(app, "Sam");
        Check.Equal(HttpStatusCode.Conflict, (await admin.PostAsync("/api/v1/guests/invites", Json(new() { ["label"] = "sam" }))).StatusCode);
        // The link works once; a made-up code and a second use get the same answer.
        using var visitor = app.Client(Site());
        foreach (var code in new[] { path[(path.IndexOf('#') + 1)..], "asi_" + new string('f', 64), "" })
        {
            var again = await visitor.PostAsync("/api/v1/guests/exchange", Json(new() { ["code"] = code, ["device"] = "Other" }));
            Check.Equal(HttpStatusCode.BadRequest, again.StatusCode);
            Check.True(!again.Headers.Contains("Set-Cookie"), "no cookie for a link that does not work");
        }
        // A cross-site page cannot spend somebody's link.
        using (var foreign = app.Client(("Sec-Fetch-Site", "cross-site")))
            Check.Equal(HttpStatusCode.Forbidden, (await foreign.PostAsync("/api/v1/guests/exchange", Json(new() { ["code"] = "asi_" + new string('f', 64) }))).StatusCode);

        // The guest: role, name and identity; the list an admin reads shows no secret.
        using var guest = app.Client(Site(GuestCookie(token)));
        var me = (await guest.GetFromJsonAsync<JsonObject>("/api/v1/auth/me"))!;
        Check.True(me["role"]!.GetValue<string>() == "guest" && me["via"]!.GetValue<string>() == "guest" && me["user"]!.GetValue<string>() == "Sam" && me["guest_identity"]!.GetValue<string>() == "guest:" + inviteId, me.ToJsonString());
        Check.Equal("app-page", await guest.GetStringAsync("/"));
        var listed = await admin.GetStringAsync("/api/v1/guests");
        Check.True(listed.Contains("\"label\":\"Sam\"", StringComparison.Ordinal) && listed.Contains("\"name\":\"Phone\"", StringComparison.Ordinal) && !listed.Contains("asg_", StringComparison.Ordinal)
            && !listed.Contains("asi_", StringComparison.Ordinal) && !listed.Contains(PasswordHashing.Fingerprint(token), StringComparison.Ordinal), listed);
        Check.Equal(HttpStatusCode.Forbidden, (await guest.GetAsync("/api/v1/guests")).StatusCode);

        // Hard rule 9: the reader API takes reader keys only. A guest cookie gives nothing there, and the token is no key
        // in any header, on the reader API or on /api/v1.
        using (var reader = new HttpRequestMessage(HttpMethod.Get, "/api/reader/v1/sources"))
        {
            reader.Headers.Add("X-AutoSourcarr-Api-Key", "configured-reader-token");
            Check.Equal(HttpStatusCode.OK, (await visitor.SendAsync(reader)).StatusCode);
        }
        // With a real reader key the alias still does not reach the guest routes or anything of the admin group.
        foreach (var aliased in new[] { "/api/reader/v1/guest/catalogue/entries", "/api/reader/v1/guests" })
        {
            using var reader = new HttpRequestMessage(HttpMethod.Get, aliased);
            reader.Headers.Add("X-AutoSourcarr-Api-Key", "configured-reader-token");
            reader.Headers.Add("Cookie", AccessControlMiddleware.GuestCookie + "=" + token);
            Check.Equal(HttpStatusCode.NotFound, (await visitor.SendAsync(reader)).StatusCode);
        }
        foreach (var readerPath in new[] { "/api/reader/v1/sources", "/api/reader/v1/entries/1", "/api/reader/v1/search", "/api/reader/v1/guest/catalogue/entries", "/api/reader/v1/auth/me" })
        {
            Check.Equal(HttpStatusCode.Unauthorized, (await guest.GetAsync(readerPath)).StatusCode);
            foreach (var header in new[] { "X-AutoSourcarr-Api-Key", "X-Api-Key", "X-Admin-Token" })
            {
                using var keyed = app.Client(Site((header, token)));
                Check.Equal(HttpStatusCode.Unauthorized, (await keyed.GetAsync(readerPath)).StatusCode);
            }
            using var bearer = app.Client(Site(("Authorization", "Bearer " + token)));
            Check.Equal(HttpStatusCode.Unauthorized, (await bearer.GetAsync(readerPath)).StatusCode);
        }
        foreach (var header in new[] { "X-AutoSourcarr-Api-Key", "X-Api-Key", "X-Admin-Token" })
        {
            using var keyed = app.Client(Site((header, token)));
            Check.Equal(HttpStatusCode.Unauthorized, (await keyed.GetAsync("/api/v1/sources")).StatusCode);
        }
        // The guest catalogue route is for guests and admins, not for reader or script keys.
        var (_, readerKey) = accounts.CreateKey("Phone", "reader", Role.Reader);
        var (_, scriptGuest) = accounts.CreateKey("Viewer", "script", Role.Guest);
        foreach (var key in new[] { readerKey, scriptGuest })
        {
            using var keyed = app.Client(Site(("X-Api-Key", key)));
            Check.Equal(HttpStatusCode.Forbidden, (await keyed.GetAsync("/api/v1/guest/catalogue/entries")).StatusCode);
            Check.Equal(HttpStatusCode.OK, (await keyed.GetAsync("/api/v1/sources")).StatusCode);
        }
        Check.Equal(HttpStatusCode.OK, (await admin.GetAsync("/api/v1/guest/catalogue/entries")).StatusCode);

        // Writes, and what belongs to a person's sign-in or profile: refused for the device token.
        foreach (var (method, refused) in new[]
        {
            ("POST", "/api/v1/keys"), ("DELETE", "/api/v1/keys/1"), ("PUT", "/api/v1/settings"), ("POST", "/api/v1/guests/invites"), ("DELETE", "/api/v1/guests/invites/" + inviteId),
            ("POST", "/api/v1/imports"), ("POST", "/api/v1/entries/1/refresh"), ("GET", "/api/v1/entries/1/refresh"), ("GET", "/api/v1/entries/1/history"), ("GET", "/api/v1/entries/1/manual-search"),
            ("GET", "/api/v1/ui-preferences"), ("PUT", "/api/v1/ui-preferences"), ("POST", "/api/v1/auth/password"), ("GET", "/api/v1/auth/two-factor"), ("POST", "/api/v1/auth/two-factor/setup"),
            ("GET", "/api/v1/push"), ("POST", "/api/v1/push/subscriptions"), ("GET", "/api/v1/notifications/preferences"), ("GET", "/api/v1/reader-extension/setup"),
            ("GET", "/api/v1/catalogue/entries"), ("GET", "/api/v1/sources/1/preferences"), ("GET", "/api/v1/security/events"), ("GET", "/api/v1/settings"),
        })
        {
            using var request = new HttpRequestMessage(new HttpMethod(method), refused);
            if (method is "POST" or "PUT") request.Content = Json(new());
            Check.True((await guest.SendAsync(request)).StatusCode == HttpStatusCode.Forbidden, "guest device " + method + " " + refused);
        }
        // The same read is refused for a guest account too: no guest starts a refresh at the sources with a GET.
        accounts.CreateUser("gus", "guest-password", Role.Guest);
        using (var account = app.Client(Site(("Cookie", AccessControlMiddleware.SessionCookie + "=" + accounts.IssueSession(accounts.FindByName("gus")!.Id)))))
        {
            Check.Equal(HttpStatusCode.Forbidden, (await account.GetAsync("/api/v1/entries/1/refresh")).StatusCode);
            Check.Equal(HttpStatusCode.OK, (await account.GetAsync("/api/v1/ui-preferences")).StatusCode);
        }
        // An account's session wins over a guest cookie in the same browser.
        var ownerSession = accounts.IssueSession(accounts.Accounts().Single(account => account.Role == Role.Owner).Id);
        using (var both = app.Client(Site(("Cookie", AccessControlMiddleware.SessionCookie + "=" + ownerSession + "; " + AccessControlMiddleware.GuestCookie + "=" + token))))
            Check.Equal("owner", (await both.GetFromJsonAsync<JsonObject>("/api/v1/auth/me"))!["role"]!.GetValue<string>());

        var kinds = app.Runtime.Access.Log.Snapshot()["items"]!.AsArray().Select(row => row!["kind"]!.GetValue<string>()).ToHashSet();
        foreach (var kind in new[] { "guest-invite-created", "guest-device-joined", "guest-join-failed" }) Check.True(kinds.Contains(kind), "logged: " + kind);
        var log = app.Runtime.Access.Log.Snapshot().ToJsonString();
        Check.True(!log.Contains(token, StringComparison.Ordinal) && !log.Contains("asi_", StringComparison.Ordinal), "no token or code in the security log");
    }

    private static async Task GuestModeRoutes()
    {
        // Off is the default: no invite can be made, and the exchange refuses.
        using (var offRoot = new Sandbox())
        await using (var off = await Start(offRoot.Path, Settings(offRoot.Path)))
        {
            using var admin = AsAdmin(off);
            Check.Equal("off", (await admin.GetFromJsonAsync<JsonObject>("/api/v1/guests"))!["mode"]!.GetValue<string>());
            Check.Equal(HttpStatusCode.Conflict, (await admin.PostAsync("/api/v1/guests/invites", Json(new() { ["label"] = "Sam" }))).StatusCode);
            Check.Equal(HttpStatusCode.BadRequest, (await admin.PostAsync("/api/v1/guests/exchange", Json(new() { ["code"] = "asi_" + new string('f', 64) }))).StatusCode);
        }
        static HttpClient AsAdmin(App running) => running.Client(Site(("X-Admin-Token", "configured-admin-token")));

        using var temp = new Sandbox();
        await using var live = await Start(temp.Path, Settings(temp.Path) with { GuestAccess = "invite" });
        var accounts = live.Runtime.Access!.Accounts;
        accounts.CreateOwner("owner", "owner-password");
        using var token = AsAdmin(live);
        var (first, firstInvite, _) = await Join(live, "Sam");
        var (second, _, _) = await Join(live, "Kim");
        var (third, _, _) = await Join(live, "Ana");
        using var sam = live.Client(Site(GuestCookie(first)));
        using var kim = live.Client(Site(GuestCookie(second)));
        using var ana = live.Client(Site(GuestCookie(third)));
        Check.Equal(HttpStatusCode.OK, (await sam.GetAsync("/api/v1/auth/me")).StatusCode);
        Check.Equal("guest", (await sam.GetFromJsonAsync<JsonObject>("/api/v1/auth/me"))!["role"]!.GetValue<string>());

        // Revoked by an admin: the very next request is anonymous.
        Check.Equal(HttpStatusCode.OK, (await token.DeleteAsync("/api/v1/guests/invites/" + firstInvite)).StatusCode);
        Check.Equal(HttpStatusCode.NotFound, (await token.DeleteAsync("/api/v1/guests/invites/" + firstInvite)).StatusCode);
        Check.Equal(HttpStatusCode.Unauthorized, (await sam.GetAsync("/api/v1/auth/me")).StatusCode);
        Check.Equal(HttpStatusCode.Unauthorized, (await sam.GetAsync("/api/v1/sources")).StatusCode);
        // One device revoked by its id.
        var kimDevice = accounts.Guests().Devices.Single(device => device.Label == "Kim").Id;
        Check.Equal(HttpStatusCode.OK, (await token.DeleteAsync("/api/v1/guests/devices/" + kimDevice)).StatusCode);
        Check.Equal(HttpStatusCode.Unauthorized, (await kim.GetAsync("/api/v1/auth/me")).StatusCode);
        // Sign-out on the device forgets it (the token is removed, a copied cookie is dead); the invite stays.
        var (fourth, _, _) = await Join(live, "Lee");
        using (var lee = live.Client(Site(GuestCookie(fourth))))
        {
            var signedOut = await lee.PostAsync("/api/v1/auth/logout", null);
            Check.Equal(HttpStatusCode.OK, signedOut.StatusCode);
            Check.True(signedOut.Headers.GetValues("Set-Cookie").Any(value => value.StartsWith(AccessControlMiddleware.GuestCookie + "=;", StringComparison.Ordinal)), "the guest cookie is cleared");
            Check.Equal(HttpStatusCode.Unauthorized, (await lee.GetAsync("/api/v1/auth/me")).StatusCode);
            Check.True(accounts.Guests() is { } after && after.Invites.Any(invite => invite.Label == "Lee") && after.Devices.All(device => device.Label != "Lee"), "the device is gone, the invite stays");
        }

        // GUEST_ACCESS is owner-only; the owner switching it off ends every invite and device inside the save.
        var revision = (await token.GetFromJsonAsync<JsonObject>("/api/v1/settings"))!["revision"]!.GetValue<string>();
        JsonObject Off(string at) => new() { ["revision"] = at, ["values"] = new JsonObject { ["GUEST_ACCESS"] = "off" } };
        Check.Equal(HttpStatusCode.Forbidden, (await token.PutAsync("/api/v1/settings", Json(Off(revision)))).StatusCode);
        Check.Equal(HttpStatusCode.Forbidden, (await token.PutAsync("/api/v1/settings", Json(new() { ["revision"] = revision, ["values"] = new JsonObject { ["GUEST_TOKEN_IDLE_DAYS"] = 365 } }))).StatusCode);
        Check.Equal(HttpStatusCode.OK, (await ana.GetAsync("/api/v1/auth/me")).StatusCode);
        var ownerId = accounts.Accounts().Single(account => account.Role == Role.Owner).Id;
        using var owner = live.Client(Site(("Cookie", AccessControlMiddleware.SessionCookie + "=" + accounts.IssueSession(ownerId))));
        Check.Equal(HttpStatusCode.BadRequest, (await owner.PutAsync("/api/v1/settings", Json(new() { ["revision"] = revision, ["values"] = new JsonObject { ["GUEST_TOKEN_IDLE_DAYS"] = 0 } }))).StatusCode);
        Check.Equal(HttpStatusCode.BadRequest, (await owner.PutAsync("/api/v1/settings", Json(new() { ["revision"] = revision, ["values"] = new JsonObject { ["GUEST_ACCESS"] = "open" } }))).StatusCode);
        Check.Equal(HttpStatusCode.OK, (await owner.PutAsync("/api/v1/settings", Json(Off(revision)))).StatusCode);
        Check.Equal(HttpStatusCode.Unauthorized, (await ana.GetAsync("/api/v1/auth/me")).StatusCode);
        Check.True(accounts.Guests() is { Invites.Count: 0, Devices.Count: 0 }, "switching off removed every invite and device");
        Check.Equal("off", (await token.GetFromJsonAsync<JsonObject>("/api/v1/guests"))!["mode"]!.GetValue<string>());
        // Switched on again: the old token and nothing else came back.
        revision = (await token.GetFromJsonAsync<JsonObject>("/api/v1/settings"))!["revision"]!.GetValue<string>();
        Check.Equal(HttpStatusCode.OK, (await owner.PutAsync("/api/v1/settings", Json(new() { ["revision"] = revision, ["values"] = new JsonObject { ["GUEST_ACCESS"] = "invite", ["GUEST_TOKEN_IDLE_DAYS"] = 7 } }))).StatusCode);
        var again = (await token.GetFromJsonAsync<JsonObject>("/api/v1/guests"))!;
        Check.True(again["mode"]!.GetValue<string>() == "invite" && again["idle_days"]!.GetValue<int>() == 7 && again["invites"]!.AsArray().Count == 0, again.ToJsonString());
        Check.Equal(HttpStatusCode.Unauthorized, (await ana.GetAsync("/api/v1/auth/me")).StatusCode);
        var changes = live.Runtime.Access.Log.Snapshot("guest-access-changed")["items"]!.AsArray().Select(row => row!["detail"]!.GetValue<string>()).ToArray();
        Check.True(changes.Any(line => line.StartsWith("GUEST_ACCESS = off: ", StringComparison.Ordinal)) && changes.Any(line => line.Contains("GUEST_ACCESS = invite", StringComparison.Ordinal)), string.Join(" | ", changes));
        foreach (var kind in new[] { "guest-invite-revoked", "guest-device-revoked" })
            Check.True(live.Runtime.Access.Log.Snapshot(kind)["items"]!.AsArray().Count > 0, "logged: " + kind);

        // A start with the setting off ends what the file still holds (the setting was changed while the app was down).
        using var startRoot = new Sandbox();
        string kept;
        await using (var before = await Start(startRoot.Path, Settings(startRoot.Path) with { GuestAccess = "invite" }))
            (kept, _, _) = await Join(before, "Sam");
        await using (var after = await Start(startRoot.Path, Settings(startRoot.Path)))
            Check.True(after.Runtime.Access!.Accounts.Guests() is { Invites.Count: 0, Devices.Count: 0 }, "a start with GUEST_ACCESS off removed the stored guests");
        await using (var later = await Start(startRoot.Path, Settings(startRoot.Path) with { GuestAccess = "invite" }))
        {
            using var old = later.Client(Site(GuestCookie(kept)));
            Check.Equal(HttpStatusCode.Unauthorized, (await old.GetAsync("/api/v1/auth/me")).StatusCode);
        }
    }

    private static async Task GuestExternal()
    {
        const string Proxy = "172.18.0.9", Lan = "192.168.1.20";
        using var temp = new Sandbox();
        await using var app = await Start(temp.Path, Settings(temp.Path, "external") with
            { AuthOwnerExternalUser = "boss", AuthTrustedProxies = "172.18.0.0/16", AuthFallbackMethod = "forms", GuestAccess = "invite" });
        // The portal's guest group gives the guest role and the portal's name; it needs no invite and gets no token.
        using var pat = app.Client(Site(("Remote-User", "Pat"), ("Remote-Groups", "users,family"), ("X-Test-Peer", Proxy)));
        var me = (await pat.GetFromJsonAsync<JsonObject>("/api/v1/auth/me"))!;
        Check.True(me["role"]!.GetValue<string>() == "guest" && me["user"]!.GetValue<string>() == "Pat" && me["via"]!.GetValue<string>() == "external" && me["guest_identity"] is null, me.ToJsonString());
        Check.Equal(HttpStatusCode.OK, (await pat.GetAsync("/api/v1/guest/catalogue/entries")).StatusCode);
        Check.Equal(HttpStatusCode.Forbidden, (await pat.GetAsync("/api/v1/entries/1/refresh")).StatusCode);
        Check.Equal(HttpStatusCode.Forbidden, (await pat.PostAsync("/api/v1/keys", Json(new()))).StatusCode);
        // Not in the group: nobody.
        using (var eve = app.Client(Site(("Remote-User", "eve"), ("Remote-Groups", "users"), ("X-Test-Peer", Proxy))))
            Check.Equal(HttpStatusCode.Unauthorized, (await eve.GetAsync("/api/v1/sources")).StatusCode);

        // The LAN login page follows the invite rule: made by an admin (here the owner through the portal), used off the proxy.
        using var boss = app.Client(Site(("Remote-User", "boss"), ("X-Test-Peer", Proxy)));
        var overview = (await boss.GetFromJsonAsync<JsonObject>("/api/v1/guests"))!;
        Check.True(overview["invites_work"]!.GetValue<string>() == "fallback-login-page" && overview["portal_guest_groups"]!.GetValue<string>() == "family", overview.ToJsonString());
        var made = (await (await boss.PostAsync("/api/v1/guests/invites", Json(new() { ["label"] = "Sam" }))).Content.ReadFromJsonAsync<JsonObject>())!;
        var code = made["link"]!["path"]!.GetValue<string>().Split('#')[1];
        // Through the proxy the exchange is refused (and the code is not spent by the attempt).
        using (var throughProxy = app.Client(Site(("X-Test-Peer", Proxy))))
            Check.Equal(HttpStatusCode.Conflict, (await throughProxy.PostAsync("/api/v1/guests/exchange", Json(new() { ["code"] = code }))).StatusCode);
        using var lan = app.Client(Site(("X-Test-Peer", Lan)));
        var exchanged = await lan.PostAsync("/api/v1/guests/exchange", Json(new() { ["code"] = code, ["device"] = "Tablet" }));
        Check.Equal(HttpStatusCode.OK, exchanged.StatusCode);
        var token = exchanged.Headers.GetValues("Set-Cookie").Single().Split(';')[0][(AccessControlMiddleware.GuestCookie.Length + 1)..];
        using (var guest = app.Client(Site(GuestCookie(token), ("X-Test-Peer", Lan))))
            Check.Equal("Sam", (await guest.GetFromJsonAsync<JsonObject>("/api/v1/auth/me"))!["user"]!.GetValue<string>());
        // From the proxy the cookie is never read: it gives nothing alone and adds nothing to what the portal says.
        using (var cookieOnly = app.Client(Site(GuestCookie(token), ("X-Test-Peer", Proxy))))
            Check.Equal(HttpStatusCode.Unauthorized, (await cookieOnly.GetAsync("/api/v1/auth/me")).StatusCode);
        using (var named = app.Client(Site(GuestCookie(token), ("Remote-User", "eve"), ("Remote-Groups", "users"), ("X-Test-Peer", Proxy))))
            Check.Equal(HttpStatusCode.Unauthorized, (await named.GetAsync("/api/v1/sources")).StatusCode);
        // Off the proxy identity headers are not read: a guest cannot name themselves an admin.
        using (var spoof = app.Client(Site(GuestCookie(token), ("Remote-User", "boss"), ("Remote-Groups", "admins"), ("X-Test-Peer", Lan))))
            Check.Equal("guest", (await spoof.GetFromJsonAsync<JsonObject>("/api/v1/auth/me"))!["role"]!.GetValue<string>());

        // External sign-in without the fallback, and Basic sign-in: there is no login page, so no invites.
        foreach (var settings in new Func<string, AutoSourcarrSettings>[]
        {
            root => Settings(root, "external") with { AuthOwnerExternalUser = "boss", AuthTrustedProxies = "172.18.0.0/16", GuestAccess = "invite" },
            root => Settings(root, "basic") with { GuestAccess = "invite" },
        })
        {
            using var root = new Sandbox();
            await using var none = await Start(root.Path, settings(root.Path));
            using var admin = none.Client(Site(("X-Admin-Token", "configured-admin-token"), ("X-Test-Peer", Lan)));
            Check.Equal("none", (await admin.GetFromJsonAsync<JsonObject>("/api/v1/guests"))!["invites_work"]!.GetValue<string>());
            Check.Equal(HttpStatusCode.Conflict, (await admin.PostAsync("/api/v1/guests/invites", Json(new() { ["label"] = "Sam" }))).StatusCode);
            Check.Equal(HttpStatusCode.Conflict, (await admin.PostAsync("/api/v1/guests/exchange", Json(new() { ["code"] = "asi_" + new string('f', 64) }))).StatusCode);
            // A token that exists in the file (made under another sign-in method) is not read here.
            var store = none.Runtime.Access!.Accounts;
            var dormant = store.ExchangeGuestInvite(store.CreateGuestInvite("Kim", "owner").Code, "Phone")!.Value.Token;
            using var guest = none.Client(Site(GuestCookie(dormant), ("X-Test-Peer", Lan)));
            Check.Equal(HttpStatusCode.Unauthorized, (await guest.GetAsync("/api/v1/auth/me")).StatusCode);
        }
    }

    private static async Task GuestRouteLimits()
    {
        using var temp = new Sandbox();
        await using var app = await Start(temp.Path, Settings(temp.Path) with { GuestAccess = "invite" });
        var limits = app.Runtime.GuestRequestsForTests!;
        Check.True(limits.Exchange.Limit == 10 && limits.PerGuest.Limit == 600 && limits.PerAddress.Limit == 1200, "the limits in force");
        var (token, _, _) = await Join(app, "Sam", ("X-Test-Peer", "192.168.1.30"));
        var (otherToken, _, _) = await Join(app, "Kim", ("X-Test-Peer", "192.168.1.31"));

        // Invite exchanges: 10 per address in 15 minutes, right or wrong; another address is not affected.
        using var guesser = app.Client(Site(("X-Test-Peer", "192.168.1.40")));
        for (var attempt = 0; attempt < 10; attempt++)
            Check.Equal(HttpStatusCode.BadRequest, (await guesser.PostAsync("/api/v1/guests/exchange", Json(new() { ["code"] = "asi_" + attempt.ToString("x64") }))).StatusCode);
        var refused = await guesser.PostAsync("/api/v1/guests/exchange", Json(new() { ["code"] = "asi_" + new string('f', 64) }));
        Check.True(refused.StatusCode == HttpStatusCode.TooManyRequests && refused.Headers.RetryAfter is not null, "the 11th exchange from one address is refused: " + refused.StatusCode);
        using (var elsewhere = app.Client(Site(("X-Test-Peer", "192.168.1.41"))))
            Check.Equal(HttpStatusCode.BadRequest, (await elsewhere.PostAsync("/api/v1/guests/exchange", Json(new() { ["code"] = "asi_" + new string('f', 64) }))).StatusCode);

        // Guest requests: 600 a minute per guest identity, whatever the address; another guest and an admin are not affected.
        // Refused requests count like answered ones, and only a few of a guest's refusals a minute reach the security log.
        using var guest = app.Client(Site(GuestCookie(token), ("X-Test-Peer", "192.168.1.30")));
        for (var request = 0; request < 40; request++)
            Check.Equal(HttpStatusCode.Forbidden, (await guest.PostAsync("/api/v1/keys", Json(new()))).StatusCode);
        var denied = app.Runtime.Access!.Log.Snapshot("access-denied")["items"]!.AsArray().Count(row => row!["user"]!.GetValue<string>() == "Sam");
        Check.True(denied is > 0 and <= 5, "a guest's refusals in the log: " + denied);
        for (var request = 40; request < 600; request++)
        {
            var status = (await guest.GetAsync("/api/v1/auth/me")).StatusCode;
            if (status != HttpStatusCode.OK) throw new InvalidOperationException("request " + request + " answered " + status);
        }
        var limited = await guest.GetAsync("/api/v1/auth/me");
        Check.True(limited.StatusCode == HttpStatusCode.TooManyRequests && limited.Headers.RetryAfter is not null, "over the limit: " + limited.StatusCode);
        using (var moved = app.Client(Site(GuestCookie(token), ("X-Test-Peer", "192.168.1.99"))))
        {
            Check.Equal(HttpStatusCode.TooManyRequests, (await moved.GetAsync("/api/v1/sources")).StatusCode);
            Check.Equal(HttpStatusCode.TooManyRequests, (await moved.PostAsync("/api/v1/keys", Json(new()))).StatusCode);
        }
        using (var other = app.Client(Site(GuestCookie(otherToken), ("X-Test-Peer", "192.168.1.31"))))
            Check.Equal(HttpStatusCode.OK, (await other.GetAsync("/api/v1/auth/me")).StatusCode);
        using (var admin = app.Client(Site(("X-Admin-Token", "configured-admin-token"), ("X-Test-Peer", "192.168.1.30"))))
            Check.Equal(HttpStatusCode.OK, (await admin.GetAsync("/api/v1/auth/me")).StatusCode);
        // Pages and public routes are not counted (the login page and the app shell must still load).
        Check.Equal(HttpStatusCode.OK, (await guest.GetAsync("/")).StatusCode);
        Check.Equal(HttpStatusCode.OK, (await guest.GetAsync("/api/v1/auth/status")).StatusCode);
    }

    // ---- snapshots ----------------------------------------------------------------------------------------------------

    /// <summary>Field names a guest must never read, wherever they sit.</summary>
    private static readonly string[] ForbiddenFields =
    [
        "confidence", "match_type", "locked", "active", "initialized", "manual_preferred_title", "color_confidence", "metadata_json", "base_url", "source_manga_url", "thumbnail_url",
        "icon_url", "normalized", "identity_scope", "source_priority", "priority", "group_id", "group_name", "group_priority", "enabled_language", "enabled_search", "enabled_chapters",
        "official_manual", "last_seen", "chapter_check_error", "source_errors", "quality_score", "chapter_key", "hidden", "serving_candidate_id", "serving_source_entry_id",
        "serving_source_entry_title", "match_confidence", "discovery_score", "cache_hit", "persistent_cache", "missing_metadata", "cover_cached", "path", "database_dir", "data_dir",
    ];

    private static void Keys(JsonNode? node, HashSet<string> into)
    {
        if (node is JsonObject found) foreach (var (key, value) in found) { into.Add(key); Keys(value, into); }
        else if (node is JsonArray list) foreach (var item in list) Keys(item, into);
    }

    private static void AssertGuestKeys(JsonNode? node, string what)
    {
        var keys = new HashSet<string>(StringComparer.Ordinal);
        Keys(node, keys);
        Check.True(keys.Count > 0, what + ": nothing to check");
        var extra = keys.Where(key => !GuestProjection.Allowed.Contains(key)).Order(StringComparer.Ordinal).ToArray();
        Check.True(extra.Length == 0, what + " carries fields outside the allow-list: " + string.Join(", ", extra));
        var forbidden = keys.Intersect(ForbiddenFields, StringComparer.Ordinal).ToArray();
        Check.True(forbidden.Length == 0, what + " carries forbidden fields: " + string.Join(", ", forbidden));
    }

    private static void GuestProjectionKeys()
    {
        Check.True(!GuestProjection.Allowed.Intersect(ForbiddenFields, StringComparer.Ordinal).Any(), "the allow-list names no forbidden field");
        // An entry as the catalogue queries return it (every column of the tables, plus what the queries add), with a
        // secret in every field that must not get out.
        const string Secret = "must-not-leak";
        JsonObject Record() => new()
        {
            ["id"] = 5, ["entry_id"] = 1, ["source_id"] = "7", ["source_manga_id"] = 70, ["source_manga_url"] = "/" + Secret, ["source_title"] = "Title at the source",
            ["confidence"] = 0.97, ["match_type"] = Secret, ["locked"] = 1, ["active"] = 1, ["initialized"] = 1, ["thumbnail_url"] = "https://" + Secret + "/c.jpg", ["description"] = Secret,
            ["author"] = Secret, ["artist"] = Secret, ["genre"] = Secret, ["status"] = 1, ["real_url"] = "https://source.example/title/70", ["metadata_json"] = "{\"x\":\"" + Secret + "\"}",
            ["last_checked"] = "2026-12-01", ["source_name"] = "Alpha", ["source_lang"] = "en", ["source_priority"] = 3, ["base_url"] = "https://" + Secret,
            ["chapter_count"] = 12, ["latest_chapter"] = 12.5, ["missing_chapter_count"] = 0, ["chapters_checked"] = true, ["chapter_checked_at"] = "2026-12-01", ["chapter_check_error"] = Secret,
        };
        var entry = new JsonObject
        {
            ["id"] = 1, ["preferred_title"] = "A Title", ["description"] = "About it", ["thumbnail_url"] = "https://" + Secret + "/t.jpg", ["status"] = 1, ["author"] = "Writer", ["artist"] = "Artist",
            ["genre"] = "Drama", ["manual_preferred_title"] = 1, ["color_mode"] = "color", ["color_confidence"] = 0.5, ["media_mode"] = "manga", ["created_at"] = "2026-01-01", ["updated_at"] = "2026-01-02",
            ["match_count"] = 1, ["entry_match_count"] = 2, ["sources"] = new JsonArray("Alpha"), ["status_label"] = "Ongoing", ["url"] = "1", ["canonical_id"] = 1, ["cover_url"] = "/api/v1/covers/1",
            ["cover_cached"] = true, ["metadata_complete"] = false, ["missing_metadata"] = new JsonArray(Secret), ["description_for_extension"] = "About it", ["new_column"] = Secret,
            ["titles"] = new JsonArray(new JsonObject { ["id"] = 3, ["entry_id"] = 1, ["title"] = "Another Title", ["normalized"] = Secret, ["language"] = "en", ["title_type"] = "alias", ["source_id"] = Secret, ["source_manga_id"] = 70 }),
            ["matches"] = new JsonArray(Record()), ["source_variants"] = new JsonArray(Record()),
            ["identities"] = new JsonArray(new JsonObject { ["provider"] = "anilist", ["provider_name"] = "AniList", ["external_id"] = "9", ["external_url"] = "https://anilist.co/manga/9", ["identity_scope"] = Secret,
                ["confidence"] = 1, ["match_type"] = Secret, ["locked"] = 1, ["title"] = Secret, ["description"] = Secret, ["thumbnail_url"] = Secret, ["last_checked"] = Secret }),
        };
        var projected = GuestProjection.Entry(entry);
        AssertGuestKeys(projected, "the entry");
        var text = projected.ToJsonString();
        Check.True(!text.Contains(Secret, StringComparison.Ordinal), text);
        Check.True(text.Contains("A Title", StringComparison.Ordinal) && text.Contains("Another Title", StringComparison.Ordinal) && text.Contains("https://source.example/title/70", StringComparison.Ordinal)
            && text.Contains("https://anilist.co/manga/9", StringComparison.Ordinal) && text.Contains("\"chapter_count\":12", StringComparison.Ordinal), "what the entry page shows stays: " + text);
        Check.True(entry.ToJsonString().Contains(Secret, StringComparison.Ordinal), "the original answer is not changed");

        var list = GuestProjection.List(new JsonObject { ["items"] = new JsonArray(entry.DeepClone()), ["page_size"] = 50, ["has_next_page"] = false, ["source_errors"] = new JsonArray(new JsonObject { ["message"] = Secret }),
            ["cache_hit"] = true, ["persistent_cache"] = true, ["cache_updated_at"] = "2026-12-01", ["cache_age_seconds"] = 3, ["refreshing"] = false, ["cataloged_entries"] = 0, ["next_cursor"] = "9", ["has_more"] = true });
        AssertGuestKeys(list, "a list");
        Check.True(!list.ToJsonString().Contains(Secret, StringComparison.Ordinal) && list["items"]!.AsArray().Count == 1 && list["next_cursor"]!.GetValue<string>() == "9", list.ToJsonString());

        var sources = GuestProjection.Sources(new JsonObject { ["items"] = new JsonArray(new JsonObject { ["source_id"] = "7", ["name"] = "Alpha", ["display_name"] = "", ["lang"] = "en", ["base_url"] = "https://" + Secret,
            ["icon_url"] = Secret, ["supports_latest"] = true, ["enabled_language"] = true, ["enabled_search"] = true, ["enabled_chapters"] = true, ["priority"] = 1, ["last_seen"] = Secret, ["available"] = true,
            ["group_id"] = 2, ["official"] = false, ["official_manual"] = false, ["group_name"] = Secret, ["group_priority"] = 1 }) });
        AssertGuestKeys(sources, "the source list");
        Check.True(!sources.ToJsonString().Contains(Secret, StringComparison.Ordinal) && sources.ToJsonString().Contains("Alpha", StringComparison.Ordinal));

        var chapters = GuestProjection.Chapters([new JsonObject { ["id"] = 4, ["entry_id"] = 1, ["chapter_key"] = Secret, ["chapter_number"] = 3, ["volume_number"] = -1, ["display_name"] = "Chapter 3", ["hidden"] = 0,
            ["created_at"] = "2026-01-01", ["updated_at"] = "2026-01-01", ["candidate_count"] = 2, ["upload_date"] = 5, ["url"] = "4", ["serving_candidate_id"] = 99, ["serving_source_id"] = "7", ["serving_source_name"] = "Alpha",
            ["serving_source_entry_id"] = 1, ["serving_source_entry_title"] = Secret, ["serving_official"] = false, ["content_access"] = "open", ["unlock_at"] = 0 }]);
        AssertGuestKeys(chapters, "the chapter list");
        Check.True(!chapters.ToJsonString().Contains(Secret, StringComparison.Ordinal) && chapters.ToJsonString().Contains("Chapter 3", StringComparison.Ordinal));
    }

    private static async Task GuestSnapshots()
    {
        long clock = 1_000_000;
        using var cache = new GuestSnapshotCache(builders: 1, milliseconds: () => Interlocked.Read(ref clock)) { MaximumEntries = 3, MaximumBytes = 1000 };
        var events = new EventStream();
        _ = cache.Follow(events, new HashSet<string> { "catalogue" });
        var version = 0; var running = 0; var most = 0;
        Func<CancellationToken, Task<GuestSnapshot>> Build(string key) => async _ =>
        {
            most = Math.Max(most, Interlocked.Increment(ref running));
            await Task.Delay(5);
            Interlocked.Decrement(ref running);
            return new GuestSnapshot(200, Encoding.UTF8.GetBytes(key + " v" + Volatile.Read(ref version)));
        };
        var minute = TimeSpan.FromMinutes(1); var wait = TimeSpan.FromSeconds(10);
        async Task<string?> Read(string key) => await cache.GetAsync(key, minute, Build(key), wait, CancellationToken.None) is { } snapshot ? Encoding.UTF8.GetString(snapshot.Body) : null;

        // The first read builds; 50 readers of the same key at once share that build; after it every read is a hit.
        var first = await Task.WhenAll(Enumerable.Range(0, 50).Select(_ => Read("list")));
        Check.True(first.All(text => text == "list v0") && cache.Builds == 1, "one build for 50 readers: " + cache.Builds);
        for (var index = 0; index < 100; index++) Check.Equal("list v0", await Read("list"));
        Check.True(cache.Builds == 1 && cache.Hits >= 100, "fresh snapshots are served without a build");

        // A change event of another topic changes nothing; one of ours makes the snapshot stale. Inside the minimum fresh
        // time the old snapshot is still served (a busy publisher cannot force a rebuild per request); after it the next
        // read rebuilds.
        version = 1;
        events.Publish("tasks");
        events.Publish("catalogue");
        await Task.Delay(100);
        Check.Equal("list v0", await Read("list"));
        Interlocked.Add(ref clock, 3000);
        string? refreshed = null;
        for (var tries = 0; tries < 200 && (refreshed = await Read("list")) != "list v1"; tries++) await Task.Delay(25);
        Check.Equal("list v1", refreshed);
        var builds = cache.Builds;
        Check.True(builds == 2, "one rebuild after the change: " + builds);
        Check.Equal("list v1", await Read("list"));
        Check.Equal(builds, cache.Builds);
        // Without any event a snapshot is rebuilt when it is older than its maximum age.
        version = 2; Interlocked.Add(ref clock, 61_000);
        Check.Equal("list v2", await Read("list"));

        // Builds run one at a time, whatever the number of readers and keys.
        await Task.WhenAll(Enumerable.Range(0, 50).Select(index => Read("key-" + (index % 10))));
        Check.Equal(1, most);
        // Bounded: at most 3 snapshots stay (least recently used go first), and the bytes are counted.
        Check.True(cache.Entries <= 3 && cache.Bytes <= 1000, "entries " + cache.Entries + ", bytes " + cache.Bytes);

        // A build that fails gives "nothing yet" (the route answers retry) and is tried again; a stale snapshot is kept.
        var failing = true;
        Func<CancellationToken, Task<GuestSnapshot>> flaky = _ => failing ? throw new InvalidOperationException("database is locked") : Task.FromResult(new GuestSnapshot(200, "ok"u8.ToArray()));
        Check.True(await cache.GetAsync("flaky", minute, flaky, wait, CancellationToken.None) is null, "a failed build answers nothing");
        failing = false;
        Check.True(await cache.GetAsync("flaky", minute, flaky, wait, CancellationToken.None) is { Status: 200 }, "the next read builds again");
        failing = true; Interlocked.Add(ref clock, 61_000);
        Check.True(await cache.GetAsync("flaky", minute, flaky, wait, CancellationToken.None) is { Status: 200 }, "a snapshot that cannot be rebuilt is still served");

        // A reader does not wait longer than its wait for a slow build; the build goes on and the next read has it.
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        Func<CancellationToken, Task<GuestSnapshot>> slow = async _ => { await release.Task; return new GuestSnapshot(200, "slow"u8.ToArray()); };
        var watch = Stopwatch.StartNew();
        Check.True(await cache.GetAsync("slow", minute, slow, TimeSpan.FromMilliseconds(50), CancellationToken.None) is null && watch.ElapsedMilliseconds < 5000, "the reader gave up after its wait");
        // While that build holds the one builder, more misses queue up to the cap and the rest are answered "retry" at once.
        var queued = Enumerable.Range(0, cache.MaximumPending + 20).Select(index => cache.GetAsync("q" + index, minute, Build("q" + index), TimeSpan.FromMilliseconds(1), CancellationToken.None)).ToArray();
        Check.True((await Task.WhenAll(queued)).All(snapshot => snapshot is null), "nothing is built while the builder is busy");
        release.SetResult();
        for (var tries = 0; tries < 200 && await cache.GetAsync("slow", minute, slow, TimeSpan.FromMilliseconds(50), CancellationToken.None) is null; tries++) await Task.Delay(25);
        Check.True(await cache.GetAsync("slow", minute, slow, wait, CancellationToken.None) is { Status: 200 }, "the slow build finished off the request path");
    }

    private static void SeedCatalogue(ApplicationRuntime runtime, int entries)
    {
        runtime.Database.Write(DatabaseFile.Catalog, session =>
        {
            session.Execute("INSERT INTO source_config(source_id,name,lang,base_url,last_seen) VALUES('1','Alpha','en','https://alpha.example','2026-01-01')");
            for (var id = 1; id <= entries; id++)
            {
                session.Execute("INSERT INTO entries(id,preferred_title,author,thumbnail_url,created_at,updated_at) VALUES($id,$title,'Writer','https://alpha.example/cover.jpg','2026-01-01','2026-01-01')", ("$id", id), ("$title", "Seeded Title " + id));
                session.Execute("INSERT INTO source_matches(entry_id,source_id,source_manga_id,source_manga_url,source_title,match_type,confidence,real_url,last_checked) VALUES($e,'1',$m,'/manga/internal',$t,'auto',0.97,'https://alpha.example/title','2026-01-01')",
                    ("$e", id), ("$m", id * 10L), ("$t", "Seeded Title " + id));
            }
            return 0;
        });
    }

    private static async Task GuestSnapshotRoutes()
    {
        using var temp = new Sandbox();
        await using var app = await Start(temp.Path, Settings(temp.Path) with { GuestAccess = "invite" });
        SeedCatalogue(app.Runtime, 120);
        var (token, _, _) = await Join(app, "Sam");
        using var guest = app.Client(Site(GuestCookie(token)));
        var cache = app.Runtime.GuestRequestsForTests!.Snapshots;

        // The list, a second page, a search, an entry: allowed fields only, and what a guest page needs is there.
        var page = (await guest.GetFromJsonAsync<JsonObject>("/api/v1/guest/catalogue/entries?limit=50"))!;
        AssertGuestKeys(page, "the guest catalogue list");
        Check.True(page["items"]!.AsArray().Count == 50 && page["has_more"]!.GetValue<bool>() && page["items"]![0]!["preferred_title"]!.GetValue<string>() == "Seeded Title 120"
            && page["items"]![0]!["cover_url"]!.GetValue<string>() == "/api/v1/covers/120" && page["items"]![0]!["sources"]!.AsArray().Count == 1, page.ToJsonString()[..300]);
        var next = (await guest.GetFromJsonAsync<JsonObject>("/api/v1/guest/catalogue/entries?limit=50&cursor=" + page["next_cursor"]!.GetValue<string>()))!;
        Check.Equal("Seeded Title 70", next["items"]![0]!["preferred_title"]!.GetValue<string>());
        var found = (await guest.GetFromJsonAsync<JsonObject>("/api/v1/guest/catalogue/entries?search=Seeded%20Title%2077"))!;
        AssertGuestKeys(found, "the guest search");
        Check.True(found["items"]!.AsArray().Any(item => item!["preferred_title"]!.GetValue<string>() == "Seeded Title 77"), "search finds the title");
        var entry = (await guest.GetFromJsonAsync<JsonObject>("/api/v1/entries/7"))!;
        AssertGuestKeys(entry, "the guest entry");
        var entryText = entry.ToJsonString();
        Check.True(entry["matches"]!.AsArray().Count == 1 && entryText.Contains("https://alpha.example/title", StringComparison.Ordinal) && !entryText.Contains("/manga/internal", StringComparison.Ordinal)
            && !entryText.Contains("cover.jpg", StringComparison.Ordinal) && !entryText.Contains("0.97", StringComparison.Ordinal), entryText);
        AssertGuestKeys((await guest.GetFromJsonAsync<JsonObject>("/api/v1/sources"))!, "the guest source list");
        Check.Equal(HttpStatusCode.OK, (await guest.GetAsync("/api/v1/entries/7/chapters")).StatusCode);
        Check.Equal(HttpStatusCode.NotFound, (await guest.GetAsync("/api/v1/entries/999999")).StatusCode);
        Check.Equal(HttpStatusCode.UnprocessableEntity, (await guest.GetAsync("/api/v1/guest/catalogue/entries?limit=5000")).StatusCode);
        Check.Equal(HttpStatusCode.BadRequest, (await guest.GetAsync("/api/v1/guest/catalogue/entries?cursor=abc")).StatusCode);
        // A feed that is not stored yet: "preparing", and nothing was queued for it by the guest.
        var preparing = await guest.GetAsync("/api/v1/browse/popular");
        Check.True(preparing.StatusCode == HttpStatusCode.ServiceUnavailable && preparing.Headers.RetryAfter is not null, "popular without a stored feed: " + preparing.StatusCode);
        Check.True(!app.Runtime.Tasks.Snapshot().ToJsonString().Contains("feed", StringComparison.OrdinalIgnoreCase), "a guest read queues no feed crawl");
        // Status counts and health for a guest: counts only, as before, now from the cache.
        var health = (await guest.GetFromJsonAsync<JsonObject>("/api/v1/health"))!;
        Check.True(health["ok"] is not null && !health.ContainsKey("main_suwayomi") && !health.ContainsKey("repair_isolation") && health["sign_in"] is JsonObject signIn && !signIn.ContainsKey("gateway"), health.ToJsonString());
        Check.Equal(HttpStatusCode.OK, (await guest.GetAsync("/api/v1/status/stats")).StatusCode);

        // The admin reads the same list directly (no cache), with the same fields; the admin's own entry route still shows everything.
        using var admin = app.Client(Site(("X-Admin-Token", "configured-admin-token")));
        AssertGuestKeys((await admin.GetFromJsonAsync<JsonObject>("/api/v1/guest/catalogue/entries?limit=50"))!, "the guest list as an admin reads it");
        Check.True((await admin.GetStringAsync("/api/v1/entries/7")).Contains("\"confidence\"", StringComparison.Ordinal), "the admin's reads are unchanged");

        // Served from memory: the same reads again build nothing.
        var builds = cache.Builds;
        for (var round = 0; round < 5; round++)
        {
            Check.Equal(HttpStatusCode.OK, (await guest.GetAsync("/api/v1/guest/catalogue/entries?limit=50")).StatusCode);
            Check.Equal(HttpStatusCode.OK, (await guest.GetAsync("/api/v1/entries/7")).StatusCode);
        }
        Check.Equal(builds, cache.Builds);

        // 50 readers while the catalogue write gate is HELD by somebody else (a long write): every cached guest read is
        // answered; none of them needs the gate, the database or a job. An admin read of the same list waits for the gate.
        var held = new ManualResetEventSlim(); var release = new ManualResetEventSlim();
        var holder = new Thread(() => { lock (app.Runtime.CatalogueWriteGate) { held.Set(); release.Wait(TimeSpan.FromSeconds(60)); } }) { IsBackground = true };
        holder.Start();
        Check.True(held.Wait(TimeSpan.FromSeconds(10)), "the gate is held");
        try
        {
            var watch = Stopwatch.StartNew();
            var answers = await Task.WhenAll(Enumerable.Range(0, 50).Select(async reader =>
            {
                using var client = app.Client(Site(GuestCookie(token)));
                var list = await client.GetAsync("/api/v1/guest/catalogue/entries?limit=50");
                var one = await client.GetAsync("/api/v1/entries/7");
                return list.StatusCode == HttpStatusCode.OK && one.StatusCode == HttpStatusCode.OK;
            })).WaitAsync(TimeSpan.FromSeconds(20));
            Check.True(answers.All(ok => ok), "all 50 guest readers were answered while the write gate was held");
            Check.Equal(builds, cache.Builds);
            var adminRead = admin.GetAsync("/api/v1/guest/catalogue/entries?limit=50");
            await Task.Delay(300);
            Check.True(!adminRead.IsCompleted, "the direct read does wait for the gate (the test really holds it)");
            release.Set();
            Check.Equal(HttpStatusCode.OK, (await adminRead.WaitAsync(TimeSpan.FromSeconds(20))).StatusCode);
            _ = watch;
        }
        finally { release.Set(); holder.Join(TimeSpan.FromSeconds(10)); }

        // A change event of the app refreshes the snapshot: a new entry shows after the "catalogue" event (and the minimum fresh time).
        app.Runtime.Database.Write(DatabaseFile.Catalog, session => session.Execute("INSERT INTO entries(id,preferred_title,created_at,updated_at) VALUES(500,'Added Later','2026-02-01','2026-02-01')"));
        Check.Equal("Seeded Title 120", (await guest.GetFromJsonAsync<JsonObject>("/api/v1/guest/catalogue/entries?limit=50"))!["items"]![0]!["preferred_title"]!.GetValue<string>());
        app.Runtime.Events.PulseEntries("catalogue", TimeSpan.FromMilliseconds(10), [500]);
        string? top = null;
        for (var tries = 0; tries < 400 && top != "Added Later"; tries++)
        {
            await Task.Delay(25);
            top = (await guest.GetFromJsonAsync<JsonObject>("/api/v1/guest/catalogue/entries?limit=50"))!["items"]![0]!["preferred_title"]!.GetValue<string>();
        }
        Check.Equal("Added Later", top);
    }

    private static void GuestLoadHook()
    {
        var result = new JsonObject();
        Benchmarks.PerformanceBenchmark.GuestLoad(result, entries: 3000, guests: 50, seconds: 2);
        var under = result["page_first_under_guests_p95_ms"]!.GetValue<double>();
        var budget = Benchmarks.PerformanceBenchmark.Budgets["page_first_p95_ms"];
        Check.True(under <= budget, "an admin first page under 50 guest readers took " + under + " ms (budget " + budget + " ms): " + result.ToJsonString());
        Check.True(result["guest_reads"]!.GetValue<long>() > 1000 && result["guest_builds"]!.GetValue<long>() < result["guest_reads"]!.GetValue<long>() / 10, "the guests were answered from snapshots: " + result.ToJsonString());
        Check.Equal(1, result["guest_concurrent_builds_max"]!.GetValue<int>());
        // 0.6.2 (audit g12): the guests also read their own list, voted, and sent a request and a report each, none of it
        // failed, and the admin's search stayed inside its budget as well.
        Check.True(result["guest_failures"]!.GetValue<long>() == 0 && result["guest_votes"]!.GetValue<long>() > 0 && result["guest_own_reads"]!.GetValue<long>() > 0
            && result["guest_requests"]!.GetValue<long>() + result["guest_reports"]!.GetValue<long>() + result["guest_busy"]!.GetValue<long>() >= 100, "the guests' mix: " + result.ToJsonString());
        Check.True(result["search_under_guests_p95_ms"]!.GetValue<double>() <= Benchmarks.PerformanceBenchmark.Budgets["search_under_guests_p95_ms"], "an admin search under 50 guests: " + result.ToJsonString());
    }
}

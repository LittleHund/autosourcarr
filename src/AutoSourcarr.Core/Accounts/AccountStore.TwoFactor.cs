using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json.Nodes;
using AutoSourcarr.Core.Settings;

namespace AutoSourcarr.Core.Accounts;

/// <param name="Pending">A secret was made and waits for its first code; two-factor is not on yet.</param>
public sealed record TwoFactorStatus(bool Enabled, bool Pending, int RecoveryCodesLeft, long Since);

/// <summary>What the second sign-in step accepted.</summary>
public enum SecondFactor { None, Code, RecoveryCode }

/// <summary>An ownership handover the owner started and the chosen admin has not confirmed yet (AUTH-9).</summary>
public sealed record OwnerTransfer(string FromId, string FromName, string ToId, string ToName, long Expires);

/// <summary>
/// 0.6.1 (AUTH-7, AUTH-9): two-factor sign-in for accounts with a password, and owner transfer.
/// The authenticator secret is stored encrypted with the instance's config.key (the same AES-256-GCM field
/// encryption as secret settings and connections; associated data <c>accounts.&lt;id&gt;.two_factor</c>), so
/// accounts.json alone never yields codes. It leaves this class once, when it is made, and is never logged.
/// Recovery codes are 80 random bits each, stored as SHA-256 fingerprints, each usable once.
/// </summary>
public sealed partial class AccountStore
{
    public const int RecoveryCodeCount = 8;
    public static readonly TimeSpan PendingSecretLifetime = TimeSpan.FromMinutes(30), OwnerTransferLifetime = TimeSpan.FromMinutes(15);
    private OwnerTransfer? _transfer;

    public TwoFactorStatus TwoFactor(string accountId)
    {
        lock (_gate)
        {
            var user = Users().FirstOrDefault(row => Text(row, "id") == accountId) ?? throw new AccountException("Unknown account.");
            var active = Active(user);
            return new(active is not null, active is null && Pending(user) is not null, active?["recovery"] is JsonArray codes ? codes.Count : 0,
                active?["since"] is JsonValue since && since.TryGetValue<long>(out var at) ? at : 0);
        }
    }

    /// <summary>
    /// Step 1 of switching two-factor on: a new secret, kept aside until <see cref="ConfirmTwoFactor"/> sees a code made
    /// with it. Sign-in does not ask for a code before that. Asks for the password, so an unattended open session
    /// cannot add somebody else's phone. The secret is returned only here.
    /// </summary>
    public (string Secret, string Uri) BeginTwoFactor(string accountId, string password)
    {
        lock (_gate)
        {
            var user = Local(accountId);
            if (Active(user) is not null) throw new AccountException("Two-factor sign-in is already on for this account.");
            if (!PasswordHashing.Verify(password ?? "", Text(user, "password_hash"))) throw new AccountException("The password is wrong.") { Credentials = true };
            var secret = Totp.NewSecret();
            user["two_factor_pending"] = new JsonObject { ["secret"] = Protect(accountId, secret), ["created"] = _clock() };
            Save();
            return (secret, Totp.Uri(Text(user, "name"), secret));
        }
    }

    /// <summary>Step 2: the first code from the app switches two-factor on. Other sessions of the account end.</summary>
    /// <returns>The recovery codes, shown once.</returns>
    public IReadOnlyList<string> ConfirmTwoFactor(string accountId, string code)
    {
        lock (_gate)
        {
            var user = Local(accountId);
            if (Active(user) is not null) throw new AccountException("Two-factor sign-in is already on for this account.");
            var pending = Pending(user) ?? throw new AccountException("Start again: the secret was made more than 30 minutes ago or not at all.");
            var step = Totp.Match(Secret(accountId, pending), code, _clock(), long.MinValue)
                ?? throw new AccountException("That code is not right. Enter the 6 digits your authenticator app shows now; check that the phone's clock is set automatically.") { Credentials = true };
            var codes = NewRecoveryCodes(accountId, out var hashes);
            user.Remove("two_factor_pending");
            user["two_factor"] = new JsonObject { ["secret"] = pending["secret"]!.DeepClone(), ["since"] = _clock(), ["last_step"] = step, ["recovery"] = hashes };
            user["session_epoch"] = Epoch(user) + 1;
            Save();
            return codes;
        }
    }

    /// <summary>
    /// The second sign-in step: the current code from the app (each code once), or one of the recovery codes (each once).
    /// </summary>
    public SecondFactor VerifySecondFactor(string accountId, string? code, bool allowRecoveryCode = true)
    {
        lock (_gate)
        {
            var user = Users().FirstOrDefault(row => Text(row, "id") == accountId);
            return user is null ? SecondFactor.None : Verify(user, code, allowRecoveryCode);
        }
    }

    /// <summary>
    /// 0.6.1 (audit a8): the second sign-in step of a login whose password was right under <paramref name="epoch"/>.
    /// Null when that is no longer the account's sign-in (password changed, two-factor switched off or reset, recovery
    /// codes replaced, role changed, account removed or disabled): the password step decides again. Compared and
    /// checked under one lock, and a code is spent (last step, recovery code) in the same lock that accepts it.
    /// </summary>
    public SecondFactor? SecondStep(string accountId, long epoch, string? code)
    {
        lock (_gate)
        {
            var user = Users().FirstOrDefault(row => Text(row, "id") == accountId);
            if (user is null || Epoch(user) != epoch || user["disabled"]?.GetValue<bool>() == true || Text(user, "password_hash").Length == 0 || Active(user) is null) return null;
            return Verify(user, code, allowRecoveryCode: true);
        }
    }

    public void DisableTwoFactor(string accountId, string password, string code)
    {
        lock (_gate)
        {
            var user = Local(accountId);
            if (Active(user) is null && Pending(user) is null) throw new AccountException("Two-factor sign-in is not on for this account.");
            Check(user, password, code, allowRecoveryCode: true);
            Clear(user);
            // 0.6.1 (audit a8): a change of the sign-in ends the account's sessions and open login steps (the caller's session is renewed by the route).
            user["session_epoch"] = Epoch(user) + 1;
            Save();
        }
    }

    /// <summary>New recovery codes; the old ones stop working. Needs the password and a code from the app (not a recovery code).</summary>
    public IReadOnlyList<string> RegenerateRecoveryCodes(string accountId, string password, string code)
    {
        lock (_gate)
        {
            var user = Local(accountId);
            var active = Active(user) ?? throw new AccountException("Two-factor sign-in is not on for this account.");
            Check(user, password, code, allowRecoveryCode: false);
            var codes = NewRecoveryCodes(accountId, out var hashes);
            active["recovery"] = hashes;
            user["session_epoch"] = Epoch(user) + 1;
            Save();
            return codes;
        }
    }

    /// <summary>The owner switches another account's two-factor off (a lost phone and no recovery codes). Its sessions end.</summary>
    /// <returns>False when the account had none.</returns>
    public bool ResetTwoFactor(string accountId)
    {
        lock (_gate)
        {
            var user = Users().FirstOrDefault(row => Text(row, "id") == accountId) ?? throw new AccountException("No such account.");
            if (Roles.Parse(Text(user, "role")) == Role.Owner)
                throw new AccountException("The owner's two-factor sign-in is switched off by the owner (Settings > Security) or by the owner reset (AUTH_RESET_OWNER), not here.");
            if (!Clear(user)) return false;
            user["session_epoch"] = Epoch(user) + 1;
            Save();
            return true;
        }
    }

    /// <summary>
    /// AUTH-9: an instance backup recovery code (checked by the caller, SET-12) gives the owner a new password and
    /// switches the owner's two-factor off. The account, its role and its data stay; its sessions end.
    /// </summary>
    public Account RecoverOwner(string password) => RecoverOwner(password, out _);

    /// <summary>As above; also gives the new automatic admin token (the old one stops working in the same write).</summary>
    public Account RecoverOwner(string password, out string adminToken)
    {
        if (PasswordHashing.Problem(password) is { } problem) throw new AccountException(problem);
        lock (_gate)
        {
            var owner = Users().FirstOrDefault(user => Roles.Parse(Text(user, "role")) == Role.Owner) ?? throw new AccountException("There is no owner account.");
            owner["password_hash"] = PasswordHashing.Hash(password);
            owner["source"] = "local";
            owner["session_epoch"] = Epoch(owner) + 1;
            Clear(owner);
            _data["setup_code"] = "";
            _transfer = null;
            // 0.6.1 (audit p5b): whoever took the account over loses every session, also one signed with a key they read,
            // and the automatic admin token they could have read.
            NewSessionKey();
            adminToken = RotateAdminToken();
            Save();
            return ToAccount(owner);
        }
    }

    /// <summary>The handover waiting for its confirmation, or null (none, or its 15 minutes are over).</summary>
    public OwnerTransfer? PendingOwnerTransfer()
    {
        lock (_gate)
        {
            if (_transfer is not null && _transfer.Expires <= _clock()) _transfer = null;
            return _transfer;
        }
    }

    /// <summary>
    /// AUTH-9, step 1: the owner (password, and a code when two-factor is on) names the admin who becomes owner.
    /// Nothing changes yet. Kept in memory only: a restart drops it, which is the safe side.
    /// </summary>
    public OwnerTransfer StartOwnerTransfer(string ownerId, string targetId, string password, string code)
    {
        lock (_gate)
        {
            var owner = Local(ownerId);
            if (Roles.Parse(Text(owner, "role")) != Role.Owner) throw new AccountException("Only the owner hands ownership over.");
            var target = Users().FirstOrDefault(row => Text(row, "id") == targetId);
            if (target is null || Roles.Parse(Text(target, "role")) != Role.Admin || Text(target, "password_hash").Length == 0 || target["disabled"]?.GetValue<bool>() == true)
                throw new AccountException("Choose an admin account with a password. A guest is made admin first: remove the account and add it again as admin.");
            Check(owner, password, code, allowRecoveryCode: true);
            return _transfer = new(ownerId, Text(owner, "name"), targetId, Text(target, "name"), _clock() + (long)OwnerTransferLifetime.TotalSeconds);
        }
    }

    /// <summary>The owner withdraws the handover, or the chosen admin declines it.</summary>
    public OwnerTransfer? CancelOwnerTransfer(string accountId)
    {
        lock (_gate)
        {
            var pending = PendingOwnerTransfer();
            if (pending is null || (pending.FromId != accountId && pending.ToId != accountId)) return null;
            _transfer = null;
            return pending;
        }
    }

    /// <summary>
    /// AUTH-9, step 2: the chosen admin confirms (password, and a code when two-factor is on) within 15 minutes.
    /// The roles swap: the admin is owner, the old owner is an admin. Every session of both ends.
    /// </summary>
    public OwnerTransfer CompleteOwnerTransfer(string confirmerId, string password, string code) => CompleteOwnerTransfer(confirmerId, password, code, out _);

    /// <param name="adminToken">0.6.1 (audit a8): the automatic admin token is replaced in the same step and the same write
    /// as the role swap: only the owner reads it, so the old owner knew it, and it would have kept working for them.
    /// API keys need nothing here: a key belongs to no account and none carries owner rights (admin, script or reader).</param>
    public OwnerTransfer CompleteOwnerTransfer(string confirmerId, string password, string code, out string adminToken)
    {
        lock (_gate)
        {
            var pending = PendingOwnerTransfer() ?? throw new AccountException("There is no handover to confirm: none was started, or its 15 minutes are over. The owner starts it again.");
            if (pending.ToId != confirmerId) throw new AccountException("Only " + pending.ToName + " can confirm this handover.");
            var owner = Users().FirstOrDefault(row => Text(row, "id") == pending.FromId);
            var target = Users().FirstOrDefault(row => Text(row, "id") == pending.ToId);
            if (owner is null || target is null || Roles.Parse(Text(owner, "role")) != Role.Owner || Roles.Parse(Text(target, "role")) != Role.Admin
                || Text(target, "password_hash").Length == 0 || target["disabled"]?.GetValue<bool>() == true)
            {
                _transfer = null;
                throw new AccountException("The accounts changed since the handover was started. The owner starts it again.");
            }
            Check(target, password, code, allowRecoveryCode: true);
            owner["role"] = Roles.Name(Role.Admin); target["role"] = Roles.Name(Role.Owner);
            owner["session_epoch"] = Epoch(owner) + 1; target["session_epoch"] = Epoch(target) + 1;
            _transfer = null;
            adminToken = RotateAdminToken();
            // 0.6.1 (audit p5b): the old owner could read the instance's secrets; no session signed before the handover stays.
            NewSessionKey();
            Save();
            return pending;
        }
    }

    // The account must sign in with a password: two-factor belongs to that sign-in (external sign-in has the provider's).
    private JsonObject Local(string accountId)
    {
        var user = Users().FirstOrDefault(row => Text(row, "id") == accountId) ?? throw new AccountException("Unknown account.");
        if (Text(user, "password_hash").Length == 0) throw new AccountException("This account has no password. Two-factor sign-in is for accounts that sign in with a password.");
        return user;
    }

    private static JsonObject? Active(JsonObject user) => user["two_factor"] is JsonObject active && Text(active, "secret").Length > 0 ? active : null;

    private JsonObject? Pending(JsonObject user) =>
        user["two_factor_pending"] is JsonObject pending && Text(pending, "secret").Length > 0
        && pending["created"] is JsonValue created && created.TryGetValue<long>(out var at) && _clock() - at < (long)PendingSecretLifetime.TotalSeconds && _clock() >= at ? pending : null;

    private static bool Clear(JsonObject user) => user.Remove("two_factor") | user.Remove("two_factor_pending");

    /// <summary>Password, then the second factor when it is on. One answer for both, so it does not say which was wrong.</summary>
    private void Check(JsonObject user, string password, string code, bool allowRecoveryCode)
    {
        var passwordRight = PasswordHashing.Verify(password ?? "", Text(user, "password_hash"));
        if (Active(user) is null)
        {
            if (!passwordRight) throw new AccountException("The password is wrong.") { Credentials = true };
            return;
        }
        // The code is spent only together with the right password.
        if (!passwordRight || Verify(user, code, allowRecoveryCode) == SecondFactor.None)
            throw new AccountException(allowRecoveryCode ? "The password or the code is wrong. Enter your password and the 6 digits your authenticator app shows now, or a recovery code."
                : "The password or the code is wrong. Enter your password and the 6 digits your authenticator app shows now (a recovery code does not count here).") { Credentials = true };
    }

    private SecondFactor Verify(JsonObject user, string? code, bool allowRecoveryCode)
    {
        if (Active(user) is not { } active) return SecondFactor.None;
        var id = Text(user, "id");
        if (Totp.Digits6(code) is not null)
        {
            var last = active["last_step"] is JsonValue value && value.TryGetValue<long>(out var step) ? step : long.MinValue;
            if (Totp.Match(Secret(id, active), code, _clock(), last) is not { } matched) return SecondFactor.None;
            active["last_step"] = matched;
            Save();
            return SecondFactor.Code;
        }
        if (!allowRecoveryCode || RecoveryText(code) is not { } recovery || active["recovery"] is not JsonArray stored) return SecondFactor.None;
        var fingerprint = Encoding.ASCII.GetBytes(RecoveryFingerprint(id, recovery));
        JsonNode? used = null;
        foreach (var item in stored)
            if (item is JsonValue hash && hash.TryGetValue<string>(out var text) && CryptographicOperations.FixedTimeEquals(Encoding.ASCII.GetBytes(text), fingerprint)) used ??= item;
        if (used is null) return SecondFactor.None;
        stored.Remove(used);
        Save();
        return SecondFactor.RecoveryCode;
    }

    private static IReadOnlyList<string> NewRecoveryCodes(string accountId, out JsonArray hashes)
    {
        var codes = new string[RecoveryCodeCount];
        hashes = [];
        for (var i = 0; i < codes.Length; i++)
        {
            // 10 random bytes = 80 bits = 16 base32 characters, written in four groups.
            var raw = Totp.Base32(RandomNumberGenerator.GetBytes(10));
            codes[i] = string.Join('-', raw[..4], raw[4..8], raw[8..12], raw[12..]);
            hashes.Add(RecoveryFingerprint(accountId, raw));
        }
        return codes;
    }

    /// <summary>A recovery code as typed (any case, with or without dashes and spaces), or null when it has another shape.</summary>
    private static string? RecoveryText(string? code)
    {
        if (code is null || code.Length > 64) return null;
        var text = new string(code.Where(character => character is not (' ' or '-')).Select(char.ToUpperInvariant).ToArray());
        return text.Length == 16 && Totp.FromBase32(text) is not null ? text : null;
    }

    // 80 random bits need no slow hash (like API keys); the account id keeps one account's code from matching another's.
    private static string RecoveryFingerprint(string accountId, string code) => PasswordHashing.Fingerprint("recovery|" + accountId + "|" + code);

    private static string SecretName(string accountId) => "accounts." + accountId + ".two_factor";

    private string Protect(string accountId, string secret)
    {
        try { return SettingsSecrets.Open(_root, create: true).Protect(SecretName(accountId), secret); }
        catch (ConfigurationException error) { throw new AccountException("Two-factor sign-in cannot be set up: " + error.Message); }
    }

    private byte[] Secret(string accountId, JsonObject holder)
    {
        try
        {
            return Totp.FromBase32(SettingsSecrets.Open(_root, create: false).Unprotect(SecretName(accountId), Text(holder, "secret")))
                ?? throw new ConfigurationException("not a secret");
        }
        catch (ConfigurationException)
        {
            // Another config.key (restored without it) or an edited file. The text names no value.
            throw new AccountException("The two-factor data of this account cannot be read with this instance's config.key. The owner switches it off for the account under "
                + "Settings > Security; for the owner's own account use the owner reset (AUTH_RESET_OWNER).");
        }
    }
}

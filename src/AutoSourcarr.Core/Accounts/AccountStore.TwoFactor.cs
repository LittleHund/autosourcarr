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
/// <param name="FromEpoch">0.6.1 (audit s40): the session epochs of both accounts when the handover was started. A change
/// of either one's sign-in (password, two-factor, sign-out, a new session key) ends the handover.</param>
public sealed record OwnerTransfer(string FromId, string FromName, string ToId, string ToName, long Expires, long FromEpoch = 0, long ToEpoch = 0);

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

    // ---- 0.6.1 (audit s40): wrong two-factor codes are bounded per account -------------------------------------
    //
    // A wrong code can only be sent by someone who has the account's right password (every check below runs after the
    // password was accepted), and the sign-in slow-down only refuses per (name, address): with many addresses the
    // guesses multiplied. So wrong 6-digit codes are counted here, per account, whatever address, login step or route
    // they come from. After WrongCodeLimit wrong codes within WrongCodeWindow the codes of the authenticator app are
    // not looked at for that account for a pause that doubles each time it is reached again (15 min, 30 min, 1 h ...
    // 24 h at most) and is forgotten after a right code or 24 h of quiet after the pause.
    //
    // Arithmetic: 3 of 1,000,000 codes are valid at a time (the current step and one either side), so one guess is
    // right with p = 3e-6. Before: about 16 guesses per 15 minutes per address, 1,536 a day per address, 0.46 % a day
    // per address and no bound over addresses (100 addresses: about 37 % a day). Now, over all addresses together:
    // 10 guesses, then pauses of 15 min, 30 min, 1 h, 2 h, 4 h, 8 h, 16 h: 7 rounds = 70 guesses in the first 24 hours
    // (0.021 %), afterwards 10 guesses per 24 hours (0.003 % a day, about 1.1 % a year).
    //
    // Nobody is locked out for good: a recovery code of the account is still accepted during a pause (80 random bits:
    // not guessable, so it needs no bound), the owner switches another account's two-factor off, the owner's own way
    // back is a backup recovery code on the login page or AUTH_RESET_OWNER, and the pause ends by itself. Addresses the
    // account signed in from before (the slow-down's known-good set: only a right password and code add one) are
    // counted on their own, so somebody guessing from elsewhere cannot pause the account's holder at home; that doubles
    // the bound above at worst, for an attacker who shares such an address. Kept in memory: a restart starts the count
    // again, which nobody but the server's operator can cause.
    public const int WrongCodeLimit = 10;
    public static readonly TimeSpan WrongCodeWindow = TimeSpan.FromMinutes(15), WrongCodePause = TimeSpan.FromMinutes(15), WrongCodePauseLimit = TimeSpan.FromHours(24);
    private sealed class CodeGuard { public readonly List<long> Wrong = []; public long PausedUntil; public int Pauses; }
    private readonly Dictionary<string, CodeGuard> _codeGuards = new(StringComparer.Ordinal);

    private static string GuardKey(string accountId, bool knownAddress) => accountId + (knownAddress ? "|known" : "|other");

    /// <summary>Until when (Unix seconds) the app's codes are not accepted for this account from this kind of address; 0 when they are.</summary>
    public long SecondFactorPausedUntil(string accountId, bool knownAddress = false)
    {
        lock (_gate) return _codeGuards.TryGetValue(GuardKey(accountId, knownAddress), out var guard) && guard.PausedUntil > _clock() ? guard.PausedUntil : 0;
    }

    private static AccountException PausedCodes(long until) => new("Too many wrong codes for this account. Codes from the authenticator app are not accepted until "
        + DateTimeOffset.FromUnixTimeSeconds(until).ToString("yyyy-MM-dd HH:mm", CultureInfo.InvariantCulture) + " UTC. A recovery code of the account still works; "
        + "the owner can switch another account's two-factor sign-in off under Settings > Security.") { Paused = true };

    // Under _gate. Throws while the pause runs; the code is not looked at then.
    private CodeGuard? GuardBefore(string key)
    {
        if (!_codeGuards.TryGetValue(key, out var guard)) return null;
        var now = _clock();
        if (guard.PausedUntil > now) throw PausedCodes(guard.PausedUntil);
        if (guard.PausedUntil > 0 && now - guard.PausedUntil >= (long)WrongCodePauseLimit.TotalSeconds) { _codeGuards.Remove(key); return null; }
        return guard;
    }

    // Under _gate, after a wrong 6-digit code.
    private void GuardWrong(string key, CodeGuard? guard, JsonObject user)
    {
        var now = _clock();
        if (guard is null) _codeGuards[key] = guard = new CodeGuard();
        guard.Wrong.RemoveAll(at => now - at >= (long)WrongCodeWindow.TotalSeconds || at > now);
        guard.Wrong.Add(now);
        if (guard.Wrong.Count < WrongCodeLimit) return;
        var pause = Math.Min(WrongCodePause.TotalSeconds * Math.Pow(2, Math.Min(guard.Pauses, 16)), WrongCodePauseLimit.TotalSeconds);
        guard.PausedUntil = now + (long)pause; guard.Pauses++; guard.Wrong.Clear();
        var message = "Wrong two-factor codes for " + Text(user, "name") + ": " + WrongCodeLimit.ToString(CultureInfo.InvariantCulture)
            + " within 15 minutes, each sent with the account's right password. Somebody else may know that password: change it. Codes from the authenticator app are not accepted for this account for "
            + ((long)pause / 60).ToString(CultureInfo.InvariantCulture) + " minutes; a recovery code of the account still signs in.";
        if (Alert is { } alert) ThreadPool.QueueUserWorkItem(_ => { try { alert(message); } catch (Exception error) when (error is not OutOfMemoryException) { _ = error; } });
    }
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
    public SecondFactor VerifySecondFactor(string accountId, string? code, bool allowRecoveryCode = true, bool knownAddress = false)
    {
        lock (_gate)
        {
            var user = Users().FirstOrDefault(row => Text(row, "id") == accountId);
            return user is null ? SecondFactor.None : Verify(user, code, allowRecoveryCode, knownAddress);
        }
    }

    /// <summary>
    /// 0.6.1 (audit a8): the second sign-in step of a login whose password was right under <paramref name="epoch"/>.
    /// Null when that is no longer the account's sign-in (password changed, two-factor switched off or reset, recovery
    /// codes replaced, role changed, account removed or disabled): the password step decides again. Compared and
    /// checked under one lock, and a code is spent (last step, recovery code) in the same lock that accepts it.
    /// </summary>
    public SecondFactor? SecondStep(string accountId, long epoch, string? code, bool knownAddress = false)
    {
        lock (_gate)
        {
            var user = Users().FirstOrDefault(row => Text(row, "id") == accountId);
            if (user is null || Epoch(user) != epoch || user["disabled"]?.GetValue<bool>() == true || Text(user, "password_hash").Length == 0 || Active(user) is null) return null;
            return Verify(user, code, allowRecoveryCode: true, knownAddress);
        }
    }

    public void DisableTwoFactor(string accountId, string password, string code, bool knownAddress = false)
    {
        lock (_gate)
        {
            var user = Local(accountId);
            if (Active(user) is null && Pending(user) is null) throw new AccountException("Two-factor sign-in is not on for this account.");
            Check(user, password, code, allowRecoveryCode: true, knownAddress);
            Clear(user);
            // 0.6.1 (audit a8): a change of the sign-in ends the account's sessions and open login steps (the caller's session is renewed by the route).
            user["session_epoch"] = Epoch(user) + 1;
            Save();
        }
    }

    /// <summary>New recovery codes; the old ones stop working. Needs the password and a code from the app (not a recovery code).</summary>
    public IReadOnlyList<string> RegenerateRecoveryCodes(string accountId, string password, string code, bool knownAddress = false)
    {
        lock (_gate)
        {
            var user = Local(accountId);
            var active = Active(user) ?? throw new AccountException("Two-factor sign-in is not on for this account.");
            Check(user, password, code, allowRecoveryCode: false, knownAddress);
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
    public Account RecoverOwner(string password, out string adminToken) => RecoverOwner(password, null, out adminToken)!;

    /// <summary>
    /// 0.6.1 (audit s40): the backup recovery code is checked (<paramref name="codeIsValid"/>) under the lock an owner
    /// handover replaces the codes under, so a code that was valid before a handover cannot reset the new owner a moment
    /// after it. Null when the code is not (or no longer) one of the instance's codes; nothing changed then.
    /// </summary>
    public Account? RecoverOwner(string password, Func<bool>? codeIsValid, out string adminToken)
    {
        if (PasswordHashing.Problem(password) is { } problem) throw new AccountException(problem);
        adminToken = "";
        lock (_ownerGate)
        {
            if (codeIsValid is not null && !codeIsValid()) return null;
            Account recovered;
            lock (_gate)
            {
                var owner = Users().FirstOrDefault(user => Roles.Parse(Text(user, "role")) == Role.Owner) ?? throw new AccountException("There is no owner account.");
                owner["password_hash"] = PasswordHashing.Hash(password);
                owner["source"] = "local";
                owner["session_epoch"] = Epoch(owner) + 1;
                Clear(owner);
                _data["setup_code"] = "";
                // 0.6.1 (audit p5b): whoever took the account over loses every session, also one signed with a key they read,
                // and the automatic admin token they could have read.
                NewSessionKey();
                var token = RotateAdminToken();
                // 0.6.1 (audit s42): a write that fails puts all of the above back (Save) and leaves a pending handover and
                // the caller's token variable alone; the owner-changed hook below runs only when the change is live.
                Save();
                _transfer = null;
                adminToken = token;
                recovered = ToAccount(owner);
            }
            OwnerChanged?.Invoke("the owner sign-in was recovered with a backup recovery code");
            return recovered;
        }
    }

    /// <summary>The handover waiting for its confirmation, or null (none, or its 15 minutes are over).</summary>
    public OwnerTransfer? PendingOwnerTransfer()
    {
        lock (_gate)
        {
            if (_transfer is not null && _transfer.Expires <= _clock()) _transfer = null;
            // 0.6.1 (audit s40): an owner who changes the password or signs out everywhere because the session was misused
            // must not leave a handover open that the misuser started; the same for the chosen admin. Every change of
            // either account's sign-in raises its epoch.
            if (_transfer is { } open && (Users().FirstOrDefault(row => Text(row, "id") == open.FromId) is not { } from || Epoch(from) != open.FromEpoch
                || Users().FirstOrDefault(row => Text(row, "id") == open.ToId) is not { } to || Epoch(to) != open.ToEpoch)) _transfer = null;
            return _transfer;
        }
    }

    /// <summary>
    /// AUTH-9, step 1: the owner (password, and a code when two-factor is on) names the admin who becomes owner.
    /// Nothing changes yet. Kept in memory only: a restart drops it, which is the safe side.
    /// </summary>
    public OwnerTransfer StartOwnerTransfer(string ownerId, string targetId, string password, string code, bool knownAddress = false)
    {
        lock (_gate)
        {
            var owner = Local(ownerId);
            if (Roles.Parse(Text(owner, "role")) != Role.Owner) throw new AccountException("Only the owner hands ownership over.");
            var target = Users().FirstOrDefault(row => Text(row, "id") == targetId);
            if (target is null || Roles.Parse(Text(target, "role")) != Role.Admin || Text(target, "password_hash").Length == 0 || target["disabled"]?.GetValue<bool>() == true)
                throw new AccountException("Choose an admin account with a password. A guest is made admin first: remove the account and add it again as admin.");
            Check(owner, password, code, allowRecoveryCode: true, knownAddress);
            return _transfer = new(ownerId, Text(owner, "name"), targetId, Text(target, "name"), _clock() + (long)OwnerTransferLifetime.TotalSeconds, Epoch(owner), Epoch(target));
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
    public OwnerTransfer CompleteOwnerTransfer(string confirmerId, string password, string code, out string adminToken) =>
        CompleteOwnerTransfer(confirmerId, password, code, out adminToken, null);

    /// <param name="afterSwap">0.6.1 (audit s40): what belongs to the handover and must not be overtaken by a request of
    /// the old owner that was waiting: the new backup recovery codes. Runs after the roles were written, under the owner
    /// lock that <see cref="AsOwner"/> and owner recovery take, so nothing owner-only runs between the swap and it.</param>
    /// <param name="rotation">0.6.1 (audit s41): prepares the new backup recovery codes (the slow part, nothing written),
    /// asked under the owner lock and only for the admin the handover names. Its Commit runs inside the swap, after the
    /// password and code were accepted and before the roles are written: when the codes cannot be saved the handover is
    /// refused and nothing changed, so a handover never stands with the previous owner's codes still valid. Its After
    /// runs when the roles are written.</param>
    public OwnerTransfer CompleteOwnerTransfer(string confirmerId, string password, string code, out string adminToken, Action? afterSwap, bool knownAddress = false,
        Func<RecoveryCodeRotation?>? rotation = null)
    {
        lock (_ownerGate)
        {
            RecoveryCodeRotation? prepared = null;
            if (rotation is not null && PendingOwnerTransfer() is { } open && open.ToId == confirmerId)
            {
                try { prepared = rotation(); }
                catch (Exception error) when (error is not OutOfMemoryException) { throw new AccountException(CodesNotReplaced(error)); }
            }
            var done = SwapOwner(confirmerId, password, code, out adminToken, knownAddress, prepared);
            try
            {
                // 0.6.1 (audit s42): the roles are written; the codes file drops what it kept for taking the new codes back.
                // When this fails the next start does it (the accounts file names this handover as made).
                try { prepared?.Settle?.Invoke(); } catch (Exception error) when (error is not OutOfMemoryException) { _ = error; }
                // The codes are saved; wrapping the kept backups again is retried by the backup store when this fails.
                try { prepared?.After(); } catch (Exception error) when (error is not OutOfMemoryException) { _ = error; }
                afterSwap?.Invoke();
            }
            finally { OwnerChanged?.Invoke("ownership was handed over to " + done.ToName); }
            return done;
        }
    }

    private static string CodesNotReplaced(Exception error) => "The backup recovery codes could not be replaced (" + error.GetType().Name + "), so the handover was not made: "
        + "the previous owner's codes would have stayed valid. Nothing changed. Check that the config folder is writable and confirm again"
        + (error.Message.Contains("recovery-codes.json", StringComparison.Ordinal) ? " (" + error.Message + ")" : "") + ".";

    /// <summary>0.6.1 (audit s42): the handover whose role swap was written last (<see cref="RecoveryCodeRotation.Id"/>), or "".
    /// The start compares it with what the codes file kept: equal, the handover was made and the new codes stay; not
    /// equal, the process ended (or the write failed) between the two files and the previous codes come back.</summary>
    public string LastHandover { get { lock (_gate) return Text(_data, "handover"); } }

    // 0.6.1 (audit s42): the handover as one step over two files. Order: (1) the codes file gets the new codes and
    // keeps the previous state inside itself under the handover's id; (2) the accounts file gets the roles, the new
    // admin token, the new session key and that id, in one atomic write; (3) the codes file drops what it kept.
    // A failure of (2) undoes (1) at once and changes nothing in memory (Save); the answer is 409. A process that ends
    // between (1) and (2), or an undo that failed too, is undone at the next start; one that ends between (2) and
    // (3) is finished there (RecoveryCodes.SettleHandover with LastHandover). So new roles never stand with the old
    // codes, and old roles never stay with codes the owner was not shown.
    private OwnerTransfer SwapOwner(string confirmerId, string password, string code, out string adminToken, bool knownAddress, RecoveryCodeRotation? rotation = null)
    {
        var commitCodes = rotation?.Commit;
        lock (_gate)
        {
            var pending = PendingOwnerTransfer() ?? throw new AccountException("There is no handover to confirm: none was started, its 15 minutes are over, or the password or sign-in of one of the two accounts changed since. The owner starts it again.");
            if (pending.ToId != confirmerId) throw new AccountException("Only " + pending.ToName + " can confirm this handover.");
            var owner = Users().FirstOrDefault(row => Text(row, "id") == pending.FromId);
            var target = Users().FirstOrDefault(row => Text(row, "id") == pending.ToId);
            if (owner is null || target is null || Roles.Parse(Text(owner, "role")) != Role.Owner || Roles.Parse(Text(target, "role")) != Role.Admin
                || Text(target, "password_hash").Length == 0 || target["disabled"]?.GetValue<bool>() == true)
            {
                _transfer = null;
                throw new AccountException("The accounts changed since the handover was started. The owner starts it again.");
            }
            Check(target, password, code, allowRecoveryCode: true, knownAddress);
            // 0.6.1 (audit s41): the new backup recovery codes are saved first. A failure refuses the handover with nothing changed.
            try { commitCodes?.Invoke(); }
            catch (Exception error) when (error is not OutOfMemoryException)
            {
                // 0.6.1 (audit s42): a write that reached the file before it failed is taken back (Undo does nothing otherwise).
                try { rotation?.Undo?.Invoke(); } catch (Exception second) when (second is not OutOfMemoryException) { _ = second; }
                throw new AccountException(CodesNotReplaced(error));
            }
            owner["role"] = Roles.Name(Role.Admin); target["role"] = Roles.Name(Role.Owner);
            owner["session_epoch"] = Epoch(owner) + 1; target["session_epoch"] = Epoch(target) + 1;
            var token = RotateAdminToken();
            // 0.6.1 (audit p5b): the old owner could read the instance's secrets; no session signed before the handover stays.
            NewSessionKey();
            if (rotation?.Id is { Length: > 0 } handover) _data["handover"] = handover;
            try { Save(); }
            catch (AccountException error) when (error.NotSaved)
            {
                // Memory is as it was (Save); the handover stays open for another try within its 15 minutes. The new codes
                // are taken back; when that fails too the next start does it, and until then the owner (unchanged) sees
                // the new codes under Backup & restore.
                var undone = commitCodes is null;
                try { if (rotation?.Undo is { } undo) { undo(); undone = true; } }
                catch (Exception second) when (second is not OutOfMemoryException) { _ = second; }
                throw new AccountException("The handover was not made: " + error.Message + (undone ? " The owner, the admin token, every sign-in and the backup recovery codes are as they were."
                    : " The owner, the admin token and every sign-in are as they were. The backup recovery codes could not be put back just now: the previous ones return at the next start; "
                        + "until then the owner sees the current ones under Backup & restore."), error) { NotSaved = true };
            }
            _transfer = null;
            adminToken = token;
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
    private void Check(JsonObject user, string password, string code, bool allowRecoveryCode, bool knownAddress = false)
    {
        var passwordRight = PasswordHashing.Verify(password ?? "", Text(user, "password_hash"));
        if (Active(user) is null)
        {
            if (!passwordRight) throw new AccountException("The password is wrong.") { Credentials = true };
            return;
        }
        // The code is spent only together with the right password.
        if (!passwordRight || Verify(user, code, allowRecoveryCode, knownAddress) == SecondFactor.None)
            throw new AccountException(allowRecoveryCode ? "The password or the code is wrong. Enter your password and the 6 digits your authenticator app shows now, or a recovery code."
                : "The password or the code is wrong. Enter your password and the 6 digits your authenticator app shows now (a recovery code does not count here).") { Credentials = true };
    }

    // Only ever reached after the account's password was accepted (Check, the login step, the fresh check of a route).
    private SecondFactor Verify(JsonObject user, string? code, bool allowRecoveryCode, bool knownAddress = false)
    {
        if (Active(user) is not { } active) return SecondFactor.None;
        var id = Text(user, "id");
        if (Totp.Digits6(code) is not null)
        {
            var key = GuardKey(id, knownAddress);
            var guard = GuardBefore(key);
            var last = active["last_step"] is JsonValue value && value.TryGetValue<long>(out var step) ? step : long.MinValue;
            if (Totp.Match(Secret(id, active), code, _clock(), last) is not { } matched) { GuardWrong(key, guard, user); return SecondFactor.None; }
            _codeGuards.Remove(key);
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

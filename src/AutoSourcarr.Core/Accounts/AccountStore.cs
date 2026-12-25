using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using AutoSourcarr.Core.Persistence;

namespace AutoSourcarr.Core.Accounts;

/// <param name="TwoFactor">0.6.1 (AUTH-7): sign-in with the password also asks for a code from an authenticator app.</param>
/// <param name="SessionEpoch">0.6.1 (audit a8): raised by every change of the account's sign-in (password, two-factor, recovery codes, role);
/// sessions and open two-factor login steps made under an older value stop working.</param>
public sealed record Account(string Id, string Name, Role Role, string Source, long Created, bool HasPassword, bool Disabled, bool TwoFactor = false, long SessionEpoch = 0);

/// <param name="Kind">admin (the permanent admin key), reader (one per device), script.</param>
/// <param name="Role">The rights the key carries: admin or guest for scripts, reader for devices, admin for the admin key.</param>
public sealed record ApiKey(string Id, string Name, string Kind, Role Role, string Prefix, long Created, long? LastUsed, bool Revoked);

public sealed class AccountException(string message, Exception? inner = null) : Exception(message, inner)
{
    /// <summary>0.6.1 (audit s42): accounts.json could not be written; the accounts in memory are as they were before the change.</summary>
    public bool NotSaved { get; init; }
    /// <summary>0.6.1: a wrong password or code (counted by the sign-in slow-down), not another refusal.</summary>
    public bool Credentials { get; init; }
    /// <summary>0.6.1 (audit s40): the account's authenticator codes are paused after too many wrong ones; the code was not looked at.</summary>
    public bool Paused { get; init; }
}

/// <summary>
/// Accounts, API keys and the automatic admin token (AUTH-2, AUTH-4), kept in <c>config/accounts/accounts.json</c>
/// (owner-only file, 0600). Passwords are stored as salted hashes, keys as SHA-256 fingerprints; a key's secret is
/// shown once when it is created. The automatic admin token is generated on first use and can be regenerated.
/// One process owns the file; reads use the in-memory copy, every change is written at once.
/// </summary>
public sealed partial class AccountStore
{
    private const string FileName = "accounts.json";
    private readonly PrivateDocumentStore _documents;
    private readonly Func<long> _clock;
    private readonly object _gate = new();
    private JsonObject _data;
    private long _lastUseFlush;
    // 0.6.1: the folder of config.json and config.key; two-factor secrets are encrypted with that key.
    private readonly string _root;

    public AccountStore(string configurationRoot, Func<long>? clock = null)
    {
        _root = configurationRoot;
        _documents = new PrivateDocumentStore(Path.Combine(configurationRoot, "accounts"));
        _clock = clock ?? (() => DateTimeOffset.UtcNow.ToUnixTimeSeconds());
        _data = Load();
        _written = Serialized();
        lock (_gate)
            if (Text(_data, "admin_token").Length == 0 || Text(_data, "session_key").Length == 0)
            {
                if (Text(_data, "admin_token").Length == 0) _data["admin_token"] = PasswordHashing.NewSecret("asa_");
                if (Text(_data, "session_key").Length == 0) _data["session_key"] = Convert.ToHexStringLower(RandomNumberGenerator.GetBytes(32));
                Save();
            }
    }

    public static readonly TimeSpan SessionLifetime = TimeSpan.FromDays(30);

    /// <summary>
    /// Sign-in session for the forms login: <c>v1.id.epoch.expires.mac</c>, HMAC-SHA256 with this instance's key, so
    /// sessions survive restarts. Changing the password, removing the account or signing out everywhere bumps the
    /// account's epoch and ends its sessions.
    /// </summary>
    public string IssueSession(string accountId) => IssueSession(accountId, null) ?? throw new AccountException("Unknown account.");

    /// <summary>0.6.1 (audit a8): the session of a sign-in that was checked under <paramref name="epoch"/>; null when the
    /// account's sign-in changed since (the check no longer counts).</summary>
    public string? IssueSession(string accountId, long? epoch)
    {
        lock (_gate)
        {
            var user = Users().FirstOrDefault(row => Text(row, "id") == accountId) ?? throw new AccountException("Unknown account.");
            if (epoch is { } expected && Epoch(user) != expected) return null;
            var expires = _clock() + (long)SessionLifetime.TotalSeconds;
            var body = "v1." + accountId + "." + Epoch(user).ToString(CultureInfo.InvariantCulture) + "." + expires.ToString(CultureInfo.InvariantCulture);
            return body + "." + Mac(body);
        }
    }

    /// <summary>The account of a valid session, and whether the session should be renewed (past half its life).</summary>
    public (Account Account, bool Renew)? ValidateSession(string? token)
    {
        if (string.IsNullOrEmpty(token) || token.Length > 256) return null;
        var parts = token.Split('.');
        if (parts.Length != 5 || parts[0] != "v1" || !long.TryParse(parts[2], NumberStyles.None, CultureInfo.InvariantCulture, out var epoch)
            || !long.TryParse(parts[3], NumberStyles.None, CultureInfo.InvariantCulture, out var expires)) return null;
        var body = string.Join('.', parts[..4]);
        lock (_gate)
        {
            if (!CryptographicOperations.FixedTimeEquals(Encoding.ASCII.GetBytes(Mac(body)), Encoding.ASCII.GetBytes(parts[4]))) return null;
            var now = _clock();
            if (expires <= now) return null;
            var user = Users().FirstOrDefault(row => Text(row, "id") == parts[1]);
            if (user is null || Epoch(user) != epoch || user["disabled"]?.GetValue<bool>() == true || Text(user, "password_hash").Length == 0) return null;
            return (ToAccount(user), expires - now < (long)SessionLifetime.TotalSeconds / 2);
        }
    }

    /// <summary>Ends every session of the account.</summary>
    public void EndSessions(string accountId)
    {
        lock (_gate)
        {
            var user = Users().FirstOrDefault(row => Text(row, "id") == accountId);
            if (user is null) return;
            user["session_epoch"] = Epoch(user) + 1;
            Save();
        }
    }

    private static long Epoch(JsonObject user) => user["session_epoch"] is JsonValue value && value.TryGetValue<long>(out var epoch) ? epoch : 0;

    private string Mac(string body) =>
        Convert.ToHexStringLower(HMACSHA256.HashData(Convert.FromHexString(Text(_data, "session_key")), Encoding.ASCII.GetBytes(body)));

    public bool OwnerExists { get { lock (_gate) return Users().Any(user => Roles.Parse(Text(user, "role")) == Role.Owner); } }
    /// <summary>True until the owner has a password (forms/basic) or is bound to an external account.</summary>
    public bool SetupRequired
    {
        get
        {
            lock (_gate)
                return !Users().Any(user => Roles.Parse(Text(user, "role")) == Role.Owner
                    && (Text(user, "password_hash").Length > 0 || Text(user, "source") == "external"));
        }
    }

    public string AutomaticAdminToken { get { lock (_gate) return Text(_data, "admin_token"); } }

    /// <summary>Increases with every change (callers drop cached sign-ins when it moves).</summary>
    public long Version { get { lock (_gate) return _version; } }
    private long _version;

    /// <summary>After a server-side owner reset, setup needs this one-time code from the server log.</summary>
    public bool SetupCodeRequired { get { lock (_gate) return Text(_data, "setup_code").Length > 0; } }

    /// <summary>AUTH_RESET_OWNER was applied for the current run of the variable (applied once, not on every start).</summary>
    public bool ResetApplied { get { lock (_gate) return _data["reset_applied"]?.GetValue<bool>() == true; } }

    public void ClearResetMarker()
    {
        lock (_gate)
        {
            if (!ResetApplied) return;
            _data["reset_applied"] = false;
            Save();
        }
    }

    public string RegenerateAdminToken()
    {
        lock (_gate)
        {
            var token = RotateAdminToken();
            Save();
            return token;
        }
    }

    /// <summary>
    /// 0.6.1 (audit p5b): a new key for signing sessions, so every session of every account ends, whoever holds it and
    /// whatever key signed it. For the moments an earlier holder of the instance's secrets must lose access: new backup
    /// recovery codes (here), owner recovery by code and an owner handover (both in their own write).
    /// </summary>
    public void RotateSessionKey()
    {
        lock (_gate)
        {
            NewSessionKey();
            Save();
        }
    }

    /// <summary>
    /// 0.6.1: for new backup recovery codes. Whoever held the old codes may have read what a backup carried, so the
    /// automatic admin token and the session key are both replaced in one write. The caller's own session is issued
    /// again only when their account is still as it was when their password was checked (<paramref name="epoch"/>).
    /// </summary>
    public (string AdminToken, string? Session) RotateInstanceSecrets(string accountId, long epoch, bool issueSession)
    {
        lock (_gate)
        {
            // 0.6.1 (audit s40): the new key raises every account's epoch, so "still as it was" is decided before it.
            var unchanged = Users().FirstOrDefault(row => Text(row, "id") == accountId) is { } user && Epoch(user) == epoch;
            var token = RotateAdminToken();
            NewSessionKey();
            Save();
            return (token, issueSession && unchanged ? IssueSession(accountId, null) : null);
        }
    }

    // Without Save: the caller writes it together with what else it changes.
    // 0.6.1 (audit s40): a new key is for the moment somebody else may have held or forged sessions. Ending the sessions
    // alone left everything else that hangs on an account's session epoch alive for the other accounts: push devices a
    // forged session added, open two-factor login steps, a pending owner handover. Every account's epoch is raised in the
    // same write, so all of it ends together with the sessions.
    private void NewSessionKey()
    {
        _data["session_key"] = Convert.ToHexStringLower(RandomNumberGenerator.GetBytes(32));
        foreach (var user in Users()) user["session_epoch"] = Epoch(user) + 1;
    }

    // ---- 0.6.1 (audit s40): owner-only actions that wait ---------------------------------------------------------

    // Taken (before _gate, never after it) by everything that changes who the owner is and by every owner-only action
    // that was authorized before a wait. It is its own lock because such an action can be slow (new backup recovery
    // codes derive eight keys); the account lock, which every request needs, is only held for the check itself.
    private readonly object _ownerGate = new();

    /// <summary>Called (under the owner lock, after the write) when the owner changed or the owner's sign-in was reset
    /// from outside: an owner handover, owner recovery by backup code, AUTH_RESET_OWNER. The text says which.</summary>
    public Action<string>? OwnerChanged { get; set; }

    /// <summary>Told (not under a lock) when something happened the admins should hear about at once; never a secret.</summary>
    public Action<string>? Alert { get; set; }

    /// <summary>The account is the owner, enabled, and its sign-in is the one of <paramref name="epoch"/>.</summary>
    public bool StillOwner(string accountId, long epoch)
    {
        lock (_gate)
            return Users().FirstOrDefault(row => Text(row, "id") == accountId) is { } user && Roles.Parse(Text(user, "role")) == Role.Owner
                && Epoch(user) == epoch && user["disabled"]?.GetValue<bool>() != true;
    }

    /// <summary>
    /// Runs an owner-only action that was authorized earlier in the request (before the body was read, before the
    /// sign-in slow-down made it wait up to 30 s). The owner role and the session epoch are checked again here, and an
    /// owner handover, owner recovery and the owner reset wait for the same lock: the action runs either completely
    /// before one of them or not at all. False: the account is no longer the owner, or its sign-in changed; nothing ran.
    /// </summary>
    public bool AsOwner(string accountId, long epoch, Action action)
    {
        lock (_ownerGate)
        {
            if (!StillOwner(accountId, epoch)) return false;
            action();
            return true;
        }
    }

    /// <summary>
    /// 0.6.1 (audit s41): <see cref="AsOwner"/> for a short write (saving owner-only settings). The account lock is held
    /// too, so nothing that changes an account (a password change, a sign-out, a role change, a changed external owner)
    /// runs between the check and the end of the action either. Only for an action that takes no time and never calls
    /// back into a route. False: no longer the owner, or the sign-in changed; nothing ran.
    /// </summary>
    public bool AsOwnerNow(string accountId, long epoch, Action action)
    {
        lock (_ownerGate)
            lock (_gate)
            {
                if (!StillOwner(accountId, epoch)) return false;
                action();
                return true;
            }
    }

    /// <summary>
    /// 0.6.1 (audit s41): the same for what needs the owner or an admin account (the backup schedule, the notification
    /// switches and channels, creating and revoking keys): the account is enabled, still owner or admin, and its sign-in
    /// is the one of <paramref name="epoch"/>, checked under the account lock the action runs under.
    /// </summary>
    public bool AsAdminNow(string accountId, long epoch, Action action)
    {
        lock (_gate)
        {
            if (Users().FirstOrDefault(row => Text(row, "id") == accountId) is not { } user || !Roles.IsAdmin(Roles.Parse(Text(user, "role")))
                || Epoch(user) != epoch || user["disabled"]?.GetValue<bool>() == true) return false;
            action();
            return true;
        }
    }

    // ---- 0.6.1 (audit s42): every kind of credential is asked again with the write --------------------------------

    // Made new at every start and never written: a proof says nothing outside this process.
    private readonly byte[] _proofKey = RandomNumberGenerator.GetBytes(32);

    /// <summary>Which admin token a request was authenticated with, for <see cref="Caller.Proof"/>: HMAC-SHA256 under a key
    /// only this process has. Not the token and of no use without the key; still never logged or answered.</summary>
    public string TokenProof(string token) => Convert.ToHexStringLower(HMACSHA256.HashData(_proofKey, Encoding.UTF8.GetBytes(token)));

    /// <summary>
    /// 0.6.1 (audit s42): "is this caller's credential still valid, then run the write", for every kind of caller and
    /// under the account lock, so a change of the credential happens completely before the write or after it. Before,
    /// only a signed-in account was asked again (<see cref="AsAdminNow"/>, <see cref="AsOwnerNow"/>); the admin token
    /// and a key just wrote, also when the token had been regenerated or the key revoked while the request waited.
    /// <list type="bullet">
    /// <item>Session or Basic: the account exists, is enabled, has the role, and its sign-in is <paramref name="epoch"/>.</item>
    /// <item>The admin token: <see cref="Caller.Proof"/> is the proof of a token in force now: the automatic one, or the
    /// configured ADMIN_TOKEN as <paramref name="configuredAdminToken"/> reads it at this moment.</item>
    /// <item>A key: the row of <see cref="Caller.KeyId"/> exists, is not revoked and has the kind and role it was authenticated with.</item>
    /// <item>A user of the sign-in portal: their rights came from headers of this one request and the portal cannot be
    /// asked again. What can be asked is asked: <paramref name="portalStands"/> (the request would be authenticated the
    /// same way under the settings in force now, and its profile was not seen without admin reach since it arrived);
    /// for the owner also that the account is still the owner, bound to that external name, under <paramref name="epoch"/>.</item>
    /// </list>
    /// <paramref name="ownerOnly"/>: only the owner account passes (never a token or a key), and the owner lock is held too.
    /// False: the credential no longer stands; nothing ran. Only for a short write that never calls back into a route.
    /// </summary>
    public bool WhileValid(Caller caller, long? epoch, bool ownerOnly, Func<string>? configuredAdminToken, Func<bool>? portalStands, Action write)
    {
        bool Run()
        {
            lock (_gate)
            {
                if (!ValidNow(caller, epoch, ownerOnly, configuredAdminToken, portalStands)) return false;
                write();
                return true;
            }
        }
        if (!ownerOnly) return Run();
        lock (_ownerGate) return Run();
    }

    // Under _gate.
    private bool ValidNow(Caller caller, long? epoch, bool ownerOnly, Func<string>? configuredAdminToken, Func<bool>? portalStands)
    {
        bool Account(bool external) => caller.KeyId is { } id && epoch is { } at && Users().FirstOrDefault(row => Text(row, "id") == id) is { } user
            && user["disabled"]?.GetValue<bool>() != true && Epoch(user) == at
            && (ownerOnly || external ? Roles.Parse(Text(user, "role")) == Role.Owner : Roles.IsAdmin(Roles.Parse(Text(user, "role"))))
            && (!external || Text(user, "source") == "external" && string.Equals(Text(user, "name"), caller.Name, StringComparison.OrdinalIgnoreCase));
        static bool Same(string proof, string other) => CryptographicOperations.FixedTimeEquals(Encoding.ASCII.GetBytes(proof), Encoding.ASCII.GetBytes(other));
        switch (caller.Via)
        {
            case "session" or "basic":
                return Account(external: false);
            case "external":
                // The owner is the one external caller with an account; an admin the portal's groups name has none.
                if (portalStands is null || !portalStands()) return false;
                return caller.KeyId is null ? !ownerOnly && caller.Role == Role.Admin : caller.Role == Role.Owner && Account(external: true);
            case "admin-token":
                if (ownerOnly || caller.Role != Role.Admin || caller.Proof is not { Length: > 0 } proof) return false;
                var configured = configuredAdminToken?.Invoke().Trim() ?? "";
                return Same(proof, TokenProof(Text(_data, "admin_token"))) | (configured.Length > 0 && Same(proof, TokenProof(configured)));
            case "key":
                if (ownerOnly || caller.KeyId is not { } key || KeyRows().FirstOrDefault(row => Text(row, "id") == key) is not { } found
                    || found["revoked"]?.GetValue<bool>() == true) return false;
                // The same table the access check reads a key with.
                return (Text(found, "kind"), Roles.Parse(Text(found, "role"))) switch
                {
                    ("admin", _) => caller.Role == Role.Admin,
                    ("script", var role) => caller.Role == Role.Script && caller.ScriptAdmin == (role == Role.Admin),
                    _ => caller.Role == Role.Reader,
                };
            // 0.6.2: a guest device token is never an admin or the owner, whatever else the caller record says.
            case GuestVia:
                return false;
            default:
                return false;
        }
    }

    /// <summary>
    /// Runs an account's own action that was authorized earlier in the request, under the account lock, only while the
    /// account's sign-in is still the one of <paramref name="epoch"/> (the session the request came with would no
    /// longer be accepted otherwise). The action's own checks (password, code, role) follow under the same lock.
    /// </summary>
    public T Unchanged<T>(string accountId, long epoch, Func<T> action)
    {
        lock (_gate)
        {
            if (Users().FirstOrDefault(row => Text(row, "id") == accountId) is not { } user || Epoch(user) != epoch || user["disabled"]?.GetValue<bool>() == true)
                throw new AccountException("Your sign-in changed while this request was waiting (password, two-factor sign-in, role or a sign-out). Nothing was done; sign in again.");
            return action();
        }
    }

    /// <summary>The session epoch of an account now, or null when it is gone (read right after the request was authenticated).</summary>
    public long? EpochOf(string? accountId)
    {
        lock (_gate) return Users().FirstOrDefault(row => Text(row, "id") == accountId) is { } user ? Epoch(user) : null;
    }

    // Without Save: the caller writes it together with what else it changes.
    private string RotateAdminToken()
    {
        var token = PasswordHashing.NewSecret("asa_");
        _data["admin_token"] = token;
        return token;
    }

    public IReadOnlyList<Account> Accounts() { lock (_gate) return Users().Select(ToAccount).ToArray(); }

    /// <summary>First boot: the owner (AUTH-2). Refused once an owner with a password or external binding exists.</summary>
    public Account CreateOwner(string name, string password, string? setupCode = null)
    {
        name = CleanName(name);
        if (PasswordHashing.Problem(password) is { } problem) throw new AccountException(problem);
        lock (_gate)
        {
            if (!SetupRequired) throw new AccountException("The owner account already exists.");
            var code = Text(_data, "setup_code");
            if (code.Length > 0 && !CryptographicOperations.FixedTimeEquals(Encoding.UTF8.GetBytes(setupCode?.Trim() ?? ""), Encoding.UTF8.GetBytes(code)))
                throw new AccountException("Enter the setup code from the server log (written when the owner sign-in was reset).");
            var owner = Users().FirstOrDefault(user => Roles.Parse(Text(user, "role")) == Role.Owner);
            if (Users().Any(user => !ReferenceEquals(user, owner) && string.Equals(Text(user, "name"), name, StringComparison.OrdinalIgnoreCase)))
                throw new AccountException("Another account already uses this name.");
            _data["setup_code"] = "";
            if (owner is null)
            {
                owner = NewUser(name, Role.Owner, "local");
                ((JsonArray)_data["users"]!).Add(owner);
            }
            owner["name"] = name;
            owner["source"] = "local";
            owner["password_hash"] = PasswordHashing.Hash(password);
            owner["session_epoch"] = Epoch(owner) + 1;
            Save();
            return ToAccount(owner);
        }
    }

    /// <summary>First boot with external sign-in: the named provider account becomes owner (never a group mapping).</summary>
    public Account BindExternalOwner(string name)
    {
        name = CleanName(name);
        lock (_gate)
        {
            if (!SetupRequired) throw new AccountException("The owner account already exists.");
            var owner = Users().FirstOrDefault(user => Roles.Parse(Text(user, "role")) == Role.Owner);
            if (owner is null) { owner = NewUser(name, Role.Owner, "external"); ((JsonArray)_data["users"]!).Add(owner); }
            owner["name"] = name; owner["source"] = "external"; owner["password_hash"] = "";
            Save();
            return ToAccount(owner);
        }
    }

    /// <summary>
    /// 0.6.0: the owner account exists already (made with forms sign-in, or bound to another external name) and the
    /// server's own configuration names the external owner. The same account, with its id and data, takes that name.
    /// A password from forms sign-in is kept, so going back to forms sign-in does not need a reset.
    /// </summary>
    /// <returns>The owner as it was before, or null when it is bound to this name already.</returns>
    public Account? RebindExternalOwner(string name)
    {
        name = CleanName(name);
        lock (_gate)
        {
            var owner = Users().FirstOrDefault(user => Roles.Parse(Text(user, "role")) == Role.Owner)
                ?? throw new AccountException("There is no owner account.");
            var before = ToAccount(owner);
            if (before.Source == "external" && string.Equals(before.Name, name, StringComparison.OrdinalIgnoreCase)) return null;
            if (Users().Any(user => !ReferenceEquals(user, owner) && string.Equals(Text(user, "name"), name, StringComparison.OrdinalIgnoreCase)))
                throw new AccountException("Another account already has the name " + name + ".");
            // Sessions made under the old sign-in end here. A password stays only when the account came from forms sign-in
            // (the same person, who may go back to it); one set under another external name belonged to that name and
            // must not open the login page (AUTH_FALLBACK_METHOD) for the new owner's account.
            // 0.6.1: two-factor belongs to the password sign-in of that person and goes with it.
            if (before.Source == "external") { owner["password_hash"] = ""; Clear(owner); }
            owner["session_epoch"] = Epoch(owner) + 1;
            owner["name"] = name; owner["source"] = "external";
            Save();
            return before;
        }
    }

    /// <summary>AUTH-10: the owner keeps their account and all data; only the password goes, so setup asks for a new one.
    /// 0.6.1 (AUTH-7): the owner's two-factor sign-in and its recovery codes go too (a lost phone is one reason for the reset).</summary>
    /// <returns>The one-time setup code (for the server log), or null when there is no owner.</returns>
    public string? ResetOwnerLogin()
    {
        lock (_ownerGate)
        {
            string code;
            lock (_gate)
            {
                var owner = Users().FirstOrDefault(user => Roles.Parse(Text(user, "role")) == Role.Owner);
                if (owner is null) return null;
                owner["password_hash"] = ""; owner["source"] = "local";
                owner["session_epoch"] = Epoch(owner) + 1;
                Clear(owner);
                code = Convert.ToHexStringLower(RandomNumberGenerator.GetBytes(6));
                _data["setup_code"] = code;
                _data["reset_applied"] = true;
                Save();
                // 0.6.1 (audit s42): after the write, like everything that is not in the file: a failed write changes nothing.
                _transfer = null;
            }
            OwnerChanged?.Invoke("the owner sign-in was reset on the server (AUTH_RESET_OWNER)");
            return code;
        }
    }

    public Account CreateUser(string name, string password, Role role)
    {
        name = CleanName(name);
        if (role is not (Role.Admin or Role.Guest)) throw new AccountException("New accounts are admins or guests.");
        if (PasswordHashing.Problem(password) is { } problem) throw new AccountException(problem);
        lock (_gate)
        {
            if (Users().Any(user => string.Equals(Text(user, "name"), name, StringComparison.OrdinalIgnoreCase)))
                throw new AccountException("An account with this name exists.");
            var user = NewUser(name, role, "local");
            user["password_hash"] = PasswordHashing.Hash(password);
            ((JsonArray)_data["users"]!).Add(user);
            Save();
            return ToAccount(user);
        }
    }

    public bool DeleteUser(string id)
    {
        lock (_gate)
        {
            var users = (JsonArray)_data["users"]!;
            var user = users.OfType<JsonObject>().FirstOrDefault(row => Text(row, "id") == id);
            if (user is null) return false;
            if (Roles.Parse(Text(user, "role")) == Role.Owner) throw new AccountException("The owner account cannot be deleted.");
            users.Remove(user);
            Save();
            return true;
        }
    }

    /// <summary>0.6.1 (audit a8): with two-factor sign-in on, the current password alone does not change it: a code from
    /// the app or a recovery code is asked too (an open session plus a known password must not be enough to take the account).</summary>
    public void ChangePassword(string id, string current, string replacement, string? code = null, bool knownAddress = false)
    {
        if (PasswordHashing.Problem(replacement) is { } problem) throw new AccountException(problem);
        lock (_gate)
        {
            var user = Users().FirstOrDefault(row => Text(row, "id") == id) ?? throw new AccountException("Unknown account.");
            if (Active(user) is not null && Text(user, "password_hash").Length > 0) Check(user, current, code ?? "", allowRecoveryCode: true, knownAddress);
            else if (!PasswordHashing.Verify(current ?? "", Text(user, "password_hash"))) throw new AccountException("The current password is wrong.") { Credentials = true };
            user["password_hash"] = PasswordHashing.Hash(replacement);
            user["session_epoch"] = Epoch(user) + 1;
            // 0.6.1 (audit s40): a two-factor set-up that was started under the old password (by whoever knew it) and not
            // confirmed yet does not outlive it.
            user.Remove("two_factor_pending");
            Save();
        }
    }

    /// <summary>
    /// 0.6.0 (AUTH_FALLBACK_METHOD): the owner bound to an external account has no password, or one kept unused from
    /// forms sign-in. Signed in through the sign-in proxy, the owner sets the one the login page asks for. There is no
    /// current password to check: the proxy has already said who this is, and that sign-in reaches everything.
    /// Only the externally bound owner; sessions of the account end.
    /// </summary>
    public void SetExternalOwnerPassword(string id, string replacement)
    {
        if (PasswordHashing.Problem(replacement) is { } problem) throw new AccountException(problem);
        lock (_gate)
        {
            var user = Users().FirstOrDefault(row => Text(row, "id") == id) ?? throw new AccountException("Unknown account.");
            if (Roles.Parse(Text(user, "role")) != Role.Owner || Text(user, "source") != "external")
                throw new AccountException("Only the owner bound to an external account sets a password this way.");
            user["password_hash"] = PasswordHashing.Hash(replacement);
            user["session_epoch"] = Epoch(user) + 1;
            Save();
        }
    }

    /// <summary>Forms and basic sign-in. Unknown names still spend one hash so timing does not reveal them.</summary>
    public Account? VerifyPassword(string name, string password)
    {
        // 0.6.1 (audit a8): the account is read together with the hash that is checked, so the answer carries the session
        // epoch of exactly that password (a two-factor login step started from it ends when the password changes).
        Account? account; string hash;
        lock (_gate)
        {
            var user = Users().FirstOrDefault(row => string.Equals(Text(row, "name"), name?.Trim(), StringComparison.OrdinalIgnoreCase));
            account = user is null ? null : ToAccount(user);
            hash = user is null ? "" : Text(user, "password_hash");
        }
        var ok = PasswordHashing.Verify(password ?? "", hash.Length == 0 ? Dummy.Value : hash);
        if (account is null || hash.Length == 0 || !ok || account.Disabled) return null;
        // The slow check ran outside the lock: an account that was disabled, deleted or given a new password or sign-in
        // state meanwhile is refused (its session epoch moved), so the answer is never older than the check.
        lock (_gate)
        {
            var now = Users().FirstOrDefault(row => Text(row, "id") == account.Id);
            if (now is null || ToAccount(now) is not { Disabled: false } current || current.SessionEpoch != account.SessionEpoch
                || !string.Equals(Text(now, "password_hash"), hash, StringComparison.Ordinal)) return null;
        }
        return account;
    }

    public Account? FindByName(string name)
    {
        lock (_gate)
            return Users().Where(row => string.Equals(Text(row, "name"), name?.Trim(), StringComparison.OrdinalIgnoreCase))
                .Select(ToAccount).FirstOrDefault();
    }

    public IReadOnlyList<ApiKey> Keys() { lock (_gate) return KeyRows().Select(ToKey).ToArray(); }

    /// <summary>Creates a key; the secret is returned only here.</summary>
    public (ApiKey Key, string Secret) CreateKey(string name, string kind, Role role)
    {
        name = CleanName(name);
        (kind, role) = kind switch
        {
            "admin" => ("admin", Role.Admin),
            "reader" => ("reader", Role.Reader),
            "script" when role is Role.Admin or Role.Guest => ("script", role),
            _ => throw new AccountException("Key kind is admin, reader or script (script keys are admin or guest).")
        };
        var secret = PasswordHashing.NewSecret(kind switch { "reader" => "asr_", "script" => "ass_", _ => "ask_" });
        lock (_gate)
        {
            if (kind == "admin" && KeyRows().Any(row => Text(row, "kind") == "admin" && row["revoked"]?.GetValue<bool>() != true))
                throw new AccountException("There is already a permanent admin key; revoke it first.");
            var row = new JsonObject
            {
                ["id"] = Convert.ToHexStringLower(RandomNumberGenerator.GetBytes(8)),
                ["name"] = name, ["kind"] = kind, ["role"] = Roles.Name(role),
                ["fingerprint"] = PasswordHashing.Fingerprint(secret), ["prefix"] = secret[..8],
                ["created"] = _clock(), ["last_used"] = null, ["revoked"] = false
            };
            ((JsonArray)_data["keys"]!).Add(row);
            Save();
            return (ToKey(row), secret);
        }
    }

    public bool RevokeKey(string id)
    {
        lock (_gate)
        {
            var row = KeyRows().FirstOrDefault(key => Text(key, "id") == id);
            if (row is null || row["revoked"]?.GetValue<bool>() == true) return false;
            row["revoked"] = true;
            Save();
            return true;
        }
    }

    /// <summary>A live key with this secret, or null. Last use is recorded (written at most every five minutes).</summary>
    public ApiKey? FindKey(string secret)
    {
        if (string.IsNullOrEmpty(secret) || secret.Length > 256) return null;
        var fingerprint = PasswordHashing.Fingerprint(secret);
        lock (_gate)
        {
            var row = KeyRows().FirstOrDefault(key => CryptographicOperations.FixedTimeEquals(
                Encoding.ASCII.GetBytes(Text(key, "fingerprint")), Encoding.ASCII.GetBytes(fingerprint)));
            if (row is null || row["revoked"]?.GetValue<bool>() == true) return null;
            var now = _clock();
            row["last_used"] = now;
            if (now - _lastUseFlush > 300) { _lastUseFlush = now; Save(); }
            return ToKey(row);
        }
    }

    private static readonly Lazy<string> Dummy = new(() => PasswordHashing.Hash(Convert.ToHexString(RandomNumberGenerator.GetBytes(16))));

    private JsonObject NewUser(string name, Role role, string source) => new()
    {
        ["id"] = Convert.ToHexStringLower(RandomNumberGenerator.GetBytes(8)),
        ["name"] = name, ["role"] = Roles.Name(role), ["source"] = source, ["password_hash"] = "",
        ["created"] = _clock(), ["disabled"] = false
    };

    private static string CleanName(string? name)
    {
        name = name?.Trim() ?? "";
        if (name.Length is 0 or > 64 || name.Any(character => char.IsControl(character)))
            throw new AccountException("Use a name of 1 to 64 characters without line breaks.");
        return name;
    }

    private IEnumerable<JsonObject> Users() => ((JsonArray)_data["users"]!).OfType<JsonObject>();
    private IEnumerable<JsonObject> KeyRows() => ((JsonArray)_data["keys"]!).OfType<JsonObject>();

    private static Account ToAccount(JsonObject row) => new(Text(row, "id"), Text(row, "name"), Roles.Parse(Text(row, "role")),
        Text(row, "source"), row["created"]?.GetValue<long>() ?? 0, Text(row, "password_hash").Length > 0, row["disabled"]?.GetValue<bool>() == true,
        Active(row) is not null && Text(row, "password_hash").Length > 0, Epoch(row));

    private static ApiKey ToKey(JsonObject row) => new(Text(row, "id"), Text(row, "name"), Text(row, "kind"), Roles.Parse(Text(row, "role")),
        Text(row, "prefix"), row["created"]?.GetValue<long>() ?? 0, (row["last_used"] is JsonValue used && used.TryGetValue<long>(out var at) ? (long?)at : null), row["revoked"]?.GetValue<bool>() == true);

    private static string Text(JsonObject row, string key) => row[key] is JsonValue value && value.TryGetValue<string>(out var text) ? text : "";

    private JsonObject Load()
    {
        var bytes = _documents.Locked(FileName, document => document.Read(4 * 1024 * 1024));
        // Only a missing file is a first start. A damaged one (empty after a crash or a full disk, or a wrong shape) never
        // reopens owner setup: the first visitor could claim the owner, and saving would overwrite every account and key.
        JsonObject data;
        if (bytes is null) data = new JsonObject();
        else if (bytes.Length == 0) throw new InvalidDataException("accounts.json is empty (damaged). Restore it from a backup; nothing was changed.");
        else data = JsonNode.Parse(bytes) as JsonObject ?? throw new InvalidDataException("accounts.json is not a JSON object.");
        data["version"] ??= 1;
        foreach (var list in new[] { "users", "keys" })
        {
            if (data[list] is null) data[list] = new JsonArray();
            else if (data[list] is not JsonArray) throw new InvalidDataException("accounts.json: \"" + list + "\" is not a list (damaged). Restore it from a backup; nothing was changed.");
        }
        return data;
    }

    private byte[] Serialized() => Encoding.UTF8.GetBytes(_data.ToJsonString(new JsonSerializerOptions { WriteIndented = true }));

    // 0.6.1 (audit s42): what accounts.json holds (the last write that went through, or what was loaded).
    private byte[] _written;
    /// <summary>Test seam: runs immediately before accounts.json is written; an exception from it is a failed write.</summary>
    internal Action? BeforeWrite { get; set; }

    // 0.6.1 (audit s42): every change is made in memory first and then written (the write is atomic: a new file is
    // flushed and renamed over the old one, AtomicSourceFiles.Write). Before, a write that failed left the change in
    // memory only: roles swapped, a token or session key replaced, two-factor switched off, until the next restart
    // took it all back. Now a failed write puts memory back to what the file holds and is an AccountException, so
    // the routes answer it in plain words and nothing half-done is live. The one exception: the rename went through
    // and only what follows it failed (the folder's flush); then the file holds the change and so does memory.
    // References into the old document that a caller still holds are detached after a failure; every caller lets
    // the exception pass.
    // 0.6.2: credentials false is for a guest device's last-use time only. The version tells callers to drop remembered
    // sign-ins (Basic); a guest reading the catalogue must not make every admin's next Basic request hash a password again.
    private void Save(bool credentials = true)
    {
        if (credentials) _version++;
        var bytes = Serialized();
        try
        {
            BeforeWrite?.Invoke();
            _documents.Locked(FileName, document => { document.Write(bytes); return 0; });
        }
        catch (Exception error) when (error is not OutOfMemoryException)
        {
            byte[]? found = null;
            try { found = _documents.Locked(FileName, document => document.Read(4 * 1024 * 1024)); }
            catch (Exception second) when (second is not OutOfMemoryException) { _ = second; }
            if (found is null || !found.AsSpan().SequenceEqual(bytes))
            {
                _data = (JsonObject)JsonNode.Parse(_written)!;
                throw new AccountException("The accounts file (config/accounts/accounts.json) could not be written (" + error.GetType().Name
                    + "). Nothing was changed. Check that the config folder is writable and has free space, then try again.", error) { NotSaved = true };
            }
        }
        _written = bytes;
    }

    public override string ToString() => "Accounts (" + Accounts().Count.ToString(CultureInfo.InvariantCulture) + ")";
}

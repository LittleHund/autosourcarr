using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using AutoSourcarr.Core.Accounts;
using AutoSourcarr.Core.Persistence;
using AutoSourcarr.Core.Settings;

namespace AutoSourcarr.Core.Backup;

/// <summary>
/// 0.6.1 (SET-12, AUTH-9): this instance's eight backup recovery codes, kept in
/// <c>config/accounts/recovery-codes.json</c> (owner-only folder, 0600). The file holds, encrypted with config.key
/// (the field encryption of secret settings):
/// <list type="bullet">
/// <item><c>keys</c>: per code the key it derives (<see cref="BackupSecrets.CodeKey"/>). New backups and the check of a
/// typed code need only these, never the codes.</item>
/// <item><c>codes</c>: the codes themselves, so the owner can view and download them again. While locked they are
/// encrypted once more with a key derived from the owner's password (PBKDF2-HMAC-SHA256), so not even config.key
/// shows them; an owner without a password (external sign-in only) locks with a flag.</item>
/// </list>
/// Without config.key the file says only that codes exist, when they were made, their salt and whether they are locked.
/// After new codes the keys of the replaced set stay (<c>previous</c>) until every kept backup has been wrapped again.
/// </summary>
public sealed class RecoveryCodes : IInstanceRecoveryCodes
{
    private const string FileName = "recovery-codes.json", KeysName = "recovery_codes.keys", CodesName = "recovery_codes.codes";
    private readonly string _root;
    // Opened at the first use that finds or makes codes: an instance without them never gets the folder made or checked here.
    private PrivateDocumentStore? _documents;
    private readonly TimeProvider _clock;
    private readonly object _gate = new();

    public RecoveryCodes(string configurationRoot, TimeProvider? clock = null)
    {
        _root = Path.GetFullPath(configurationRoot);
        _clock = clock ?? TimeProvider.System;
    }

    /// <summary>The codes were replaced: kept backups have to be wrapped again (raised outside the lock).</summary>
    public event Action? Replaced;

    private string Now() => _clock.GetUtcNow().UtcDateTime.ToString("O", CultureInfo.InvariantCulture);

    private PrivateDocumentStore Documents => _documents ??= new PrivateDocumentStore(Path.Combine(_root, "accounts"));

    private JsonObject? Load()
    {
        if (_documents is null && !File.Exists(Path.Combine(_root, "accounts", FileName))) return null;
        var bytes = Documents.Locked(FileName, document => document.Read(1024 * 1024));
        if (bytes is null) return null;
        try { return JsonNode.Parse(bytes) as JsonObject ?? throw new JsonException(); }
        catch (JsonException error) { throw new BackupRefusedException("recovery-codes.json is damaged. Nothing was changed; restore the file or delete it to make new codes.", 409, error); }
    }

    private void Save(JsonObject state)
    {
        var bytes = Encoding.UTF8.GetBytes(state.ToJsonString(new JsonSerializerOptions { WriteIndented = true }));
        Documents.Locked(FileName, document => { document.Write(bytes); return 0; });
    }

    private SettingsSecrets Secrets(bool create)
    {
        try { return SettingsSecrets.Open(_root, create); }
        catch (ConfigurationException error) { throw new BackupRefusedException("The recovery codes cannot be used: " + error.Message, 409, error); }
    }

    private static string Text(JsonObject? row, string key) => row?[key] is JsonValue value && value.TryGetValue<string>(out var text) ? text : "";

    private JsonObject? Unprotect(string name, string cipher)
    {
        try { return JsonNode.Parse(Secrets(create: false).Unprotect(name, cipher)) as JsonObject; }
        catch (Exception error) when (error is ConfigurationException or JsonException) { _ = error; return null; }
    }

    private static IReadOnlyList<byte[]> KeyList(JsonObject? holder) =>
        (holder?["keys"] as JsonArray ?? []).Select(item => Convert.FromBase64String(item!.GetValue<string>())).ToArray();

    private RecoveryCodeSet? SetOf(JsonObject? row)
    {
        if (row is null || Text(row, "set").Length == 0 || Unprotect(KeysName, Text(row, "keys")) is not { } keys) return null;
        try
        {
            return new(Text(row, "set"), row["iterations"]?.GetValue<int>() ?? BackupSecrets.DefaultIterations,
                Convert.FromBase64String(Text(row, "salt")), KeyList(keys));
        }
        catch (Exception error) when (error is FormatException or InvalidOperationException) { _ = error; return null; }
    }

    // ---- what backups and sign-in need ---------------------------------------------------------------------------

    /// <summary>Codes exist on this instance.</summary>
    public bool Available
    {
        get
        {
            try { lock (_gate) return Text(Load(), "set").Length > 0; }
            catch (BackupRefusedException error) { _ = error; return false; }
        }
    }

    /// <summary>The current set for a new backup; null when there are no codes or config.key cannot read them.</summary>
    public RecoveryCodeSet? Current()
    {
        try { lock (_gate) return SetOf(Load()); }
        catch (BackupRefusedException error) { _ = error; return null; }
    }

    /// <summary>The replaced sets whose kept backups still wait to be wrapped again.</summary>
    public IReadOnlyList<RecoveryCodeSet> Previous()
    {
        try { lock (_gate) return (Load()?["previous"] as JsonArray ?? []).OfType<JsonObject>().Select(SetOf).OfType<RecoveryCodeSet>().ToArray(); }
        catch (BackupRefusedException error) { _ = error; return []; }
    }

    /// <summary>
    /// Every kept backup was wrapped again for the set <paramref name="current"/>: the keys of the replaced sets that
    /// pass worked with (<paramref name="processed"/>) are dropped. 0.6.1 (audit p5b): only those, and only while
    /// <paramref name="current"/> is still the current set. False when the codes were replaced during the pass: the
    /// backups it wrapped are then for a set that is itself replaced, nothing is dropped, and the pass runs again.
    /// </summary>
    public bool ForgetPrevious(IReadOnlyCollection<string> processed, string current)
    {
        lock (_gate)
        {
            JsonObject? state;
            try { state = Load(); }
            catch (BackupRefusedException error) { _ = error; return true; }
            if (state is null) return true;
            if (!string.Equals(Text(state, "set"), current, StringComparison.Ordinal)) return false;
            if (state["previous"] is not JsonArray { Count: > 0 } previous) return true;
            var kept = previous.OfType<JsonObject>().Where(row => !processed.Contains(Text(row, "set"))).Select(row => row.DeepClone()).ToArray();
            if (kept.Length == previous.Count) return true;
            state.Remove("previous");
            if (kept.Length > 0) state["previous"] = new JsonArray(kept);
            Save(state);
            return true;
        }
    }

    /// <summary>
    /// AUTH-9: one of this instance's current codes. A code is not spent: it has to keep opening the backups made with
    /// it. The caller limits the attempts; the slow key derivation runs for every answer, a set or none.
    /// </summary>
    public bool Verify(string code)
    {
        var set = Current();
        var normalized = BackupSecrets.Normalize(code) ?? "AAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAA";
        var key = BackupSecrets.CodeKey(normalized, set?.Salt ?? new byte[16], set?.Iterations ?? BackupSecrets.Iterations);
        var found = false;
        foreach (var candidate in set?.Keys ?? []) found |= CryptographicOperations.FixedTimeEquals(candidate, key);
        CryptographicOperations.ZeroMemory(key);
        return found && BackupSecrets.Normalize(code) is not null;
    }

    /// <summary>AUTH-9: ownership changed hands. New codes, unlocked (a lock was the previous owner's); the new owner reads them in Backup &amp; restore.</summary>
    public void Regenerate(string reason) => Replace(requireUnlocked: false, requireExisting: false, requireAbsent: false);

    /// <summary>0.6.1 (audit s40): a code set a new owner password on the login page. Whoever holds a code can do that again,
    /// so the status says "regenerate" until new codes are made (new codes start without the mark).</summary>
    public void UsedForRecovery()
    {
        try
        {
            lock (_gate)
            {
                var state = Load();
                if (Text(state, "set").Length == 0) return;
                state!["used_for_recovery_at"] = Now();
                Save(state);
            }
        }
        catch (Exception error) when (error is BackupRefusedException or IOException or UnauthorizedAccessException) { _ = error; }
    }

    // ---- the owner's actions (the routes check who asks and the fresh password) ----------------------------------

    public JsonObject Status()
    {
        lock (_gate)
        {
            var state = Load();
            if (Text(state, "set").Length == 0) return new JsonObject { ["exists"] = false, ["count"] = BackupSecrets.CodeCount };
            return new JsonObject
            {
                ["exists"] = true, ["count"] = BackupSecrets.CodeCount, ["set"] = Text(state, "set"), ["created_at"] = Text(state, "created_at"),
                ["locked"] = state!["locked"]?.GetValue<bool>() == true, ["locked_at"] = state["locked_at"]?.DeepClone(),
                // False after an unlock that could not decrypt them (the owner's password changed while they were locked).
                ["viewable"] = Text(state, "codes").Length > 0 && state["locked"]?.GetValue<bool>() != true,
                ["readable"] = SetOf(state) is not null,
                ["rewrap_pending"] = state["previous"] is JsonArray { Count: > 0 },
                // 0.6.1 (audit s40): set by an owner recovery with one of these codes; gone with new codes.
                ["used_for_recovery_at"] = state["used_for_recovery_at"]?.DeepClone(),
                ["regenerate_advised"] = state["used_for_recovery_at"] is not null,
            };
        }
    }

    /// <summary>The first codes of this instance. Refused when codes exist (use regenerate).</summary>
    public IReadOnlyList<string> Generate() => Replace(requireUnlocked: false, requireExisting: false, requireAbsent: true);

    /// <summary>New codes; the old ones stop working for new backups, and kept backups are wrapped again.</summary>
    public IReadOnlyList<string> RegenerateCodes() => Replace(requireUnlocked: true, requireExisting: true, requireAbsent: false);

    // 0.6.1 (audit p5b): "no codes yet" is checked under the same lock that saves the new ones, so two generate calls at
    // once make one set (the second is refused), never a set that replaces the one just shown.
    private IReadOnlyList<string> Replace(bool requireUnlocked, bool requireExisting, bool requireAbsent, (string[] Codes, RecoveryCodeSet Set)? made = null, string? handover = null)
    {
        string[] codes;
        lock (_gate)
        {
            var state = Load() ?? new JsonObject();
            var existing = Text(state, "set").Length > 0;
            if (requireAbsent && existing) throw new BackupRefusedException("Recovery codes exist already. Regenerate them to get new ones.", 409);
            if (requireExisting && !existing) throw new BackupRefusedException("There are no recovery codes yet. Generate them first.", 409);
            if (requireUnlocked && state["locked"]?.GetValue<bool>() == true) throw Locked();
            var secrets = Secrets(create: true);
            codes = made?.Codes ?? Enumerable.Range(0, BackupSecrets.CodeCount).Select(_ => BackupSecrets.NewCode()).ToArray();
            var set = made?.Set ?? BackupSecrets.NewSet(codes);
            var previous = state["previous"] as JsonArray ?? [];
            // The replaced set's keys stay until the kept backups are wrapped again (they open those backups' data keys).
            if (existing) previous.Add(new JsonObject { ["set"] = Text(state, "set"), ["iterations"] = state["iterations"]?.DeepClone(), ["salt"] = Text(state, "salt"), ["keys"] = Text(state, "keys") });
            var next = new JsonObject
            {
                ["version"] = 1, ["set"] = set.Id, ["created_at"] = Now(), ["iterations"] = set.Iterations, ["salt"] = Convert.ToBase64String(set.Salt),
                ["keys"] = secrets.Protect(KeysName, new JsonObject { ["keys"] = new JsonArray(set.Keys.Select(key => (JsonNode?)Convert.ToBase64String(key)).ToArray()) }.ToJsonString()),
                ["codes"] = secrets.Protect(CodesName, new JsonObject { ["codes"] = new JsonArray(codes.Select(code => (JsonNode?)code).ToArray()) }.ToJsonString()),
                ["locked"] = false,
            };
            // 0.6.1 (audit s42): for an owner handover the file keeps its state from before these codes, under the handover's
            // id, until the roles are written (UndoHandover, SettleHandover). Taken before "previous" moves to the new state.
            var before = handover is null ? null : state.DeepClone().AsObject();
            before?.Remove(PendingName);
            if (previous.Count > 0) { previous.Parent?.AsObject().Remove("previous"); next["previous"] = previous; }
            if (before is not null) next[PendingName] = new JsonObject { ["id"] = handover, ["before"] = before };
            Save(next);
        }
        // Prepared codes are saved inside the handover's write; what follows runs after it (RecoveryCodeRotation.After).
        if (made is null) Replaced?.Invoke();
        return codes;
    }

    /// <summary>
    /// 0.6.1 (audit s41): new codes for an owner handover, in two steps (<see cref="IInstanceRecoveryCodes.PrepareRotation"/>).
    /// The eight key derivations happen here; Commit only saves. Before, the handover swapped the roles first and made
    /// the codes afterwards: when that failed (a full disk, an unreadable config.key) the handover stood and the
    /// previous owner's codes still reset the new owner's password. A damaged recovery-codes.json is refused here, so
    /// the handover does not happen over it.
    /// </summary>
    public RecoveryCodeRotation? PrepareRotation()
    {
        lock (_gate)
            if (Text(Load(), "set").Length == 0) return null;
        _ = Secrets(create: true);
        var codes = Enumerable.Range(0, BackupSecrets.CodeCount).Select(_ => BackupSecrets.NewCode()).ToArray();
        var made = (codes, BackupSecrets.NewSet(codes));
        var id = Convert.ToHexStringLower(RandomNumberGenerator.GetBytes(8));
        return new(() => Replace(requireUnlocked: false, requireExisting: false, requireAbsent: false, made, id), () => Replaced?.Invoke(), id,
            () => SettleHandover(null, id), () => SettleHandover(id, id));
    }

    private const string PendingName = "pending_handover";

    /// <summary>
    /// 0.6.1 (audit s42): an owner handover writes two files, this one first. While the roles are not written the new
    /// state keeps the one before it (<c>pending_handover</c>: the handover's id and the previous state; both are
    /// encrypted as the file is). <paramref name="completed"/> is the handover the accounts file names as made
    /// (<c>AccountStore.LastHandover</c>): the same id, the kept state is dropped and the new codes stay; another, the
    /// previous state comes back, so the owner who was not replaced keeps the codes they know. The set that is taken
    /// back joins "previous": a backup made in between can still be wrapped again. New codes made by the owner meanwhile
    /// carry nothing kept, so a late call never takes those back. Called at every start, and by the handover itself.
    /// </summary>
    /// <param name="only">Only a state kept under this id is touched (the handover's own call); null: whichever is there (the start).</param>
    /// <returns>"finished", "undone" or "" when nothing was kept.</returns>
    public string SettleHandover(string? completed, string? only = null)
    {
        lock (_gate)
        {
            var state = Load();
            if (state?[PendingName] is not JsonObject pending) return "";
            var id = Text(pending, "id");
            if (only is not null && !string.Equals(id, only, StringComparison.Ordinal)) return "";
            if (id.Length > 0 && string.Equals(id, completed, StringComparison.Ordinal))
            {
                state.Remove(PendingName);
                Save(state);
                return "finished";
            }
            var before = pending["before"]?.DeepClone() as JsonObject ?? new JsonObject();
            if (Text(before, "set").Length > 0 && Text(state, "set").Length > 0 && Text(state, "set") != Text(before, "set"))
            {
                var previous = before["previous"] as JsonArray ?? [];
                previous.Add(new JsonObject { ["set"] = Text(state, "set"), ["iterations"] = state["iterations"]?.DeepClone(), ["salt"] = Text(state, "salt"), ["keys"] = Text(state, "keys") });
                if (previous.Parent is null) before["previous"] = previous;
            }
            // Not raised here: Replaced wraps the kept backups again, which is slow and this runs under the account locks.
            // The backup store takes a waiting pass up at the next start and after the next backup.
            Save(before);
            return "undone";
        }
    }

    private static BackupRefusedException Locked() => new("The recovery codes are locked. Unlock them first.", 409);

    /// <summary>The eight codes, for the owner's view and download. Refused while locked.</summary>
    public IReadOnlyList<string> View()
    {
        lock (_gate)
        {
            var state = Load();
            if (Text(state, "set").Length == 0) throw new BackupRefusedException("There are no recovery codes yet. Generate them first.", 409);
            if (state!["locked"]?.GetValue<bool>() == true) throw Locked();
            if (Text(state, "codes").Length == 0)
                throw new BackupRefusedException("These codes can no longer be shown: the owner's password changed while they were locked. They still open the backups made with them; regenerate to get codes you can see.", 409);
            return (Unprotect(CodesName, Text(state, "codes"))?["codes"] as JsonArray)?.Select(item => item!.GetValue<string>()).ToArray()
                ?? throw new BackupRefusedException("The recovery codes cannot be read with this instance's config.key. Regenerate them.", 409);
        }
    }

    /// <summary>
    /// Locks the codes: no view, no download, no regenerate until <see cref="Unlock"/>. Backups are still made (they
    /// need only the keys). With <paramref name="password"/> (the owner's, already checked by the caller) the codes are
    /// also encrypted under it, so config.key alone does not show them.
    /// </summary>
    public void Lock(string? password)
    {
        lock (_gate)
        {
            var state = Load();
            if (Text(state, "set").Length == 0) throw new BackupRefusedException("There are no recovery codes yet. Generate them first.", 409);
            if (state!["locked"]?.GetValue<bool>() == true) throw new BackupRefusedException("The recovery codes are locked already.", 409);
            if (!string.IsNullOrEmpty(password) && Text(state, "codes").Length > 0 && Unprotect(CodesName, Text(state, "codes")) is { } plain)
            {
                var salt = RandomNumberGenerator.GetBytes(16); var nonce = RandomNumberGenerator.GetBytes(12);
                var data = Encoding.UTF8.GetBytes(plain.ToJsonString());
                var sealedCodes = new byte[data.Length + 16];
                var key = PasswordKey(password, salt, BackupSecrets.Iterations);
                try
                {
                    using var aes = new AesGcm(key, 16);
                    aes.Encrypt(nonce, data, sealedCodes.AsSpan(0, data.Length), sealedCodes.AsSpan(data.Length), LockContext(Text(state, "set")));
                }
                finally { CryptographicOperations.ZeroMemory(key); CryptographicOperations.ZeroMemory(data); }
                state["codes"] = Secrets(create: false).Protect(CodesName, new JsonObject
                {
                    ["locked"] = new JsonObject { ["salt"] = Convert.ToBase64String(salt), ["iterations"] = BackupSecrets.Iterations, ["nonce"] = Convert.ToBase64String(nonce), ["data"] = Convert.ToBase64String(sealedCodes) },
                }.ToJsonString());
            }
            state["locked"] = true; state["locked_at"] = Now();
            Save(state);
        }
    }

    /// <summary>Unlocks. False when the codes stay hidden for good: they were locked under another password than <paramref name="password"/>.</summary>
    public bool Unlock(string? password)
    {
        lock (_gate)
        {
            var state = Load();
            if (Text(state, "set").Length == 0 || state!["locked"]?.GetValue<bool>() != true) throw new BackupRefusedException("The recovery codes are not locked.", 409);
            var shown = true;
            if (Text(state, "codes").Length > 0 && Unprotect(CodesName, Text(state, "codes")) is { } holder && holder["locked"] is JsonObject wrapped)
            {
                var plain = OpenLocked(wrapped, password, Text(state, "set"));
                if (plain is null) { state["codes"] = ""; shown = false; }
                else state["codes"] = Secrets(create: false).Protect(CodesName, plain);
            }
            state["locked"] = false; state.Remove("locked_at");
            Save(state);
            return shown;
        }
    }

    private static string? OpenLocked(JsonObject wrapped, string? password, string set)
    {
        if (string.IsNullOrEmpty(password)) return null;
        try
        {
            var data = Convert.FromBase64String(wrapped["data"]!.GetValue<string>());
            var plain = new byte[data.Length - 16];
            var key = PasswordKey(password, Convert.FromBase64String(wrapped["salt"]!.GetValue<string>()), Math.Clamp(wrapped["iterations"]!.GetValue<int>(), 1, 10_000_000));
            try
            {
                using var aes = new AesGcm(key, 16);
                aes.Decrypt(Convert.FromBase64String(wrapped["nonce"]!.GetValue<string>()), data.AsSpan(0, plain.Length), data.AsSpan(plain.Length), plain, LockContext(set));
            }
            finally { CryptographicOperations.ZeroMemory(key); }
            return Encoding.UTF8.GetString(plain);
        }
        catch (Exception error) when (error is CryptographicException or FormatException or InvalidOperationException or NullReferenceException or OverflowException) { _ = error; return null; }
    }

    private static byte[] LockContext(string set) => Encoding.UTF8.GetBytes("autosourcarr recovery codes lock v1|" + set);

    private static byte[] PasswordKey(string password, byte[] salt, int iterations)
    {
        var secret = Encoding.UTF8.GetBytes(password);
        try { return Rfc2898DeriveBytes.Pbkdf2(secret, salt, iterations, HashAlgorithmName.SHA256, 32); }
        finally { CryptographicOperations.ZeroMemory(secret); }
    }

    // ---- moving to another machine -----------------------------------------------------------------------------

    /// <summary>
    /// The codes' own state for the secrets part of a backup (plain; it only exists inside the encrypted part), so an
    /// instance restored on a new machine keeps the codes its owner already holds. Null without codes.
    /// </summary>
    public JsonObject? Export()
    {
        lock (_gate)
        {
            JsonObject? state;
            try { state = Load(); }
            catch (BackupRefusedException error) { _ = error; return null; }
            if (SetOf(state) is not { } set) return null;
            return new JsonObject
            {
                ["set"] = set.Id, ["created_at"] = Text(state, "created_at"), ["iterations"] = set.Iterations, ["salt"] = Convert.ToBase64String(set.Salt),
                ["keys"] = new JsonArray(set.Keys.Select(key => (JsonNode?)Convert.ToBase64String(key)).ToArray()),
                ["locked"] = state!["locked"]?.GetValue<bool>() == true, ["locked_at"] = state["locked_at"]?.DeepClone(),
                ["codes"] = Text(state, "codes").Length > 0 ? Unprotect(CodesName, Text(state, "codes")) : null,
            };
        }
    }

    /// <summary>
    /// A restore with secrets on an instance without codes takes the backup's codes over. An instance that has codes
    /// keeps its own (its kept backups are wrapped with them). True when the codes were taken.
    /// </summary>
    public bool Adopt(JsonObject? exported)
    {
        if (exported is null) return false;
        lock (_gate)
        {
            if (Text(Load(), "set").Length > 0) return false;
            try
            {
                var keys = (exported["keys"] as JsonArray ?? []).Select(item => Convert.FromBase64String(item!.GetValue<string>())).ToArray();
                var set = Text(exported, "set"); var salt = Convert.FromBase64String(Text(exported, "salt"));
                var iterations = exported["iterations"]!.GetValue<int>();
                if (set.Length is 0 or > 64 || keys.Length == 0 || keys.Any(key => key.Length != 32) || salt.Length == 0 || iterations is < 1 or > 10_000_000) return false;
                var secrets = Secrets(create: true);
                Save(new JsonObject
                {
                    ["version"] = 1, ["set"] = set, ["created_at"] = Text(exported, "created_at"), ["iterations"] = iterations, ["salt"] = Convert.ToBase64String(salt),
                    ["keys"] = secrets.Protect(KeysName, new JsonObject { ["keys"] = new JsonArray(keys.Select(key => (JsonNode?)Convert.ToBase64String(key)).ToArray()) }.ToJsonString()),
                    ["codes"] = exported["codes"] is JsonObject codes ? secrets.Protect(CodesName, codes.ToJsonString()) : "",
                    ["locked"] = exported["locked"]?.GetValue<bool>() == true, ["locked_at"] = exported["locked_at"]?.DeepClone(),
                });
                return true;
            }
            catch (Exception error) when (error is FormatException or InvalidOperationException or NullReferenceException) { _ = error; return false; }
        }
    }
}

using System.Buffers.Binary;
using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using AutoSourcarr.Core.Accounts;
using AutoSourcarr.Core.Connections;
using AutoSourcarr.Core.Persistence;
using AutoSourcarr.Core.Settings;

namespace AutoSourcarr.Core.Backup;

/// <summary>One set of recovery codes as a backup needs it: never the codes, only the key each code derives.</summary>
/// <param name="Keys">Per code: PBKDF2-HMAC-SHA256(code, <paramref name="Salt"/>, <paramref name="Iterations"/>), 32 bytes.</param>
public sealed record RecoveryCodeSet(string Id, int Iterations, byte[] Salt, IReadOnlyList<byte[]> Keys);

/// <summary>
/// 0.6.1 (SET-12): the secrets part of a backup. It is appended to the backup file after the zip (or after the
/// passphrase container), so the rest of the file is byte for byte what 0.6.0 wrote:
/// <code>
/// [ backup as before ] [ secrets part ] [ "ASCSEC1\n" | length of the part, 8 bytes big-endian ]
/// secrets part = u32 length | header JSON | u32 length | key slots JSON | nonce (12) | tag (16) | ciphertext
/// </code>
/// The ciphertext is the secrets document (accounts, keys, secret settings, connection secrets, a reserved place for
/// push keys) under AES-256-GCM with a random 256-bit data key and a fresh nonce; the header (format version, the
/// SHA-256 of this backup's manifest) is its associated data, so a part cannot be moved to another backup or edited.
/// The data key is stored once per recovery code ("key slots"): wrapped with AES-256-GCM under
/// HKDF-SHA256(code key, per-backup salt), where the code key is PBKDF2-HMAC-SHA256(code, salt of the code set,
/// 600,000 rounds). Any one code opens the part; a wrong code fails authentication and nothing is read.
/// After new codes only the key slots are written again (<see cref="Rewrap"/>); the ciphertext stays.
/// Only .NET's own primitives are used (AesGcm, Rfc2898DeriveBytes.Pbkdf2, HKDF, RandomNumberGenerator).
/// </summary>
public static class BackupSecrets
{
    public const string FormatName = "autosourcarr-backup-secrets";
    public const int Version = 1, CodeCount = 8, CodeBytes = 20, DefaultIterations = 600_000;
    /// <summary>Largest secrets part that is read (accounts and settings are kilobytes).</summary>
    public const int MaxPartBytes = 16 << 20;
    public const int TrailerSize = 16;
    private const int NonceSize = 12, TagSize = 16, KeySize = 32, SaltSize = 16, MaxIterations = 10_000_000;
    private static readonly byte[] TrailerMagic = "ASCSEC1\n"u8.ToArray();
    private static readonly byte[] WrapInfo = "autosourcarr backup secrets wrap v1"u8.ToArray();

    /// <summary>PBKDF2 rounds for new code sets. Tests lower it; a backup names the count it was made with.</summary>
    internal static int Iterations { get; set; } = DefaultIterations;

    /// <summary>What the part holds, in the words the manifest and the UI use.</summary>
    public static readonly string[] Contains =
        ["accounts and password hashes", "admin token, reader API keys and script keys", "secret settings and connection secrets", "push keys (reserved; none exist yet)"];

    // ---- codes -------------------------------------------------------------------------------------------------

    /// <summary>A new code: 160 bits from the system's random generator, base32 in eight groups of four.</summary>
    public static string NewCode()
    {
        var raw = Totp.Base32(RandomNumberGenerator.GetBytes(CodeBytes));
        return string.Join('-', Enumerable.Range(0, raw.Length / 4).Select(index => raw.Substring(index * 4, 4)));
    }

    /// <summary>A code as typed (any case, with or without dashes and spaces), or null when it has another shape.</summary>
    public static string? Normalize(string? code)
    {
        if (code is null || code.Length > 128) return null;
        var text = new string(code.Where(character => character is not (' ' or '-')).Select(char.ToUpperInvariant).ToArray());
        return text.Length == CodeBytes * 8 / 5 && Totp.FromBase32(text) is not null ? text : null;
    }

    /// <summary>The slow step: the key a code stands for within its set.</summary>
    public static byte[] CodeKey(string normalizedCode, ReadOnlySpan<byte> salt, int iterations)
    {
        var secret = Encoding.ASCII.GetBytes(normalizedCode);
        try { return Rfc2898DeriveBytes.Pbkdf2(secret, salt, iterations, HashAlgorithmName.SHA256, KeySize); }
        finally { CryptographicOperations.ZeroMemory(secret); }
    }

    public static RecoveryCodeSet NewSet(IReadOnlyList<string> codes)
    {
        var salt = RandomNumberGenerator.GetBytes(SaltSize);
        var iterations = Iterations;
        return new(Convert.ToHexStringLower(RandomNumberGenerator.GetBytes(8)), iterations, salt,
            codes.Select(code => CodeKey(Normalize(code) ?? throw new ArgumentException("Not a recovery code.", nameof(codes)), salt, iterations)).ToArray());
    }

    // ---- the part ----------------------------------------------------------------------------------------------

    /// <summary>A parsed secrets part (nothing decrypted).</summary>
    public sealed record Part(byte[] Header, JsonObject HeaderJson, JsonObject Slots, byte[] Sealed)
    {
        public string Set => Slots["set"]?.GetValue<string>() ?? "";
        public string ManifestSha256 => HeaderJson["manifest_sha256"]?.GetValue<string>() ?? "";
    }

    /// <summary>Encrypts <paramref name="payload"/> for every code of <paramref name="set"/>.</summary>
    public static byte[] Seal(byte[] payload, RecoveryCodeSet set, string manifestSha256, string createdAt)
    {
        var header = Encoding.UTF8.GetBytes(new JsonObject
        {
            ["format"] = FormatName, ["version"] = Version, ["cipher"] = "AES-256-GCM", ["kdf"] = "PBKDF2-HMAC-SHA256 + HKDF-SHA256",
            ["manifest_sha256"] = manifestSha256, ["created_at"] = createdAt,
            ["contains"] = new JsonArray(Contains.Select(name => (JsonNode?)name).ToArray()),
        }.ToJsonString());
        var dataKey = RandomNumberGenerator.GetBytes(KeySize);
        try
        {
            var body = new byte[NonceSize + TagSize + payload.Length];
            RandomNumberGenerator.Fill(body.AsSpan(0, NonceSize));
            using (var aes = new AesGcm(dataKey, TagSize))
                aes.Encrypt(body.AsSpan(0, NonceSize), payload, body.AsSpan(NonceSize + TagSize), body.AsSpan(NonceSize, TagSize), header);
            return Pack(header, SlotsFor(dataKey, set, header), body);
        }
        finally { CryptographicOperations.ZeroMemory(dataKey); }
    }

    /// <summary>The same part for another set of codes: only the key slots change (the data key is wrapped again).</summary>
    public static byte[] Rewrap(Part part, byte[] dataKey, RecoveryCodeSet set) => Pack(part.Header, SlotsFor(dataKey, set, part.Header), part.Sealed);

    private static byte[] Pack(byte[] header, JsonObject slots, byte[] body)
    {
        var slotBytes = Encoding.UTF8.GetBytes(slots.ToJsonString());
        var part = new byte[4 + header.Length + 4 + slotBytes.Length + body.Length];
        BinaryPrimitives.WriteUInt32BigEndian(part, (uint)header.Length);
        header.CopyTo(part, 4);
        BinaryPrimitives.WriteUInt32BigEndian(part.AsSpan(4 + header.Length), (uint)slotBytes.Length);
        slotBytes.CopyTo(part, 8 + header.Length);
        body.CopyTo(part, 8 + header.Length + slotBytes.Length);
        return part;
    }

    private static JsonObject SlotsFor(byte[] dataKey, RecoveryCodeSet set, byte[] header)
    {
        var backupSalt = RandomNumberGenerator.GetBytes(SaltSize);
        var slots = new JsonObject
        {
            ["set"] = set.Id, ["iterations"] = set.Iterations, ["salt"] = Convert.ToBase64String(set.Salt), ["backup_salt"] = Convert.ToBase64String(backupSalt),
        };
        var keys = new JsonArray();
        for (var index = 0; index < set.Keys.Count; index++)
        {
            var wrapKey = HKDF.DeriveKey(HashAlgorithmName.SHA256, set.Keys[index], KeySize, backupSalt, WrapInfo);
            try
            {
                var nonce = RandomNumberGenerator.GetBytes(NonceSize);
                var wrapped = new byte[KeySize + TagSize];
                using (var aes = new AesGcm(wrapKey, TagSize))
                    aes.Encrypt(nonce, dataKey, wrapped.AsSpan(0, KeySize), wrapped.AsSpan(KeySize), SlotContext(slots, header, index));
                keys.Add(new JsonObject { ["nonce"] = Convert.ToBase64String(nonce), ["wrapped"] = Convert.ToBase64String(wrapped) });
            }
            finally { CryptographicOperations.ZeroMemory(wrapKey); }
        }
        slots["keys"] = keys;
        return slots;
    }

    /// <summary>Associated data of one key slot: the set, its KDF parameters, the slot number and this part's header.</summary>
    private static byte[] SlotContext(JsonObject slots, byte[] header, int index) => Encoding.UTF8.GetBytes(string.Join('|', FormatName, Version.ToString(CultureInfo.InvariantCulture),
        slots["set"]!.GetValue<string>(), slots["iterations"]!.GetValue<int>().ToString(CultureInfo.InvariantCulture), slots["salt"]!.GetValue<string>(),
        slots["backup_salt"]!.GetValue<string>(), index.ToString(CultureInfo.InvariantCulture), Convert.ToHexStringLower(SHA256.HashData(header))));

    /// <summary>Reads the structure of a part; <see cref="BackupRefusedException"/> when it is damaged or of a newer version.</summary>
    public static Part Parse(byte[] part)
    {
        static BackupRefusedException Damaged() => new("The secrets part of this backup is damaged.");
        try
        {
            if (part.Length < 8 + NonceSize + TagSize) throw Damaged();
            var headerLength = (int)Math.Min(BinaryPrimitives.ReadUInt32BigEndian(part), int.MaxValue);
            if (headerLength > part.Length - 8) throw Damaged();
            var header = part.AsSpan(4, headerLength).ToArray();
            var slotsLength = (int)Math.Min(BinaryPrimitives.ReadUInt32BigEndian(part.AsSpan(4 + headerLength)), int.MaxValue);
            if (slotsLength > part.Length - 8 - headerLength - NonceSize - TagSize) throw Damaged();
            var headerJson = JsonNode.Parse(header) as JsonObject ?? throw Damaged();
            var slots = JsonNode.Parse(part.AsSpan(8 + headerLength, slotsLength)) as JsonObject ?? throw Damaged();
            if (headerJson["format"]?.GetValue<string>() != FormatName) throw Damaged();
            var version = headerJson["version"]?.GetValue<int>() ?? 0;
            if (version > Version) throw new BackupRefusedException($"The secrets part of this backup uses version {version}; this AutoSourcarr reads up to version {Version}.");
            if (version < 1 || slots["set"]?.GetValue<string>() is not { Length: > 0 and <= 64 } || slots["keys"] is not JsonArray { Count: > 0 and <= 64 }
                || slots["iterations"]?.GetValue<int>() is not (> 0 and <= MaxIterations) || slots["salt"]?.GetValue<string>() is null
                || slots["backup_salt"]?.GetValue<string>() is null || headerJson["manifest_sha256"]?.GetValue<string>() is null) throw Damaged();
            return new(header, headerJson, slots, part.AsSpan(8 + headerLength + slotsLength).ToArray());
        }
        catch (Exception error) when (error is JsonException or InvalidOperationException or FormatException) { throw new BackupRefusedException("The secrets part of this backup is damaged.", 400, error); }
    }

    /// <summary>The data key, when one of <paramref name="codeKeys"/> opens a slot; null otherwise. Every slot is tried for every key.</summary>
    public static byte[]? DataKey(Part part, IEnumerable<byte[]> codeKeys)
    {
        byte[] backupSalt;
        try { backupSalt = Convert.FromBase64String(part.Slots["backup_salt"]!.GetValue<string>()); }
        catch (FormatException) { return null; }
        var slots = part.Slots["keys"]!.AsArray();
        byte[]? found = null;
        foreach (var codeKey in codeKeys)
        {
            var wrapKey = HKDF.DeriveKey(HashAlgorithmName.SHA256, codeKey, KeySize, backupSalt, WrapInfo);
            try
            {
                using var aes = new AesGcm(wrapKey, TagSize);
                for (var index = 0; index < slots.Count; index++)
                {
                    try
                    {
                        var nonce = Convert.FromBase64String(slots[index]?["nonce"]?.GetValue<string>() ?? "");
                        var wrapped = Convert.FromBase64String(slots[index]?["wrapped"]?.GetValue<string>() ?? "");
                        if (nonce.Length != NonceSize || wrapped.Length != KeySize + TagSize) continue;
                        var key = new byte[KeySize];
                        aes.Decrypt(nonce, wrapped.AsSpan(0, KeySize), wrapped.AsSpan(KeySize), key, SlotContext(part.Slots, part.Header, index));
                        found ??= key;
                    }
                    catch (Exception error) when (error is CryptographicException or FormatException or InvalidOperationException) { _ = error; }
                }
            }
            finally { CryptographicOperations.ZeroMemory(wrapKey); }
        }
        return found;
    }

    /// <summary>The secrets document, or null when <paramref name="dataKey"/> does not authenticate it (tampered).</summary>
    public static byte[]? Decrypt(Part part, byte[] dataKey)
    {
        if (part.Sealed.Length < NonceSize + TagSize) return null;
        var plain = new byte[part.Sealed.Length - NonceSize - TagSize];
        try
        {
            using var aes = new AesGcm(dataKey, TagSize);
            aes.Decrypt(part.Sealed.AsSpan(0, NonceSize), part.Sealed.AsSpan(NonceSize + TagSize), part.Sealed.AsSpan(NonceSize, TagSize), plain, part.Header);
            return plain;
        }
        catch (CryptographicException) { return null; }
    }

    /// <summary>Opens a part with one recovery code: null for a wrong code, a damaged or a changed part. Nothing is written.</summary>
    public static byte[]? Open(Part part, string? code)
    {
        if (Normalize(code) is not { } normalized) return null;
        byte[] salt;
        try { salt = Convert.FromBase64String(part.Slots["salt"]!.GetValue<string>()); }
        catch (FormatException) { return null; }
        var codeKey = CodeKey(normalized, salt, part.Slots["iterations"]!.GetValue<int>());
        byte[]? dataKey = null;
        try
        {
            dataKey = DataKey(part, [codeKey]);
            return dataKey is null ? null : Decrypt(part, dataKey);
        }
        finally
        {
            CryptographicOperations.ZeroMemory(codeKey);
            if (dataKey is not null) CryptographicOperations.ZeroMemory(dataKey);
        }
    }

    // ---- the part in a backup file -----------------------------------------------------------------------------

    /// <summary>
    /// Where the backup itself ends in <paramref name="path"/>, and its secrets part when the file has one. A file
    /// without the trailer (every backup up to 0.6.0, and every backup made without recovery codes) answers its full
    /// length and null. A trailer that does not fit the file is treated as "no part": the backup checks decide then.
    /// </summary>
    public static (long Length, byte[]? Part) Read(string path)
    {
        using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read);
        var total = stream.Length;
        if (total < TrailerSize + 8) return (total, null);
        Span<byte> trailer = stackalloc byte[TrailerSize];
        stream.Seek(-TrailerSize, SeekOrigin.End);
        stream.ReadExactly(trailer);
        if (!trailer[..TrailerMagic.Length].SequenceEqual(TrailerMagic)) return (total, null);
        var size = BinaryPrimitives.ReadUInt64BigEndian(trailer[TrailerMagic.Length..]);
        if (size is < 8 or > MaxPartBytes || (long)size > total - TrailerSize - 2) return (total, null);
        var part = new byte[(int)size];
        stream.Seek(total - TrailerSize - (long)size, SeekOrigin.Begin);
        stream.ReadExactly(part);
        return (total - TrailerSize - (long)size, part);
    }

    /// <summary>Writes <paramref name="part"/> and its trailer at <paramref name="length"/> (the end of the backup itself), replacing what followed.</summary>
    public static void Write(string path, long length, byte[] part)
    {
        if (part.Length > MaxPartBytes) throw new BackupRefusedException("The secrets of this instance are too large for a backup.", 413);
        using var stream = new FileStream(path, FileMode.Open, FileAccess.ReadWrite, FileShare.None);
        if (length > stream.Length) throw new IOException("The backup file is shorter than expected.");
        stream.SetLength(length);
        stream.Seek(0, SeekOrigin.End);
        stream.Write(part);
        Span<byte> trailer = stackalloc byte[TrailerSize];
        TrailerMagic.CopyTo(trailer);
        BinaryPrimitives.WriteUInt64BigEndian(trailer[TrailerMagic.Length..], (ulong)part.Length);
        stream.Write(trailer);
        stream.Flush(flushToDisk: true);
    }

    // ---- the secrets document ----------------------------------------------------------------------------------

    private static IEnumerable<(string Name, ConfigSection Section)> Sections(ConfigDocument document)
    {
        yield return ("settings", document.Settings);
        yield return ("source_host", document.SourceHost);
        yield return ("extra", document.Extra);
    }

    private static string TwoFactorName(string accountId) => "accounts." + accountId + ".two_factor";
    private static string ConnectionName(string id, string field) => "connections." + id + "." + field;

    /// <summary>
    /// Everything a backup leaves out as a secret, in plain form (it only ever exists encrypted, inside the part):
    /// accounts.json (password hashes, key fingerprints, the automatic admin token; authenticator
    /// secrets decrypted from this instance's config.key), every encrypted field of config.json, the connections'
    /// secrets, the recovery codes' own state, and <c>push_keys</c>, reserved for the web push keys.
    /// A value this instance cannot decrypt itself (another config.key) is left out and named in <paramref name="notes"/>.
    /// 0.6.1 (audit p5b): the key that signs sessions (<c>session_key</c>) never travels: with it, whoever opens a
    /// backup could sign themselves in on the instance that made it. Credentials somebody chose or was given (password
    /// hashes, key fingerprints, the admin token, secret settings) do travel; they are what a restore is for.
    /// </summary>
    public static byte[] Collect(string configurationRoot, RecoveryCodes codes, List<string> notes)
    {
        SettingsSecrets? secrets = null;
        try { secrets = SettingsSecrets.Open(configurationRoot, create: false); }
        catch (ConfigurationException error) { _ = error; }
        string? Plain(string name, string cipher)
        {
            try { return secrets?.Unprotect(name, cipher); }
            catch (ConfigurationException error) { _ = error; return null; }
        }
        var payload = new JsonObject { ["format"] = Version, ["push_keys"] = null };
        var raw = new PrivateDocumentStore(Path.Combine(configurationRoot, "accounts")).Locked("accounts.json", document => document.Read(4 * 1024 * 1024));
        if (raw is { Length: > 0 } && JsonNode.Parse(raw) is JsonObject accounts)
        {
            accounts.Remove("setup_code"); accounts.Remove("reset_applied"); accounts.Remove("session_key");
            // 0.6.2 (GST-2): guest invites and guest device tokens never travel in a backup. They are for the people the
            // admins of THIS instance invited; a restore with the accounts ends guest access until new invites are made.
            accounts.Remove("guests");
            foreach (var user in (accounts["users"] as JsonArray ?? []).OfType<JsonObject>())
            {
                user.Remove("two_factor_pending"); // a set-up that was never confirmed is not an account's sign-in
                if (user["two_factor"] is not JsonObject factor) continue;
                var id = user["id"]?.GetValue<string>() ?? "";
                if (factor["secret"]?.GetValue<string>() is { } cipher && Plain(TwoFactorName(id), cipher) is { } secret) factor["secret"] = secret;
                else { user.Remove("two_factor"); notes.Add("The two-factor sign-in of one account could not be read with this instance's config.key; it is not in the secrets part."); }
            }
            payload["accounts"] = accounts;
        }
        ConfigDocument? config;
        lock (SettingsEditor.Gate(configurationRoot)) config = new ConfigStore(configurationRoot).ReadDocument();
        var unreadable = 0;
        var settings = new JsonObject(); var connections = new JsonObject();
        if (config is not null)
        {
            foreach (var (name, section) in Sections(config))
            {
                var values = new JsonObject();
                foreach (var (key, cipher) in section.Secrets.OrderBy(pair => pair.Key, StringComparer.Ordinal))
                    if (Plain(key, cipher) is { } value) values[key] = value; else unreadable++;
                settings[name] = values;
            }
            foreach (var connection in config.Connections ?? [])
            {
                var fields = new JsonObject();
                foreach (var (field, cipher) in connection.Secrets.OrderBy(pair => pair.Key, StringComparer.Ordinal))
                    if (Plain(ConnectionName(connection.Id, field), cipher) is { } value) fields[field] = value; else unreadable++;
                if (fields.Count > 0) connections[connection.Id] = new JsonObject { ["type"] = connection.Type, ["fields"] = fields };
            }
        }
        if (unreadable > 0) notes.Add(unreadable.ToString(CultureInfo.InvariantCulture) + " secret settings could not be read with this instance's config.key; they are not in the secrets part.");
        payload["settings"] = settings; payload["connections"] = connections;
        payload["recovery_codes"] = codes.Export();
        return Encoding.UTF8.GetBytes(payload.ToJsonString());
    }

    /// <summary>What a secrets document holds, by name and count only (for the preview and the logs; never a value).</summary>
    public static JsonObject Describe(JsonObject payload)
    {
        var accounts = payload["accounts"] as JsonObject;
        var names = new List<string>();
        foreach (var (section, values) in payload["settings"] as JsonObject ?? [])
            names.AddRange((values as JsonObject ?? []).Select(pair => section + "." + pair.Key));
        foreach (var (id, connection) in payload["connections"] as JsonObject ?? [])
            names.AddRange((connection?["fields"] as JsonObject ?? []).Select(pair => "connections." + id + "." + pair.Key));
        return new JsonObject
        {
            ["accounts"] = (accounts?["users"] as JsonArray)?.Count ?? 0,
            ["keys"] = (accounts?["keys"] as JsonArray)?.OfType<JsonObject>().Count(key => key["revoked"]?.GetValue<bool>() != true) ?? 0,
            ["owner"] = (accounts?["users"] as JsonArray)?.OfType<JsonObject>().FirstOrDefault(user => user["role"]?.GetValue<string>() == "owner")?["name"]?.DeepClone(),
            ["secret_settings"] = new JsonArray(names.Order(StringComparer.Ordinal).Select(name => (JsonNode?)name).ToArray()),
            ["push_keys"] = payload["push_keys"] is not null, ["recovery_codes"] = payload["recovery_codes"] is JsonObject,
        };
    }

    /// <summary>
    /// Puts the document's secret settings and connection secrets into <paramref name="merged"/> (the config.json a
    /// restore writes), encrypted with this instance's config.key. The sign-in settings stay this instance's own
    /// (owner-only, kept on restore): none of them is taken, except the admin token together with the accounts.
    /// A connection gets its secrets only when it is the backup's connection (same id and type).
    /// </summary>
    public static IReadOnlyList<string> ApplySettings(JsonObject payload, ConfigDocument merged, ConfigDocument backup, SettingsSecrets secrets, bool takeAccounts) =>
        ApplySettings(payload, merged, backup, secrets, takeAccounts, null, null);

    /// <summary>The secret settings that open this instance to a caller: one that was removed here must not come back unasked either.</summary>
    private static bool OpensThisInstance(string section, string key) => section == "settings" && key is "ADMIN_TOKEN" or "AUTOSOURCARR_READER_API_TOKEN";

    /// <summary>
    /// 0.6.1 (audit s40): a credential the owner replaced after the backup was made must not come back silently. A secret
    /// of the backup that differs from the one this instance has now is named in <paramref name="differs"/> and only
    /// written when <paramref name="chosen"/> holds its name (the owner ticked it in the restore preview; names are
    /// "section.KEY" and "connections.id.field", as the preview lists them). ADMIN_TOKEN and the reader token count as
    /// differing also when this instance has none: a token that was removed is a replaced credential too. Every other
    /// secret this instance does not have is restored as before (a restore on a new machine), and so is one that is the
    /// same. <paramref name="chosen"/> null keeps the old behaviour (everything is written) for callers that decide themselves.
    /// </summary>
    public static IReadOnlyList<string> ApplySettings(JsonObject payload, ConfigDocument merged, ConfigDocument backup, SettingsSecrets secrets, bool takeAccounts,
        IReadOnlyCollection<string>? chosen, List<string>? differs)
    {
        var restored = new List<string>();
        // True when the secret may be written. A current value that cannot be read counts as different.
        bool Take(string label, string protectedName, string? currentCipher, string? currentPlain, string value, bool opens)
        {
            string? current = currentPlain;
            if (currentCipher is not null)
            {
                try { current = secrets.Unprotect(protectedName, currentCipher); }
                catch (ConfigurationException error) { _ = error; current = null; if (chosen is not null) { differs?.Add(label); return chosen.Contains(label); } }
            }
            if (current is not null ? string.Equals(current, value, StringComparison.Ordinal) : !opens) return true;
            differs?.Add(label);
            return chosen is null || chosen.Contains(label);
        }
        foreach (var (name, section) in Sections(merged))
            foreach (var (key, node) in payload["settings"]?[name] as JsonObject ?? [])
            {
                if (node is not JsonValue item || !item.TryGetValue<string>(out var value) || key.Length is 0 or > 128) continue;
                if (name == "settings" && SettingsSchema.OwnerOnly.Contains(key) && !(key == "ADMIN_TOKEN" && takeAccounts)) continue;
                if (!Take(name + "." + key, key, section.Secrets.GetValueOrDefault(key), section.Values.GetValueOrDefault(key), value, OpensThisInstance(name, key))) continue;
                section.Values.Remove(key);
                section.Secrets[key] = secrets.Protect(key, value);
                restored.Add(name + "." + key);
            }
        foreach (var connection in merged.Connections ?? [])
        {
            if (payload["connections"]?[connection.Id] is not JsonObject saved || saved["type"]?.GetValue<string>() != connection.Type
                || backup.Connections?.Any(other => other.Id == connection.Id && other.Type == connection.Type) != true) continue;
            var theirs = new SortedDictionary<string, string>(StringComparer.Ordinal);
            foreach (var (field, node) in saved["fields"] as JsonObject ?? [])
                if (node is JsonValue item && item.TryGetValue<string>(out var value)) theirs[field] = value;
            string Label(string field) => "connections." + connection.Id + "." + field;
            // The live secret of a field as text; Unreadable when this instance's config.key cannot read it (counts as different).
            (bool Has, string? Value) Live(string field)
            {
                if (!connection.Secrets.TryGetValue(field, out var cipher)) return (false, null);
                try { return (true, secrets.Unprotect(ConnectionName(connection.Id, field), cipher)); }
                catch (ConfigurationException error) { _ = error; return (true, null); }
            }
            bool Differs(string field) => Live(field) is var (has, now) && (!has || !string.Equals(now, theirs[field], StringComparison.Ordinal));
            void Write(string field)
            {
                connection.Values.Remove(field);
                connection.Secrets[field] = secrets.Protect(ConnectionName(connection.Id, field), theirs[field]);
                restored.Add(Label(field));
            }
            // The backup's secrets become the connection's secrets: every one of them is written and a live secret the
            // backup does not have is dropped (it was entered for the address that is being replaced).
            void TakeUnit()
            {
                foreach (var field in connection.Secrets.Keys.Where(field => !theirs.ContainsKey(field)).ToList()) connection.Secrets.Remove(field);
                foreach (var field in theirs.Keys) Write(field);
            }
            // 0.6.1 (audit s41): a connection's destination and its other secrets are one unit. Field by field, a header value or
            // signing secret of the backup could end up on a connection whose address (itself a secret for a webhook) is this
            // instance's, or the backup's address could be combined with this instance's header value and signing secret:
            // a secret would then be sent to a destination it was not entered for. Plain destinations (a Url, a mail host)
            // are the backup's already, and BackupSettings.Merge dropped the live secrets when they differ. Here:
            var fields = ShippedConnectionTypes.Fields(connection.Type);
            var addresses = fields?.Where(ShippedConnectionTypes.IsAddress).Select(field => field.Key).ToArray() ?? [];
            if (fields is not null && addresses.Length == 0)
            {
                // No secret address: the destination is the same for both, so each secret is decided on its own.
                foreach (var field in theirs.Keys)
                    if (Take(Label(field), ConnectionName(connection.Id, field), connection.Secrets.GetValueOrDefault(field), null, theirs[field], opens: false)) Write(field);
                continue;
            }
            // The backup's address: in its secrets, or (a backup of a version that kept the address as a plain value) in its values.
            string? Theirs(string address) => theirs.GetValueOrDefault(address) ?? connection.Values.GetValueOrDefault(address);
            // A type this build does not know: any secret may be the address, so all of them are the unit.
            var unit = fields is null ? theirs.Keys.Concat(connection.Secrets.Keys).Distinct(StringComparer.Ordinal).ToArray() : addresses;
            var same = unit.All(field => Live(field) is var (has, now) && (has ? now is not null && string.Equals(now, Theirs(field), StringComparison.Ordinal) : Theirs(field) is null));
            var liveHasAddress = unit.Any(field => Live(field).Has);
            if (same && fields is not null)
            {
                // The same address on both sides: the other secrets go to the same place, each is decided on its own.
                foreach (var field in theirs.Keys)
                    if (Take(Label(field), ConnectionName(connection.Id, field), connection.Secrets.GetValueOrDefault(field), null, theirs[field], opens: false)) Write(field);
                continue;
            }
            if (same) continue; // unknown type, nothing differs: nothing to write
            if (!liveHasAddress && unit.Any(field => Theirs(field) is not null))
            {
                // This instance has no address for it (a new machine, or Merge dropped the live secrets because a value
                // differs): the connection is the backup's, with the backup's secrets.
                TakeUnit();
                continue;
            }
            // The addresses differ (or this instance's cannot be read, or the backup has none). Every secret of the backup
            // that is not what this instance has is listed; they come back together, and only when the owner chose the
            // address (every address that differs; for an unknown type every secret that differs). Without that choice
            // the connection keeps its own address and its own secrets, all of them.
            var decide = unit.Where(field => theirs.ContainsKey(field) && Differs(field)).ToArray();
            foreach (var field in theirs.Keys.Where(Differs)) differs?.Add(Label(field));
            if (decide.Length > 0 && unit.All(field => Theirs(field) is not null || !Live(field).Has) && (chosen is null || decide.All(field => chosen.Contains(Label(field))))) TakeUnit();
        }
        return restored;
    }

    /// <summary>
    /// 0.6.1 (audit s40): what "take the accounts of the backup" turns back, by account name (never a hash or a secret):
    /// accounts that exist here and not in the backup (they are removed), accounts of the backup that do not exist
    /// here (they come back, also ones that were removed here on purpose), accounts whose password differs (the
    /// backup's password returns) and accounts that use two-factor sign-in here and not in the backup (it is off again).
    /// </summary>
    public static JsonObject AccountChanges(JsonObject payload, JsonObject? live)
    {
        static string T(JsonObject row, string key) => row[key] is JsonValue value && value.TryGetValue<string>(out var text) ? text : "";
        static bool TwoFactor(JsonObject row) => row["two_factor"] is JsonObject factor && T(factor, "secret").Length > 0;
        var theirs = (payload["accounts"]?["users"] as JsonArray ?? []).OfType<JsonObject>().ToList();
        var mine = (live?["users"] as JsonArray ?? []).OfType<JsonObject>().ToList();
        JsonArray List(IEnumerable<JsonObject> rows) => new(rows.Select(row => (JsonNode?)T(row, "name")).ToArray());
        var pairs = mine.Select(row => (Mine: row, Theirs: theirs.FirstOrDefault(other => T(other, "id").Length > 0 && T(other, "id") == T(row, "id")))).ToList();
        return new JsonObject
        {
            ["removed"] = List(pairs.Where(pair => pair.Theirs is null).Select(pair => pair.Mine)),
            ["come_back"] = List(theirs.Where(row => !mine.Any(other => T(other, "id") == T(row, "id")))),
            ["password_from_backup"] = List(pairs.Where(pair => pair.Theirs is not null && !string.Equals(T(pair.Mine, "password_hash"), T(pair.Theirs, "password_hash"), StringComparison.Ordinal)).Select(pair => pair.Mine)),
            ["two_factor_off_again"] = List(pairs.Where(pair => pair.Theirs is not null && TwoFactor(pair.Mine) && !TwoFactor(pair.Theirs)).Select(pair => pair.Mine)),
            ["two_factor_from_backup"] = List(pairs.Where(pair => pair.Theirs is not null && TwoFactor(pair.Theirs)).Select(pair => pair.Mine)),
        };
    }

    /// <summary>Why the document's accounts cannot replace this instance's, or null: there must be an owner who can sign in.</summary>
    public static string? AccountsProblem(JsonObject payload)
    {
        if (payload["accounts"] is not JsonObject accounts || accounts["users"] is not JsonArray users || accounts["keys"] is not JsonArray)
            return "This backup's secrets part holds no accounts.";
        var owners = users.OfType<JsonObject>().Where(user => user["role"]?.GetValue<string>() == "owner").ToList();
        if (owners.Count != 1) return "The accounts in this backup do not have exactly one owner.";
        return owners[0]["password_hash"]?.GetValue<string>() is { Length: > 0 } || owners[0]["source"]?.GetValue<string>() == "external" ? null
            : "The owner account in this backup has no sign-in (it was being reset when the backup was made).";
    }

    /// <summary>
    /// Replaces accounts.json by the document's accounts (the owner chose "take the accounts from the backup").
    /// Authenticator secrets are encrypted again with this instance's config.key. A start that was interrupted here
    /// repeats it: the second write gives the same accounts (only the session counters are raised once more).
    /// 0.6.1 (audit p5b): what was revoked on this instance does not come back through a backup. A session key in the
    /// document (a backup made before it was left out) is dropped, so the account store makes a new one when it opens
    /// and every earlier session ends, this instance's and the backup's; each account's session counter ends above
    /// both the backup's and this instance's value; a key revoked here stays revoked.
    /// </summary>
    public static void ApplyAccounts(JsonObject payload, string configurationRoot, SettingsSecrets secrets)
    {
        if (AccountsProblem(payload) is { } problem) throw new BackupRefusedException(problem, 409);
        var accounts = (JsonObject)payload["accounts"]!.DeepClone();
        foreach (var user in accounts["users"]!.AsArray().OfType<JsonObject>())
        {
            user.Remove("two_factor_pending");
            if (user["two_factor"] is not JsonObject factor) continue;
            if (factor["secret"]?.GetValue<string>() is { Length: > 0 } secret && user["id"]?.GetValue<string>() is { Length: > 0 } id)
                factor["secret"] = secrets.Protect(TwoFactorName(id), secret);
            else user.Remove("two_factor");
        }
        accounts.Remove("setup_code"); accounts.Remove("reset_applied"); accounts.Remove("session_key");
        // 0.6.2 (GST-2): no guest invite or device token comes out of a backup (0.6.2 writes none; a file made by hand is
        // not trusted either), and the ones of this instance go with the accounts they were made under.
        accounts.Remove("guests");
        static string Id(JsonObject row) => row["id"] is JsonValue value && value.TryGetValue<string>(out var id) ? id : "";
        static long Epoch(JsonObject? row) => row?["session_epoch"] is JsonValue value && value.TryGetValue<long>(out var epoch) ? Math.Clamp(epoch, 0, long.MaxValue / 2) : 0;
        new PrivateDocumentStore(Path.Combine(configurationRoot, "accounts")).Locked("accounts.json", document =>
        {
            JsonObject? live = null;
            try { live = document.Read(4 * 1024 * 1024) is { Length: > 0 } raw ? JsonNode.Parse(raw) as JsonObject : null; }
            catch (JsonException error) { _ = error; } // unreadable accounts are replaced; the new session key ends their sessions
            var liveUsers = (live?["users"] as JsonArray ?? []).OfType<JsonObject>().ToList();
            foreach (var user in accounts["users"]!.AsArray().OfType<JsonObject>())
                user["session_epoch"] = Math.Max(Epoch(user), Epoch(liveUsers.FirstOrDefault(row => Id(row).Length > 0 && Id(row) == Id(user)))) + 1;
            var revoked = (live?["keys"] as JsonArray ?? []).OfType<JsonObject>()
                .Where(row => row["revoked"] is JsonValue value && value.TryGetValue<bool>(out var gone) && gone && Id(row).Length > 0).Select(Id).ToHashSet(StringComparer.Ordinal);
            foreach (var key in accounts["keys"]!.AsArray().OfType<JsonObject>().Where(row => revoked.Contains(Id(row)))) key["revoked"] = true;
            // The automatic admin token of this instance stays: one the owner replaced after the backup was made must
            // not come back. Without a live one the store makes a new token at its next start.
            if (live?["admin_token"] is JsonValue liveToken && liveToken.TryGetValue<string>(out var keep) && keep.Length > 0) accounts["admin_token"] = keep;
            else accounts.Remove("admin_token");
            document.Write(Encoding.UTF8.GetBytes(accounts.ToJsonString(new JsonSerializerOptions { WriteIndented = true })));
            return 0;
        });
    }
}

/// <summary>A read-only view of the first <c>length</c> bytes of a file: the backup itself, without its secrets part.</summary>
internal sealed class LeadingStream(Stream inner, long length) : Stream
{
    public override bool CanRead => true;
    public override bool CanSeek => true;
    public override bool CanWrite => false;
    public override long Length => length;
    public override long Position { get => inner.Position; set => inner.Position = Math.Clamp(value, 0, length); }
    public override int Read(byte[] buffer, int offset, int count) => Read(buffer.AsSpan(offset, count));
    public override int Read(Span<byte> buffer)
    {
        var left = length - inner.Position;
        return left <= 0 ? 0 : inner.Read(buffer[..(int)Math.Min(buffer.Length, left)]);
    }
    public override long Seek(long offset, SeekOrigin origin) =>
        Position = origin switch { SeekOrigin.Begin => offset, SeekOrigin.Current => inner.Position + offset, _ => length + offset };
    public override void Flush() { }
    public override void SetLength(long value) => throw new NotSupportedException();
    public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
    protected override void Dispose(bool disposing) { if (disposing) inner.Dispose(); base.Dispose(disposing); }
}

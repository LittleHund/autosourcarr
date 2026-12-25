using System.Globalization;
using System.IO.Compression;
using System.Net;
using System.Net.Http.Json;
using System.Text;
using System.Text.Json.Nodes;
using AutoSourcarr.Api.Security;
using AutoSourcarr.Core.Accounts;
using AutoSourcarr.Core.Backup;
using AutoSourcarr.Core.Persistence;
using AutoSourcarr.Core.Settings;
using AutoSourcarr.Tests.Api;
using Microsoft.Data.Sqlite;

namespace AutoSourcarr.Tests.Backup;

/// <summary>
/// 0.6.1 (SET-12): backup recovery codes. Done when: a backup restores on a clean instance with its secrets by one
/// recovery code. Also: without a code the secrets stay out, a wrong code changes nothing, any of the eight codes
/// works, new codes wrap the kept backups again (and an interrupted pass is finished), a lock hides the codes but not
/// the backups, only the owner reaches the routes, every action is logged with its user, the owner-recovery route
/// works with a code, and no code or key is in any answer, log or manifest.
/// </summary>
public static class RecoveryCodeTests
{
    internal const string SecretA = "instance-a-suwayomi-password-91c3", SecretB = "instance-b-suwayomi-password-4e7a", ConnectionSecret = "connection-key-a-77e0b1";
    internal const string OwnerPassword = "owner-a-password", OtherPassword = "owner-b-password";

    public static void Register(TestSuite suite)
    {
        // The slow key derivation is the real one, with fewer rounds; one test checks the count a real set is made with.
        BackupSecrets.Iterations = 2000;
        suite.Add("backup recovery codes: a backup restores on an empty second instance with one code (accounts, keys, two-factor, secret settings, the codes); without a code the secrets stay out; settings only keeps this instance's accounts", RoundTrip);
        suite.Add("backup recovery codes: any of the 8 codes opens a backup; a wrong code changes nothing and five of them end the preview; tampered, moved and cut secrets parts fail and the restore goes on without them", CodesAndTampering);
        suite.Add("backup recovery codes: regenerate wraps the kept backups for the new codes without touching the backup itself, old codes stop working for them, a downloaded copy keeps the old ones; an interrupted pass resumes", Regenerate);
        suite.Add("backup recovery codes: a lock blocks view and regenerate but not backups or the code check; nothing readable at rest without config.key; a changed password hides the codes for good; an owner transfer makes new ones", LockAndRest);
        suite.Add("backup recovery codes format: 160-bit codes in groups, PBKDF2 600,000 rounds by default, format 3 without codes and format 4 with them, older backups restore unchanged", Format);
        suite.Add("backup recovery codes routes: owner only (admin, admin token, script key and guest refused), fresh password and two-factor code, every action logged with the user, no code in any other answer or log",
            () => Routes().GetAwaiter().GetResult());
        suite.Add("backup recovery codes restore routes: the owner opens a backup's secrets with a code, a wrong code is counted, only the owner applies it, the next start has the backup's accounts; owner recovery by code resets password and two-factor and is rate-limited",
            () => RestoreRoutes().GetAwaiter().GetResult());
        // 0.6.1 (audit p5b)
        suite.Add("backup recovery codes: the key that signs sessions never travels in a backup and is dropped from one that holds it; restored accounts end every earlier session, a revoked key stays revoked; owner recovery, owner handover and a rotation end all sessions", SessionKeyStays);
        suite.Add("backup recovery codes restore: only the owner arms a restore whose secrets were opened, decided in the store; an unreadable stage is refused and counts as opened, never as no wrong codes", ArmOwnerOnly);
        suite.Add("backup recovery codes: codes replaced again during the re-wrap pass keep every kept backup openable; replaced sets are forgotten only by id and only while the set wrapped for is current", RegenerateDuringRewrap);
        SecurityRead40.Register(suite);
        SecurityRead41.Register(suite);
        SecurityRead42.Register(suite);
        suite.Add("backup recovery codes restore: a restore that brings only secret settings installs no codes; a re-wrapped backup restored with a new code does not bring the replaced codes back", CodesNotBroughtBack);
    }

    // ---- fixtures --------------------------------------------------------------------------------------------

    internal sealed record Instance(string Data, string Config, SqliteDatabase Database, InstanceBackupStore Store) : IDisposable
    {
        public void Dispose() => Database.Dispose();
    }

    internal static Instance Make(Sandbox temp, string name, string secret, bool populated, bool connection = false)
    {
        var data = Path.Combine(temp.Path, name + "-data"); var config = Path.Combine(temp.Path, name + "-config");
        var database = populated ? BackupTests.Populated(data) : BackupTests.Clean(data);
        BackupTests.WriteConfig(config, populated ? "en,ja" : "de", secret, connection);
        return new(data, config, database, new InstanceBackupStore(data, config, database, "0.6.1-test"));
    }

    private static string Text(byte[] raw) => Encoding.Latin1.GetString(raw);

    internal static byte[] AccountsFile(string config) => File.ReadAllBytes(Path.Combine(config, "accounts", "accounts.json"));

    internal static string TotpNow(string secret, int ahead = 0) =>
        Totp.Code(Totp.FromBase32(secret)!, Totp.Step(DateTimeOffset.UtcNow.ToUnixTimeSeconds()) + ahead);

    /// <summary>Stages, optionally opens the secrets, arms and applies as the next start does.</summary>
    private static readonly string[] Ticked = ["settings.MAIN_SUWAYOMI_PASSWORD"];

    /// <param name="tick">0.6.1 (audit s40): the owner ticked the secret that differs from this instance's (else it stays).</param>
    private static JsonObject Restore(Instance target, byte[] backup, string? code, bool takeAccounts, bool tick = true)
    {
        var preview = target.Store.Stage(backup, null, "upload");
        var stage = preview["stage_id"]!.GetValue<string>(); var token = preview["preview_token"]!.GetValue<string>();
        if (code is not null) target.Store.UnlockSecrets(stage, token, code, takeAccounts);
        target.Store.Arm(stage, token, () => true, tick ? Ticked : []);
        SqliteConnection.ClearAllPools();
        return target.Store.ApplyAtStart()!;
    }

    // ---- done when -------------------------------------------------------------------------------------------

    private static void RoundTrip()
    {
        using var temp = new Sandbox();
        using var a = Make(temp, "a", SecretA, populated: true, connection: true);
        var accountsA = new AccountStore(a.Config);
        var owner = accountsA.CreateOwner("owner", OwnerPassword);
        accountsA.CreateUser("helper", "helper-password", Role.Admin);
        accountsA.CreateUser("visitor", "visitor-password", Role.Guest);
        var reader = accountsA.CreateKey("phone", "reader", Role.Reader).Secret;
        var script = accountsA.CreateKey("cron", "script", Role.Admin).Secret;
        var (totp, _) = accountsA.BeginTwoFactor(owner.Id, OwnerPassword);
        accountsA.ConfirmTwoFactor(owner.Id, TotpNow(totp));
        var adminToken = accountsA.AutomaticAdminToken;

        // Without codes: exactly the format 3 file, and it says that the secrets are not in it.
        var plain = a.Store.Create("manual", "before codes");
        Check.True(!plain.Secrets && plain.FormatVersion == InstanceBackupStore.PlainFormatVersion, "no secrets part without codes");
        Check.True(BackupSecrets.Read(a.Store.FilePath(plain.Id)).Part is null, "no trailer without codes");

        var codes = a.Store.Codes.Generate();
        Check.Equal(8, codes.Count);
        var summary = a.Store.Create("manual", "with codes");
        Check.True(summary.Secrets && summary.SecretsSet == a.Store.Codes.Current()!.Id && summary.FormatVersion == 4, "the backup carries the secrets part");
        var raw = File.ReadAllBytes(a.Store.FilePath(summary.Id));
        // The whole file as it is, and what its archive holds once unpacked.
        var text = Text(raw) + Text(BackupTests.Unzipped(raw[..(int)BackupSecrets.Read(a.Store.FilePath(summary.Id)).Length]));
        var hash = JsonNode.Parse(AccountsFile(a.Config))!["users"]![0]!["password_hash"]!.GetValue<string>();
        foreach (var forbidden in new[] { SecretA, ConnectionSecret, hash, adminToken, totp, "enc:v1:", File.ReadAllText(Path.Combine(a.Config, "config.key")).Trim() }
            .Concat(codes).Concat(codes.Select(code => code.Replace("-", "", StringComparison.Ordinal)))
            .Concat(a.Store.Codes.Current()!.Keys.Select(Convert.ToBase64String)))
            Check.True(!text.Contains(forbidden, StringComparison.Ordinal), "nothing secret is readable in the backup file: " + forbidden[..6]);
        JsonObject manifest;
        using (var zip = new ZipArchive(new MemoryStream(raw[..(int)BackupSecrets.Read(a.Store.FilePath(summary.Id)).Length])))
            manifest = JsonNode.Parse(zip.GetEntry("manifest.json")!.Open())!.AsObject();
        Check.True(manifest["format_version"]!.GetValue<int>() == 4 && manifest["secrets"]!["codes"]!.GetValue<string>() == summary.SecretsSet, "the manifest names the part");
        Check.True(!manifest["always_excluded"]!.AsArray().Any(node => node!.GetValue<string>().StartsWith("accounts", StringComparison.Ordinal)), "accounts are no longer listed as excluded");
        Check.True(manifest["not_included"]!.AsArray().Any(node => node!.GetValue<string>() == "settings.MAIN_SUWAYOMI_PASSWORD"), "the plain settings still leave the secret out");

        // (1) Without a code: as before. This instance's accounts and secrets stay.
        using (var c = Make(temp, "c", SecretB, populated: false))
        {
            new AccountStore(c.Config).CreateOwner("local-owner", OtherPassword);
            var before = AccountsFile(c.Config);
            var preview = c.Store.Stage(raw, null, "upload");
            Check.True(preview["secrets"]!["present"]!.GetValue<bool>() && !preview["secrets"]!["unlocked"]!.GetValue<bool>() && !preview["secrets"]!["this_instance"]!.GetValue<bool>(), "the preview offers the code");
            c.Store.Arm(preview["stage_id"]!.GetValue<string>(), preview["preview_token"]!.GetValue<string>());
            SqliteConnection.ClearAllPools();
            var result = c.Store.ApplyAtStart()!;
            Check.True(result["status"]!.GetValue<string>() == "restored" && result["secrets"] is null && result["message"]!.GetValue<string>().Contains("were kept", StringComparison.Ordinal), result.ToJsonString());
            Check.True(before.SequenceEqual(AccountsFile(c.Config)), "accounts untouched without a code");
            Check.Equal(SecretB, new ConfigStore(c.Config).Load().Settings["MAIN_SUWAYOMI_PASSWORD"]);
            Check.True(new ConfigStore(c.Config).ReadDocument()!.Connections!.Single().Secrets.Count == 0 && !c.Store.Codes.Available, "no secret and no codes arrived");
            foreach (var table in BackupTests.Compared) Check.Equal(BackupTests.Dump(a.Database.Paths.Catalog, table), BackupTests.Dump(c.Database.Paths.Catalog, table));
        }

        // (2) With one code and "take the accounts": the empty instance has everything.
        using (var b = Make(temp, "b", SecretB, populated: false))
        {
            new AccountStore(b.Config).CreateOwner("local-owner", OtherPassword);
            var keyB = File.ReadAllBytes(Path.Combine(b.Config, "config.key"));
            var result = Restore(b, raw, codes[3].ToLowerInvariant().Replace("-", " ", StringComparison.Ordinal), takeAccounts: true);
            Check.True(result["status"]!.GetValue<string>() == "restored" && result["secrets"]!["accounts"]!.GetValue<bool>() && result["secrets"]!["recovery_codes_taken"]!.GetValue<bool>(), result.ToJsonString());
            Check.True(keyB.SequenceEqual(File.ReadAllBytes(Path.Combine(b.Config, "config.key"))), "config.key of the new machine is its own");
            var accountsB = new AccountStore(b.Config);
            Check.True(accountsB.Accounts().Select(account => account.Name).Order(StringComparer.Ordinal).SequenceEqual(new[] { "helper", "owner", "visitor" }), "the accounts of the backup");
            Check.True(accountsB.VerifyPassword("owner", OwnerPassword) is { Role: Role.Owner, TwoFactor: true } && accountsB.VerifyPassword("local-owner", OtherPassword) is null, "the owner signs in with the old password");
            Check.Equal(SecondFactor.Code, accountsB.VerifySecondFactor(owner.Id, TotpNow(totp, 1)));
            Check.True(accountsB.FindKey(reader) is { Kind: "reader" } && accountsB.FindKey(script) is { Kind: "script" } && accountsB.AutomaticAdminToken is { Length: > 0 } tokenB && tokenB != adminToken,
                "the keys come; the automatic admin token stays this instance's own (one replaced after the backup must not return)");
            Check.True(!Text(AccountsFile(b.Config)).Contains(totp, StringComparison.Ordinal), "the authenticator secret is encrypted again");
            Check.Equal(SecretA, new ConfigStore(b.Config).Load().Settings["MAIN_SUWAYOMI_PASSWORD"]);
            var connection = new ConfigStore(b.Config).ReadDocument()!.Connections!.Single();
            Check.Equal(ConnectionSecret, SettingsSecrets.Open(b.Config, create: false).Unprotect("connections.c1.api_key", connection.Secrets["api_key"]));
            Check.True(b.Store.Codes.Verify(codes[0]) && b.Store.Codes.View().SequenceEqual(codes), "the new machine keeps the codes the owner holds");
            Check.True(!Directory.EnumerateFiles(b.Store.Root, "secrets.*", SearchOption.AllDirectories).Any(), "nothing of the opened secrets is left behind");
            foreach (var table in BackupTests.Compared) Check.Equal(BackupTests.Dump(a.Database.Paths.Catalog, table), BackupTests.Dump(b.Database.Paths.Catalog, table));
            // Its own backups carry the secrets from now on, for the same codes.
            Check.True(b.Store.List().First(row => row.Kind == "pre-restore").Secrets == false && b.Store.Create("manual").SecretsSet == summary.SecretsSet, "later backups use the adopted codes");
        }

        // (3) With a code but without the accounts: secret settings come back, the people stay.
        using (var d = Make(temp, "d", SecretB, populated: false))
        {
            new AccountStore(d.Config).CreateOwner("local-owner", OtherPassword);
            var before = AccountsFile(d.Config);
            var result = Restore(d, raw, codes[7], takeAccounts: false);
            Check.True(!result["secrets"]!["accounts"]!.GetValue<bool>() && result["secrets"]!["secret_settings"]!.GetValue<int>() == 2, result.ToJsonString());
            Check.True(before.SequenceEqual(AccountsFile(d.Config)), "accounts stay");
            Check.Equal(SecretA, new ConfigStore(d.Config).Load().Settings["MAIN_SUWAYOMI_PASSWORD"]);
        }
    }

    private static void CodesAndTampering()
    {
        using var temp = new Sandbox();
        using var a = Make(temp, "a", SecretA, populated: true);
        new AccountStore(a.Config).CreateOwner("owner", OwnerPassword);
        var codes = a.Store.Codes.Generate();
        var raw = File.ReadAllBytes(a.Store.FilePath(a.Store.Create("manual").Id));
        var (length, partBytes) = BackupSecrets.Read(a.Store.FilePath(a.Store.List()[0].Id));
        var part = BackupSecrets.Parse(partBytes!);
        foreach (var code in codes) Check.True(BackupSecrets.Open(part, code) is { Length: > 0 }, "every code opens the part");
        Check.True(BackupSecrets.Open(part, BackupSecrets.NewCode()) is null && BackupSecrets.Open(part, "not a code") is null && BackupSecrets.Open(part, null) is null, "another code does not");

        using var b = Make(temp, "b", SecretB, populated: false);
        new AccountStore(b.Config).CreateOwner("local-owner", OtherPassword);
        var accounts = AccountsFile(b.Config); var config = File.ReadAllBytes(Path.Combine(b.Config, "config.json"));
        var preview = b.Store.Stage(raw, null, "upload");
        var stage = preview["stage_id"]!.GetValue<string>(); var token = preview["preview_token"]!.GetValue<string>();
        Check.Throws<BackupRefusedException>(() => b.Store.UnlockSecrets(stage, "wrong-token", codes[0], true));
        for (var attempt = 1; attempt <= InstanceBackupStore.SecretAttempts; attempt++)
        {
            var refused = Check.Throws<BackupRefusedException>(() => b.Store.UnlockSecrets(stage, token, BackupSecrets.NewCode(), true));
            Check.True(refused.Status == 400 && refused.Message.Contains("Nothing was changed", StringComparison.Ordinal), refused.Message);
        }
        Check.True(!b.Store.StagedSecretsOpen(stage) && !File.Exists(Path.Combine(b.Store.Staged, stage, "secrets.open")), "a wrong code opens nothing");
        Check.Equal(429, Check.Throws<BackupRefusedException>(() => b.Store.UnlockSecrets(stage, token, codes[0], true)).Status);
        Check.True(accounts.SequenceEqual(AccountsFile(b.Config)) && config.SequenceEqual(File.ReadAllBytes(Path.Combine(b.Config, "config.json"))), "wrong codes changed nothing");
        // A new preview counts again, and the right code works.
        preview = b.Store.Stage(raw, null, "upload");
        var opened = b.Store.UnlockSecrets(preview["stage_id"]!.GetValue<string>(), preview["preview_token"]!.GetValue<string>(), codes[5], false);
        Check.True(opened["unlocked"]!.GetValue<bool>() && opened["accounts"]!.GetValue<int>() == 1 && opened["owner"]!.GetValue<string>() == "owner"
            && opened["secret_settings"]!.AsArray().Single()!.GetValue<string>() == "settings.MAIN_SUWAYOMI_PASSWORD", opened.ToJsonString());
        Check.True(!opened.ToJsonString().Contains(SecretA, StringComparison.Ordinal) && b.Store.StagedSecretsOpen(preview["stage_id"]!.GetValue<string>()), "names only");
        Check.True(!Text(File.ReadAllBytes(Path.Combine(b.Store.Staged, preview["stage_id"]!.GetValue<string>(), "secrets.open"))).Contains(SecretA, StringComparison.Ordinal), "the opened secrets wait encrypted");
        // Cancelling the armed restore drops what was opened for it.
        b.Store.Arm(preview["stage_id"]!.GetValue<string>(), preview["preview_token"]!.GetValue<string>(), callerIsOwner: true);
        Check.True(b.Store.PendingRestore()!["secrets"]!["take_accounts"]!.GetValue<bool>() == false && b.Store.Disarm()
            && !File.Exists(Path.Combine(b.Store.Staged, preview["stage_id"]!.GetValue<string>(), "secrets.open")), "cancelled: nothing opened is kept");

        // Tampering: one changed byte anywhere in the part makes every code fail, and nothing is restored from it.
        JsonObject Opens(byte[] file, out BackupRefusedException? error)
        {
            error = null;
            var staged = b.Store.Stage(file, null, "upload");
            if (staged["secrets"]!["present"]!.GetValue<bool>())
                error = Check.Throws<BackupRefusedException>(() => b.Store.UnlockSecrets(staged["stage_id"]!.GetValue<string>(), staged["preview_token"]!.GetValue<string>(), codes[0], true));
            return staged["secrets"]!.AsObject();
        }
        var headerLength = (int)System.Buffers.Binary.BinaryPrimitives.ReadUInt32BigEndian(partBytes);
        foreach (var offset in new[] { 4 + headerLength - 3, partBytes!.Length - 1, partBytes.Length - 40, 4 + headerLength + 4 + 60 })
        {
            var changed = (byte[])raw.Clone();
            changed[length + offset] ^= 0x01;
            var secrets = Opens(changed, out var error);
            Check.True(error is not null ? error.Status == 400 : !secrets["present"]!.GetValue<bool>(), "a changed byte at " + offset + " fails: " + secrets.ToJsonString());
        }
        // A part cut off, with a manifest that names it: the preview says so and the restore goes on without secrets.
        var cut = Opens(raw[..(int)length], out _);
        Check.True(!cut["present"]!.GetValue<bool>() && cut["message"]!.GetValue<string>().Contains("missing", StringComparison.Ordinal), cut.ToJsonString());
        // The part of another backup of the same instance does not fit this one.
        var other = File.ReadAllBytes(a.Store.FilePath(a.Store.Create("manual").Id));
        var foreign = BackupSecrets.Read(a.Store.FilePath(a.Store.List()[0].Id));
        var moved = Path.Combine(temp.Path, "moved.ascbackup");
        File.WriteAllBytes(moved, raw[..(int)length]);
        BackupSecrets.Write(moved, length, foreign.Part!);
        var mixed = Opens(File.ReadAllBytes(moved), out _);
        Check.True(!mixed["present"]!.GetValue<bool>() && mixed["message"]!.GetValue<string>().Contains("another backup", StringComparison.Ordinal) && other.Length > 0, mixed.ToJsonString());
        // The last of these stays staged without a part: arming restores as before.
        var last = b.Store.Stage(File.ReadAllBytes(moved), null, "upload");
        b.Store.Arm(last["stage_id"]!.GetValue<string>(), last["preview_token"]!.GetValue<string>());
        SqliteConnection.ClearAllPools();
        Check.True(b.Store.ApplyAtStart()!["status"]!.GetValue<string>() == "restored" && accounts.SequenceEqual(AccountsFile(b.Config)), "restored without secrets");
    }

    private static void Regenerate()
    {
        using var temp = new Sandbox();
        using var a = Make(temp, "a", SecretA, populated: true);
        new AccountStore(a.Config).CreateOwner("owner", OwnerPassword);
        var old = a.Store.Codes.Generate();
        var first = a.Store.Create("manual").Id;
        var second = a.Store.Create("scheduled", "Scheduled backup").Id;
        var locked = a.Store.Create("manual", passphrase: "correct horse battery staple").Id;
        var none = Path.Combine(a.Store.Root, first + InstanceBackupStore.Extension);
        var downloaded = File.ReadAllBytes(none);
        var bodies = new[] { first, second, locked }.ToDictionary(id => id, id =>
        {
            var path = a.Store.FilePath(id);
            return Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(File.ReadAllBytes(path)[..(int)BackupSecrets.Read(path).Length]));
        });
        Check.True(a.Store.List().All(row => row.Secrets), "scheduled and password-protected backups carry the secrets too");

        // The pass is stopped after the first backup's new part was noted (as a kill would).
        var reached = 0;
        CrashPoints.Hook = point => { if (point == "rewrap:noted" && ++reached == 2) throw new SimulatedCrash(point); };
        string[] fresh;
        try { Check.Throws<SimulatedCrash>(() => a.Store.Codes.RegenerateCodes()); }
        finally { CrashPoints.Hook = null; }
        var current = a.Store.Codes.Current()!;
        Check.True(a.Store.Codes.Status()["rewrap_pending"]!.GetValue<bool>() && Directory.EnumerateFiles(a.Store.Root, "*.rewrap").Count() == 1
            && a.Store.List().Count(row => row.SecretsSet == current.Id) == 1, "one wrapped, one noted, one waiting");
        fresh = a.Store.Codes.View().ToArray();
        Check.True(!fresh.Intersect(old).Any(), "new codes");

        // The next start finishes it.
        using (var again = new SqliteDatabase(new AutoSourcarrSettings { DataDir = a.Data }))
        {
            var store = new InstanceBackupStore(a.Data, a.Config, again, "0.6.1-test");
            Check.True(store.List().All(row => row.SecretsSet == current.Id) && !Directory.EnumerateFiles(store.Root, "*.rewrap").Any() && !store.Codes.Status()["rewrap_pending"]!.GetValue<bool>(), "resumed");
            Check.Equal(0, store.Codes.Previous().Count);
            foreach (var id in new[] { first, second, locked })
            {
                var path = store.FilePath(id);
                var (length, part) = BackupSecrets.Read(path);
                Check.Equal(bodies[id], Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(File.ReadAllBytes(path)[..(int)length])));
                var parsed = BackupSecrets.Parse(part!);
                Check.True(BackupSecrets.Open(parsed, fresh[2]) is not null && BackupSecrets.Open(parsed, old[2]) is null, "kept backup " + id[..6] + ": new codes open it, old ones do not");
            }
            // The kept, password-protected backup still restores with its passphrase and a new code.
            var preview = store.StageSaved(locked, "correct horse battery staple");
            Check.True(preview["secrets"]!["present"]!.GetValue<bool>() && preview["secrets"]!["this_instance"]!.GetValue<bool>(), preview["secrets"]!.ToJsonString());
            Check.True(store.UnlockSecrets(preview["stage_id"]!.GetValue<string>(), preview["preview_token"]!.GetValue<string>(), fresh[0], false)["unlocked"]!.GetValue<bool>());
            Check.True(!store.Codes.Verify(old[0]) && store.Codes.Verify(fresh[0]), "the code check follows the new codes");
        }
        // A copy downloaded before still needs the old codes.
        var copy = Path.Combine(temp.Path, "copy.ascbackup");
        File.WriteAllBytes(copy, downloaded);
        var earlier = BackupSecrets.Parse(BackupSecrets.Read(copy).Part!);
        Check.True(BackupSecrets.Open(earlier, old[0]) is not null && BackupSecrets.Open(earlier, fresh[0]) is null, "the earlier download keeps the old codes");

        // A write that was cut in the middle of the file's end is repaired from its note.
        var codesAgain = a.Store.Codes.RegenerateCodes();
        var third = a.Store.FilePath(first);
        var (bodyLength, wrapped) = BackupSecrets.Read(third);
        File.WriteAllText(Path.Combine(a.Store.Root, first + ".rewrap"), new JsonObject { ["length"] = bodyLength, ["set"] = a.Store.Codes.Current()!.Id, ["part"] = Convert.ToBase64String(wrapped!) }.ToJsonString());
        using (var stream = new FileStream(third, FileMode.Open, FileAccess.Write)) stream.SetLength(bodyLength + wrapped!.Length / 2);
        Check.True(BackupSecrets.Read(third).Part is null, "the cut file has no readable part");
        a.Store.RewrapKept();
        Check.True(BackupSecrets.Open(BackupSecrets.Parse(BackupSecrets.Read(third).Part!), codesAgain[1]) is not null && !File.Exists(Path.Combine(a.Store.Root, first + ".rewrap")), "repaired from the note");
        // Deleting a backup removes its note too; regenerating twice in a row keeps every kept backup openable.
        var twice = a.Store.Codes.RegenerateCodes();
        Check.True(a.Store.List().All(row => BackupSecrets.Open(BackupSecrets.Parse(BackupSecrets.Read(a.Store.FilePath(row.Id)).Part!), twice[4]) is not null), "after two more sets");
    }

    private static void LockAndRest()
    {
        using var temp = new Sandbox();
        using var a = Make(temp, "a", SecretA, populated: true);
        var accounts = new AccountStore(a.Config);
        accounts.CreateOwner("owner", OwnerPassword);
        var codes = a.Store.Codes.Generate();
        Check.Equal(409, Check.Throws<BackupRefusedException>(() => a.Store.Codes.Generate()).Status);
        var file = Path.Combine(a.Config, "accounts", "recovery-codes.json");
        string AtRest() => File.ReadAllText(file);
        void NothingReadable(string when)
        {
            foreach (var secret in codes.Concat(codes.Select(code => code.Replace("-", "", StringComparison.Ordinal))).Concat(a.Store.Codes.Current()!.Keys.Select(Convert.ToBase64String)))
                Check.True(!AtRest().Contains(secret, StringComparison.Ordinal), "recovery-codes.json holds no code and no key (" + when + ")");
        }
        NothingReadable("unlocked");
        Check.True(a.Store.Codes.View().SequenceEqual(codes) && a.Store.Codes.Status() is { } status && status["viewable"]!.GetValue<bool>() && !status["locked"]!.GetValue<bool>()
            && !status.ToJsonString().Contains(codes[0], StringComparison.Ordinal), "viewable; the status holds no code");

        a.Store.Codes.Lock(OwnerPassword);
        NothingReadable("locked");
        Check.Equal(409, Check.Throws<BackupRefusedException>(() => a.Store.Codes.View()).Status);
        Check.Equal(409, Check.Throws<BackupRefusedException>(() => a.Store.Codes.RegenerateCodes()).Status);
        Check.Equal(409, Check.Throws<BackupRefusedException>(() => a.Store.Codes.Lock(OwnerPassword)).Status);
        Check.True(a.Store.Codes.Status()["locked"]!.GetValue<bool>() && !a.Store.Codes.Status()["viewable"]!.GetValue<bool>() && a.Store.Codes.Verify(codes[1]), "locked; a code is still checked");
        var whileLocked = a.Store.Create("manual");
        Check.True(whileLocked.Secrets && BackupSecrets.Open(BackupSecrets.Parse(BackupSecrets.Read(a.Store.FilePath(whileLocked.Id)).Part!), codes[6]) is not null, "backups are still made, for the same codes");
        // Locked, even config.key does not give the codes: they are encrypted under the owner's password as well.
        var inner = SettingsSecrets.Open(a.Config, create: false).Unprotect("recovery_codes.codes", JsonNode.Parse(AtRest())!["codes"]!.GetValue<string>());
        Check.True(!codes.Any(code => inner.Contains(code, StringComparison.Ordinal)) && inner.Contains("locked", StringComparison.Ordinal), "locked codes need the password");
        Check.True(a.Store.Codes.Unlock(OwnerPassword) && a.Store.Codes.View().SequenceEqual(codes), "unlocked with the password");
        Check.Equal(409, Check.Throws<BackupRefusedException>(() => a.Store.Codes.Unlock(OwnerPassword)).Status);

        // Locked without a password (an owner the sign-in portal vouches for): a flag, and the same refusals.
        a.Store.Codes.Lock(null);
        Check.Throws<BackupRefusedException>(() => a.Store.Codes.View());
        Check.True(a.Store.Codes.Unlock(null) && a.Store.Codes.View().SequenceEqual(codes), "flag lock");

        // The password changed while locked: the codes stay hidden for good, still work, and new ones can be made.
        a.Store.Codes.Lock(OwnerPassword);
        Check.True(!a.Store.Codes.Unlock("another-password"), "not shown again");
        Check.True(Check.Throws<BackupRefusedException>(() => a.Store.Codes.View()).Message.Contains("no longer be shown", StringComparison.Ordinal) && a.Store.Codes.Verify(codes[0])
            && !a.Store.Codes.Status()["viewable"]!.GetValue<bool>(), "hidden, but valid");

        // AUTH-9: after an owner transfer the codes are replaced even when they were locked, and the kept backup follows.
        a.Store.Codes.Lock(OwnerPassword);
        ((IInstanceRecoveryCodes)a.Store.Codes).Regenerate("owner transfer");
        var replaced = a.Store.Codes.View();
        Check.True(!replaced.Intersect(codes).Any() && !a.Store.Codes.Verify(codes[0]) && a.Store.Codes.Verify(replaced[0]) && !a.Store.Codes.Status()["locked"]!.GetValue<bool>(), "new, unlocked codes");
        Check.True(BackupSecrets.Open(BackupSecrets.Parse(BackupSecrets.Read(a.Store.FilePath(whileLocked.Id)).Part!), replaced[3]) is not null, "the kept backup opens with the new owner's codes");

        // Another config.key (the data folder copied without it): codes exist, but nothing can be read or made with them.
        var keyFile = Path.Combine(a.Config, "config.key");
        var key = File.ReadAllBytes(keyFile);
        File.WriteAllText(keyFile, Convert.ToBase64String(System.Security.Cryptography.RandomNumberGenerator.GetBytes(32)) + "\n");
        Check.True(a.Store.Codes.Available && a.Store.Codes.Current() is null && !a.Store.Codes.Verify(replaced[0]), "unreadable with another key");
        Check.Throws<BackupRefusedException>(() => a.Store.Codes.View());
        File.WriteAllBytes(keyFile, key);
        Check.True(a.Store.Codes.Verify(replaced[0]), "readable again with its key");
    }

    private static void Format()
    {
        var code = BackupSecrets.NewCode();
        Check.True(code.Length == 39 && code.Split('-').Length == 8 && code.Split('-').All(group => group.Length == 4) && Totp.FromBase32(code)!.Length == 20, "eight groups of four, 160 bits: " + code.Length);
        Check.True(BackupSecrets.Normalize(code.ToLowerInvariant().Replace('-', ' ')) == code.Replace("-", "", StringComparison.Ordinal) && BackupSecrets.Normalize(code[..^1]) is null
            && BackupSecrets.Normalize("0000-0000-0000-0000-0000-0000-0000-0000") is null, "typed forms");
        Check.True(Enumerable.Range(0, 50).Select(_ => BackupSecrets.NewCode()).Distinct().Count() == 50, "random");
        Check.Equal(600_000, BackupSecrets.DefaultIterations);
        var before = BackupSecrets.Iterations;
        try
        {
            BackupSecrets.Iterations = BackupSecrets.DefaultIterations;
            var set = BackupSecrets.NewSet([code]);
            Check.True(set.Iterations == 600_000 && set.Salt.Length == 16 && set.Keys.Single().Length == 32, "the real set");
            var sealedPart = BackupSecrets.Seal("{\"format\":1}"u8.ToArray(), set, new string('a', 64), "2026-12-24T00:00:00Z");
            var part = BackupSecrets.Parse(sealedPart);
            Check.True(part.Slots["iterations"]!.GetValue<int>() == 600_000 && Encoding.UTF8.GetString(BackupSecrets.Open(part, code)!) == "{\"format\":1}", "a part made and opened with the real round count");
            // Two parts for the same document share nothing: fresh data key, nonce and salts each time.
            var twice = BackupSecrets.Parse(BackupSecrets.Seal("{\"format\":1}"u8.ToArray(), set, new string('a', 64), "2026-12-24T00:00:00Z"));
            Check.True(!part.Sealed.SequenceEqual(twice.Sealed) && part.Slots["backup_salt"]!.GetValue<string>() != twice.Slots["backup_salt"]!.GetValue<string>()
                && part.Slots["keys"]![0]!["wrapped"]!.GetValue<string>() != twice.Slots["keys"]![0]!["wrapped"]!.GetValue<string>(), "fresh randomness per backup");
        }
        finally { BackupSecrets.Iterations = before; }
        // A newer part version is refused in plain words; a newer backup format too.
        var newer = BackupSecrets.Seal([1], BackupSecrets.NewSet([code]), "x", "now");
        var header = Encoding.UTF8.GetString(newer, 4, (int)System.Buffers.Binary.BinaryPrimitives.ReadUInt32BigEndian(newer));
        var changed = Encoding.UTF8.GetBytes(header.Replace("\"version\":1", "\"version\":2", StringComparison.Ordinal));
        Check.True(Check.Throws<BackupRefusedException>(() => BackupSecrets.Parse([.. newer[..4], .. changed, .. newer[(4 + changed.Length)..]])).Message.Contains("version 2", StringComparison.Ordinal));
        Check.True(InstanceBackupStore.FormatVersion == 4 && InstanceBackupStore.PlainFormatVersion == 3 && AutoSourcarr.Core.Compatibility.CompatibilityList.Current.BackupFormat == 4, "format numbers");
        var manifest = new JsonObject { ["format"] = InstanceBackupStore.FormatName, ["format_version"] = 5, ["min_reader_version"] = 3, ["app_version"] = "0.7.0", ["contents"] = new JsonArray(), ["schema"] = new JsonObject() };
        Check.True(Check.Throws<BackupRefusedException>(() => InstanceBackupStore.CheckManifest(manifest)).Message.StartsWith("Version mismatch: version 0.7.0 required", StringComparison.Ordinal));
        manifest["format_version"] = 3; InstanceBackupStore.CheckManifest(manifest);
        manifest["format_version"] = 4; InstanceBackupStore.CheckManifest(manifest);
    }

    // ---- routes ----------------------------------------------------------------------------------------------

    private static readonly (string Method, string Path)[] RouteList =
    [
        ("GET", "/api/v1/recovery-codes"), ("POST", "/api/v1/recovery-codes/generate"), ("POST", "/api/v1/recovery-codes/view"), ("POST", "/api/v1/recovery-codes/regenerate"),
        ("POST", "/api/v1/recovery-codes/lock"), ("POST", "/api/v1/recovery-codes/unlock"), ("POST", "/api/v1/recovery-codes/restore-unlock"),
    ];

    private static HttpClient WithKey(Phase11WiringTests.App app, string key)
    {
        var client = app.Client();
        client.DefaultRequestHeaders.TryAddWithoutValidation("X-Api-Key", key);
        return client;
    }

    private static List<(string Kind, string Actor, string Name, string Reason)> Decisions(string data)
    {
        using var connection = new SqliteConnection(new SqliteConnectionStringBuilder { DataSource = Path.Combine(data, "catalog.sqlite"), Mode = SqliteOpenMode.ReadOnly, Pooling = false }.ToString());
        connection.Open();
        using var command = connection.CreateCommand();
        command.CommandText = "SELECT kind, actor_kind, actor_name, reason FROM decision_log WHERE kind LIKE 'recovery-codes.%' ORDER BY id";
        using var reader = command.ExecuteReader();
        var rows = new List<(string, string, string, string)>();
        while (reader.Read()) rows.Add((reader.GetString(0), reader.GetString(1), reader.GetString(2), reader.GetString(3)));
        return rows;
    }

    internal static string[] CodesOf(JsonObject answer) => answer["codes"]!.AsArray().Select(node => node!.GetValue<string>()).ToArray();

    private static async Task Routes()
    {
        using var temp = new Sandbox();
        var settings = BackupTests.Settings(temp) with { AuthMethod = "forms" };
        var app = await BackupTests.StartAsync(temp, settings);
        try
        {
            var access = app.Runtime.Access!;
            var accounts = access.Accounts;
            var owner = accounts.CreateOwner("owner", OwnerPassword);
            var helper = accounts.CreateUser("helper", "helper-password", Role.Admin);
            var guest = accounts.CreateUser("visitor", "visitor-password", Role.Guest);
            var script = accounts.CreateKey("cron", "script", Role.Admin).Secret;
            using var anonymous = app.Client();
            using var ownerClient = app.Client(session: accounts.IssueSession(owner.Id));
            var refusedClients = new (string Who, HttpClient Client)[]
            {
                ("admin account", app.Client(session: accounts.IssueSession(helper.Id))), ("admin token", app.Client(Phase11WiringTests.AdminToken)),
                ("script key", WithKey(app, script)), ("guest", app.Client(session: accounts.IssueSession(guest.Id))),
            };
            foreach (var (method, path) in RouteList)
            {
                Check.True(AccessPolicy.Required(method, path) == AccessLevel.Owner && AccessPolicy.Required(method, path + "/") == AccessLevel.Owner, "owner level: " + path);
                HttpRequestMessage Request() => new(new HttpMethod(method), path) { Content = method == "POST" ? JsonContent.Create(new { password = OwnerPassword, confirm = true }) : null };
                using (var response = await anonymous.SendAsync(Request())) Check.Equal(HttpStatusCode.Unauthorized, response.StatusCode);
                foreach (var (who, client) in refusedClients)
                    using (var response = await client.SendAsync(Request())) Check.True(response.StatusCode == HttpStatusCode.Forbidden, who + " refused on " + path + ": " + (int)response.StatusCode);
            }
            Check.True(!access.RecoveryCodes!.Available, "the refused calls made nothing");

            // Before codes exist: backups say that secrets are left out, and owner recovery is not offered.
            var status = await BackupTests.Json(await ownerClient.GetAsync("/api/v1/recovery-codes"), HttpStatusCode.OK);
            Check.True(!status["exists"]!.GetValue<bool>() && status["password_required"]!.GetValue<bool>() && !status["two_factor"]!.GetValue<bool>(), status.ToJsonString());
            var list = await BackupTests.Json(await ownerClient.GetAsync("/api/v1/backups"), HttpStatusCode.OK);
            Check.True(!list["secrets"]!["included"]!.GetValue<bool>() && list["always_excluded"]!.AsArray().Count == InstanceBackupStore.AlwaysExcluded.Length, "secrets excluded without codes");
            Check.True(list["secrets"]!["can_manage"]!.GetValue<bool>() && !(await BackupTests.Json(await refusedClients[0].Client.GetAsync("/api/v1/backups"), HttpStatusCode.OK))["secrets"]!["can_manage"]!.GetValue<bool>()
                && !(await BackupTests.Json(await refusedClients[1].Client.GetAsync("/api/v1/backups"), HttpStatusCode.OK))["secrets"]!["can_manage"]!.GetValue<bool>(), "only the owner is told to manage the codes");
            Check.True(!(await BackupTests.Json(await anonymous.GetAsync("/api/v1/auth/status"), HttpStatusCode.OK))["owner_recovery"]!.GetValue<bool>());
            Check.Equal(HttpStatusCode.Conflict, (await anonymous.PostAsJsonAsync("/api/v1/auth/owner-recovery", new { recovery_code = BackupSecrets.NewCode(), password = "recovered-password" })).StatusCode);
            foreach (var path in new[] { "view", "regenerate", "lock", "unlock" })
                Check.True((await ownerClient.PostAsJsonAsync("/api/v1/recovery-codes/" + path, new { password = OwnerPassword, confirm = true })).StatusCode == HttpStatusCode.Conflict, path + " without codes");

            // Generate: the fresh password first.
            Check.Equal(HttpStatusCode.BadRequest, (await ownerClient.PostAsJsonAsync("/api/v1/recovery-codes/generate", new { password = "wrong-password" })).StatusCode);
            Check.Equal(HttpStatusCode.BadRequest, (await ownerClient.PostAsJsonAsync("/api/v1/recovery-codes/generate", new { })).StatusCode);
            var generated = await BackupTests.Json(await ownerClient.PostAsJsonAsync("/api/v1/recovery-codes/generate", new { password = OwnerPassword }), HttpStatusCode.OK);
            var codes = CodesOf(generated);
            Check.True(codes.Length == 8 && codes.Distinct().Count() == 8 && codes.All(code => generated["text"]!.GetValue<string>().Contains(code, StringComparison.Ordinal))
                && generated["file_name"]!.GetValue<string>().EndsWith(".txt", StringComparison.Ordinal) && generated["text"]!.GetValue<string>().Contains("outside the server", StringComparison.Ordinal), "8 codes and the text file");
            Check.Equal(HttpStatusCode.Conflict, (await ownerClient.PostAsJsonAsync("/api/v1/recovery-codes/generate", new { password = OwnerPassword })).StatusCode);
            Check.True((await BackupTests.Json(await anonymous.GetAsync("/api/v1/auth/status"), HttpStatusCode.OK))["owner_recovery"]!.GetValue<bool>(), "owner recovery is offered now");

            // A backup made now carries the secrets; the list says so.
            var created = await BackupTests.Json(await ownerClient.PostAsJsonAsync("/api/v1/backups", new { }), HttpStatusCode.Accepted);
            var task = await BackupTests.Finished(app, created["task_id"]!.GetValue<string>());
            Check.True(task.State == "completed" && task.Message.Contains("recovery code", StringComparison.Ordinal), task.Message + task.Error);
            list = await BackupTests.Json(await ownerClient.GetAsync("/api/v1/backups"), HttpStatusCode.OK);
            Check.True(list["secrets"]!["included"]!.GetValue<bool>() && list["items"]![0]!["secrets"]!.GetValue<bool>() && list["limits"]!["format_version"]!.GetValue<int>() == 4
                && list["always_excluded"]!.AsArray().Count == InstanceBackupStore.AlwaysExcluded.Length - 2, "the list shows which backups carry secrets");

            // View and download; lock blocks both and regenerate; unlock; regenerate needs its confirmation.
            Check.Equal(HttpStatusCode.BadRequest, (await ownerClient.PostAsJsonAsync("/api/v1/recovery-codes/view", new { password = "wrong-password" })).StatusCode);
            Check.True(CodesOf(await BackupTests.Json(await ownerClient.PostAsJsonAsync("/api/v1/recovery-codes/view", new { password = OwnerPassword }), HttpStatusCode.OK)).SequenceEqual(codes));
            Check.True(CodesOf(await BackupTests.Json(await ownerClient.PostAsJsonAsync("/api/v1/recovery-codes/view", new { password = OwnerPassword, download = true }), HttpStatusCode.OK)).SequenceEqual(codes));
            Check.Equal(HttpStatusCode.BadRequest, (await ownerClient.PostAsJsonAsync("/api/v1/recovery-codes/lock", new { password = "wrong-password" })).StatusCode);
            var lockedStatus = await BackupTests.Json(await ownerClient.PostAsJsonAsync("/api/v1/recovery-codes/lock", new { password = OwnerPassword }), HttpStatusCode.OK);
            Check.True(lockedStatus["locked"]!.GetValue<bool>() && !lockedStatus["viewable"]!.GetValue<bool>() && lockedStatus["codes"] is null, lockedStatus.ToJsonString());
            Check.Equal(HttpStatusCode.Conflict, (await ownerClient.PostAsJsonAsync("/api/v1/recovery-codes/view", new { password = OwnerPassword })).StatusCode);
            Check.Equal(HttpStatusCode.Conflict, (await ownerClient.PostAsJsonAsync("/api/v1/recovery-codes/regenerate", new { password = OwnerPassword, confirm = true })).StatusCode);
            created = await BackupTests.Json(await ownerClient.PostAsJsonAsync("/api/v1/backups", new { }), HttpStatusCode.Accepted);
            Check.True((await BackupTests.Finished(app, created["task_id"]!.GetValue<string>())).State == "completed" && access.RecoveryCodes.Available, "a backup while locked");
            Check.Equal(HttpStatusCode.BadRequest, (await ownerClient.PostAsJsonAsync("/api/v1/recovery-codes/unlock", new { password = "wrong-password" })).StatusCode);
            await BackupTests.Json(await ownerClient.PostAsJsonAsync("/api/v1/recovery-codes/unlock", new { password = OwnerPassword }), HttpStatusCode.OK);
            Check.Equal(HttpStatusCode.BadRequest, (await ownerClient.PostAsJsonAsync("/api/v1/recovery-codes/regenerate", new { password = OwnerPassword })).StatusCode);
            using var helperBefore = app.Client(session: accounts.IssueSession(helper.Id));
            Check.Equal(HttpStatusCode.OK, (await helperBefore.GetAsync("/api/v1/backups")).StatusCode);
            var regenerateResponse = await ownerClient.PostAsJsonAsync("/api/v1/recovery-codes/regenerate", new { password = OwnerPassword, confirm = true });
            var renewedSession = regenerateResponse.Headers.TryGetValues("Set-Cookie", out var cookies) ? Uri.UnescapeDataString(cookies.First().Split(';')[0].Split('=', 2)[1]) : "";
            var regenerated = await BackupTests.Json(regenerateResponse, HttpStatusCode.OK);
            var fresh = CodesOf(regenerated);
            // 0.6.1 (audit p5b): new codes replace the key that signs sessions. Everyone is signed out; the owner gets a new session.
            Check.True((await helperBefore.GetAsync("/api/v1/backups")).StatusCode == HttpStatusCode.Unauthorized && (await ownerClient.GetAsync("/api/v1/recovery-codes")).StatusCode == HttpStatusCode.Unauthorized,
                "sessions from before the new codes are over");
            using (var renewed = app.Client(session: renewedSession))
                Check.True(renewedSession.Length > 0 && (await renewed.GetAsync("/api/v1/recovery-codes")).StatusCode == HttpStatusCode.OK, "the owner keeps a session, signed with the new key");
            Check.True(regenerated["message"]!.GetValue<string>().Contains("signed out", StringComparison.Ordinal), regenerated["message"]!.GetValue<string>());
            Check.True(!fresh.Intersect(codes).Any() && regenerated["backups"]!["with_these_codes"]!.GetValue<int>() == 2 && regenerated["backups"]!["with_older_codes"]!.GetValue<int>() == 0
                && regenerated["message"]!.GetValue<string>().Contains("downloaded earlier still need the old codes", StringComparison.Ordinal), regenerated["backups"]!.ToJsonString());

            // With two-factor sign-in the fresh check also asks for the code from the app.
            var (totp, _) = accounts.BeginTwoFactor(owner.Id, OwnerPassword);
            accounts.ConfirmTwoFactor(owner.Id, TotpNow(totp));
            using var again = app.Client(session: accounts.IssueSession(owner.Id));
            Check.True((await BackupTests.Json(await again.GetAsync("/api/v1/recovery-codes"), HttpStatusCode.OK))["two_factor"]!.GetValue<bool>());
            Check.Equal(HttpStatusCode.BadRequest, (await again.PostAsJsonAsync("/api/v1/recovery-codes/view", new { password = OwnerPassword })).StatusCode);
            Check.Equal(HttpStatusCode.BadRequest, (await again.PostAsJsonAsync("/api/v1/recovery-codes/view", new { password = OwnerPassword, code = "000000" })).StatusCode);
            Check.True(CodesOf(await BackupTests.Json(await again.PostAsJsonAsync("/api/v1/recovery-codes/view", new { password = OwnerPassword, code = TotpNow(totp, 1) }), HttpStatusCode.OK)).SequenceEqual(fresh));

            // Every action is logged with its user, in the security log and in the decision log.
            var events = access.Log.Snapshot(null, 1000)["items"]!.AsArray().Select(row => row!.AsObject()).ToList();
            var decisions = Decisions(settings.DataDir);
            foreach (var action in new[] { "generated", "viewed", "downloaded", "locked", "unlocked", "regenerated" })
            {
                Check.True(events.Any(row => row["user"]!.GetValue<string>() == "owner" && (row["kind"]!.GetValue<string>() == "backup-codes-" + action
                    || row["detail"]!.GetValue<string>().StartsWith("backup recovery codes " + action + ":", StringComparison.Ordinal))), "security log: " + action);
                Check.True(decisions.Any(row => row.Kind == "recovery-codes." + action && row.Actor == "user" && row.Name == "owner"), "decision log: " + action);
            }
            Check.Equal(2, decisions.Count(row => row.Kind == "recovery-codes.viewed"));
            Check.True(events.Count(row => row["kind"]!.GetValue<string>() == "login-failed" && row["detail"]!.GetValue<string>().StartsWith("backup recovery codes", StringComparison.Ordinal)) >= 5, "wrong passwords are logged as failed sign-ins");

            // No code and no key anywhere but in the three answers that show them.
            var manifests = new StringBuilder();
            foreach (var row in list["items"]!.AsArray())
            {
                var file = await again.GetByteArrayAsync("/api/v1/backups/" + row!["id"]!.GetValue<string>() + "/download");
                manifests.Append(Text(file));
            }
            var places = new Dictionary<string, string>(StringComparer.Ordinal)
            {
                ["status"] = (await again.GetStringAsync("/api/v1/recovery-codes")), ["backups"] = await again.GetStringAsync("/api/v1/backups"),
                ["security log"] = access.Log.Snapshot(null, 1000).ToJsonString(), ["decision log"] = string.Join('\n', decisions),
                ["tasks"] = app.Runtime.Tasks.Snapshot().ToJsonString(), ["logs"] = (await app.Runtime.Logs.SnapshotAsync()).ToJsonString(),
                ["security-events.jsonl"] = File.ReadAllText(Path.Combine(settings.DataDir, "security-events.jsonl")), ["backup files"] = manifests.ToString(),
                ["recovery-codes.json"] = File.ReadAllText(Path.Combine(settings.SettingsConfigDir, "accounts", "recovery-codes.json")),
            };
            var current = ((RecoveryCodes)access.RecoveryCodes).Current()!;
            foreach (var (place, content) in places)
                foreach (var secret in codes.Concat(fresh).SelectMany(code => new[] { code, code.Replace("-", "", StringComparison.Ordinal) }).Concat(current.Keys.Select(Convert.ToBase64String)))
                    Check.True(!content.Contains(secret, StringComparison.Ordinal), "no code or key in: " + place);
        }
        finally { await BackupTests.StopAsync(app); }
    }

    private static async Task RestoreRoutes()
    {
        using var tempA = new Sandbox(); using var tempB = new Sandbox();
        byte[] backup; string[] codes; string adminToken;
        var settingsA = BackupTests.Settings(tempA) with { AuthMethod = "forms" };
        var app = await BackupTests.StartAsync(tempA, settingsA);
        try
        {
            var accounts = app.Runtime.Access!.Accounts;
            var owner = accounts.CreateOwner("owner", OwnerPassword);
            accounts.CreateUser("helper", "helper-password", Role.Admin);
            adminToken = accounts.AutomaticAdminToken;
            using var ownerClient = app.Client(session: accounts.IssueSession(owner.Id));
            codes = CodesOf(await BackupTests.Json(await ownerClient.PostAsJsonAsync("/api/v1/recovery-codes/generate", new { password = OwnerPassword }), HttpStatusCode.OK));
            var created = await BackupTests.Json(await ownerClient.PostAsJsonAsync("/api/v1/backups", new { }), HttpStatusCode.Accepted);
            Check.Equal("completed", (await BackupTests.Finished(app, created["task_id"]!.GetValue<string>())).State);
            var id = (await BackupTests.Json(await ownerClient.GetAsync("/api/v1/backups"), HttpStatusCode.OK))["items"]![0]!["id"]!.GetValue<string>();
            backup = await ownerClient.GetByteArrayAsync("/api/v1/backups/" + id + "/download");

            // AUTH-9: owner recovery with a backup recovery code. A wrong code changes nothing and is counted.
            var access = app.Runtime.Access;
            var (totp, _) = accounts.BeginTwoFactor(owner.Id, OwnerPassword);
            accounts.ConfirmTwoFactor(owner.Id, TotpNow(totp));
            using var visitor = app.Client();
            Check.Equal(HttpStatusCode.Unauthorized, (await visitor.PostAsJsonAsync("/api/v1/auth/owner-recovery", new { recovery_code = BackupSecrets.NewCode(), password = "recovered-password" })).StatusCode);
            Check.True(accounts.VerifyPassword("owner", OwnerPassword) is { TwoFactor: true }, "a wrong code changes nothing");
            var recovered = await visitor.PostAsJsonAsync("/api/v1/auth/owner-recovery", new { recovery_code = codes[2].ToLowerInvariant(), password = "recovered-password" });
            Check.True(recovered.StatusCode == HttpStatusCode.OK && accounts.VerifyPassword("owner", "recovered-password") is { TwoFactor: false, Role: Role.Owner } && accounts.VerifyPassword("owner", OwnerPassword) is null,
                "the code set a new password and switched two-factor off: " + (int)recovered.StatusCode);
            Check.True(access.RecoveryCodes!.Verify(codes[2]), "the code is not spent: it still opens the backups made with it");
            var log = access.Log.Snapshot(null, 1000);
            Check.True(log["items"]!.AsArray().Any(row => row!["kind"]!.GetValue<string>() == "owner-recovered" && row["user"]!.GetValue<string>() == "owner")
                && log["items"]!.AsArray().Any(row => row!["kind"]!.GetValue<string>() == "login-failed" && row["detail"]!.GetValue<string>() == "wrong backup recovery code")
                && !codes.Any(code => log.ToJsonString().Contains(code, StringComparison.OrdinalIgnoreCase)), "logged without the code");
            // Rate limit: the attempts count under one name; at the limit the route answers 429 before it looks at the code.
            for (var attempt = 0; attempt < LoginThrottle.AttemptLimit; attempt++) access.Throttle.Before("", "(owner recovery)");
            Check.Equal(HttpStatusCode.TooManyRequests, (await visitor.PostAsJsonAsync("/api/v1/auth/owner-recovery", new { recovery_code = codes[2], password = "another-password-1" })).StatusCode);
            Check.True(accounts.VerifyPassword("owner", "recovered-password") is not null, "refused attempts change nothing");
        }
        finally { await BackupTests.StopAsync(app); }

        // A clean second instance with its own owner and an admin.
        var settingsB = BackupTests.Settings(tempB) with { AuthMethod = "forms" };
        app = await BackupTests.StartAsync(tempB, settingsB);
        try
        {
            var accounts = app.Runtime.Access!.Accounts;
            var owner = accounts.CreateOwner("local-owner", OtherPassword);
            var admin = accounts.CreateUser("local-admin", "local-admin-password", Role.Admin);
            using var ownerClient = app.Client(session: accounts.IssueSession(owner.Id));
            using var adminClient = app.Client(session: accounts.IssueSession(admin.Id));
            using var content = new ByteArrayContent(backup);
            content.Headers.ContentType = new("application/octet-stream");
            var preview = await BackupTests.Json(await adminClient.PostAsync("/api/v1/backups/restore/preview", content), HttpStatusCode.OK);
            Check.True(preview["secrets"]!["present"]!.GetValue<bool>() && !preview.ToJsonString().Contains(codes[0], StringComparison.Ordinal), preview["secrets"]!.ToJsonString());
            var stage = preview["stage_id"]!.GetValue<string>(); var token = preview["preview_token"]!.GetValue<string>();
            Check.Equal(HttpStatusCode.Forbidden, (await adminClient.PostAsJsonAsync("/api/v1/recovery-codes/restore-unlock", new { stage_id = stage, preview_token = token, recovery_code = codes[0] })).StatusCode);
            var wrong = await ownerClient.PostAsJsonAsync("/api/v1/recovery-codes/restore-unlock", new { stage_id = stage, preview_token = token, recovery_code = BackupSecrets.NewCode() });
            Check.True(wrong.StatusCode == HttpStatusCode.BadRequest && (await wrong.Content.ReadAsStringAsync()).Contains("Nothing was changed", StringComparison.Ordinal), "a wrong code");
            // Taking the accounts asks for this instance's owner password.
            Check.Equal(HttpStatusCode.BadRequest, (await ownerClient.PostAsJsonAsync("/api/v1/recovery-codes/restore-unlock", new { stage_id = stage, preview_token = token, recovery_code = codes[0], take_accounts = true, password = "wrong-password" })).StatusCode);
            Check.True(!app.Runtime.Access.Log.Snapshot(null, 1000).ToJsonString().Contains(codes[0], StringComparison.Ordinal), "the code is not logged");
            var opened = await BackupTests.Json(await ownerClient.PostAsJsonAsync("/api/v1/recovery-codes/restore-unlock",
                new { stage_id = stage, preview_token = token, recovery_code = codes[0], take_accounts = true, password = OtherPassword }), HttpStatusCode.OK);
            Check.True(opened["unlocked"]!.GetValue<bool>() && opened["take_accounts"]!.GetValue<bool>() && opened["accounts"]!.GetValue<int>() == 2 && opened["recovery_codes_taken"]!.GetValue<bool>(), opened.ToJsonString());
            Check.True(Decisions(settingsB.DataDir).Any(row => row.Kind == "recovery-codes.used" && row.Name == "local-owner"), "the use is logged with the user");
            // The log entry of the code does not make the preview stale; an admin cannot apply a restore that takes the accounts.
            Check.Equal(HttpStatusCode.Forbidden, (await adminClient.PostAsJsonAsync("/api/v1/backups/restore/apply", new { stage_id = stage, preview_token = token, confirm = true })).StatusCode);
            var armed = await BackupTests.Json(await ownerClient.PostAsJsonAsync("/api/v1/backups/restore/apply", new { stage_id = stage, preview_token = token, confirm = true }), HttpStatusCode.OK);
            Check.True(armed["armed"]!.GetValue<bool>() && armed["pending"]!["secrets"]!["take_accounts"]!.GetValue<bool>(), armed.ToJsonString());
        }
        finally { await BackupTests.StopAsync(app); }

        app = await BackupTests.StartAsync(tempB, settingsB);
        try
        {
            var accounts = app.Runtime.Access!.Accounts;
            Check.True(accounts.VerifyPassword("owner", OwnerPassword) is { Role: Role.Owner } && accounts.FindByName("local-owner") is null && accounts.AutomaticAdminToken != adminToken, "the backup's accounts on the new machine, with this instance's own admin token");
            Check.True(app.Runtime.Access.RecoveryCodes!.Verify(codes[4]), "and its recovery codes");
            using var ownerClient = app.Client(session: accounts.IssueSession(accounts.FindByName("owner")!.Id));
            var list = await BackupTests.Json(await ownerClient.GetAsync("/api/v1/backups"), HttpStatusCode.OK);
            Check.True(list["restore"]!["status"]!.GetValue<string>() == "restored" && list["restore"]!["secrets"]!["accounts"]!.GetValue<bool>()
                && list["restore"]!["message"]!.GetValue<string>().Contains("restored with a recovery code", StringComparison.Ordinal), list["restore"]!.ToJsonString());
        }
        finally { await BackupTests.StopAsync(app); }
    }

    // ---- 0.6.1 (audit p5b) ------------------------------------------------------------------------------------

    private static JsonObject Accounts(string config) => JsonNode.Parse(AccountsFile(config))!.AsObject();

    private static JsonObject UserRow(string config, string name) => Accounts(config)["users"]!.AsArray().Select(row => row!.AsObject()).Single(row => row["name"]!.GetValue<string>() == name);

    /// <summary>A session as the account store signs it, made with <paramref name="key"/>: what a holder of that key could make.</summary>
    private static string Forge(string key, string accountId, long epoch)
    {
        var body = "v1." + accountId + "." + epoch.ToString(CultureInfo.InvariantCulture) + "." + (DateTimeOffset.UtcNow.ToUnixTimeSeconds() + 3600).ToString(CultureInfo.InvariantCulture);
        return body + "." + Convert.ToHexStringLower(System.Security.Cryptography.HMACSHA256.HashData(Convert.FromHexString(key), Encoding.ASCII.GetBytes(body)));
    }

    private static JsonObject Opened(string file, string code) =>
        JsonNode.Parse(BackupSecrets.Open(BackupSecrets.Parse(BackupSecrets.Read(file).Part!), code)!)!.AsObject();

    private static void SessionKeyStays()
    {
        using var temp = new Sandbox();
        using var a = Make(temp, "a", SecretA, populated: true);
        var accountsA = new AccountStore(a.Config);
        var owner = accountsA.CreateOwner("owner", OwnerPassword);
        var helper = accountsA.CreateUser("helper", "helper-password", Role.Admin);
        var visitor = accountsA.CreateUser("visitor", "visitor-password", Role.Guest);
        var oldPhone = accountsA.CreateKey("old phone", "reader", Role.Reader);
        var phone = accountsA.CreateKey("phone", "reader", Role.Reader);
        var codes = a.Store.Codes.Generate();
        var keyA = Accounts(a.Config)["session_key"]!.GetValue<string>();
        long Epoch(string config, string name) => UserRow(config, name)["session_epoch"]?.GetValue<long>() ?? 0;
        long ownerEpoch = Epoch(a.Config, "owner"), helperEpoch = Epoch(a.Config, "helper");
        Check.True(accountsA.ValidateSession(Forge(keyA, owner.Id, ownerEpoch)) is not null, "the key signs sessions (the checks below mean something)");
        var id = a.Store.Create("manual").Id;
        var raw = File.ReadAllBytes(a.Store.FilePath(id));

        // (1) Not in the secrets document; the credentials people chose or were given are.
        var payload = Opened(a.Store.FilePath(id), codes[0]);
        Check.True(payload["accounts"]!["session_key"] is null && !payload.ToJsonString().Contains(keyA, StringComparison.Ordinal), "the session key is not in the backup");
        Check.True(payload["accounts"]!["admin_token"]!.GetValue<string>() == accountsA.AutomaticAdminToken && payload["accounts"]!["users"]!.AsArray().Count == 3 && payload["accounts"]!["keys"]!.AsArray().Count == 2,
            "accounts, keys and the admin token travel");

        // (2) After the backup: the helper is signed out twice and a key is revoked. Restoring the accounts of that
        // backup on the same instance must not undo either.
        var helperSession = accountsA.IssueSession(helper.Id); var ownerSession = accountsA.IssueSession(owner.Id);
        accountsA.EndSessions(helper.Id); accountsA.EndSessions(helper.Id);
        Check.True(accountsA.RevokeKey(oldPhone.Key.Id) && accountsA.ValidateSession(helperSession) is null && accountsA.ValidateSession(ownerSession) is not null, "revoked on the live instance");
        var result = Restore(a, raw, codes[1], takeAccounts: true);
        Check.True(result["status"]!.GetValue<string>() == "restored" && result["secrets"]!["accounts"]!.GetValue<bool>(), result.ToJsonString());
        Check.True(Accounts(a.Config)["session_key"] is null, "restored accounts carry no session key; the store makes one");
        // Above the backup's value and the live one (two higher for the helper, the same for the owner).
        Check.Equal(helperEpoch + 3, Epoch(a.Config, "helper"));
        Check.Equal(ownerEpoch + 1, Epoch(a.Config, "owner"));
        var restored = new AccountStore(a.Config);
        var keyNow = Accounts(a.Config)["session_key"]!.GetValue<string>();
        Check.True(keyNow.Length == 64 && keyNow != keyA, "a fresh session key");
        Check.True(restored.ValidateSession(helperSession) is null && restored.ValidateSession(ownerSession) is null, "sessions from before the restore are over");
        for (var epoch = 0L; epoch <= helperEpoch + ownerEpoch + 4; epoch++)
            Check.True(restored.ValidateSession(Forge(keyA, helper.Id, epoch)) is null && restored.ValidateSession(Forge(keyA, owner.Id, epoch)) is null, "the old key signs nothing any more");
        Check.True(restored.ValidateSession(Forge(keyNow, helper.Id, helperEpoch + 3)) is not null && restored.ValidateSession(restored.IssueSession(owner.Id)) is not null, "new sessions work");
        Check.True(restored.FindKey(oldPhone.Secret) is null && restored.Keys().Single(key => key.Id == oldPhone.Key.Id).Revoked && restored.FindKey(phone.Secret) is not null, "the revoked key stays revoked, the other works");
        Check.True(restored.VerifyPassword("owner", OwnerPassword) is { Role: Role.Owner }, "the accounts are the backup's");

        // (3) A secrets document that still holds a session key (made before it was left out): dropped, and writing it
        // twice (a start interrupted between the write and the end of the restore) is as good as once.
        using var b = Make(temp, "b", SecretB, populated: false);
        new AccountStore(b.Config).CreateOwner("local-owner", OtherPassword);
        payload["accounts"]!["session_key"] = keyA;
        var secretsB = SettingsSecrets.Open(b.Config, create: true);
        BackupSecrets.ApplyAccounts(payload, b.Config, secretsB);
        var once = Accounts(b.Config);
        BackupSecrets.ApplyAccounts(payload, b.Config, secretsB);
        var twice = Accounts(b.Config);
        Check.True(once["session_key"] is null && twice["session_key"] is null && payload["accounts"]!["session_key"]!.GetValue<string>() == keyA, "dropped from what is written, both times");
        Check.True(once["users"]!.AsArray().Count == 3 && twice["users"]!.AsArray().Count == 3 && once["admin_token"]!.GetValue<string>() == twice["admin_token"]!.GetValue<string>(), "the same accounts twice");
        Check.True(Epoch(b.Config, "owner") == ownerEpoch + 2 && once["users"]!.AsArray().All(row => row!["session_epoch"]!.GetValue<long>() > 0), "the second write raises the counter again, never lowers it");
        var accountsB = new AccountStore(b.Config);
        var keyB = Accounts(b.Config)["session_key"]!.GetValue<string>();
        Check.True(keyB != keyA && keyB.Length == 64 && accountsB.VerifyPassword("owner", OwnerPassword) is not null && accountsB.VerifyPassword("local-owner", OtherPassword) is null, "this instance's own key");
        for (var epoch = 0L; epoch <= ownerEpoch + 3; epoch++) Check.True(accountsB.ValidateSession(Forge(keyA, owner.Id, epoch)) is null, "a session signed with the backup's key is worth nothing here");
        Check.True(accountsB.ValidateSession(Forge(keyB, owner.Id, ownerEpoch + 2)) is not null, "its own key does");

        // (4) The moments an earlier holder must lose access: every session ends, of every account.
        var guestSession = accountsB.IssueSession(visitor.Id);
        accountsB.RotateSessionKey();
        Check.True(accountsB.ValidateSession(guestSession) is null && Accounts(b.Config)["session_key"]!.GetValue<string>() != keyB, "rotated and saved");
        guestSession = accountsB.IssueSession(visitor.Id);
        accountsB.RecoverOwner("recovered-password-1");
        Check.True(accountsB.ValidateSession(guestSession) is null && accountsB.ValidateSession(accountsB.IssueSession(visitor.Id)) is not null, "owner recovery ends everyone's sessions");
        guestSession = accountsB.IssueSession(visitor.Id);
        var before = Accounts(b.Config)["session_key"]!.GetValue<string>();
        accountsB.StartOwnerTransfer(owner.Id, helper.Id, "recovered-password-1", "");
        accountsB.CompleteOwnerTransfer(helper.Id, "helper-password", "");
        Check.True(accountsB.ValidateSession(guestSession) is null && Accounts(b.Config)["session_key"]!.GetValue<string>() != before
            && new AccountStore(b.Config).ValidateSession(guestSession) is null, "an owner handover ends everyone's sessions, also after a restart");
    }

    private static void ArmOwnerOnly()
    {
        using var temp = new Sandbox();
        using var a = Make(temp, "a", SecretA, populated: true);
        new AccountStore(a.Config).CreateOwner("owner", OwnerPassword);
        var codes = a.Store.Codes.Generate();
        var raw = File.ReadAllBytes(a.Store.FilePath(a.Store.Create("manual").Id));
        using var b = Make(temp, "b", SecretB, populated: false);
        new AccountStore(b.Config).CreateOwner("local-owner", OtherPassword);
        var preview = b.Store.Stage(raw, null, "upload");
        var stage = preview["stage_id"]!.GetValue<string>(); var token = preview["preview_token"]!.GetValue<string>();
        var stageFile = Path.Combine(b.Store.Staged, stage, "stage.json");
        Check.True(!File.Exists(stageFile + ".pending") && JsonNode.Parse(File.ReadAllText(stageFile)) is JsonObject, "the stage is written whole");

        // Nothing opened: an admin arms it, as before.
        Check.True(!b.Store.StagedSecretsOpen(stage) && b.Store.Arm(stage, token)["secrets"] is null && b.Store.Disarm(), "an admin arms a restore without secrets");

        // Opened by the owner: the store itself refuses anyone else, whatever the route checked before.
        b.Store.UnlockSecrets(stage, token, codes[0], false);
        var refused = Check.Throws<BackupRefusedException>(() => b.Store.Arm(stage, token));
        Check.True(refused.Status == 403 && refused.Message.Contains("only the owner", StringComparison.Ordinal) && b.Store.PendingRestore() is null, refused.Message);
        Check.Equal(403, Check.Throws<BackupRefusedException>(() => b.Store.Arm(stage, token, callerIsOwner: false)).Status);

        // The opened document is there but the stage says "not opened": still the owner's.
        var saved = File.ReadAllText(stageFile);
        void Rewrite(Action<JsonObject> change) { var node = JsonNode.Parse(saved)!.AsObject(); change(node); File.WriteAllText(stageFile, node.ToJsonString()); }
        Rewrite(node => node["secrets"]!["unlocked"] = false);
        Check.True(b.Store.StagedSecretsOpen(stage) && Check.Throws<BackupRefusedException>(() => b.Store.Arm(stage, token)).Status == 403, "the opened document decides");
        // A stage that does not plainly say "no" counts as opened.
        var openFile = Path.Combine(b.Store.Staged, stage, "secrets.open"); var openBytes = File.ReadAllBytes(openFile);
        File.Delete(openFile);
        Rewrite(node => node["secrets"]!["unlocked"] = "yes");
        Check.True(b.Store.StagedSecretsOpen(stage) && Check.Throws<BackupRefusedException>(() => b.Store.Arm(stage, token)).Status == 403, "an unclear flag is not a no");
        File.WriteAllBytes(openFile, openBytes);

        // A stage that cannot be read: opened for the early check, and refused for everyone (the owner previews again).
        foreach (var broken in new[] { "{ not json", "[]", "" })
        {
            File.WriteAllText(stageFile, broken);
            Check.True(b.Store.StagedSecretsOpen(stage), "an unreadable stage counts as opened");
            Check.Equal(409, Check.Throws<BackupRefusedException>(() => b.Store.Arm(stage, token)).Status);
            Check.Equal(409, Check.Throws<BackupRefusedException>(() => b.Store.Arm(stage, token, callerIsOwner: true)).Status);
            Check.Equal(409, Check.Throws<BackupRefusedException>(() => b.Store.UnlockSecrets(stage, token, BackupSecrets.NewCode(), false)).Status);
        }
        Rewrite(node => node["secrets"] = "opened");
        Check.Equal(409, Check.Throws<BackupRefusedException>(() => b.Store.UnlockSecrets(stage, token, codes[0], true)).Status);
        Check.Equal(409, Check.Throws<BackupRefusedException>(() => b.Store.Arm(stage, token)).Status);
        // A count of wrong codes that is not a number is "no tries left", not zero.
        Rewrite(node => node["secrets"]!["wrong"] = "none");
        Check.Equal(429, Check.Throws<BackupRefusedException>(() => b.Store.UnlockSecrets(stage, token, codes[0], true)).Status);
        Rewrite(node => node["secrets"]!["wrong"] = -3);
        Check.Equal(429, Check.Throws<BackupRefusedException>(() => b.Store.UnlockSecrets(stage, token, codes[0], true)).Status);
        // "Take the accounts" counts only as a plain true.
        Rewrite(node => node["secrets"]!["take_accounts"] = "true");
        Check.True(b.Store.Arm(stage, token, callerIsOwner: true)["secrets"]!["take_accounts"]!.GetValue<bool>() == false && b.Store.Disarm(), "an unclear choice does not take the accounts");
        Check.True(b.Store.PendingRestore() is null && !File.Exists(openFile), "cancelled");

        // The stage as it was, opened again: the owner arms it, and the accounts of this instance stay (not taken).
        File.WriteAllText(stageFile, saved);
        b.Store.UnlockSecrets(stage, token, codes[2], false);
        var accounts = AccountsFile(b.Config);
        Check.True(b.Store.Arm(stage, token, callerIsOwner: true)["secrets"]!["take_accounts"]!.GetValue<bool>() == false, "the owner arms it");
        SqliteConnection.ClearAllPools();
        var result = b.Store.ApplyAtStart()!;
        Check.True(result["status"]!.GetValue<string>() == "restored" && !result["secrets"]!["accounts"]!.GetValue<bool>() && accounts.SequenceEqual(AccountsFile(b.Config)), result.ToJsonString());
    }

    private static void RegenerateDuringRewrap()
    {
        using var temp = new Sandbox();
        // The codes on their own (nothing wraps backups here): what is forgotten, and when.
        var alone = Path.Combine(temp.Path, "alone-config");
        Directory.CreateDirectory(alone);
        var lone = new RecoveryCodes(alone);
        lone.Generate();
        Check.Equal(409, Check.Throws<BackupRefusedException>(() => lone.Generate()).Status);
        var setA = lone.Current()!.Id;
        lone.RegenerateCodes();
        var setB = lone.Current()!.Id;
        lone.RegenerateCodes();
        var setC = lone.Current()!.Id;
        Check.True(lone.Previous().Select(set => set.Id).SequenceEqual(new[] { setA, setB }), "two replaced sets wait");
        Check.True(!lone.ForgetPrevious([setA], setB) && lone.Previous().Count == 2, "a pass that wrapped for a replaced set forgets nothing");
        Check.True(lone.ForgetPrevious([setA], setC) && lone.Previous().Single().Id == setB && lone.Status()["rewrap_pending"]!.GetValue<bool>(), "only the sets the pass worked with");
        Check.True(lone.ForgetPrevious([], setC) && lone.Previous().Count == 1 && lone.ForgetPrevious([setB], setC) && lone.Previous().Count == 0 && !lone.Status()["rewrap_pending"]!.GetValue<bool>(), "then the rest");

        // The owner replaces the codes again while the pass for the first new set runs (from another request: it finds
        // the store busy). The pass must end with every kept backup openable by the newest codes.
        using var a = Make(temp, "a", SecretA, populated: true);
        new AccountStore(a.Config).CreateOwner("owner", OwnerPassword);
        var first = a.Store.Codes.Generate();
        foreach (var kind in new[] { "manual", "scheduled", "manual" }) a.Store.Create(kind);
        string[]? newest = null;
        CrashPoints.Hook = point =>
        {
            if (point != "rewrap:noted" || newest is not null) return;
            newest = Task.Run(() => a.Store.Codes.RegenerateCodes().ToArray()).GetAwaiter().GetResult();
        };
        string[] second;
        try { second = a.Store.Codes.RegenerateCodes().ToArray(); }
        finally { CrashPoints.Hook = null; }
        Check.True(newest is not null && !newest.Intersect(second).Any(), "the codes were replaced during the pass");
        var current = a.Store.Codes.Current()!;
        Check.True(a.Store.Codes.Verify(newest![0]) && !a.Store.Codes.Verify(second[0]), "the newest set is the current one");
        Check.True(a.Store.List().Count == 3 && a.Store.List().All(row => row.Secrets && row.SecretsSet == current.Id) && !Directory.EnumerateFiles(a.Store.Root, "*.rewrap").Any(), "every kept backup is wrapped for the newest set");
        foreach (var row in a.Store.List())
        {
            var part = BackupSecrets.Parse(BackupSecrets.Read(a.Store.FilePath(row.Id)).Part!);
            Check.True(BackupSecrets.Open(part, newest[3]) is not null && BackupSecrets.Open(part, second[3]) is null && BackupSecrets.Open(part, first[3]) is null, "kept backup " + row.Id[..6] + " opens with the newest codes only");
        }
        Check.True(a.Store.Codes.Previous().Count == 0 && !a.Store.Codes.Status()["rewrap_pending"]!.GetValue<bool>(), "nothing waits, and no replaced key is kept");
    }

    private static void CodesNotBroughtBack()
    {
        using var temp = new Sandbox();
        using var a = Make(temp, "a", SecretA, populated: true);
        new AccountStore(a.Config).CreateOwner("owner", OwnerPassword);
        var old = a.Store.Codes.Generate();
        var id = a.Store.Create("manual").Id;
        var raw = File.ReadAllBytes(a.Store.FilePath(id));

        // (a) Secret settings only, on an instance without codes: the codes in the backup are not installed. They would
        // be a way to reset the owner, and only "take the accounts" asked for the owner's password.
        using (var d = Make(temp, "d", SecretB, populated: false))
        {
            new AccountStore(d.Config).CreateOwner("local-owner", OtherPassword);
            var preview = d.Store.Stage(raw, null, "upload");
            var stage = preview["stage_id"]!.GetValue<string>(); var token = preview["preview_token"]!.GetValue<string>();
            var opened = d.Store.UnlockSecrets(stage, token, old[0], false);
            Check.True(opened["recovery_codes"]!.GetValue<bool>() && !opened["recovery_codes_taken"]!.GetValue<bool>() && !opened["take_accounts"]!.GetValue<bool>(), opened.ToJsonString());
            d.Store.Arm(stage, token, () => true, Ticked);
            SqliteConnection.ClearAllPools();
            var result = d.Store.ApplyAtStart()!;
            Check.True(result["status"]!.GetValue<string>() == "restored" && !result["secrets"]!["accounts"]!.GetValue<bool>() && !result["secrets"]!["recovery_codes_taken"]!.GetValue<bool>()
                && result["secrets"]!["secret_settings"]!.GetValue<int>() == 1, result.ToJsonString());
            Check.Equal(SecretA, new ConfigStore(d.Config).Load().Settings["MAIN_SUWAYOMI_PASSWORD"]);
            Check.True(!d.Store.Codes.Available && !d.Store.Codes.Verify(old[0]) && !File.Exists(Path.Combine(d.Config, "accounts", "recovery-codes.json")), "no codes were installed");
            Check.True(new AccountStore(d.Config).VerifyPassword("local-owner", OtherPassword) is not null, "this instance's accounts stay");
        }

        // (b) New codes: the kept backup is wrapped again without being opened, so inside it still holds the replaced set.
        var fresh = a.Store.Codes.RegenerateCodes();
        var file = a.Store.FilePath(id);
        var part = BackupSecrets.Parse(BackupSecrets.Read(file).Part!);
        var inside = Opened(file, fresh[0])["recovery_codes"]!.AsObject();
        Check.True(part.Set == a.Store.Codes.Current()!.Id && inside["set"]!.GetValue<string>() != part.Set && BackupSecrets.Open(part, old[0]) is null, "re-wrapped for the new set, the replaced set still inside");
        using var b = Make(temp, "b", SecretB, populated: false);
        new AccountStore(b.Config).CreateOwner("local-owner", OtherPassword);
        var kept = b.Store.Stage(File.ReadAllBytes(file), null, "upload");
        var keptStage = kept["stage_id"]!.GetValue<string>(); var keptToken = kept["preview_token"]!.GetValue<string>();
        Check.Equal(400, Check.Throws<BackupRefusedException>(() => b.Store.UnlockSecrets(keptStage, keptToken, old[0], true)).Status);
        var answer = b.Store.UnlockSecrets(keptStage, keptToken, fresh[0], true);
        Check.True(answer["take_accounts"]!.GetValue<bool>() && !answer["recovery_codes"]!.GetValue<bool>() && !answer["recovery_codes_taken"]!.GetValue<bool>(), answer.ToJsonString());
        b.Store.Arm(keptStage, keptToken, callerIsOwner: true);
        SqliteConnection.ClearAllPools();
        var restored = b.Store.ApplyAtStart()!;
        Check.True(restored["status"]!.GetValue<string>() == "restored" && restored["secrets"]!["accounts"]!.GetValue<bool>() && !restored["secrets"]!["recovery_codes_taken"]!.GetValue<bool>(), restored.ToJsonString());
        Check.True(new AccountStore(b.Config).VerifyPassword("owner", OwnerPassword) is { Role: Role.Owner }, "the accounts arrived");
        Check.True(!b.Store.Codes.Available && !b.Store.Codes.Verify(old[0]) && !b.Store.Codes.Verify(fresh[0]) && !File.Exists(Path.Combine(b.Config, "accounts", "recovery-codes.json")),
            "the replaced codes did not come back; the owner makes new ones");
    }
}

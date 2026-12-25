using System.Net;
using System.Net.Http.Json;
using System.Text.Json.Nodes;
using AutoSourcarr.Core.Accounts;
using AutoSourcarr.Core.Backup;
using AutoSourcarr.Core.Settings;
using AutoSourcarr.Tests.Api;

namespace AutoSourcarr.Tests.Backup;

/// <summary>
/// 0.6.1 (audit s42): two findings on the s41 state. 1: a gated write asked only a signed-in account again; the admin
/// token and a key just wrote, also after the token was regenerated or the key revoked while the request waited at
/// its body. 2: an owner handover (and the other changes that write several things at once) kept its change in
/// memory when the accounts file could not be written.
/// </summary>
internal static class SecurityRead42
{
    private const string OwnerPassword = RecoveryCodeTests.OwnerPassword, HelperPassword = "helper-password-1";

    public static void Register(TestSuite suite)
    {
        suite.Add("settings access: a gated write that was held at its body is refused when the admin token was regenerated or the admin key revoked meanwhile: settings, backup schedule, key, notification channel (s42)", () => HeldCredentials().GetAwaiter().GetResult());
        suite.Add("accounts access: one rule asks every kind of caller again with the write: account by sign-in, token by proof, key by row, portal user by what this side decides (s42)", OneRule);
        suite.Add("owner handover: when the accounts file cannot be written the roles, the admin token, the session key and the backup recovery codes are as they were, in memory and on disk, and the answer is 409 (s42)", () => HandoverNotSaved().GetAwaiter().GetResult());
        suite.Add("owner recovery: when the accounts file cannot be written nothing changed, in memory or on disk, and the answer is 409 (s42)", () => RecoveryNotSaved().GetAwaiter().GetResult());
        suite.Add("owner handover: one that stopped between the codes file and the accounts file is taken back at the next start; a finished one keeps its new codes (s42)", StoppedBetweenFiles);
        suite.Add("account store: a failed write leaves memory equal to disk for the owner reset, new instance secrets, two-factor on and off, the external owner's password and keys (s42)", FailedWrites);
    }

    private static async Task<(HttpStatusCode Status, string Text)> Answer(HttpResponseMessage response) => (response.StatusCode, await response.Content.ReadAsStringAsync());

    private static void Gone((HttpStatusCode Status, string Text) answer, string what) =>
        Check.True(answer.Status == HttpStatusCode.Unauthorized && answer.Text.Contains("no longer valid", StringComparison.Ordinal), what + ": " + (int)answer.Status + " " + answer.Text);

    // ---- finding 1 -------------------------------------------------------------------------------------------------

    private static async Task HeldCredentials()
    {
        using var temp = new Sandbox();
        var app = await SecurityRead41.StartAsync(temp);
        try
        {
            var accounts = app.Runtime.Access!.Accounts;
            var config = app.Settings.SettingsConfigDir;
            var owner = accounts.CreateOwner("owner", OwnerPassword);
            using var ownerClient = app.Client(session: accounts.IssueSession(owner.Id));
            string? Saved(string key) => new ConfigStore(config).Load().Settings.GetValueOrDefault(key);
            async Task<JsonObject> Save(HttpClient client, string key, JsonNode value) =>
                new() { ["revision"] = await SecurityRead41.Revision(client, "/api/v1/settings"), ["values"] = new JsonObject { [key] = value } };
            var added = await BackupTests.Json(await ownerClient.PostAsync("/api/v1/connections", JsonContent.Create(new JsonObject
                { ["revision"] = await SecurityRead41.Revision(ownerClient, "/api/v1/connections"), ["type"] = "webhook", ["label"] = "Alerts", ["values"] = new JsonObject { ["url"] = "http://127.0.0.1:9/alerts" } })), HttpStatusCode.Created);
            var channel = added["connection"]!["id"]!.GetValue<string>();
            bool Enabled() => new ConfigStore(config).ReadDocument()!.Connections!.Single(row => row.Id == channel).Enabled;
            async Task<JsonObject> SwitchOff(HttpClient client) => new() { ["revision"] = await SecurityRead41.Revision(client, "/api/v1/connections"), ["enabled"] = false };

            // The automatic admin token: it writes while it is the token, and not after it was regenerated under a waiting request.
            using (var token = app.Client(token: accounts.AutomaticAdminToken))
            {
                Check.Equal(HttpStatusCode.OK, (await token.PutAsync("/api/v1/settings", JsonContent.Create(await Save(token, "NOTIFICATION_GROUP_SECONDS", 60)))).StatusCode);
                Gone(await Answer(await SecurityRead41.Held(token, HttpMethod.Put, "/api/v1/settings", await Save(token, "NOTIFICATION_GROUP_SECONDS", 77), () => accounts.RegenerateAdminToken())), "notification setting");
                Check.Equal("60", Saved("NOTIFICATION_GROUP_SECONDS"));
            }
            using (var token = app.Client(token: accounts.AutomaticAdminToken))
            {
                Gone(await Answer(await SecurityRead41.Held(token, HttpMethod.Put, "/api/v1/settings", await Save(token, "BACKUP_SCHEDULE_KEEP_DAILY", 3), () => accounts.RegenerateAdminToken())), "backup schedule setting");
                Check.True(Saved("BACKUP_SCHEDULE_KEEP_DAILY") is null or "" or not "3", "the backup schedule is unchanged: " + Saved("BACKUP_SCHEDULE_KEEP_DAILY"));
            }
            using (var token = app.Client(token: accounts.AutomaticAdminToken))
            {
                Gone(await Answer(await SecurityRead41.Held(token, HttpMethod.Post, "/api/v1/keys", new JsonObject { ["name"] = "late", ["kind"] = "script", ["role"] = "admin" }, () => accounts.RegenerateAdminToken())), "key");
                Check.True(accounts.Keys().All(key => key.Name != "late"), "no key was made");
            }
            using (var token = app.Client(token: accounts.AutomaticAdminToken))
            {
                Gone(await Answer(await SecurityRead41.Held(token, HttpMethod.Put, "/api/v1/connections/" + channel, await SwitchOff(token), () => accounts.RegenerateAdminToken())), "notification channel");
                Check.True(Enabled(), "the channel is still on");
            }
            // The token named in the configuration is not the one that was regenerated: it is still in force and writes.
            using (var configured = app.Client(token: Phase11WiringTests.AdminToken))
            {
                var kept = await Answer(await SecurityRead41.Held(configured, HttpMethod.Put, "/api/v1/settings", await Save(configured, "NOTIFICATION_GROUP_SECONDS", 90), () => accounts.RegenerateAdminToken()));
                Check.True(kept.Status == HttpStatusCode.OK && Saved("NOTIFICATION_GROUP_SECONDS") == "90", "ADMIN_TOKEN still saves: " + (int)kept.Status + " " + kept.Text);
            }

            // The permanent admin key: revoked under a waiting request.
            var first = accounts.CreateKey("first", "admin", Role.Admin);
            using (var key = SecurityRead41.KeyClient(app, first.Secret))
            {
                Check.Equal(HttpStatusCode.OK, (await key.PutAsync("/api/v1/settings", JsonContent.Create(await Save(key, "NOTIFICATION_GROUP_SECONDS", 100)))).StatusCode);
                Gone(await Answer(await SecurityRead41.Held(key, HttpMethod.Put, "/api/v1/settings", await Save(key, "NOTIFICATION_GROUP_SECONDS", 111), () => accounts.RevokeKey(first.Key.Id))), "setting with a revoked key");
                Check.Equal("100", Saved("NOTIFICATION_GROUP_SECONDS"));
            }
            var second = accounts.CreateKey("second", "admin", Role.Admin);
            using (var key = SecurityRead41.KeyClient(app, second.Secret))
            {
                Gone(await Answer(await SecurityRead41.Held(key, HttpMethod.Put, "/api/v1/connections/" + channel, await SwitchOff(key), () => accounts.RevokeKey(second.Key.Id))), "channel with a revoked key");
                Check.True(Enabled(), "the channel is still on");
            }
        }
        finally { await BackupTests.StopAsync(app); }
    }

    private static void OneRule()
    {
        using var temp = new Sandbox();
        var accounts = new AccountStore(Path.Combine(temp.Path, "config"));
        var owner = accounts.CreateOwner("owner", OwnerPassword);
        var helper = accounts.CreateUser("helper", HelperPassword, Role.Admin);
        var ran = 0;
        bool Try(Caller caller, long? epoch = null, bool ownerOnly = false, string configured = "", Func<bool>? portal = null) =>
            accounts.WhileValid(caller, epoch, ownerOnly, () => configured, portal, () => ran++);

        // The admin token: by the proof of the token that matched, never the token.
        var automatic = accounts.AutomaticAdminToken;
        var byToken = new Caller(Role.Admin, "admin token", "admin-token", Proof: accounts.TokenProof(automatic));
        Check.True(!byToken.ToString().Contains(automatic, StringComparison.Ordinal) && byToken.Proof != automatic, "the caller carries no token");
        Check.True(Try(byToken) && ran == 1, "the token in force writes");
        Check.True(!Try(byToken, ownerOnly: true), "the token is never the owner");
        Check.True(!Try(byToken with { Proof = null }) && !Try(byToken with { Proof = "" }), "no proof, no write");
        accounts.RegenerateAdminToken();
        Check.True(!Try(byToken) && ran == 1, "a regenerated token no longer writes");
        var configured = new Caller(Role.Admin, "admin token", "admin-token", Proof: accounts.TokenProof("configured-token-1"));
        Check.True(Try(configured, configured: "configured-token-1") && !Try(configured, configured: "configured-token-2") && !Try(configured), "ADMIN_TOKEN as the settings have it now");
        Check.True(accounts.TokenProof("x") != new AccountStore(Path.Combine(temp.Path, "other")).TokenProof("x"), "a proof means nothing to another process");

        // A key: its row, not revoked, the kind and role it was authenticated with.
        ran = 0;
        var script = accounts.CreateKey("cron", "script", Role.Admin).Key;
        var scriptCaller = new Caller(Role.Script, "cron", "key", script.Id, ScriptAdmin: true);
        Check.True(Try(scriptCaller) && ran == 1, "a live key");
        Check.True(!Try(scriptCaller with { Role = Role.Admin }) && !Try(scriptCaller with { ScriptAdmin = false }) && !Try(scriptCaller with { KeyId = "0000" }), "not the key it was authenticated as");
        accounts.RevokeKey(script.Id);
        Check.True(!Try(scriptCaller) && ran == 1, "a revoked key no longer writes");

        // An account: role and sign-in, as before.
        ran = 0;
        var epoch = accounts.EpochOf(helper.Id);
        var bySession = new Caller(Role.Admin, "helper", "session", helper.Id, SessionEpoch: epoch);
        Check.True(Try(bySession, epoch) && !Try(bySession, epoch, ownerOnly: true) && !Try(bySession) && ran == 1, "an admin account under its sign-in");
        accounts.EndSessions(helper.Id);
        Check.True(!Try(bySession, epoch), "signed out");

        // A user of the sign-in portal: only what this side decides.
        ran = 0;
        var group = new Caller(Role.Admin, "ada", "external");
        Check.True(!Try(group) && !Try(group, portal: () => false) && Try(group, portal: () => true) && !Try(group, ownerOnly: true, portal: () => true) && ran == 1, "an admin by the portal's groups");
        Check.True(!Try(group with { Role = Role.Guest }, portal: () => true), "a guest by the portal's groups");
        accounts.RebindExternalOwner("olga");
        var ownerEpoch = accounts.EpochOf(owner.Id);
        var portalOwner = new Caller(Role.Owner, "olga", "external", owner.Id);
        Check.True(Try(portalOwner, ownerEpoch, ownerOnly: true, portal: () => true) && !Try(portalOwner, ownerEpoch, ownerOnly: true) && !Try(portalOwner, ownerEpoch, portal: () => false), "the owner the portal names");
        accounts.RebindExternalOwner("someone-else");
        Check.True(!Try(portalOwner, ownerEpoch, ownerOnly: true, portal: () => true) && !Try(portalOwner, accounts.EpochOf(owner.Id), portal: () => true), "the owner is bound to another name now");
        Check.True(!Try(Caller.Anonymous) && !Try(new Caller(Role.Reader, "reader token", "reader-token")), "nobody else");
    }

    // ---- finding 2 -------------------------------------------------------------------------------------------------

    private sealed record State(string Accounts, string Keys, string Token);

    private static State Of(AccountStore accounts) => new(string.Join("|", accounts.Accounts()), string.Join("|", accounts.Keys()), accounts.AutomaticAdminToken);

    /// <summary>Memory equals disk: a store opened from the same folder shows the same accounts, keys and token, and a session made here is valid there.</summary>
    private static void MemoryIsDisk(AccountStore accounts, string config, string what)
    {
        var disk = new AccountStore(config);
        Check.True(Of(accounts) == Of(disk), what + ": memory " + Of(accounts).Accounts + " disk " + Of(disk).Accounts);
        var someone = accounts.Accounts().FirstOrDefault(account => account.HasPassword);
        if (someone is not null) Check.True(disk.ValidateSession(accounts.IssueSession(someone.Id)) is not null, what + ": the session key in memory is the one on disk");
    }

    private static string CodesFile(string config) => File.ReadAllText(Path.Combine(config, "accounts", "recovery-codes.json"));

    private static async Task HandoverNotSaved()
    {
        using var temp = new Sandbox();
        var before = BackupSecrets.Iterations;
        BackupSecrets.Iterations = 1000;
        var app = await SecurityRead41.StartAsync(temp);
        try
        {
            var access = app.Runtime.Access!;
            var accounts = access.Accounts;
            var config = app.Settings.SettingsConfigDir;
            var codes = (RecoveryCodes)access.RecoveryCodes!;
            var owner = accounts.CreateOwner("owner", OwnerPassword);
            var helper = accounts.CreateUser("helper", HelperPassword, Role.Admin);
            var old = codes.Generate()[0];
            var set = JsonNode.Parse(CodesFile(config))!["set"]!.GetValue<string>();
            var changed = 0; var hook = accounts.OwnerChanged; accounts.OwnerChanged = text => { changed++; hook?.Invoke(text); };
            var ownerSession = accounts.IssueSession(owner.Id);
            // New codes by the owner while the accounts file cannot be written (s41 "rotation_failed"): the codes are shown and
            // the answer says that the session key and the admin token were not replaced; they are the old ones at once.
            using (var ownerClient = app.Client(session: ownerSession))
            {
                var tokenBefore = accounts.AutomaticAdminToken;
                accounts.BeforeWrite = () => throw new IOException("disk full");
                var partial = await BackupTests.Json(await ownerClient.PostAsync("/api/v1/recovery-codes/regenerate", JsonContent.Create(new JsonObject { ["password"] = OwnerPassword, ["confirm"] = true })), HttpStatusCode.OK);
                accounts.BeforeWrite = null;
                Check.True(partial["rotation_failed"]?.GetValue<bool>() == true && partial["message"]!.GetValue<string>().Contains("still work", StringComparison.Ordinal), partial.ToJsonString());
                Check.True(accounts.AutomaticAdminToken == tokenBefore && accounts.ValidateSession(ownerSession) is not null && !codes.Verify(old), "new codes; the old token and session key are in force, as on disk");
                MemoryIsDisk(accounts, config, "after new codes whose rotation was not saved");
                old = ((JsonArray)partial["codes"]!)[0]!.GetValue<string>();
                set = JsonNode.Parse(CodesFile(config))!["set"]!.GetValue<string>();
            }
            using var helperClient = app.Client(session: accounts.IssueSession(helper.Id));
            accounts.StartOwnerTransfer(owner.Id, helper.Id, OwnerPassword, "");
            var was = Of(accounts);
            int Logged(string kind) => (access.Log.Snapshot(kind)["items"] as JsonArray)?.Count ?? 0;
            var tokenLines = Logged("admin-token-regenerated");

            accounts.BeforeWrite = () => throw new IOException("disk full");
            var refused = await Answer(await helperClient.PostAsync("/api/v1/auth/owner-transfer/confirm", JsonContent.Create(new JsonObject { ["password"] = HelperPassword })));
            accounts.BeforeWrite = null;
            Check.True(refused.Status == HttpStatusCode.Conflict && refused.Text.Contains("was not made", StringComparison.Ordinal) && refused.Text.Contains("as they were", StringComparison.Ordinal), (int)refused.Status + " " + refused.Text);
            Check.True(Of(accounts) == was, "roles, sign-ins and the admin token are as they were in memory");
            Check.True(accounts.ValidateSession(ownerSession)?.Account.Role == Role.Owner, "the owner's session still stands (same session key, same sign-in)");
            MemoryIsDisk(accounts, config, "after the refused handover");
            var file = JsonNode.Parse(CodesFile(config))!.AsObject();
            Check.True(codes.Verify(old) && file["set"]!.GetValue<string>() == set && file["pending_handover"] is null, "the backup recovery codes are the previous ones, in the file too");
            Check.True(changed == 0 && accounts.LastHandover.Length == 0, "the owner-changed hook did not run and no handover is recorded");
            Check.True(Logged("owner-transfer-completed") == 0 && Logged("admin-token-regenerated") == tokenLines, "the security log tells of no handover and no new admin token");

            // The handover is still open and goes through once the file can be written.
            Check.True(accounts.PendingOwnerTransfer() is not null, "the handover still waits");
            var made = await Answer(await helperClient.PostAsync("/api/v1/auth/owner-transfer/confirm", JsonContent.Create(new JsonObject { ["password"] = HelperPassword })));
            Check.True(made.Status == HttpStatusCode.OK, (int)made.Status + " " + made.Text);
            Check.True(accounts.Accounts().Single(account => account.Id == helper.Id).Role == Role.Owner && accounts.AutomaticAdminToken != was.Token && accounts.ValidateSession(ownerSession) is null, "made: roles, token and session key changed");
            Check.True(!codes.Verify(old) && JsonNode.Parse(CodesFile(config))!["pending_handover"] is null && accounts.LastHandover.Length > 0 && changed == 1, "new codes, nothing kept for taking them back, the hook ran once");
            Check.True(Logged("owner-transfer-completed") == 1 && Logged("admin-token-regenerated") == tokenLines + 1, "the security log tells of the handover that was made, once");
            MemoryIsDisk(accounts, config, "after the handover");
        }
        finally { BackupSecrets.Iterations = before; await BackupTests.StopAsync(app); }
    }

    private static async Task RecoveryNotSaved()
    {
        using var temp = new Sandbox();
        var before = BackupSecrets.Iterations;
        BackupSecrets.Iterations = 1000;
        var app = await SecurityRead41.StartAsync(temp);
        try
        {
            var access = app.Runtime.Access!;
            var accounts = access.Accounts;
            var config = app.Settings.SettingsConfigDir;
            var codes = (RecoveryCodes)access.RecoveryCodes!;
            var owner = accounts.CreateOwner("owner", OwnerPassword);
            var helper = accounts.CreateUser("helper", HelperPassword, Role.Admin);
            var code = codes.Generate()[0];
            var changed = 0; var hook = accounts.OwnerChanged; accounts.OwnerChanged = text => { changed++; hook?.Invoke(text); };
            var session = accounts.IssueSession(owner.Id);
            accounts.StartOwnerTransfer(owner.Id, helper.Id, OwnerPassword, "");
            var was = Of(accounts);
            using var visitor = app.Client();
            var request = new JsonObject { ["recovery_code"] = code, ["password"] = "recovered-password-1" };

            accounts.BeforeWrite = () => throw new UnauthorizedAccessException("read-only");
            var refused = await Answer(await visitor.PostAsync("/api/v1/auth/owner-recovery", JsonContent.Create(request.DeepClone())));
            accounts.BeforeWrite = null;
            Check.True(refused.Status == HttpStatusCode.Conflict && refused.Text.Contains("Nothing was changed", StringComparison.Ordinal), (int)refused.Status + " " + refused.Text);
            Check.True(Of(accounts) == was && accounts.ValidateSession(session) is not null && accounts.VerifyPassword("owner", OwnerPassword) is not null
                && accounts.VerifyPassword("owner", "recovered-password-1") is null, "password, sign-in, session key and admin token are as they were");
            Check.True(accounts.PendingOwnerTransfer() is not null && changed == 0 && codes.Status()["used_for_recovery_at"] is null, "an open handover stays, the hook did not run, the codes are not marked as used");
            MemoryIsDisk(accounts, config, "after the refused recovery");

            var recovered = await Answer(await visitor.PostAsync("/api/v1/auth/owner-recovery", JsonContent.Create(request.DeepClone())));
            Check.True(recovered.Status == HttpStatusCode.OK, (int)recovered.Status + " " + recovered.Text);
            Check.True(accounts.VerifyPassword("owner", "recovered-password-1") is not null && accounts.AutomaticAdminToken != was.Token && accounts.ValidateSession(session) is null
                && accounts.PendingOwnerTransfer() is null && changed == 1, "recovered: new password, token and session key; the handover ended; the hook ran once");
            MemoryIsDisk(accounts, config, "after the recovery");
        }
        finally { BackupSecrets.Iterations = before; await BackupTests.StopAsync(app); }
    }

    private static void StoppedBetweenFiles()
    {
        using var temp = new Sandbox();
        var config = Path.Combine(temp.Path, "config");
        var before = BackupSecrets.Iterations;
        BackupSecrets.Iterations = 1000;
        try
        {
            var accounts = new AccountStore(config);
            var owner = accounts.CreateOwner("owner", OwnerPassword);
            var helper = accounts.CreateUser("helper", HelperPassword, Role.Admin);
            var codes = new RecoveryCodes(config);
            var old = codes.Generate()[0];
            var set = codes.Status()["set"]!.GetValue<string>();
            Check.Equal("", codes.SettleHandover(accounts.LastHandover));

            // The app stops after the codes file was written and before the accounts file: the next start takes the codes back.
            var abandoned = codes.PrepareRotation()!;
            abandoned.Commit();
            var between = JsonNode.Parse(CodesFile(config))!.AsObject();
            Check.True(!codes.Verify(old) && between["pending_handover"]!["id"]!.GetValue<string>() == abandoned.Id && between["set"]!.GetValue<string>() != set, "new codes with the previous state kept under the handover's id");
            var restarted = new RecoveryCodes(config);
            Check.Equal("undone", restarted.SettleHandover(new AccountStore(config).LastHandover));
            var undone = JsonNode.Parse(CodesFile(config))!.AsObject();
            Check.True(restarted.Verify(old) && undone["set"]!.GetValue<string>() == set && undone["pending_handover"] is null, "the previous codes are back");
            Check.True(restarted.Previous().Any(kept => kept.Id == between["set"]!.GetValue<string>()), "the set that was taken back can still open a backup made in between");
            Check.Equal("", restarted.SettleHandover(""));

            // The app stops after both files were written and before the codes file dropped what it kept: the start finishes it.
            accounts = new AccountStore(config);
            accounts.StartOwnerTransfer(owner.Id, helper.Id, OwnerPassword, "");
            accounts.CompleteOwnerTransfer(helper.Id, HelperPassword, "", out _, null, false, () => codes.PrepareRotation()! with { Settle = null });
            Check.True(JsonNode.Parse(CodesFile(config))!["pending_handover"] is not null && !codes.Verify(old), "made, the kept state not dropped yet");
            Check.Equal("finished", new RecoveryCodes(config).SettleHandover(new AccountStore(config).LastHandover));
            Check.True(!codes.Verify(old) && JsonNode.Parse(CodesFile(config))!["pending_handover"] is null && new AccountStore(config).Accounts().Single(account => account.Id == helper.Id).Role == Role.Owner, "the handover stands with its new codes");

            // Codes the owner made after a handover that stopped are never taken back by a late call.
            var late = codes.PrepareRotation()!;
            late.Commit();
            var fresh = codes.RegenerateCodes()[0];
            late.Undo!();
            Check.True(codes.Verify(fresh) && codes.SettleHandover("") == "", "newer codes carry nothing to take back");
        }
        finally { BackupSecrets.Iterations = before; }
    }

    private static void FailedWrites()
    {
        using var temp = new Sandbox();
        var config = Path.Combine(temp.Path, "config");
        long now = 1_800_000_000;
        var accounts = new AccountStore(config, () => now);
        var owner = accounts.CreateOwner("owner", OwnerPassword);
        var helper = accounts.CreateUser("helper", HelperPassword, Role.Admin);
        var key = accounts.CreateKey("cron", "script", Role.Admin).Key;
        var session = accounts.IssueSession(owner.Id);

        void Fails(string what, Action change)
        {
            var was = Of(accounts);
            accounts.BeforeWrite = () => throw new IOException("disk full");
            var refused = false;
            try { change(); }
            catch (AccountException error) { refused = error.NotSaved && error.Message.Contains("Nothing was changed", StringComparison.Ordinal); }
            finally { accounts.BeforeWrite = null; }
            Check.True(refused, what + ": a failed write is an AccountException in plain words");
            Check.True(Of(accounts) == was, what + ": memory is as it was");
            MemoryIsDisk(accounts, config, what);
        }

        Fails("admin token", () => accounts.RegenerateAdminToken());
        Fails("new instance secrets", () => accounts.RotateInstanceSecrets(owner.Id, accounts.EpochOf(owner.Id) ?? 0, issueSession: true));
        Check.True(accounts.ValidateSession(session) is not null, "the session key was not replaced");
        Fails("key create", () => accounts.CreateKey("late", "script", Role.Guest));
        Fails("key revoke", () => accounts.RevokeKey(key.Id));
        Fails("account create", () => accounts.CreateUser("late", "late-password-1", Role.Guest));
        Fails("password change", () => accounts.ChangePassword(helper.Id, HelperPassword, "helper-password-2"));
        Check.True(accounts.VerifyPassword("helper", HelperPassword) is not null, "the old password still signs in");

        // Two-factor: on, off, the owner's reset of another account.
        var secret = accounts.BeginTwoFactor(helper.Id, HelperPassword).Secret;
        string Code() => Totp.Code(Totp.FromBase32(secret)!, Totp.Step(now));
        Fails("two-factor confirm", () => accounts.ConfirmTwoFactor(helper.Id, Code()));
        Check.True(accounts.TwoFactor(helper.Id) is { Enabled: false, Pending: true }, "two-factor is not on, the set-up still waits");
        accounts.ConfirmTwoFactor(helper.Id, Code());
        now += 60;
        Fails("two-factor off", () => accounts.DisableTwoFactor(helper.Id, HelperPassword, Code()));
        Fails("two-factor reset by the owner", () => accounts.ResetTwoFactor(helper.Id));
        Check.True(accounts.TwoFactor(helper.Id).Enabled, "two-factor is still on");
        // The code of the failed attempt was not spent: the same one switches it off.
        accounts.DisableTwoFactor(helper.Id, HelperPassword, Code());

        // The owner reset on the server, with a handover open.
        accounts.StartOwnerTransfer(owner.Id, helper.Id, OwnerPassword, "");
        var changed = 0; accounts.OwnerChanged = _ => changed++;
        Fails("owner reset", () => accounts.ResetOwnerLogin());
        Check.True(accounts.PendingOwnerTransfer() is not null && !accounts.SetupCodeRequired && !accounts.ResetApplied && changed == 0 && accounts.VerifyPassword("owner", OwnerPassword) is not null,
            "the owner reset changed nothing: password, setup code, marker, the open handover, the hook");
        Fails("owner recovery", () => accounts.RecoverOwner("recovered-password-1"));
        Fails("owner handover", () => accounts.CompleteOwnerTransfer(helper.Id, HelperPassword, ""));
        Check.True(accounts.PendingOwnerTransfer() is not null && changed == 0, "the handover is still open and the hook did not run");

        // The external owner's password.
        accounts.RebindExternalOwner("olga");
        Fails("external owner's password", () => accounts.SetExternalOwnerPassword(owner.Id, "portal-owner-password-1"));
        Check.True(accounts.VerifyPassword("olga", "portal-owner-password-1") is null, "the password was not set");
    }
}

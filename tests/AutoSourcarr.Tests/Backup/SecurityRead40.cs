using System.Net;
using System.Net.Http.Json;
using System.Text;
using System.Text.Json.Nodes;
using AutoSourcarr.Core.Accounts;
using AutoSourcarr.Core.Backup;
using AutoSourcarr.Core.Connections;
using AutoSourcarr.Core.Connections.Types;
using AutoSourcarr.Core.Settings;
using AutoSourcarr.Tests.Api;
using AutoSourcarr.Tests.Connections;
using Microsoft.Data.Sqlite;

namespace AutoSourcarr.Tests.Backup;

/// <summary>
/// 0.6.1 (audit s40): the findings of the security read of the 0.6.1 features. Each test names the finding it holds
/// closed. The waiting cases run with real requests that wait in the real sign-in slow-down.
/// </summary>
internal static class SecurityRead40
{
    private const string OwnerPassword = RecoveryCodeTests.OwnerPassword, HelperPassword = "helper-password-1";

    public static void Register(TestSuite suite)
    {
        suite.Add("backup recovery codes: a request of the old owner that waited in the sign-in slow-down during an owner handover gets no codes and replaces none; an old code no longer recovers the owner; owner recovery says what stays valid and alerts; a script key cannot switch notifications off (settings); an armed restore with the accounts is cancelled by a handover", () => WaitingOwner().GetAwaiter().GetResult());
        suite.Add("backup recovery codes restore: opened secrets belong to the owner who opened them (a handover, an owner recovery or AUTH_RESET_OWNER ends them, at arming and at the start); a secret that differs from the current one comes back only when ticked; the preview names what the accounts of the backup turn back", RestoreBelongsToOwner);
        suite.Add("accounts: wrong two-factor codes are bounded per account over all addresses (10, then a pause that doubles); a recovery code and a known address still get through; 70 guesses in the first 24 hours", SecondFactorBound);
        suite.Add("accounts sign-in: a handover ends with a password change or sign-out of either account; a new session key raises every account's epoch; a request that waited is refused after the account changed; the slow-down folds names like the account lookup", AccountChanges);
        suite.Add("connections: a webhook address is a secret (encrypted, not listed, not in a backup's settings, moved on load), a changed address drops the other saved secrets, and the Discord, webhook and mail tests quote nothing the other side said", WebhookAddress);
    }

    private static JsonObject UserRow(string config, string name) =>
        JsonNode.Parse(RecoveryCodeTests.AccountsFile(config))!["users"]!.AsArray().Select(row => row!.AsObject()).Single(row => row["name"]!.GetValue<string>() == name);

    // ---- findings 1, 5, 6, 8, 11 and 2 (through the app) ---------------------------------------------------------

    private static async Task WaitingOwner()
    {
        using var temp = new Sandbox();
        var settings = BackupTests.Settings(temp) with { AuthMethod = "forms" };
        var app = await BackupTests.StartAsync(temp, settings);
        try
        {
            var access = app.Runtime.Access!;
            var accounts = access.Accounts;
            var recovery = (RecoveryCodes)access.RecoveryCodes!;
            var owner = accounts.CreateOwner("owner", OwnerPassword);
            var helper = accounts.CreateUser("helper", HelperPassword, Role.Admin);
            var script = accounts.CreateKey("cron", "script", Role.Admin).Secret;
            using var ownerClient = app.Client(session: accounts.IssueSession(owner.Id));

            // Finding 11: the notification switches follow the backup schedule's rule (an account, not a script key).
            using (var scriptClient = app.Client())
            {
                scriptClient.DefaultRequestHeaders.TryAddWithoutValidation("X-Api-Key", script);
                async Task<HttpResponseMessage> Save(HttpClient client, JsonObject values)
                {
                    var revision = (await BackupTests.Json(await client.GetAsync("/api/v1/settings"), HttpStatusCode.OK))["revision"]!.GetValue<string>();
                    return await client.PutAsync("/api/v1/settings", new StringContent(new JsonObject { ["revision"] = revision, ["values"] = values }.ToJsonString(), Encoding.UTF8, "application/json"));
                }
                foreach (var change in new[] { new JsonObject { ["NOTIFICATIONS_ENABLED"] = false }, new JsonObject { ["PUSH_ENABLED"] = false }, new JsonObject { ["NOTIFICATION_GROUP_SECONDS"] = 86400 }, new JsonObject { ["NOTIFICATION_QUIET_HOURS"] = "00:00-23:59" } })
                {
                    var refused = await Save(scriptClient, (JsonObject)change.DeepClone());
                    Check.True(refused.StatusCode == HttpStatusCode.Forbidden && (await refused.Content.ReadAsStringAsync()).Contains("not a script key", StringComparison.Ordinal), "a script key is refused: " + change.ToJsonString() + " " + (int)refused.StatusCode);
                }
                Check.Equal(HttpStatusCode.OK, (await Save(scriptClient, new JsonObject { ["NOTIFICATIONS_ENABLED"] = true })).StatusCode); // unchanged value: no change
                Check.Equal(HttpStatusCode.OK, (await Save(ownerClient, new JsonObject { ["PUSH_ENABLED"] = false })).StatusCode);
                Check.True(access.Log.Snapshot("notifications-changed")["items"]!.AsArray().Any(row => row!["user"]!.GetValue<string>() == "owner" && row["detail"]!.GetValue<string>().Contains("PUSH_ENABLED = false", StringComparison.Ordinal)),
                    "switching notifications off is in the security log with the user");
            }

            var codes = RecoveryCodeTests.CodesOf(await BackupTests.Json(await ownerClient.PostAsJsonAsync("/api/v1/recovery-codes/generate", new { password = OwnerPassword }), HttpStatusCode.OK));
            access.Throttle.Succeeded("", "owner");

            // Finding 1. Four counted attempts: the next requests of this name wait 2 s and 4 s in the slow-down, as
            // a burst of the owner's own requests makes them wait. Both carry the right password.
            for (var attempt = 0; attempt < 4; attempt++) access.Throttle.Before("", "owner");
            var view = ownerClient.PostAsJsonAsync("/api/v1/recovery-codes/view", new { password = OwnerPassword });
            await Task.Delay(150);
            var regenerate = ownerClient.PostAsJsonAsync("/api/v1/recovery-codes/regenerate", new { password = OwnerPassword, confirm = true });
            await Task.Delay(350);
            Check.True(!view.IsCompleted && !regenerate.IsCompleted, "both requests wait in the slow-down");
            // Meanwhile the handover is confirmed, exactly as its route does it (new codes inside the handover's step).
            accounts.StartOwnerTransfer(owner.Id, helper.Id, OwnerPassword, "");
            accounts.CompleteOwnerTransfer(helper.Id, HelperPassword, "", out _, () => recovery.Regenerate("owner transfer"));
            var fresh = recovery.View().ToArray();
            Check.True(!fresh.Intersect(codes).Any() && accounts.Accounts().Single(account => account.Id == helper.Id).Role == Role.Owner, "the handover replaced the codes");
            using var viewed = await view; using var regenerated = await regenerate;
            var viewedText = await viewed.Content.ReadAsStringAsync(); var regeneratedText = await regenerated.Content.ReadAsStringAsync();
            Check.True(viewed.StatusCode == HttpStatusCode.Forbidden && regenerated.StatusCode == HttpStatusCode.Forbidden, "the waiting requests are refused: " + (int)viewed.StatusCode + " " + (int)regenerated.StatusCode + " " + viewedText);
            foreach (var code in fresh) Check.True(!viewedText.Contains(code, StringComparison.Ordinal) && !regeneratedText.Contains(code, StringComparison.Ordinal), "no new code in a refused answer");
            Check.True(recovery.View().SequenceEqual(fresh), "the refused regenerate replaced nothing");
            Check.True(!accounts.StillOwner(owner.Id, accounts.EpochOf(owner.Id)!.Value) && !accounts.AsOwner(owner.Id, accounts.EpochOf(owner.Id)!.Value, () => throw new InvalidOperationException("ran")), "the old owner runs no owner action");
            // An old code, checked under the handover's lock, no longer recovers the owner.
            Check.True(accounts.RecoverOwner("stolen-back-password-1", () => recovery.Verify(codes[0]), out _) is null && accounts.VerifyPassword("helper", HelperPassword) is { Role: Role.Owner }, "an old code changes nothing");

            // Findings 5, 6 and 8: recovery with a current code says what stays valid, alerts, marks the codes, and raises every epoch.
            access.Throttle.Succeeded("", "(owner recovery)");
            var epochs = accounts.Accounts().ToDictionary(account => account.Id, account => account.SessionEpoch);
            using var visitor = app.Client();
            var recovered = await BackupTests.Json(await visitor.PostAsJsonAsync("/api/v1/auth/owner-recovery", new { recovery_code = fresh[1], password = "recovered-password-1" }), HttpStatusCode.OK);
            Check.True(recovered["still_valid"]!["api_keys"]!.GetValue<int>() == 1 && recovered["still_valid"]!["admin_accounts"]!.AsArray().Single()!.GetValue<string>() == "owner"
                && recovered["still_valid"]!["backup_recovery_codes"]!.GetValue<int>() == 8 && recovered["message"]!.GetValue<string>().Contains("can repeat this recovery", StringComparison.Ordinal)
                && recovered["next_steps"]!.AsArray().Count == 4, recovered.ToJsonString());
            Check.True(accounts.Accounts().All(account => account.SessionEpoch > epochs[account.Id]), "a new session key raises the epoch of every account");
            Check.True(recovery.Status()["regenerate_advised"]!.GetValue<bool>(), "the codes are marked: one was used for a recovery");
            var alert = app.Runtime.Errors.Snapshot(100, includeResolved: false)["items"]!.AsArray().Select(row => row!.AsObject()).Single(row => row["key"]!.GetValue<string>() == "failed-login-burst");
            Check.True(alert["message"]!.GetValue<string>().Contains("recovered with a backup recovery code", StringComparison.Ordinal) && !fresh.Any(code => alert.ToJsonString().Contains(code, StringComparison.Ordinal)), alert["message"]!.GetValue<string>());
            Check.True(access.Log.Snapshot("owner-recovered")["items"]!.AsArray().Any(row => row!["detail"]!.GetValue<string>().Contains("Not ended by this", StringComparison.Ordinal)), "the security log names what stays");

            // Finding 8: new codes say what the old ones exposed and tell the admins.
            access.Throttle.Succeeded("", "helper");
            using var helperClient = app.Client(session: accounts.IssueSession(helper.Id));
            var again = await BackupTests.Json(await helperClient.PostAsJsonAsync("/api/v1/recovery-codes/regenerate", new { password = "recovered-password-1", confirm = true }), HttpStatusCode.OK);
            Check.True(again["message"]!.GetValue<string>().Contains("authenticator secrets", StringComparison.Ordinal) && again["still_valid"]!.AsArray().Count == RecoveryCodesStillValid && !recovery.Status()["regenerate_advised"]!.GetValue<bool>(), again["message"]!.GetValue<string>());
            var current = RecoveryCodeTests.CodesOf(again);

            // Finding 2, through the app: the owner arms a restore that takes the accounts; a handover cancels it.
            using var newOwner = app.Client(session: accounts.IssueSession(helper.Id));
            var created = await BackupTests.Json(await newOwner.PostAsJsonAsync("/api/v1/backups", new { }), HttpStatusCode.Accepted);
            Check.Equal("completed", (await BackupTests.Finished(app, created["task_id"]!.GetValue<string>())).State);
            var id = (await BackupTests.Json(await newOwner.GetAsync("/api/v1/backups"), HttpStatusCode.OK))["items"]![0]!["id"]!.GetValue<string>();
            var preview = await BackupTests.Json(await newOwner.PostAsJsonAsync("/api/v1/backups/restore/preview", new { backup_id = id }), HttpStatusCode.OK);
            var stage = preview["stage_id"]!.GetValue<string>(); var token = preview["preview_token"]!.GetValue<string>();
            access.Throttle.Succeeded("", "helper");
            var opened = await BackupTests.Json(await newOwner.PostAsJsonAsync("/api/v1/recovery-codes/restore-unlock",
                new { stage_id = stage, preview_token = token, recovery_code = current[0], take_accounts = true, password = "recovered-password-1" }), HttpStatusCode.OK);
            Check.True(opened["message"]!.GetValue<string>().Contains("brings back the passwords and the two-factor state", StringComparison.Ordinal) && opened["accounts_changes"] is JsonObject && opened["differs_from_current"] is JsonArray, opened.ToJsonString());
            var armed = await BackupTests.Json(await newOwner.PostAsJsonAsync("/api/v1/backups/restore/apply", new { stage_id = stage, preview_token = token, confirm = true }), HttpStatusCode.OK);
            Check.True(armed["armed"]!.GetValue<bool>() && app.Runtime.WritesRefused is not null, armed.ToJsonString());
            accounts.StartOwnerTransfer(helper.Id, owner.Id, "recovered-password-1", "");
            accounts.CompleteOwnerTransfer(owner.Id, OwnerPassword, "", out _, null);
            for (var attempt = 0; attempt < 100 && app.Runtime.WritesRefused is not null; attempt++) await Task.Delay(50);
            using var back = app.Client(session: accounts.IssueSession(owner.Id));
            var list = await BackupTests.Json(await back.GetAsync("/api/v1/backups"), HttpStatusCode.OK);
            Check.True(list["restore_pending"] is null && app.Runtime.WritesRefused is null && !File.Exists(Path.Combine(settings.DataDir, "backups", "staged", stage, "secrets.open"))
                && !Directory.EnumerateFiles(settings.DataDir, "secrets.open", SearchOption.AllDirectories).Any(), "the armed restore is cancelled and its opened secrets are gone");
            Check.True(app.Runtime.Tasks.Snapshot().ToJsonString().Contains("Restore cancelled", StringComparison.Ordinal)
                && app.Runtime.Errors.Snapshot(100, includeResolved: false).ToJsonString().Contains("armed for the next start was cancelled", StringComparison.Ordinal), "Tasks and Status say so");
        }
        finally { await BackupTests.StopAsync(app); }
    }

    private const int RecoveryCodesStillValid = 7;

    // ---- findings 2 and 7 (the store) ---------------------------------------------------------------------------

    private sealed class Clock : TimeProvider
    {
        public DateTimeOffset Now = DateTimeOffset.UtcNow;
        public override DateTimeOffset GetUtcNow() => Now;
    }

    private static void RestoreBelongsToOwner()
    {
        using var temp = new Sandbox();
        using var a = RecoveryCodeTests.Make(temp, "a", RecoveryCodeTests.SecretA, populated: true);
        var accountsA = new AccountStore(a.Config);
        var ownerA = accountsA.CreateOwner("owner", OwnerPassword);
        accountsA.CreateUser("old-helper", HelperPassword, Role.Admin);
        var codes = a.Store.Codes.Generate();
        var raw = File.ReadAllBytes(a.Store.FilePath(a.Store.Create("manual").Id));

        var data = Path.Combine(temp.Path, "b-data"); var config = Path.Combine(temp.Path, "b-config");
        using var database = BackupTests.Clean(data);
        BackupTests.WriteConfig(config, "de", "instance-b-password-55d1", false);
        var clock = new Clock();
        var store = new InstanceBackupStore(data, config, database, "0.6.1-test", clock);
        var accounts = new AccountStore(config);
        var owner = accounts.CreateOwner("local-owner", "local-owner-password");
        var admin = accounts.CreateUser("local-admin", "local-admin-password", Role.Admin);
        string OpenFile(string stage) => Path.Combine(store.Staged, stage, "secrets.open");
        (string Stage, string Token, JsonObject Opened) Open(bool take, Func<bool>? stillOwner = null)
        {
            var preview = store.Stage(raw, null, "upload");
            var stage = preview["stage_id"]!.GetValue<string>(); var token = preview["preview_token"]!.GetValue<string>();
            return (stage, token, store.UnlockSecrets(stage, token, codes[0], take, stillOwner));
        }
        void Handover()
        {
            var from = accounts.Accounts().Single(account => account.Role == Role.Owner); var to = accounts.Accounts().Single(account => account.Role == Role.Admin);
            accounts.StartOwnerTransfer(from.Id, to.Id, from.Name + "-password", "");
            accounts.CompleteOwnerTransfer(to.Id, to.Name + "-password", "", out _);
        }

        // Finding 7: the preview names what differs and what the accounts of the backup turn back (names only).
        var first = Open(take: true);
        Check.True(first.Opened["differs_from_current"]!.AsArray().Single()!.GetValue<string>() == "settings.MAIN_SUWAYOMI_PASSWORD", first.Opened.ToJsonString());
        var changes = first.Opened["accounts_changes"]!.AsObject();
        Check.True(changes["removed"]!.AsArray().Select(node => node!.GetValue<string>()).Order().SequenceEqual(new[] { "local-admin", "local-owner" })
            && changes["come_back"]!.AsArray().Select(node => node!.GetValue<string>()).Order().SequenceEqual(new[] { "old-helper", "owner" })
            && first.Opened["message"]!.GetValue<string>().Contains("brings back the passwords and the two-factor state from", StringComparison.Ordinal), first.Opened.ToJsonString());
        Check.True(!first.Opened.ToJsonString().Contains(RecoveryCodeTests.SecretA, StringComparison.Ordinal) && !first.Opened.ToJsonString().Contains("pbkdf2", StringComparison.OrdinalIgnoreCase), "no value in the preview");

        // Finding 1 in the store: the caller is asked again under the lock, at unlock and at arming.
        var notOwner = Check.Throws<BackupRefusedException>(() => Open(take: true, stillOwner: () => false));
        Check.True(notOwner.Status == 403 && !Directory.EnumerateFiles(store.Staged, "secrets.open", SearchOption.AllDirectories).Any(), notOwner.Message);
        var second = Open(take: true, stillOwner: () => true);
        Check.Equal(403, Check.Throws<BackupRefusedException>(() => store.Arm(second.Stage, second.Token, () => false)).Status);

        // Finding 2: opened before a handover, armed after it: refused, and the opened secrets are dropped.
        Handover();
        var stale = Check.Throws<BackupRefusedException>(() => store.Arm(second.Stage, second.Token, () => true));
        Check.True(stale.Status == 409 && stale.Message.Contains("changed after this restore's secrets were opened", StringComparison.Ordinal) && !File.Exists(OpenFile(second.Stage)) && store.PendingRestore() is null, stale.Message);

        // Opened secrets wait 30 minutes for the arming, not days.
        var late = Open(take: false);
        clock.Now += InstanceBackupStore.OpenedLifetime + TimeSpan.FromSeconds(1);
        Check.True(Check.Throws<BackupRefusedException>(() => store.Arm(late.Stage, late.Token, () => true)).Message.Contains("more than 30 minutes ago", StringComparison.Ordinal) && !File.Exists(OpenFile(late.Stage)), "expired");

        // Armed before a handover, with nothing that cancelled it (the store was busy): the start refuses it.
        var armed = Open(take: true);
        store.Arm(armed.Stage, armed.Token, () => true);
        Handover();
        var before = RecoveryCodeTests.AccountsFile(config);
        SqliteConnection.ClearAllPools();
        var refused = store.ApplyAtStart()!;
        Check.True(refused["status"]!.GetValue<string>() == "failed" && refused["error"]!.GetValue<string>().Contains("changed after this restore's secrets were opened", StringComparison.Ordinal)
            && refused["message"]!.GetValue<string>().Contains("was not applied", StringComparison.Ordinal), refused.ToJsonString());
        Check.True(before.SequenceEqual(RecoveryCodeTests.AccountsFile(config)) && store.PendingRestore() is null && accounts.FindByName("owner") is null, "nothing of it was applied; the accounts are the live ones");

        // AUTH_RESET_OWNER at the start that would apply it: refused too (the reset runs after the restore step).
        var reset = Open(take: true);
        store.Arm(reset.Stage, reset.Token, () => true);
        SqliteConnection.ClearAllPools();
        var resetResult = store.ApplyAtStart(null, null, ownerReset: true)!;
        Check.True(resetResult["status"]!.GetValue<string>() == "failed" && resetResult["error"]!.GetValue<string>().Contains("AUTH_RESET_OWNER", StringComparison.Ordinal), resetResult.ToJsonString());

        // With the app's hook: owner recovery and the owner reset close opened stages and disarm an armed one at once.
        accounts.OwnerChanged = reason => Check.True(store.CancelOwnerBound(reason, TimeSpan.FromSeconds(5)) is { Stages: > 0 }, "cancelled: " + reason);
        var waiting = Open(take: true);
        store.Arm(waiting.Stage, waiting.Token, () => true);
        Check.True(store.PendingRestore() is not null && File.Exists(OpenFile(waiting.Stage)), "armed");
        accounts.RecoverOwner("recovered-password-1");
        var cancelled = JsonNode.Parse(File.ReadAllText(Path.Combine(store.Staged, waiting.Stage, "stage.json")))!["secrets"]!.AsObject();
        Check.True(store.PendingRestore() is null && !File.Exists(OpenFile(waiting.Stage)) && cancelled["unlocked"]!.GetValue<bool>() == false
            && cancelled["cancelled"]!.GetValue<string>().Contains("recovered with a backup recovery code", StringComparison.Ordinal), cancelled.ToJsonString());
        SqliteConnection.ClearAllPools();
        Check.True(store.ApplyAtStart() is null, "nothing is applied at the next start");
        var resetStage = Open(take: false);
        accounts.ResetOwnerLogin();
        Check.True(!File.Exists(OpenFile(resetStage.Stage)), "the owner reset closes opened secrets");
        accounts.OwnerChanged = null;

        // Finding 7: not ticked, the secret that differs stays; ticked, it comes back.
        accounts.CreateOwner("local-owner", "local-owner-password-2", JsonNode.Parse(RecoveryCodeTests.AccountsFile(config))!["setup_code"]!.GetValue<string>());
        var kept = Open(take: false);
        store.Arm(kept.Stage, kept.Token, () => true);
        SqliteConnection.ClearAllPools();
        var keptResult = store.ApplyAtStart()!;
        Check.True(keptResult["status"]!.GetValue<string>() == "restored" && keptResult["secrets"]!["left_as_they_are"]!.AsArray().Single()!.GetValue<string>() == "settings.MAIN_SUWAYOMI_PASSWORD"
            && keptResult["message"]!.GetValue<string>().Contains("left as they are", StringComparison.Ordinal), keptResult.ToJsonString());
        Check.Equal("instance-b-password-55d1", new ConfigStore(config).Load().Settings["MAIN_SUWAYOMI_PASSWORD"]);
        var ticked = Open(take: false);
        store.Arm(ticked.Stage, ticked.Token, () => true, ["settings.MAIN_SUWAYOMI_PASSWORD", "settings.NOT_IN_THE_BACKUP"]);
        SqliteConnection.ClearAllPools();
        Check.Equal("restored", store.ApplyAtStart()!["status"]!.GetValue<string>());
        Check.Equal(RecoveryCodeTests.SecretA, new ConfigStore(config).Load().Settings["MAIN_SUWAYOMI_PASSWORD"]);

        // The tokens that open this instance count as differing also when this instance has none; the admin token needs the accounts too.
        var secrets = SettingsSecrets.Open(config, create: false);
        var payload = new JsonObject { ["settings"] = new JsonObject { ["settings"] = new JsonObject { ["ADMIN_TOKEN"] = "token-from-the-backup", ["AUTOSOURCARR_READER_API_TOKEN"] = "reader-from-the-backup", ["COMICVINE_API_KEY"] = "key-from-the-backup" } } };
        var differs = new List<string>();
        var document = new ConfigDocument();
        Check.True(BackupSecrets.ApplySettings(payload, document, new ConfigDocument(), secrets, takeAccounts: true, [], differs).SequenceEqual(new[] { "settings.COMICVINE_API_KEY" })
            && differs.Order().SequenceEqual(new[] { "settings.ADMIN_TOKEN", "settings.AUTOSOURCARR_READER_API_TOKEN" }) && document.Settings.Secrets.Count == 1, string.Join(",", differs));
        Check.True(BackupSecrets.ApplySettings(payload, new ConfigDocument(), new ConfigDocument(), secrets, takeAccounts: false, ["settings.ADMIN_TOKEN", "settings.AUTOSOURCARR_READER_API_TOKEN"], null)
            .Order().SequenceEqual(new[] { "settings.AUTOSOURCARR_READER_API_TOKEN", "settings.COMICVINE_API_KEY" }), "ADMIN_TOKEN is a sign-in setting: only with the accounts");
        _ = ownerA; _ = owner; _ = admin;
    }

    // ---- finding 3 --------------------------------------------------------------------------------------------

    private static void SecondFactorBound()
    {
        using var temp = new Sandbox();
        long now = 1_800_000_000;
        var store = new AccountStore(temp.Path, () => now);
        var alerts = new List<string>();
        store.Alert = message => { lock (alerts) alerts.Add(message); };
        var account = store.CreateOwner("owner", OwnerPassword);
        var (secret, _) = store.BeginTwoFactor(account.Id, OwnerPassword);
        var key = Totp.FromBase32(secret)!;
        var recovery = store.ConfirmTwoFactor(account.Id, Totp.Code(key, Totp.Step(now)));
        var epoch = store.EpochOf(account.Id)!.Value;
        string Right() => Totp.Code(key, Totp.Step(now));
        string Wrong()
        {
            var valid = new[] { -1, 0, 1 }.Select(offset => Totp.Code(key, Totp.Step(now) + offset)).ToHashSet();
            return Enumerable.Range(0, 10).Select(index => (111111 * index).ToString("000000", System.Globalization.CultureInfo.InvariantCulture)).First(code => !valid.Contains(code));
        }

        now += 60;
        for (var guess = 0; guess < AccountStore.WrongCodeLimit; guess++) Check.Equal(SecondFactor.None, store.SecondStep(account.Id, epoch, Wrong()));
        var pausedAt = now;
        Check.Equal(pausedAt + 900, store.SecondFactorPausedUntil(account.Id));
        // The pause: the right code is not looked at, on the login step and on every other route that takes a code.
        var paused = Check.Throws<AccountException>(() => store.SecondStep(account.Id, epoch, Right()));
        Check.True(paused.Paused && !paused.Credentials && paused.Message.Contains("recovery code", StringComparison.Ordinal), paused.Message);
        Check.True(Check.Throws<AccountException>(() => store.ChangePassword(account.Id, OwnerPassword, "another-password-1", Right())).Paused, "the password change too");
        Check.True(Check.Throws<AccountException>(() => store.VerifySecondFactor(account.Id, Right(), allowRecoveryCode: false)).Paused, "and the fresh check of the recovery-code routes");
        Check.True(Check.Throws<AccountException>(() => store.ChangePassword(account.Id, "wrong-password", "another-password-1", Right())).Credentials, "a wrong password still answers as a wrong password");
        // Nobody is locked out: an address the account signed in from before is counted on its own, and a recovery code passes.
        Check.Equal(0L, store.SecondFactorPausedUntil(account.Id, knownAddress: true));
        Check.Equal(SecondFactor.Code, store.SecondStep(account.Id, epoch, Right(), knownAddress: true));
        Check.Equal(SecondFactor.RecoveryCode, store.SecondStep(account.Id, epoch, recovery[0]));
        for (var wait = 0; wait < 100 && alerts.Count == 0; wait++) Thread.Sleep(20);
        lock (alerts) Check.True(alerts.Count == 1 && alerts[0].Contains("Wrong two-factor codes for owner", StringComparison.Ordinal) && alerts[0].Contains("password", StringComparison.Ordinal), string.Join("|", alerts));
        // It ends by itself; the next pause is twice as long; a right code forgets it.
        now = pausedAt + 901;
        for (var guess = 0; guess < AccountStore.WrongCodeLimit; guess++) Check.Equal(SecondFactor.None, store.SecondStep(account.Id, epoch, Wrong()));
        Check.Equal(now + 1800, store.SecondFactorPausedUntil(account.Id));
        now += 1801;
        Check.Equal(SecondFactor.Code, store.SecondStep(account.Id, epoch, Right()));
        for (var guess = 0; guess < AccountStore.WrongCodeLimit; guess++) Check.Equal(SecondFactor.None, store.SecondStep(account.Id, epoch, Wrong()));
        Check.Equal(now + 900, store.SecondFactorPausedUntil(account.Id));

        // The arithmetic of the comment: guessing as fast as the bound allows, for 24 hours, from any number of addresses.
        var fresh = new AccountStore(Path.Combine(temp.Path, "second"), () => now);
        var other = fresh.CreateOwner("owner", OwnerPassword);
        var (otherSecret, _) = fresh.BeginTwoFactor(other.Id, OwnerPassword);
        key = Totp.FromBase32(otherSecret)!;
        fresh.ConfirmTwoFactor(other.Id, Totp.Code(key, Totp.Step(now)));
        var start = now; var guesses = 0;
        while (now < start + 86400)
        {
            if (fresh.SecondFactorPausedUntil(other.Id) is > 0 and var until) { now = until; continue; }
            Check.Equal(SecondFactor.None, fresh.VerifySecondFactor(other.Id, Wrong()));
            guesses++;
        }
        Check.Equal(70, guesses);
    }

    // ---- findings 4, 6, 12 and the routes that wait ----------------------------------------------------------------

    private static void AccountChanges()
    {
        using var temp = new Sandbox();
        var store = new AccountStore(temp.Path);
        var owner = store.CreateOwner("owner", OwnerPassword);
        var helper = store.CreateUser("helper", HelperPassword, Role.Admin);
        var guest = store.CreateUser("visitor", "visitor-password-1", Role.Guest);

        // Finding 12: any change of either account's sign-in ends the handover.
        void Start() => store.StartOwnerTransfer(store.Accounts().Single(account => account.Role == Role.Owner).Id, helper.Id, OwnerPassword, "");
        Start();
        Check.True(store.PendingOwnerTransfer() is not null, "started");
        store.ChangePassword(owner.Id, OwnerPassword, OwnerPassword + "-2");
        Check.True(store.PendingOwnerTransfer() is null && Check.Throws<AccountException>(() => store.CompleteOwnerTransfer(helper.Id, HelperPassword, "")).Message.Contains("changed since", StringComparison.Ordinal), "the owner's password change ends it");
        store.ChangePassword(owner.Id, OwnerPassword + "-2", OwnerPassword);
        Start(); store.EndSessions(owner.Id);
        Check.True(store.PendingOwnerTransfer() is null, "the owner's sign-out ends it");
        Start(); store.EndSessions(helper.Id);
        Check.True(store.PendingOwnerTransfer() is null, "the chosen admin's sign-out ends it");
        Start(); store.RotateSessionKey();
        Check.True(store.PendingOwnerTransfer() is null, "a new session key ends it");

        // Finding 6: a new session key raises every account's epoch, in the same write.
        var before = store.Accounts().ToDictionary(account => account.Id, account => account.SessionEpoch);
        var session = store.IssueSession(guest.Id);
        store.RotateSessionKey();
        Check.True(store.Accounts().All(account => account.SessionEpoch == before[account.Id] + 1) && store.ValidateSession(session) is null, "every epoch moved");
        Check.Equal(before[guest.Id] + 1, JsonNode.Parse(File.ReadAllText(Path.Combine(temp.Path, "accounts", "accounts.json")))!["users"]!.AsArray().Single(row => row!["id"]!.GetValue<string>() == guest.Id)!["session_epoch"]!.GetValue<long>());
        var ownerEpoch = store.EpochOf(owner.Id)!.Value;
        var rotated = store.RotateInstanceSecrets(owner.Id, ownerEpoch, issueSession: true);
        Check.True(rotated.Session is not null && store.ValidateSession(rotated.Session)?.Account.Id == owner.Id && store.EpochOf(owner.Id) == ownerEpoch + 1, "the caller keeps a session, made for the new epoch");
        Check.True(store.RotateInstanceSecrets(owner.Id, ownerEpoch, issueSession: true).Session is null, "not for a caller whose sign-in had changed before");

        // The routes that wait: the action runs only while the session epoch the request came with is still the account's.
        var epoch = store.EpochOf(helper.Id)!.Value;
        store.BeginTwoFactor(helper.Id, HelperPassword);
        Check.Equal(7, store.Unchanged(helper.Id, epoch, () => 7));
        store.ChangePassword(helper.Id, HelperPassword, HelperPassword + "-2");
        Check.True(Check.Throws<AccountException>(() => store.Unchanged(helper.Id, epoch, () => 7)).Message.Contains("changed while this request was waiting", StringComparison.Ordinal), "refused after the change");
        Check.True(!store.TwoFactor(helper.Id).Pending, "a two-factor set-up started under the old password is gone");
        Check.True(store.StillOwner(owner.Id, store.EpochOf(owner.Id)!.Value) && !store.StillOwner(owner.Id, 0) && !store.StillOwner(helper.Id, store.EpochOf(helper.Id)!.Value), "owner and epoch");
        Check.True(store.RecoverOwner("recovered-password-1", () => false, out var token) is null && token.Length == 0 && store.VerifyPassword("owner", OwnerPassword) is not null, "a code that is not valid changes nothing");

        // Finding 4: the slow-down folds a name exactly as the lookup compares it. (Run on .NET 10: the lookup does not take
        // long s or dotless i for s or i, as the report feared, but it does take the micro sign for the Greek mu, and
        // 58 more such pairs up to U+052F, which the lower-case key kept apart.)
        const string micro = "\u00B5ser", mu = "\u03BCser", capital = "\u039Cser";
        store.CreateUser(mu, "greek-password-1", Role.Guest);
        Check.True(store.FindByName(micro) is { } found && found.Name == mu && store.VerifyPassword(capital, "greek-password-1") is not null, "the lookup takes the three spellings for one account");
        Check.True(micro.ToLowerInvariant() != mu.ToLowerInvariant(), "the lower-case form keeps them apart");
        Check.True(LoginThrottle.NameKey(micro) == LoginThrottle.NameKey(mu) && LoginThrottle.NameKey(" " + capital + " ") == LoginThrottle.NameKey(mu), "one key");
        var texts = Enumerable.Range(0, char.MaxValue + 1).Select(value => ((char)value).ToString()).ToArray();
        for (var value = 0; value <= char.MaxValue; value++)
        {
            if (char.IsSurrogate((char)value)) continue;
            // Every digit and letter of the Latin, Greek and Cyrillic blocks against every character: what the lookup takes for the same has the same key.
            for (var other = 0x30; other <= 0x52F; other++)
                if (string.Equals(texts[value], texts[other], StringComparison.OrdinalIgnoreCase))
                    Check.True(LoginThrottle.NameKey("a" + texts[value]) == LoginThrottle.NameKey("a" + texts[other]), "same account, two keys: U+" + value.ToString("X4", System.Globalization.CultureInfo.InvariantCulture) + " and U+" + other.ToString("X4", System.Globalization.CultureInfo.InvariantCulture));
        }
        var throttle = new LoginThrottle();
        var spellings = new[] { mu, micro, capital, mu.ToUpperInvariant() };
        for (var attempt = 0; attempt < LoginThrottle.AttemptLimit; attempt++) Check.True(throttle.Before("203.0.113.9", spellings[attempt % spellings.Length]) is not null, "attempt " + attempt);
        foreach (var spelling in spellings) Check.True(throttle.Before("203.0.113.9", spelling) is null, "one limit for every spelling");
        throttle.Succeeded("198.51.100.4", mu);
        Check.True(throttle.KnownGood("198.51.100.4", micro) && !throttle.KnownGood("203.0.113.9", mu), "known addresses follow the same key");
    }

    // ---- findings 9 and 10 ------------------------------------------------------------------------------------

    private sealed class Answering(Func<HttpRequestMessage, HttpResponseMessage> answer) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken) => Task.FromResult(answer(request));
    }

    private static void WebhookAddress()
    {
        using var temp = new Sandbox();
        const string address = "http://ntfy.lan/topic-4c1d9e77?token=tk_51b2a7", header = "header-value-9b21", signing = "signing-secret-6aa0";
        var registered = new List<string>();
        HttpResponseMessage reply = ConnectionStoreTests.Json(HttpStatusCode.OK, """{"id":"1","name":"INTERNAL-NAME-7731","channel_id":"2"}""");
        var types = new ConnectionTypes(IntegrationConnectionTypes.All);
        ConnectionStore Open() => new(temp.Path, types, Path.Combine(temp.Path, "data"), registerSecrets: values => registered.AddRange(values.Values.OfType<string>()), handlerFactory: () => new Answering(_ => reply));
        var store = Open();
        var id = store.Add(store.Revision(), "webhook", "ntfy", true, new JsonObject { ["url"] = address, ["header_name"] = "Authorization", ["header_value"] = header, ["signing_secret"] = signing }).Connection!.Id;
        string Disk() => File.ReadAllText(Path.Combine(temp.Path, ConfigStore.FileName));
        var view = store.List().Connections.Single(connection => connection.Id == id);
        Check.True(view.Values["url"]!["set"]!.GetValue<bool>() && !view.Values.ToJsonString().Contains("ntfy.lan", StringComparison.Ordinal), "listed as set, never the address: " + view.Values.ToJsonString());
        Check.True(!Disk().Contains("topic-4c1d9e77", StringComparison.Ordinal) && !Disk().Contains("tk_51b2a7", StringComparison.Ordinal) && registered.Contains(address), "encrypted on disk and known to the scrubber");
        Check.Equal(address, store.Find(id)!.Value("url"));
        var exported = Encoding.UTF8.GetString(BackupSettings.Serialize(BackupSettings.Sanitize(new ConfigStore(temp.Path).ReadDocument()!).Document));
        Check.True(!exported.Contains("ntfy.lan", StringComparison.Ordinal) && !exported.Contains("enc:v1:", StringComparison.Ordinal), "not in a backup's settings");
        Check.Throws<SettingsValidationException>(() => store.Add(store.Revision(), "webhook", "bad", true, new JsonObject { ["url"] = "ftp://ntfy.lan/x" }));
        Check.Throws<SettingsValidationException>(() => store.Add(store.Revision(), "webhook", "bad", true, new JsonObject { ["url"] = "http://user:pass@ntfy.lan/x" }));

        // Kept by marker: nothing moves. Sent again unchanged: nothing moves. Another path on the same host: the other secrets go.
        store.Update(id, store.Revision(), null, null, new JsonObject { ["url"] = new JsonObject { ["set"] = true }, ["header_name"] = "X-Token" });
        Check.True(store.Find(id)!.Value("header_value") == header && store.Find(id)!.Value("url") == address, "kept by marker");
        store.Update(id, store.Revision(), null, null, new JsonObject { ["url"] = address });
        Check.Equal(signing, store.Find(id)!.Value("signing_secret"));
        store.Update(id, store.Revision(), null, null, new JsonObject { ["url"] = "http://ntfy.lan/another-topic", ["header_value"] = new JsonObject { ["set"] = true } });
        Check.True(store.Find(id)!.Value("header_value").Length == 0 && store.Find(id)!.Value("signing_secret").Length == 0 && store.Find(id)!.Value("url") == "http://ntfy.lan/another-topic", "a changed path drops the saved secrets");
        store.Update(id, store.Revision(), null, null, new JsonObject { ["url"] = "http://ntfy.lan/third?token=a", ["header_value"] = header });
        Check.Equal(header, store.Find(id)!.Value("header_value"));

        // Saved by the version before (or restored from an older backup) as a plain value: moved at the next start.
        var document = new ConfigStore(temp.Path).ReadDocument()!;
        document.Connections!.Add(new ConfigConnection { Id = "aaaaaaaaaaaa", Type = "webhook", Label = "old", Enabled = true, Values = new(StringComparer.Ordinal) { ["url"] = "http://gotify.lan/message?token=PLAIN-TOKEN-88" } });
        new ConfigStore(temp.Path).WriteDocument(document);
        Check.True(Disk().Contains("PLAIN-TOKEN-88", StringComparison.Ordinal), "plain before");
        store = Open();
        Check.True(!Disk().Contains("PLAIN-TOKEN-88", StringComparison.Ordinal) && store.Find("aaaaaaaaaaaa")!.Value("url") == "http://gotify.lan/message?token=PLAIN-TOKEN-88"
            && store.List().Connections.Single(connection => connection.Id == "aaaaaaaaaaaa").Values["url"]!["set"]!.GetValue<bool>(), "moved to the encrypted secrets on load");

        // Finding 10: a test answers a fixed text and the time it took, never what the other side said.
        var discord = store.Add(store.Revision(), "discord", "d", true, new JsonObject { ["webhook_url"] = "http://127.0.0.1:9/api/webhooks/1/abcdef" }).Connection!.Id;
        var passed = store.TestAsync(discord, CancellationToken.None).GetAwaiter().GetResult();
        Check.True(passed.Ok && !passed.Message.Contains("INTERNAL-NAME-7731", StringComparison.Ordinal) && passed.Message.Contains(" ms)", StringComparison.Ordinal) && passed.Details?.ToJsonString().Contains("INTERNAL", StringComparison.Ordinal) != true, passed.Message);
        reply = ConnectionStoreTests.Json(HttpStatusCode.InternalServerError, """{"message":"INTERNAL-BODY-5521","name":"INTERNAL-NAME-7731"}""");
        var failed = store.TestAsync(discord, CancellationToken.None).GetAwaiter().GetResult();
        Check.True(!failed.Ok && !failed.Message.Contains("INTERNAL", StringComparison.Ordinal) && failed.Message.Contains("did not answer like a Discord webhook", StringComparison.Ordinal), failed.Message);
        var hook = store.TestAsync(id, CancellationToken.None).GetAwaiter().GetResult();
        Check.True(!hook.Ok && !hook.Message.Contains("INTERNAL", StringComparison.Ordinal) && !hook.Message.Contains("ntfy.lan", StringComparison.Ordinal), hook.Message);
        var mail = store.Add(store.Revision(), "email", "m", true, new JsonObject { ["host"] = "127.0.0.1", ["port"] = "9", ["security"] = "none", ["from"] = "a@example.org", ["to"] = "b@example.org" }).Connection!.Id;
        var unreachable = store.TestAsync(mail, CancellationToken.None).GetAwaiter().GetResult();
        Check.True(!unreachable.Ok && unreachable.Message.StartsWith("The mail server could not be reached, did not offer the chosen security, or refused the sign-in.", StringComparison.Ordinal), unreachable.Message);
    }
}

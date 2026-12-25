using System.Net;
using System.Net.Http.Json;
using System.Text;
using System.Text.Json.Nodes;
using AutoSourcarr.Api.Security;
using AutoSourcarr.Core.Accounts;

namespace AutoSourcarr.Tests.Api;

/// <summary>
/// 0.6.1 (AUTH-7, AUTH-9): two-factor sign-in, its recovery codes, the owner's reset, owner transfer and owner recovery.
/// The store tests run on a stubbed clock; the tests through the app use the real one and only codes that are valid
/// for at least 30 more seconds.
/// </summary>
public static partial class AccessControlTests
{
    private static void RegisterTwoFactor(TestSuite suite)
    {
        suite.Add("sign-in: two-factor codes follow RFC 6238 (SHA-1 test vectors), accept one step early or late and never twice", TotpVectors);
        suite.Add("accounts: two-factor sign-in is off until its set-up is confirmed; the secret is stored encrypted, recovery codes as hashes and each works once", TwoFactorStore);
        suite.Add("accounts: the owner reset and owner recovery clear the owner's two-factor sign-in; only the owner's reset clears another account's", TwoFactorResets);
        suite.Add("accounts: owner transfer needs both people, swaps the roles, ends the sessions of both, expires after 15 minutes and takes only the chosen admin", OwnerTransferStore);
        suite.Add("login: the two-factor challenge lasts 5 minutes, takes 5 codes however many requests come at once, and is spent once by the right one", Challenges);
        suite.Add("accounts: every change of an account's sign-in raises its session epoch and ends an open two-factor login step; a password change with two-factor on needs a code; owner transfer replaces the admin token", SignInEpochs);
        suite.Add("sign-in: two-factor attempts sent at once cannot pass the limit, two right codes at once give one session, and a login step from before a password change is refused", () => TwoFactorRaces().GetAwaiter().GetResult());
        suite.Add("sign-in: with two-factor the password answers a challenge and no session; the code or a recovery code (once) starts it; wrong codes count in the slow-down; no answer, log line or file holds the secret", () => TwoFactorLogin().GetAwaiter().GetResult());
        suite.Add("sign-in: two-factor works with the forms fallback next to external sign-in, is refused in plain words under basic sign-in, and leaves keys and external sign-in alone", () => TwoFactorOtherMethods().GetAwaiter().GetResult());
        suite.Add("security: owner transfer through the app (both confirm, both signed out, both steps logged), refused with external sign-in; owner recovery waits for backup recovery codes", () => OwnerTransferAndRecovery().GetAwaiter().GetResult());
    }

    private static string CodeAt(string secret, long unixSeconds, int stepsAhead = 0) => Totp.Code(Totp.FromBase32(secret)!, Totp.Step(unixSeconds) + stepsAhead);
    private static string Undashed(string code) => code.Replace("-", "", StringComparison.Ordinal);

    private static void TotpVectors()
    {
        // RFC 6238 appendix B, SHA-1 rows (8 digits) and their last 6 digits; RFC 4226 appendix D for the counter values.
        var secret = Encoding.ASCII.GetBytes("12345678901234567890");
        foreach (var (time, expected) in new (long, string)[] { (59, "94287082"), (1111111109, "07081804"), (1111111111, "14050471"), (1234567890, "89005924"), (2000000000, "69279037"), (20000000000, "65353130") })
        {
            Check.Equal(expected, Totp.Code(secret, Totp.Step(time), 8));
            Check.Equal(expected[2..], Totp.Code(secret, Totp.Step(time)));
        }
        var hotp = new[] { "755224", "287082", "359152", "969429", "338314", "254676", "287922", "162583", "399871", "520489" };
        for (var counter = 0; counter < hotp.Length; counter++) Check.Equal(hotp[counter], Totp.Code(secret, counter));
        Check.Equal("GEZDGNBVGY3TQOJQGEZDGNBVGY3TQOJQ", Totp.Base32(secret));
        Check.True(Totp.FromBase32("gezd gnbv-gy3t qojq gezd gnbv gy3t qojq")!.SequenceEqual(secret) && Totp.FromBase32("not base32 !") is null);
        var made = Totp.NewSecret();
        Check.True(made.Length == 32 && Totp.FromBase32(made)!.Length == 20 && made != Totp.NewSecret(), "160 random bits in base32");
        Check.Equal("otpauth://totp/AutoSourcarr:Anna%20B?secret=" + made + "&issuer=AutoSourcarr", Totp.Uri("Anna B", made));
        // The window: the current step and one either side; nothing further away.
        const long now = 1_800_000_015; var step = Totp.Step(now);
        foreach (var offset in new[] { -1, 0, 1 }) Check.Equal((long?)(step + offset), Totp.Match(secret, Totp.Code(secret, step + offset), now, long.MinValue));
        foreach (var offset in new[] { -2, 2, 50 }) Check.True(Totp.Match(secret, Totp.Code(secret, step + offset), now, long.MinValue) is null, "outside the window: " + offset);
        // Once: the accepted step and every older one are refused afterwards; the next one still works.
        Check.True(Totp.Match(secret, Totp.Code(secret, step), now, step) is null && Totp.Match(secret, Totp.Code(secret, step - 1), now, step) is null);
        Check.Equal((long?)(step + 1), Totp.Match(secret, Totp.Code(secret, step + 1), now, step));
        Check.Equal((long?)step, Totp.Match(secret, " " + Totp.Code(secret, step)[..3] + " " + Totp.Code(secret, step)[3..], now, long.MinValue));
        foreach (var bad in new string?[] { null, "", "12345", "1234567", "12345a", "ABCD-EFGH-IJKL-MNOP" }) Check.True(Totp.Match(secret, bad, now, long.MinValue) is null);
    }

    private static void TwoFactorStore()
    {
        using var temp = new Sandbox();
        var now = 1_800_000_000L;
        var store = new AccountStore(temp.Path, () => now);
        var owner = store.CreateOwner("Owner", "owner-password");
        var file = Path.Combine(temp.Path, "accounts", "accounts.json");
        Check.True(Check.Throws<AccountException>(() => store.BeginTwoFactor(owner.Id, "wrong-password")).Credentials, "a wrong password is a credentials failure");
        var (secret, uri) = store.BeginTwoFactor(owner.Id, "owner-password");
        Check.True(uri.StartsWith("otpauth://totp/AutoSourcarr:Owner?secret=" + secret, StringComparison.Ordinal));
        // Not on before the first code: no flag, no second step, the password alone signs in.
        Check.True(store.TwoFactor(owner.Id) is { Enabled: false, Pending: true } && !store.VerifyPassword("owner", "owner-password")!.TwoFactor);
        Check.Equal(SecondFactor.None, store.VerifySecondFactor(owner.Id, CodeAt(secret, now)));
        var session = store.IssueSession(owner.Id);
        Check.True(Check.Throws<AccountException>(() => store.ConfirmTwoFactor(owner.Id, CodeAt(secret, now, 5))).Credentials && !store.TwoFactor(owner.Id).Enabled);
        var codes = store.ConfirmTwoFactor(owner.Id, CodeAt(secret, now));
        Check.True(codes.Count == 8 && codes.Distinct().Count() == 8 && codes.All(code => code.Length == 19 && Totp.FromBase32(code)!.Length == 10), "8 codes of 80 bits");
        Check.True(store.TwoFactor(owner.Id) is { Enabled: true, Pending: false, RecoveryCodesLeft: 8 } && store.VerifyPassword("owner", "owner-password")!.TwoFactor);
        Check.True(store.ValidateSession(session) is null, "sessions made before two-factor was on have ended");
        Check.Throws<AccountException>(() => store.BeginTwoFactor(owner.Id, "owner-password"));
        // Nothing usable in the file: the secret is encrypted with config.key, the codes are fingerprints.
        var saved = File.ReadAllText(file);
        Check.True(!saved.Contains(secret, StringComparison.Ordinal) && saved.Contains("enc:v1:", StringComparison.Ordinal), "the secret is encrypted");
        Check.True(!codes.Any(code => saved.Contains(code, StringComparison.OrdinalIgnoreCase) || saved.Contains(Undashed(code), StringComparison.OrdinalIgnoreCase)), "no recovery code in the file");
        // Each code from the app once; the next step's code after it.
        Check.Equal(SecondFactor.None, store.VerifySecondFactor(owner.Id, CodeAt(secret, now)));
        Check.Equal(SecondFactor.Code, store.VerifySecondFactor(owner.Id, CodeAt(secret, now, 1)));
        Check.Equal(SecondFactor.None, store.VerifySecondFactor(owner.Id, CodeAt(secret, now, 1)));
        now += 90;
        Check.Equal(SecondFactor.Code, new AccountStore(temp.Path, () => now).VerifySecondFactor(owner.Id, CodeAt(secret, now)));
        store = new AccountStore(temp.Path, () => now);
        Check.Equal(SecondFactor.None, store.VerifySecondFactor(owner.Id, CodeAt(secret, now)));
        // A recovery code once, typed any way; not where only the app's code counts.
        Check.Equal(SecondFactor.None, store.VerifySecondFactor(owner.Id, codes[0], allowRecoveryCode: false));
        Check.Equal(SecondFactor.RecoveryCode, store.VerifySecondFactor(owner.Id, " " + Undashed(codes[0]).ToLowerInvariant()));
        Check.Equal(SecondFactor.None, store.VerifySecondFactor(owner.Id, codes[0]));
        Check.Equal(7, store.TwoFactor(owner.Id).RecoveryCodesLeft);
        var other = store.CreateUser("Helper", "helper-password", Role.Admin);
        Check.Equal(SecondFactor.None, store.VerifySecondFactor(other.Id, codes[1]));
        // New recovery codes: password and a code from the app; the old ones stop.
        Check.True(Check.Throws<AccountException>(() => store.RegenerateRecoveryCodes(owner.Id, "owner-password", codes[1])).Credentials);
        Check.Equal(7, store.TwoFactor(owner.Id).RecoveryCodesLeft);
        Check.Throws<AccountException>(() => store.RegenerateRecoveryCodes(owner.Id, "wrong-password", CodeAt(secret, now, 1)));
        var fresh = store.RegenerateRecoveryCodes(owner.Id, "owner-password", CodeAt(secret, now, 1));
        Check.True(fresh.Count == 8 && !fresh.Intersect(codes).Any() && store.VerifySecondFactor(owner.Id, codes[1]) == SecondFactor.None);
        // Off: password and a code, or a recovery code.
        Check.Throws<AccountException>(() => store.DisableTwoFactor(owner.Id, "owner-password", "000000"));
        Check.Throws<AccountException>(() => store.DisableTwoFactor(owner.Id, "wrong-password", fresh[0]));
        Check.Equal(8, store.TwoFactor(owner.Id).RecoveryCodesLeft);
        store.DisableTwoFactor(owner.Id, "owner-password", fresh[0]);
        Check.True(store.TwoFactor(owner.Id) is { Enabled: false, Pending: false } && !store.Accounts().Single(account => account.Id == owner.Id).TwoFactor);
        Check.True(!File.ReadAllText(file).Contains("two_factor", StringComparison.Ordinal), "nothing is left in the file");
        // A set-up left open is dropped after 30 minutes.
        var (late, _) = store.BeginTwoFactor(owner.Id, "owner-password");
        now += 31 * 60;
        Check.Throws<AccountException>(() => store.ConfirmTwoFactor(owner.Id, CodeAt(late, now)));
        // Another config.key (a restore without it): refused without a value in the message; the owner's reset still clears it.
        var (helperSecret, _) = store.BeginTwoFactor(other.Id, "helper-password");
        store.ConfirmTwoFactor(other.Id, CodeAt(helperSecret, now));
        File.WriteAllText(Path.Combine(temp.Path, "config.key"), Convert.ToBase64String(new byte[32]) + "\n");
        var unreadable = Check.Throws<AccountException>(() => store.VerifySecondFactor(other.Id, CodeAt(helperSecret, now, 1)));
        Check.True(unreadable.Message.Contains("config.key", StringComparison.Ordinal) && !unreadable.Message.Contains(helperSecret, StringComparison.Ordinal));
        Check.True(store.ResetTwoFactor(other.Id) && !store.ResetTwoFactor(other.Id) && !store.VerifyPassword("helper", "helper-password")!.TwoFactor);
    }

    private static (string Secret, IReadOnlyList<string> Codes) Enable(AccountStore store, string id, string password, long now)
    {
        var (secret, _) = store.BeginTwoFactor(id, password);
        return (secret, store.ConfirmTwoFactor(id, CodeAt(secret, now)));
    }

    private static void TwoFactorResets()
    {
        using var temp = new Sandbox();
        var now = 1_800_000_000L;
        var store = new AccountStore(temp.Path, () => now);
        var owner = store.CreateOwner("Owner", "owner-password");
        var helper = store.CreateUser("Helper", "helper-password", Role.Admin);
        var (_, ownerCodes) = Enable(store, owner.Id, "owner-password", now);
        var (_, helperCodes) = Enable(store, helper.Id, "helper-password", now);
        // The owner's own is not reset like another account's (an admin could otherwise take the owner's second factor away).
        Check.Throws<AccountException>(() => store.ResetTwoFactor(owner.Id));
        Check.True(store.TwoFactor(owner.Id).Enabled);
        var session = store.IssueSession(helper.Id);
        Check.True(store.ResetTwoFactor(helper.Id) && !store.TwoFactor(helper.Id).Enabled && store.ValidateSession(session) is null);
        Check.Equal(SecondFactor.None, store.VerifySecondFactor(helper.Id, helperCodes[0]));
        // AUTH-10: the server-side owner reset clears password, two-factor and recovery codes; setup gives a password again.
        var code = store.ResetOwnerLogin();
        Check.True(code is not null && store.SetupRequired && !File.ReadAllText(Path.Combine(temp.Path, "accounts", "accounts.json")).Contains("two_factor", StringComparison.Ordinal));
        Check.Equal(owner.Id, store.CreateOwner("Owner", "second-password", code).Id);
        Check.True(store.TwoFactor(owner.Id) is { Enabled: false, Pending: false } && !store.VerifyPassword("owner", "second-password")!.TwoFactor);
        Check.Equal(SecondFactor.None, store.VerifySecondFactor(owner.Id, ownerCodes[0]));
        // AUTH-9: recovery by backup code gives a new password and clears two-factor; the account stays the owner.
        Enable(store, owner.Id, "second-password", now);
        var before = store.IssueSession(owner.Id);
        Check.Throws<AccountException>(() => store.RecoverOwner("short"));
        Check.True(store.TwoFactor(owner.Id).Enabled, "a refused password changes nothing");
        var recovered = store.RecoverOwner("third-password");
        Check.True(recovered.Id == owner.Id && recovered.Role == Role.Owner && !recovered.TwoFactor && store.ValidateSession(before) is null);
        Check.True(store.VerifyPassword("owner", "third-password") is not null && store.VerifyPassword("owner", "second-password") is null);
        // A password taken away with an external rebind takes its two-factor along.
        Enable(store, owner.Id, "third-password", now);
        store.RebindExternalOwner("alice");
        Check.True(store.TwoFactor(owner.Id).Enabled, "the forms password and its two-factor stay for the same person");
        store.RebindExternalOwner("bob");
        Check.True(!store.Accounts().Single(account => account.Id == owner.Id).HasPassword);
        store.SetExternalOwnerPassword(owner.Id, "fourth-password");
        Check.True(!store.TwoFactor(owner.Id).Enabled, "the previous name's two-factor is gone with its password");
    }

    private static void OwnerTransferStore()
    {
        using var temp = new Sandbox();
        var now = 1_800_000_000L;
        var store = new AccountStore(temp.Path, () => now);
        var owner = store.CreateOwner("Owner", "owner-password");
        var first = store.CreateUser("First", "first-password", Role.Admin);
        var second = store.CreateUser("Second", "second-password", Role.Admin);
        var guest = store.CreateUser("Guest", "guest-password", Role.Guest);
        Check.Throws<AccountException>(() => store.StartOwnerTransfer(owner.Id, guest.Id, "owner-password", ""));
        Check.Throws<AccountException>(() => store.StartOwnerTransfer(owner.Id, owner.Id, "owner-password", ""));
        Check.Throws<AccountException>(() => store.StartOwnerTransfer(first.Id, second.Id, "first-password", ""));
        Check.True(Check.Throws<AccountException>(() => store.StartOwnerTransfer(owner.Id, first.Id, "wrong-password", "")).Credentials && store.PendingOwnerTransfer() is null);
        // Expiry: nothing changes after 15 minutes.
        Check.Equal(now + 900, store.StartOwnerTransfer(owner.Id, first.Id, "owner-password", "").Expires);
        now += 899; Check.True(store.PendingOwnerTransfer() is { ToName: "First", FromName: "Owner" });
        now += 1;
        Check.True(!Check.Throws<AccountException>(() => store.CompleteOwnerTransfer(first.Id, "first-password", "")).Credentials && store.PendingOwnerTransfer() is null);
        Check.True(store.Accounts().Single(account => account.Id == owner.Id).Role == Role.Owner && store.Accounts().Single(account => account.Id == first.Id).Role == Role.Admin);
        // The wrong person, then a wrong password: still open, still nothing changed.
        store.StartOwnerTransfer(owner.Id, first.Id, "owner-password", "");
        Check.True(Check.Throws<AccountException>(() => store.CompleteOwnerTransfer(second.Id, "second-password", "")).Message.Contains("First", StringComparison.Ordinal));
        Check.Throws<AccountException>(() => store.CompleteOwnerTransfer(owner.Id, "owner-password", ""));
        Check.True(Check.Throws<AccountException>(() => store.CompleteOwnerTransfer(first.Id, "wrong-password", "")).Credentials && store.PendingOwnerTransfer() is not null);
        // Cancelled by either of the two, by nobody else.
        Check.True(store.CancelOwnerTransfer(second.Id) is null && store.CancelOwnerTransfer(first.Id) is not null && store.PendingOwnerTransfer() is null);
        Check.Throws<AccountException>(() => store.CompleteOwnerTransfer(first.Id, "first-password", ""));
        // With two-factor on, each side also gives its code (or a recovery code).
        var (ownerSecret, _) = Enable(store, owner.Id, "owner-password", now);
        var (_, firstCodes) = Enable(store, first.Id, "first-password", now);
        Check.True(Check.Throws<AccountException>(() => store.StartOwnerTransfer(owner.Id, first.Id, "owner-password", "")).Credentials);
        store.StartOwnerTransfer(owner.Id, first.Id, "owner-password", CodeAt(ownerSecret, now, 1));
        Check.True(Check.Throws<AccountException>(() => store.CompleteOwnerTransfer(first.Id, "first-password", "")).Credentials);
        var sessions = new[] { owner, first, second }.Select(account => store.IssueSession(account.Id)).ToArray();
        var done = store.CompleteOwnerTransfer(first.Id, "first-password", firstCodes[0]);
        Check.True(done is { FromName: "Owner", ToName: "First" } && store.PendingOwnerTransfer() is null);
        var roles = store.Accounts().ToDictionary(account => account.Name, account => account.Role);
        Check.True(roles["First"] == Role.Owner && roles["Owner"] == Role.Admin && roles["Second"] == Role.Admin && roles["Guest"] == Role.Guest && roles.Values.Count(role => role == Role.Owner) == 1);
        Check.True(store.ValidateSession(sessions[0]) is null && store.ValidateSession(sessions[1]) is null && store.ValidateSession(sessions[2]) is null
            && store.ValidateSession(store.IssueSession(second.Id)) is not null, "the sessions of both end, and since 0.6.1 (audit p5b: a new key signs sessions) everyone else's too; signing in again works");
        // Kept across a restart: the new owner is the owner, and the old one cannot hand over what is no longer theirs.
        var reopened = new AccountStore(temp.Path, () => now);
        Check.True(reopened.Accounts().Single(account => account.Role == Role.Owner).Name == "First");
        Check.Throws<AccountException>(() => reopened.StartOwnerTransfer(owner.Id, second.Id, "owner-password", CodeAt(ownerSecret, now, 2)));
        // The accounts changed in between: the handover is dropped.
        reopened.StartOwnerTransfer(first.Id, second.Id, "first-password", firstCodes[1]);
        reopened.DeleteUser(second.Id);
        Check.Throws<AccountException>(() => reopened.CompleteOwnerTransfer(second.Id, "second-password", ""));
        Check.True(reopened.PendingOwnerTransfer() is null);
    }

    private static void Challenges()
    {
        var now = DateTimeOffset.Parse("2026-12-24T10:00:00Z", System.Globalization.CultureInfo.InvariantCulture);
        var challenges = new LoginChallenges(() => now);
        var token = challenges.Issue("id-1", "Owner");
        Check.True(token.Length > 60 && token != challenges.Issue("id-1", "Owner"), "random, new each time");
        Check.True(challenges.Find(token) is { AccountId: "id-1", Name: "Owner" } && challenges.Find(token + "0") is null && challenges.Find(null) is null && challenges.Find("") is null);
        now += TimeSpan.FromSeconds(299); Check.True(challenges.Find(token) is not null);
        now += TimeSpan.FromSeconds(1); Check.True(challenges.Find(token) is null && !challenges.Wrong(token), "over after 5 minutes");
        var second = challenges.Issue("id-1", "Owner", 7);
        Check.True(challenges.Find(second) is { Epoch: 7 }, "carries the session epoch of the password step");
        for (var attempt = 1; attempt < LoginChallenges.Attempts; attempt++) Check.True(challenges.TryAttempt(second) && challenges.Wrong(second) && challenges.Find(second) is not null);
        Check.True(challenges.TryAttempt(second) && !challenges.Wrong(second) && challenges.Find(second) is null, "the fifth wrong code ends it");
        Check.True(!challenges.TryAttempt(second) && !challenges.TryAttempt(null) && !challenges.TryAttempt("asc_unknown"));
        var third = challenges.Issue("id-2", "Helper");
        Check.True(challenges.Spend(third) && !challenges.Spend(third) && challenges.Find(third) is null, "spent by the right code, once");
        // 0.6.1 (audit a8): attempts are reserved before the check, so many requests at once get 5 checks, not one each.
        var raced = challenges.Issue("id-4", "Racer");
        var allowed = 0;
        Parallel.For(0, 200, _ => { if (challenges.TryAttempt(raced)) Interlocked.Increment(ref allowed); });
        Check.Equal(LoginChallenges.Attempts, allowed);
        Check.True(!challenges.Wrong(raced) && challenges.Find(raced) is null);
        var spent = 0;
        var twice = challenges.Issue("id-5", "Twice");
        Parallel.For(0, 50, _ => { if (challenges.Spend(twice)) Interlocked.Increment(ref spent); });
        Check.Equal(1, spent);
        now += TimeSpan.FromMinutes(6);
        challenges.Issue("id-3", "x");
        Check.Equal(1, challenges.Open);
    }

    private static void SignInEpochs()
    {
        using var temp = new Sandbox();
        var now = 1_800_000_000L;
        var store = new AccountStore(temp.Path, () => now);
        long Epoch(string id) => store.Accounts().Single(account => account.Id == id).SessionEpoch;
        var owner = store.CreateOwner("Owner", "owner-password");
        var helper = store.CreateUser("Helper", "helper-password", Role.Admin);
        // Each step: the epoch rose, so a session and a login step made before it are worth nothing.
        void Raises(string id, string what, Action change)
        {
            var before = Epoch(id);
            var session = store.IssueSession(id);
            change();
            Check.True(Epoch(id) > before, what + " raises the session epoch");
            Check.True(store.ValidateSession(session) is null && store.IssueSession(id, before) is null && store.SecondStep(id, before, "000000") is null, what + " ends sessions and open login steps");
        }
        Raises(owner.Id, "a password change", () => store.ChangePassword(owner.Id, "owner-password", "owner-password-2"));
        Check.True(store.VerifyPassword("owner", "owner-password-2") is { } verified && verified.SessionEpoch == Epoch(owner.Id), "the password check answers the epoch it was made under");
        string secret = ""; IReadOnlyList<string> codes = [];
        Raises(owner.Id, "switching two-factor on", () => (secret, codes) = Enable(store, owner.Id, "owner-password-2", now));
        // With two-factor on the password alone does not change the password; a code or a recovery code does.
        Check.True(Check.Throws<AccountException>(() => store.ChangePassword(owner.Id, "owner-password-2", "owner-password-3")).Credentials);
        Check.True(Check.Throws<AccountException>(() => store.ChangePassword(owner.Id, "owner-password-2", "owner-password-3", "000000")).Credentials);
        Check.True(Check.Throws<AccountException>(() => store.ChangePassword(owner.Id, "wrong-password", "owner-password-3", codes[0])).Credentials && store.TwoFactor(owner.Id).RecoveryCodesLeft == 8, "a code is not spent with a wrong password");
        Check.True(store.VerifyPassword("owner", "owner-password-2") is not null, "nothing changed");
        Raises(owner.Id, "a password change with a recovery code", () => store.ChangePassword(owner.Id, "owner-password-2", "owner-password-3", codes[0]));
        now += 60;
        Raises(owner.Id, "a password change with a code", () => store.ChangePassword(owner.Id, "owner-password-3", "owner-password", CodeAt(secret, now)));
        // The login step itself: right under the current epoch, each code once.
        Check.Equal(SecondFactor.None, store.SecondStep(owner.Id, Epoch(owner.Id), "000000"));
        Check.Equal(SecondFactor.RecoveryCode, store.SecondStep(owner.Id, Epoch(owner.Id), codes[1]));
        Check.Equal(SecondFactor.None, store.SecondStep(owner.Id, Epoch(owner.Id), codes[1]));
        now += 60;
        Raises(owner.Id, "new recovery codes", () => codes = store.RegenerateRecoveryCodes(owner.Id, "owner-password", CodeAt(secret, now)));
        Raises(owner.Id, "switching two-factor off", () => store.DisableTwoFactor(owner.Id, "owner-password", codes[0]));
        Enable(store, helper.Id, "helper-password", now);
        Raises(helper.Id, "the owner's reset of two-factor", () => store.ResetTwoFactor(helper.Id));
        Raises(owner.Id, "signing out everywhere", () => store.EndSessions(owner.Id));
        // Owner transfer: both epochs, and the automatic admin token in the same write.
        var token = store.AutomaticAdminToken;
        store.StartOwnerTransfer(owner.Id, helper.Id, "owner-password", "");
        var rotated = "";
        var helperBefore = Epoch(helper.Id);
        Raises(owner.Id, "an owner transfer (old owner)", () => store.CompleteOwnerTransfer(helper.Id, "helper-password", "", out rotated));
        Check.True(Epoch(helper.Id) > helperBefore, "an owner transfer raises the new owner's epoch");
        Check.True(rotated.Length > 20 && rotated != token && store.AutomaticAdminToken == rotated, "the admin token is replaced by the transfer");
        var reopened = new AccountStore(temp.Path, () => now);
        Check.True(reopened.AutomaticAdminToken == rotated && reopened.Accounts().Single(account => account.Role == Role.Owner).Name == "Helper", "role swap and new token are written together");
        Check.True(!File.ReadAllText(Directory.EnumerateFiles(temp.Path, "accounts.json", SearchOption.AllDirectories).Single()).Contains(token, StringComparison.Ordinal));
        // No key carries owner rights, before or after: nothing of the old owner's stays owner-level.
        Check.True(Check.Throws<AccountException>(() => store.CreateKey("x", "script", Role.Owner)) is not null && store.CreateKey("k", "admin", Role.Owner).Key.Role == Role.Admin);
        // A failed confirmation changes neither the roles nor the token.
        store.StartOwnerTransfer(helper.Id, owner.Id, "helper-password", "");
        Check.Throws<AccountException>(() => store.CompleteOwnerTransfer(owner.Id, "wrong-password", "", out _));
        Check.True(store.AutomaticAdminToken == rotated);
        store.CancelOwnerTransfer(helper.Id);
        // Recovery, the server-side reset and the setup after it, and the external binding.
        Raises(helper.Id, "owner recovery", () => store.RecoverOwner("recovered-password"));
        string? setupCode = null;
        Raises(helper.Id, "the owner reset", () => setupCode = store.ResetOwnerLogin());
        var afterReset = Epoch(helper.Id);
        store.CreateOwner("Helper", "after-reset-password", setupCode);
        Check.True(Epoch(helper.Id) > afterReset, "the new password after a reset raises the epoch");
        Raises(helper.Id, "binding the owner to an external account", () => store.RebindExternalOwner("boss"));
        var bound = Epoch(helper.Id);
        store.SetExternalOwnerPassword(helper.Id, "fallback-password");
        Check.True(Epoch(helper.Id) > bound, "the external owner's login-page password raises the epoch");
        // A removed account: its open login step finds nobody.
        var gone = store.CreateUser("Gone", "gone-password", Role.Guest);
        Enable(store, gone.Id, "gone-password", now);
        var goneEpoch = Epoch(gone.Id);
        store.DeleteUser(gone.Id);
        Check.True(store.SecondStep(gone.Id, goneEpoch, "000000") is null);
    }

    private static async Task TwoFactorRaces()
    {
        using var temp = new Sandbox();
        await using var app = await Start(temp.Path, Settings(temp.Path));
        var access = app.Runtime.Access!;
        var accounts = access.Accounts;
        var owner = accounts.CreateOwner("owner", "owner-password");
        var started = UnixNow();
        var (secret, codes) = Enable(accounts, owner.Id, "owner-password", started);
        async Task<string> Challenge(string password, string peer = Lan)
        {
            using var client = app.Client(Peer(peer));
            return (await Read(await client.PostAsync("/api/v1/auth/login", Json(new() { ["username"] = "owner", ["password"] = password }))))["challenge"]!.GetValue<string>();
        }
        async Task<HttpResponseMessage> Second(string challenge, string code, string peer = Lan)
        {
            using var client = app.Client(Peer(peer));
            return await client.PostAsync("/api/v1/auth/login/two-factor", Json(new() { ["challenge"] = challenge, ["code"] = code }));
        }
        int WrongLogged() => access.Log.Snapshot("login-failed", 1000)["items"]!.AsArray().Count(row => row!["detail"]!.GetValue<string>() == "wrong two-factor code");

        // Two right codes at once (the app's code and a recovery code, so both pass the check): one session.
        var first = await Challenge("owner-password");
        var both = await Task.WhenAll(Second(first, CodeAt(secret, started, 1)), Second(first, codes[0]));
        Check.True(both.Count(response => response.StatusCode == HttpStatusCode.OK && response.Headers.Contains("Set-Cookie")) == 1
            && both.Count(response => response.StatusCode == HttpStatusCode.Gone && !response.Headers.Contains("Set-Cookie")) == 1, string.Join(",", both.Select(response => (int)response.StatusCode)));
        Check.Equal(1, access.Log.Snapshot("login")["items"]!.AsArray().Count);
        using var session = app.Client(Peer(Lan, ("Cookie", CookieOf(both.Single(response => response.StatusCode == HttpStatusCode.OK)))));

        // A login step opened with the old password, then the password changes (which itself needs a code now).
        var stale = await Challenge("owner-password");
        Check.Equal(HttpStatusCode.BadRequest, (await session.PostAsync("/api/v1/auth/password", Json(new() { ["current"] = "owner-password", ["password"] = "owner-password-2" }))).StatusCode);
        Check.Equal(HttpStatusCode.BadRequest, (await session.PostAsync("/api/v1/auth/password", Json(new() { ["current"] = "owner-password", ["password"] = "owner-password-2", ["code"] = "000000" }))).StatusCode);
        Check.True(accounts.VerifyPassword("owner", "owner-password") is not null, "the password alone did not change it");
        var changed = await session.PostAsync("/api/v1/auth/password", Json(new() { ["current"] = "owner-password", ["password"] = "owner-password-2", ["code"] = codes[1] }));
        Check.True(changed.StatusCode == HttpStatusCode.OK && changed.Headers.Contains("Set-Cookie"));
        var left = accounts.TwoFactor(owner.Id).RecoveryCodesLeft;
        var refused = await Second(stale, codes[2]);
        Check.True(refused.StatusCode == HttpStatusCode.Gone && !refused.Headers.Contains("Set-Cookie") && (await Read(refused))["detail"]!.GetValue<string>().Contains("Sign in again", StringComparison.Ordinal));
        Check.True(accounts.TwoFactor(owner.Id).RecoveryCodesLeft == left && access.Challenges.Find(stale) is null, "no code is spent on it and it is gone");
        Check.Equal(1, access.Log.Snapshot("login")["items"]!.AsArray().Count);

        // Wrong codes sent at once: the challenge lets 5 be checked, however many arrive before the first is counted.
        const string elsewhere = "192.168.1.88";
        access.Throttle.Succeeded(Lan, "owner");
        var valid = new[] { -1, 0, 1, 2, 3 }.Select(offset => CodeAt(secret, started, offset)).ToHashSet();
        var wrongCode = Enumerable.Range(0, 10).Select(digit => new string((char)('0' + digit), 6)).First(code => !valid.Contains(code));
        var flooded = await Challenge("owner-password-2", elsewhere);
        var logged = WrongLogged();
        var answers = await Task.WhenAll(Enumerable.Range(0, 6).Select(_ => Second(flooded, wrongCode, elsewhere)));
        Check.True(answers.All(response => response.StatusCode is HttpStatusCode.Unauthorized or HttpStatusCode.Gone && !response.Headers.Contains("Set-Cookie"))
            && answers.Count(response => response.StatusCode == HttpStatusCode.Gone) >= 2, string.Join(",", answers.Select(response => (int)response.StatusCode)));
        Check.Equal(LoginChallenges.Attempts, WrongLogged() - logged);
        Check.True(access.Challenges.Find(flooded) is null && (await Second(flooded, codes[3], elsewhere)).StatusCode == HttpStatusCode.Gone, "after 5 codes even a right one needs the password again");
        Check.Equal(1, access.Log.Snapshot("login")["items"]!.AsArray().Count);
    }

    private static string CookieOf(HttpResponseMessage response) => response.Headers.GetValues("Set-Cookie").First(value => value.StartsWith(AccessControlMiddleware.SessionCookie, StringComparison.Ordinal)).Split(';')[0];
    private static async Task<JsonObject> Read(HttpResponseMessage response) => (await response.Content.ReadFromJsonAsync<JsonObject>())!;
    private static long UnixNow() => DateTimeOffset.UtcNow.ToUnixTimeSeconds();

    private static async Task TwoFactorLogin()
    {
        using var temp = new Sandbox();
        await using var app = await Start(temp.Path, Settings(temp.Path));
        var access = app.Runtime.Access!;
        access.Accounts.CreateOwner("owner", "owner-password");
        var seen = new List<string>();
        using var anonymous = app.Client(Peer(Lan));
        var first = await anonymous.PostAsync("/api/v1/auth/login", Json(new() { ["username"] = "owner", ["password"] = "owner-password" }));
        using var owner = app.Client(Peer(Lan, ("Cookie", CookieOf(first))));
        Check.True(await Read(await owner.GetAsync("/api/v1/auth/two-factor")) is { } off && off["available"]!.GetValue<bool>() && !off["enabled"]!.GetValue<bool>());
        // Set-up: the password, then the secret once, then a code.
        Check.Equal(HttpStatusCode.BadRequest, (await owner.PostAsync("/api/v1/auth/two-factor/setup", Json(new() { ["password"] = "wrong-password" }))).StatusCode);
        var setup = await Read(await owner.PostAsync("/api/v1/auth/two-factor/setup", Json(new() { ["password"] = "owner-password" })));
        var secret = setup["secret"]!.GetValue<string>();
        Check.True(setup["uri"]!.GetValue<string>() == Totp.Uri("owner", secret));
        var pending = await Read(await owner.GetAsync("/api/v1/auth/two-factor")); seen.Add(pending.ToJsonString());
        Check.True(pending["pending"]!.GetValue<bool>() && !pending["enabled"]!.GetValue<bool>());
        // Not active before the confirmation: the password still signs in at once.
        var stillPlain = await anonymous.PostAsync("/api/v1/auth/login", Json(new() { ["username"] = "owner", ["password"] = "owner-password" }));
        Check.True(stillPlain.Headers.Contains("Set-Cookie") && (await Read(stillPlain))["two_factor"] is null, "no second step before the set-up is confirmed");
        Check.Equal(HttpStatusCode.BadRequest, (await owner.PostAsync("/api/v1/auth/two-factor/confirm", Json(new() { ["code"] = "12345" }))).StatusCode);
        var started = UnixNow();
        var confirmed = await owner.PostAsync("/api/v1/auth/two-factor/confirm", Json(new() { ["code"] = CodeAt(secret, started) }));
        Check.Equal(HttpStatusCode.OK, confirmed.StatusCode);
        var codes = (await Read(confirmed))["recovery_codes"]!.AsArray().Select(code => code!.GetValue<string>()).ToArray();
        Check.Equal(8, codes.Length);
        Check.Equal(HttpStatusCode.Unauthorized, (await owner.GetAsync("/api/v1/auth/me")).StatusCode);
        using var signedIn = app.Client(Peer(Lan, ("Cookie", CookieOf(confirmed))));
        Check.Equal("owner", (await Read(await signedIn.GetAsync("/api/v1/auth/me")))["role"]!.GetValue<string>());

        // Login: the password gives a challenge, no cookie and no "login" in the log.
        async Task<(HttpResponseMessage Response, JsonObject Body)> Password(string peer = Lan)
        {
            using var client = app.Client(Peer(peer));
            var response = await client.PostAsync("/api/v1/auth/login", Json(new() { ["username"] = "owner", ["password"] = "owner-password" }));
            return (response, await Read(response));
        }
        async Task<HttpResponseMessage> Second(string challenge, string code, string peer = Lan)
        {
            using var client = app.Client(Peer(peer));
            return await client.PostAsync("/api/v1/auth/login/two-factor", Json(new() { ["challenge"] = challenge, ["code"] = code }));
        }
        var logins = access.Log.Snapshot("login")["items"]!.AsArray().Count;
        var (step1, body1) = await Password();
        Check.True(step1.StatusCode == HttpStatusCode.OK && !step1.Headers.Contains("Set-Cookie") && body1["two_factor"]!.GetValue<bool>() && body1["user"] is null && body1["role"] is null, body1.ToJsonString());
        var challenge = body1["challenge"]!.GetValue<string>();
        Check.Equal(logins, access.Log.Snapshot("login")["items"]!.AsArray().Count);
        // The challenge is not a session.
        using (var misuse = app.Client(Peer(Lan, ("Cookie", AccessControlMiddleware.SessionCookie + "=" + challenge), ("X-Api-Key", challenge), ("X-Admin-Token", challenge))))
            Check.Equal(HttpStatusCode.Unauthorized, (await misuse.GetAsync("/api/v1/auth/me")).StatusCode);
        var valid = new[] { -1, 0, 1, 2 }.Select(offset => CodeAt(secret, started, offset)).ToHashSet();
        var wrongCode = Enumerable.Range(0, 10).Select(digit => new string((char)('0' + digit), 6)).First(code => !valid.Contains(code));
        var wrong = await Second(challenge, wrongCode);
        Check.True(wrong.StatusCode == HttpStatusCode.Unauthorized && !wrong.Headers.Contains("Set-Cookie"));
        // The code that confirmed the set-up was used: never twice.
        Check.Equal(HttpStatusCode.Unauthorized, (await Second(challenge, CodeAt(secret, started))).StatusCode);
        Check.Equal(HttpStatusCode.Gone, (await Second("asc_" + new string('0', 64), CodeAt(secret, started, 1))).StatusCode);
        var right = await Second(challenge, CodeAt(secret, started, 1));
        Check.Equal(HttpStatusCode.OK, right.StatusCode);
        var rightBody = await Read(right); seen.Add(rightBody.ToJsonString());
        Check.True(rightBody["role"]!.GetValue<string>() == "owner" && !rightBody["recovery_code_used"]!.GetValue<bool>());
        using var session = app.Client(Peer(Lan, ("Cookie", CookieOf(right))));
        Check.Equal("owner", (await Read(await session.GetAsync("/api/v1/auth/me")))["role"]!.GetValue<string>());
        Check.Equal(HttpStatusCode.Gone, (await Second(challenge, codes[7])).StatusCode);
        Check.Equal(logins + 1, access.Log.Snapshot("login")["items"]!.AsArray().Count);
        // A recovery code signs in once.
        var (_, body2) = await Password();
        var byRecovery = await Second(body2["challenge"]!.GetValue<string>(), codes[0]);
        var recoveryBody = await Read(byRecovery);
        Check.True(byRecovery.StatusCode == HttpStatusCode.OK && recoveryBody["recovery_code_used"]!.GetValue<bool>() && recoveryBody["recovery_codes_left"]!.GetValue<int>() == 7, recoveryBody.ToJsonString());
        var (_, body3) = await Password();
        Check.Equal(HttpStatusCode.Unauthorized, (await Second(body3["challenge"]!.GetValue<string>(), codes[0])).StatusCode);
        Check.Equal(HttpStatusCode.OK, (await Second(body3["challenge"]!.GetValue<string>(), Undashed(codes[1]).ToLowerInvariant())).StatusCode);
        // Wrong codes count like wrong passwords, and a right password between them does not clear the count:
        // two rounds of password + wrong code are four attempts, so the fifth waits.
        const string elsewhere = "192.168.1.77";
        for (var round = 0; round < 2; round++)
        {
            var (_, again) = await Password(elsewhere);
            Check.Equal(HttpStatusCode.Unauthorized, (await Second(again["challenge"]!.GetValue<string>(), wrongCode, elsewhere)).StatusCode);
        }
        Check.True(access.Throttle.Before(elsewhere, "owner") is { } wait && wait >= TimeSpan.FromSeconds(2), "wrong codes slowed the next attempt down");
        access.Throttle.Succeeded(elsewhere, "owner");
        Check.True(access.Log.Snapshot("login-failed")["items"]!.AsArray().Any(row => row!["detail"]!.GetValue<string>().Contains("two-factor code", StringComparison.Ordinal)), "a wrong code is logged as a failed sign-in");

        // The owner sees who uses two-factor and resets another account's; not an admin, and not the owner's own this way.
        var helper = access.Accounts.CreateUser("helper", "helper-password", Role.Admin);
        Enable(access.Accounts, helper.Id, "helper-password", UnixNow());
        var list = await Read(await session.GetAsync("/api/v1/accounts")); seen.Add(list.ToJsonString());
        Check.True(list["items"]!.AsArray().All(row => row!["two_factor"]!.GetValue<bool>()), list.ToJsonString());
        using (var admin = app.Client(Peer(Lan, ("Cookie", AccessControlMiddleware.SessionCookie + "=" + access.Accounts.IssueSession(helper.Id)))))
            Check.Equal(HttpStatusCode.Forbidden, (await admin.PostAsync("/api/v1/accounts/" + access.Accounts.FindByName("owner")!.Id + "/two-factor/reset", null)).StatusCode);
        using (var token = app.Client(Peer(Lan, ("X-Admin-Token", "configured-admin-token"))))
        {
            Check.Equal(HttpStatusCode.Forbidden, (await token.PostAsync("/api/v1/accounts/" + helper.Id + "/two-factor/reset", null)).StatusCode);
            var notForKeys = await Read(await token.GetAsync("/api/v1/auth/two-factor"));
            Check.True(!notForKeys["available"]!.GetValue<bool>() && (await token.PostAsync("/api/v1/auth/two-factor/setup", Json(new() { ["password"] = "x" }))).StatusCode == HttpStatusCode.Conflict);
            Check.Equal(HttpStatusCode.OK, (await token.GetAsync("/api/v1/keys")).StatusCode);
        }
        Check.Equal(HttpStatusCode.Conflict, (await session.PostAsync("/api/v1/accounts/" + access.Accounts.FindByName("owner")!.Id + "/two-factor/reset", null)).StatusCode);
        Check.Equal(HttpStatusCode.OK, (await session.PostAsync("/api/v1/accounts/" + helper.Id + "/two-factor/reset", null)).StatusCode);
        Check.Equal(HttpStatusCode.Conflict, (await session.PostAsync("/api/v1/accounts/" + helper.Id + "/two-factor/reset", null)).StatusCode);
        Check.Equal(HttpStatusCode.NotFound, (await session.PostAsync("/api/v1/accounts/nobody/two-factor/reset", null)).StatusCode);
        using (var plain = app.Client(Peer(Lan)))
            Check.True((await plain.PostAsync("/api/v1/auth/login", Json(new() { ["username"] = "helper", ["password"] = "helper-password" }))).Headers.Contains("Set-Cookie"), "after the reset the password alone signs in");
        // New recovery codes and switching off, through the app.
        Check.Equal(HttpStatusCode.BadRequest, (await session.PostAsync("/api/v1/auth/two-factor/recovery-codes", Json(new() { ["password"] = "owner-password", ["code"] = codes[2] }))).StatusCode);
        Check.Equal(HttpStatusCode.BadRequest, (await session.PostAsync("/api/v1/auth/two-factor/disable", Json(new() { ["password"] = "owner-password", ["code"] = wrongCode }))).StatusCode);
        var status = await Read(await session.GetAsync("/api/v1/auth/two-factor")); seen.Add(status.ToJsonString());
        Check.True(status["enabled"]!.GetValue<bool>() && status["recovery_codes_left"]!.GetValue<int>() == 6, status.ToJsonString());

        // Nothing that is answered later, logged or stored holds the secret or a recovery code.
        foreach (var path in new[] { "/api/v1/auth/status", "/api/v1/auth/me", "/api/v1/security/events?limit=1000", "/api/v1/keys", "/api/v1/settings" })
            seen.Add(await session.GetStringAsync(path));
        seen.Add(File.ReadAllText(Directory.EnumerateFiles(temp.Path, "security-events.jsonl", SearchOption.AllDirectories).Single()));
        seen.Add(File.ReadAllText(Directory.EnumerateFiles(temp.Path, "accounts.json", SearchOption.AllDirectories).Single()));
        seen.Add(access.Log.Snapshot(null, 1000).ToJsonString());
        foreach (var text in seen)
        {
            Check.True(!text.Contains(secret, StringComparison.OrdinalIgnoreCase), "the secret appears in: " + text[..Math.Min(80, text.Length)]);
            foreach (var code in codes) Check.True(!text.Contains(code, StringComparison.OrdinalIgnoreCase) && !text.Contains(Undashed(code), StringComparison.OrdinalIgnoreCase), "a recovery code appears in: " + text[..Math.Min(80, text.Length)]);
            Check.True(!text.Contains(challenge, StringComparison.Ordinal), "a challenge appears in: " + text[..Math.Min(80, text.Length)]);
        }
        var kinds = access.Log.Snapshot(null, 1000)["items"]!.AsArray().Select(row => row!["kind"]!.GetValue<string>()).ToHashSet();
        Check.True(kinds.Contains("two-factor-enabled") && kinds.Contains("two-factor-reset"), string.Join(",", kinds));
        Check.Equal(HttpStatusCode.OK, (await session.PostAsync("/api/v1/auth/two-factor/disable", Json(new() { ["password"] = "owner-password", ["code"] = codes[2] }))).StatusCode);
        Check.True(access.Log.Snapshot("two-factor-disabled")["items"]!.AsArray().Count == 1 && !access.Accounts.FindByName("owner")!.TwoFactor);
    }

    private static async Task TwoFactorOtherMethods()
    {
        // The machine running the tests may itself own the proxy address used here (a Docker bridge on the CI runner).
        using var noOwnAddresses = new NoOwnAddresses();
        // The forms fallback next to external sign-in: the same two steps at the direct address.
        using var temp = new Sandbox();
        await using (var app = await Start(temp.Path, Settings(temp.Path, "external") with { AuthOwnerExternalUser = "boss", AuthTrustedProxies = Proxy, AuthFallbackMethod = "forms" }))
        {
            var accounts = app.Runtime.Access!.Accounts;
            var boss = accounts.FindByName("boss")!;
            accounts.SetExternalOwnerPassword(boss.Id, "boss-password");
            var now = UnixNow();
            var (secret, _) = Enable(accounts, boss.Id, "boss-password", now);
            using var lan = app.Client(Peer(Lan));
            var step1 = await lan.PostAsync("/api/v1/auth/login", Json(new() { ["username"] = "boss", ["password"] = "boss-password" }));
            var body = await Read(step1);
            Check.True(step1.StatusCode == HttpStatusCode.OK && !step1.Headers.Contains("Set-Cookie") && body["two_factor"]!.GetValue<bool>(), body.ToJsonString());
            var step2 = await lan.PostAsync("/api/v1/auth/login/two-factor", Json(new() { ["challenge"] = body["challenge"]!.GetValue<string>(), ["code"] = CodeAt(secret, now, 1) }));
            Check.Equal(HttpStatusCode.OK, step2.StatusCode);
            Check.Equal("owner", await RoleSeen(app, Peer(Lan, ("Cookie", CookieOf(step2)))));
            Check.True(app.Runtime.Access.Log.Snapshot("login")["items"]!.AsArray().Any(row => row!["detail"]!.GetValue<string>().Contains("fallback", StringComparison.Ordinal) && row["detail"]!.GetValue<string>().Contains("two-factor", StringComparison.Ordinal)));
            // Through the proxy nothing changes: the provider's sign-in, no code asked, and no AutoSourcarr two-factor to set up there.
            Check.Equal("owner", await RoleSeen(app, Peer(Proxy, ("Remote-User", "boss"))));
            using var portal = app.Client(Peer(Proxy, ("Remote-User", "boss")));
            var there = await Read(await portal.GetAsync("/api/v1/auth/two-factor"));
            Check.True(!there["available"]!.GetValue<bool>() && there["reason"]!.GetValue<string>().Contains("sign-in portal", StringComparison.Ordinal));
            Check.Equal(HttpStatusCode.Conflict, (await portal.PostAsync("/api/v1/auth/two-factor/setup", Json(new() { ["password"] = "boss-password" }))).StatusCode);
            // The second step is part of the login page: a request from the proxy does not get it.
            Check.Equal(HttpStatusCode.Conflict, (await portal.PostAsync("/api/v1/auth/login/two-factor", Json(new() { ["challenge"] = "x", ["code"] = "000000" }))).StatusCode);
            // Reader and script keys are not asked for a code.
            var (_, key) = accounts.CreateKey("Phone", "reader", Role.Reader);
            Check.Equal("reader", await RoleSeen(app, Peer(Lan, ("X-Api-Key", key))));
        }
        // Basic sign-in has no place for a code: an account with two-factor is refused and told why; others are not affected.
        using var basicRoot = new Sandbox();
        await using (var app = await Start(basicRoot.Path, Settings(basicRoot.Path, "basic")))
        {
            var accounts = app.Runtime.Access!.Accounts;
            var owner = accounts.CreateOwner("owner", "owner-password");
            accounts.CreateUser("helper", "helper-password", Role.Admin);
            Enable(accounts, owner.Id, "owner-password", UnixNow());
            static string Basic(string pair) => "Basic " + Convert.ToBase64String(Encoding.UTF8.GetBytes(pair));
            using var withTwoFactor = app.Client(("Authorization", Basic("owner:owner-password")), ("X-Test-Peer", Lan));
            var refused = await withTwoFactor.GetAsync("/api/v1/keys");
            var text = await refused.Content.ReadAsStringAsync();
            Check.True(refused.StatusCode == HttpStatusCode.Unauthorized && text.Contains("two-factor", StringComparison.Ordinal) && text.Contains("AUTH_METHOD=forms", StringComparison.Ordinal), text);
            Check.True(JsonNode.Parse(text)!["detail"]!.GetValue<string>() == AccessControlMiddleware.BasicTwoFactorRefusal);
            Check.Equal(HttpStatusCode.Unauthorized, (await withTwoFactor.GetAsync("/")).StatusCode);
            using var without = app.Client(("Authorization", Basic("helper:helper-password")), ("X-Test-Peer", "192.168.1.30"), ("Sec-Fetch-Site", "same-origin"));
            Check.Equal("app-page", await without.GetStringAsync("/"));
            var status = await Read(await without.GetAsync("/api/v1/auth/two-factor"));
            Check.True(!status["available"]!.GetValue<bool>() && status["reason"]!.GetValue<string>().Contains("AUTH_METHOD=forms", StringComparison.Ordinal));
            Check.Equal(HttpStatusCode.Conflict, (await without.PostAsync("/api/v1/auth/two-factor/setup", Json(new() { ["password"] = "helper-password" }))).StatusCode);
            using var token = app.Client(("X-Admin-Token", "configured-admin-token"));
            Check.Equal(HttpStatusCode.OK, (await token.GetAsync("/api/v1/keys")).StatusCode);
            // 0.6.1 (audit a8): admins read on the sign-in status and the Status page that the owner cannot sign in, and what to do; a visitor does not.
            var notice = (await Read(await token.GetAsync("/api/v1/auth/status")))["notice"]!.GetValue<string>();
            Check.True(notice.Contains("cannot ask for a code", StringComparison.Ordinal) && notice.Contains("AUTH_METHOD=forms", StringComparison.Ordinal) && notice.Contains("AUTH_RESET_OWNER", StringComparison.Ordinal), notice);
            using var visitor = app.Client(("X-Test-Peer", "192.168.1.31"));
            Check.True((await Read(await visitor.GetAsync("/api/v1/auth/status")))["notice"] is null);
            var service = app.Runtime.InternalServices().ToJsonString();
            Check.True(service.Contains("degraded", StringComparison.Ordinal) && service.Contains("cannot ask for a code", StringComparison.Ordinal), service);
            accounts.ResetOwnerLogin();
            Check.True((await Read(await token.GetAsync("/api/v1/auth/status")))["notice"] is null && !app.Runtime.InternalServices().ToJsonString().Contains("cannot ask for a code", StringComparison.Ordinal));
        }
    }

    private sealed class FakeRecoveryCodes : IInstanceRecoveryCodes
    {
        public bool Available { get; set; } = true;
        public List<string> Regenerated { get; } = [];
        public bool Verify(string code) => code == "backup-code-1";
        public void Regenerate(string reason) => Regenerated.Add(reason);
    }

    private static async Task OwnerTransferAndRecovery()
    {
        // The machine running the tests may itself own the proxy address used here (a Docker bridge on the CI runner).
        using var noOwnAddresses = new NoOwnAddresses();
        using var temp = new Sandbox();
        await using (var app = await Start(temp.Path, Settings(temp.Path)))
        {
            var access = app.Runtime.Access!;
            var accounts = access.Accounts;
            var owner = accounts.CreateOwner("owner", "owner-password");
            var helper = accounts.CreateUser("helper", "helper-password", Role.Admin);
            var other = accounts.CreateUser("other", "other-password", Role.Admin);
            var fake = new FakeRecoveryCodes();
            HttpClient As(Account account, string peer) => app.Client(Peer(peer, ("Cookie", AccessControlMiddleware.SessionCookie + "=" + accounts.IssueSession(account.Id))));
            using var ownerClient = As(owner, "192.168.1.11"); using var helperClient = As(helper, "192.168.1.12"); using var otherClient = As(other, "192.168.1.13");
            Check.True((await Read(await ownerClient.GetAsync("/api/v1/auth/owner-transfer")))["available"]!.GetValue<bool>());
            Check.Equal(HttpStatusCode.Forbidden, (await helperClient.PostAsync("/api/v1/auth/owner-transfer", Json(new() { ["account_id"] = other.Id, ["password"] = "helper-password" }))).StatusCode);
            Check.Equal(HttpStatusCode.BadRequest, (await ownerClient.PostAsync("/api/v1/auth/owner-transfer", Json(new() { ["account_id"] = helper.Id, ["password"] = "wrong-password" }))).StatusCode);
            using (var token = app.Client(Peer(Lan, ("X-Admin-Token", "configured-admin-token"))))
                Check.Equal(HttpStatusCode.Conflict, (await token.PostAsync("/api/v1/auth/owner-transfer", Json(new() { ["account_id"] = helper.Id, ["password"] = "owner-password" }))).StatusCode);
            Check.Equal(HttpStatusCode.OK, (await ownerClient.PostAsync("/api/v1/auth/owner-transfer", Json(new() { ["account_id"] = helper.Id, ["password"] = "owner-password" }))).StatusCode);
            var forHelper = await Read(await helperClient.GetAsync("/api/v1/auth/owner-transfer"));
            Check.True(forHelper["pending"]!["yours_to_confirm"]!.GetValue<bool>() && forHelper["pending"]!["from"]!.GetValue<string>() == "owner", forHelper.ToJsonString());
            Check.True(!(await Read(await ownerClient.GetAsync("/api/v1/auth/owner-transfer")))["pending"]!["yours_to_confirm"]!.GetValue<bool>());
            Check.True((await Read(await otherClient.GetAsync("/api/v1/auth/owner-transfer")))["pending"] is null, "nobody else reads it");
            // The wrong confirmer (another admin, the owner) changes nothing; cancelling and starting again works.
            Check.Equal(HttpStatusCode.Conflict, (await otherClient.PostAsync("/api/v1/auth/owner-transfer/confirm", Json(new() { ["password"] = "other-password" }))).StatusCode);
            Check.Equal(HttpStatusCode.Conflict, (await ownerClient.PostAsync("/api/v1/auth/owner-transfer/confirm", Json(new() { ["password"] = "owner-password" }))).StatusCode);
            Check.Equal(HttpStatusCode.NotFound, (await otherClient.DeleteAsync("/api/v1/auth/owner-transfer")).StatusCode);
            Check.Equal(HttpStatusCode.OK, (await helperClient.DeleteAsync("/api/v1/auth/owner-transfer")).StatusCode);
            Check.Equal(HttpStatusCode.Conflict, (await helperClient.PostAsync("/api/v1/auth/owner-transfer/confirm", Json(new() { ["password"] = "helper-password" }))).StatusCode);
            Check.Equal(HttpStatusCode.OK, (await ownerClient.PostAsync("/api/v1/auth/owner-transfer", Json(new() { ["account_id"] = helper.Id, ["password"] = "owner-password" }))).StatusCode);
            Check.Equal(HttpStatusCode.BadRequest, (await helperClient.PostAsync("/api/v1/auth/owner-transfer/confirm", Json(new() { ["password"] = "wrong-password" }))).StatusCode);
            Check.True(accounts.Accounts().Single(account => account.Role == Role.Owner).Id == owner.Id, "nothing changed yet");
            access.RecoveryCodes = fake;
            // 0.6.1 (audit a8): what the old owner holds before the handover: the automatic admin token and a key they made.
            var oldToken = accounts.AutomaticAdminToken;
            var (_, oldOwnerKey) = accounts.CreateKey("Owner's script", "admin", Role.Admin);
            using (var before = app.Client(Peer(Lan, ("X-Admin-Token", oldToken))))
                Check.Equal(HttpStatusCode.OK, (await before.GetAsync("/api/v1/keys")).StatusCode);
            var confirmed = await helperClient.PostAsync("/api/v1/auth/owner-transfer/confirm", Json(new() { ["password"] = "helper-password" }));
            var answer = await Read(confirmed);
            var newToken = accounts.AutomaticAdminToken;
            Check.True(newToken != oldToken && answer["admin_token_regenerated"]!.GetValue<bool>() && answer["configured_admin_token"]!.GetValue<bool>()
                && answer["note"]!.GetValue<string>().Contains("admin token was replaced", StringComparison.Ordinal) && answer["note"]!.GetValue<string>().Contains("ADMIN_TOKEN", StringComparison.Ordinal)
                && !answer.ToJsonString().Contains(newToken, StringComparison.Ordinal), "the token is replaced and not answered");
            using (var old = app.Client(Peer(Lan, ("X-Admin-Token", oldToken))))
                Check.Equal(HttpStatusCode.Unauthorized, (await old.GetAsync("/api/v1/keys")).StatusCode);
            using (var current = app.Client(Peer(Lan, ("X-Admin-Token", newToken))))
                Check.Equal(HttpStatusCode.OK, (await current.GetAsync("/api/v1/keys")).StatusCode);
            // The old owner's key works on as what it always was, an admin key: nothing owner-only opens for it.
            using (var key = app.Client(Peer(Lan, ("X-Api-Key", oldOwnerKey))))
            {
                Check.Equal(HttpStatusCode.OK, (await key.GetAsync("/api/v1/keys")).StatusCode);
                Check.True((await Read(await key.GetAsync("/api/v1/keys")))["admin_token"] is null, "the new token is not shown to it");
                Check.Equal(HttpStatusCode.Forbidden, (await key.GetAsync("/api/v1/accounts")).StatusCode);
                Check.Equal(HttpStatusCode.Forbidden, (await key.PostAsync("/api/v1/keys/admin-token/regenerate", null)).StatusCode);
            }
            Check.True(access.Log.Snapshot("admin-token-regenerated")["items"]!.AsArray().Any(row => row!["detail"]!.GetValue<string>().Contains("owner handover", StringComparison.Ordinal))
                && !access.Log.Snapshot(null, 1000).ToJsonString().Contains(newToken, StringComparison.Ordinal));
            Check.True(confirmed.StatusCode == HttpStatusCode.OK && answer["owner"]!.GetValue<string>() == "helper" && answer["admin"]!.GetValue<string>() == "owner" && answer["backup_recovery_codes_regenerated"]!.GetValue<bool>(), answer.ToJsonString());
            Check.Equal(1, fake.Regenerated.Count);
            // Both are signed out, and since 0.6.1 (audit p5b: the key that signs sessions is replaced with the handover)
            // every other account too. Signed in again, the roles are swapped.
            Check.Equal(HttpStatusCode.Unauthorized, (await ownerClient.GetAsync("/api/v1/auth/me")).StatusCode);
            Check.Equal(HttpStatusCode.Unauthorized, (await helperClient.GetAsync("/api/v1/auth/me")).StatusCode);
            Check.Equal(HttpStatusCode.Unauthorized, (await otherClient.GetAsync("/api/v1/auth/me")).StatusCode);
            using var newOwner = As(accounts.FindByName("helper")!, "192.168.1.12"); using var oldOwner = As(accounts.FindByName("owner")!, "192.168.1.11");
            Check.Equal("owner", (await Read(await newOwner.GetAsync("/api/v1/auth/me")))["role"]!.GetValue<string>());
            Check.Equal("admin", (await Read(await oldOwner.GetAsync("/api/v1/auth/me")))["role"]!.GetValue<string>());
            Check.Equal(HttpStatusCode.Forbidden, (await oldOwner.GetAsync("/api/v1/accounts")).StatusCode);
            Check.Equal(HttpStatusCode.OK, (await newOwner.GetAsync("/api/v1/accounts")).StatusCode);
            var events = access.Log.Snapshot(null, 1000)["items"]!.AsArray();
            foreach (var kind in new[] { "owner-transfer-started", "owner-transfer-cancelled", "owner-transfer-completed" })
                Check.True(events.Any(row => row!["kind"]!.GetValue<string>() == kind), "logged: " + kind);
            Check.True(events.First(row => row!["kind"]!.GetValue<string>() == "owner-transfer-completed")!["detail"]!.GetValue<string>().Contains("helper is the owner now", StringComparison.Ordinal));

            // AUTH-9 recovery: only with the instance's backup recovery codes (SET-12); until then the answer names AUTH_RESET_OWNER.
            using var visitor = app.Client(Peer("192.168.1.50"));
            access.RecoveryCodes = null;
            Check.True(!(await Read(await visitor.GetAsync("/api/v1/auth/status")))["owner_recovery"]!.GetValue<bool>());
            var unavailable = await visitor.PostAsync("/api/v1/auth/owner-recovery", Json(new() { ["recovery_code"] = "backup-code-1", ["password"] = "recovered-password" }));
            Check.True(unavailable.StatusCode == HttpStatusCode.Conflict && (await Read(unavailable))["detail"]!.GetValue<string>().Contains("AUTH_RESET_OWNER", StringComparison.Ordinal));
            access.RecoveryCodes = fake;
            Check.True((await Read(await visitor.GetAsync("/api/v1/auth/status")))["owner_recovery"]!.GetValue<bool>());
            Enable(accounts, helper.Id, "helper-password", UnixNow());
            Check.Equal(HttpStatusCode.BadRequest, (await visitor.PostAsync("/api/v1/auth/owner-recovery", Json(new() { ["recovery_code"] = "backup-code-1", ["password"] = "short" }))).StatusCode);
            Check.Equal(HttpStatusCode.Unauthorized, (await visitor.PostAsync("/api/v1/auth/owner-recovery", Json(new() { ["recovery_code"] = "not-a-code", ["password"] = "recovered-password" }))).StatusCode);
            Check.True(accounts.FindByName("helper")!.TwoFactor && accounts.VerifyPassword("helper", "helper-password") is not null, "a wrong code changes nothing");
            var recovered = await visitor.PostAsync("/api/v1/auth/owner-recovery", Json(new() { ["recovery_code"] = "backup-code-1", ["password"] = "recovered-password" }));
            Check.True(recovered.StatusCode == HttpStatusCode.OK && !recovered.Headers.Contains("Set-Cookie"), "recovered; the owner signs in on the login page");
            var login = await visitor.PostAsync("/api/v1/auth/login", Json(new() { ["username"] = "helper", ["password"] = "recovered-password" }));
            Check.True(login.Headers.Contains("Set-Cookie") && (await Read(login))["role"]!.GetValue<string>() == "owner", "the new password signs the owner in, without a code");
            Check.True(access.Log.Snapshot("owner-recovered")["items"]!.AsArray().Count == 1 && !access.Log.Snapshot(null, 1000).ToJsonString().Contains("backup-code-1", StringComparison.Ordinal));
        }
        // External sign-in: the owner is whoever AUTH_OWNER_EXTERNAL_USER names; no handover and no recovery here.
        using var external = new Sandbox();
        await using (var app = await Start(external.Path, Settings(external.Path, "external") with { AuthOwnerExternalUser = "boss", AuthTrustedProxies = Proxy, AuthFallbackMethod = "forms" }))
        {
            var accounts = app.Runtime.Access!.Accounts;
            app.Runtime.Access.RecoveryCodes = new FakeRecoveryCodes();
            var boss = accounts.FindByName("boss")!;
            accounts.SetExternalOwnerPassword(boss.Id, "boss-password");
            var helper = accounts.CreateUser("helper", "helper-password", Role.Admin);
            foreach (var headers in new[] { Peer(Proxy, ("Remote-User", "boss")), Peer(Lan, ("Cookie", AccessControlMiddleware.SessionCookie + "=" + accounts.IssueSession(boss.Id))) })
            {
                using var client = app.Client(headers);
                var status = await Read(await client.GetAsync("/api/v1/auth/owner-transfer"));
                Check.True(!status["available"]!.GetValue<bool>() && status["reason"]!.GetValue<string>().Contains("AUTH_OWNER_EXTERNAL_USER", StringComparison.Ordinal), status.ToJsonString());
                var refused = await client.PostAsync("/api/v1/auth/owner-transfer", Json(new() { ["account_id"] = helper.Id, ["password"] = "boss-password" }));
                Check.True(refused.StatusCode == HttpStatusCode.Conflict && (await Read(refused))["detail"]!.GetValue<string>().Contains("AUTH_OWNER_EXTERNAL_USER", StringComparison.Ordinal));
            }
            Check.True(accounts.PendingOwnerTransfer() is null && accounts.Accounts().Single(account => account.Role == Role.Owner).Name == "boss");
            using var visitor = app.Client(Peer(Lan));
            Check.Equal(HttpStatusCode.Conflict, (await visitor.PostAsync("/api/v1/auth/owner-recovery", Json(new() { ["recovery_code"] = "backup-code-1", ["password"] = "recovered-password" }))).StatusCode);
            Check.True(!(await Read(await visitor.GetAsync("/api/v1/auth/status")))["owner_recovery"]!.GetValue<bool>());
        }
    }
}

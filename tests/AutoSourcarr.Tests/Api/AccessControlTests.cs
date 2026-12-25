using System.Net;
using System.Net.Http.Json;
using System.Text;
using System.Text.Json.Nodes;
using AutoSourcarr.Api;
using AutoSourcarr.Api.Http;
using AutoSourcarr.Api.Security;
using AutoSourcarr.Core.Accounts;
using AutoSourcarr.Core.Settings;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;

namespace AutoSourcarr.Tests.Api;

/// <summary>
/// Phase 5 "Done when": every API route is covered by a role test, and the reset routes refuse cross-site posts.
/// Runs the whole app (external mode), lists every route the app maps, and checks each against anonymous, guest,
/// reader and script callers (refused before any handler runs, so nothing is changed) and against the policy for admins.
/// </summary>
public static partial class AccessControlTests
{
    public static void Register(TestSuite suite)
    {
        RegisterTwoFactor(suite);
        RegisterGuestPage(suite); // 0.6.2 (GST-1): AccessControlTests.GuestPage.cs
        suite.Add("app icon: a changed APP_ICON reaches a browser that holds the old icon; pages name the icon in their links", () => AppIconFollowsSetting().GetAwaiter().GetResult());
        suite.Add("accounts: password hashes, owner first boot, sessions end on password change, keys shown once and revocable", Accounts);
        suite.Add("accounts: failed sign-ins slow down, then refuse; a burst is reported once", Throttle);
        suite.Add("accounts: the failed sign-in table is bounded per address and expires", () =>
        {
            var now = DateTimeOffset.Parse("2026-12-18T20:00:00Z", System.Globalization.CultureInfo.InvariantCulture);
            var throttle = new LoginThrottle(() => now);
            for (var i = 0; i < LoginThrottle.MaxNamesPerAddress; i++) Check.True(throttle.Before("10.0.0.1", "name" + i) is not null);
            // At capacity: slowed to the longest delay and the table does not grow; the address's own attempts are still counted,
            // so past 100 in the window its further new names are refused (it cannot guess without limit).
            // At capacity the table does not grow, but every attempt is still counted for its address in a fixed-size
            // table: past 100 in the window the address's further new names are refused (it cannot guess without limit).
            for (var i = 0; i < 500; i++)
                Check.Equal(i < LoginThrottle.AddressLimitAtCapacity, throttle.Before("10.0.0.1", "new" + i) is not null);
            Check.Equal(1 + 2 * LoginThrottle.MaxNamesPerAddress, throttle.Buckets);
            // Attempts on one name from an address it never signed in from take turns, one per 30 s, and are refused when
            // the queue would pass five minutes: the name cannot be guessed without limit.
            var queue = new LoginThrottle(() => now);
            for (var i = 0; i < LoginThrottle.MaxNamesPerAddress; i++) queue.Before("10.3.0.1", "fill" + i);
            for (var turn = 1; turn <= 10; turn++) Check.Equal(TimeSpan.FromSeconds(30 * turn), queue.Before("10.3.0.1", "owner"));
            Check.True(queue.Before("10.3.0.1", "OWNER ") is null, "the queue on a name is bounded");
            // The owner of the name is not locked out by that: an address the name signed in from before skips the queue.
            queue.Before("10.3.0.2", "owner"); queue.Succeeded("10.3.0.2", "owner");
            for (var i = 0; i < LoginThrottle.MaxNamesPerAddress; i++) queue.Before("10.3.0.2", "other" + i);
            Check.Equal(TimeSpan.FromSeconds(30), queue.Before("10.3.0.2", "owner"));
            Check.True(queue.Before("10.3.0.9", "owner") is not null, "an address without the name's attempts on record uses the normal limits");
            now = now.AddMinutes(6);
            Check.Equal(TimeSpan.FromSeconds(30), queue.Before("10.3.0.1", "owner")); // the queue drains with time
            now = now.AddMinutes(-6);
            Check.True(throttle.Before("10.0.0.1", "NAME3") is not null, "a name this address already tried keeps its own limit");
            Check.True(throttle.Before("10.0.0.2", "new1") is not null, "another address is not affected");
            throttle.Succeeded("10.0.0.1", "name3");
            Check.True(throttle.Before("10.0.0.1", "new1") is not null, "a successful sign-in frees a place");
            now = now.AddMinutes(16);
            Check.True(throttle.Before("10.0.0.1", "later") is not null, "expired entries are removed");
            Check.Equal(3, throttle.Buckets);
        });
        suite.Add("access: every route of the app refuses anonymous, guest, reader and script-guest callers where the policy says so; admins reach every admin route", () => RouteMatrix().GetAwaiter().GetResult());
        suite.Add("access: forms sign-in, first-boot owner, owner-only routes, external groups and basic sign-in", () => SignIn().GetAwaiter().GetResult());
        suite.Add("access: the reset routes refuse cross-site posts even with the admin token", () => CrossSiteResets().GetAwaiter().GetResult());
        suite.Add("access: only the owner changes the sign-in settings or sees the automatic admin token (re-audit C1, C3)", () => OwnerSettings().GetAwaiter().GetResult());
        suite.Add("access: the external owner follows AUTH_OWNER_EXTERNAL_USER at every start, and a missing one is reported", () => ExternalOwner().GetAwaiter().GetResult());
        suite.Add("auth: the public sign-in status hides the proxy list from visitors; the session cookie is Secure behind any https proxy", () => PublicStatusAndCookie().GetAwaiter().GetResult());
        suite.Add("trusted proxies: the word gateway is read from /proc/net/route (default route, several routes, none, malformed) and matches only that address", Gateway);
        suite.Add("sign-in: without the fallback an off-proxy request is refused and its identity headers are ignored; admins see where a request came from (auth status, Status)", () => OffProxyWithoutFallback().GetAwaiter().GetResult());
        suite.Add("sign-in: the forms fallback (AUTH_FALLBACK_METHOD) signs in off-proxy with a local password, ignores identity headers there, and a session gives a proxy request no rights", () => FormsFallback().GetAwaiter().GetResult());
        suite.Add("sign-in: the optional proxy secret (AUTH_PROXY_SECRET): unset changes nothing; set, a trusted address is the proxy only with the matching header, and the value is never answered or logged", () => ProxySecret().GetAwaiter().GetResult());
        suite.Add("accounts: rebinding the owner ends its sessions; a forms password stays, a password set under another external name goes", Rebind);
        suite.Add("accounts: a damaged accounts.json never reopens owner setup; a missing config.key is not recreated over saved secrets", Damage);
        RegisterGuests(suite); // 0.6.2 (GST-1, GST-2, PERF-11): AccessControlTests.Guests.cs
        RegisterSecurity58(suite); // 0.6.2: the security read of guest access (report 58): AccessControlTests.Security58.cs
        RegisterReports(suite); // 0.6.2 (GST-5, GST-8): AccessControlTests.Reports.cs
        RegisterRequests(suite); // 0.6.2 (GST-3, GST-4): AccessControlTests.Requests.cs
        RegisterVotes(suite); // 0.6.2 (GST-6, GST-7): AccessControlTests.Votes.cs
        RegisterGuestGate(suite); // 0.6.2 (PIPE-8, PERF-11; audit g12): AccessControlTests.GuestGate.cs
    }

    private static async Task ExternalOwner()
    {
        using var temp = new Sandbox();
        (string, string)[] From(string user) => [("Remote-User", user), ("Sec-Fetch-Site", "same-origin"), ("X-Test-Peer", "172.18.0.9")];
        async Task<string> RoleOf(App app, string user)
        {
            using var client = app.Client(From(user));
            var answer = await client.GetAsync("/api/v1/auth/me");
            return answer.IsSuccessStatusCode ? (await answer.Content.ReadFromJsonAsync<JsonObject>())!["role"]!.GetValue<string>() : ((int)answer.StatusCode).ToString(System.Globalization.CultureInfo.InvariantCulture);
        }
        // 0.6.0: what the setup's Owner account step reads. groups = the Remote-Groups header, null for none.
        async Task<JsonObject> StatusOf(App app, string? user, string? groups = null)
        {
            using var client = user is null ? app.Client(("Sec-Fetch-Site", "same-origin")) : groups is null ? app.Client(From(user)) : app.Client([.. From(user), ("Remote-Groups", groups)]);
            return (await client.GetFromJsonAsync<JsonObject>("/api/v1/auth/status"))!;
        }
        string ownerId;
        await using (var app = await Start(temp.Path, Settings(temp.Path)))
            ownerId = app.Runtime.Access!.Accounts.CreateOwner("owner", "owner-password").Id;
        // The owner was made with forms sign-in; external sign-in without the variable has no owner and says so.
        await using (var app = await Start(temp.Path, Settings(temp.Path, "external") with { AuthTrustedProxies = "172.18.0.9" }))
        {
            Check.True(app.Runtime.SignInProblem is { } problem && problem.Contains("AUTH_OWNER_EXTERNAL_USER", StringComparison.Ordinal), "the Status sign-in problem names the missing owner");
            Check.True(app.Runtime.Errors.Snapshot(20, includeResolved: false).ToJsonString().Contains("AUTH_OWNER_EXTERNAL_USER", StringComparison.Ordinal), "a persistent admin notice");
            Check.True(await RoleOf(app, "owner") != "owner", "a forms owner name is not an external owner");
            Check.Equal("local", app.Runtime.Access!.Accounts.Accounts().Single(account => account.Role == Role.Owner).Source);
            // The setup is told that no owner is bound (a password owner does not count) and never asks for a password.
            var admin = await StatusOf(app, "alice", "admins");
            Check.True(admin["signed_in"]!.GetValue<bool>() && !admin["setup_required"]!.GetValue<bool>() && admin["owner_bound"]!.GetValue<bool>() == false && admin["owner"] is null, admin.ToJsonString());
            var visitor = await StatusOf(app, null);
            Check.True(visitor["owner_bound"] is null && visitor["owner"] is null, "a visitor learns nothing about the owner: " + visitor.ToJsonString());
        }
        // The variable names the owner: the existing account is bound to it, keeps its id, and the security log says so.
        await using (var app = await Start(temp.Path, Settings(temp.Path, "external") with { AuthTrustedProxies = "172.18.0.9", AuthOwnerExternalUser = "boss" }))
        {
            Check.Equal("owner", await RoleOf(app, "boss"));
            Check.True(await RoleOf(app, "owner") != "owner", "the old name is no longer owner");
            Check.True(app.Runtime.SignInProblem is null, app.Runtime.SignInProblem ?? "");
            var owner = app.Runtime.Access!.Accounts.Accounts().Single(account => account.Role == Role.Owner);
            Check.True(owner.Id == ownerId && owner.Source == "external" && owner.Name == "boss", owner.ToString());
            var events = app.Runtime.Access.Log.Snapshot("owner-rebound")["items"]!.AsArray();
            Check.True(events.Count == 1 && events[0]!["user"]!.GetValue<string>() == "boss", events.ToJsonString());
            // Bound: admins and the owner read the owner's name, a guest only that there is one.
            var boss = await StatusOf(app, "boss");
            Check.True(boss["role"]!.GetValue<string>() == "owner" && boss["owner"]!.GetValue<string>() == "boss" && boss["owner_bound"]!.GetValue<bool>(), boss.ToJsonString());
            Check.Equal("boss", (await StatusOf(app, "alice", "admins"))["owner"]!.GetValue<string>());
            var guest = await StatusOf(app, "kim", "family");
            Check.True(guest["role"]!.GetValue<string>() == "guest" && guest["owner"] is null && guest["owner_bound"]!.GetValue<bool>(), guest.ToJsonString());
            // The name counts only from the trusted proxy, as before.
            using var spoof = app.Client(("Remote-User", "boss"), ("Sec-Fetch-Site", "same-origin"), ("X-Test-Peer", "10.1.2.3"));
            Check.Equal(HttpStatusCode.Unauthorized, (await spoof.GetAsync("/api/v1/keys")).StatusCode);
        }
        // A corrected name moves the binding; an unchanged one writes nothing.
        await using (var app = await Start(temp.Path, Settings(temp.Path, "external") with { AuthTrustedProxies = "172.18.0.9", AuthOwnerExternalUser = "chief" }))
        {
            Check.Equal("owner", await RoleOf(app, "chief"));
            Check.True(await RoleOf(app, "boss") != "owner", "the earlier name is no longer owner");
        }
        await using (var app = await Start(temp.Path, Settings(temp.Path, "external") with { AuthTrustedProxies = "172.18.0.9", AuthOwnerExternalUser = " CHIEF " }))
        {
            Check.Equal("owner", await RoleOf(app, "chief"));
            Check.Equal(2, app.Runtime.Access!.Log.Snapshot("owner-rebound")["items"]!.AsArray().Count);
        }
        // With forms sign-in the variable does nothing.
        using var forms = new Sandbox();
        await using (var app = await Start(forms.Path, Settings(forms.Path)))
            app.Runtime.Access!.Accounts.CreateOwner("owner", "owner-password");
        await using (var app = await Start(forms.Path, Settings(forms.Path) with { AuthOwnerExternalUser = "boss" }))
        {
            Check.Equal("owner", app.Runtime.Access!.Accounts.Accounts().Single(account => account.Role == Role.Owner).Name);
            Check.True(app.Runtime.SignInProblem is null);
            // Forms sign-in has no binding to report.
            using var anyone = app.Client(("Sec-Fetch-Site", "same-origin"));
            var status = (await anyone.GetFromJsonAsync<JsonObject>("/api/v1/auth/status"))!;
            Check.True(status["owner_bound"] is null && status["owner"] is null, status.ToJsonString());
        }
    }

    private const string RouteHeader = "Iface\tDestination\tGateway \tFlags\tRefCnt\tUse\tMetric\tMask\t\tMTU\tWindow\tIRTT\n";

    private static void Gateway()
    {
        static string? Parsed(string table) => TrustedProxies.ParseDefaultGateway(table)?.ToString();
        // A container on a Docker bridge: the default route and the network's own route.
        Check.Equal("172.18.0.1", Parsed(RouteHeader + "eth0\t00000000\t010012AC\t0003\t0\t0\t0\t00000000\t0\t0\t0\neth0\t000012AC\t00000000\t0001\t0\t0\t0\t0000FFFF\t0\t0\t0\n"));
        // Several routes: a subnet route through another gateway does not count, and of two default routes the lower metric wins.
        Check.Equal("192.168.1.1", Parsed(RouteHeader + "eth1\t0000000A\t0100000A\t0003\t0\t0\t0\t000000FF\t0\t0\t0\nwlan0\t00000000\tFE01A8C0\t0003\t0\t0\t600\t00000000\t0\t0\t0\r\neth0\t00000000\t0101A8C0\t0003\t0\t0\t100\t00000000\t0\t0\t0\n"));
        // No default route, an empty file, nothing at all.
        Check.True(Parsed(RouteHeader + "eth0\t000012AC\t00000000\t0001\t0\t0\t0\t0000FFFF\t0\t0\t0\n") is null);
        Check.True(Parsed("") is null && Parsed(RouteHeader) is null && TrustedProxies.ParseDefaultGateway(null) is null);
        // Malformed: too few columns, not hex, a route that is down or has no gateway flag, a zero or loopback gateway.
        foreach (var line in new[] { "eth0\t00000000\t010012AC", "eth0\t00000000\tZZ0012AC\t0003\t0\t0\t0\t00000000\t0\t0\t0", "eth0\t00000000\t010012AC\t0002\t0\t0\t0\t00000000\t0\t0\t0",
            "eth0\t00000000\t010012AC\t0001\t0\t0\t0\t00000000\t0\t0\t0", "eth0\t00000000\t00000000\t0003\t0\t0\t0\t00000000\t0\t0\t0", "lo\t00000000\t0100007F\t0003\t0\t0\t0\t00000000\t0\t0\t0",
            "eth0\t00000000\t010012AC\t0003\t0\t0\tx\t00000000\t0\t0\t0", "eth0\t00000000\t10012AC\t0003\t0\t0\t0\t00000000\t0\t0\t0", "\u0000\u0001 garbage \t\t" })
            Check.True(Parsed(RouteHeader + line + "\n") is null, line);
        // A malformed line does not hide a good one.
        Check.Equal("172.18.0.1", Parsed("garbage\n" + RouteHeader + "eth0\t00000000\tnothex\t0003\t0\t0\t0\t00000000\t0\t0\t0\neth0\t00000000\t010012AC\t0003\t0\t0\t0\t00000000\t0\t0\t0\n"));
        var gateway = TrustedProxies.Gateway; var ownAddresses = TrustedProxies.OwnAddresses;
        // The machine running the tests may itself own 172.18.0.1 (a Docker bridge on the CI runner).
        TrustedProxies.OwnAddresses = () => new HashSet<System.Net.IPAddress>();
        try
        {
            TrustedProxies.Gateway = () => System.Net.IPAddress.Parse("172.18.0.1");
            Check.True(TrustedProxies.Trusted(System.Net.IPAddress.Parse("172.18.0.1"), "gateway") && TrustedProxies.Trusted(System.Net.IPAddress.Parse("::ffff:172.18.0.1"), " Gateway "), "the gateway itself");
            foreach (var other in new[] { "172.18.0.2", "172.18.0.0", "172.17.0.1", "192.168.1.20", "127.0.0.1", "203.0.113.9" })
                Check.True(!TrustedProxies.Trusted(System.Net.IPAddress.Parse(other), "gateway"), "gateway does not trust " + other);
            Check.True(!TrustedProxies.Trusted(null, "gateway"));
            Check.True(TrustedProxies.Trusted(System.Net.IPAddress.Parse("10.0.0.5"), "gateway, 10.0.0.5"), "addresses next to the keyword still count");
            Check.Equal(0, TrustedProxies.Problems("gateway", external: true).Count);
            Check.Equal("gateway = 172.18.0.1", TrustedProxies.GatewayNote("10.0.0.5, GATEWAY"));
            Check.True(TrustedProxies.GatewayNote("10.0.0.5") is null);
            // Not Linux, or the route table could not be read: the keyword matches nothing and the list says so.
            TrustedProxies.Gateway = () => null;
            Check.True(!TrustedProxies.Trusted(System.Net.IPAddress.Parse("172.18.0.1"), "gateway"));
            Check.True(TrustedProxies.Problems("gateway", external: true).Single().Contains("could not be read", StringComparison.Ordinal));
            Check.True(TrustedProxies.GatewayNote("gateway")!.Contains("unknown", StringComparison.Ordinal));
            // The gateway is never trusted when it is one of this machine's own addresses (host networking on the host itself).
            var before = TrustedProxies.OwnAddresses;
            TrustedProxies.Gateway = () => System.Net.IPAddress.Parse("172.18.0.1");
            TrustedProxies.OwnAddresses = () => new HashSet<System.Net.IPAddress> { System.Net.IPAddress.Parse("172.18.0.1") };
            try { Check.True(!TrustedProxies.Trusted(System.Net.IPAddress.Parse("172.18.0.1"), "gateway")); }
            finally { TrustedProxies.OwnAddresses = before; }
        }
        finally { TrustedProxies.Gateway = gateway; TrustedProxies.OwnAddresses = ownAddresses; }
        // AUTH_LOCAL_NETWORKS: empty is every address; a list matches only its entries and never a request without a peer.
        Check.True(TrustedProxies.InNetworks(System.Net.IPAddress.Parse("203.0.113.9"), "") && TrustedProxies.InNetworks(null, " "));
        Check.True(TrustedProxies.InNetworks(System.Net.IPAddress.Parse("::ffff:192.168.1.20"), "10.0.0.0/8, 192.168.1.0/24") && TrustedProxies.InNetworks(System.Net.IPAddress.Parse("10.9.9.9"), "10.9.9.9"));
        Check.True(!TrustedProxies.InNetworks(System.Net.IPAddress.Parse("192.168.2.20"), "192.168.1.0/24") && !TrustedProxies.InNetworks(null, "192.168.1.0/24") && !TrustedProxies.InNetworks(System.Net.IPAddress.Parse("192.168.1.20"), "lan"));
        Check.True(TrustedProxies.NetworkProblems("192.168.1.0/24, lan", "AUTH_LOCAL_NETWORKS").Single().Contains("lan", StringComparison.Ordinal) && TrustedProxies.NetworkProblems("", "AUTH_LOCAL_NETWORKS").Count == 0);
    }

    private const string Proxy = "172.18.0.1", Lan = "192.168.1.20";
    private static (string, string)[] Peer(string peer, params (string, string)[] headers) => [("Sec-Fetch-Site", "same-origin"), ("X-Test-Peer", peer), .. headers];
    private static async Task<string> RoleSeen(App app, params (string, string)[] headers)
    {
        using var client = app.Client(headers);
        var answer = await client.GetAsync("/api/v1/auth/me");
        return answer.IsSuccessStatusCode ? (await answer.Content.ReadFromJsonAsync<JsonObject>())!["role"]!.GetValue<string>() : ((int)answer.StatusCode).ToString(System.Globalization.CultureInfo.InvariantCulture);
    }
    private static async Task<HttpResponseMessage> Login(App app, string peer, string name, string password, params (string, string)[] headers)
    {
        using var client = app.Client(Peer(peer, headers));
        return await client.PostAsync("/api/v1/auth/login", Json(new() { ["username"] = name, ["password"] = password }));
    }

    private static async Task OffProxyWithoutFallback()
    {
        using var temp = new Sandbox();
        var gateway = TrustedProxies.Gateway; var ownAddresses = TrustedProxies.OwnAddresses;
        // The machine running the tests may itself own 172.18.0.1 (a Docker bridge on the CI runner).
        TrustedProxies.OwnAddresses = () => new HashSet<System.Net.IPAddress>();
        TrustedProxies.Gateway = () => System.Net.IPAddress.Parse(Proxy);
        try
        {
            await using var app = await Start(temp.Path, Settings(temp.Path, "external") with { AuthOwnerExternalUser = "boss", AuthTrustedProxies = "gateway" });
            Check.True(app.Runtime.SignInProblem is null, app.Runtime.SignInProblem ?? "");
            Check.Equal("owner", await RoleSeen(app, Peer(Proxy, ("Remote-User", "boss"))));
            // The keyword is the gateway only: its neighbours on the Docker network and the LAN name nobody.
            foreach (var peer in new[] { "172.18.0.2", "172.18.0.3", Lan, "127.0.0.1" })
                Check.Equal("401", await RoleSeen(app, Peer(peer, ("Remote-User", "boss"), ("Remote-Groups", "admins"))));
            using var visitor = app.Client(Peer(Lan, ("Remote-User", "boss")));
            Check.Equal(HttpStatusCode.Unauthorized, (await visitor.GetAsync("/")).StatusCode);
            Check.Equal(HttpStatusCode.Conflict, (await Login(app, Lan, "boss", "any-password-1")).StatusCode);
            var shown = (await visitor.GetFromJsonAsync<JsonObject>("/api/v1/auth/status"))!;
            Check.True(shown["method"]!.GetValue<string>() == "external" && !shown["fallback"]!.GetValue<bool>() && !shown["signed_in"]!.GetValue<bool>() && shown["request"] is null, shown.ToJsonString());
            Check.True(!shown.ToJsonString().Contains("172.18", StringComparison.Ordinal) && !shown.ToJsonString().Contains(Lan, StringComparison.Ordinal), "a visitor reads no address");
            // An admin (here the admin token) sees where the request came from and whether the header was sent, never its value.
            using var admin = app.Client(Peer(Lan, ("X-Admin-Token", "configured-admin-token"), ("Remote-User", "secret-name")));
            var detail = (await admin.GetFromJsonAsync<JsonObject>("/api/v1/auth/status"))!;
            var request = detail["request"]!.AsObject();
            Check.True(request["address"]!.GetValue<string>() == Lan && !request["trusted_proxy"]!.GetValue<bool>() && request["identity_header_sent"]!.GetValue<bool>(), detail.ToJsonString());
            Check.Equal("gateway = 172.18.0.1", request["gateway"]!.GetValue<string>());
            Check.True(!detail.ToJsonString().Contains("secret-name", StringComparison.Ordinal), "the header value is never echoed");
            using var ownerClient = app.Client(Peer(Proxy, ("Remote-User", "boss")));
            var viaProxy = (await ownerClient.GetFromJsonAsync<JsonObject>("/api/v1/auth/status"))!["request"]!.AsObject();
            Check.True(viaProxy["address"]!.GetValue<string>() == Proxy && viaProxy["trusted_proxy"]!.GetValue<bool>(), viaProxy.ToJsonString());
            // Status says what the keyword resolved to and what trusting it means.
            var service = app.Runtime.InternalServices()["services"]!["sign_in"]!;
            Check.True(service["state"]!.GetValue<string>() == "ready" && service["message"]!.GetValue<string>().Contains("gateway = 172.18.0.1", StringComparison.Ordinal)
                && service["message"]!.GetValue<string>().Contains("identity header themselves", StringComparison.Ordinal) && service["message"]!.GetValue<string>().Contains("AUTH_FALLBACK_METHOD=none", StringComparison.Ordinal), service.ToJsonString());
            // Without the fallback there is no password to set.
            Check.True(!(await ownerClient.GetFromJsonAsync<JsonObject>("/api/v1/auth/me"))!["can_set_password"]!.GetValue<bool>());
            Check.Equal(HttpStatusCode.Conflict, (await ownerClient.PostAsync("/api/v1/auth/password", Json(new() { ["password"] = "lan-password-1" }))).StatusCode);
            Check.True(!app.Runtime.Access!.Accounts.Accounts().Single().HasPassword);
            // A gateway that could not be read: the keyword trusts nobody and Status says so.
            TrustedProxies.Gateway = () => null;
            Check.Equal("401", await RoleSeen(app, Peer(Proxy, ("Remote-User", "boss"))));
            Check.True(app.Runtime.SignInProblem is { } problem && problem.Contains("could not be read", StringComparison.Ordinal));
            Check.Equal("degraded", app.Runtime.InternalServices()["services"]!["sign_in"]!["state"]!.GetValue<string>());
        }
        finally { TrustedProxies.Gateway = gateway; TrustedProxies.OwnAddresses = ownAddresses; }
    }

    /// <summary>The machine running the tests may itself own 172.18.0.1 (a Docker bridge on the CI runner).</summary>
    private sealed class NoOwnAddresses : IDisposable
    {
        private readonly Func<IReadOnlySet<System.Net.IPAddress>> _before = TrustedProxies.OwnAddresses;
        public NoOwnAddresses() => TrustedProxies.OwnAddresses = () => new HashSet<System.Net.IPAddress>();
        public void Dispose() => TrustedProxies.OwnAddresses = _before;
    }

    private static async Task ProxySecret()
    {
        using var temp = new Sandbox();
        using var noOwnAddresses = new NoOwnAddresses();
        const string Secret = "proxy-secret-0123456789abcdef", Header = TrustedProxies.SecretHeader;
        Check.Equal("X-AutoSourcarr-Proxy-Secret", Header);
        var external = Settings(temp.Path, "external") with { AuthOwnerExternalUser = "boss", AuthTrustedProxies = Proxy };
        async Task<JsonObject> RequestSeen(App app, params (string, string)[] headers)
        {
            using var client = app.Client([.. headers, ("X-Admin-Token", "configured-admin-token")]);
            return (await client.GetFromJsonAsync<JsonObject>("/api/v1/auth/status"))!["request"]!.AsObject();
        }
        // Unset (the default): the address alone decides, as before; a header sent anyway changes nothing.
        await using (var app = await Start(temp.Path, external))
        {
            Check.Equal("owner", await RoleSeen(app, Peer(Proxy, ("Remote-User", "boss"))));
            Check.Equal("owner", await RoleSeen(app, Peer(Proxy, ("Remote-User", "boss"), (Header, "anything"))));
            Check.Equal("401", await RoleSeen(app, Peer(Lan, ("Remote-User", "boss"))));
            var seen = await RequestSeen(app, Peer(Proxy, ("Remote-User", "boss")));
            Check.True(seen["trusted_proxy"]!.GetValue<bool>() && !seen["proxy_secret_configured"]!.GetValue<bool>() && !seen["proxy_secret_matched"]!.GetValue<bool>(), seen.ToJsonString());
            Check.True(app.Runtime.SignInDetail.Contains("No proxy secret is set", StringComparison.Ordinal), app.Runtime.SignInDetail);
            // The setting is the owner's, and a short or quoted value is refused.
            using var admin = app.Client(Peer(Lan, ("X-Admin-Token", "configured-admin-token")));
            using var boss = app.Client(Peer(Proxy, ("Remote-User", "boss")));
            var revision = (await admin.GetFromJsonAsync<JsonObject>("/api/v1/settings"))!["revision"]!.GetValue<string>();
            Check.Equal(HttpStatusCode.Forbidden, (await admin.PutAsync("/api/v1/settings", Json(new() { ["revision"] = revision, ["values"] = new JsonObject { ["AUTH_PROXY_SECRET"] = Secret } }))).StatusCode);
            foreach (var bad in new[] { "short", "has-a-\"quote\"-inside-0123456789" })
                Check.Equal(HttpStatusCode.BadRequest, (await boss.PutAsync("/api/v1/settings", Json(new() { ["revision"] = revision, ["values"] = new JsonObject { ["AUTH_PROXY_SECRET"] = bad } }))).StatusCode);
        }
        // Set, without the fallback: only the matching header makes a trusted address the proxy.
        await using (var app = await Start(temp.Path, external with { AuthProxySecret = Secret }))
        {
            Check.Equal("owner", await RoleSeen(app, Peer(Proxy, ("Remote-User", "boss"), (Header, Secret))));
            Check.Equal("admin", await RoleSeen(app, Peer(Proxy, ("Remote-User", "alice"), ("Remote-Groups", "admins"), (Header, Secret))));
            // Missing, wrong, a prefix, sent twice: the identity headers are ignored exactly as off the proxy.
            Check.Equal("401", await RoleSeen(app, Peer(Proxy, ("Remote-User", "boss"), ("Remote-Groups", "admins"))));
            Check.Equal("401", await RoleSeen(app, Peer(Proxy, ("Remote-User", "boss"), (Header, "wrong-secret-0123456789abcdef"))));
            Check.Equal("401", await RoleSeen(app, Peer(Proxy, ("Remote-User", "boss"), (Header, Secret[..^1]))));
            Check.Equal("401", await RoleSeen(app, Peer(Proxy, ("Remote-User", "boss"), (Header, Secret), (Header, Secret))));
            // The secret alone, from an address that is not trusted, is nothing.
            Check.Equal("401", await RoleSeen(app, Peer(Lan, ("Remote-User", "boss"), (Header, Secret))));
            using (var page = app.Client(Peer(Proxy, ("Remote-User", "boss"))))
            {
                Check.Equal(HttpStatusCode.Unauthorized, (await page.GetAsync("/")).StatusCode);
                var visitor = (await page.GetFromJsonAsync<JsonObject>("/api/v1/auth/status"))!;
                Check.True(visitor["method"]!.GetValue<string>() == "external" && !visitor["signed_in"]!.GetValue<bool>() && visitor["request"] is null, visitor.ToJsonString());
            }
            // Admins read whether a secret is set and whether this request carried it.
            var with = await RequestSeen(app, Peer(Proxy, ("Remote-User", "boss"), (Header, Secret)));
            Check.True(with["trusted_proxy"]!.GetValue<bool>() && with["proxy_secret_configured"]!.GetValue<bool>() && with["proxy_secret_matched"]!.GetValue<bool>(), with.ToJsonString());
            var without = await RequestSeen(app, Peer(Proxy, ("Remote-User", "boss")));
            Check.True(!without["trusted_proxy"]!.GetValue<bool>() && without["proxy_secret_configured"]!.GetValue<bool>() && !without["proxy_secret_matched"]!.GetValue<bool>()
                && without["identity_header_sent"]!.GetValue<bool>(), without.ToJsonString());
            var lan = await RequestSeen(app, Peer(Lan, (Header, Secret)));
            Check.True(!lan["trusted_proxy"]!.GetValue<bool>() && !lan["proxy_secret_matched"]!.GetValue<bool>(), lan.ToJsonString());
            // Without the header the forwarded client address is not believed either (the security log shows the peer).
            using (var denied = app.Client(Peer(Proxy, ("Remote-User", "kim"), ("Remote-Groups", "family"), ("X-Forwarded-For", "203.0.113.7"), (Header, Secret))))
                Check.Equal(HttpStatusCode.Forbidden, (await denied.GetAsync("/api/v1/keys")).StatusCode);
            Check.True(app.Runtime.Access!.Log.Snapshot("access-denied")["items"]!.AsArray().Any(row => row!["address"]!.GetValue<string>() == "203.0.113.7"), "with the secret the proxy's X-Forwarded-For counts");
            Check.True(app.Runtime.SignInDetail.Contains("A proxy secret is set", StringComparison.Ordinal), app.Runtime.SignInDetail);
            // The value appears in no answer and no log: sign-in status, settings, Status, security log, admin notices.
            using var owner = app.Client(Peer(Proxy, ("Remote-User", "boss"), (Header, Secret)));
            var answers = new StringBuilder();
            foreach (var path in new[] { "/api/v1/auth/status", "/api/v1/auth/me", "/api/v1/settings", "/api/v1/status", "/api/v1/settings/schema" })
            {
                var answer = await owner.GetAsync(path);
                if (path is "/api/v1/auth/status" or "/api/v1/auth/me" or "/api/v1/settings") Check.Equal(HttpStatusCode.OK, answer.StatusCode);
                answers.Append(await answer.Content.ReadAsStringAsync());
            }
            answers.Append(app.Runtime.InternalServices().ToJsonString()).Append(app.Runtime.Access.Log.Snapshot().ToJsonString())
                .Append(app.Runtime.Errors.Snapshot(200, includeResolved: true).ToJsonString()).Append(app.Runtime.SignInDetail);
            Check.True(answers.Length > 1000 && !answers.ToString().Contains(Secret, StringComparison.Ordinal), "the secret is never answered or logged");
            Check.True(answers.ToString().Contains("AUTH_PROXY_SECRET", StringComparison.Ordinal), "the settings page lists the setting");
        }
        // Set, with the forms fallback: a trusted address without the header gets the login page like any other address.
        await using (var app = await Start(temp.Path, external with { AuthProxySecret = Secret, AuthFallbackMethod = "forms" }))
        {
            Check.Equal("owner", await RoleSeen(app, Peer(Proxy, ("Remote-User", "boss"), (Header, Secret))));
            Check.Equal("401", await RoleSeen(app, Peer(Proxy, ("Remote-User", "boss"))));
            using var visitor = app.Client(Peer(Proxy, ("Remote-User", "boss")));
            var page = await visitor.GetAsync("/");
            Check.True(page.StatusCode == HttpStatusCode.Redirect && page.Headers.Location!.ToString().StartsWith("/login", StringComparison.Ordinal), page.StatusCode.ToString());
            var shown = (await visitor.GetFromJsonAsync<JsonObject>("/api/v1/auth/status"))!;
            Check.True(shown["method"]!.GetValue<string>() == "forms" && shown["fallback"]!.GetValue<bool>() && shown["request"] is null, shown.ToJsonString());
            // A local password signs in there; that session gives a real proxy request (with the secret) no rights.
            using (var boss = app.Client(Peer(Proxy, ("Remote-User", "boss"), (Header, Secret))))
                Check.Equal(HttpStatusCode.OK, (await boss.PostAsync("/api/v1/auth/password", Json(new() { ["password"] = "lan-password-1" }))).StatusCode);
            var login = await Login(app, Proxy, "boss", "lan-password-1");
            Check.Equal(HttpStatusCode.OK, login.StatusCode);
            var session = ("Cookie", login.Headers.GetValues("Set-Cookie").First().Split(';')[0]);
            Check.Equal("owner", await RoleSeen(app, Peer(Proxy, session)));
            Check.Equal("401", await RoleSeen(app, Peer(Proxy, session, (Header, Secret))));
        }
    }

    private static async Task FormsFallback()
    {
        using var temp = new Sandbox();
        using var noOwnAddresses = new NoOwnAddresses();
        var external = Settings(temp.Path, "external") with { AuthOwnerExternalUser = "boss", AuthTrustedProxies = Proxy, AuthFallbackMethod = "forms" };
        await using (var app = await Start(temp.Path, external))
        {
            var accounts = app.Runtime.Access!.Accounts;
            // Off the proxy: the identity headers are ignored, a page goes to the login page, the API says where it is.
            Check.Equal("401", await RoleSeen(app, Peer(Lan, ("Remote-User", "boss"), ("Remote-Groups", "admins"))));
            using var visitor = app.Client(Peer(Lan, ("Remote-User", "boss")));
            var page = await visitor.GetAsync("/");
            Check.True(page.StatusCode == HttpStatusCode.Redirect && page.Headers.Location!.ToString().StartsWith("/login", StringComparison.Ordinal), page.StatusCode.ToString());
            Check.True((await (await visitor.GetAsync("/api/v1/keys")).Content.ReadAsStringAsync()).Contains("\"login\":\"/login\"", StringComparison.Ordinal));
            var shown = (await visitor.GetFromJsonAsync<JsonObject>("/api/v1/auth/status"))!;
            Check.True(shown["method"]!.GetValue<string>() == "forms" && shown["fallback"]!.GetValue<bool>() && !shown["setup_required"]!.GetValue<bool>() && !shown["signed_in"]!.GetValue<bool>()
                && shown["notice"] is null && shown["request"] is null && !shown.ToJsonString().Contains("172.18", StringComparison.Ordinal), shown.ToJsonString());
            // The owner has no password yet: no sign-in on the login page, and owner setup stays closed.
            Check.Equal(HttpStatusCode.Unauthorized, (await Login(app, Lan, "boss", "")).StatusCode);
            Check.Equal(HttpStatusCode.Unauthorized, (await Login(app, Lan, "boss", "lan-password-1", ("Remote-User", "boss"))).StatusCode);
            Check.Equal(HttpStatusCode.Conflict, (await visitor.PostAsync("/api/v1/auth/setup", Json(new() { ["username"] = "boss", ["password"] = "lan-password-1" }))).StatusCode);
            Check.True(!accounts.Accounts().Single().HasPassword && app.Runtime.SignInDetail.Contains("no password yet", StringComparison.Ordinal), app.Runtime.SignInDetail);
            Check.True(app.Runtime.Access.Log.Snapshot("login-failed")["items"]!.AsArray().Any(row => row!["address"]!.GetValue<string>() == Lan), "failed sign-ins are logged with the LAN address");
            // Through the proxy the owner sets the password; nobody else can (a group admin, an off-proxy caller).
            using var boss = app.Client(Peer(Proxy, ("Remote-User", "boss")));
            Check.True((await boss.GetFromJsonAsync<JsonObject>("/api/v1/auth/me"))!["can_set_password"]!.GetValue<bool>());
            Check.Equal(HttpStatusCode.Conflict, (await Login(app, Proxy, "boss", "lan-password-1", ("Remote-User", "boss"))).StatusCode);
            using var alice = app.Client(Peer(Proxy, ("Remote-User", "alice"), ("Remote-Groups", "admins")));
            Check.Equal(HttpStatusCode.Conflict, (await alice.PostAsync("/api/v1/auth/password", Json(new() { ["password"] = "lan-password-1" }))).StatusCode);
            Check.Equal(HttpStatusCode.Unauthorized, (await visitor.PostAsync("/api/v1/auth/password", Json(new() { ["password"] = "lan-password-1" }))).StatusCode);
            Check.Equal(HttpStatusCode.BadRequest, (await boss.PostAsync("/api/v1/auth/password", Json(new() { ["password"] = "short" }))).StatusCode);
            Check.True(!accounts.Accounts().Single().HasPassword);
            Check.Equal(HttpStatusCode.OK, (await boss.PostAsync("/api/v1/auth/password", Json(new() { ["password"] = "lan-password-1" }))).StatusCode);
            Check.True(!app.Runtime.SignInDetail.Contains("no password yet", StringComparison.Ordinal) && accounts.Accounts().Single() is { Source: "external", Name: "boss", HasPassword: true });
            // Now the owner signs in on the LAN, with the usual cookie; a wrong password is refused.
            Check.Equal(HttpStatusCode.Unauthorized, (await Login(app, Lan, "boss", "wrong-password-1")).StatusCode);
            var login = await Login(app, Lan, "boss", "lan-password-1");
            Check.Equal(HttpStatusCode.OK, login.StatusCode);
            var cookie = login.Headers.GetValues("Set-Cookie").Single(value => value.StartsWith(AccessControlMiddleware.SessionCookie, StringComparison.Ordinal));
            Check.True(cookie.Contains("httponly", StringComparison.OrdinalIgnoreCase) && cookie.Contains("samesite=strict", StringComparison.OrdinalIgnoreCase));
            var session = ("Cookie", cookie.Split(';')[0]);
            using var lanOwner = app.Client(Peer(Lan, session));
            var me = (await lanOwner.GetFromJsonAsync<JsonObject>("/api/v1/auth/me"))!;
            Check.True(me["role"]!.GetValue<string>() == "owner" && me["via"]!.GetValue<string>() == "session" && !me["can_set_password"]!.GetValue<bool>(), me.ToJsonString());
            Check.Equal(HttpStatusCode.OK, (await lanOwner.GetAsync("/api/v1/accounts")).StatusCode);
            Check.True(app.Runtime.Access.Log.Snapshot("login")["items"]!.AsArray().Any(row => row!["detail"]!.GetValue<string>().Contains("fallback", StringComparison.Ordinal)));
            // Cross-site rules are those of forms sign-in.
            using (var crossSite = app.Client(("Sec-Fetch-Site", "cross-site"), ("X-Test-Peer", Lan), session))
                Check.Equal(HttpStatusCode.Forbidden, (await crossSite.PostAsync("/api/v1/accounts", Json(new() { ["username"] = "x", ["password"] = "x-password-1", ["role"] = "admin" }))).StatusCode);
            // The owner's session gives a request from the proxy nothing: there only the proxy's header names the user.
            Check.Equal("401", await RoleSeen(app, Peer(Proxy, session)));
            Check.Equal("401", await RoleSeen(app, Peer(Proxy, session, ("Remote-User", "eve"), ("Remote-Groups", "users"))));
            Check.Equal("guest", await RoleSeen(app, Peer(Proxy, session, ("Remote-User", "mallory"), ("Remote-Groups", "family"))));
            using (var groupAdmin = app.Client(Peer(Proxy, session, ("Remote-User", "alice"), ("Remote-Groups", "admins"))))
            {
                Check.Equal("admin", (await groupAdmin.GetFromJsonAsync<JsonObject>("/api/v1/auth/me"))!["role"]!.GetValue<string>());
                Check.Equal(HttpStatusCode.Forbidden, (await groupAdmin.GetAsync("/api/v1/accounts")).StatusCode);
            }
            // A local guest keeps the guest role on the LAN whatever headers it sends.
            accounts.CreateUser("kid", "kid-password-1", Role.Guest);
            var kid = await Login(app, Lan, "kid", "kid-password-1", ("Remote-User", "boss"));
            Check.Equal(HttpStatusCode.OK, kid.StatusCode);
            var kidSession = ("Cookie", kid.Headers.GetValues("Set-Cookie").First().Split(';')[0]);
            Check.Equal("guest", await RoleSeen(app, Peer(Lan, kidSession, ("Remote-User", "boss"), ("Remote-Groups", "admins"))));
            using (var guest = app.Client(Peer(Lan, kidSession, ("Remote-User", "boss"))))
                Check.Equal(HttpStatusCode.Forbidden, (await guest.GetAsync("/api/v1/keys")).StatusCode);
            // A new password through the proxy ends the LAN sessions made with the old one.
            Check.Equal(HttpStatusCode.OK, (await boss.PostAsync("/api/v1/auth/password", Json(new() { ["password"] = "lan-password-2" }))).StatusCode);
            Check.Equal("401", await RoleSeen(app, Peer(Lan, session)));
            // The two settings are the owner's: an admin cannot open the fallback or widen it.
            using var admin = app.Client(Peer(Lan, ("X-Admin-Token", "configured-admin-token")));
            var revision = (await admin.GetFromJsonAsync<JsonObject>("/api/v1/settings"))!["revision"]!.GetValue<string>();
            foreach (var (key, value) in new[] { ("AUTH_FALLBACK_METHOD", "none"), ("AUTH_LOCAL_NETWORKS", "10.0.0.0/8") })
                Check.Equal(HttpStatusCode.Forbidden, (await admin.PutAsync("/api/v1/settings", Json(new() { ["revision"] = revision, ["values"] = new JsonObject { [key] = value } }))).StatusCode);
            Check.Equal(HttpStatusCode.BadRequest, (await boss.PutAsync("/api/v1/settings", Json(new() { ["revision"] = revision, ["values"] = new JsonObject { ["AUTH_LOCAL_NETWORKS"] = "my-lan" } }))).StatusCode);
            Check.Equal(HttpStatusCode.BadRequest, (await boss.PutAsync("/api/v1/settings", Json(new() { ["revision"] = revision, ["values"] = new JsonObject { ["AUTH_FALLBACK_METHOD"] = "basic" } }))).StatusCode);
        }
        // AUTH_LOCAL_NETWORKS limits who gets the login page; everyone else is refused as without the fallback.
        await using (var app = await Start(temp.Path, external with { AuthLocalNetworks = "192.168.1.0/24" }))
        {
            Check.Equal(HttpStatusCode.OK, (await Login(app, Lan, "boss", "lan-password-2")).StatusCode);
            Check.Equal(HttpStatusCode.Conflict, (await Login(app, "10.1.2.3", "boss", "lan-password-2")).StatusCode);
            using var outside = app.Client(Peer("10.1.2.3"));
            Check.Equal(HttpStatusCode.Unauthorized, (await outside.GetAsync("/")).StatusCode);
            var shown = (await outside.GetFromJsonAsync<JsonObject>("/api/v1/auth/status"))!;
            Check.True(shown["method"]!.GetValue<string>() == "external" && !shown["fallback"]!.GetValue<bool>() && !shown.ToJsonString().Contains("192.168", StringComparison.Ordinal), shown.ToJsonString());
            Check.Equal("owner", await RoleSeen(app, Peer(Proxy, ("Remote-User", "boss"))));
            Check.True(app.Runtime.SignInDetail.Contains("192.168.1.0/24", StringComparison.Ordinal));
        }
        // Without the fallback the password is of no use off the proxy, and a session made earlier is not accepted.
        (string, string) kept;
        await using (var app = await Start(temp.Path, external))
        {
            kept = ("Cookie", (await Login(app, Lan, "boss", "lan-password-2")).Headers.GetValues("Set-Cookie").First().Split(';')[0]);
            Check.Equal("owner", await RoleSeen(app, Peer(Lan, kept)));
        }
        await using (var closed = await Start(temp.Path, external with { AuthFallbackMethod = "none" }))
        {
            var session = kept;
            Check.Equal("401", await RoleSeen(closed, Peer(Lan, session)));
            Check.Equal(HttpStatusCode.Conflict, (await Login(closed, Lan, "boss", "lan-password-2")).StatusCode);
            Check.Equal("owner", await RoleSeen(closed, Peer(Proxy, ("Remote-User", "boss"))));
        }
        // Forms sign-in itself is unchanged by the two settings.
        using var formsRoot = new Sandbox();
        await using (var app = await Start(formsRoot.Path, Settings(formsRoot.Path) with { AuthFallbackMethod = "forms", AuthLocalNetworks = "192.168.1.0/24", AuthTrustedProxies = Proxy }))
        {
            app.Runtime.Access!.Accounts.CreateOwner("owner", "owner-password");
            Check.Equal(HttpStatusCode.OK, (await Login(app, "10.1.2.3", "owner", "owner-password")).StatusCode);
            Check.Equal("401", await RoleSeen(app, Peer(Proxy, ("Remote-User", "owner"))));
            using var visitor = app.Client(Peer(Lan));
            Check.True(!(await visitor.GetFromJsonAsync<JsonObject>("/api/v1/auth/status"))!["fallback"]!.GetValue<bool>());
        }
    }

    private static async Task PublicStatusAndCookie()
    {
        using var temp = new Sandbox();
        await using (var app = await Start(temp.Path, Settings(temp.Path, "external") with { AuthOwnerExternalUser = "boss", AuthTrustedProxies = "10.9.8.7, not-an-address" }))
        {
            using var visitor = app.Client(("Sec-Fetch-Site", "same-origin"));
            var shown = (await visitor.GetFromJsonAsync<JsonObject>("/api/v1/auth/status"))!["notice"]!.GetValue<string>();
            Check.True(shown.Contains("AUTH_TRUSTED_PROXIES", StringComparison.Ordinal) && !shown.Contains("not-an-address", StringComparison.Ordinal) && !shown.Contains("10.9.8.7", StringComparison.Ordinal), shown);
            using var admin = app.Client(("X-Admin-Token", "configured-admin-token"), ("Sec-Fetch-Site", "same-origin"));
            var detail = (await admin.GetFromJsonAsync<JsonObject>("/api/v1/auth/status"))!["notice"]!.GetValue<string>();
            Check.True(detail.Contains("not-an-address", StringComparison.Ordinal), detail);
        }
        using var formsRoot = new Sandbox();
        await using (var app = await Start(formsRoot.Path, Settings(formsRoot.Path)))
        {
            app.Runtime.Access!.Accounts.CreateOwner("owner", "owner-password");
            async Task<string> Cookie(params (string, string)[] headers)
            {
                using var client = app.Client([("Sec-Fetch-Site", "same-origin"), .. headers]);
                var login = await client.PostAsync("/api/v1/auth/login", Json(new() { ["username"] = "owner", ["password"] = "owner-password" }));
                Check.Equal(HttpStatusCode.OK, login.StatusCode);
                return login.Headers.GetValues("Set-Cookie").First();
            }
            // No AUTH_TRUSTED_PROXIES: the proxy that ends TLS is not listed, the cookie is Secure all the same.
            Check.True((await Cookie(("X-Forwarded-Proto", "https"), ("X-Test-Peer", "192.168.1.20"))).Contains("; secure", StringComparison.OrdinalIgnoreCase), "Secure behind an unlisted https proxy");
            Check.True(!(await Cookie(("X-Forwarded-Proto", "http"), ("X-Test-Peer", "192.168.1.20"))).Contains("; secure", StringComparison.OrdinalIgnoreCase), "plain http keeps a usable cookie");
            Check.True(!(await Cookie()).Contains("; secure", StringComparison.OrdinalIgnoreCase));
        }
    }

    private static async Task OwnerSettings()
    {
        using var temp = new Sandbox();
        await using var app = await Start(temp.Path, Settings(temp.Path));
        app.Runtime.Access!.Accounts.CreateOwner("owner", "owner-password");
        using var anonymous = app.Client(("Sec-Fetch-Site", "same-origin"));
        var login = await anonymous.PostAsync("/api/v1/auth/login", Json(new() { ["username"] = "owner", ["password"] = "owner-password" }));
        Check.Equal(HttpStatusCode.OK, login.StatusCode);
        using var owner = app.Client(("Cookie", login.Headers.GetValues("Set-Cookie").First().Split(';')[0]), ("Sec-Fetch-Site", "same-origin"));
        using var admin = app.Client(("X-Admin-Token", "configured-admin-token"), ("Sec-Fetch-Site", "same-origin"));
        var revision = (await admin.GetFromJsonAsync<JsonObject>("/api/v1/settings"))!["revision"]!.GetValue<string>();
        var config = Path.Combine(temp.Path, "config", "config.json");
        var before = File.Exists(config) ? File.ReadAllText(config) : null;
        foreach (var (key, value) in new (string, string)[] { ("AUTH_METHOD", "external"), ("AUTH_TRUSTED_PROXIES", "10.0.0.5"), ("AUTHELIA_USER_HEADER", "X-Evil"), ("AUTH_OWNER_EXTERNAL_USER", "mallory"), ("ADMIN_TOKEN", "my-own-token") })
        {
            var answer = await admin.PutAsync("/api/v1/settings", Json(new() { ["revision"] = revision, ["values"] = new JsonObject { [key] = value } }));
            Check.True(answer.StatusCode == HttpStatusCode.Forbidden, key + ": " + answer.StatusCode);
        }
        Check.Equal(before, File.Exists(config) ? File.ReadAllText(config) : null);
        // A non-security setting stays an admin's to change.
        Check.Equal(HttpStatusCode.OK, (await admin.PutAsync("/api/v1/settings", Json(new() { ["revision"] = revision, ["values"] = new JsonObject { ["TZ"] = "Europe/Amsterdam" } }))).StatusCode);
        // 0.6.1: the scheduled-backup settings decide which backups are removed: a script key with admin rights is refused
        // like on the backup routes, an admin (token) may change them, and an unchanged value passes for the script.
        var (_, scriptAdmin) = app.Runtime.Access!.Accounts.CreateKey("Automation", "script", Role.Admin);
        using (var script = app.Client(("X-Api-Key", scriptAdmin), ("Sec-Fetch-Site", "same-origin")))
        {
            revision = (await admin.GetFromJsonAsync<JsonObject>("/api/v1/settings"))!["revision"]!.GetValue<string>();
            Check.Equal(HttpStatusCode.Forbidden, (await script.PutAsync("/api/v1/settings", Json(new() { ["revision"] = revision, ["values"] = new JsonObject { ["BACKUP_SCHEDULE_KEEP_DAILY"] = "1" } }))).StatusCode);
            Check.Equal(HttpStatusCode.OK, (await script.PutAsync("/api/v1/settings", Json(new() { ["revision"] = revision, ["values"] = new JsonObject { ["BACKUP_SCHEDULE_KEEP_DAILY"] = "7" } }))).StatusCode);
            revision = (await admin.GetFromJsonAsync<JsonObject>("/api/v1/settings"))!["revision"]!.GetValue<string>();
            Check.Equal(HttpStatusCode.OK, (await admin.PutAsync("/api/v1/settings", Json(new() { ["revision"] = revision, ["values"] = new JsonObject { ["BACKUP_SCHEDULE_KEEP_DAILY"] = "5" } }))).StatusCode);
        }
        // A custom user header needs its groups header (another proxy may pass Remote-Groups through).
        revision = (await owner.GetFromJsonAsync<JsonObject>("/api/v1/settings"))!["revision"]!.GetValue<string>();
        Check.Equal(HttpStatusCode.BadRequest, (await owner.PutAsync("/api/v1/settings", Json(new() { ["revision"] = revision, ["values"] = new JsonObject { ["AUTHELIA_USER_HEADER"] = "X-Forwarded-User" } }))).StatusCode);
        Check.Equal(HttpStatusCode.OK, (await owner.PutAsync("/api/v1/settings", Json(new() { ["revision"] = revision, ["values"] = new JsonObject { ["AUTHELIA_USER_HEADER"] = "X-Forwarded-User", ["AUTH_GROUPS_HEADER"] = "X-Forwarded-Groups" } }))).StatusCode);
        // The automatic admin token: shown to the owner, only "set" to admins.
        var adminKeys = await admin.GetFromJsonAsync<JsonObject>("/api/v1/keys");
        Check.True(adminKeys!["admin_token"] is null && adminKeys["admin_token_set"]!.GetValue<bool>(), adminKeys.ToJsonString());
        var ownerKeys = await owner.GetFromJsonAsync<JsonObject>("/api/v1/keys");
        Check.True(ownerKeys!["admin_token"]!.GetValue<string>().StartsWith("asa_", StringComparison.Ordinal), "the owner sees the token");
    }

    private static void Rebind()
    {
        using var temp = new Sandbox();
        var store = new AccountStore(temp.Path);
        var owner = store.CreateOwner("owner", "owner-password");
        var session = store.IssueSession(owner.Id);
        Check.True(store.ValidateSession(session) is not null, "the session is valid before the rebind");
        Check.True(store.RebindExternalOwner("alice") is not null, "the owner takes the external name");
        Check.True(store.ValidateSession(session) is null, "a session made before the rebind has ended");
        Check.True(store.VerifyPassword("alice", "owner-password") is not null, "the forms password is kept");
        store.SetExternalOwnerPassword(owner.Id, "fallback-password-1");
        Check.True(store.RebindExternalOwner("bob") is not null, "the owner moves to another external name");
        Check.True(store.VerifyPassword("bob", "fallback-password-1") is null, "the previous name's password is gone");
        Check.True(store.RebindExternalOwner("bob") is null, "bound already: nothing changes");
    }

    private static void Damage()
    {
        using var temp = new Sandbox();
        var store = new AccountStore(temp.Path);
        store.CreateOwner("owner", "owner-password");
        var path = Directory.EnumerateFiles(temp.Path, "accounts.json", SearchOption.AllDirectories).Single();
        foreach (var damaged in new[] { "", "{\"version\":1,\"users\":{},\"keys\":[]}", "{\"version\":1,\"users\":[],\"keys\":\"x\"}" })
        {
            File.WriteAllText(path, damaged);
            Check.Throws<InvalidDataException>(() => new AccountStore(temp.Path));
            Check.Equal(damaged, File.ReadAllText(path));
        }
        // config.key missing while config.json holds encrypted values: no new key is written over them.
        var config = Path.Combine(temp.Path, "config-root"); Directory.CreateDirectory(config);
        File.WriteAllText(Path.Combine(config, "config.json"), "{\"format\":1,\"connections\":[{\"id\":\"c1\",\"secrets\":{\"password\":\"enc:v1:AAAA\"}}]}");
        Check.Throws<ConfigurationException>(() => AutoSourcarr.Core.Settings.SettingsSecrets.Open(config, create: true));
        Check.True(!File.Exists(Path.Combine(config, "config.key")), "no new config.key");
    }

    private static void Accounts()
    {
        var hash = PasswordHashing.Hash("correct horse");
        Check.True(hash.StartsWith("pbkdf2-sha512$210000$", StringComparison.Ordinal) && !hash.Contains("correct", StringComparison.Ordinal));
        Check.True(PasswordHashing.Verify("correct horse", hash) && !PasswordHashing.Verify("correct horse!", hash) && !PasswordHashing.Verify("x", "garbage"));
        Check.True(PasswordHashing.Hash("same") != PasswordHashing.Hash("same"), "salted");
        using var temp = new Sandbox();
        var now = 1_800_000_000L;
        var store = new AccountStore(temp.Path, () => now);
        Check.True(store.SetupRequired && store.AutomaticAdminToken.StartsWith("asa_", StringComparison.Ordinal));
        Check.Throws<AccountException>(() => store.CreateOwner("owner", "short"));
        var owner = store.CreateOwner("Owner", "owner-password");
        Check.True(!store.SetupRequired && owner.Role == Role.Owner);
        Check.Throws<AccountException>(() => store.CreateOwner("second", "another-password"));
        Check.Equal(owner.Id, store.VerifyPassword("owner", "owner-password")!.Id);
        Check.True(store.VerifyPassword("owner", "wrong-password") is null && store.VerifyPassword("nobody", "owner-password") is null);
        var session = store.IssueSession(owner.Id);
        Check.Equal(owner.Id, store.ValidateSession(session)!.Value.Account.Id);
        Check.True(store.ValidateSession(session[..^1] + (session[^1] == '0' ? '1' : '0')) is null, "tampered session refused");
        store.ChangePassword(owner.Id, "owner-password", "new-owner-password");
        Check.True(store.ValidateSession(session) is null, "password change ends sessions");
        var admin = store.CreateUser("Helper", "helper-password", Role.Admin);
        Check.Throws<AccountException>(() => store.CreateUser("helper", "x-password-2", Role.Guest));
        Check.Throws<AccountException>(() => store.CreateUser("boss", "x-password-2", Role.Owner));
        Check.Throws<AccountException>(() => store.DeleteUser(owner.Id));
        var (reader, secret) = store.CreateKey("Phone", "reader", Role.Reader);
        Check.True(secret.StartsWith("asr_", StringComparison.Ordinal) && reader.Prefix == secret[..8]);
        Check.Equal(reader.Id, store.FindKey(secret)!.Id);
        var file = File.ReadAllText(Path.Combine(temp.Path, "accounts", "accounts.json"));
        Check.True(!file.Contains(secret, StringComparison.Ordinal) && !file.Contains("helper-password", StringComparison.Ordinal), "no secrets stored");
        Check.True(store.RevokeKey(reader.Id) && store.FindKey(secret) is null && !store.RevokeKey(reader.Id));
        store.CreateKey("Admin key", "admin", Role.Admin);
        Check.Throws<AccountException>(() => store.CreateKey("Second", "admin", Role.Admin));
        Check.Throws<AccountException>(() => store.CreateKey("Bad", "script", Role.Owner));
        var reopened = new AccountStore(temp.Path, () => now);
        Check.Equal(store.AutomaticAdminToken, reopened.AutomaticAdminToken);
        Check.Equal(admin.Id, reopened.VerifyPassword("helper", "helper-password")!.Id);
        var old = reopened.AutomaticAdminToken;
        Check.True(reopened.RegenerateAdminToken() != old);
        var code = reopened.ResetOwnerLogin();
        Check.True(code is { Length: 12 } && reopened.SetupRequired && reopened.SetupCodeRequired && reopened.ResetApplied);
        Check.True(reopened.VerifyPassword("owner", "new-owner-password") is null);
        Check.Throws<AccountException>(() => reopened.CreateOwner("Owner", "reset-password-1"));
        Check.Throws<AccountException>(() => reopened.CreateOwner("Helper", "reset-password-1", code));
        Check.Equal(owner.Id, reopened.CreateOwner("Owner", "reset-password-1", code).Id);
        Check.True(!reopened.SetupCodeRequired);
        reopened.ClearResetMarker();
        Check.True(!reopened.ResetApplied);
    }

    private static void Throttle()
    {
        var now = DateTimeOffset.Parse("2026-10-31T20:00:00Z", System.Globalization.CultureInfo.InvariantCulture);
        var throttle = new LoginThrottle(() => now);
        var bursts = 0;
        // Attempts count before the check: four go through at once, the fifth waits.
        for (var i = 0; i < 4; i++) { Check.Equal(TimeSpan.Zero, throttle.Before("10.0.0.1", "owner")); bursts += throttle.Failed() ? 1 : 0; }
        Check.Equal(TimeSpan.FromSeconds(2), throttle.Before("10.0.0.1", " Owner "));
        Check.Equal(TimeSpan.FromSeconds(4), throttle.Before("10.0.0.9", "OWNER"));
        for (var i = 0; i < 20; i++) { _ = throttle.Before("10.0.0.1", "owner"); bursts += throttle.Failed() ? 1 : 0; }
        Check.True(throttle.Before("10.0.0.1", "owner") is null, "this address is refused for this name");
        Check.True(throttle.Before("10.0.0.7", "owner") is not null, "the owner can still sign in from elsewhere (slowed)");
        Check.Equal(1, bursts);
        now = now.AddMinutes(16);
        Check.Equal(TimeSpan.Zero, throttle.Before("10.0.0.1", "owner"));
        throttle.Succeeded("10.0.0.1", "owner");
        var log = new SecurityLog(new Sandbox().Path);
        log.Record("login-failed", "owner", "10.0.0.1");
        Check.Throws<ArgumentException>(() => log.Record("unknown", "x", "y"));
        Check.Equal(1, log.Snapshot("login-failed")["items"]!.AsArray().Count);
    }

    private static AutoSourcarrSettings Settings(string root, string method = "forms") => new()
    {
        DataDir = Path.Combine(root, "data"), SettingsConfigDir = Path.Combine(root, "config"), SourceEngineMode = "external",
        SourceSuwayomiUrl = "http://127.0.0.1:1", AdminToken = "configured-admin-token", AutosourcarrReaderApiToken = "configured-reader-token",
        AuthMethod = method, AuthAdminGroups = "admins", AuthGuestGroups = "family"
    };

    private sealed class App : IAsyncDisposable
    {
        public required ApplicationRuntime Runtime { get; init; }
        public required IHost Host { get; init; }
        public HttpClient Client(params (string Name, string Value)[] headers)
        {
            var client = Host.GetTestClient();
            foreach (var (name, value) in headers) client.DefaultRequestHeaders.TryAddWithoutValidation(name, value);
            return client;
        }
        public async ValueTask DisposeAsync() { Host.Dispose(); await Runtime.DisposeAsync(); }
    }

    private static async Task<App> Start(string root, AutoSourcarrSettings settings)
    {
        var runtime = await ApplicationRuntime.CreateExternalForTestsAsync(settings, settings.SettingsConfigDir);
        var assets = Path.Combine(root, "assets"); Directory.CreateDirectory(assets);
        File.WriteAllText(Path.Combine(assets, "index.html"), "app-page"); File.WriteAllText(Path.Combine(assets, "login.html"), "login-page");
        var host = new HostBuilder().ConfigureWebHost(web => web.UseTestServer().ConfigureServices(services => services.AddRouting())
            .Configure(app =>
            {
                // The test server has no network peer: X-Test-Peer stands in for the connection's remote address.
                app.Use(next => context =>
                {
                    if (System.Net.IPAddress.TryParse(context.Request.Headers["X-Test-Peer"].ToString(), out var peer)) context.Connection.RemoteIpAddress = peer;
                    return next(context);
                });
                runtime.ConfigureHttp(app, assets);
            })).Build();
        await host.StartAsync();
        return new App { Runtime = runtime, Host = host };
    }

    /// <summary>
    /// 0.6.1: the owner's report "it went back to default even though another is selected". In the image every icon file
    /// has the same modification time, and the routes sent only Last-Modified: a browser (or proxy) holding the classic
    /// icon asked "changed since then?" and got 304 for the newly chosen set, so it kept showing the classic one.
    /// </summary>
    private static async Task AppIconFollowsSetting()
    {
        using var temp = new Sandbox();
        await using var app = await Start(temp.Path, Settings(temp.Path));
        var icons = Directory.CreateDirectory(Path.Combine(temp.Path, "assets", "icons")).FullName;
        var built = new DateTime(2026, 12, 20, 10, 0, 0, DateTimeKind.Utc);
        foreach (var set in AppIcons.Sets)
        {
            var folder = set == AppIcons.Default ? icons : Directory.CreateDirectory(Path.Combine(icons, set)).FullName;
            foreach (var file in AppIcons.Files.Keys)
            {
                File.WriteAllText(Path.Combine(folder, file), set + "!"); // same length in no set: only the name tells them apart
                File.SetLastWriteTimeUtc(Path.Combine(folder, file), built);
            }
        }
        File.WriteAllText(Path.Combine(temp.Path, "assets", "login.html"), "<link rel=\"icon\" href=\"/app-icon/favicon.ico\"/><img src=\"/app-icon/app-icon-64.png\" alt=\"\"/>");
        using var client = app.Client(); // anonymous: the sign-in page shows the icon
        var first = await client.GetAsync("/app-icon/app-icon-64.png");
        Check.Equal("classic!", await first.Content.ReadAsStringAsync());
        Check.Equal("no-cache", first.Headers.CacheControl!.ToString());
        Check.True(first.Headers.ETag!.Tag.Contains("classic", StringComparison.Ordinal), "the ETag names the icon set: " + first.Headers.ETag);

        var editor = app.Runtime.ApiV1!.Editor;
        using var change = System.Text.Json.JsonDocument.Parse("\"gear10\"");
        editor.Save(new Dictionary<string, System.Text.Json.JsonElement> { ["APP_ICON"] = change.RootElement }, editor.Revision());

        // What a browser that cached the classic icon under 0.6.0 sends (date only), and what one sends from now on.
        foreach (var path in new[] { "/app-icon/app-icon-64.png", "/favicon.ico" })
        {
            using var old = new HttpRequestMessage(HttpMethod.Get, path);
            old.Headers.IfModifiedSince = built;
            var afterOld = await client.SendAsync(old);
            Check.Equal(HttpStatusCode.OK, afterOld.StatusCode);
            Check.Equal("gear10!", await afterOld.Content.ReadAsStringAsync());
            using var current = new HttpRequestMessage(HttpMethod.Get, path);
            current.Headers.IfModifiedSince = built;
            current.Headers.IfNoneMatch.Add(first.Headers.ETag!);
            var afterCurrent = await client.SendAsync(current);
            Check.Equal(HttpStatusCode.OK, afterCurrent.StatusCode);
            Check.Equal("gear10!", await afterCurrent.Content.ReadAsStringAsync());
            Check.True(afterCurrent.Headers.ETag!.Tag.Contains("gear10", StringComparison.Ordinal) && afterCurrent.Content.Headers.LastModified is null, "ETag only");
            using var unchanged = new HttpRequestMessage(HttpMethod.Get, path);
            unchanged.Headers.IfNoneMatch.Add(afterCurrent.Headers.ETag!);
            Check.Equal(HttpStatusCode.NotModified, (await client.SendAsync(unchanged)).StatusCode);
        }

        // The pages name the chosen set in every icon address, so a cache that ignores revalidation sees a new address too.
        var page = await client.GetStringAsync("/login");
        Check.Equal("<link rel=\"icon\" href=\"/app-icon/favicon.ico?v=gear10\"/><img src=\"/app-icon/app-icon-64.png?v=gear10\" alt=\"\"/>", page);
        Check.Equal("<a href=\"/app-icon/x.png?v=classic\"> /app-icon/y.png \"/static/icons/z.png\"", AppIcons.Links("<a href=\"/app-icon/x.png\"> /app-icon/y.png \"/static/icons/z.png\"", "../nope"));
        Check.Equal("gold", AppIcons.Known("gold"));
        Check.Equal("classic", AppIcons.Known(null));
    }

    private static async Task RouteMatrix()
    {
        using var temp = new Sandbox();
        await using var app = await Start(temp.Path, Settings(temp.Path) with { GuestAccess = "invite" });
        var accounts = app.Runtime.Access!.Accounts;
        accounts.CreateOwner("owner", "owner-password");
        accounts.CreateUser("guest", "guest-password", Role.Guest);
        var guestSession = accounts.IssueSession(accounts.FindByName("guest")!.Id);
        // 0.6.2 (GST-2): a guest device token, made the way a guest gets one (invite, then the exchange of its link code).
        var (invite, inviteCode) = accounts.CreateGuestInvite("Sam", "owner");
        var (device, deviceToken) = accounts.ExchangeGuestInvite(inviteCode, "Phone")!.Value;
        var deviceCaller = new Caller(Role.Guest, "Sam", AccountStore.GuestVia, invite.Id, DeviceId: device.Id);
        // The matrix sends far more guest requests than the guest limits allow in a minute (they have their own test).
        app.Runtime.GuestRequestsForTests!.PerGuest = new(1_000_000, TimeSpan.FromMinutes(1));
        app.Runtime.GuestRequestsForTests.PerAddress = new(1_000_000, TimeSpan.FromMinutes(1));
        var (_, readerKey) = accounts.CreateKey("Phone", "reader", Role.Reader);
        var (_, scriptKey) = accounts.CreateKey("Viewer", "script", Role.Guest);
        var routes = app.Host.Services.GetRequiredService<EndpointDataSource>().Endpoints.OfType<RouteEndpoint>()
            .SelectMany(endpoint => (endpoint.Metadata.GetMetadata<HttpMethodMetadata>()?.HttpMethods ?? ["GET"])
                .Select(method => (Method: method, Path: RoutePath(endpoint.RoutePattern.RawText ?? ""))))
            .Where(route => route.Path.Length > 0).Distinct().ToArray();
        Check.True(routes.Length > 60, "routes found: " + routes.Length);
        var callers = new (string Name, Caller Caller, (string, string)[] Headers)[]
        {
            ("anonymous", Caller.Anonymous, []),
            ("guest", new Caller(Role.Guest, "guest", "session"), [("Cookie", AccessControlMiddleware.SessionCookie + "=" + guestSession)]),
            ("guest-device", deviceCaller, [("Cookie", AccessControlMiddleware.GuestCookie + "=" + deviceToken)]),
            ("reader", new Caller(Role.Reader, "Phone", "key"), [("X-Api-Key", readerKey)]),
            ("script-guest", new Caller(Role.Script, "Viewer", "key"), [("X-Api-Key", scriptKey)]),
        };
        var admin = new Caller(Role.Admin, "admin token", "admin-token");
        var checkedRoutes = 0;
        foreach (var (method, path) in routes)
        {
            var level = AccessPolicy.Required(method, path);
            if (level != AccessLevel.Owner) Check.True(AccessPolicy.Allows(admin, method, path), "admin reaches " + method + " " + path);
            // 0.6.2: every route has its guest expectation written out (GuestMay, in AccessControlTests.Guests.cs), for a
            // guest account and for a guest device token; the policy must give exactly that, route by route.
            var isPublic = level == AccessLevel.Public;
            Check.True(AccessPolicy.Allows(callers[1].Caller, method, path) == (isPublic || GuestMay(method, path, device: false)), "guest account, " + method + " " + path + ": the policy and the written expectation differ");
            Check.True(AccessPolicy.Allows(deviceCaller, method, path) == (isPublic || GuestMay(method, path, device: true)), "guest device, " + method + " " + path + ": the policy and the written expectation differ");
            foreach (var (name, caller, headers) in callers)
            {
                if (AccessPolicy.Allows(caller, method, path))
                {
                    // What a guest device may read is really answered (never 401 or 403 from a second check further in).
                    if (name == "guest-device" && !isPublic && path.StartsWith("/api/", StringComparison.Ordinal))
                    {
                        using var allowedClient = app.Client(headers);
                        using var allowed = await allowedClient.SendAsync(new HttpRequestMessage(new HttpMethod(method), path));
                        Check.True(allowed.StatusCode is not (HttpStatusCode.Unauthorized or HttpStatusCode.Forbidden), $"{name} {method} {path} is allowed by the policy but answered {(int)allowed.StatusCode}");
                    }
                    continue;
                }
                using var client = app.Client(headers);
                client.DefaultRequestHeaders.TryAddWithoutValidation("Sec-Fetch-Site", "same-origin");
                using var request = new HttpRequestMessage(new HttpMethod(method), path);
                if (method is "POST" or "PUT" or "PATCH") request.Content = new StringContent("{}", Encoding.UTF8, "application/json");
                using var response = await client.SendAsync(request);
                HttpStatusCode[] expected = caller.Role != Role.None ? [HttpStatusCode.Forbidden]
                    : path.StartsWith("/api/", StringComparison.Ordinal) ? [HttpStatusCode.Unauthorized] : [HttpStatusCode.Redirect, HttpStatusCode.Unauthorized];
                Check.True(expected.Contains(response.StatusCode), $"{name} {method} {path}: {(int)response.StatusCode}");
                checkedRoutes++;
            }
        }
        Check.True(checkedRoutes > routes.Length, "refusals checked: " + checkedRoutes);
        // 0.6.2 (security read 58): the other spellings of every guest-readable route (trailing slash, case, encoded
        // characters, doubled slashes, query tricks), as a guest account and as a guest device.
        foreach (var (name, _, headers) in callers.Where(caller => caller.Caller.Role == Role.Guest))
        {
            using var spelled = app.Client(headers);
            await GuestSpellings(spelled, name);
        }
        // Owner-only routes refuse admins (token) too.
        using var adminClient = app.Client(("X-Admin-Token", "configured-admin-token"), ("Sec-Fetch-Site", "same-origin"));
        Check.Equal(HttpStatusCode.Forbidden, (await adminClient.GetAsync("/api/v1/accounts")).StatusCode);
        Check.Equal(HttpStatusCode.Forbidden, (await adminClient.PostAsync("/api/v1/keys/admin-token/regenerate", null)).StatusCode);
        Check.Equal(HttpStatusCode.OK, (await adminClient.GetAsync("/api/v1/keys")).StatusCode);
        // Reader devices read the catalogue; guests cannot write.
        using var guest = app.Client(("Cookie", AccessControlMiddleware.SessionCookie + "=" + guestSession), ("Sec-Fetch-Site", "same-origin"));
        Check.Equal("app-page", await guest.GetStringAsync("/"));
        Check.Equal("guest", (await guest.GetFromJsonAsync<JsonObject>("/api/v1/auth/me"))!["role"]!.GetValue<string>());
        // Guest reads the policy allows also pass the /api/v1 filter.
        Check.Equal(HttpStatusCode.OK, (await guest.GetAsync("/api/v1/health")).StatusCode);
        // 0.6.0: a guest reads health without the sign-in setup (gateway, fallback, proxy secret); an admin reads it.
        if ((await guest.GetFromJsonAsync<JsonObject>("/api/v1/health"))!["sign_in"] is JsonObject guestSignIn)
        {
            Check.True(!guestSignIn.ContainsKey("gateway") && !guestSignIn.ContainsKey("fallback") && !guestSignIn.ContainsKey("proxy_secret_configured"), guestSignIn.ToJsonString());
            var guestHealth = (await guest.GetFromJsonAsync<JsonObject>("/api/v1/health"))!;
            Check.True(guestHealth["errors"] is not JsonObject guestErrors || guestErrors["items"] is JsonArray { Count: 0 } && guestErrors["groups"] is JsonArray { Count: 0 }, "a guest reads error counts only");
            Check.True(!guestHealth.ContainsKey("main_suwayomi") && !guestHealth.ContainsKey("repair_isolation"), "no service addresses for a guest");
            // The allow-list itself: a made-up health answer with an address or path in every part leaves none behind.
            var made = JsonNode.Parse("""{"ok":true,"version":"x","source_host":{"ok":true,"url":"http://secret-host:1","warning":"secret-host","detail":{"x":"secret-host"},"engine":{"mode":"m","state":"s","ready":true,"error":"secret-host"}},"sign_in":{"method":"external","problem":"secret-host","gateway":"secret-host"},"errors":{"active":1,"items":[{"m":"secret-host"}],"groups":[{"m":"secret-host"}]},"library":{"error":"secret-host","download_size":{"path":"/secret-host","error":"secret-host","bytes":1}},"stats":{"captured_at":"2026-12-21T10:00:00Z","storage":{"database_dir":"/secret-host","data_dir":"/secret-host","total_bytes":1},"performance":{"continuous_catalog_cursor":{"last_error":"secret-host","state":"http://secret-host/x","pages":3,"notes":["secret-host"]}}},"main_suwayomi":{"url":"secret-host"},"new_field":"secret-host"}""")!.AsObject();
            var projected = AutoSourcarr.Api.Endpoints.ApiV1Endpoints.GuestHealth(made).ToJsonString();
            Check.True(!projected.Contains("secret-host", StringComparison.Ordinal), projected);
            Check.True(projected.Contains("\"total_bytes\":1", StringComparison.Ordinal) && projected.Contains("\"pages\":3", StringComparison.Ordinal) && projected.Contains("2026-12-21T10:00:00Z", StringComparison.Ordinal), "counts and times stay: " + projected);
            Check.True(made.ToJsonString().Contains("/secret-host", StringComparison.Ordinal), "the original answer is not changed");
            Check.True((await adminClient.GetFromJsonAsync<JsonObject>("/api/v1/health"))!["sign_in"] is JsonObject adminSignIn && adminSignIn.ContainsKey("gateway"), "an admin reads the sign-in setup");
        }
        Check.Equal(HttpStatusCode.Forbidden, (await guest.GetAsync("/API/V1/KEYS")).StatusCode);
        Check.Equal(HttpStatusCode.Forbidden, (await guest.GetAsync("/api/v1/keys/")).StatusCode);
        // Case and trailing slash cannot skip the cross-site check or the policy.
        using (var crossSite = app.Client(("Cookie", AccessControlMiddleware.SessionCookie + "=" + guestSession), ("Sec-Fetch-Site", "cross-site")))
            Check.Equal(HttpStatusCode.Forbidden, (await crossSite.PostAsync("/API/V1/ACCOUNTS", new StringContent("{}"))).StatusCode);
        Check.True(AccessPolicy.Required("POST", "/API/V1/ACCOUNTS/") == AccessLevel.Owner);
        // Proxy identity headers count only from trusted proxies.
        Check.True(!AccessControlMiddleware.FromTrustedProxy(System.Net.IPAddress.Parse("172.18.0.5"), ""), "an empty list trusts nobody (phase 13 audit)");
        Check.True(!AccessControlMiddleware.FromTrustedProxy(System.Net.IPAddress.Parse("203.0.113.9"), ""));
        Check.True(!AccessControlMiddleware.FromTrustedProxy(System.Net.IPAddress.Parse("192.168.1.20"), "172.18.0.0/16"));
        Check.True(AccessControlMiddleware.FromTrustedProxy(System.Net.IPAddress.Parse("172.18.3.4"), "10.0.0.1, 172.18.0.0/16"));
        var denied = app.Runtime.Access!.Log.Snapshot("access-denied")["items"]!.AsArray();
        Check.True(denied.Count > 0, "refusals of signed-in callers are logged");
    }

    private static string RoutePath(string pattern)
    {
        if (pattern.Length == 0) return "";
        var path = System.Text.RegularExpressions.Regex.Replace(pattern.StartsWith('/') ? pattern : "/" + pattern, "\\{\\*?([^}:]+)[^}]*\\}", "1");
        return path;
    }

    private static async Task SignIn()
    {
        using var temp = new Sandbox();
        await using (var app = await Start(temp.Path, Settings(temp.Path)))
        {
            using var client = app.Client(("Sec-Fetch-Site", "same-origin"));
            var status = await client.GetFromJsonAsync<JsonObject>("/api/v1/auth/status");
            Check.True(status!["setup_required"]!.GetValue<bool>() && !status["signed_in"]!.GetValue<bool>());
            Check.Equal("login-page", await client.GetStringAsync("/login"));
            Check.Equal(HttpStatusCode.BadRequest, (await client.PostAsync("/api/v1/auth/setup", Json(new() { ["username"] = "me", ["password"] = "short" }))).StatusCode);
            var created = await client.PostAsync("/api/v1/auth/setup", Json(new() { ["username"] = "me", ["password"] = "owner-password" }));
            Check.Equal(HttpStatusCode.Created, created.StatusCode);
            var cookie = created.Headers.GetValues("Set-Cookie").Single(value => value.StartsWith(AccessControlMiddleware.SessionCookie, StringComparison.Ordinal));
            Check.True(cookie.Contains("httponly", StringComparison.OrdinalIgnoreCase) && cookie.Contains("samesite=strict", StringComparison.OrdinalIgnoreCase));
            Check.Equal(HttpStatusCode.Conflict, (await client.PostAsync("/api/v1/auth/setup", Json(new() { ["username"] = "other", ["password"] = "other-password" }))).StatusCode);
            Check.Equal(HttpStatusCode.Unauthorized, (await client.PostAsync("/api/v1/auth/login", Json(new() { ["username"] = "me", ["password"] = "wrong-password" }))).StatusCode);
            var login = await client.PostAsync("/api/v1/auth/login", Json(new() { ["username"] = "me", ["password"] = "owner-password" }));
            Check.Equal(HttpStatusCode.OK, login.StatusCode);
            var session = login.Headers.GetValues("Set-Cookie").First().Split(';')[0];
            using var owner = app.Client(("Cookie", session), ("Sec-Fetch-Site", "same-origin"));
            Check.Equal("owner", (await owner.GetFromJsonAsync<JsonObject>("/api/v1/auth/me"))!["role"]!.GetValue<string>());
            var account = await owner.PostAsync("/api/v1/accounts", Json(new() { ["username"] = "friend", ["password"] = "friend-password", ["role"] = "guest" }));
            Check.Equal(HttpStatusCode.Created, account.StatusCode);
            var key = await (await owner.PostAsync("/api/v1/keys", Json(new() { ["name"] = "Tablet", ["kind"] = "reader" }))).Content.ReadFromJsonAsync<JsonObject>();
            using (var reader = new HttpRequestMessage(HttpMethod.Get, "/api/reader/v1/live"))
            {
                // The reader API keeps its own key check; device keys are accepted where the reader token is.
                reader.Headers.Add("X-AutoSourcarr-Api-Key", "configured-reader-token");
                Check.Equal(HttpStatusCode.OK, (await client.SendAsync(reader)).StatusCode);
            }
            Check.True(key!["secret"]!.GetValue<string>().StartsWith("asr_", StringComparison.Ordinal));
            Check.Equal(HttpStatusCode.OK, (await owner.PostAsync("/api/v1/keys/admin-token/regenerate", null)).StatusCode);
            var events = await owner.GetFromJsonAsync<JsonObject>("/api/v1/security/events");
            var kinds = events!["items"]!.AsArray().Select(row => row!["kind"]!.GetValue<string>()).ToHashSet();
            foreach (var kind in new[] { "owner-created", "login", "login-failed", "user-created", "key-created", "admin-token-regenerated" })
                Check.True(kinds.Contains(kind), "logged: " + kind);
            Check.Equal(HttpStatusCode.OK, (await owner.PostAsync("/api/v1/auth/logout", null)).StatusCode);
        }
        using var externalRoot = new Sandbox();
        await using (var app = await Start(externalRoot.Path, Settings(externalRoot.Path, "external") with { AuthOwnerExternalUser = "boss", AuthTrustedProxies = "172.18.0.0/16" }))
        {
            using var boss = app.Client(("Remote-User", "boss"), ("Sec-Fetch-Site", "same-origin"), ("X-Test-Peer", "172.18.0.9"));
            Check.Equal("owner", (await boss.GetFromJsonAsync<JsonObject>("/api/v1/auth/me"))!["role"]!.GetValue<string>());
            using var groupAdmin = app.Client(("Remote-User", "alice"), ("Remote-Groups", "users,admins"), ("Sec-Fetch-Site", "same-origin"), ("X-Test-Peer", "172.18.0.9"));
            Check.Equal("admin", (await groupAdmin.GetFromJsonAsync<JsonObject>("/api/v1/auth/me"))!["role"]!.GetValue<string>());
            Check.Equal(HttpStatusCode.Forbidden, (await groupAdmin.GetAsync("/api/v1/accounts")).StatusCode);
            // A group named like the owner role never makes an owner.
            using var pretender = app.Client(("Remote-User", "mallory"), ("Remote-Groups", "owner,family"), ("Sec-Fetch-Site", "same-origin"), ("X-Test-Peer", "172.18.0.9"));
            Check.Equal("guest", (await pretender.GetFromJsonAsync<JsonObject>("/api/v1/auth/me"))!["role"]!.GetValue<string>());
            using var stranger = app.Client(("Remote-User", "eve"), ("Remote-Groups", "users"), ("Sec-Fetch-Site", "same-origin"), ("X-Test-Peer", "172.18.0.9"));
            Check.Equal(HttpStatusCode.Unauthorized, (await stranger.GetAsync("/api/v1/keys")).StatusCode);
            Check.Equal(HttpStatusCode.OK, (await boss.GetAsync("/api/v1/keys")).StatusCode);
            // Phase 13 audit: a spoofed owner Remote-User from loopback, this container's own address, an unlisted
            // private address or no network peer at all is ignored (anonymous).
            var own = AutoSourcarr.Core.Settings.TrustedProxies.OwnAddresses;
            AutoSourcarr.Core.Settings.TrustedProxies.OwnAddresses = () => new HashSet<System.Net.IPAddress> { System.Net.IPAddress.Parse("172.18.0.5") };
            try
            {
                foreach (var peer in new[] { "127.0.0.1", "::1", "172.18.0.5", "10.1.2.3", "192.168.1.20", "" })
                {
                    using var spoof = peer.Length == 0 ? app.Client(("Remote-User", "boss"), ("Sec-Fetch-Site", "same-origin"))
                        : app.Client(("Remote-User", "boss"), ("Sec-Fetch-Site", "same-origin"), ("X-Test-Peer", peer));
                    Check.True((await spoof.GetAsync("/api/v1/keys")).StatusCode == HttpStatusCode.Unauthorized, "spoofed Remote-User from " + (peer.Length == 0 ? "no peer" : peer));
                }
                Check.True(!AccessControlMiddleware.FromTrustedProxy(System.Net.IPAddress.Parse("172.18.0.5"), "172.18.0.0/16"), "the container's own address inside a listed subnet");
                Check.True(!AccessControlMiddleware.FromTrustedProxy(System.Net.IPAddress.Parse("127.0.0.1"), "127.0.0.1"), "loopback even when listed");
                Check.True(AccessControlMiddleware.FromTrustedProxy(System.Net.IPAddress.Parse("::ffff:172.18.0.9"), "172.18.0.0/16"), "a mapped IPv4 proxy");
            }
            finally { AutoSourcarr.Core.Settings.TrustedProxies.OwnAddresses = own; }
        }
        // Without AUTH_TRUSTED_PROXIES external sign-in trusts nobody and says why (login notice, status, admin notice).
        using var unlistedRoot = new Sandbox();
        await using (var app = await Start(unlistedRoot.Path, Settings(unlistedRoot.Path, "external") with { AuthOwnerExternalUser = "boss" }))
        {
            using var boss = app.Client(("Remote-User", "boss"), ("Sec-Fetch-Site", "same-origin"), ("X-Test-Peer", "172.18.0.9"));
            Check.Equal(HttpStatusCode.Unauthorized, (await boss.GetAsync("/api/v1/keys")).StatusCode);
            var status = await boss.GetFromJsonAsync<JsonObject>("/api/v1/auth/status");
            Check.True(status!["notice"]!.GetValue<string>().Contains("AUTH_TRUSTED_PROXIES", StringComparison.Ordinal), status.ToJsonString());
            Check.True(app.Runtime.SignInProblem is not null, "the runtime reports the sign-in problem");
            Check.True(app.Runtime.Errors.Snapshot(20, includeResolved: false).ToJsonString().Contains("AUTH_TRUSTED_PROXIES", StringComparison.Ordinal), "a persistent admin notice");
        }
        // The list itself: loopback and the container's own address are refused, a proxy address or subnet is fine.
        Check.True(AutoSourcarr.Core.Settings.TrustedProxies.Problems("127.0.0.1", external: true).Count == 1);
        Check.True(AutoSourcarr.Core.Settings.TrustedProxies.Problems("10.0.0.0/8, ::1", external: true).Count == 1);
        Check.True(AutoSourcarr.Core.Settings.TrustedProxies.Problems("0.0.0.0/0", external: true).Count == 1);
        Check.True(AutoSourcarr.Core.Settings.TrustedProxies.Problems("not-an-address", external: true).Count == 1);
        Check.True(AutoSourcarr.Core.Settings.TrustedProxies.Problems("", external: true).Count == 1);
        Check.True(AutoSourcarr.Core.Settings.TrustedProxies.Problems("", external: false).Count == 0);
        Check.True(AutoSourcarr.Core.Settings.TrustedProxies.Problems("172.18.0.3, 172.19.0.0/16", external: true).Count == 0);
        using var basicRoot = new Sandbox();
        await using (var app = await Start(basicRoot.Path, Settings(basicRoot.Path, "basic")))
        {
            app.Runtime.Access!.Accounts.CreateOwner("owner", "owner-password");
            using var anonymous = app.Client();
            var refused = await anonymous.GetAsync("/");
            Check.Equal(HttpStatusCode.Unauthorized, refused.StatusCode);
            Check.True(refused.Headers.WwwAuthenticate.ToString().StartsWith("Basic", StringComparison.Ordinal));
            using var basic = app.Client(("Authorization", "Basic " + Convert.ToBase64String(Encoding.UTF8.GetBytes("owner:owner-password"))));
            Check.Equal("app-page", await basic.GetStringAsync("/"));
        }
    }

    private static async Task CrossSiteResets()
    {
        using var temp = new Sandbox();
        await using var app = await Start(temp.Path, Settings(temp.Path));
        foreach (var path in new[] { "/api/admin/maintenance/reset-covers", "/api/admin/maintenance/reset-database", "/api/admin/maintenance/full-reset", "/api/admin/maintenance/reset-all-manual-actions" })
        {
            using var client = app.Client(("X-Admin-Token", "configured-admin-token"), ("Sec-Fetch-Site", "cross-site"));
            using var response = await client.PostAsync(path, Json(new()));
            Check.Equal(HttpStatusCode.Forbidden, response.StatusCode);
            Check.True((await response.Content.ReadAsStringAsync()).Contains(CrossSiteWritePolicy.Detail, StringComparison.Ordinal), path);
            using var foreign = app.Client(("X-Admin-Token", "configured-admin-token"), ("Origin", "https://evil.example"));
            Check.Equal(HttpStatusCode.Forbidden, (await foreign.PostAsync(path, Json(new()))).StatusCode);
        }
    }

    private static StringContent Json(JsonObject value) => new(value.ToJsonString(), Encoding.UTF8, "application/json");
}

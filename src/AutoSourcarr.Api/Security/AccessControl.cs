using System.Security.Cryptography;
using System.Text;
using AutoSourcarr.Api.Http;
using AutoSourcarr.Core.Accounts;
using AutoSourcarr.Core.Settings;
using Microsoft.AspNetCore.Http;

namespace AutoSourcarr.Api.Security;

/// <summary>What the access check needs from the running app.</summary>
public sealed class AccessControlServices
{
    public required AccountStore Accounts { get; init; }
    public required SecurityLog Log { get; init; }
    public required Func<AutoSourcarrSettings> Settings { get; init; }
    public LoginThrottle Throttle { get; init; } = new();
    /// <summary>0.6.1 (AUTH-7): the step between a right password and the session of an account with two-factor sign-in.</summary>
    public LoginChallenges Challenges { get; init; } = new();
    /// <summary>0.6.1 (AUTH-9): the instance's backup recovery codes. Null until SET-12 brings them: owner recovery by
    /// code then answers "not available" and nothing is regenerated after an owner transfer.</summary>
    public IInstanceRecoveryCodes? RecoveryCodes { get; set; }
    /// <summary>Adds a new secret (a regenerated admin token) to the redaction list.</summary>
    public Action<string>? RegisterSecret { get; init; }
    /// <summary>Called once per burst of failed sign-ins (admins are told: error registry now, notifications in SET-11).</summary>
    public Action<string>? Burst { get; init; }
    /// <summary>0.6.1 (audit s42): <c>NotificationAccess.Current</c>: false when the profile (a user of the sign-in portal) was
    /// seen without admin reach after the stamp was taken. Null in a host without notifications.</summary>
    public Func<string, long, bool>? ProfileCurrent { get; set; }
    /// <summary>0.6.2 (GST-2): the guest request limits; null in a host without guest access (nothing is limited).</summary>
    public GuestRequestServices? Guests { get; set; }
}

/// <summary>
/// 0.6.1 (audit s42): what <c>AccountStore.WhileValid</c> cannot know itself when a gated write asks whether the
/// caller's credential still stands; made by the access check for the request it authenticated (HttpContext.Items).
/// </summary>
/// <param name="ConfiguredAdminToken">ADMIN_TOKEN as the settings have it at the moment of the call.</param>
/// <param name="PortalStands">For external sign-in: this request would be authenticated as the same caller under the settings
/// in force at the moment of the call, and its profile was not seen without admin reach since the request arrived.</param>
public sealed record CredentialRecheck(Func<string> ConfiguredAdminToken, Func<bool> PortalStands);

/// <summary>The level a route needs (AUTH-6), decided in one place for every page, API call, live update and asset.</summary>
public enum AccessLevel { Public, Guest, Admin, Owner }

public static class AccessPolicy
{
    private static readonly string[] PublicPaths =
        ["/login", "/setup", "/api/v1/live", "/api/v1/auth/status", "/api/v1/auth/login", "/api/v1/auth/setup", "/api/v1/auth/logout", "/favicon.ico",
            // 0.6.1 (AUTH-7, AUTH-9): the second sign-in step (its challenge is checked by the route) and owner recovery by backup code.
            "/api/v1/auth/login/two-factor", "/api/v1/auth/owner-recovery",
            // The WebView WebSocket: a browser cannot send the admin token there; its one-time ticket from the
            // admin-only POST /api/v1/source-webview/session is checked by the route (SourceWebViewEndpoints).
            "/api/v1/source-webview/socket",
            // 0.6.2 (GST-2): the page a guest invite link opens, and the exchange of its one-time code for a device token.
            // Both are reachable without sign-in the way /login is; the code is checked by the route (GuestsV1Endpoints).
            GuestJoinPage, GuestExchangePath];
    public const string GuestJoinPage = "/guest/join", GuestExchangePath = "/api/v1/guests/exchange";
    /// <summary>0.6.2: the routes made for guests (the cached catalogue list; requests, reports and votes in later packages).
    /// Only a guest (a person: device token, guest account, guest of the sign-in portal) or a caller with admin reach
    /// gets them; a reader or script key does not (<see cref="Allows(Caller, string, string)"/>).</summary>
    public const string GuestPrefix = "/api/v1/guest/";
    /// <summary>0.6.2 (GST-5): sending a report that something is incorrect. It changes nothing in the catalogue (an admin
    /// confirms or dismisses it) and is counted against the guest's report limits.</summary>
    public const string GuestReportPath = GuestPrefix + "reports";
    /// <summary>0.6.2 (GST-3, GST-5): the writes a guest has, each a POST of exactly this path: sending requests (typed titles,
    /// or a Mihon backup) and sending a report. They store a request or a report and start nothing; each route asks the
    /// guest's credential again with the write (<c>AccountStore.WhileGuest</c>). Also for a guest device token.</summary>
    public static readonly IReadOnlyList<string> GuestWrites = [GuestPrefix + "requests", GuestPrefix + "requests/mihon-backup", GuestReportPath,
        GuestVotePath, GuestSuggestPath, GuestLiveSearchPath];
    /// <summary>0.6.2 (GST-6, GST-7): a guest's vote on a duplicate pair, a suggested pair, and the start of a live source
    /// search (a low-priority job, counted against the request limit). A vote and a suggestion store a row and merge
    /// nothing; an admin decides. Each asks the guest's credential again with its write (<c>AccountStore.WhileGuest</c>).</summary>
    public const string GuestVotePath = GuestPrefix + "duplicates/vote", GuestSuggestPath = GuestPrefix + "duplicates/suggest", GuestLiveSearchPath = GuestPrefix + "find-merge/search";
    private static bool GuestWrite(string method, string path) => method == "POST" && GuestWrites.Contains(path);
    private static readonly string[] GuestReadPrefixes =
    [
        "/api/v1/sources", "/api/v1/browse/", "/api/v1/search", "/api/v1/entries/", "/api/v1/chapters/", "/api/v1/pages/",
        "/api/v1/covers/", "/api/v1/source-covers/", "/api/v1/source-icon/", "/api/v1/source-extension-icon/",
        "/api/v1/status/stats", "/api/v1/health"
    ];

    /// <summary>Entry reads that are matching work, not catalogue reads: the manual source search queries every source (phase 8).</summary>
    // The entry history (phase 10) is the matching decision log of one entry.
    private static readonly string[] AdminEntryReads = ["/manual-search", "/history"];

    /// <summary>0.6.2 (GST-1: a guest cannot change the queue): entry "reads" that start work at the sources. GET
    /// /api/v1/entries/{id}/refresh fetches details and chapters from every source of the entry; its POST was admin-only
    /// already, the GET was open to guests under the entries prefix. Refused for every guest (token, account, portal);
    /// reader devices keep it (it is the reader's Refresh).</summary>
    private static readonly string[] GuestQueueReads = ["/refresh"];

    private static bool GuestRead(string path) =>
        GuestReadPrefixes.Any(prefix => prefix.EndsWith('/') ? path.StartsWith(prefix, StringComparison.Ordinal) : path == prefix)
        && !AdminEntryReads.Any(suffix => path.StartsWith("/api/v1/entries/", StringComparison.Ordinal) && path.EndsWith(suffix, StringComparison.Ordinal));

    /// <summary>
    /// 0.6.2 (security read 58, findings 1 and 3): the read prefixes above are what a reader device and a script key
    /// read. A GUEST (device token, guest account, guest of the sign-in portal) reads only the exact routes written
    /// here, which are what the guest pages call: the source list, Popular / Latest / search, one entry and its chapter
    /// list, an entry's cover, and the two status reads. Everything else under the prefixes is refused for a guest:
    /// the reader's serving routes (/chapters/, /pages/: full chapter rows with rejected copies, and page and image
    /// fetches at the sources on the caller's command), raw tags, metadata, source covers and icons, and any route
    /// added under a prefix later (it is closed for guests until it is written here). An entry id is any one path
    /// segment: the guest read rules answer 404 for an id that is not a plain number, so no spelling of an id reaches
    /// the unprojected handler. \z, not $: a path that ends in a line break is not one of these.
    /// </summary>
    private static readonly System.Text.RegularExpressions.Regex GuestReadShape = new(
        @"^/api/v1/(?:sources|browse/popular|browse/latest|search|status/stats|health|entries/[^/]+(?:/chapters)?|covers/[0-9]{1,18})\z",
        System.Text.RegularExpressions.RegexOptions.CultureInvariant | System.Text.RegularExpressions.RegexOptions.Compiled);

    /// <summary>0.6.2 (security read 58): guest reads that reach their handler. The two status handlers reduce their answer
    /// themselves for a caller without admin reach; a cover is looked up by a stored entry id only. Every other guest read
    /// under the read prefixes is answered from a projected snapshot or not at all (<see cref="GuestRequestMiddleware"/>).</summary>
    internal static bool GuestHandlerRead(string path) => path is "/api/v1/status/stats" or "/api/v1/health" || path.StartsWith("/api/v1/covers/", StringComparison.Ordinal);

    /// <summary>A path under the guest read prefixes that only a projected snapshot may answer for a guest.</summary>
    internal static bool GuestSnapshotOnly(string path) => GuestRead(path) && !GuestHandlerRead(path);

    /// <summary>Routing ignores case and a trailing slash, so the policy compares the same canonical form.</summary>
    public static string Canonical(string path)
    {
        var lower = path.ToLowerInvariant();
        return lower.Length > 1 ? lower.TrimEnd('/') : lower;
    }

    public static AccessLevel Required(string method, string path)
    {
        path = Canonical(path);
        if (PublicPaths.Contains(path) || path.StartsWith("/static/", StringComparison.Ordinal)) return AccessLevel.Public;
        // 0.6.0: the chosen app icon (APP_ICON); the login page shows it before anyone is signed in.
        if (method is "GET" or "HEAD" && path.StartsWith("/app-icon/", StringComparison.Ordinal)) return AccessLevel.Public;
        // READ-1: Mihon adds the reader extension repository by URL without headers, so its files are public reads.
        // It is not the reader API: /api/reader/v1 keeps its key check (ReaderAuthorizationMiddleware).
        if (method is "GET" or "HEAD" && path.StartsWith("/api/reader/repo/", StringComparison.Ordinal)) return AccessLevel.Public;
        if (path == "/api/v1/auth/me" || path == "/api/v1/auth/password") return AccessLevel.Guest;
        // 0.6.1 (AUTH-7, AUTH-9): an account's own two-factor sign-in, and the owner handover its admin confirms. The routes
        // take only a caller signed in with an account's password (never a key, a token or a reader device).
        if (path.StartsWith("/api/v1/auth/two-factor", StringComparison.Ordinal) || path.StartsWith("/api/v1/auth/owner-transfer", StringComparison.Ordinal)) return AccessLevel.Guest;
        // Phase 11: every account keeps its own UI preferences, guests too (the route refuses reader and script keys).
        if (path == "/api/v1/ui-preferences" && method is "GET" or "HEAD" or "PUT") return AccessLevel.Guest;
        if (path.StartsWith("/api/v1/accounts", StringComparison.Ordinal) || path == "/api/v1/keys/admin-token/regenerate") return AccessLevel.Owner;
        // 0.6.1 (SET-12, AUTH-2): the backup recovery codes are the owner's alone.
        if (path == "/api/v1/recovery-codes" || path.StartsWith("/api/v1/recovery-codes/", StringComparison.Ordinal)) return AccessLevel.Owner;
        if (!path.StartsWith("/api/", StringComparison.Ordinal)) return AccessLevel.Guest;
        if (method is "GET" or "HEAD" && (GuestRead(path) || path.StartsWith(GuestPrefix, StringComparison.Ordinal))) return AccessLevel.Guest;
        if (GuestWrite(method, path)) return AccessLevel.Guest;
        return AccessLevel.Admin;
    }

    /// <summary>
    /// 0.6.2: the whole decision for one request: the level of the route (<see cref="Required"/>,
    /// <see cref="Allows(Caller, AccessLevel)"/>) and the three narrower rules that depend on who is asking. The access
    /// check, the /api/v1 filter and the route matrix test all ask here, so there is one answer per caller and route.
    /// <list type="bullet">
    /// <item>The guest routes (<see cref="GuestPrefix"/>) are for guests and callers with admin reach, not for reader or script keys.</item>
    /// <item>No guest starts work at the sources with a read (<see cref="GuestQueueReads"/>).</item>
    /// <item>Under the read prefixes a guest reads the routes of <see cref="GuestReadShape"/> only: not the reader's
    /// serving routes (/chapters/, /pages/), tags, metadata, source covers or icons. Reader and script keys keep them.</item>
    /// <item>A guest device token only reads: GET and HEAD of pages, of /api/v1/auth/me, of the guest read prefixes and of
    /// the guest routes; its only writes are <see cref="GuestWrites"/> (sending requests and reports, voting on a duplicate
    /// pair, suggesting one, starting a live source search). Everything else under /api/
    /// is refused, also routes that are open to guest accounts (the own
    /// password, two-factor sign-in, UI preferences): a device token is not a person's sign-in. Public routes (sign-out,
    /// the invite exchange) stay public.</item>
    /// </list>
    /// </summary>
    public static bool Allows(Caller caller, string method, string path)
    {
        path = Canonical(path);
        var level = Required(method, path);
        if (!Allows(caller, level)) return false;
        if (level == AccessLevel.Public || caller.AdminReach) return true;
        var read = method is "GET" or "HEAD";
        if (path.StartsWith(GuestPrefix, StringComparison.Ordinal)) return caller.Role == Role.Guest && (read || GuestWrite(method, path));
        if (caller.Role != Role.Guest) return true;
        if (path.StartsWith("/api/v1/entries/", StringComparison.Ordinal) && GuestQueueReads.Any(suffix => path.EndsWith(suffix, StringComparison.Ordinal))) return false;
        // 0.6.2 (security read 58): under the read prefixes a guest has the written routes only (GuestReadShape).
        if (read && GuestRead(path) && !GuestReadShape.IsMatch(path)) return false;
        if (caller.Via != AccountStore.GuestVia) return true;
        return read && (!path.StartsWith("/api/", StringComparison.Ordinal) || path == "/api/v1/auth/me" || GuestRead(path));
    }

    public static bool Allows(Caller caller, AccessLevel level) => level switch
    {
        AccessLevel.Public => true,
        // Reader devices read the catalogue too (the same reads the reader API serves).
        AccessLevel.Guest => caller.Role is Role.Owner or Role.Admin or Role.Guest or Role.Script or Role.Reader,
        AccessLevel.Admin => caller.AdminReach,
        AccessLevel.Owner => caller.Role == Role.Owner,
        _ => false
    };
}

/// <summary>
/// Works out who is calling (AUTH-1): admin token, API key, external sign-in headers, Basic, or the forms session
/// cookie; then applies <see cref="AccessPolicy"/>. The reader API (/api/reader/v1) keeps its own key check in
/// ReaderAuthorizationMiddleware and is not handled here.
/// </summary>
public sealed class AccessControlMiddleware(RequestDelegate next, AccessControlServices services)
{
    public const string CallerItem = "AutoSourcarr.Caller";
    public const string SessionCookie = "AutoSourcarr.Session";
    /// <summary>0.6.2 (GST-2): the cookie that holds a guest device token (HttpOnly; never in a URL or in page storage).</summary>
    public const string GuestCookie = "AutoSourcarr.Guest";

    public async Task InvokeAsync(HttpContext context)
    {
        var path = AccessPolicy.Canonical(context.Request.Path.Value ?? "");
        if (context.Items.ContainsKey(ApiAuthorization.ReaderRequestItem)) { await next(context).ConfigureAwait(false); return; }
        var caller = await ResolveAsync(context).ConfigureAwait(false);
        context.Items[CallerItem] = caller;
        context.Items[RecheckItem] = new CredentialRecheck(() => services.Settings().AdminToken, () => PortalStands(context, caller));
        // 0.6.2 (GST-2): a guest's requests are counted here, before the decision, so refused ones count as well.
        if (caller.Role == Role.Guest && services.Guests?.Limit(context, caller, context.Request.Method, path) is { } retry)
        {
            await GuestRequestMiddleware.RetryAsync(context, 429, retry, "Too many requests from this guest; wait a moment.").ConfigureAwait(false);
            return;
        }
        if (AccessPolicy.Allows(caller, context.Request.Method, path)) { await next(context).ConfigureAwait(false); return; }
        // 0.6.0: a request the fallback applies to (AUTH_FALLBACK_METHOD) is answered exactly as under forms sign-in.
        var method = UsesLoginPage(context) ? "forms" : services.Settings().AuthMethod;
        if (caller.Role != Role.None)
        {
            // 0.6.2: a guest's refusals are logged a few times a minute, not each one (the log keeps the newest 5,000 lines).
            if (caller.Role != Role.Guest || services.Guests is not { } guests || guests.DeniedLog.Hit(GuestRequestServices.Identity(context, caller)) is null)
                services.Log.Record("access-denied", caller.Name, Address(context), context.Request.Method + " " + path);
            await ApiJson.ProblemAsync(context, 403, "Your account (" + Roles.Name(caller.Role) + ") cannot use this.").ConfigureAwait(false);
            return;
        }
        if (method == "basic") context.Response.Headers.WWWAuthenticate = "Basic realm=\"AutoSourcarr\", charset=\"UTF-8\"";
        // The login page also creates the first owner, with Basic sign-in too (no pop-up account exists yet).
        if (!path.StartsWith("/api/", StringComparison.Ordinal) && HttpMethods.IsGet(context.Request.Method)
            && (method == "forms" || method == "basic" && services.Accounts.SetupRequired))
        {
            context.Response.Redirect("/login?next=" + Uri.EscapeDataString(path + context.Request.QueryString));
            return;
        }
        context.Response.StatusCode = 401;
        context.Response.ContentType = "application/json";
        var detail = context.Items.TryGetValue(RefusalItem, out var refusal) && refusal is string reason ? reason
            : method == "external" ? "Sign in through your sign-in portal." : "Sign in to AutoSourcarr.";
        await context.Response.WriteAsync("{\"detail\":\"" + detail + "\",\"login\":\"" + (method == "forms" ? "/login" : "") + "\"}").ConfigureAwait(false);
    }

    public const string RecheckItem = "AutoSourcarr.CredentialRecheck";

    // 0.6.1 (audit s42): a user of the sign-in portal has no session, key or token of ours to ask again: the proxy named
    // them in headers of this one request. Asked again with a gated write is everything this side decides: external
    // sign-in is still the method, the request's address (and AUTH_PROXY_SECRET) is still a trusted proxy, the user
    // header and the groups it carried still give the same caller (owner binding, AUTH_ADMIN_GROUPS), and no request
    // under the same name arrived without admin reach meanwhile (the profile's revocation generation). Whether the
    // portal itself would still name this user or these groups cannot be asked.
    private bool PortalStands(HttpContext context, Caller caller)
    {
        var settings = services.Settings();
        var trusted = FromTrustedProxy(context.Connection.RemoteIpAddress, settings.AuthTrustedProxies);
        if (settings.AuthProxySecret.Trim().Length > 0) trusted = trusted && ProxySecretMatches(context.Request, settings);
        if (caller.Via != "external" || settings.AuthMethod != "external" || !trusted) return false;
        var now = External(context.Request, settings);
        if (now.Role != caller.Role || now.KeyId != caller.KeyId || !string.Equals(now.Name, caller.Name, StringComparison.Ordinal)) return false;
        // 0.6.2: the seen table is about admin reach (notifications); a guest of the portal is never in it as an admin, so
        // it is asked for admins only. A guest stands on the headers alone (AccountStore.WhileGuest).
        return !caller.AdminReach || services.ProfileCurrent is not { } current || !context.Items.TryGetValue(RequestProfile.StampItem, out var taken) || taken is not long stamp
            || current(AutoSourcarr.Core.Notifications.NotificationAccess.Portal(caller.Name), stamp);
    }

    public const string LoginPageItem = "AutoSourcarr.LoginPage";
    private const string RefusalItem = "AutoSourcarr.SignInRefusal";
    /// <summary>0.6.1 (AUTH-7): Basic sends name and password with every request and has no place for a code.</summary>
    public const string BasicTwoFactorRefusal = "This account has two-factor sign-in, and the browser sign-in window (AUTH_METHOD=basic) cannot ask for its code. "
        + "Set AUTH_METHOD=forms to sign in on the login page, or switch two-factor off for the account first.";

    /// <summary>This request signs in on the login page: forms sign-in, or 0.6.0 external sign-in with the forms fallback
    /// for a request that did not come from a trusted proxy.</summary>
    public static bool UsesLoginPage(HttpContext context) => context.Items.TryGetValue(LoginPageItem, out var value) && value is true;

    /// <summary>
    /// 0.6.0 (AUTH_FALLBACK_METHOD=forms): with external sign-in, a request that did not come from a trusted proxy has no
    /// identity. With the fallback it gets forms sign-in instead of a refusal, when its address is in AUTH_LOCAL_NETWORKS
    /// (empty: every address). The two never mix: a request from the trusted proxy is external only (its session
    /// cookie is not read), and a request from anywhere else is forms only (its identity headers are not read).
    /// </summary>
    public static bool FormsFallback(AutoSourcarrSettings settings, bool trusted, System.Net.IPAddress? remote) =>
        settings.AuthMethod == "external" && settings.AuthFallbackMethod == "forms" && !trusted
        && AutoSourcarr.Core.Settings.TrustedProxies.InNetworks(remote, settings.AuthLocalNetworks);

    public static Caller CallerOf(HttpContext context) =>
        context.Items.TryGetValue(CallerItem, out var value) && value is Caller caller ? caller : Caller.Anonymous;

    /// <summary>The client address: the last X-Forwarded-For entry (the one the trusted proxy added) when the request comes from it.</summary>
    public static string Address(HttpContext context)
    {
        var remote = context.Connection.RemoteIpAddress?.ToString() ?? "";
        if (context.Items.TryGetValue(TrustedProxyItem, out var trusted) && trusted is true)
        {
            var forwarded = context.Request.Headers["X-Forwarded-For"].ToString().Split(',')[^1].Trim();
            if (forwarded.Length is > 0 and < 64) return forwarded;
        }
        return remote;
    }

    public const string TrustedProxyItem = "AutoSourcarr.TrustedProxy";

    /// <summary>The request looks like it came through a reverse proxy that is not trusted (a private, non-loopback peer
    /// sent X-Forwarded-For): every client behind it shares its address. Only used to tell the admins to set
    /// AUTH_TRUSTED_PROXIES; it never relaxes a check (the header is the client's to send).</summary>
    public static bool SharedAddress(HttpContext context) =>
        !(context.Items.TryGetValue(TrustedProxyItem, out var trusted) && trusted is true) && context.Request.Headers.ContainsKey("X-Forwarded-For")
        && context.Connection.RemoteIpAddress is { } peer && !System.Net.IPAddress.IsLoopback(peer) && (peer.IsIPv6UniqueLocal
            || (peer.IsIPv4MappedToIPv6 ? peer.MapToIPv4() : peer).GetAddressBytes() is [10, ..] or [172, >= 16 and <= 31, ..] or [192, 168, ..]);

    /// <summary>
    /// AUTH_TRUSTED_PROXIES (IPs or CIDR). Phase 13 (audit): only addresses explicitly listed there may send identity
    /// headers (Remote-User, Remote-Groups) or X-Forwarded-For/-Proto. An empty list trusts nobody (fail closed). Loopback
    /// and this container's own interface addresses are never trusted, even inside a listed subnet: the source host (third-
    /// party extension code) runs in this container and reaches the app from there.
    /// </summary>
    public static bool FromTrustedProxy(System.Net.IPAddress? remote, string configured) => AutoSourcarr.Core.Settings.TrustedProxies.Trusted(remote, configured);

    /// <summary>0.6.0: true when this request came from a trusted address and carried the matching AUTH_PROXY_SECRET.</summary>
    public const string ProxySecretItem = "AutoSourcarr.ProxySecret";

    /// <summary>
    /// 0.6.0 (AUTH_PROXY_SECRET, owner decision 2026-12-21): whether the request carries the header
    /// X-AutoSourcarr-Proxy-Secret with exactly the configured value (constant time). An empty setting never matches;
    /// a header sent twice never matches. The value is only compared here: it is never logged, answered or passed on.
    /// </summary>
    public static bool ProxySecretMatches(HttpRequest request, AutoSourcarrSettings settings) =>
        request.Headers.TryGetValue(AutoSourcarr.Core.Settings.TrustedProxies.SecretHeader, out var sent) && sent.Count == 1
        && Same((sent[0] ?? "").Trim(), settings.AuthProxySecret.Trim());

    private async Task<Caller> ResolveAsync(HttpContext context)
    {
        var request = context.Request;
        var settings = services.Settings();
        var trusted = FromTrustedProxy(context.Connection.RemoteIpAddress, settings.AuthTrustedProxies);
        // 0.6.0: with AUTH_PROXY_SECRET set, a trusted address alone is not the proxy (an extension or another container
        // can have one): without the matching header the request is treated exactly like one from any other address, so
        // its identity and forwarding headers are ignored and the fallback rules below apply to it.
        var matched = trusted && ProxySecretMatches(request, settings);
        context.Items[ProxySecretItem] = matched;
        if (settings.AuthProxySecret.Trim().Length > 0) trusted = matched;
        context.Items[TrustedProxyItem] = trusted;
        var forms = settings.AuthMethod == "forms" || FormsFallback(settings, trusted, context.Connection.RemoteIpAddress);
        context.Items[LoginPageItem] = forms;
        var bearer = request.Headers.Authorization.ToString();
        var token = request.Headers["X-Admin-Token"].ToString();
        if (bearer.StartsWith("bearer ", StringComparison.OrdinalIgnoreCase)) token = token.Length > 0 ? token : bearer[7..].Trim();
        var apiKey = request.Headers["X-Api-Key"].ToString().Trim();
        var readerKey = request.Headers["X-AutoSourcarr-Api-Key"].ToString().Trim();
        // The strongest credential wins: admin token and keys before the reader token.
        foreach (var candidate in new[] { token.Trim(), apiKey, readerKey })
        {
            if (candidate.Length == 0) continue;
            // 0.6.1 (audit s42): which token matched goes with the caller as a keyed hash (never the token), so a gated
            // write can ask under the account lock whether that token is still one in force.
            if (Same(candidate, settings.AdminToken.Trim()) || Same(candidate, services.Accounts.AutomaticAdminToken))
                return new Caller(Role.Admin, "admin token", "admin-token", Proof: services.Accounts.TokenProof(candidate));
            if (services.Accounts.FindKey(candidate) is { } key)
                return key.Kind switch
                {
                    "admin" => new Caller(Role.Admin, key.Name, "key", key.Id),
                    "script" => new Caller(Role.Script, key.Name, "key", key.Id, key.Role == Role.Admin),
                    _ => new Caller(Role.Reader, key.Name, "key", key.Id)
                };
        }
        // Proxy identity headers count only from a trusted proxy: anyone else could send them.
        if (readerKey.Length > 0 && Same(readerKey, settings.AutosourcarrReaderApiToken.Trim())) return new Caller(Role.Reader, "reader token", "reader-token");
        // 0.6.0: off the proxy, external sign-in gives nobody (the headers are not read) unless the forms fallback applies;
        // then only the session cookie below counts. From the proxy the cookie is never read, so a session made on the
        // LAN cannot add to, or stand in for, the account the proxy names.
        if (settings.AuthMethod == "external" && !forms) return trusted ? External(request, settings) : Caller.Anonymous;
        if (settings.AuthMethod == "basic" && bearer.StartsWith("basic ", StringComparison.OrdinalIgnoreCase))
            return await BasicAsync(context, bearer[6..].Trim()).ConfigureAwait(false);
        if (forms && request.Cookies.TryGetValue(SessionCookie, out var session)
            && services.Accounts.ValidateSession(session) is { } valid)
        {
            if (valid.Renew) IssueCookie(context, services.Accounts.IssueSession(valid.Account.Id));
            return new Caller(valid.Account.Role, valid.Account.Name, "session", valid.Account.Id, SessionEpoch: valid.Account.SessionEpoch);
        }
        // 0.6.2 (GST-2, owner decision: invite only): a guest device token, where the login page is (forms sign-in, or the
        // forms fallback off the proxy). An account's session wins over it. Like the session cookie it is never read on a
        // request from the trusted proxy (there the portal's groups say who is a guest) and never with Basic sign-in; it
        // is read from this cookie only, never from a header or the address, so it cannot stand in for a key anywhere.
        if (forms && request.Cookies.TryGetValue(GuestCookie, out var device) && services.Accounts.FindGuestDevice(device) is { } guest)
            return new Caller(Role.Guest, guest.Label, AccountStore.GuestVia, guest.InviteId, DeviceId: guest.DeviceId);
        return Caller.Anonymous;
    }

    /// <summary>AUTH-2/3: the bound account is owner; provider groups map to admin or guest; groups never make an owner.</summary>
    private Caller External(HttpRequest request, AutoSourcarrSettings settings)
    {
        var header = settings.AutheliaUserHeader.Trim().Length > 0 ? settings.AutheliaUserHeader.Trim() : "Remote-User";
        var name = request.Headers[header].ToString().Split(',')[0].Trim();
        if (name.Length == 0) return Caller.Anonymous;
        var owner = services.Accounts.Accounts().FirstOrDefault(account => account.Role == Role.Owner);
        if (owner is { Source: "external" } && string.Equals(owner.Name, name, StringComparison.OrdinalIgnoreCase))
            return new Caller(Role.Owner, name, "external", owner.Id);
        // Groups come from AUTH_GROUPS_HEADER; Remote-Groups only with Authelia's own user header. A custom user header
        // without a groups header gives no groups (another proxy may pass Remote-Groups through from the user).
        var groups = PortalGroups(request, settings);
        static IEnumerable<string> List(string value) => value.Split(',').Select(item => item.Trim()).Where(item => item.Length > 0);
        if (List(settings.AuthAdminGroups).Any(groups.Contains)) return new Caller(Role.Admin, name, "external");
        if (List(settings.AuthGuestGroups).Any(groups.Contains)) return new Caller(Role.Guest, name, "external");
        return new Caller(Role.None, name, "external");
    }

    /// <summary>The groups the sign-in portal named for this request (the one reading of them: roles above, and 0.6.2 the
    /// request limits and auto-approve rules per group). Only meaningful on a request from the trusted proxy.</summary>
    internal static HashSet<string> PortalGroups(HttpRequest request, AutoSourcarrSettings settings)
    {
        var header = settings.AutheliaUserHeader.Trim().Length > 0 ? settings.AutheliaUserHeader.Trim() : "Remote-User";
        var groupsHeader = settings.AuthGroupsHeader.Trim() is { Length: > 0 } named ? named
            : string.Equals(header, "Remote-User", StringComparison.OrdinalIgnoreCase) ? "Remote-Groups" : "";
        return (groupsHeader.Length == 0 ? "" : request.Headers[groupsHeader].ToString()).Split(',').Select(group => group.Trim()).Where(group => group.Length > 0)
            .ToHashSet(StringComparer.OrdinalIgnoreCase);
    }

    // Basic sends the password with every request: a verified pair is remembered for a minute (by fingerprint only).
    private readonly System.Collections.Concurrent.ConcurrentDictionary<string, (Caller Caller, DateTimeOffset Until, long Version)> _basic = new(StringComparer.Ordinal);

    private async Task<Caller> BasicAsync(HttpContext context, string encoded)
    {
        var fingerprint = PasswordHashing.Fingerprint("basic|" + encoded);
        // Any change to accounts (password, removal) drops the remembered pair.
        if (_basic.TryGetValue(fingerprint, out var cached) && cached.Until > DateTimeOffset.UtcNow && cached.Version == services.Accounts.Version) return cached.Caller;
        if (_basic.Count > 1000) _basic.Clear();
        string name, password;
        try
        {
            var text = Encoding.UTF8.GetString(Convert.FromBase64String(encoded));
            var split = text.IndexOf(':', StringComparison.Ordinal);
            if (split <= 0) return Caller.Anonymous;
            name = text[..split]; password = text[(split + 1)..];
        }
        catch (FormatException) { return Caller.Anonymous; }
        // Read before the check, so an account change during it makes this cache entry stale at once.
        var version = services.Accounts.Version;
        var account = await SignInAsync(context, name, password).ConfigureAwait(false);
        if (account is null) return Caller.Anonymous;
        // 0.6.1 (AUTH-7): the password alone must not open an account that asks for a code; refused in plain words.
        if (account.TwoFactor)
        {
            services.Log.Record("login-failed", account.Name, Address(context), "two-factor sign-in is on; the browser sign-in window (basic) cannot ask for the code");
            context.Items[RefusalItem] = BasicTwoFactorRefusal;
            return Caller.Anonymous;
        }
        var caller = new Caller(account.Role, account.Name, "basic", account.Id, SessionEpoch: account.SessionEpoch);
        _basic[fingerprint] = (caller, DateTimeOffset.UtcNow.AddMinutes(1), version);
        return caller;
    }

    /// <summary>Shared by forms and Basic: slow-down, check, security log. Null when refused.</summary>
    internal async Task<Account?> SignInAsync(HttpContext context, string name, string password) =>
        await SignInAsync(services, context, name, password).ConfigureAwait(false);

    internal static async Task<Account?> SignInAsync(AccessControlServices services, HttpContext context, string name, string password)
    {
        var address = Address(context);
        var wait = services.Throttle.Before(address, name);
        if (wait is null)
        {
            services.Log.Record("login-slowed", name, address, "refused: too many failed sign-ins in 15 minutes");
            // Behind an untrusted proxy every client has the proxy's address: one client's failures refuse the others.
            if (SharedAddress(context))
                services.Burst?.Invoke("Sign-ins come through a reverse proxy at " + address + " that is not in AUTH_TRUSTED_PROXIES, so every client shares its address and "
                    + "failed sign-ins of one refuse the others. Set AUTH_TRUSTED_PROXIES to the proxy's address.");
            return null;
        }
        if (wait > TimeSpan.Zero)
        {
            services.Log.Record("login-slowed", name, address, "waited " + wait.Value.TotalSeconds + " s");
            await Task.Delay(wait.Value, context.RequestAborted).ConfigureAwait(false);
        }
        var account = services.Accounts.VerifyPassword(name, password);
        if (account is null)
        {
            services.Log.Record("login-failed", name, address);
            if (services.Throttle.Failed()) services.Burst?.Invoke("Many failed sign-ins in the last minutes (latest from " + address + ").");
            return null;
        }
        // 0.6.1 (AUTH-7): with two-factor the password is half a sign-in. The count is cleared only after the right code,
        // so wrong codes add to the same slow-down and a right password between them does not reset it.
        if (!account.TwoFactor) services.Throttle.Succeeded(address, name);
        return account;
    }

    public static void IssueCookie(HttpContext context, string session) =>
        context.Response.Cookies.Append(SessionCookie, session, new CookieOptions
        {
            HttpOnly = true, SameSite = SameSiteMode.Strict, Secure = IsHttps(context), Path = "/",
            MaxAge = AccountStore.SessionLifetime, IsEssential = true
        });

    /// <summary>0.6.2 (GST-2): the device token of a guest. HttpOnly (no script reads it), SameSite=Lax (an invite link is
    /// opened from a chat or mail app, and the first page load after it must carry the cookie; cross-site writes are
    /// refused by the cross-site policy and a device token writes nothing anyway), Secure behind https. The browser keeps
    /// it for a year; the server ends it after GUEST_TOKEN_IDLE_DAYS without use.</summary>
    public static void IssueGuestCookie(HttpContext context, string token) =>
        context.Response.Cookies.Append(GuestCookie, token, new CookieOptions
        {
            HttpOnly = true, SameSite = SameSiteMode.Lax, Secure = IsHttps(context), Path = "/",
            MaxAge = TimeSpan.FromDays(GuestOptions.MaximumIdleDays), IsEssential = true
        });

    public static void ClearGuestCookie(HttpContext context) =>
        context.Response.Cookies.Delete(GuestCookie, new CookieOptions { Path = "/", SameSite = SameSiteMode.Lax, Secure = IsHttps(context) });

    public static void ClearCookie(HttpContext context) =>
        context.Response.Cookies.Delete(SessionCookie, new CookieOptions { Path = "/", SameSite = SameSiteMode.Strict, Secure = IsHttps(context) });

    /// <summary>
    /// HTTPS directly, or reported by X-Forwarded-Proto. 0.6.0: the header counts from any peer, for this cookie flag
    /// only. With forms sign-in AUTH_TRUSTED_PROXIES is optional, so a TLS proxy that is not listed left the session
    /// cookie without Secure. The flag only narrows where the browser sends the cookie: a client that claims https
    /// falsely gets a cookie its own browser will not send back over http, and nobody else is affected. Nothing else
    /// (identity, client address) reads the header from an unlisted peer.
    /// </summary>
    internal static bool IsHttps(HttpContext context) => context.Request.IsHttps
        || context.Request.Headers["X-Forwarded-Proto"].ToString().Split(',')[0].Trim().Equals("https", StringComparison.OrdinalIgnoreCase);

    private static bool Same(string actual, string expected)
    {
        if (expected.Length == 0) return false;
        try { return CryptographicOperations.FixedTimeEquals(Encoding.UTF8.GetBytes(actual), Encoding.UTF8.GetBytes(expected)); }
        catch (EncoderFallbackException) { return false; }
    }
}

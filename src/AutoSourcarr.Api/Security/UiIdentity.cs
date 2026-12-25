using System.Text.Json.Nodes;
using AutoSourcarr.Core.Accounts;
using AutoSourcarr.Core.Notifications;
using AutoSourcarr.Core.Settings;
using AutoSourcarr.Core.Unicode;
using Microsoft.AspNetCore.Http;

namespace AutoSourcarr.Api.Security;

/// <summary>Preference profile identity only; proxy headers never grant admin access.
/// 0.6.1 (audit p11c): identity headers (Remote-User and the like) name a profile only on a request that came through the
/// trusted proxy (AUTH_TRUSTED_PROXIES, narrowed by AUTH_PROXY_SECRET). From any other address they are the caller's own
/// to send, so they are not read: the holder of the admin token or a key could otherwise work in any user's profile.
/// 0.6.1 (audit p11d): this record is what the proxy sent, for the diagnostics in an answer only. Its <see cref="Key"/>
/// is the 0.4.x key (kept for the parity fixture) and is never a request's profile: that is <see cref="RequestProfile"/> alone.</summary>
public sealed record UiIdentity(string Key, string User, string Header, bool Authelia, string Email,
    IReadOnlyList<string> Groups, IReadOnlyList<string> IdentityHeaders, bool ProxyDetected, IReadOnlyList<string> ProxyHeaders,
    string CustomHeader, string Host, bool DirectAccess)
{
    private static readonly (string Name, string Label)[] FallbackHeaders = [
        ("x-forwarded-user", "X-Forwarded-User"), ("x-auth-request-user", "X-Auth-Request-User"), ("x-remote-user", "X-Remote-User"),
        ("x-forwarded-username", "X-Forwarded-Username"), ("x-auth-request-username", "X-Auth-Request-Username"),
        ("x-forwarded-preferred-username", "X-Forwarded-Preferred-Username"), ("x-auth-request-preferred-username", "X-Auth-Request-Preferred-Username"),
        ("x-webauth-user", "X-Webauth-User"), ("x-user", "X-User"), ("x-username", "X-Username")];

    internal static UiIdentity Resolve(HttpContext context, AutoSourcarrSettings settings) => Resolve(context.Request, settings,
        context.Items.TryGetValue(AccessControlMiddleware.TrustedProxyItem, out var trusted) && trusted is true);

    /// <param name="trusted">The request came through the trusted proxy (what the access check decided); false reads no identity header.</param>
    internal static UiIdentity Resolve(HttpRequest request, AutoSourcarrSettings settings, bool trusted)
    {
        var custom = settings.AutheliaUserHeader.Trim();
        var primary = new List<(string Name, string Label)> { ("remote-user", "Remote-User") };
        if (custom.Length > 0 && !custom.Equals("remote-user", StringComparison.OrdinalIgnoreCase)) primary.Insert(0, (custom.ToLowerInvariant(), custom));
        var candidates = primary.Concat(FallbackHeaders).DistinctBy(header => header.Name, StringComparer.OrdinalIgnoreCase);
        var email = trusted ? Value(request, "remote-email") : "";
        var groups = !trusted ? [] : request.Headers["remote-groups"].ToString().Trim().Split(',').Select(group => group.Trim()).Where(group => group.Length > 0).Take(64).ToArray();
        var present = new List<string>();
        foreach (var (name, label) in new[] { ("remote-user", "Remote-User"), ("remote-email", "Remote-Email"), ("remote-groups", "Remote-Groups") })
            if (request.Headers[name].ToString().Trim().Length > 0) present.Add(label);
        var proxy = request.Headers.Keys.Select(key => key.ToLowerInvariant()).Where(key => key.StartsWith("x-forwarded-", StringComparison.Ordinal)
            || key.StartsWith("x-auth-request-", StringComparison.Ordinal) || key.StartsWith("remote-", StringComparison.Ordinal)).Distinct(StringComparer.Ordinal).Order(StringComparer.Ordinal).Take(32).ToArray();
        var host = UnicodeCaseFold.Truncate(request.Headers.Host.ToString(), 256);
        foreach (var (name, label) in candidates)
        {
            if (!trusted) break;
            if (request.Headers[name].ToString().Trim().Length == 0) continue;
            var value = Value(request, name);
            return new("authelia:" + UnicodeCaseFold.Fold(value), value, label, true, email, groups,
                present.Append(label).Distinct(StringComparer.Ordinal).Order(StringComparer.Ordinal).ToArray(), proxy.Length > 0, proxy, custom, host, false);
        }
        foreach (var (name, label) in new[] { ("remote-email", "Remote-Email"), ("x-forwarded-email", "X-Forwarded-Email"), ("x-auth-request-email", "X-Auth-Request-Email") })
        {
            if (!trusted) break;
            if (request.Headers[name].ToString().Trim().Length == 0) continue;
            var value = Value(request, name);
            return new("authelia-email:" + UnicodeCaseFold.Fold(value), value, label, true, value, groups,
                present.Append(label).Distinct(StringComparer.Ordinal).Order(StringComparer.Ordinal).ToArray(), true, proxy, custom, host, false);
        }
        return new("local:default", "Local user", "", false, "", [], present, proxy.Length > 0, proxy, custom, host, proxy.Length == 0);
    }

    public JsonObject PreferenceResponse(JsonObject values) => new()
    {
        ["user"] = User, ["identity_header"] = Header, ["authelia"] = Authelia,
        ["identity_diagnostics"] = new JsonObject { ["proxy_detected"] = ProxyDetected, ["proxy_headers"] = Array(ProxyHeaders),
            ["identity_headers_present"] = Array(IdentityHeaders), ["custom_header"] = CustomHeader, ["remote_email"] = Email,
            ["remote_groups"] = Array(Groups), ["host"] = Host, ["direct_access"] = DirectAccess },
        ["values"] = values.DeepClone()
    };
    public JsonObject Context() => new() { ["key"] = Key, ["user"] = User, ["header"] = Header, ["authelia"] = Authelia, ["email"] = Email,
        ["groups"] = Array(Groups), ["identity_headers_present"] = Array(IdentityHeaders), ["proxy_detected"] = ProxyDetected,
        ["proxy_headers"] = Array(ProxyHeaders), ["custom_header"] = CustomHeader, ["host"] = Host, ["direct_access"] = DirectAccess };
    private static JsonArray Array(IEnumerable<string> values) => new(values.Select(value => (JsonNode?)JsonValue.Create(value)).ToArray());
    private static string Value(HttpRequest request, string key) => UnicodeCaseFold.Truncate(request.Headers[key].ToString().Trim().Split(',', 2)[0].Trim(), 256);
}

/// <summary>
/// 0.6.1 (audit p11d): the ONE rule for "which profile does this request act as". Every route that reads or writes
/// something per user (UI preferences under /api/v1 and the old /api/admin path, notification choices, history, the
/// test button, push devices) and the "seen as admin" note take the profile from <see cref="Of"/>; nothing else
/// derives a profile key from a request. The caller is the one the access check resolved, so a credential decides
/// before any proxy header is looked at:
/// <list type="table">
/// <item><term>API key, admin</term><description>"key:" + its id, always, also through the trusted proxy. No push devices. Notes only its own profile as seen.</description></item>
/// <item><term>API key, script or reader; the reader token</term><description>no profile.</description></item>
/// <item><term>The admin token</term><description>"local:default", always, also through the trusted proxy with an identity header. No push devices. Notes only "local:default" as seen.</description></item>
/// <item><term>A signed-in account (forms session or Basic)</term><description>"account:" + its id, whatever headers the request carries. Push devices for an admin or owner. Not in the seen table (the account store is asked).</description></item>
/// <item><term>External sign-in (only ever through the trusted proxy)</term><description>"authelia:" + the folded name the access check read from the configured user header. Push devices for an admin or owner. The only caller that notes an "authelia:" profile as seen: with admin reach it refreshes, without it ends it.</description></item>
/// <item><term>External sign-in without a role</term><description>the same key for the seen note only (it ends the profile's notifications); no route answers.</description></item>
/// <item><term>A guest device token (0.6.2)</term><description>"guest:" + its invite id, the invite's label as the name. It is the guest's identity (who sent a request or a report, in later packages) and nothing else: no per-user route answers (no UI preferences, no notification choices), no push devices, never noted as seen. Decided before the rows of people: a device token is a credential, not a person's sign-in.</description></item>
/// <item><term>Anonymous; a request through the reader alias</term><description>no profile.</description></item>
/// <item><term>A host without the access check (tests, tools)</term><description>"local:default": there the admin token is the only credential.</description></item>
/// </list>
/// </summary>
/// <param name="Key">The profile key everything per user is stored under.</param>
/// <param name="User">The name shown for the profile.</param>
/// <param name="Authelia">The profile is a user of the sign-in portal.</param>
/// <param name="InheritsLegacy">The owner account starts from the shared 0.4.x profile until it saves its own.</param>
/// <param name="Routes">The per-user routes answer this caller (false: the key exists for the seen note only).</param>
/// <param name="HoldsDevices">A person who is an admin or owner now: only they have push devices.</param>
/// <param name="SeenAdmin">What this request notes in <see cref="NotificationAccess.Seen"/> for <paramref name="Key"/>: true refreshes, false ends, null notes nothing.</param>
internal sealed record RequestProfile(string Key, string User, bool Authelia, bool InheritsLegacy, bool Routes, bool HoldsDevices, bool? SeenAdmin)
{
    /// <summary>The 0.4.x profile everyone shared without a proxy identity; now the admin token's.</summary>
    public const string LocalKey = NotificationHub.DefaultUser;
    /// <summary>0.6.2: the identity of a guest device token is "guest:" + its invite id.</summary>
    public const string GuestPrefix = "guest:";
    /// <summary>HttpContext.Items: <see cref="NotificationAccess.Stamp"/> as it was before this request was authenticated.</summary>
    public const string StampItem = "AutoSourcarr.NotificationAccessStamp";

    /// <summary>The profile the per-user routes work in; null answers 403 there.</summary>
    public static RequestProfile? For(HttpContext context, AutoSourcarrSettings settings) => Of(context, settings) is { Routes: true } profile ? profile : null;

    /// <summary>The table of the class text. <paramref name="settings"/> is not read: no setting and no header can move a caller to another row.</summary>
    public static RequestProfile? Of(HttpContext context, AutoSourcarrSettings settings)
    {
        _ = settings;
        if (context.Items.ContainsKey(ApiAuthorization.ReaderRequestItem)) return null;
        var local = new RequestProfile(LocalKey, "Local user", false, false, true, false, null);
        if (!context.Items.TryGetValue(AccessControlMiddleware.CallerItem, out var value) || value is not Caller caller) return local;
        var trusted = context.Items.TryGetValue(AccessControlMiddleware.TrustedProxyItem, out var proxy) && proxy is true;
        var person = caller.Role is Role.Guest or Role.Admin or Role.Owner;
        var admin = Roles.IsAdmin(caller.Role);
        return caller switch
        {
            // A credential is never a person: decided before anything the proxy says, and the same with or without it.
            { Via: "key", Role: Role.Admin, KeyId: { Length: > 0 } id } => new(NotificationAccess.KeyPrefix + id, caller.Name, false, false, true, false, true),
            { Via: "admin-token", Role: Role.Admin } => local with { SeenAdmin = true },
            { Via: AccountStore.GuestVia } => caller is { Role: Role.Guest, KeyId: { Length: > 0 } invite } ? new(GuestPrefix + invite, caller.Name, false, false, false, false, null) : null,
            { Via: "session" or "basic", KeyId: { Length: > 0 } id } when person => new("account:" + id, caller.Name, false, caller.Role == Role.Owner, true, admin, null),
            // The same key 0.4.x used for this Remote-User, so a saved layout carries over. The name is the one the access
            // check took from the configured user header of a trusted-proxy request; no header is read here.
            { Via: "external", Name.Length: > 0 } when trusted => new(NotificationAccess.Portal(caller.Name), caller.Name, true, false, person, person && admin, admin),
            _ => null,
        };
    }

    /// <summary>The answer of the UI preference routes: whose profile, the values, and what the proxy sent (diagnostics only).</summary>
    public JsonObject Response(HttpContext context, AutoSourcarrSettings settings, JsonObject values)
    {
        var response = UiIdentity.Resolve(context, settings).PreferenceResponse(values);
        response["user"] = User;
        response["authelia"] = Authelia;
        if (!Authelia) response["identity_header"] = "";
        return response;
    }
}

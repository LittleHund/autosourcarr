using Microsoft.AspNetCore.Http;

namespace AutoSourcarr.Api.Http;

/// <summary>
/// Refuses cross-site browser writes before any admin or catalogue route runs (0.4.4 fix #1).
/// Browsers always send Origin on writes and Sec-Fetch-Site on modern engines; scripts, the
/// extension host and internal tools send neither and are unaffected. The Host/X-Forwarded-Host
/// comparison is the same rule the Python app's request_origin.py applies behind reverse proxies.
/// </summary>
public static class CrossSiteWritePolicy
{
    public const string Detail = "Open this action from AutoSourcarr itself";
    private static readonly string[] ProtectedPrefixes = ["/api/admin/", "/api/v1/"];

    public static bool IsCrossSiteWrite(string method, string path, IHeaderDictionary headers) =>
        IsCrossSiteWrite(method, path, headers["Sec-Fetch-Site"].ToString(), headers.Origin.ToString(),
            headers.Host.ToString(), headers["X-Forwarded-Host"].ToString());

    /// <summary>Pure rule, so the policy can be checked without an HTTP context.</summary>
    public static bool IsCrossSiteWrite(string method, string path, string secFetchSite, string origin, string host, string forwardedHost)
    {
        if (method is "GET" or "HEAD" or "OPTIONS" || !ProtectedPrefixes.Any(prefix => path.StartsWith(prefix, StringComparison.OrdinalIgnoreCase)))
            return false;
        // 0.6.0: Sec-Fetch-* is a forbidden header name: page scripts cannot set or change it, only the browser
        // does. "cross-site" is therefore always refused, whatever Origin and Host say.
        var site = secFetchSite.Trim();
        if (string.Equals(site, "cross-site", StringComparison.OrdinalIgnoreCase))
            return true;
        // 0.6.0: "same-origin" is the browser's own statement that scheme, host and port of the calling page equal
        // those of the address it sent the request to. No other site can produce it, and it does not depend on
        // what a reverse proxy did to Host (Nginx Proxy Manager's "Host $host" drops the port, which made every
        // write on a non-default port fail). A non-browser client can send anything, but it has no victim session.
        if (string.Equals(site, "same-origin", StringComparison.OrdinalIgnoreCase))
            return false;
        origin = origin.Trim();
        if (origin.Length == 0)
            return false;
        if (string.Equals(origin, "null", StringComparison.OrdinalIgnoreCase))
            return true;
        if (!Uri.TryCreate(origin, UriKind.Absolute, out var parsed) || parsed.Authority.Length == 0)
            return true;
        var authority = parsed.IsDefaultPort && !origin.Contains(parsed.Host + ":" + parsed.Port, StringComparison.OrdinalIgnoreCase)
            ? parsed.Host.ToLowerInvariant()
            : parsed.Authority.ToLowerInvariant();
        // Browsers without Sec-Fetch-Site (and "same-site"/"none") fall back to Origin against the address the request
        // was sent to, host and port exactly. A proxy that drops the port from Host is covered by the "same-origin"
        // branch above in every current browser, or by forwarding X-Forwarded-Host with the port; the port
        // comparison is never dropped here.
        foreach (var candidate in new[] { host.Trim().ToLowerInvariant(), forwardedHost.Split(',')[0].Trim().ToLowerInvariant() })
            if (candidate.Length != 0 && candidate == authority) return false;
        return true;
    }

}


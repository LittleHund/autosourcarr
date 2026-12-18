using AutoSourcarr.Api.Http;

namespace AutoSourcarr.Tests;

public static class CrossSiteWriteTests
{
    public static void Register(TestSuite suite)
    {
        suite.Add("cross-site write guard: released request_origin.py rules", () =>
        {
            static bool Blocked(string method, string path, string site = "", string origin = "", string host = "nas.local:8282", string forwarded = "") =>
                CrossSiteWritePolicy.IsCrossSiteWrite(method, path, site, origin, host, forwarded);
            // Safe methods and unprotected paths are never blocked.
            Check.True(!Blocked("GET", "/api/admin/entries", "cross-site", "https://evil.example"));
            Check.True(!Blocked("POST", "/static/app.js", "cross-site", "https://evil.example"));
            Check.True(!Blocked("POST", "/api/setup/finish", "cross-site", "https://evil.example"));
            // Scripts and the extension host send neither header.
            Check.True(!Blocked("POST", "/api/admin/maintenance/reset-database"));
            Check.True(!Blocked("DELETE", "/api/v1/entries/1"));
            // Browser cross-site writes.
            Check.True(Blocked("POST", "/api/admin/maintenance/reset-database", "cross-site"));
            Check.True(Blocked("POST", "/api/admin/maintenance/reset-database", "", "https://evil.example"));
            Check.True(Blocked("POST", "/api/admin/maintenance/full-reset", "", "null"));
            Check.True(Blocked("PUT", "/api/v1/settings", "", "not a url"));
            // Same origin, directly and behind a reverse proxy.
            Check.True(!Blocked("POST", "/api/admin/maintenance/reset-database", "same-origin", "http://nas.local:8282"));
            Check.True(!Blocked("POST", "/api/admin/maintenance/reset-database", "", "HTTP://NAS.LOCAL:8282"));
            Check.True(!Blocked("POST", "/api/admin/sources/sync", "", "https://manga.example.org", "autosourcarr:8282", "manga.example.org, other.example"));
            Check.True(Blocked("POST", "/api/admin/sources/sync", "", "https://other.example", "autosourcarr:8282", "manga.example.org"));
            // Default ports: an Origin without an explicit port matches a Host without one.
            Check.True(!Blocked("POST", "/api/admin/sources/sync", "", "https://manga.example.org", "manga.example.org"));
            Check.True(Blocked("POST", "/api/admin/sources/sync", "", "https://manga.example.org", "manga.example.org:8282"));
        });
        suite.Add("cross-site write guard: a proxy that drops the port from Host does not refuse the app's own writes", () =>
        {
            static bool Blocked(string site, string origin, string host, string forwarded = "") =>
                CrossSiteWritePolicy.IsCrossSiteWrite("POST", "/api/v1/settings", site, origin, host, forwarded);
            // Nginx Proxy Manager's "Host $host" on https://name:8443: the browser's own same-origin statement is enough.
            Check.True(!Blocked("same-origin", "https://manga.example.org:8443", "manga.example.org"));
            Check.True(!Blocked(" Same-Origin ", "https://manga.example.org:8443", "autosourcarr:8282"));
            // Without Sec-Fetch-Site the port comparison is never dropped: a Host without the port does not match.
            Check.True(Blocked("", "https://manga.example.org:8443", "manga.example.org"), "no Sec-Fetch-Site, port stripped");
            Check.True(Blocked("", "https://MANGA.example.org:8443", "autosourcarr:8282", "manga.example.org"));
            Check.True(Blocked("", "http://[::1]:8282", "[::1]"));
            // The recommended X-Forwarded-Host $http_host gives the exact address.
            Check.True(!Blocked("", "https://manga.example.org:8443", "manga.example.org", "manga.example.org:8443"));
            // Attacks that stay refused.
            Check.True(Blocked("cross-site", "https://manga.example.org:8443", "manga.example.org:8443", "manga.example.org:8443"), "cross-site with a matching host");
            Check.True(Blocked("cross-site", "https://manga.example.org", "manga.example.org"));
            Check.True(Blocked("cross-site", "", "manga.example.org"), "cross-site without Origin");
            Check.True(Blocked("", "https://evil.example:8443", "manga.example.org"), "another host name");
            Check.True(Blocked("", "https://manga.example.org.evil.example", "manga.example.org"), "a host name that only starts the same");
            Check.True(Blocked("", "https://evil.example", "manga.example.org", "manga.example.org:8443"));
            Check.True(Blocked("", "null", "manga.example.org"), "a null origin");
            Check.True(Blocked("same-site", "null", "manga.example.org"));
            Check.True(Blocked("none", "https://evil.example", "manga.example.org"));
            // A Host or X-Forwarded-Host that names a port still has to match it.
            Check.True(Blocked("", "https://manga.example.org:9000", "manga.example.org:8443"), "same name, other port, port known");
            Check.True(Blocked("", "https://manga.example.org:9000", "autosourcarr:8282", "manga.example.org:8443"));
            Check.True(Blocked("", "http://[::1]:9000", "[::1]:8282"));
            // The browser says "same-site" (another origin of this site): no host-name-only match.
            Check.True(Blocked("same-site", "https://manga.example.org:9000", "manga.example.org"));
            Check.True(Blocked("same-site", "https://other.example.org", "manga.example.org"));
        });
    }
}

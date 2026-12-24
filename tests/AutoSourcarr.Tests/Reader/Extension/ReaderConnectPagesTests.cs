using System.Net;
using System.Security.Cryptography;
using System.Text;
using System.Text.RegularExpressions;
using AutoSourcarr.Api;
using AutoSourcarr.Api.Security;
using AutoSourcarr.Core.Reader.Extension;
using AutoSourcarr.Core.Settings;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;

namespace AutoSourcarr.Tests.ReaderExtension;

/// <summary>0.6.1: the "Add to Mihon" and "Connect Mihon" pages under the public reader repository path.</summary>
public static class ReaderConnectPagesTests
{
    private const string Key = "asr_0123456789abcdef0123456789abcdef0123456789abcdef0123456789abcdef";

    public static void Register(TestSuite suite)
    {
        suite.Add("reader repo pages: the add page carries the repository links for the address phones use, escaped", AddPage);
        suite.Add("reader repo pages: the connect page is one fixed document without any key, and each policy allows only the page's own style and script", FixedAndPolicy);
        suite.Add("reader repo pages: both are public GET/HEAD only, not cached, send no referrer, follow a proxy's forwarded host and never echo a key",
            () => Served().GetAwaiter().GetResult());
    }

    private static void AddPage()
    {
        var html = ReaderConnectPages.AddHtml("https://books.example.com/");
        Check.True(html.Contains("href=\"mihon://extension-store?url=https%3A%2F%2Fbooks.example.com%2Fapi%2Freader%2Frepo%2Findex.min.json\"", StringComparison.Ordinal), "Mihon link");
        Check.True(html.Contains("href=\"tachiyomi://add-repo?url=https%3A%2F%2Fbooks.example.com%2Fapi%2Freader%2Frepo%2Findex.min.json\"", StringComparison.Ordinal), "fork link");
        Check.True(html.Contains("<code id=\"repo\">https://books.example.com/api/reader/repo/index.min.json</code>", StringComparison.Ordinal), "copyable address");
        Check.True(html.Contains("Open in Mihon", StringComparison.Ordinal) && html.Contains("Older Mihon or a fork", StringComparison.Ordinal)
            && html.Contains("then install AutoSourcarr under Browse → Extensions", StringComparison.Ordinal), "buttons and next step");
        Check.True(!Regex.IsMatch(html, "(src|href)=\"(https?:)?//", RegexOptions.IgnoreCase) && !html.Contains("<link", StringComparison.OrdinalIgnoreCase), "no external resource");

        // The saved public address wins; without one the request's own address is used, a proxy's headers first.
        Check.Equal("https://books.example.com", ReaderConnectPages.RequestAddress("https://books.example.com/", "http", "10.0.0.5:8282", "https", "other.example.com"));
        Check.Equal("https://manga.example.org", ReaderConnectPages.RequestAddress("", "http", "10.0.0.5:8282", "https, http", "manga.example.org, inner"));
        Check.Equal("http://10.0.0.5:8282", ReaderConnectPages.RequestAddress(null, "http", "10.0.0.5:8282", "", ""));
        Check.Equal("http://10.0.0.5:8282", ReaderConnectPages.RequestAddress(null, "http", "10.0.0.5:8282", "javascript", ""));
        // A made-up forwarded host is either refused as an address or ends up escaped inside the page, never as markup.
        foreach (var hostile in new[] { "a\"><script>alert(1)</script>", "user:pw@evil.example", "evil.example/?x=1", "evil.example#frag", "" })
        {
            var page = ReaderConnectPages.AddHtml(ReaderConnectPages.RequestAddress("", "https", "", "https", hostile));
            Check.True(!page.Contains("<script>alert", StringComparison.Ordinal) && !page.Contains("user:pw", StringComparison.Ordinal), "hostile host: " + hostile);
            Check.True(page.Contains("does not know its own address", StringComparison.Ordinal) || hostile.StartsWith("evil.example/", StringComparison.Ordinal), "refused: " + hostile);
        }
        Check.True(!ReaderConnectPages.AddHtml("https://books.example.com/a&b<c").Contains("a&b<c", StringComparison.Ordinal), "the address is HTML-escaped");
    }

    private static string Hash(string html, string tag)
    {
        var text = Regex.Match(html, "<" + tag + ">(.*?)</" + tag + ">", RegexOptions.Singleline).Groups[1].Value;
        Check.True(text.Length > 0, tag + " present");
        return "'sha256-" + Convert.ToBase64String(SHA256.HashData(Encoding.UTF8.GetBytes(text))) + "'";
    }

    private static void FixedAndPolicy()
    {
        var connect = ReaderConnectPages.ConnectHtml;
        Check.True(ReferenceEquals(connect, ReaderConnectPages.ConnectHtml), "one document for every request");
        Check.True(!connect.Contains("asr_", StringComparison.Ordinal) && !connect.Contains("books.example", StringComparison.Ordinal), "no key or address in the document");
        // The page reads the fragment only, keeps nothing and has nothing to send with.
        Check.True(connect.Contains("location.hash", StringComparison.Ordinal) && !connect.Contains("location.search", StringComparison.Ordinal), "fragment only");
        foreach (var forbidden in new[] { "localStorage", "sessionStorage", "document.cookie", "indexedDB", "fetch(", "XMLHttpRequest", "sendBeacon", "WebSocket", "<form", "<img", "<iframe" })
            Check.True(!connect.Contains(forbidden, StringComparison.Ordinal), "the connect page does not use " + forbidden);
        Check.True(connect.Contains("key.slice(0,8)", StringComparison.Ordinal) && connect.Contains("Show key", StringComparison.Ordinal), "the key is shortened until asked for");
        // 0.6.1 (CWE-927): the button is an intent link addressed to the extension's own package, on Android only; the plain
        // autosourcarr:// link, which any installed app could register for, is not in the page at all.
        Check.True(connect.Contains("$('go').href='intent://connect?s='+slot+'&a='+encodeURIComponent(address)+'&k='+encodeURIComponent(key)+'#Intent;scheme="
            + ReaderConnectPages.ConnectScheme + ";package=" + ReaderExtensionRepository.Package + ";end'", StringComparison.Ordinal), "intent link with the extension's package");
        Check.True(!connect.Contains(ReaderConnectPages.ConnectScheme + "://", StringComparison.Ordinal), "no plain scheme link");
        Check.Equal(1, Regex.Matches(connect, "\\.href=").Count);
        Check.True(connect.Contains("var android=/Android/i.test(navigator.userAgent);", StringComparison.Ordinal) && connect.Contains("if(android)$('go').href=", StringComparison.Ordinal)
            && connect.Contains("$('go').hidden=!android;$('steps').hidden=!android;$('desktop').hidden=android;", StringComparison.Ordinal)
            && connect.Contains("<a class=\"button primary\" id=\"go\" href=\"#\" hidden>", StringComparison.Ordinal)
            && connect.Contains("id=\"desktop\" hidden>This is not an Android device", StringComparison.Ordinal), "the button exists on Android only; other devices get the manual values");
        // An address on another host than the page: a warning naming both, and nothing else until it is passed.
        Check.True(connect.Contains("if(target===location.origin){$('ready').hidden=false;return;}", StringComparison.Ordinal)
            && connect.Contains("$('ours').textContent=location.origin;$('theirs').textContent=target;", StringComparison.Ordinal)
            && connect.Contains("$('anyway').addEventListener('click',function(){$('other').hidden=true;$('ready').hidden=false;});", StringComparison.Ordinal)
            && connect.Contains("<div id=\"other\" hidden>", StringComparison.Ordinal) && connect.Contains("<div id=\"ready\" hidden>", StringComparison.Ordinal), "other-host warning");
        Check.Equal(2, Regex.Matches(connect, Regex.Escape("$('ready').hidden=false")).Count);
        Check.True(connect.Contains("Nothing is saved yet", StringComparison.Ordinal) && connect.Contains("Confirm: save this server", StringComparison.Ordinal), "the page says that Mihon asks before saving");
        // The fragment leaves the address bar, and another code opened in the same tab loads the page again.
        Check.True(connect.Contains("history.replaceState(null,'',location.pathname)", StringComparison.Ordinal) && connect.Contains("'hashchange'", StringComparison.Ordinal), "fragment handling");

        foreach (var (html, policy) in new[] { (connect, ReaderConnectPages.ConnectPolicy), (ReaderConnectPages.AddHtml("https://books.example.com"), ReaderConnectPages.AddPolicy),
                     (ReaderConnectPages.AddHtml(""), ReaderConnectPages.AddPolicy) })
        {
            Check.True(policy.StartsWith("default-src 'none'; ", StringComparison.Ordinal) && policy.Contains("connect-src 'none'", StringComparison.Ordinal)
                && policy.Contains("frame-ancestors 'none'", StringComparison.Ordinal) && policy.Contains("form-action 'none'", StringComparison.Ordinal)
                && policy.Contains("base-uri 'none'", StringComparison.Ordinal), "strict policy");
            Check.True(!policy.Contains("unsafe", StringComparison.Ordinal) && !policy.Contains('*') && !policy.Contains("http", StringComparison.Ordinal), "no wildcard, host or unsafe source");
            Check.True(policy.Contains("style-src " + Hash(html, "style"), StringComparison.Ordinal), "style hash matches the served style");
            Check.True(policy.Contains("script-src " + Hash(html, "script"), StringComparison.Ordinal), "script hash matches the served script");
            Check.Equal(1, Regex.Matches(html, "<script").Count);
            Check.True(!Regex.IsMatch(html, "\\son[a-z]+=|style=\"", RegexOptions.IgnoreCase), "no inline handlers or style attributes (the policy would block them)");
        }
    }

    private static async Task Served()
    {
        using var temp = new Sandbox();
        var settings = new AutoSourcarrSettings
        {
            DataDir = Path.Combine(temp.Path, "data"), SettingsConfigDir = Path.Combine(temp.Path, "config"), SourceEngineMode = "external",
            SourceSuwayomiUrl = "http://127.0.0.1:1", AdminToken = "configured-admin-token", AutosourcarrReaderApiToken = "configured-reader-token",
            AuthMethod = "forms", LibraryDir = Path.Combine(temp.Path, "library"), AutosourcarrPublicUrl = "",
        };
        var runtime = await ApplicationRuntime.CreateExternalForTestsAsync(settings, settings.SettingsConfigDir);
        IHost? host = null;
        try
        {
            var assets = Path.Combine(temp.Path, "assets"); Directory.CreateDirectory(assets);
            File.WriteAllText(Path.Combine(assets, "index.html"), "app-page"); File.WriteAllText(Path.Combine(assets, "login.html"), "login-page");
            host = new HostBuilder().ConfigureWebHost(web => web.UseTestServer().ConfigureServices(services => services.AddRouting())
                .Configure(app => runtime.ConfigureHttp(app, assets))).Build();
            await host.StartAsync();
            runtime.Access!.Accounts.CreateOwner("owner", "owner-password");
            using var anonymous = host.GetTestClient();

            foreach (var path in new[] { ReaderConnectPages.AddPath, ReaderConnectPages.ConnectPath })
            {
                Check.True(AccessPolicy.Required("GET", path) == AccessLevel.Public && AccessPolicy.Required("HEAD", path) == AccessLevel.Public, "public read: " + path);
                foreach (var write in new[] { "POST", "PUT", "PATCH", "DELETE" })
                {
                    Check.True(AccessPolicy.Required(write, path) != AccessLevel.Public, write + " is not public: " + path);
                    using var request = new HttpRequestMessage(new HttpMethod(write), path) { Content = new StringContent("{}", Encoding.UTF8, "application/json") };
                    using var refused = await anonymous.SendAsync(request);
                    Check.True((int)refused.StatusCode is 401 or 403 or 405, write + " " + path + " refused: " + (int)refused.StatusCode);
                }
                using (var head = await anonymous.SendAsync(new HttpRequestMessage(HttpMethod.Head, path)))
                    Check.Equal(HttpStatusCode.OK, head.StatusCode);
                // A key in the query (which the UI never sends) is not put into the page either.
                using var response = await anonymous.GetAsync(path + "?k=" + Key + "&a=https%3A%2F%2Fquery.example");
                Check.Equal(HttpStatusCode.OK, response.StatusCode);
                Check.Equal("text/html; charset=utf-8", response.Content.Headers.ContentType?.ToString());
                Check.Equal("no-store", response.Headers.CacheControl?.ToString());
                Check.Equal("no-referrer", string.Join(",", response.Headers.GetValues("Referrer-Policy")));
                Check.Equal("nosniff", string.Join(",", response.Headers.GetValues("X-Content-Type-Options")));
                Check.Equal(path == ReaderConnectPages.AddPath ? ReaderConnectPages.AddPolicy : ReaderConnectPages.ConnectPolicy, string.Join(",", response.Headers.GetValues("Content-Security-Policy")));
                var html = await response.Content.ReadAsStringAsync();
                Check.True(!html.Contains("asr_", StringComparison.Ordinal) && !html.Contains("query.example", StringComparison.Ordinal), "nothing from the query in " + path);
                Check.True(!response.Headers.Contains("Set-Cookie"), "no cookie from " + path);
            }

            // Behind a reverse proxy the links carry the address the phone used, not the container's.
            using (var request = new HttpRequestMessage(HttpMethod.Get, ReaderConnectPages.AddPath))
            {
                request.Headers.TryAddWithoutValidation("X-Forwarded-Proto", "https"); request.Headers.TryAddWithoutValidation("X-Forwarded-Host", "manga.example.org");
                using var proxied = await anonymous.SendAsync(request);
                var html = await proxied.Content.ReadAsStringAsync();
                Check.True(html.Contains("<code id=\"repo\">https://manga.example.org/api/reader/repo/index.min.json</code>", StringComparison.Ordinal), "forwarded address: " + html);
                Check.True(html.Contains("mihon://extension-store?url=https%3A%2F%2Fmanga.example.org%2Fapi%2Freader%2Frepo%2Findex.min.json", StringComparison.Ordinal), "forwarded Mihon link");
            }
            using (var direct = await anonymous.GetAsync(ReaderConnectPages.AddPath))
                Check.True((await direct.Content.ReadAsStringAsync()).Contains("<code id=\"repo\">http://localhost/api/reader/repo/index.min.json</code>", StringComparison.Ordinal), "the request's own address without a proxy");

            // Hard rule 9: the reader API next to it still asks for its key, and the repository files still answer.
            using (var reader = await anonymous.GetAsync("/api/reader/v1/sources"))
                Check.Equal(HttpStatusCode.Unauthorized, reader.StatusCode);
            using (var index = await anonymous.GetAsync("/api/reader/repo/index.min.json"))
                Check.True(index.StatusCode is HttpStatusCode.OK or HttpStatusCode.NotFound, "repository index: " + (int)index.StatusCode);
        }
        finally
        {
            host?.Dispose();
            await runtime.DisposeAsync();
        }
    }
}

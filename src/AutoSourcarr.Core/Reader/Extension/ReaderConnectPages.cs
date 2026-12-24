using System.Net;
using System.Security.Cryptography;
using System.Text;

namespace AutoSourcarr.Core.Reader.Extension;

/// <summary>
/// 0.6.1: the two small pages a phone opens to connect Mihon without typing. A phone camera opens an https address
/// but usually not an app link, and on the phone itself nobody can scan their own screen, so both QR codes hold the
/// address of a page with a button:
/// <list type="bullet">
/// <item>"Add to Mihon" (<see cref="AddPath"/>): the add-repository links for Mihon and for older forks.</item>
/// <item>"Connect Mihon" (<see cref="ConnectPath"/>): reads slot, address and key from the URL fragment only (a fragment
/// is never sent to a server or written to a proxy log) and offers the autosourcarr://connect link the reader
/// extension handles. The page is the same for everybody: the server never sees or renders a key (hard rule 9).</item>
/// </list>
/// Both are self-contained (no external resource) and served with a policy that allows only their own inline style and
/// script by hash and no connection to any server.
/// </summary>
public static class ReaderConnectPages
{
    public const string AddPath = ReaderExtensionRepository.RoutePrefix + "/add";
    public const string ConnectPath = ReaderExtensionRepository.RoutePrefix + "/connect";
    /// <summary>The link the reader extension's activity answers (extension/module/AndroidManifest.xml).</summary>
    public const string ConnectLink = "autosourcarr://connect";

    private const string Style = """
        :root{color-scheme:dark light}*{box-sizing:border-box}
        body{margin:0;min-height:100vh;display:grid;place-items:center;padding:16px;background:#11151d;color:#e6e9ef;font:16px/1.45 system-ui,-apple-system,"Segoe UI",Roboto,sans-serif}
        main{width:100%;max-width:440px;display:grid;gap:14px;padding:22px;border-radius:12px;background:#1c2230;box-shadow:0 8px 30px rgba(0,0,0,.25)}
        h1{margin:0;font-size:1.35rem}p{margin:0}ol{margin:0;padding-left:1.2em;display:grid;gap:6px}
        .muted{color:#9aa4b5;font-size:.92rem}.warn{color:#f0b35a}
        a.button,button{display:block;width:100%;padding:13px 14px;border:1px solid #3a4560;border-radius:8px;background:#262e40;color:inherit;font:inherit;font-weight:600;text-align:center;text-decoration:none;cursor:pointer}
        a.primary{background:#2f81f7;border-color:#2f81f7;color:#fff}
        code,dd{overflow-wrap:anywhere;font:.9rem/1.4 ui-monospace,Consolas,monospace}
        code{display:block;padding:10px;border-radius:8px;background:#11151d;user-select:all}
        dl{margin:0;display:grid;gap:4px}dt{font-size:.85rem;color:#9aa4b5}dd{margin:0 0 6px}
        #ready{display:grid;gap:14px}[hidden]{display:none!important}
        @media (prefers-color-scheme:light){body{background:#eef1f6;color:#1b2230}main{background:#fff}.muted,dt{color:#5a6577}a.button,button{background:#f2f4f8;border-color:#c9d0dc}a.primary{background:#1f6feb;border-color:#1f6feb;color:#fff}code{background:#eef1f6}.warn{color:#9a5b00}}
        """;

    // Tries the app link once on load (many browsers only follow it after a tap: the buttons stay) and copies the address.
    private const string AddScript = """
        (function(){
        var open=document.getElementById('open'),copy=document.getElementById('copy'),repo=document.getElementById('repo');
        if(copy&&repo)copy.addEventListener('click',function(){
        var done=function(text){copy.textContent=text;setTimeout(function(){copy.textContent='Copy repository address';},2000);};
        try{navigator.clipboard.writeText(repo.textContent).then(function(){done('Copied');},function(){done('Copy failed: select the address instead');});}
        catch(e){done('Copy failed: select the address instead');}
        });
        if(open)setTimeout(function(){location.href=open.href;},400);
        })();
        """;

    // Slot, address and key come from the fragment only. Nothing is stored and nothing is sent; the fragment is taken out
    // of the address bar again. The same checks as the reader extension makes on the link. Another code opened in the
    // same tab only changes the fragment, which does not load the page again by itself: it is loaded again then, so the
    // page never shows the previous code's values.
    private const string ConnectScript = """
        (function(){
        var $=function(id){return document.getElementById(id);};
        var values=new URLSearchParams(location.hash.replace(/^#/,''));
        var slot=values.get('s')||'',address=(values.get('a')||'').trim().replace(/\/+$/,''),key=(values.get('k')||'').trim();
        try{history.replaceState(null,'',location.pathname);}catch(e){}
        window.addEventListener('hashchange',function(){if(location.hash.length>1)location.reload();});
        var valid=/^([1-9]|1[0-9]|20)$/.test(slot)&&/^https?:\/\/[^\s\/?#@]+(\/[^\s?#]*)?$/i.test(address)&&/^[A-Za-z0-9._~-]{32,256}$/.test(key);
        if(!valid){$('bad').hidden=false;return;}
        var short=key.slice(0,8)+'\u2026',shown=false;
        $('slot').textContent='Server '+slot+' ('+(slot==='1'?'AutoSourcarr':'AutoSourcarr ('+slot+')')+')';
        $('address').textContent=address;$('key').textContent=short;
        $('plain').hidden=!/^http:/i.test(address);
        $('go').href='autosourcarr://connect?s='+slot+'&a='+encodeURIComponent(address)+'&k='+encodeURIComponent(key);
        $('show').addEventListener('click',function(){shown=!shown;$('key').textContent=shown?key:short;$('show').textContent=shown?'Hide key':'Show key';});
        $('ready').hidden=false;
        })();
        """;

    private const string Shell = """
        <!doctype html>
        <html lang="en">
        <head>
        <meta charset="utf-8"/><meta name="viewport" content="width=device-width,initial-scale=1"/><meta name="robots" content="noindex"/>
        <title>{{TITLE}}</title>
        <style>{{STYLE}}</style>
        </head>
        <body>
        <main>
        {{BODY}}
        </main>
        <script>{{SCRIPT}}</script>
        </body>
        </html>
        """;

    private const string AddBody = """
        <h1>Add AutoSourcarr to Mihon</h1>
        <p class="muted">This adds this server's extension repository to the Mihon app on this phone.</p>
        <a class="button primary" id="open" href="{{MIHON}}">Open in Mihon</a>
        <a class="button" href="{{TACHIYOMI}}">Older Mihon or a fork</a>
        <p class="muted">Nothing happens? Copy the address and add it in the app under More → Settings → Browse → Extension repos.</p>
        <code id="repo">{{REPO}}</code>
        <button type="button" id="copy">Copy repository address</button>
        <p><strong>Next:</strong> then install AutoSourcarr under Browse → Extensions.</p>
        """;

    private const string AddUnavailableBody = """
        <h1>Add AutoSourcarr to Mihon</h1>
        <p class="warn">This server does not know its own address. Set AUTOSOURCARR_PUBLIC_URL to the address phones use to reach it, then open this page again.</p>
        """;

    private const string ConnectBody = """
        <h1>Connect Mihon</h1>
        <div id="ready" hidden>
        <ol>
        <li>Install AutoSourcarr under Browse → Extensions in Mihon first.</li>
        <li>Tap the button. Mihon opens a search with one result, “Connected to AutoSourcarr”: the address and the key are saved then.</li>
        </ol>
        <a class="button primary" id="go" href="#">Connect Mihon</a>
        <p class="warn" id="plain" hidden>This address is http://. The extension sends the key only over https:// or to an address in your own network.</p>
        <p class="muted">The button does nothing? Type these in Mihon under Browse → Extensions → AutoSourcarr → settings of the server below.</p>
        <dl>
        <dt>Server</dt><dd id="slot"></dd>
        <dt>Address</dt><dd id="address"></dd>
        <dt>Reader key</dt><dd id="key"></dd>
        </dl>
        <button type="button" id="show">Show key</button>
        <p class="muted">This page keeps nothing and sends nothing: the key is only in the link you opened. Close the page when you are done.</p>
        </div>
        <p class="warn" id="bad" hidden>This link is incomplete. Open AutoSourcarr, create a reader key and scan the “Connect Mihon” code again.</p>
        <noscript><p class="warn">This page needs JavaScript to read the link. Type the address and the key in the AutoSourcarr extension settings instead.</p></noscript>
        """;

    private static readonly string StyleText = Lines(Style), AddScriptText = Lines(AddScript), ConnectScriptText = Lines(ConnectScript);

    /// <summary>The policy of the "Add to Mihon" page.</summary>
    public static string AddPolicy { get; } = Policy(AddScriptText);
    /// <summary>The policy of the "Connect Mihon" page.</summary>
    public static string ConnectPolicy { get; } = Policy(ConnectScriptText);

    /// <summary>The "Connect Mihon" page: one fixed document, the same for every request.</summary>
    public static string ConnectHtml { get; } = Page("Connect Mihon – AutoSourcarr", ConnectBody, ConnectScriptText);

    /// <summary>The "Add to Mihon" page for the server at <paramref name="address"/> (see <see cref="RequestAddress"/>).</summary>
    public static string AddHtml(string address)
    {
        var repository = ReaderSetup.Address(address);
        if (repository.Length == 0) return Page("Add to Mihon – AutoSourcarr", AddUnavailableBody, AddScriptText);
        repository += ReaderExtensionRepository.RoutePrefix + "/index.min.json";
        var escaped = Uri.EscapeDataString(repository);
        return Page("Add to Mihon – AutoSourcarr", AddBody
            .Replace("{{MIHON}}", WebUtility.HtmlEncode("mihon://extension-store?url=" + escaped), StringComparison.Ordinal)
            .Replace("{{TACHIYOMI}}", WebUtility.HtmlEncode("tachiyomi://add-repo?url=" + escaped), StringComparison.Ordinal)
            .Replace("{{REPO}}", WebUtility.HtmlEncode(repository), StringComparison.Ordinal), AddScriptText);
    }

    /// <summary>
    /// The address a phone reaches this server at: AUTOSOURCARR_PUBLIC_URL when it is set (as the setup answer uses it),
    /// else the address this request came in on, through a reverse proxy's X-Forwarded-Proto/-Host when it sent them.
    /// The result only goes back to the same caller, inside the page, so a made-up header misleads nobody else.
    /// </summary>
    public static string RequestAddress(string? publicUrl, string scheme, string host, string? forwardedProto, string? forwardedHost, string? pathBase = null)
    {
        var configured = ReaderSetup.Address(publicUrl);
        if (configured.Length != 0) return configured;
        var proto = First(forwardedProto).ToLowerInvariant();
        if (proto is not ("http" or "https")) proto = scheme;
        var name = First(forwardedHost);
        if (name.Length == 0) name = host;
        return name.Length == 0 ? "" : ReaderSetup.Address(proto + "://" + name + (pathBase ?? ""));
    }

    private static string First(string? header) => (header ?? "").Split(',')[0].Trim();

    private static string Page(string title, string body, string script) => Lines(Shell)
        .Replace("{{TITLE}}", title, StringComparison.Ordinal).Replace("{{STYLE}}", StyleText, StringComparison.Ordinal)
        .Replace("{{BODY}}", Lines(body), StringComparison.Ordinal).Replace("{{SCRIPT}}", script, StringComparison.Ordinal);

    // One line-ending form on every platform, so the hashes in the policy match the served text.
    private static string Lines(string text) => text.Replace("\r\n", "\n", StringComparison.Ordinal);

    private static string Policy(string script) =>
        "default-src 'none'; style-src '" + Hash(StyleText) + "'; script-src '" + Hash(script) + "'; connect-src 'none'; img-src 'none'; "
        + "base-uri 'none'; form-action 'none'; frame-ancestors 'none'";

    private static string Hash(string text) => "sha256-" + Convert.ToBase64String(SHA256.HashData(Encoding.UTF8.GetBytes(text)));
}

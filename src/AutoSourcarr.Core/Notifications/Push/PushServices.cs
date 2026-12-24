using System.Net;
using System.Net.Sockets;
using AutoSourcarr.Core.Repair;

namespace AutoSourcarr.Core.Notifications.Push;

/// <summary>
/// 0.6.1 (audit p11b): where a push message may be sent. A subscription's address comes from a signed-in user's
/// browser, and the server then posts to it, so it is held to the browser vendors' push services by name, and the
/// connection itself only goes to a public address (the name is resolved once and the checked address is the one
/// connected to, so a name that points into the LAN, or is re-pointed between check and send, reaches nothing).
/// The other notification channels (Discord, webhook, email) do NOT use this: their address is typed by the owner
/// under Connections, and a LAN target (ntfy, Gotify, Home Assistant, a local mail relay) is a normal choice there.
/// </summary>
public static class PushServices
{
    /// <summary>
    /// The push services of the browsers, compared with the address's host in its ASCII (IDN) form, lower case,
    /// without a trailing dot, on the default https port only. An entry that starts with a dot matches any name ending
    /// in it (always on a label boundary); the others match exactly. Checked on 2026-12-25:
    /// Chrome, and browsers built on it, on Android and desktop: fcm.googleapis.com (developer.chrome.com/blog/web-push-interop-wins);
    /// Firefox: updates.push.services.mozilla.com (mozilla-services.github.io/autopush-rs, "production");
    /// Edge (Windows Notification Service): *.notify.windows.com (learn.microsoft.com, WNS "firewall-allowlist-config",
    /// the names a cloud service talks to; that page does not name Edge itself);
    /// Safari on iOS, iPadOS and macOS: web.push.apple.com and *.push.apple.com (Apple's "Sending web push
    /// notifications in web apps and browsers"; that page could not be read on the day, so this entry is from the
    /// builder's knowledge of it).
    /// There is no setting to add a host: a new browser service needs a release.
    /// </summary>
    public static readonly IReadOnlyList<string> Hosts =
        ["fcm.googleapis.com", "updates.push.services.mozilla.com", "web.push.apple.com", ".push.apple.com", ".notify.windows.com"];

    public const string NotAPushService = "The push address must be at a browser's push service (Chrome, Firefox, Edge or Safari).";

    public static bool IsPushHost(string host)
    {
        host = host.TrimEnd('.').ToLowerInvariant();
        return host.Length > 0 && Hosts.Any(entry => entry[0] == '.' ? host.Length > entry.Length && host.EndsWith(entry, StringComparison.Ordinal) : host == entry);
    }

    /// <summary>What is wrong with a push address, or null: a full https address on port 443 at one of <see cref="Hosts"/>, without a sign-in part or fragment.</summary>
    public static string? Problem(string endpoint)
    {
        if (endpoint.Length is 0 or > PushSubscriptions.MaxEndpointLength || endpoint.Any(c => c < 33 || c == 127 || c == '\\')
            || !Uri.TryCreate(endpoint, UriKind.Absolute, out var url) || url.Scheme != Uri.UriSchemeHttps)
            return "The push address must be a full https:// address.";
        if (url.UserInfo.Length > 0 || url.Fragment.Length > 0 || url.Port != 443 || url.HostNameType != UriHostNameType.Dns || !IsPushHost(url.IdnHost)) return NotAPushService;
        return null;
    }

    /// <summary>An address a push message may be connected to: a public one. Loopback, private, link-local, carrier NAT,
    /// unique-local, unspecified, multicast and reserved ranges are refused, also written as IPv4 inside IPv6. The
    /// rule is the code base's one address filter (<see cref="RawCodeRules.IsGlobalAddress"/>).</summary>
    public static bool IsPublicAddress(IPAddress address) => RawCodeRules.IsGlobalAddress(address);

    /// <summary>
    /// The handler of every push send, a new one per send. No redirect, no cookie, no credential, no proxy (so no
    /// proxy credential and no proxy that resolves the name itself), short timeouts, small answers. The connection
    /// is made here: the name must still be the address's own push host on port 443, it is resolved once, every
    /// address it has must be public, and the socket connects to one of those checked addresses.
    /// </summary>
    /// <param name="resolve">The name lookup (tests); DNS when null.</param>
    public static SocketsHttpHandler Handler(Func<string, CancellationToken, Task<IPAddress[]>>? resolve = null) => new()
    {
        AllowAutoRedirect = false, UseCookies = false, UseProxy = false, Credentials = null, DefaultProxyCredentials = null, PreAuthenticate = false,
        AutomaticDecompression = DecompressionMethods.None, MaxResponseHeadersLength = 16, MaxConnectionsPerServer = 2,
        ConnectTimeout = TimeSpan.FromSeconds(10), ResponseDrainTimeout = TimeSpan.FromSeconds(2), MaxResponseDrainSize = 8192,
        PooledConnectionLifetime = TimeSpan.Zero,
        ConnectCallback = async (context, token) =>
        {
            var url = context.InitialRequestMessage.RequestUri;
            if (url is null || Problem(url.OriginalString) is not null || context.DnsEndPoint.Port != 443 || !context.DnsEndPoint.Host.Equals(url.IdnHost, StringComparison.OrdinalIgnoreCase))
                throw new IOException("The push address is not at a browser's push service.");
            var addresses = resolve is null ? await Dns.GetHostAddressesAsync(context.DnsEndPoint.Host, token).ConfigureAwait(false)
                : await resolve(context.DnsEndPoint.Host, token).ConfigureAwait(false);
            if (addresses.Length is 0 or > 64 || addresses.Any(address => !IsPublicAddress(address)))
                throw new IOException("The push service's name does not lead to public addresses only; nothing was sent.");
            Exception? last = null;
            foreach (var address in addresses)
            {
                token.ThrowIfCancellationRequested();
                var socket = new Socket(address.AddressFamily, SocketType.Stream, ProtocolType.Tcp) { NoDelay = true };
                try { await socket.ConnectAsync(new IPEndPoint(address, 443), token).ConfigureAwait(false); return new NetworkStream(socket, ownsSocket: true); }
                catch (Exception error) when (error is SocketException or OperationCanceledException) { socket.Dispose(); last = error; if (token.IsCancellationRequested) throw; }
            }
            throw new IOException("The push service did not accept a connection.", last);
        },
    };
}

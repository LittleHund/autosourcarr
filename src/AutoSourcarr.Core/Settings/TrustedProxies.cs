using System.Net;
using System.Net.NetworkInformation;
using System.Net.Sockets;

namespace AutoSourcarr.Core.Settings;

/// <summary>
/// Phase 13 audit fix (AUTH-1, external sign-in): who may send identity and forwarding headers. Only peers listed in
/// AUTH_TRUSTED_PROXIES count; an empty list trusts nobody. Loopback and the container's own interface addresses never
/// count, even when a listed subnet contains them, because the source host JVM (extension code) lives in this container
/// and would otherwise sign in as the owner by sending Remote-User. 0.4.5 used these headers only to pick UI preferences
/// (access was the admin token behind Authelia), so this list is new for owners who sign in through Authelia.
/// </summary>
public static class TrustedProxies
{
    public const string MissingMessage = "External sign-in needs AUTH_TRUSTED_PROXIES set to your reverse proxy's address "
        + "(the Authelia or Nginx Proxy Manager container's own IP, for example 172.18.0.3; a whole network such as 172.18.0.0/16 "
        + "trusts every container on it to say who is signed in; the word gateway stands for the container's default gateway, see the setting's description). "
        + "Until then nobody can sign in through the proxy; the admin token and API keys still work.";
    /// <summary>0.6.0: what a visitor who is not signed in reads; it names the setting and none of its entries.</summary>
    public const string PublicMessage = "External sign-in is not working on this server: its AUTH_TRUSTED_PROXIES setting needs attention. "
        + "An administrator finds the detail on the Status page (the admin token and API keys still work).";
    /// <summary>0.6.0: the entry that stands for the container's default-route gateway.</summary>
    public const string GatewayKeyword = "gateway";
    /// <summary>0.6.0: what trusting the gateway means, said the same way wherever the keyword is explained.</summary>
    public const string GatewayHint = "With Docker's default bridge network the gateway is the address every request from outside the Docker network "
        + "appears to come from (published ports, the Docker host itself). So gateway is right when your reverse proxy runs on the Docker host or reaches "
        + "the app through its published port, and wrong when anyone you do not trust can reach the published port directly: they could send the "
        + "identity header themselves and sign in as anyone. That includes an installed extension, which runs inside this container and can reach "
        + "the published port through the gateway: trust the gateway only with extensions you trust, or set AUTH_PROXY_SECRET and make your proxy send it "
        + "(header X-AutoSourcarr-Proxy-Secret), which closes this weakness: an extension does not know the secret. With host networking the gateway is your router: do not use the keyword there.";
    public const string GatewayUnknownMessage = "AUTH_TRUSTED_PROXIES says gateway, but this system's default gateway could not be read "
        + "(/proc/net/route, Linux only), so the word matches nothing. Enter the reverse proxy's address instead.";
    /// <summary>0.6.0: the fixed header a trusted proxy sends AUTH_PROXY_SECRET in. Its value is never logged or answered.</summary>
    public const string SecretHeader = "X-AutoSourcarr-Proxy-Secret";
    private static readonly Lock Gate = new();
    private static readonly Lazy<IPAddress?> GatewayOnce = new(ReadGateway);

    /// <summary>0.6.0: the default gateway, read once at start (null: not Linux, no default route, or unreadable).</summary>
    public static Func<IPAddress?> Gateway { get; set; } = () => GatewayOnce.Value;
    private static (DateTime At, HashSet<IPAddress> Addresses) _own = (DateTime.MinValue, []);

    /// <summary>The container's own interface addresses (refreshed every minute), plus loopback.</summary>
    public static Func<IReadOnlySet<IPAddress>> OwnAddresses { get; set; } = ReadOwnAddresses;

    public static bool Trusted(IPAddress? remote, string configured)
    {
        if (remote is null) return false; // no network peer to check: never a proxy
        remote = Normalize(remote);
        if (IPAddress.IsLoopback(remote) || OwnAddresses().Contains(remote)) return false;
        foreach (var entry in Entries(configured))
        {
            // 0.6.0: the keyword matches the resolved gateway only, and nothing when it could not be read.
            if (IsGateway(entry)) { if (Gateway() is { } gateway && Normalize(gateway).Equals(remote)) return true; continue; }
            if (IPNetwork.TryParse(entry, out var network) && network.Contains(remote)) return true;
            if (IPAddress.TryParse(entry, out var single) && Normalize(single).Equals(remote)) return true;
        }
        return false;
    }

    /// <summary>What is wrong with a configured list (empty when it is usable). Loopback and own addresses are refused.</summary>
    public static IReadOnlyList<string> Problems(string configured, bool external)
    {
        var problems = new List<string>();
        var entries = Entries(configured).ToArray();
        if (entries.Length == 0)
        {
            if (external) problems.Add(MissingMessage);
            return problems;
        }
        var own = OwnAddresses();
        foreach (var entry in entries)
        {
            if (IsGateway(entry)) { if (Gateway() is null) problems.Add(GatewayUnknownMessage); }
            else if (IPAddress.TryParse(entry, out var single))
            {
                single = Normalize(single);
                if (IPAddress.IsLoopback(single)) problems.Add("AUTH_TRUSTED_PROXIES must not list loopback (" + entry + "): the source host runs on this machine. List your reverse proxy's address.");
                else if (own.Contains(single)) problems.Add("AUTH_TRUSTED_PROXIES must not list this container's own address (" + entry + "): the source host runs here. List your reverse proxy's address.");
                else if (single.Equals(IPAddress.Any) || single.Equals(IPAddress.IPv6Any)) problems.Add("AUTH_TRUSTED_PROXIES entry " + entry + " is not an address.");
            }
            else if (IPNetwork.TryParse(entry, out var network))
            {
                if (network.Contains(IPAddress.Loopback) || network.Contains(IPAddress.IPv6Loopback))
                    problems.Add("AUTH_TRUSTED_PROXIES must not include loopback (" + entry + "): the source host runs on this machine.");
                else if (network.PrefixLength == 0) problems.Add("AUTH_TRUSTED_PROXIES entry " + entry + " would trust every address.");
            }
            else problems.Add("AUTH_TRUSTED_PROXIES entry " + entry + " is not an IP address, a CIDR range or the word gateway.");
        }
        return problems;
    }

    /// <summary>0.6.0: "gateway = 172.18.0.1" for a list that uses the keyword (admins only: Status and the sign-in status), else null.</summary>
    public static string? GatewayNote(string configured) => !Entries(configured).Any(IsGateway) ? null
        : Gateway() is { } gateway ? GatewayKeyword + " = " + Normalize(gateway) : GatewayKeyword + " = unknown (matches nothing)";

    /// <summary>
    /// 0.6.0: the gateway of the default route in /proc/net/route contents. Columns: Iface Destination Gateway Flags RefCnt Use
    /// Metric Mask ...; addresses are 8 hex digits in the machine's byte order (little-endian on every platform the image
    /// runs on). The default route has destination and mask 0 and the flags up (1) and gateway (2); the lowest metric wins.
    /// Lines that do not parse are skipped; no usable default route gives null (the keyword then matches nothing).
    /// </summary>
    public static IPAddress? ParseDefaultGateway(string? routeTable)
    {
        (IPAddress Address, long Metric)? best = null;
        foreach (var line in (routeTable ?? "").Split('\n'))
        {
            var fields = line.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries);
            if (fields.Length < 8 || fields[1] != "00000000" || fields[7] != "00000000" || fields[2].Length != 8) continue;
            if (!uint.TryParse(fields[2], System.Globalization.NumberStyles.AllowHexSpecifier, System.Globalization.CultureInfo.InvariantCulture, out var raw) || raw == 0
                || !int.TryParse(fields[3], System.Globalization.NumberStyles.AllowHexSpecifier, System.Globalization.CultureInfo.InvariantCulture, out var flags) || (flags & 3) != 3
                || !long.TryParse(fields[6], System.Globalization.NumberStyles.None, System.Globalization.CultureInfo.InvariantCulture, out var metric)) continue;
            var address = new IPAddress([(byte)raw, (byte)(raw >> 8), (byte)(raw >> 16), (byte)(raw >> 24)]);
            if (IPAddress.IsLoopback(address)) continue;
            if (best is null || metric < best.Value.Metric) best = (address, metric);
        }
        return best?.Address;
    }

    private static IPAddress? ReadGateway()
    {
        if (!OperatingSystem.IsLinux()) return null;
        try { return ParseDefaultGateway(File.ReadAllText("/proc/net/route")); }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException) { _ = error; return null; }
    }

    /// <summary>
    /// 0.6.0 (AUTH_LOCAL_NETWORKS): whether an address is in a comma-separated list of addresses and CIDR ranges. An empty
    /// list means every address; a list with entries never matches a request without a network peer, and an entry that
    /// does not parse matches nothing (it is reported by <see cref="NetworkProblems"/>).
    /// </summary>
    public static bool InNetworks(IPAddress? remote, string configured)
    {
        var entries = Entries(configured).ToArray();
        if (entries.Length == 0) return true;
        if (remote is null) return false;
        remote = Normalize(remote);
        foreach (var entry in entries)
        {
            if (IPNetwork.TryParse(entry, out var network) && network.Contains(remote)) return true;
            if (IPAddress.TryParse(entry, out var single) && Normalize(single).Equals(remote)) return true;
        }
        return false;
    }

    public static IReadOnlyList<string> NetworkProblems(string configured, string key) =>
        Entries(configured).Where(entry => !IPAddress.TryParse(entry, out _) && !IPNetwork.TryParse(entry, out _))
            .Select(entry => key + " entry " + entry + " is not an IP address or CIDR range.").ToArray();

    private static bool IsGateway(string entry) => string.Equals(entry, GatewayKeyword, StringComparison.OrdinalIgnoreCase);

    private static IEnumerable<string> Entries(string configured) =>
        (configured ?? "").Split(',', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries);

    private static IPAddress Normalize(IPAddress address) => address.IsIPv4MappedToIPv6 ? address.MapToIPv4() : address;

    private static IReadOnlySet<IPAddress> ReadOwnAddresses()
    {
        lock (Gate)
        {
            if (DateTime.UtcNow - _own.At < TimeSpan.FromMinutes(1)) return _own.Addresses;
            var addresses = new HashSet<IPAddress> { IPAddress.Loopback, IPAddress.IPv6Loopback };
            try
            {
                foreach (var adapter in NetworkInterface.GetAllNetworkInterfaces())
                    foreach (var unicast in adapter.GetIPProperties().UnicastAddresses)
                        if (unicast.Address.AddressFamily is AddressFamily.InterNetwork or AddressFamily.InterNetworkV6)
                            addresses.Add(Normalize(unicast.Address));
            }
            catch (Exception error) when (error is NetworkInformationException or PlatformNotSupportedException) { _ = error; }
            _own = (DateTime.UtcNow, addresses);
            return addresses;
        }
    }
}

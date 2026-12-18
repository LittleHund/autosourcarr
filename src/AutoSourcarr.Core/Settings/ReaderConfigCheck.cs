using System.Text.RegularExpressions;

namespace AutoSourcarr.Core.Settings;

public sealed record ReaderConfigIssue(string Key, int Code, string Message);

public sealed record ReaderConfigResult(bool Ready, int ExitCode, IReadOnlyList<ReaderConfigIssue> Errors, IReadOnlyList<ReaderConfigIssue> Warnings);

/// <summary>0.6.0: what a phone needs to read from this server (see <see cref="ReaderConfigCheck.Access"/>).</summary>
public sealed record ReaderAccessResult(bool Ready, bool HasKey, string Address, bool AddressUsable, IReadOnlyList<ReaderConfigIssue> Problems, IReadOnlyList<string> Notes);

/// <summary>
/// Reader address and key checks shown by the setup wizard (port of extension/reader_build_config.py).
/// Same codes and messages, so the wizard and the reader build agree. Values are read, never returned.
/// </summary>
public static partial class ReaderConfigCheck
{
    public const string Token = "AUTOSOURCARR_READER_API_TOKEN";
    public const string Internal = "AUTOSOURCARR_INTERNAL_URL";
    public const string Public = "AUTOSOURCARR_PUBLIC_URL";
    public static IReadOnlyList<string> Keys { get; } = [Internal, Public, Token];

    /// <param name="readerKeys">0.5.1: a live reader key exists (System, Keys); it replaces the shared reader token.</param>
    public static ReaderConfigResult Evaluate(IReadOnlyDictionary<string, string?> values, bool allowInsecure = false, bool allowDocker = false,
        bool readerKeys = false)
    {
        var errors = new List<ReaderConfigIssue>();
        var warnings = new List<ReaderConfigIssue>();
        var token = values.GetValueOrDefault(Token) ?? "";
        if (token.Length == 0)
        {
            if (!readerKeys) errors.Add(new(Token, 12, "No reader key yet: create one per phone under System, Keys (the prebuilt extension needs no build). Until then Mihon cannot read from this server."));
        }
        else if (!TokenPattern().IsMatch(token))
            errors.Add(new(Token, 13, "Reader API key must contain 32–256 letters, digits, dots, underscores, tildes or hyphens."));

        var internalUrl = values.GetValueOrDefault(Internal) is { Length: > 0 } configured ? configured : "http://autosourcarr:8282";
        var publicUrl = values.GetValueOrDefault(Public) is { Length: > 0 } outside ? outside : internalUrl;
        var parsed = new Dictionary<string, Uri>(StringComparer.Ordinal);
        foreach (var (key, value) in new[] { (Internal, internalUrl), (Public, publicUrl) })
        {
            if (Parse(value) is { } url) parsed[key] = url;
            else errors.Add(new(key, 14, "Use a literal HTTP(S) reader base address with a valid host/port and no credentials, interpolation, query, fragment, quotes or whitespace."));
        }
        if (parsed.TryGetValue(Public, out var reader))
        {
            if (reader.Scheme != "https" && !allowInsecure)
                errors.Add(new(Public, 14, "Android reader address must use HTTPS to protect its Reader API key."));
            else if (DockerOnly(reader.Host) && !allowDocker)
                errors.Add(new(Public, 11, "Android reader address uses a Docker-only service name. Set the public HTTPS address of this instance."));
        }
        if (parsed.TryGetValue(Internal, out var inside) && DockerOnly(inside.Host) && !inside.IsDefaultPort && inside.Port != 8282)
            warnings.Add(new(Internal, 0, "The Suwayomi reader address uses a Docker service with a port other than 8282. Use the container listener port unless you deliberately changed it, then rebuild and reinstall the JAR."));
        return new(errors.Count == 0, errors.Count == 0 ? 0 : errors[0].Code, errors, warnings);
    }

    /// <summary>
    /// 0.6.0: the Status page's reader check. Nothing is built any more, so this only asks what a phone needs: a reader
    /// key (or the older shared token) and an address the phone can reach. Plain HTTP and LAN addresses are fine (a note,
    /// never a problem); an address is a problem only when no phone can use it (this container's own 127.0.0.1/localhost,
    /// a Docker-only service name, or not an address), and only once a key exists, so an install without phones is not nagged.
    /// </summary>
    public static ReaderAccessResult Access(string? publicUrl, string? token, bool readerKeys)
    {
        var problems = new List<ReaderConfigIssue>();
        var notes = new List<string>();
        var hasKey = readerKeys || TokenPattern().IsMatch(token ?? "");
        if (!hasKey)
            problems.Add(new(Token, 12, "No reader key yet. Create one for each phone under Settings → Security → Keys. Until then Mihon cannot read from this server."));
        var address = (publicUrl ?? "").Trim().TrimEnd('/');
        var url = Parse(address);
        var usable = url is not null && !url.IsLoopback && !url.Host.Equals("localhost", StringComparison.OrdinalIgnoreCase) && !DockerOnly(url.Host);
        if (!usable && hasKey)
            problems.Add(new(Public, 11, address.Length == 0 ? "No reader address is set. Set AUTOSOURCARR_PUBLIC_URL to the address phones use to reach this server."
                : url is null ? "The reader address (AUTOSOURCARR_PUBLIC_URL) is not a plain http(s) address."
                : "A phone cannot reach the reader address " + address + " (it only works inside this server). Set AUTOSOURCARR_PUBLIC_URL to the address phones use, for example http://192.168.1.10:8282."));
        else if (usable && url!.Scheme == "http")
            notes.Add("The reader address uses plain HTTP: fine on your home network; use HTTPS if phones reach it over the internet.");
        return new(problems.Count == 0, hasKey, address, usable, problems, notes);
    }

    private static bool DockerOnly(string host) => host.ToLowerInvariant() is "autosourcarr" or "private-autosourcarr";

    private static Uri? Parse(string value)
    {
        if (value.Length > 4096 || !(value.StartsWith("http://", StringComparison.Ordinal) || value.StartsWith("https://", StringComparison.Ordinal))
            || value.Any(c => char.IsWhiteSpace(c) || c < ' ' || "\\\"$`@?#".Contains(c, StringComparison.Ordinal)))
            return null;
        return Uri.TryCreate(value, UriKind.Absolute, out var url) && url.Host.Length > 0 && url.UserInfo.Length == 0
            && url.Query.Length == 0 && url.Fragment.Length == 0 && url.Port is >= 1 and <= 65535 ? url : null;
    }

    [GeneratedRegex(@"\A[A-Za-z0-9._~-]{32,256}\z", RegexOptions.CultureInvariant)]
    private static partial Regex TokenPattern();
}

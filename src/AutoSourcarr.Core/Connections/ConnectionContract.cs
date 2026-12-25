using System.Text.Json.Nodes;

namespace AutoSourcarr.Core.Connections;

/// <summary>Kind of a connection setting; <see cref="Secret"/> values are encrypted in config.json and never returned (CON-5).</summary>
public enum ConnectionFieldKind { Text, Url, Secret, Integer, Boolean }

/// <summary>One setting of a connection type (shown in the Connections menu, CON-1).</summary>
/// <param name="Destination">0.6.1: this field decides where the saved secrets are sent although it is not a Url (a mail
/// server's host, port and security mode). Changing it drops every saved secret the request did not send again.</param>
/// <param name="Address">0.6.1 (audit s40): a Secret field whose value is an address that is itself the credential (a webhook
/// of ntfy, Gotify or Home Assistant carries its topic, token or id in the address). It is stored, listed, exported and
/// redacted as a secret, checked like a Url, and any change of it (scheme, host, port, path or query) drops every other
/// saved secret the request did not send again.</param>
public sealed record ConnectionField(string Key, string Label, ConnectionFieldKind Kind, bool Required, string? Default = null, string? Help = null, bool Destination = false, bool Address = false);

/// <summary>A saved connection: its type, id, label, enabled switch and setting values (secrets already decrypted).</summary>
public sealed record ConnectionConfig(string Id, string Type, string Label, bool Enabled, IReadOnlyDictionary<string, string> Values)
{
    public string Value(string key, string fallback = "") => Values.TryGetValue(key, out var value) && value.Length > 0 ? value : fallback;
}

/// <summary>Result of the Connections menu's "Test" button: ok, a short plain message and optional details (version, account, limits).</summary>
public sealed record ConnectionTestResult(bool Ok, string Message, JsonObject? Details = null)
{
    public static ConnectionTestResult Pass(string message, JsonObject? details = null) => new(true, message, details);
    public static ConnectionTestResult Fail(string message, JsonObject? details = null) => new(false, message, details);
}

/// <summary>
/// One external service type (CON-1): FlareSolverr-compatible solvers, metadata providers, Komf, MalwareBazaar,
/// Suwayomi. Types are registered in <see cref="ConnectionTypes"/>; the store and routes are generic over them.
/// <see cref="TestAsync"/> must not change anything on the remote side, must honour cancellation and must be bounded
/// (the caller also applies a deadline). <paramref name="http"/> is a handler the caller owns (tests pass a stub).
/// </summary>
public interface IConnectionType
{
    /// <summary>
    /// 0.6.1: true for a service that is in use without the owner adding it (AniList, MangaUpdates, MangaDex). While no
    /// connection of the type is saved, the store lists and uses one enabled connection <c>default-&lt;type&gt;</c> with
    /// the field defaults; switching it off or editing it saves it. Every other type is off until a connection is added.
    /// </summary>
    bool OnByDefault => false;

    /// <summary>Stable id in config.json, lowercase, e.g. "flaresolverr", "anilist".</summary>
    string Type { get; }
    string Label { get; }
    /// <summary>What the connection is for, one sentence for the menu.</summary>
    string Purpose { get; }
    /// <summary>Whether more than one connection of this type may exist (solvers: yes; Suwayomi main library: no).</summary>
    bool Multiple { get; }
    IReadOnlyList<ConnectionField> Fields { get; }
    Task<ConnectionTestResult> TestAsync(ConnectionConfig connection, HttpMessageHandler http, CancellationToken cancellationToken);
}

/// <summary>
/// 0.6.1 (audit s41): the fields of every connection type this build ships, for code that handles saved connections
/// without the running store (a restore merges config.json before anything starts). A connection's destination (where
/// its secrets are sent) and its other secrets are one unit: see <see cref="IsDestination"/> and <see cref="IsAddress"/>.
/// </summary>
public static class ShippedConnectionTypes
{
    private static readonly Lazy<IReadOnlyDictionary<string, IReadOnlyList<ConnectionField>>> ByType = new(() =>
        Types.SolverConnectionType.All.Concat(Types.IntegrationConnectionTypes.All).ToDictionary(type => type.Type, type => type.Fields, StringComparer.Ordinal));

    /// <summary>The fields of a shipped type, or null for a type this build does not know (a newer version's).</summary>
    public static IReadOnlyList<ConnectionField>? Fields(string? type) => type is not null && ByType.Value.TryGetValue(type, out var fields) ? fields : null;

    /// <summary>A plain field that decides where the secrets go: an address, or a mail server's host, port and security.</summary>
    public static bool IsDestination(ConnectionField field) => field.Kind == ConnectionFieldKind.Url || field.Destination;

    /// <summary>A secret that is itself the destination (a webhook address).</summary>
    public static bool IsAddress(ConnectionField field) => field.Kind == ConnectionFieldKind.Secret && field.Address;
}

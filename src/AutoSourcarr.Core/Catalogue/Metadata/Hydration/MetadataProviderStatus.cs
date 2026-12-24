using System.Text.Json.Nodes;
using AutoSourcarr.Core.Connections.Types;
using AutoSourcarr.Core.Settings;

namespace AutoSourcarr.Core.Catalogue.Metadata.Hydration;

/// <summary>
/// identity_provider_status (metadata_catalog.provider_status): every known metadata provider with its label, identity
/// scope (work or edition), priority, whether it is configured (0.6.1: switched on in Connections; Comic Vine: named in METADATA_IDENTITY_PROVIDERS) and
/// whether a client is actually in use, plus the provider's last rate-limit view. Comic Vine is listed but has no client
/// in this version (0.6.0: MyAnimeList, Kitsu, MangaBaka and Bangumi have one).
/// </summary>
public static class MetadataProviderStatus
{
    private static readonly (string Key, string Label, string Scope, int Priority, bool NeedsKey)[] Specs =
    [
        ("mangadex", "MangaDex", "edition", 10, false), ("anilist", "AniList", "work", 20, false), ("mangaupdates", "MangaUpdates", "edition", 30, false),
        ("kitsu", "Kitsu", "work", 40, false), ("myanimelist", "MyAnimeList (Jikan)", "work", 50, false), ("comicvine", "Comic Vine", "edition", 60, true),
        ("mangabaka", "MangaBaka", "work", 70, false), ("bangumi", "Bangumi", "work", 80, false), // 0.6.0: META-8
    ];

    /// <param name="clients">The clients in use (MetadataProviderSet.Current()).</param>
    /// <param name="switchedOn">MetadataProviderSet.SwitchedOn: also names a provider whose connection cannot be used; null = the clients' providers.</param>
    public static JsonArray Status(AutoSourcarrSettings settings, IReadOnlyList<IMetadataProviderClient> clients, IReadOnlySet<string>? switchedOn = null)
    {
        ArgumentNullException.ThrowIfNull(settings); ArgumentNullException.ThrowIfNull(clients);
        var listed = (settings.MetadataIdentityProviders ?? "").Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
            .Select(name => name.ToLowerInvariant()).ToHashSet(StringComparer.Ordinal);
        var items = new JsonArray();
        foreach (var (key, label, scope, priority, needsKey) in Specs)
        {
            var client = clients.FirstOrDefault(item => item.Provider == key);
            // 0.6.1: the setting switches no provider on; it only still names Comic Vine, which has no connection type.
            var configured = client is not null || switchedOn?.Contains(key) == true || (key == "comicvine" && listed.Contains(key));
            var available = settings.MetadataIdentityEnabled && client is not null;
            var reason = available ? ""
                : !configured ? "disabled"
                : !settings.MetadataIdentityEnabled ? "metadata identity is off (METADATA_IDENTITY_ENABLED)"
                : needsKey && settings.ComicvineApiKey.Trim().Length == 0 ? "API key required"
                : client is not null ? ""
                // 0.6.0: only Comic Vine has no client; any other provider without one has a connection that cannot be used.
                : key == "comicvine" ? "not available in this version" : "not in use; check its connection";
            items.Add(new JsonObject
            {
                ["key"] = key, ["name"] = label, ["identity_scope"] = scope, ["priority"] = priority, ["configured"] = configured,
                ["available"] = available, ["reason"] = reason, ["rate"] = client?.RateStatus.ToJson(),
            });
        }
        return items;
    }
}

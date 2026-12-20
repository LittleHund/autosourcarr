using System.Globalization;
using System.Text.Json.Nodes;

namespace AutoSourcarr.Core.Connections.Types;

/// <summary>
/// 0.6.0: MyAnimeList through the public Jikan REST API v4 (https://api.jikan.moe/v4, no key, read-only): GET /manga
/// (q, limit, sfw) and GET /manga/{id}. Jikan allows 3 requests per second and 60 per minute; one shared bucket of
/// 3 requests per 3 seconds per host keeps both (a burst of 3, then one per second). The stored provider key is
/// "myanimelist": the ids are MyAnimeList's, the same ids AniList (idMal) and MangaDex (links.mal) publish.
/// Jikan publishes no ids of other providers.
/// </summary>
public sealed class JikanClient : IMetadataProviderClient
{
    public static readonly Uri DefaultBaseUri = new("https://api.jikan.moe/v4/");
    private static readonly string[] AdultGenres = ["hentai", "erotica"];
    private readonly MetadataHttp _http;
    private readonly MetadataClientOptions _options;
    private readonly Uri _base;

    public JikanClient(HttpMessageHandler handler, MetadataClientOptions? options = null)
    {
        _options = (options ?? new MetadataClientOptions()) with { Token = "" }; // Jikan has no sign-in; nothing secret is ever sent.
        _base = MetadataUri.Root(_options.BaseUri ?? DefaultBaseUri);
        _http = new MetadataHttp(Provider, handler, _options, _options.Limiter ?? SharedLimiter(_base));
    }

    /// <summary>The per-process limiter for a Jikan host: 3 requests per 3 seconds (within 3 per second and 60 per minute).</summary>
    public static TokenBucketLimiter SharedLimiter(Uri endpoint) => TokenBucketLimiter.ForKey("jikan|" + endpoint.Authority, 3, TimeSpan.FromSeconds(3));

    public string Provider => "myanimelist";
    public MetadataRateStatus RateStatus => _http.RateStatus;

    public async Task<IReadOnlyList<MetadataCandidate>> SearchAsync(string title, int limit = 6, CancellationToken cancellationToken = default)
    {
        var query = string.Join(' ', (title ?? "").Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries));
        if (query.Length == 0) return [];
        var uri = new Uri(_base, "manga?q=" + Uri.EscapeDataString(query) + "&limit=" + Math.Clamp(limit, 1, 25).ToString(CultureInfo.InvariantCulture)
            + (_options.IncludeAdult ? "" : "&sfw=true"));
        var answer = await _http.SendAsync(() => new HttpRequestMessage(HttpMethod.Get, uri), cancellationToken).ConfigureAwait(false);
        if (answer is not JsonObject root || root["data"] is not JsonArray rows) throw new MetadataProviderException(Provider, "search answer has no data list");
        return rows.OfType<JsonObject>().Select(Map).Where(candidate => candidate.ExternalId.Length > 0 && (_options.IncludeAdult || !candidate.Adult)).ToList();
    }

    public async Task<MetadataCandidate?> GetAsync(string id, CancellationToken cancellationToken = default)
    {
        if (!long.TryParse(id, NumberStyles.None, CultureInfo.InvariantCulture, out var number) || number <= 0)
            throw new ArgumentException("A MyAnimeList id is a positive number.", nameof(id));
        var uri = new Uri(_base, "manga/" + number.ToString(CultureInfo.InvariantCulture));
        var answer = await _http.SendAsync(() => new HttpRequestMessage(HttpMethod.Get, uri), cancellationToken, notFoundIsNull: true).ConfigureAwait(false);
        if (answer is null) return null;
        return answer is JsonObject root && root["data"] is JsonObject row ? Map(row) : throw new MetadataProviderException(Provider, "manga answer has no data object");
    }

    /// <summary>0.6.0: the language MyAnimeList names for a titles[] row; "" for Default and Synonym, which carry none.</summary>
    private static string TitleLanguage(string type) => type switch
    {
        "Japanese" => "ja", "English" => "en", "Korean" => "ko", "Chinese" => "zh", "German" => "de", "French" => "fr", "Spanish" => "es",
        "Italian" => "it", "Portuguese" => "pt", "Russian" => "ru", _ => "",
    };

    private MetadataCandidate Map(JsonObject row)
    {
        var primary = MetadataText.FirstText(JsonRead.Text(row["title_english"]), JsonRead.Text(row["title"]), JsonRead.Text(row["title_japanese"]));
        var values = new List<(string?, string, string)>
        {
            (JsonRead.Text(row["title_english"]), "en", "primary"), (JsonRead.Text(row["title"]), "", "romanized"), (JsonRead.Text(row["title_japanese"]), "ja", "native"),
        };
        // titles[]: type is Default, Synonym, Japanese, English or another language name.
        foreach (var item in JsonRead.Objects(row["titles"]))
            values.Add((JsonRead.Text(item["title"]), TitleLanguage(JsonRead.Text(item["type"])), JsonRead.Text(item["type"]) switch { "Default" => "romanized", "Japanese" => "native", "English" => "primary", _ => "alias" }));
        values.AddRange(JsonRead.Strings(row["title_synonyms"]).Select(alias => ((string?)alias, "", "alias")));
        var genres = new[] { "genres", "themes", "demographics", "explicit_genres" }.SelectMany(key => JsonRead.Objects(row[key])).Select(item => JsonRead.Text(item["name"])).ToList();
        var published = row["published"] as JsonObject ?? [];
        var images = row["images"] as JsonObject ?? [];
        var jpg = images["jpg"] as JsonObject ?? []; var webp = images["webp"] as JsonObject ?? [];
        var id = JsonRead.Text(row["mal_id"]);
        return new MetadataCandidate
        {
            Provider = Provider,
            ExternalId = id,
            Url = MetadataText.FirstText(JsonRead.Text(row["url"]), id.Length > 0 ? "https://myanimelist.net/manga/" + id : ""),
            Title = primary,
            Titles = MetadataText.TitleRows(primary, values),
            Description = MetadataText.Plain(JsonRead.Text(row["synopsis"])),
            CoverUrl = MetadataText.FirstText(JsonRead.Text(jpg["large_image_url"]), JsonRead.Text(jpg["image_url"]), JsonRead.Text(webp["large_image_url"]), JsonRead.Text(webp["image_url"])),
            Status = MetadataText.Status(JsonRead.Text(row["status"])),
            // MyAnimeList writes people as "Family, Given"; the app compares names as "Given Family". The role is not in this list.
            Authors = MetadataText.Unique(JsonRead.Objects(row["authors"]).Select(person => MetadataText.GivenFirst(JsonRead.Text(person["name"])))),
            Genres = MetadataText.Unique(genres),
            MediaType = JsonRead.Text(row["type"]).ToLowerInvariant(),
            Year = MetadataText.Year(((published["prop"] as JsonObject)?["from"] as JsonObject)?["year"]) ?? MetadataText.Year(published["from"]),
            Adult = JsonRead.Objects(row["explicit_genres"]).Any() || genres.Any(name => AdultGenres.Contains(name.ToLowerInvariant())),
            Raw = (JsonObject)row.DeepClone(),
        };
    }

    public void Dispose() => _http.Dispose();
}

/// <summary>0.6.0: URL helpers shared by the REST metadata clients.</summary>
internal static class MetadataUri
{
    /// <summary>The base with a trailing slash, so relative paths append to it.</summary>
    public static Uri Root(Uri root) => root.AbsoluteUri.EndsWith('/') ? root : new Uri(root.AbsoluteUri + "/");

    public static string Query(IEnumerable<(string Key, string Value)> parameters)
        => string.Join("&", parameters.Select(pair => Uri.EscapeDataString(pair.Key) + "=" + Uri.EscapeDataString(pair.Value)));
}

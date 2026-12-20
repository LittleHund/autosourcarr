using System.Globalization;
using System.Text.Json.Nodes;

namespace AutoSourcarr.Core.Connections.Types;

/// <summary>
/// 0.6.0: Kitsu JSON:API (https://kitsu.io/api/edge, read without sign-in): GET /manga?filter[text]=… and GET /manga/{id},
/// both with include=mappings,staff.person so the answer carries Kitsu's own links to other providers ("mappings":
/// externalSite + externalId) and the staff names. Kitsu publishes no rate limit; a shared bucket of 2 requests per
/// 2 seconds per host keeps the app to one request per second, and a 429 is retried after its Retry-After.
/// </summary>
public sealed class KitsuClient : IMetadataProviderClient
{
    public static readonly Uri DefaultBaseUri = new("https://kitsu.io/api/edge/");
    private const string Include = "mappings,staff.person";
    private const string JsonApi = "application/vnd.api+json";
    // Kitsu's mapping sites for manga; anime mappings ("myanimelist/anime", …) are another work and never used.
    private static readonly (string Site, string Provider)[] Sites = [("myanimelist/manga", "myanimelist"), ("anilist/manga", "anilist"), ("mangaupdates", "mangaupdates")];
    private static readonly string[] AuthorRoles = ["story", "original", "creator", "author"];
    private static readonly string[] ArtistRoles = ["art", "illustrat"];
    private readonly MetadataHttp _http;
    private readonly MetadataClientOptions _options;
    private readonly Uri _base;

    public KitsuClient(HttpMessageHandler handler, MetadataClientOptions? options = null)
    {
        _options = options ?? new MetadataClientOptions();
        _base = MetadataUri.Root(_options.BaseUri ?? DefaultBaseUri);
        _http = new MetadataHttp(Provider, handler, _options, _options.Limiter ?? TokenBucketLimiter.ForKey("kitsu|" + _base.Authority, 2, TimeSpan.FromSeconds(2)));
    }

    public string Provider => "kitsu";
    public MetadataRateStatus RateStatus => _http.RateStatus;

    public async Task<IReadOnlyList<MetadataCandidate>> SearchAsync(string title, int limit = 6, CancellationToken cancellationToken = default)
    {
        var query = string.Join(' ', (title ?? "").Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries));
        if (query.Length == 0) return [];
        var uri = new Uri(_base, "manga?" + MetadataUri.Query([("filter[text]", query), ("page[limit]", Math.Clamp(limit, 1, 20).ToString(CultureInfo.InvariantCulture)), ("include", Include)]));
        var root = Checked(await _http.SendAsync(() => Request(uri), cancellationToken).ConfigureAwait(false));
        if (root["data"] is not JsonArray rows) throw new MetadataProviderException(Provider, "search answer has no data list");
        var included = Included(root);
        return rows.OfType<JsonObject>().Select(row => Map(row, included)).Where(candidate => candidate.ExternalId.Length > 0 && (_options.IncludeAdult || !candidate.Adult)).ToList();
    }

    public async Task<MetadataCandidate?> GetAsync(string id, CancellationToken cancellationToken = default)
    {
        if (!long.TryParse(id, NumberStyles.None, CultureInfo.InvariantCulture, out var number) || number <= 0)
            throw new ArgumentException("A Kitsu manga id is a positive number.", nameof(id));
        var uri = new Uri(_base, "manga/" + number.ToString(CultureInfo.InvariantCulture) + "?" + MetadataUri.Query([("include", Include)]));
        var answer = await _http.SendAsync(() => Request(uri), cancellationToken, notFoundIsNull: true).ConfigureAwait(false);
        if (answer is null) return null;
        var root = Checked(answer);
        return root["data"] is JsonObject row ? Map(row, Included(root)) : throw new MetadataProviderException(Provider, "manga answer has no data object");
    }

    private static HttpRequestMessage Request(Uri uri)
    {
        var request = new HttpRequestMessage(HttpMethod.Get, uri);
        request.Headers.Accept.ParseAdd(JsonApi);
        return request;
    }

    private JsonObject Checked(JsonNode? answer)
    {
        if (answer is not JsonObject root) throw new MetadataProviderException(Provider, "answer is not a JSON object");
        if (root["data"] is null && root["errors"] is JsonArray { Count: > 0 } errors)
        {
            var detail = string.Join("; ", errors.OfType<JsonObject>().Select(error => MetadataText.FirstText(JsonRead.Text(error["detail"]), JsonRead.Text(error["title"]))).Where(text => text.Length > 0).Take(3));
            throw new MetadataProviderException(Provider, "error: " + (detail.Length > 0 ? detail : "unknown"));
        }
        return root;
    }

    /// <summary>The JSON:API "included" resources by (type, id).</summary>
    private static Dictionary<(string Type, string Id), JsonObject> Included(JsonObject root)
    {
        var result = new Dictionary<(string, string), JsonObject>();
        foreach (var item in JsonRead.Objects(root["included"])) result[(JsonRead.Text(item["type"]), JsonRead.Text(item["id"]))] = item;
        return result;
    }

    private static IEnumerable<JsonObject> Related(JsonObject row, string relationship, Dictionary<(string Type, string Id), JsonObject> included)
    {
        var data = ((row["relationships"] as JsonObject)?[relationship] as JsonObject)?["data"];
        IEnumerable<JsonObject> references = data is JsonObject one ? [one] : JsonRead.Objects(data);
        foreach (var reference in references)
            if (included.TryGetValue((JsonRead.Text(reference["type"]), JsonRead.Text(reference["id"])), out var item)) yield return item;
    }

    /// <summary>0.6.0: "en" → "en", "ja_jp" → "ja", "en_jp" → "ja-ro" (English letters, Japanese title), "en_us" → "en".</summary>
    private static string TitleLanguage(string key)
    {
        var parts = key.ToLowerInvariant().Split('_');
        return parts.Length > 1 && parts[0] == "en" && MetadataText.OriginLanguage(parts[1]) is { Length: > 0 } origin ? MetadataText.Romanized(origin) : parts[0];
    }

    private MetadataCandidate Map(JsonObject row, Dictionary<(string Type, string Id), JsonObject> included)
    {
        var attributes = row["attributes"] as JsonObject ?? [];
        var titleMap = attributes["titles"] as JsonObject ?? [];
        var primary = MetadataText.FirstText(JsonRead.Text(titleMap["en"]), JsonRead.Text(attributes["canonicalTitle"]), JsonRead.Text(titleMap["en_jp"]), JsonRead.Text(titleMap["ja_jp"]));
        var values = new List<(string?, string, string)> { (JsonRead.Text(attributes["canonicalTitle"]), "", "primary") };
        // titles: locale -> title; "en_jp" style keys are the romanized title, "ja_jp" style keys the native one.
        // 0.6.0: a romanized title is marked with the language it romanizes ("en_jp" → "ja-ro"), not as English.
        values.AddRange(titleMap.Select(pair => ((string?)JsonRead.Text(pair.Value), TitleLanguage(pair.Key),
            pair.Key == "en" ? "primary" : pair.Key.StartsWith("en_", StringComparison.Ordinal) ? "romanized" : "native")));
        values.AddRange(JsonRead.Strings(attributes["abbreviatedTitles"]).Select(alias => ((string?)alias, "", "alias")));
        var authors = new List<string>(); var artists = new List<string>();
        foreach (var staff in Related(row, "staff", included))
        {
            var role = JsonRead.Text((staff["attributes"] as JsonObject)?["role"]).ToLowerInvariant();
            var name = Related(staff, "person", included).Select(person => JsonRead.Text((person["attributes"] as JsonObject)?["name"])).FirstOrDefault() ?? "";
            if (name.Length == 0) continue;
            var isArtist = ArtistRoles.Any(word => role.Contains(word, StringComparison.Ordinal));
            if (isArtist) artists.Add(name);
            // A staff row without a readable role still names a creator of the work.
            if (!isArtist || AuthorRoles.Any(word => role.Contains(word, StringComparison.Ordinal))) authors.Add(name);
        }
        var links = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var mapping in Related(row, "mappings", included))
        {
            var mapped = mapping["attributes"] as JsonObject ?? [];
            var site = JsonRead.Text(mapped["externalSite"]); var external = JsonRead.Text(mapped["externalId"]).Trim();
            foreach (var (name, provider) in Sites) if (site == name && external.Length > 0) links.TryAdd(provider, external);
        }
        var poster = attributes["posterImage"] as JsonObject ?? [];
        var id = JsonRead.Text(row["id"]);
        var slug = JsonRead.Text(attributes["slug"]);
        return new MetadataCandidate
        {
            Provider = Provider,
            ExternalId = id,
            Url = id.Length > 0 ? "https://kitsu.io/manga/" + (slug.Length > 0 ? Uri.EscapeDataString(slug) : id) : "",
            Title = primary,
            Titles = MetadataText.TitleRows(primary, values),
            Description = MetadataText.FirstText(JsonRead.Text(attributes["description"]), JsonRead.Text(attributes["synopsis"])),
            CoverUrl = MetadataText.FirstText(JsonRead.Text(poster["original"]), JsonRead.Text(poster["large"]), JsonRead.Text(poster["medium"])),
            Status = MetadataText.Status(JsonRead.Text(attributes["status"])),
            Authors = MetadataText.Unique(authors),
            Artists = MetadataText.Unique(artists),
            MediaType = MetadataText.FirstText(JsonRead.Text(attributes["subtype"]), JsonRead.Text(attributes["mangaType"])).ToLowerInvariant(),
            Year = MetadataText.Year(attributes["startDate"]),
            Adult = JsonRead.Bool(attributes["nsfw"]) || JsonRead.Text(attributes["ageRating"]) == "R18",
            Links = links,
            Raw = (JsonObject)row.DeepClone(),
        };
    }

    public void Dispose() => _http.Dispose();
}

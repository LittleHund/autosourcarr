using System.Globalization;
using System.Text.Json.Nodes;

namespace AutoSourcarr.Core.Connections.Types;

/// <summary>
/// 0.6.0: MangaBaka API v1 (https://api.mangabaka.org, public endpoints need no key; free for personal, non-commercial
/// use with credit): GET /v1/series/search?q=… and GET /v1/series/{id}. MangaBaka allows 30 searches per minute with a
/// burst of 5 (180 per minute for other calls); one shared bucket of 5 requests per 10 seconds per host keeps every call
/// inside the search limit, and a 429 is retried after its Retry-After. A series carries MangaBaka's own links to
/// AniList, MyAnimeList, Kitsu and MangaUpdates ("source"); a merged series points to its replacement.
/// </summary>
public sealed class MangaBakaClient : IMetadataProviderClient
{
    public static readonly Uri DefaultBaseUri = new("https://api.mangabaka.org/");
    private static readonly (string Key, string Provider)[] Sources = [("anilist", "anilist"), ("my_anime_list", "myanimelist"), ("kitsu", "kitsu"), ("manga_updates", "mangaupdates")];
    private readonly MetadataHttp _http;
    private readonly MetadataClientOptions _options;
    private readonly Uri _base;

    public MangaBakaClient(HttpMessageHandler handler, MetadataClientOptions? options = null)
    {
        _options = (options ?? new MetadataClientOptions()) with { Token = "" }; // public endpoints only; no key is sent
        _base = MetadataUri.Root(_options.BaseUri ?? DefaultBaseUri);
        _http = new MetadataHttp(Provider, handler, _options, _options.Limiter ?? TokenBucketLimiter.ForKey("mangabaka|" + _base.Authority, 5, TimeSpan.FromSeconds(10)));
    }

    public string Provider => "mangabaka";
    public MetadataRateStatus RateStatus => _http.RateStatus;

    public async Task<IReadOnlyList<MetadataCandidate>> SearchAsync(string title, int limit = 6, CancellationToken cancellationToken = default)
    {
        var query = string.Join(' ', (title ?? "").Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries));
        if (query.Length == 0) return [];
        var uri = new Uri(_base, "v1/series/search?" + MetadataUri.Query([("q", query), ("limit", Math.Clamp(limit, 1, 20).ToString(CultureInfo.InvariantCulture))]));
        var answer = await _http.SendAsync(() => new HttpRequestMessage(HttpMethod.Get, uri), cancellationToken).ConfigureAwait(false);
        if (answer is not JsonObject root || root["data"] is not JsonArray rows) throw new MetadataProviderException(Provider, "search answer has no data list");
        // A merged or deleted series is not a record of its own.
        return rows.OfType<JsonObject>().Where(row => JsonRead.Text(row["state"]) is "" or "active").Select(Map)
            .Where(candidate => candidate.ExternalId.Length > 0 && (_options.IncludeAdult || !candidate.Adult)).ToList();
    }

    public async Task<MetadataCandidate?> GetAsync(string id, CancellationToken cancellationToken = default)
    {
        if (!long.TryParse(id, NumberStyles.None, CultureInfo.InvariantCulture, out var number) || number <= 0)
            throw new ArgumentException("A MangaBaka series id is a positive number.", nameof(id));
        for (var hop = 0; hop < 2; hop++)
        {
            var uri = new Uri(_base, "v1/series/" + number.ToString(CultureInfo.InvariantCulture));
            var answer = await _http.SendAsync(() => new HttpRequestMessage(HttpMethod.Get, uri), cancellationToken, notFoundIsNull: true).ConfigureAwait(false);
            if (answer is null) return null;
            if (answer is not JsonObject root || root["data"] is not JsonObject row) throw new MetadataProviderException(Provider, "series answer has no data object");
            switch (JsonRead.Text(row["state"]))
            {
                case "merged" when hop == 0 && JsonRead.Long(row["merged_with"]) is long next && next > 0 && next != number: number = next; continue; // follow the merge once
                case "merged" or "deleted": return null;
                default: return Map(row);
            }
        }
        return null;
    }

    private MetadataCandidate Map(JsonObject row)
    {
        var primary = MetadataText.FirstText(JsonRead.Text(row["title"]), JsonRead.Text(row["romanized_title"]), JsonRead.Text(row["native_title"]));
        var values = new List<(string?, string, string)> { (JsonRead.Text(row["romanized_title"]), "", "romanized"), (JsonRead.Text(row["native_title"]), "", "native") };
        // secondary_titles: language -> [{ type, title }].
        foreach (var (language, list) in row["secondary_titles"] as JsonObject ?? [])
            foreach (var item in JsonRead.Objects(list))
                values.Add((JsonRead.Text(item["title"]), language, JsonRead.Text(item["type"]) switch { "native" => "native", "romanized" => "romanized", _ => "alias" }));
        var links = new Dictionary<string, string>(StringComparer.Ordinal);
        var sources = row["source"] as JsonObject ?? [];
        foreach (var (key, provider) in Sources)
            if (JsonRead.Text((sources[key] as JsonObject)?["id"]).Trim() is { Length: > 0 } external) links[provider] = external;
        var cover = row["cover"] as JsonObject ?? [];
        var rating = JsonRead.Text(row["content_rating"]);
        return new MetadataCandidate
        {
            Provider = Provider,
            ExternalId = JsonRead.Text(row["id"]),
            Title = primary,
            Titles = MetadataText.TitleRows(primary, values),
            Description = MetadataText.Plain(JsonRead.Text(row["description"])),
            CoverUrl = JsonRead.Text((cover["raw"] as JsonObject)?["url"]),
            Status = MetadataText.Status(JsonRead.Text(row["status"])),
            Authors = MetadataText.Unique(JsonRead.Strings(row["authors"])),
            Artists = MetadataText.Unique(JsonRead.Strings(row["artists"])),
            Genres = MetadataText.Unique(JsonRead.Strings(row["genres"]).Select(genre => genre.Replace('_', ' '))),
            MediaType = JsonRead.Text(row["type"]).ToLowerInvariant(),
            Year = MetadataText.Year(row["year"]),
            Adult = rating == "pornographic",
            Links = links,
            Raw = (JsonObject)row.DeepClone(),
        };
    }

    public void Dispose() => _http.Dispose();
}

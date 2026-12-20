using System.Globalization;
using System.Text;
using System.Text.Json.Nodes;

namespace AutoSourcarr.Core.Connections.Types;

/// <summary>
/// 0.6.0: Bangumi API v0 (https://api.bgm.tv, read without sign-in; a descriptive User-Agent is required and the client's
/// own one names the app and its home page): POST /v0/search/subjects (keyword, filter.type = 1 "book") and
/// GET /v0/subjects/{id}. Bangumi publishes no rate limit; a shared bucket of 2 requests per 2 seconds per host keeps the
/// app to one request per second. Titles and people are in their original script (name, name_cn, infobox 别名/作者/作画).
/// Bangumi publishes no ids of other providers.
/// </summary>
public sealed class BangumiClient : IMetadataProviderClient
{
    public static readonly Uri DefaultBaseUri = new("https://api.bgm.tv/");
    private const int Book = 1;
    private static readonly string[] AuthorKeys = ["作者", "原作", "脚本"];
    private static readonly string[] ArtistKeys = ["作画", "插图", "插画"];
    private readonly MetadataHttp _http;
    private readonly MetadataClientOptions _options;
    private readonly Uri _base;

    public BangumiClient(HttpMessageHandler handler, MetadataClientOptions? options = null)
    {
        _options = options ?? new MetadataClientOptions();
        _base = MetadataUri.Root(_options.BaseUri ?? DefaultBaseUri);
        _http = new MetadataHttp(Provider, handler, _options, _options.Limiter ?? TokenBucketLimiter.ForKey("bangumi|" + _base.Authority, 2, TimeSpan.FromSeconds(2)));
    }

    public string Provider => "bangumi";
    public MetadataRateStatus RateStatus => _http.RateStatus;

    public async Task<IReadOnlyList<MetadataCandidate>> SearchAsync(string title, int limit = 6, CancellationToken cancellationToken = default)
    {
        var query = string.Join(' ', (title ?? "").Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries));
        if (query.Length == 0) return [];
        var filter = new JsonObject { ["type"] = new JsonArray(Book) };
        if (!_options.IncludeAdult) filter["nsfw"] = false;
        var body = new JsonObject { ["keyword"] = query, ["sort"] = "match", ["filter"] = filter }.ToJsonString();
        var uri = new Uri(_base, "v0/search/subjects?limit=" + Math.Clamp(limit, 1, 20).ToString(CultureInfo.InvariantCulture));
        var answer = await _http.SendAsync(() => new HttpRequestMessage(HttpMethod.Post, uri) { Content = new StringContent(body, Encoding.UTF8, "application/json") },
            cancellationToken).ConfigureAwait(false);
        if (answer is not JsonObject root || root["data"] is not JsonArray rows) throw new MetadataProviderException(Provider, "search answer has no data list");
        return rows.OfType<JsonObject>().Where(IsBook).Select(Map).Where(candidate => candidate.ExternalId.Length > 0 && (_options.IncludeAdult || !candidate.Adult)).ToList();
    }

    public async Task<MetadataCandidate?> GetAsync(string id, CancellationToken cancellationToken = default)
    {
        if (!long.TryParse(id, NumberStyles.None, CultureInfo.InvariantCulture, out var number) || number <= 0)
            throw new ArgumentException("A Bangumi subject id is a positive number.", nameof(id));
        var uri = new Uri(_base, "v0/subjects/" + number.ToString(CultureInfo.InvariantCulture));
        var answer = await _http.SendAsync(() => new HttpRequestMessage(HttpMethod.Get, uri), cancellationToken, notFoundIsNull: true).ConfigureAwait(false);
        if (answer is null) return null;
        if (answer is not JsonObject row || row["id"] is null) throw new MetadataProviderException(Provider, "subject answer has no id");
        return IsBook(row) ? Map(row) : null; // an anime, game or music subject is not this work
    }

    private static bool IsBook(JsonObject row) => JsonRead.Int(row["type"]) is null or Book;

    /// <summary>The values of an infobox row: a text, or a list of { v } / { k, v } items.</summary>
    private static IEnumerable<string> InfoValues(JsonNode? value) => value is JsonArray list
        ? list.Select(item => item is JsonObject pair ? JsonRead.Text(pair["v"]) : JsonRead.Text(item)).Where(text => text.Length > 0)
        : JsonRead.Text(value) is { Length: > 0 } text ? [text] : [];

    /// <summary>Several people in one text ("A、B", "A / B") as separate names.</summary>
    private static IEnumerable<string> People(IEnumerable<string> values) => values.SelectMany(value => value.Split(['、', '/', '／', ',', '，', ';', '；'], StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries));

    private MetadataCandidate Map(JsonObject row)
    {
        var name = JsonRead.Text(row["name"]); var chinese = JsonRead.Text(row["name_cn"]);
        var primary = MetadataText.FirstText(name, chinese);
        var values = new List<(string?, string, string)> { (name, "", "native"), (chinese, "zh", "alias") };
        var authors = new List<string>(); var artists = new List<string>();
        foreach (var item in JsonRead.Objects(row["infobox"]))
        {
            var key = JsonRead.Text(item["key"]);
            if (key == "别名") values.AddRange(InfoValues(item["value"]).Select(alias => ((string?)alias, "", "alias")));
            else if (AuthorKeys.Contains(key)) authors.AddRange(People(InfoValues(item["value"])));
            else if (ArtistKeys.Contains(key)) artists.AddRange(People(InfoValues(item["value"])));
        }
        var images = row["images"] as JsonObject ?? [];
        var id = JsonRead.Text(row["id"]);
        var platform = JsonRead.Text(row["platform"]);
        return new MetadataCandidate
        {
            Provider = Provider,
            ExternalId = id,
            Url = id.Length > 0 ? "https://bgm.tv/subject/" + id : "",
            Title = primary,
            Titles = MetadataText.TitleRows(primary, values),
            Description = MetadataText.Plain(JsonRead.Text(row["summary"])),
            CoverUrl = MetadataText.FirstText(JsonRead.Text(images["large"]), JsonRead.Text(images["common"]), JsonRead.Text(images["medium"])),
            Authors = MetadataText.Unique(authors),
            Artists = MetadataText.Unique(artists),
            Genres = MetadataText.Unique(JsonRead.Objects(row["tags"]).Take(12).Select(tag => JsonRead.Text(tag["name"]))),
            // platform: 漫画 (manga), 小说 (novel), 画集 (art book), …
            MediaType = platform switch { "漫画" => "manga", "小说" => "novel", _ => platform },
            Year = MetadataText.Year(row["date"]),
            Adult = JsonRead.Bool(row["nsfw"]),
            Raw = (JsonObject)row.DeepClone(),
        };
    }

    public void Dispose() => _http.Dispose();
}

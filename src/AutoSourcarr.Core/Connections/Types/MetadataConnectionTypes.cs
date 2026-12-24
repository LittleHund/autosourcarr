using System.Text.Json.Nodes;

namespace AutoSourcarr.Core.Connections.Types;

/// <summary>
/// A metadata provider as a connection (CON-1): an optional base-URL override (tests, self-hosted mirrors) and an optional
/// token. Test = one cheap read (search "Berserk", limit 1) reporting latency and the remaining rate limit.
/// </summary>
public abstract class MetadataConnectionType : IConnectionType
{
    public const string BaseUrlField = "base_url";
    public const string TokenField = "api_token";
    public const string TestTitle = "Berserk";

    public abstract string Type { get; }
    public abstract string Label { get; }
    public abstract string Purpose { get; }
    public bool Multiple => false;
    /// <summary>0.6.1: only the three original providers are on without a saved connection (ConnectionStore's default connections).</summary>
    public virtual bool OnByDefault => false;
    protected abstract Uri DefaultBaseUri { get; }
    protected abstract string TokenHelp { get; }

    public IReadOnlyList<ConnectionField> Fields =>
    [
        new(BaseUrlField, "Base URL", ConnectionFieldKind.Url, false, DefaultBaseUri.AbsoluteUri, "Leave as is unless you use a mirror or a test server."),
        new(TokenField, "API token (optional)", ConnectionFieldKind.Secret, false, null, TokenHelp),
    ];

    /// <summary>A client for this connection; the handler stays the caller's.</summary>
    public IMetadataProviderClient CreateClient(ConnectionConfig connection, HttpMessageHandler http, MetadataClientOptions? options = null)
    {
        ArgumentNullException.ThrowIfNull(connection);
        var configured = connection.Value(BaseUrlField, DefaultBaseUri.AbsoluteUri);
        if (!ConnectionHttp.TryHttpUri(configured, out var baseUri, out var error)) throw new ArgumentException(error);
        options = (options ?? new MetadataClientOptions()) with { BaseUri = baseUri, Token = connection.Value(TokenField).Trim() };
        return Create(http, options);
    }

    protected abstract IMetadataProviderClient Create(HttpMessageHandler http, MetadataClientOptions options);

    public Task<ConnectionTestResult> TestAsync(ConnectionConfig connection, HttpMessageHandler http, CancellationToken cancellationToken)
        => TestAsync(connection, http, null, cancellationToken);

    /// <summary>The Test with explicit client options (tests pass their own limiter).</summary>
    public Task<ConnectionTestResult> TestAsync(ConnectionConfig connection, HttpMessageHandler http, MetadataClientOptions? options, CancellationToken cancellationToken)
        => ConnectionTesting.RunAsync(Label, async watch =>
        {
            // A Test never queues behind a long rate-limit wait: it reports the limit instead.
            using var client = CreateClient(connection, http, (options ?? new MetadataClientOptions()) with { MaxRateWait = TimeSpan.FromSeconds(5), MaxRetries = 0 });
            var results = await client.SearchAsync(TestTitle, 1, cancellationToken).ConfigureAwait(false);
            var details = new JsonObject
            {
                ["latency_ms"] = watch.ElapsedMilliseconds,
                ["results"] = results.Count,
                ["rate_limit"] = client.RateStatus.ToJson(),
            };
            if (results.Count == 0)
                return ConnectionTestResult.Fail(Label + " answered, but a search for \"" + TestTitle + "\" found nothing; check the base URL.", details);
            details["sample"] = new JsonObject { ["id"] = results[0].ExternalId, ["title"] = results[0].Title };
            var remaining = client.RateStatus.Remaining is { } left ? ", " + left.ToString(System.Globalization.CultureInfo.InvariantCulture) + " requests left this window" : "";
            return ConnectionTestResult.Pass(Label + " answered in " + watch.ElapsedMilliseconds.ToString(System.Globalization.CultureInfo.InvariantCulture) + " ms" + remaining + ".", details);
        }, cancellationToken);
}

public sealed class AniListConnectionType : MetadataConnectionType
{
    public override string Type => "anilist";
    public override bool OnByDefault => true;
    public override string Label => "AniList";
    public override string Purpose => "Looks up AniList titles, alternative names, authors and covers to identify catalogue entries (30 requests per minute).";
    protected override Uri DefaultBaseUri => AniListClient.DefaultBaseUri;
    protected override string TokenHelp => "An AniList access token; searches work without one.";
    protected override IMetadataProviderClient Create(HttpMessageHandler http, MetadataClientOptions options) => new AniListClient(http, options);
}

public sealed class MangaUpdatesConnectionType : MetadataConnectionType
{
    public override string Type => "mangaupdates";
    public override bool OnByDefault => true;
    public override string Label => "MangaUpdates";
    public override string Purpose => "Looks up MangaUpdates series, associated names and authors to identify catalogue entries.";
    protected override Uri DefaultBaseUri => MangaUpdatesClient.DefaultBaseUri;
    protected override string TokenHelp => "A MangaUpdates session token (from account login); searches work without one.";
    protected override IMetadataProviderClient Create(HttpMessageHandler http, MetadataClientOptions options) => new MangaUpdatesClient(http, options);
}

public sealed class MangaDexConnectionType : MetadataConnectionType
{
    public override string Type => "mangadex";
    public override bool OnByDefault => true;
    public override string Label => "MangaDex";
    public override string Purpose => "Looks up MangaDex titles, alternative names, authors, covers and cross-links to identify catalogue entries.";
    protected override Uri DefaultBaseUri => MangaDexClient.DefaultBaseUri;
    protected override string TokenHelp => "A MangaDex personal-client access token; searches work without one.";
    protected override IMetadataProviderClient Create(HttpMessageHandler http, MetadataClientOptions options) => new MangaDexClient(http, options);
}

// ---- 0.6.0: META-8, more providers. 0.6.1: each is off until a connection of its type is added and enabled (METADATA_IDENTITY_PROVIDERS switches nothing). ----

public sealed class MyAnimeListConnectionType : MetadataConnectionType
{
    public override string Type => "myanimelist";
    public override string Label => "MyAnimeList (Jikan)";
    public override string Purpose => "Looks up MyAnimeList titles, alternative names, authors, year, type and covers through the public Jikan API to identify catalogue entries (at most 3 requests per second and 60 per minute).";
    protected override Uri DefaultBaseUri => JikanClient.DefaultBaseUri;
    protected override string TokenHelp => "Not used: Jikan needs no key.";
    protected override IMetadataProviderClient Create(HttpMessageHandler http, MetadataClientOptions options) => new JikanClient(http, options);
}

public sealed class KitsuConnectionType : MetadataConnectionType
{
    public override string Type => "kitsu";
    public override string Label => "Kitsu";
    public override string Purpose => "Looks up Kitsu titles, alternative names, staff, year, type, covers and Kitsu's links to MyAnimeList, AniList and MangaUpdates to identify catalogue entries.";
    protected override Uri DefaultBaseUri => KitsuClient.DefaultBaseUri;
    protected override string TokenHelp => "A Kitsu access token; searches work without one (adult titles are hidden without it).";
    protected override IMetadataProviderClient Create(HttpMessageHandler http, MetadataClientOptions options) => new KitsuClient(http, options);
}

public sealed class MangaBakaConnectionType : MetadataConnectionType
{
    public override string Type => "mangabaka";
    public override string Label => "MangaBaka";
    public override string Purpose => "Looks up MangaBaka series, titles, authors, year, type and its links to AniList, MyAnimeList, Kitsu and MangaUpdates to identify catalogue entries (free for personal, non-commercial use; 30 searches per minute).";
    protected override Uri DefaultBaseUri => MangaBakaClient.DefaultBaseUri;
    protected override string TokenHelp => "Not used: the public endpoints need no key.";
    protected override IMetadataProviderClient Create(HttpMessageHandler http, MetadataClientOptions options) => new MangaBakaClient(http, options);
}

public sealed class BangumiConnectionType : MetadataConnectionType
{
    public override string Type => "bangumi";
    public override string Label => "Bangumi";
    public override string Purpose => "Looks up Bangumi book subjects (original and Chinese titles, aliases, authors, year, covers) to identify catalogue entries. Names are in their original script.";
    protected override Uri DefaultBaseUri => BangumiClient.DefaultBaseUri;
    protected override string TokenHelp => "A Bangumi access token; searches work without one (adult subjects are hidden without it).";
    protected override IMetadataProviderClient Create(HttpMessageHandler http, MetadataClientOptions options) => new BangumiClient(http, options);
}

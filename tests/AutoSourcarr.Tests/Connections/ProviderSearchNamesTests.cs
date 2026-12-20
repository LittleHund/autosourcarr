using System.Text.Json.Nodes;
using AutoSourcarr.Core.Catalogue.Metadata;
using AutoSourcarr.Core.Catalogue.Titles;
using AutoSourcarr.Core.Connections;
using AutoSourcarr.Core.Connections.Types;
using AutoSourcarr.Core.Matching.Ingest;
using AutoSourcarr.Core.Persistence;
using AutoSourcarr.Core.Settings;
using AutoSourcarr.Core.Translation;
using AutoSourcarr.Tests.Matching;
using static AutoSourcarr.Tests.Connections.IntegrationConnectionTests;

namespace AutoSourcarr.Tests.Connections;

/// <summary>
/// 0.6.0: the alternative names used to search sources are the titles the metadata providers publish (native, romanised,
/// English, synonyms), without any translator. Every provider client is run against a stubbed answer (invented titles,
/// shaped after each provider's API documentation), its record is stored as an identity, and the entry's expanded search
/// names are read back.
/// </summary>
public static class ProviderSearchNamesTests
{
    private static MetadataClientOptions Options(string baseUrl) => new() { BaseUri = new Uri(baseUrl), Limiter = new TokenBucketLimiter(1000, TimeSpan.FromSeconds(1)) };

    /// <summary>One answer per provider: English, romanised, native and synonym titles named after the provider's code.</summary>
    private static readonly (string Code, Func<HttpMessageHandler, IMetadataProviderClient> Client, string Body)[] Providers =
    [
        ("AL", handler => new AniListClient(handler, Options("http://al.names.test/")), """
            {"data":{"Page":{"media":[{"id":7,"countryOfOrigin":"JP","synonyms":["AL Synonym Title"],
             "title":{"english":"Atelier AL English","romaji":"Tongari AL Romaji","native":"とんがり帽子AL","userPreferred":"Tongari AL Romaji"}}]}}}
            """),
        ("MD", handler => new MangaDexClient(handler, Options("http://md.names.test/")), """
            {"result":"ok","data":[{"id":"801513ba-a712-498c-8f57-cae55b38cc92","type":"manga","attributes":{"title":{"en":"Atelier MD English"},
             "altTitles":[{"fr":"Atelier MD Francais"},{"ja":"とんがり帽子MD"},{"ja-ro":"Tongari MD Romaji"},{"en":"MD Synonym Title"}],"originalLanguage":"ja"}}]}
            """),
        ("MU", handler => new MangaUpdatesClient(handler, Options("http://mu.names.test/v1")), """
            {"total_hits":1,"results":[{"record":{"series_id":77,"title":"Atelier MU English",
             "associated":[{"title":"とんがり帽子MU"},{"title":"Tongari MU Romaji"},{"title":"MU Synonym Title"}]}}]}
            """),
        ("MAL", handler => new JikanClient(handler, Options("http://mal.names.test/v4/")), """
            {"data":[{"mal_id":7,"title":"Tongari MAL Romaji","title_english":"Atelier MAL English","title_japanese":"とんがり帽子MAL",
             "title_synonyms":["MAL Synonym Title"],"titles":[{"type":"French","title":"Atelier MAL Francais"}]}]}
            """),
        ("KT", handler => new KitsuClient(handler, Options("http://kt.names.test/")), """
            {"data":[{"id":"7","type":"manga","attributes":{"canonicalTitle":"Atelier KT English","abbreviatedTitles":["KT Synonym Title"],
             "titles":{"en":"Atelier KT English","en_jp":"Tongari KT Romaji","ja_jp":"とんがり帽子KT"}}}]}
            """),
        ("MB", handler => new MangaBakaClient(handler, Options("http://mb.names.test/")), """
            {"data":[{"id":7,"state":"active","title":"Atelier MB English","native_title":"とんがり帽子MB","romanized_title":"Tongari MB Romaji",
             "secondary_titles":{"en":[{"type":"alternative","title":"MB Synonym Title"}]}}]}
            """),
        ("BG", handler => new BangumiClient(handler, Options("http://bg.names.test/")), """
            {"total":1,"data":[{"id":7,"type":1,"name":"とんがり帽子BG","name_cn":"尖帽子的魔法工房BG","platform":"漫画",
             "infobox":[{"key":"别名","value":[{"v":"Tongari BG Romaji"},{"v":"BG Synonym Title"}]}]}]}
            """),
    ];

    private static (Sandbox Temp, SqliteDatabase Database, long Entry, MetadataIdentityResolver Resolver) Catalogue(Func<IReadOnlyList<IMetadataProviderClient>>? clients = null)
    {
        var temp = new Sandbox();
        var database = new SqliteDatabase(new AutoSourcarrSettings { DataDir = temp.Path });
        new SchemaMigrator(database).Initialize();
        MatchingFixtures.Source(database, "1", "Alpha", "en");
        var entry = MatchingFixtures.Entry(database, "Witch Hat Atelier", "Kamome Shirahama");
        MatchingFixtures.Record(database, entry, "1", 11, "Witch Hat Atelier", "Kamome Shirahama");
        var gate = new object();
        var titles = new CatalogueTitles(database, gate, new MemoryDecisionLog());
        var settings = new AutoSourcarrSettings { DataDir = temp.Path };
        var resolver = new MetadataIdentityResolver(database, gate, () => settings, clients ?? (() => []))
        { AddTitle = (id, title, language, kind, source) => titles.AddTitle(id, title, language, kind, source) };
        return (temp, database, entry, resolver);
    }

    private static string Stored(SqliteDatabase database, string title) => database.Read(DatabaseFile.Catalog, session =>
        session.Scalar("SELECT title_type||'|'||language FROM titles WHERE title=$title", ("$title", title)) as string ?? "missing");

    public static void Register(TestSuite suite)
    {
        suite.Add("metadata search names: every provider's native, romanised, English and synonym titles become search names without a translator", () =>
        {
            var (temp, database, entry, resolver) = Catalogue();
            using var sandbox = temp; using var db = database;
            foreach (var (code, create, body) in Providers)
            {
                using var handler = new Handler((_, _) => Task.FromResult(Json(body)));
                using var client = create(handler);
                var record = client.SearchAsync("Witch Hat Atelier").GetAwaiter().GetResult().Single();
                Check.True(resolver.Apply(entry, record.ToJson(), 0.95, "test"), code + ": the record is stored as an identity");
            }
            // The marks the providers give reach the stored rows: language of the native title, "-ro" for a romanisation.
            Check.Equal("identity-alias|ja", Stored(database, "とんがり帽子AL"));
            Check.Equal("identity-alias|ja-ro", Stored(database, "Tongari AL Romaji"));
            Check.Equal("identity-alias|ja-ro", Stored(database, "Tongari MD Romaji"));
            Check.Equal("identity-alias|ja-ro", Stored(database, "Tongari KT Romaji"));
            Check.Equal("identity-alias|ja", Stored(database, "とんがり帽子KT"));
            Check.Equal("identity-alias|ja", Stored(database, "とんがり帽子MAL"));
            Check.Equal("identity-alias|fr", Stored(database, "Atelier MAL Francais"));
            Check.Equal("identity-alias|zh", Stored(database, "尖帽子的魔法工房BG"));

            // No translator exists in this test: the names come from the stored provider titles alone.
            var ingest = new EntryIngest(database, new object(), new MemoryDecisionLog());
            var names = ingest.ExpandedSearchNames(entry).Where(name => name.Kind != "transliteration").Select(name => name.Query).ToList();
            foreach (var (code, _, _) in Providers)
            {
                Check.True(names.Contains("とんがり帽子" + code), code + ": native title");
                Check.True(names.Contains("Tongari " + code + " Romaji"), code + ": romanised title");
                Check.True(names.Contains(code + " Synonym Title"), code + ": synonym");
                if (code != "BG") Check.True(names.Contains("Atelier " + code + " English"), code + ": English title");
            }
            Check.True(names.Contains("尖帽子的魔法工房BG"), "Bangumi's Chinese title");
            Check.Equal(names.Count, names.Distinct(StringComparer.Ordinal).Count());
            Check.Equal("Witch Hat Atelier", names[0]);

            // Order: the configured languages (default ja, ko, zh) and English first, official titles before synonyms;
            // titles in other languages (French here) last.
            int At(string name) => names.IndexOf(name);
            var english = Providers.Where(row => row.Code != "BG").Select(row => At("Atelier " + row.Code + " English")).Max();
            var synonyms = Providers.Select(row => At(row.Code + " Synonym Title")).Min();
            Check.True(english < synonyms, "official English titles stand before every synonym: " + string.Join(" | ", names));
            var french = Math.Min(At("Atelier MD Francais"), At("Atelier MAL Francais"));
            Check.True(french > names.Where(name => !name.Contains("Francais", StringComparison.Ordinal)).Select(At).Max(), "French titles are last: " + string.Join(" | ", names));

            // The bound holds, and the language setting decides which provider titles are inside it.
            var korean = new EntryIngest(database, new object(), new MemoryDecisionLog()) { SearchNameLanguages = () => ["ko"], SearchNameLimit = () => 6 };
            var bounded = korean.ExpandedSearchNames(entry);
            Check.Equal(6, bounded.Count);
            Check.True(bounded.All(name => TitleScripts.Language(name.Query) == "en"), "with ko and English wanted, Japanese titles are not in the first names: " + string.Join(" | ", bounded.Select(name => name.Query)));
            var manual = korean.ExpandedSearchNames(entry, "Typed Query");
            Check.Equal(6, manual.Count); Check.Equal("Typed Query", manual[0].Query);

            // A translator that is not configured answers the same names: no request, no error.
            var settings = new AutoSourcarrSettings { DataDir = temp.Path };
            var fake = new Translation.TranslationTests.FakeLibreTranslate(_ => "never asked");
            using var translator = new TranslationClient(database, () => settings, fake);
            var all = ingest.ExpandedSearchNames(entry);
            var expanded = new TranslatedSearchNames(translator, () => settings).ExpandAsync(all, "manga", "ja").GetAwaiter().GetResult();
            Check.Equal(Math.Min(all.Count, settings.ManualSearchAliasLimit), expanded.Count);
            Check.True(expanded.Select(name => name.Query).SequenceEqual(all.Take(settings.ManualSearchAliasLimit).Select(name => name.Query)), "the provider titles are answered unchanged");
            Check.Equal(0, fake.Requests.Count + fake.Paths.Count);
        });

        suite.Add("metadata search names: one lookup stores every provider's official titles before any provider's synonyms", () =>
        {
            MetadataCandidate Record(string provider, params MetadataTitle[] extra) => new()
            {
                Provider = provider, ExternalId = "1", Title = "Witch Hat Atelier", Titles = [new MetadataTitle("Witch Hat Atelier", "", "primary"), .. extra],
                Authors = ["Kamome Shirahama"], Year = 2016, MediaType = "manga",
            };
            var first = new Stub("anilist", Record("anilist", new MetadataTitle("First Synonym", "", "alias")));
            var second = new Stub("mangadex", Record("mangadex", new MetadataTitle("Second Synonym", "en", "alias"), new MetadataTitle("とんがり帽子のアトリエ", "ja", "native"),
                new MetadataTitle("Tongari Boushi no Atelier", "ja-ro", "romanized")));
            var (temp, database, entry, resolver) = Catalogue(() => [first, second]);
            using var sandbox = temp; using var db = database;
            var result = resolver.ResolveAsync(entry, force: false, CancellationToken.None).GetAwaiter().GetResult();
            Check.Equal(2, result["matched"]!.GetValue<int>());
            var names = new EntryIngest(database, new object(), new MemoryDecisionLog()).ExpandedSearchNames(entry).Where(name => name.Kind != "transliteration").Select(name => name.Query).ToList();
            Check.True(names.IndexOf("とんがり帽子のアトリエ") >= 0 && names.IndexOf("とんがり帽子のアトリエ") < names.IndexOf("First Synonym"), string.Join(" | ", names));
            Check.True(names.IndexOf("Tongari Boushi no Atelier") < names.IndexOf("First Synonym") && names.IndexOf("First Synonym") < names.IndexOf("Second Synonym"), string.Join(" | ", names));
        });

        suite.Add("metadata search names: Bangumi ranks comics first, drops art books and asks for tagged comics only when a page has none", () =>
        {
            static string Subject(int id, string name, string platform) => new JsonObject { ["id"] = id, ["type"] = 1, ["name"] = name, ["platform"] = platform }.ToJsonString();
            var bodies = new List<JsonObject>(); var paths = new List<string>();
            // The live answer for "berserk" (2026-12-20) in short: a postcard book and an art book before the comic.
            var mixed = "[" + string.Join(',', Subject(294840, "ベルセルク ポストカードブック", "画集"), Subject(394424, "THE ARTWORK OF BERSERK", "画集"), Subject(90, "ベルセルク 小説", "小说"),
                Subject(9640, "ベルセルク", "漫画"), Subject(406698, "Berzerkid", "漫画"), Subject(77, "Unmarked Book", "")) + "]";
            var artOnly = "[" + string.Join(',', Enumerable.Range(1, 6).Select(index => Subject(1000 + index, "Art Book " + index, "画集"))) + "]";
            var page = mixed;
            using var handler = new Handler(async (request, token) =>
            {
                var sent = JsonNode.Parse(await request.Content!.ReadAsStringAsync(token))!.AsObject();
                bodies.Add(sent); paths.Add(request.RequestUri!.PathAndQuery);
                return Json("{\"total\":6,\"data\":" + (sent["filter"]!["meta_tags"] is null ? page : "[" + Subject(9640, "ベルセルク", "漫画") + "]") + "}");
            });
            using var client = new BangumiClient(handler, Options("http://bangumi-rank.test/"));
            var found = client.SearchAsync("berserk", 4).GetAwaiter().GetResult();
            Check.Equal("9640,406698,90,77", string.Join(',', found.Select(row => row.ExternalId)));
            Check.Equal("manga,manga,novel,", string.Join(',', found.Select(row => row.MediaType)));
            Check.Equal(1, bodies.Count); // comics were on the page: one request
            Check.Equal("/v0/search/subjects?limit=12", paths[0]);
            Check.Equal("[1]", bodies[0]["filter"]!["type"]!.ToJsonString());
            Check.True(bodies[0]["filter"]!["meta_tags"] is null, "the first search is not narrowed by public tags: many comics carry none");
            Check.Equal("9640,406698", string.Join(',', client.SearchAsync("berserk", 2).GetAwaiter().GetResult().Select(row => row.ExternalId)));

            // A full page of art books: the comics may lie behind them, so the documented public-tag filter is asked too.
            bodies.Clear(); page = artOnly;
            var rescued = client.SearchAsync("berserk", 2).GetAwaiter().GetResult();
            Check.Equal("9640", string.Join(',', rescued.Select(row => row.ExternalId)));
            Check.Equal(2, bodies.Count);
            Check.Equal("[\"漫画\"]", bodies[1]["filter"]!["meta_tags"]!.AsArray().Select(tag => tag!.GetValue<string>()).Aggregate("[", (text, tag) => text + "\"" + tag + "\"") + "]");
            Check.Equal("[1]", bodies[1]["filter"]!["type"]!.ToJsonString());
        });
    }

    /// <summary>A provider client that answers one record for every search.</summary>
    private sealed class Stub(string provider, MetadataCandidate record) : IMetadataProviderClient
    {
        public string Provider { get; } = provider;
        public MetadataRateStatus RateStatus { get; } = new(null, null, null, null);
        public Task<IReadOnlyList<MetadataCandidate>> SearchAsync(string title, int limit = 6, CancellationToken cancellationToken = default) => Task.FromResult<IReadOnlyList<MetadataCandidate>>([record]);
        public Task<MetadataCandidate?> GetAsync(string id, CancellationToken cancellationToken = default) => Task.FromResult<MetadataCandidate?>(record);
        public void Dispose() { }
    }
}

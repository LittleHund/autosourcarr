using System.Diagnostics;
using System.Net;
using System.Text.Json.Nodes;
using AutoSourcarr.Core.Catalogue.Metadata;
using AutoSourcarr.Core.Connections;
using AutoSourcarr.Core.Connections.Types;
using AutoSourcarr.Core.Matching.Duplicates;
using AutoSourcarr.Core.Persistence;
using AutoSourcarr.Core.Settings;
using AutoSourcarr.Tests.Matching;
using static AutoSourcarr.Tests.Connections.IntegrationConnectionTests;

namespace AutoSourcarr.Tests.Connections;

/// <summary>
/// 0.6.0 (META-8): the MyAnimeList (Jikan), Kitsu, MangaBaka and Bangumi connection types against stubbed HTTP (samples
/// written from each provider's API documentation, no real data), their pacing, and published cross-links in metadata
/// identity: a linked record is fetched by id, still checked like any candidate, and an id never links two editions.
/// </summary>
public static class MetadataProviderTests
{
    private const string JikanManga = """
        {"mal_id":2,"url":"https://myanimelist.net/manga/2/Berserk","images":{"jpg":{"image_url":"https://img.test/2.jpg","large_image_url":"https://img.test/2l.jpg"},
         "webp":{"image_url":"https://img.test/2.webp"}},"approved":true,
         "titles":[{"type":"Default","title":"Berserk"},{"type":"Synonym","title":"Berserk: The Prototype"},{"type":"Japanese","title":"ベルセルク"},{"type":"English","title":"Berserk"}],
         "title":"Berserk","title_english":"Berserk","title_japanese":"ベルセルク","type":"Manga","chapters":null,"volumes":null,"status":"Publishing","publishing":true,
         "published":{"from":"1989-08-25T00:00:00+00:00","to":null,"prop":{"from":{"day":25,"month":8,"year":1989},"to":{"day":null,"month":null,"year":null}}},
         "synopsis":"Guts, a former mercenary, hunts demons.","authors":[{"mal_id":1868,"type":"people","name":"Miura, Kentarou","url":"https://myanimelist.net/people/1868"}],
         "genres":[{"mal_id":1,"type":"manga","name":"Action"}],"explicit_genres":[],"themes":[{"mal_id":58,"type":"manga","name":"Gore"}],"demographics":[{"mal_id":41,"type":"manga","name":"Seinen"}]}
        """;

    private const string KitsuAnswer = """
        {"data":[{"id":"8","type":"manga","attributes":{"slug":"berserk","description":"Guts hunts demons.","titles":{"en":"Berserk","en_jp":"Berserk","ja_jp":"ベルセルク"},
          "canonicalTitle":"Berserk","abbreviatedTitles":["Berserk: The Prototype"],"startDate":"1989-08-25","status":"current","subtype":"manga","ageRating":"R","nsfw":false,
          "posterImage":{"large":"https://media.test/8/large.jpg","original":"https://media.test/8/original.jpg"}},
          "relationships":{"mappings":{"data":[{"type":"mappings","id":"11"},{"type":"mappings","id":"12"},{"type":"mappings","id":"13"}]},
                           "staff":{"data":[{"type":"mediaStaff","id":"21"}]}}}],
         "included":[{"id":"11","type":"mappings","attributes":{"externalSite":"myanimelist/manga","externalId":"2"}},
                     {"id":"12","type":"mappings","attributes":{"externalSite":"anilist/manga","externalId":"30002"}},
                     {"id":"13","type":"mappings","attributes":{"externalSite":"myanimelist/anime","externalId":"33"}},
                     {"id":"21","type":"mediaStaff","attributes":{"role":"Story & Art"},"relationships":{"person":{"data":{"type":"people","id":"31"}}}},
                     {"id":"31","type":"people","attributes":{"name":"Kentarou Miura"}}]}
        """;

    private const string MangaBakaSeries = """
        {"id":1668,"state":"active","merged_with":null,"title":"Berserk","native_title":"ベルセルク","romanized_title":"Berserk",
         "secondary_titles":{"en":[{"type":"alternative","title":"Berserk: The Prototype"}],"ja":[{"type":"native","title":"ベルセルク"}]},
         "cover":{"raw":{"url":"https://cdn.test/1668.jpg"}},"authors":["Kentarou Miura"],"artists":["Kentarou Miura"],"description":"Guts hunts <b>demons</b>.",
         "year":1989,"status":"releasing","type":"manga","content_rating":"suggestive","genres":["action","dark_fantasy"],
         "source":{"anilist":{"id":30002,"rating":9.3},"my_anime_list":{"id":2,"rating":9.4},"kitsu":{"id":8,"rating":null},
                   "manga_updates":{"id":"88","rating":null},"anime_planet":{"id":"berserk","rating":null},"shikimori":{"id":2,"rating":null}}}
        """;

    private const string BangumiSubject = """
        {"id":8,"type":1,"name":"ベルセルク","name_cn":"剑风传奇","summary":"ガッツは使徒を狩る。","series":true,"nsfw":false,"date":"1990-11-26","platform":"漫画",
         "images":{"large":"https://lain.test/l/8.jpg","common":"https://lain.test/c/8.jpg"},
         "infobox":[{"key":"中文名","value":"剑风传奇"},{"key":"别名","value":[{"v":"Berserk"},{"v":"烙印勇士"}]},{"key":"作者","value":"三浦建太郎"},{"key":"出版社","value":"白泉社"}],
         "tags":[{"name":"漫画","count":900,"total_count":900}]}
        """;

    /// <summary>A provider client whose search and get-by-id are functions; counts both.</summary>
    private sealed class Fake(string provider, Func<string, IReadOnlyList<MetadataCandidate>> search, Func<string, MetadataCandidate?> get) : IMetadataProviderClient
    {
        public int Searches, Gets;
        public string Provider { get; } = provider;
        public MetadataRateStatus RateStatus { get; } = new(null, null, null, null);
        public Task<IReadOnlyList<MetadataCandidate>> SearchAsync(string title, int limit = 6, CancellationToken cancellationToken = default)
        { Interlocked.Increment(ref Searches); return Task.FromResult(search(title)); }
        public Task<MetadataCandidate?> GetAsync(string id, CancellationToken cancellationToken = default)
        { Interlocked.Increment(ref Gets); return Task.FromResult(get(id)); }
        public void Dispose() { }
    }

    private static MetadataClientOptions Options(string baseUrl) => new() { BaseUri = new Uri(baseUrl), Limiter = new TokenBucketLimiter(1000, TimeSpan.FromSeconds(1)) };

    private static MetadataCandidate Record(string provider, string id, string title, string author, int? year = 2016, string type = "manga", IReadOnlyDictionary<string, string>? links = null) => new()
    {
        Provider = provider, ExternalId = id, Title = title, Titles = [new MetadataTitle(title, "en", "primary")], Authors = author.Length != 0 ? [author] : [],
        Year = year, MediaType = type, Links = links ?? new Dictionary<string, string>(),
    };

    private static (Sandbox Temp, SqliteDatabase Database, long Entry) Catalogue(string title = "Witch Hat Atelier", string author = "Kamome Shirahama")
    {
        var temp = new Sandbox();
        var database = new SqliteDatabase(new AutoSourcarrSettings { DataDir = temp.Path });
        new SchemaMigrator(database).Initialize();
        MatchingFixtures.Source(database, "1", "Alpha", "en");
        var entry = MatchingFixtures.Entry(database, title, author);
        MatchingFixtures.Record(database, entry, "1", 11, title, author);
        return (temp, database, entry);
    }

    private static string LinkRows(SqliteDatabase database, long entry) => string.Join(',', database.Read(DatabaseFile.Catalog, session =>
        session.Query("SELECT provider,external_id,match_type FROM identity_links WHERE entry_id=$e ORDER BY provider", ("$e", entry)))
        .Select(row => row.Text("provider") + ":" + row.Text("external_id") + ":" + row.Text("match_type").Split(':')[0]));

    public static void Register(TestSuite suite)
    {
        suite.Add("connections metadata providers: the four new types register, are off until enabled and pass their Test against a stub", () =>
        {
            var types = new ConnectionTypes(IntegrationConnectionTypes.All);
            foreach (var id in new[] { "myanimelist", "kitsu", "mangabaka", "bangumi" })
            {
                Check.True(types.Contains(id), "Registered: " + id);
                Check.True(!types.Find(id)!.Multiple && types.Find(id)!.Fields.Any(field => field.Key == MetadataConnectionType.BaseUrlField), id);
            }
            var agents = new List<string>();
            using var handler = new Handler((request, _) =>
            {
                agents.Add(request.Headers.TryGetValues("User-Agent", out var values) ? string.Join(" ", values) : "");
                return Task.FromResult(Json(request.RequestUri!.Host switch
                {
                    "jikan.test" => "{\"data\":[" + JikanManga + "]}",
                    "kitsu.test" => KitsuAnswer,
                    "baka.test" => "{\"status\":200,\"data\":[" + MangaBakaSeries + "]}",
                    _ => "{\"total\":1,\"limit\":1,\"offset\":0,\"data\":[" + BangumiSubject + "]}",
                }));
            });
            foreach (var (type, host) in new (MetadataConnectionType, string)[] { (new MyAnimeListConnectionType(), "jikan"), (new KitsuConnectionType(), "kitsu"), (new MangaBakaConnectionType(), "baka"), (new BangumiConnectionType(), "bangumi") })
            {
                using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(20));
                var result = type.TestAsync(Config(type.Type, ("base_url", "http://" + host + ".test/x")), handler, Options("http://unused.test/"), deadline.Token).GetAwaiter().GetResult();
                Check.True(result.Ok, type.Type + ": " + result.Message);
                Check.True(result.Details!["sample"]!["title"]!.GetValue<string>().Length != 0, type.Type);
            }
            Check.True(agents.Count == 4 && agents.All(agent => agent.Contains("AutoSourcarr", StringComparison.Ordinal) && agent.Contains("github.com", StringComparison.Ordinal)), string.Join("|", agents));

            // Switch on/off (0.6.1): a provider is used only with an enabled connection; the setting names every provider and enables none.
            var enabled = new Dictionary<string, IReadOnlyList<ConnectionConfig>>(StringComparer.Ordinal);
            var settings = new AutoSourcarrSettings { MetadataIdentityProviders = "mangadex,anilist,mangaupdates,kitsu,myanimelist,comicvine,mangabaka,bangumi" };
            using var set = new MetadataProviderSet(type => enabled.TryGetValue(type, out var list) ? list : [], () => settings, new Handler((_, _) => throw new InvalidOperationException("no request expected")));
            Check.Equal("", string.Join(',', set.Current().Select(client => client.Provider)));
            enabled["mangabaka"] = [Config("mangabaka")]; enabled["bangumi"] = [Config("bangumi")]; enabled["myanimelist"] = [Config("myanimelist")]; enabled["kitsu"] = [Config("kitsu")];
            Check.Equal("bangumi,kitsu,mangabaka,myanimelist", string.Join(',', set.Current().Select(client => client.Provider).Order(StringComparer.Ordinal)));
            enabled.Clear();
            Check.Equal("", string.Join(',', set.Current().Select(client => client.Provider)));
        });

        suite.Add("connections metadata providers: a provider the owner took out of METADATA_IDENTITY_PROVIDERS stays off; the setting never enables one", () =>
        {
            using var temp = new Sandbox();
            var listed = "mangadex, AniList, kitsu";
            var store = new ConnectionStore(temp.Path, new ConnectionTypes(MetadataProviderSet.KnownTypes),
                settingValues: () => new Dictionary<string, string?> { ["METADATA_IDENTITY_PROVIDERS"] = listed });
            string Defaults() => string.Join(',', store.List().Connections.Select(item => item.Id).Order(StringComparer.Ordinal));
            Check.Equal("default-anilist,default-mangadex", Defaults());
            Check.True(store.Enabled("mangaupdates").Count == 0 && store.Enabled("kitsu").Count == 0, "excluded stays off, listed alone is not on");
            listed = "";
            Check.Equal("default-anilist,default-mangadex,default-mangaupdates", Defaults());
        });

        suite.Add("connections metadata providers: the three original providers are on by default, the switch in Connections is the only switch", () =>
        {
            using var temp = new Sandbox();
            var store = new ConnectionStore(temp.Path, new ConnectionTypes(MetadataProviderSet.KnownTypes));
            // The default setting names Kitsu and MyAnimeList; removing a provider from it or naming all of them changes nothing.
            var settings = new AutoSourcarrSettings();
            using var set = new MetadataProviderSet(store.Enabled, () => settings, new Handler((_, _) => throw new InvalidOperationException("no request expected")));
            string InUse() => string.Join(',', set.Current().Select(client => client.Provider).Order(StringComparer.Ordinal));
            Check.Equal("anilist,mangadex,mangaupdates", InUse());
            settings = new AutoSourcarrSettings { MetadataIdentityProviders = "kitsu,myanimelist,mangabaka,bangumi" };
            Check.Equal("anilist,mangadex,mangaupdates", InUse());
            settings = new AutoSourcarrSettings();

            // The list shows the true state: three enabled, editable default connections and nothing for the other four.
            var listed = store.List().Connections;
            Check.Equal("default-anilist,default-mangadex,default-mangaupdates", string.Join(',', listed.Select(item => item.Id).Order(StringComparer.Ordinal)));
            Check.True(listed.All(item => item.Enabled && item.Editable && item.Source == "default"), "default connections are on and can be switched");
            Check.True(!File.Exists(Path.Combine(temp.Path, ConfigStore.FileName)), "listing saves nothing");

            // Switching MangaDex off saves a disabled connection and stops its use; switching it on again brings it back.
            var off = store.Update("default-mangadex", store.Revision(), null, false, null);
            Check.True(off.Connection is { Enabled: false, Type: "mangadex", Source: "config" } && !off.FirstSaved, "saved as switched off");
            Check.Equal("anilist,mangaupdates", InUse());
            Check.True(set.SwitchedOn.SetEquals(["anilist", "mangaupdates"]), "switched-on names follow");
            Check.True(store.List().Connections.Single(item => item.Type == "mangadex") is { Enabled: false } view && view.Id == off.Connection!.Id, "one MangaDex row, off");
            Check.True(store.Find("default-mangadex") is null, "no default connection beside a saved one");
            store.Update(off.Connection!.Id, store.Revision(), null, true, null);
            Check.Equal("anilist,mangadex,mangaupdates", InUse());

            // Adding Kitsu enables it; a saved Kitsu connection that is off is not used although the setting names Kitsu.
            var kitsu = store.Add(store.Revision(), "kitsu", null, true, null);
            Check.Equal("anilist,kitsu,mangadex,mangaupdates", InUse());
            store.Update(kitsu.Connection!.Id, store.Revision(), null, false, null);
            Check.Equal("anilist,mangadex,mangaupdates", InUse());

            // A default connection cannot be deleted (nothing is saved); deleting a saved one returns the provider to its default.
            Check.Throws<SettingsConflictException>(() => store.Delete("default-anilist", store.Revision()));
            store.Delete(off.Connection!.Id, store.Revision());
            Check.True(store.Find("default-mangadex") is { Enabled: true }, "back to the default");
            // The edit dialog of a default connection sends the "keep the secret" marker and cleared fields; that saves it as it is.
            var edited = store.Update("default-anilist", store.Revision(), "My AniList", null, JsonNode.Parse("""{"api_token":{"set":true},"base_url":null}""")!.AsObject());
            Check.True(edited.Connection is { Enabled: true, Label: "My AniList", Source: "config" }, "edited default is saved and stays on");
            Check.Equal("anilist,mangadex,mangaupdates", InUse());
        });

        suite.Add("connections metadata providers: Jikan maps a MyAnimeList record, gets by id, and an unknown id is null", () =>
        {
            var paths = new List<string>();
            string? authorization = "unset";
            using var handler = new Handler((request, _) =>
            {
                paths.Add(request.RequestUri!.PathAndQuery); authorization = request.Headers.Authorization?.ToString();
                if (request.RequestUri.AbsolutePath.EndsWith("/manga/404", StringComparison.Ordinal))
                    return Task.FromResult(Json("""{"status":404,"type":"BadResponseException","message":"Resource does not exist","error":"404 on https://myanimelist.net/manga/404/"}""", HttpStatusCode.NotFound));
                return Task.FromResult(Json(request.RequestUri.AbsolutePath.EndsWith("/manga", StringComparison.Ordinal) ? "{\"pagination\":{\"has_next_page\":false},\"data\":[" + JikanManga + "]}" : "{\"data\":" + JikanManga + "}"));
            });
            using var client = new JikanClient(handler, Options("http://jikan-map.test/v4") with { Token = "never-sent", IncludeAdult = false });
            var found = client.SearchAsync("  Berserk ", 3).GetAwaiter().GetResult().Single();
            Check.Equal("/v4/manga?q=Berserk&limit=3&sfw=true", paths[0]);
            Check.True(authorization is null, "Jikan has no sign-in; no token is sent.");
            Check.Equal("myanimelist", found.Provider);
            Check.Equal("2", found.ExternalId);
            Check.Equal("Berserk", found.Title);
            Check.Equal(1989, found.Year);
            Check.Equal("manga", found.MediaType);
            Check.Equal("ongoing", found.Status);
            Check.Equal("Kentarou Miura", found.Authors.Single());
            Check.Equal("https://img.test/2l.jpg", found.CoverUrl);
            Check.Equal("https://myanimelist.net/manga/2/Berserk", found.Url);
            Check.True(found.AlternativeTitles.Contains("ベルセルク") && found.AlternativeTitles.Contains("Berserk: The Prototype"), string.Join("|", found.AlternativeTitles));
            Check.True(found.Genres.Contains("Seinen") && !found.Adult && found.Links.Count == 0, string.Join("|", found.Genres));
            Check.Equal("Berserk", client.GetAsync("2").GetAwaiter().GetResult()!.Title);
            Check.Equal("/v4/manga/2", paths[1]);
            Check.True(client.GetAsync("404").GetAwaiter().GetResult() is null, "An unknown id is null.");
            Check.Throws<ArgumentException>(() => client.GetAsync("berserk").GetAwaiter().GetResult());
            using (var wrong = new Handler((_, _) => Task.FromResult(Json("""{"message":"hello"}"""))))
            using (var other = new JikanClient(wrong, Options("http://jikan-wrong.test/v4/")))
                Check.Throws<MetadataProviderException>(() => other.SearchAsync("Berserk").GetAwaiter().GetResult());
        });

        suite.Add("connections metadata providers: Jikan pacing is 3 per 3 seconds, a 429 is retried after Retry-After and a long one fails clearly", () =>
        {
            var shared = JikanClient.SharedLimiter(JikanClient.DefaultBaseUri);
            Check.Equal(3, shared.Capacity); Check.Equal(TimeSpan.FromSeconds(3), shared.Period); // 1 per second sustained = 60 per minute, burst 3 = 3 per second
            var limiter = new TokenBucketLimiter(3, TimeSpan.FromSeconds(3));
            var calls = 0;
            using var handler = new Handler((_, _) => { Interlocked.Increment(ref calls); return Task.FromResult(Json("{\"data\":[" + JikanManga + "]}")); });
            using var client = new JikanClient(handler, Options("http://jikan-pace.test/v4/") with { Limiter = limiter });
            var burst = Stopwatch.StartNew();
            for (var index = 0; index < 3; index++) client.SearchAsync("Berserk", 1).GetAwaiter().GetResult();
            Check.True(burst.Elapsed < TimeSpan.FromMilliseconds(800), "The first 3 are not delayed: " + burst.ElapsedMilliseconds + " ms");
            var fourth = Stopwatch.StartNew();
            client.SearchAsync("Berserk", 1).GetAwaiter().GetResult();
            Check.True(fourth.Elapsed >= TimeSpan.FromMilliseconds(150), "The 4th request waited: " + fourth.ElapsedMilliseconds + " ms");
            Check.Equal(4, calls);

            var retried = 0;
            using var busy = new Handler((_, _) => Task.FromResult(Interlocked.Increment(ref retried) == 1
                ? Json("""{"status":429,"type":"RateLimitException","message":"You are being rate-limited."}""", (HttpStatusCode)429, [("Retry-After", "1")])
                : Json("{\"data\":[" + JikanManga + "]}")));
            using var patient = new JikanClient(busy, Options("http://jikan-429.test/v4/"));
            var watch = Stopwatch.StartNew();
            Check.Equal(1, patient.SearchAsync("Berserk").GetAwaiter().GetResult().Count);
            Check.True(retried == 2 && watch.Elapsed >= TimeSpan.FromMilliseconds(900), "Retry-After was honoured: " + watch.ElapsedMilliseconds + " ms");

            var blocked = 0;
            using var limited = new Handler((_, _) => { Interlocked.Increment(ref blocked); return Task.FromResult(Json("{}", (HttpStatusCode)429, [("Retry-After", "120")])); });
            foreach (IMetadataProviderClient bounded in new IMetadataProviderClient[]
            {
                new JikanClient(limited, Options("http://jikan-429b.test/v4/") with { MaxRateWait = TimeSpan.FromSeconds(5) }),
                new KitsuClient(limited, Options("http://kitsu-429.test/") with { MaxRateWait = TimeSpan.FromSeconds(5) }),
                new MangaBakaClient(limited, Options("http://baka-429.test/") with { MaxRateWait = TimeSpan.FromSeconds(5) }),
                new BangumiClient(limited, Options("http://bangumi-429.test/") with { MaxRateWait = TimeSpan.FromSeconds(5) }),
            })
                using (bounded)
                {
                    var error = Check.Throws<MetadataRateLimitedException>(() => bounded.SearchAsync("Berserk").GetAwaiter().GetResult());
                    Check.True(error.Message.Contains("retry in 120 s", StringComparison.Ordinal), error.Message);
                }
            Check.Equal(4, blocked);
        });

        suite.Add("connections metadata providers: Kitsu maps titles, staff and its mappings to other providers (manga only)", () =>
        {
            var requests = new List<(string Path, string Accept)>();
            using var handler = new Handler((request, _) =>
            {
                requests.Add((Uri.UnescapeDataString(request.RequestUri!.PathAndQuery), request.Headers.Accept.ToString()));
                if (request.RequestUri.AbsolutePath.EndsWith("/manga/404", StringComparison.Ordinal))
                    return Task.FromResult(Json("""{"errors":[{"title":"Record not found","detail":"The record identified by 404 could not be found.","code":"404","status":"404"}]}""", HttpStatusCode.NotFound));
                var one = JsonNode.Parse(KitsuAnswer)!.AsObject();
                if (request.RequestUri.AbsolutePath.EndsWith("/manga/8", StringComparison.Ordinal)) { var row = one["data"]![0]!.DeepClone(); one["data"] = row; }
                return Task.FromResult(Json(one.ToJsonString()));
            });
            using var client = new KitsuClient(handler, Options("http://kitsu-map.test/api/edge"));
            var found = client.SearchAsync("Berserk", 2).GetAwaiter().GetResult().Single();
            Check.Equal("/api/edge/manga?filter[text]=Berserk&page[limit]=2&include=mappings,staff.person", requests[0].Path);
            Check.Equal("application/vnd.api+json", requests[0].Accept);
            Check.Equal("kitsu", found.Provider);
            Check.Equal("8", found.ExternalId);
            Check.Equal("Berserk", found.Title);
            Check.Equal(1989, found.Year);
            Check.Equal("manga", found.MediaType);
            Check.Equal("ongoing", found.Status);
            Check.Equal("Kentarou Miura", found.Authors.Single());
            Check.Equal("Kentarou Miura", found.Artists.Single());
            Check.Equal("https://media.test/8/original.jpg", found.CoverUrl);
            Check.Equal("https://kitsu.io/manga/berserk", found.Url);
            Check.True(found.AlternativeTitles.Contains("ベルセルク") && found.AlternativeTitles.Contains("Berserk: The Prototype"), string.Join("|", found.AlternativeTitles));
            // The anime mapping (myanimelist/anime 33) is another work: only the manga ids are links.
            Check.Equal("anilist=30002,myanimelist=2", string.Join(',', found.Links.OrderBy(pair => pair.Key, StringComparer.Ordinal).Select(pair => pair.Key + "=" + pair.Value)));
            Check.Equal("2", client.GetAsync("8").GetAwaiter().GetResult()!.Links["myanimelist"]);
            Check.True(client.GetAsync("404").GetAwaiter().GetResult() is null, "An unknown id is null.");
            Check.Throws<ArgumentException>(() => client.GetAsync("berserk").GetAwaiter().GetResult());
        });

        suite.Add("connections metadata providers: MangaBaka maps a series with its source ids, hides adult records when asked and follows a merge once", () =>
        {
            var paths = new List<string>();
            string? authorization = "unset";
            using var handler = new Handler((request, _) =>
            {
                paths.Add(request.RequestUri!.PathAndQuery); authorization = request.Headers.Authorization?.ToString();
                var path = request.RequestUri.AbsolutePath;
                if (path.EndsWith("/search", StringComparison.Ordinal))
                {
                    var adult = JsonNode.Parse(MangaBakaSeries)!.AsObject(); adult["id"] = 7; adult["content_rating"] = "pornographic";
                    var merged = JsonNode.Parse(MangaBakaSeries)!.AsObject(); merged["id"] = 9; merged["state"] = "merged"; merged["merged_with"] = 1668;
                    return Task.FromResult(Json("{\"status\":200,\"pagination\":{\"count\":3},\"data\":[" + MangaBakaSeries + "," + adult.ToJsonString() + "," + merged.ToJsonString() + "]}"));
                }
                if (path.EndsWith("/series/9", StringComparison.Ordinal)) return Task.FromResult(Json("""{"status":200,"data":{"id":9,"state":"merged","merged_with":1668,"title":"Berserk (old)"}}"""));
                if (path.EndsWith("/series/404", StringComparison.Ordinal)) return Task.FromResult(Json("""{"status":404,"message":"Series not found"}""", HttpStatusCode.NotFound));
                return Task.FromResult(Json("{\"status\":200,\"data\":" + MangaBakaSeries + "}"));
            });
            using var client = new MangaBakaClient(handler, Options("http://baka-map.test/") with { Token = "never-sent", IncludeAdult = false });
            var found = client.SearchAsync("Berserk", 5).GetAwaiter().GetResult().Single();
            Check.Equal("/v1/series/search?q=Berserk&limit=5", paths[0]);
            Check.True(authorization is null, "The public endpoints need no key; none is sent.");
            Check.Equal("mangabaka", found.Provider);
            Check.Equal("1668", found.ExternalId);
            Check.Equal("Berserk", found.Title);
            Check.Equal(1989, found.Year);
            Check.Equal("manga", found.MediaType);
            Check.Equal("ongoing", found.Status);
            Check.Equal("Kentarou Miura", found.Authors.Single());
            Check.Equal("https://cdn.test/1668.jpg", found.CoverUrl);
            Check.Equal("Guts hunts demons .", found.Description.Replace("  ", " ", StringComparison.Ordinal));
            Check.True(found.AlternativeTitles.Contains("ベルセルク") && found.AlternativeTitles.Contains("Berserk: The Prototype"), string.Join("|", found.AlternativeTitles));
            Check.True(found.Genres.Contains("dark fantasy"), string.Join("|", found.Genres));
            // Only the providers the app knows become links (Anime-Planet and Shikimori ids are not used).
            Check.Equal("anilist=30002,kitsu=8,mangaupdates=88,myanimelist=2", string.Join(',', found.Links.OrderBy(pair => pair.Key, StringComparer.Ordinal).Select(pair => pair.Key + "=" + pair.Value)));
            Check.Equal("1668", client.GetAsync("9").GetAwaiter().GetResult()!.ExternalId);
            Check.True(paths.Contains("/v1/series/9") && paths.Contains("/v1/series/1668"), string.Join("|", paths));
            Check.True(client.GetAsync("404").GetAwaiter().GetResult() is null, "An unknown id is null.");
            Check.Throws<ArgumentException>(() => client.GetAsync("x").GetAwaiter().GetResult());
        });

        suite.Add("connections metadata providers: Bangumi searches books only and maps names, aliases, people and the year", () =>
        {
            string? body = null, path = null;
            using var handler = new Handler(async (request, token) =>
            {
                if (request.Method == HttpMethod.Post) { path = request.RequestUri!.PathAndQuery; body = await request.Content!.ReadAsStringAsync(token); }
                var absolute = request.RequestUri!.AbsolutePath;
                if (absolute.EndsWith("/subjects/404", StringComparison.Ordinal)) return Json("""{"title":"Not Found","description":"resource can't be found","details":{}}""", HttpStatusCode.NotFound);
                if (absolute.EndsWith("/subjects/12", StringComparison.Ordinal)) return Json("""{"id":12,"type":2,"name":"剣風伝奇ベルセルク","name_cn":"剑风传奇","date":"1997-10-07","platform":"TV"}""");
                return Json(request.Method == HttpMethod.Post ? "{\"total\":1,\"limit\":4,\"offset\":0,\"data\":[" + BangumiSubject + "]}" : BangumiSubject);
            });
            using var client = new BangumiClient(handler, Options("http://bangumi-map.test/") with { IncludeAdult = false });
            var found = client.SearchAsync("Berserk", 4).GetAwaiter().GetResult().Single();
            Check.Equal("/v0/search/subjects?limit=12", path); // 0.6.0: three times the wanted rows, ranked by platform
            var sent = JsonNode.Parse(body!)!;
            Check.Equal("Berserk", sent["keyword"]!.GetValue<string>());
            Check.Equal("[1]", sent["filter"]!["type"]!.ToJsonString());
            Check.True(!sent["filter"]!["nsfw"]!.GetValue<bool>(), body!);
            Check.Equal("bangumi", found.Provider);
            Check.Equal("8", found.ExternalId);
            Check.Equal("ベルセルク", found.Title);
            Check.Equal(1990, found.Year);
            Check.Equal("manga", found.MediaType);
            Check.Equal("三浦建太郎", found.Authors.Single());
            Check.Equal("https://lain.test/l/8.jpg", found.CoverUrl);
            Check.Equal("https://bgm.tv/subject/8", found.Url);
            Check.True(found.AlternativeTitles.Contains("Berserk") && found.AlternativeTitles.Contains("剑风传奇") && found.AlternativeTitles.Contains("烙印勇士"), string.Join("|", found.AlternativeTitles));
            Check.Equal("ベルセルク", client.GetAsync("8").GetAwaiter().GetResult()!.Title);
            Check.True(client.GetAsync("12").GetAwaiter().GetResult() is null, "An anime subject is not a book record.");
            Check.True(client.GetAsync("404").GetAwaiter().GetResult() is null, "An unknown id is null.");
        });

        suite.Add("catalogue metadata identity: a published cross-link is fetched by id instead of searched, and is still checked like any candidate", () =>
        {
            var (temp, database, entry) = Catalogue();
            using var sandbox = temp; using var db = database;
            var links = new Dictionary<string, string> { ["myanimelist"] = "90", ["kitsu"] = "70", ["anilist"] = "50" };
            var mangadex = new Fake("mangadex", _ => [Record("mangadex", "dex-1", "Witch Hat Atelier", "Kamome Shirahama", links: links)], _ => null);
            // MyAnimeList's record 90 agrees; Kitsu's record 70 is by somebody else; AniList does not know id 50.
            var mal = new Fake("myanimelist", _ => throw new InvalidOperationException("searched although a cross-link named the id"),
                id => id == "90" ? Record("myanimelist", "90", "Witch Hat Atelier", "Shirahama Kamome") : null);
            var kitsu = new Fake("kitsu", _ => [], id => Record("kitsu", id, "Witch Hat Atelier", "Xu Yu"));
            var anilist = new Fake("anilist", _ => [], _ => null);
            var settings = new AutoSourcarrSettings { DataDir = temp.Path };
            var resolver = new MetadataIdentityResolver(database, new object(), () => settings, () => [mal, kitsu, anilist, mangadex]);
            var result = resolver.ResolveAsync(entry, force: false, CancellationToken.None).GetAwaiter().GetResult();
            Check.Equal(2, result["matched"]!.GetValue<int>());
            Check.Equal(0, mal.Searches); Check.Equal(1, mal.Gets);
            // Accepted: MangaDex by title, MyAnimeList through the checked link. Refused links are not stored at all.
            Check.Equal("mangadex:dex-1:metadata,myanimelist:90:metadata", LinkRows(database, entry));
            var type = database.Read(DatabaseFile.Catalog, session => session.Scalar("SELECT match_type FROM identity_links WHERE entry_id=$e AND provider='myanimelist'", ("$e", entry))) as string;
            Check.True(type!.StartsWith("metadata:crossref-checked:mangadex title", StringComparison.Ordinal), type);
            var refused = result["crossrefs_refused"]!.AsArray().Select(row => row!["provider"]!.GetValue<string>() + ":" + row["external_id"]!.GetValue<string>() + ":" + row["reason"]!.GetValue<string>()).Order(StringComparer.Ordinal).ToArray();
            Check.Equal(2, refused.Length);
            Check.True(refused[0].StartsWith("anilist:50:the provider does not know this id", StringComparison.Ordinal), refused[0]);
            Check.True(refused[1].StartsWith("kitsu:70:", StringComparison.Ordinal) && refused[1].EndsWith("author conflict", StringComparison.Ordinal), refused[1]);
            // The refused providers were then searched by title like before (and found nothing).
            Check.True(kitsu.Searches >= 1 && anilist.Searches >= 1, "kitsu " + kitsu.Searches + ", anilist " + anilist.Searches);

            // The fetched record is cached under its id: a second resolve fetches nothing.
            var gets = mal.Gets + kitsu.Gets + anilist.Gets;
            resolver.ResolveAsync(entry, force: false, CancellationToken.None).GetAwaiter().GetResult();
            Check.Equal(gets, mal.Gets + kitsu.Gets + anilist.Gets);

            // Without a client for the linked provider the id is kept as before, as an unverified crossref.
            var (temp2, database2, entry2) = Catalogue();
            using var sandbox2 = temp2; using var db2 = database2;
            var alone = new MetadataIdentityResolver(database2, new object(), () => new AutoSourcarrSettings { DataDir = temp2.Path }, () => [mangadex]);
            alone.ResolveAsync(entry2, force: false, CancellationToken.None).GetAwaiter().GetResult();
            Check.Equal("anilist:50:crossref,kitsu:70:crossref,mangadex:dex-1:metadata,myanimelist:90:crossref", LinkRows(database2, entry2));
        });

        suite.Add("catalogue metadata identity: a cross-linked record must clear the title floor and agree with the linking record on creators, year and type", () =>
        {
            var native = new JsonObject { ["titles"] = new JsonArray("Witch Hat Atelier"), ["descriptions"] = new JsonArray("Coco wants to become a witch and follows Qifrey."), ["author"] = "Kamome Shirahama" };
            var publisher = Record("mangadex", "dex-1", "Witch Hat Atelier", "Kamome Shirahama");
            (double Score, string Reason) Score(MetadataCandidate record, MetadataCandidate? from = null) => MetadataIdentityResolver.CrossLinkScore(native, from ?? publisher, record, "", 0.94, 0.82);
            Check.True(Score(Record("myanimelist", "90", "Witch Hat Atelier", "Shirahama Kamome")).Score >= 0.94);
            // The id alone proves nothing: below the 0.94 title floor the record is refused, and a summary does not lower the floor.
            var kitchen = Record("myanimelist", "91", "Witch Hat Atelier Kitchen", "Kamome Shirahama") with { Description = "Coco wants to become a witch and follows Qifrey." };
            Check.Equal(0.0, Score(kitchen).Score);
            Check.True(Score(Record("myanimelist", "90", "Witch Hat Atelier", "Xu Yu")).Reason.EndsWith("author conflict", StringComparison.Ordinal));
            // The entry names no author here: the linking record's creators still have to agree.
            var anonymous = new JsonObject { ["titles"] = new JsonArray("Witch Hat Atelier"), ["descriptions"] = new JsonArray(), ["author"] = "" };
            var creators = MetadataIdentityResolver.CrossLinkScore(anonymous, publisher, Record("kitsu", "70", "Witch Hat Atelier", "Xu Yu"), "", 0.94, 0.82);
            Check.True(creators.Score == 0 && creators.Reason.EndsWith("creator conflict with mangadex", StringComparison.Ordinal), creators.Reason);
            var year = Score(Record("myanimelist", "90", "Witch Hat Atelier", "Kamome Shirahama", year: 2021));
            Check.True(year.Score == 0 && year.Reason.Contains("year conflict with mangadex (2016/2021)", StringComparison.Ordinal), year.Reason);
            Check.True(Score(Record("myanimelist", "90", "Witch Hat Atelier", "Kamome Shirahama", year: 2017)).Score > 0, "one year apart is the same publication");
            var novel = Score(Record("myanimelist", "90", "Witch Hat Atelier", "Kamome Shirahama", type: "light novel"), Record("mangabaka", "5", "Witch Hat Atelier", "Kamome Shirahama"));
            Check.True(novel.Score == 0 && novel.Reason.EndsWith("type conflict with mangabaka (comic/novel)", StringComparison.Ordinal), novel.Reason);
            Check.True(Score(Record("myanimelist", "90", "Witch Hat Atelier", "Kamome Shirahama", year: null, type: "")).Score > 0, "an unknown year or type is no conflict");
        });

        suite.Add("catalogue metadata identity: a timeout on a cross-link fetch is that provider's error, is not cached and is not a refusal", () =>
        {
            var (temp, database, entry) = Catalogue();
            using var sandbox = temp; using var db = database;
            var down = true;
            var mangadex = new Fake("mangadex", _ => [Record("mangadex", "dex-1", "Witch Hat Atelier", "Kamome Shirahama", links: new Dictionary<string, string> { ["myanimelist"] = "90" })], _ => null);
            var mal = new Fake("myanimelist", _ => down ? throw new TimeoutException("myanimelist: no answer within 15 s") : [],
                _ => down ? throw new TimeoutException("myanimelist: no answer within 15 s") : Record("myanimelist", "90", "Witch Hat Atelier", "Kamome Shirahama"));
            var settings = new AutoSourcarrSettings { DataDir = temp.Path };
            var resolver = new MetadataIdentityResolver(database, new object(), () => settings, () => [mangadex, mal]);
            var first = resolver.ResolveAsync(entry, force: false, CancellationToken.None).GetAwaiter().GetResult();
            Check.Equal(1, first["matched"]!.GetValue<int>());
            Check.True(first["provider_errors"]!["myanimelist"]!.GetValue<string>().Contains("no answer within", StringComparison.Ordinal));
            Check.Equal(0, first["crossrefs_refused"]!.AsArray().Count);
            Check.True(database.Read(DatabaseFile.Catalog, session => session.Scalar("SELECT 1 FROM metadata_query_cache WHERE provider='myanimelist'")) is null, "Nothing of the failed provider is cached.");
            // The link itself is kept as an unverified crossref, exactly as before this version.
            Check.Equal("mangadex:dex-1:metadata,myanimelist:90:crossref", LinkRows(database, entry));

            down = false;
            var gets = mal.Gets;
            var second = resolver.ResolveAsync(entry, force: false, CancellationToken.None).GetAwaiter().GetResult();
            Check.Equal(gets + 1, mal.Gets);
            Check.Equal(2, second["matched"]!.GetValue<int>());
            Check.Equal("mangadex:dex-1:metadata,myanimelist:90:metadata", LinkRows(database, entry));
        });

        suite.Add("catalogue metadata identity: a locked link is never replaced by a cross-linked record", () =>
        {
            var (temp, database, entry) = Catalogue();
            using var sandbox = temp; using var db = database;
            database.Write(DatabaseFile.Catalog, session => MetadataIdentityResolver.Upsert(session, entry, Record("myanimelist", "manual-1", "Witch Hat Atelier", ""), 1, "manual", "2026-12-01T00:00:00+00:00", locked: true));
            var mangadex = new Fake("mangadex", _ => [Record("mangadex", "dex-1", "Witch Hat Atelier", "Kamome Shirahama", links: new Dictionary<string, string> { ["myanimelist"] = "90" })], _ => null);
            var mal = new Fake("myanimelist", _ => [], _ => Record("myanimelist", "90", "Witch Hat Atelier", "Kamome Shirahama"));
            var settings = new AutoSourcarrSettings { DataDir = temp.Path };
            new MetadataIdentityResolver(database, new object(), () => settings, () => [mangadex, mal]).ResolveAsync(entry, force: false, CancellationToken.None).GetAwaiter().GetResult();
            Check.Equal("mangadex:dex-1:metadata,myanimelist:manual-1:manual", LinkRows(database, entry));
        });

        suite.Add("catalogue metadata identity: an id of a new provider never links two editions by id alone", () =>
        {
            static JsonObject Entry(string[] titles, string color, params (string Provider, string Id)[] ids) => new()
            {
                ["titles"] = new JsonArray(titles.Select(title => (JsonNode?)title).ToArray()), ["author"] = "Same Author", ["color_mode"] = color, ["media_mode"] = "unknown",
                ["normalized_titles"] = new JsonArray(titles.Select(title => (JsonNode?)AutoSourcarr.Core.Matching.TextMatcher.NormalizeTitle(title)).ToArray()),
                ["identity_details"] = new JsonArray(ids.Select(pair => (JsonNode)new JsonObject { ["provider"] = pair.Provider, ["external_id"] = pair.Id, ["confidence"] = 0.97, ["match_type"] = "metadata:crossref-checked:mangadex title 100%", ["locked"] = false }).ToArray()),
                ["identities"] = new JsonArray(ids.Select(pair => (JsonNode)new JsonArray(pair.Provider, pair.Id)).ToArray()),
            };
            var gate = new MetadataIdentityGate(new TextAutomaticMatchGate());
            foreach (var provider in new[] { "myanimelist", "kitsu", "mangabaka", "bangumi" })
            {
                // The colour edition and the monochrome edition carry the same work id: that id does not merge them.
                Check.True(!gate.Decide(Entry(["The Long Journey Home"], "colored", (provider, "2")), Entry(["The Long Journey Home"], "monochrome", (provider, "2"))).Eligible, provider + ": colour/monochrome");
                Check.True(!gate.Decide(Entry(["The Long Journey Home"], "unknown", (provider, "2")), Entry(["The Long Journey Home (Colored)"], "unknown", (provider, "2"))).Eligible, provider + ": (Colored) title");
                // The same id without a common distinctive title proves nothing either.
                Check.True(!gate.Decide(Entry(["The Long Journey Home"], "unknown", (provider, "2")), Entry(["A Different Story Entirely"], "unknown", (provider, "2"))).Eligible, provider + ": id alone");
                // Different ids of one provider are different works, whatever the titles say (same rule as the existing providers).
                var conflict = gate.Decide(Entry(["The Long Journey Home"], "unknown", (provider, "2")), Entry(["The Long Journey Home"], "unknown", (provider, "3")));
                Check.True(!conflict.Eligible && conflict.Reason == "different " + provider + " identities (2 / 3)", conflict.Reason);
            }
        });
    }
}

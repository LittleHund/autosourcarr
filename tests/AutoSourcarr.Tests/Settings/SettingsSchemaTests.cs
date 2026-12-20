using System.Text.Json;
using System.Text.Json.Nodes;
using AutoSourcarr.Core.Catalogue;
using AutoSourcarr.Core.Diagnostics;
using AutoSourcarr.Core.Persistence;
using AutoSourcarr.Core.Settings;

namespace AutoSourcarr.Tests;

public static class SettingsSchemaTests
{
    public static void Register(TestSuite suite)
    {
        suite.Add("settings schema: every setting has group, description, type, Compose variable; wizard fields keep their step", () =>
        {
            Check.Equal(AutoSourcarrSettings.Definitions.Count, SettingsSchema.Entries.Count);
            foreach (var entry in SettingsSchema.Entries)
            {
                Check.True(entry.Group.Length > 0 && entry.Description.Length > 10 && entry.Label.Length > 0 && entry.Type.Length > 0, entry.Key);
                Check.Equal(entry.Key, entry.ComposeVariable);
                Check.True(!entry.Secret || entry.Default is null, "Secret defaults are never shown: " + entry.Key);
                if (SetupFields.ByKey.ContainsKey(entry.Key))
                    Check.True(entry.WizardStep is { Length: > 0 }, "Wizard step for " + entry.Key);
            }
            Check.Equal("EXTENSION_STORES", string.Join(',', SettingsSchema.WizardOnlyKeys));
            Check.True(SettingsSchema.ByKey["TZ"].ComposeRecommended && !SettingsSchema.ByKey["BROWSE_PAGE_SIZE"].ComposeRecommended);
            Check.Equal("0.94", SettingsSchema.ByKey["AUTO_MATCH_THRESHOLD"].Default);
            Check.True(SettingsSchema.ByKey["ADMIN_TOKEN"].Secret && SettingsSchema.ByKey["ADMIN_TOKEN"].Type == "secret");
            var markdown = SettingsSchema.Markdown();
            Check.True(markdown.Contains("| `TZ` |", StringComparison.Ordinal) && markdown.Contains("## Compose overrides", StringComparison.Ordinal));
            Check.True(markdown.Split('\n').Count(line => line.StartsWith("| `", StringComparison.Ordinal)) == SettingsSchema.Entries.Count, "One row per setting.");
        });

        suite.Add("settings editor: values are normalized by type and limits before anything is written", () =>
        {
            static string? N(string key, string json) => SettingsEditor.Normalize(SettingsSchema.ByKey[key], JsonDocument.Parse(json).RootElement);
            Check.Equal("true", N("AUTOMATIC_DUPLICATE_MATCHING", "true"));
            Check.Equal("false", N("BACKGROUND_DEDUP_ON_STARTUP", "\"off\""));
            Check.Equal("75", N("BROWSE_PAGE_SIZE", "75"));
            Check.Equal("75", N("BROWSE_PAGE_SIZE", "\"75\""));
            Check.Throws<SettingsValidationException>(() => N("BROWSE_PAGE_SIZE", "1.5"));
            Check.Throws<SettingsValidationException>(() => N("BROWSE_PAGE_SIZE", "501"));
            Check.Equal("0.97", N("AUTO_MATCH_THRESHOLD", "0.97"));
            Check.Throws<SettingsValidationException>(() => N("AUTO_MATCH_THRESHOLD", "0.9"));
            Check.Equal("http://suwayomi:4567", N("MAIN_SUWAYOMI_URL", "\" http://suwayomi:4567/ \""));
            Check.Throws<SettingsValidationException>(() => N("MAIN_SUWAYOMI_URL", "\"http://user:pass@suwayomi\""));
            Check.Throws<SettingsValidationException>(() => N("MAIN_SUWAYOMI_URL", "\"http://suwayomi/?token=1\""));
            Check.Equal("en,ja", N("SOURCE_LANGUAGES", "\"EN, ja, en\""));
            Check.Throws<SettingsValidationException>(() => N("METADATA_IDENTITY_PROVIDERS", "\"mangadex,unknown\""));
            Check.Throws<SettingsValidationException>(() => N("REPAIR_AI_PROVIDER", "\"somebody\""));
            Check.Throws<SettingsValidationException>(() => N("AUTOSOURCARR_READER_API_TOKEN", "\"short\""));
            Check.Throws<SettingsValidationException>(() => N("APP_SERVICES_MODE", "\"sideways\""));
            Check.Throws<SettingsValidationException>(() => N("TZ", "\"line\\nbreak\""));
            Check.Equal(null, N("TZ", "null"));
        });

        suite.Add("settings editor: external sign-in needs AUTH_TRUSTED_PROXIES; loopback is refused, a proxy subnet is saved (phase 13 audit)", () =>
        {
            using var temp = new Sandbox();
            var editor = new SettingsEditor(temp.Path, () => new AutoSourcarrSettings(), new Dictionary<string, string?>());
            static Dictionary<string, JsonElement> Changes(string json) => JsonSerializer.Deserialize<Dictionary<string, JsonElement>>(json)!;
            var missing = Check.Throws<SettingsValidationException>(() => editor.Save(Changes("""{"AUTH_METHOD":"external"}"""), editor.Revision()));
            Check.True(missing.Message.Contains("AUTH_TRUSTED_PROXIES", StringComparison.Ordinal), missing.Message);
            var loopback = Check.Throws<SettingsValidationException>(() => editor.Save(Changes("""{"AUTH_METHOD":"external","AUTH_TRUSTED_PROXIES":"127.0.0.1"}"""), editor.Revision()));
            Check.True(loopback.Message.Contains("loopback", StringComparison.Ordinal), loopback.Message);
            var saved = editor.Save(Changes("""{"AUTH_METHOD":"external","AUTH_TRUSTED_PROXIES":"172.18.0.0/16"}"""), editor.Revision());
            Check.True(saved.ChangedKeys.Contains("AUTH_TRUSTED_PROXIES"), string.Join(',', saved.ChangedKeys));
        });

        suite.Add("settings editor: one transaction saves once; stale revisions and combination rules refuse without writing", () =>
        {
            using var temp = new Sandbox();
            var running = new AutoSourcarrSettings { AppServicesMode = "external" };
            var editor = new SettingsEditor(temp.Path, () => running, new Dictionary<string, string?> { ["TZ"] = "UTC" });
            static Dictionary<string, JsonElement> Changes(string json) =>
                JsonSerializer.Deserialize<Dictionary<string, JsonElement>>(json)!;
            var first = editor.Revision();
            var transaction = Guid.NewGuid().ToString();
            var saved = editor.Save(Changes("""{"TZ":"Europe/Berlin","FUZZY_REVIEW_THRESHOLD":0.8}"""), first, transaction);
            Check.Equal("FUZZY_REVIEW_THRESHOLD,TZ", string.Join(',', saved.ChangedKeys));
            Check.Equal("", string.Join(',', saved.OverriddenByEnvironment)); // saved in the app: the app decides, not Compose
            Check.True(!editor.OverriddenByEnvironment("TZ") && editor.ManagedKeys().Contains("TZ"));
            Check.Throws<SettingsValidationException>(() => editor.Save(Changes("""{"DATABASE_DIR":"/elsewhere"}"""), editor.Revision()));
            Check.Equal("settings.FUZZY_REVIEW_THRESHOLD: added|settings.TZ: added", string.Join('|', saved.Changes));
            var again = editor.Save(Changes("""{"TZ":"Europe/Berlin"}"""), first, transaction);
            Check.Equal(saved.Revision, again.Revision);
            Check.Equal(transaction, editor.SetupState()!.Transaction);
            Check.Throws<SettingsConflictException>(() => editor.Save(Changes("""{"TZ":"UTC"}"""), first));
            var revision = editor.Revision();
            Check.Throws<SettingsValidationException>(() => editor.Save(Changes("""{"FUZZY_REVIEW_THRESHOLD":0.99}"""), revision));
            Check.Throws<SettingsValidationException>(() => editor.Save(Changes("""{"REPAIR_AI_PROVIDER":"openai"}"""), revision));
            Check.Throws<SettingsValidationException>(() => editor.Save(Changes("""{"BACKGROUND_SOURCE_CONCURRENCY":8}"""), revision));
            Check.Equal(revision, editor.Revision());
            var unchanged = editor.Save(Changes("""{"TZ":"Europe/Berlin"}"""), revision);
            Check.Equal(0, unchanged.ChangedKeys.Count);
        });

        suite.Add("settings startup: once config.json exists, old env-file wizard values no longer override it", () =>
        {
            using var temp = new Sandbox();
            var root = Path.Combine(temp.Path, "config");
            Directory.CreateDirectory(root);
            File.WriteAllText(Path.Combine(root, "autosourcarr.env"), "TZ=Asia/Tokyo\n");
            File.WriteAllText(Path.Combine(root, "setup-state.json"), """{"completed":true,"managed_keys":["TZ"]}""");
            var environment = new Dictionary<string, string?>(StringComparer.Ordinal) { ["SETTINGS_CONFIG_DIR"] = root };
            Check.Equal("Asia/Tokyo", StartupConfigurationLoader.Load(temp.Path, environment).Settings.Tz);
            var editor = new SettingsEditor(root, () => new AutoSourcarrSettings(), environment);
            editor.Save(JsonSerializer.Deserialize<Dictionary<string, JsonElement>>("""{"TZ":"Europe/Lisbon"}""")!, editor.Revision());
            Check.Equal("Europe/Lisbon", StartupConfigurationLoader.Load(temp.Path, environment).Settings.Tz);
            // A leftover env_file injection cannot undo a value saved in the app ...
            environment["TZ"] = "Asia/Tokyo";
            Check.Equal("Europe/Lisbon", StartupConfigurationLoader.Load(temp.Path, environment).Settings.Tz);
            // ... but it does decide settings you never saved in the app, and "Use default" hands TZ back to Compose.
            environment["BROWSE_PAGE_SIZE"] = "33";
            Check.Equal(33, StartupConfigurationLoader.Load(temp.Path, environment).Settings.BrowsePageSize);
            editor.Save(JsonSerializer.Deserialize<Dictionary<string, JsonElement>>("""{"TZ":null}""")!, editor.Revision());
            Check.Equal("Asia/Tokyo", StartupConfigurationLoader.Load(temp.Path, environment).Settings.Tz);

            // With source-host.env present the wizard's repository list goes there (the source engine reads it until phase 4).
            File.WriteAllText(Path.Combine(root, "source-host.env"), "EXTENSION_STORES='[\"https://old.example/index.min.json\"]'\n");
            Check.Equal("https://old.example/index.min.json", string.Join(',', editor.ExtensionRepositories()));
            editor.Save(JsonSerializer.Deserialize<Dictionary<string, JsonElement>>("""{"EXTENSION_STORES":["https://new.example/index.min.json"]}""")!, editor.Revision());
            Check.True(File.ReadAllText(Path.Combine(root, "source-host.env")).Contains("https://new.example/index.min.json", StringComparison.Ordinal));
            Check.Equal("https://new.example/index.min.json", string.Join(',', editor.ExtensionRepositories()));
        });

        suite.Add("settings update notice: changed defaults, removed and now-invalid settings are listed by key only", () =>
        {
            using var temp = new Sandbox();
            var store = new ConfigStore(temp.Path);
            Check.True(UpdateNotices.Check(temp.Path, "0.5.0") is null, "No config.json: nothing to report.");
            var defaults = SettingsSchema.Entries.Where(entry => !entry.Secret).ToDictionary(entry => entry.Key, entry => entry.Default ?? "", StringComparer.Ordinal);
            defaults["BROWSE_PAGE_SIZE"] = "40";
            defaults["AUTO_MATCH_THRESHOLD"] = "0.90";
            store.WriteDocument(new ConfigDocument
            {
                Settings = new ConfigSection { Values = { ["AUTO_MATCH_THRESHOLD"] = "0.97", ["OLD_SETTING"] = "x", ["SOURCE_ENGINE_MODE"] = "sideways" } },
                Update = new ConfigUpdateRecord { AppVersion = "0.4.4", Defaults = defaults }
            });
            var notice = UpdateNotices.Check(temp.Path, "0.5.0") ?? throw new InvalidOperationException("Expected a notice.");
            Check.Equal("BROWSE_PAGE_SIZE:default_changed|OLD_SETTING:removed|SOURCE_ENGINE_MODE:must_change",
                string.Join('|', notice.Items.Select(item => item.Key + ":" + item.Kind)));
            Check.True(notice.Items.All(item => !item.Message.Contains("sideways", StringComparison.Ordinal)), "Saved values never appear.");
            Check.True(UpdateNotices.Check(temp.Path, "0.5.0") is null, "Same version: no new notice.");
            Check.Equal("0.4.4", UpdateNotices.Current(temp.Path)!.FromVersion);
            Check.True(UpdateNotices.Dismiss(temp.Path) && UpdateNotices.Current(temp.Path) is null);
            Check.Equal("0.97", store.Load().Settings["AUTO_MATCH_THRESHOLD"]);
        });

        suite.Add("settings reader check: same codes as the 0.4.x reader build contract", () =>
        {
            var token = new string('a', 40);
            var ok = ReaderConfigCheck.Evaluate(new Dictionary<string, string?> { ["AUTOSOURCARR_READER_API_TOKEN"] = token, ["AUTOSOURCARR_PUBLIC_URL"] = "https://manga.example.org" });
            Check.True(ok.Ready && ok.ExitCode == 0 && ok.Errors.Count == 0);
            var missing = ReaderConfigCheck.Evaluate(new Dictionary<string, string?>());
            Check.Equal("12,14", string.Join(',', missing.Errors.Select(error => error.Code)));
            var docker = ReaderConfigCheck.Evaluate(new Dictionary<string, string?> { ["AUTOSOURCARR_READER_API_TOKEN"] = token, ["AUTOSOURCARR_PUBLIC_URL"] = "https://autosourcarr" });
            Check.Equal(11, docker.ExitCode);
            var quoted = ReaderConfigCheck.Evaluate(new Dictionary<string, string?> { ["AUTOSOURCARR_READER_API_TOKEN"] = token, ["AUTOSOURCARR_PUBLIC_URL"] = "https://x.org/$HOME" });
            Check.Equal(14, quoted.ExitCode);
            var port = ReaderConfigCheck.Evaluate(new Dictionary<string, string?> { ["AUTOSOURCARR_READER_API_TOKEN"] = token, ["AUTOSOURCARR_PUBLIC_URL"] = "https://manga.example.org", ["AUTOSOURCARR_INTERNAL_URL"] = "http://autosourcarr:9000" });
            Check.True(port.Ready && port.Warnings.Count == 1);
        });

        suite.Add("reader access check: an HTTP or LAN install is not a problem; no key, or an address no phone can reach, is (0.6.0)", () =>
        {
            var lan = ReaderConfigCheck.Access("http://192.168.1.10:8282/", null, readerKeys: true);
            Check.True(lan.Ready && lan.HasKey && lan.AddressUsable && lan.Problems.Count == 0, "HTTP on the LAN with a reader key is ready");
            Check.Equal("http://192.168.1.10:8282", lan.Address);
            Check.Equal(1, lan.Notes.Count);
            Check.True(ReaderConfigCheck.Access("https://manga.example", new string('a', 40), readerKeys: false) is { Ready: true, Notes.Count: 0 }, "HTTPS with the shared token is ready");
            var noKey = ReaderConfigCheck.Access("http://127.0.0.1:8282", "", readerKeys: false);
            Check.True(!noKey.Ready && noKey.Problems.Count == 1 && noKey.Problems[0].Code == 12, "without a key only the missing key is told");
            foreach (var address in new[] { "http://127.0.0.1:8282", "http://localhost:8282", "http://autosourcarr:8282", "", "not an address" })
            {
                var unreachable = ReaderConfigCheck.Access(address, null, readerKeys: true);
                Check.True(!unreachable.Ready && !unreachable.AddressUsable && unreachable.Problems.Single().Key == ReaderConfigCheck.Public, "a phone cannot use: " + address);
            }
        });

        suite.Add("status stats storage: the data folder is counted without the library folder; database files are counted (0.6.0)", () =>
        {
            using var temp = new Sandbox();
            var settings = new AutoSourcarrSettings { DataDir = temp.Path };
            using var database = new SqliteDatabase(settings);
            new SchemaMigrator(database).Initialize();
            Directory.CreateDirectory(Path.Combine(temp.Path, "library", "Alpha"));
            File.WriteAllBytes(Path.Combine(temp.Path, "library", "Alpha", "Ch.001.cbz"), new byte[5000]);
            Directory.CreateDirectory(Path.Combine(temp.Path, "logs"));
            File.WriteAllBytes(Path.Combine(temp.Path, "logs", "a.log"), new byte[30]);
            var stats = new CatalogueStatusStats(database, () => settings);
            stats.RefreshStorageAsync().GetAwaiter().GetResult();
            var storage = stats.Build()["storage"]!.AsObject();
            var files = storage["database_files"]!.GetValue<int>();
            Check.True(files >= 2, "both databases are counted as files");
            Check.True(storage["scanning"]!.GetValue<bool>() == false, "counted");
            // Databases live in the data folder here: total = data folder (databases and the log), never the CBZ.
            var total = storage["total_bytes"]!.GetValue<long>();
            Check.Equal(storage["data_bytes"]!.GetValue<long>(), total);
            Check.True(total >= 30 + storage["database_bytes"]!.GetValue<long>(), "the total includes the databases and the log");
            Check.Equal(storage["data_files"]!.GetValue<long>(), storage["total_files"]!.GetValue<long>());
            var withLibrary = new CatalogueStatusStats(database, () => settings with { LibraryDir = Path.Combine(temp.Path, "elsewhere") });
            withLibrary.RefreshStorageAsync().GetAwaiter().GetResult();
            var counted = withLibrary.Build()["storage"]!.AsObject();
            Check.Equal(storage["data_files"]!.GetValue<long>() + 1, counted["data_files"]!.GetValue<long>());
            Check.True(counted["data_bytes"]!.GetValue<long>() >= storage["data_bytes"]!.GetValue<long>() + 5000 - 64 * 1024, "the same folder counted with its CBZ is larger");
            Check.Equal(0L, storage["library_bytes"]!.GetValue<long>());
        });

        suite.Add("status stats review badges: open identity reviews and unreviewed mixed entries are counted (0.6.0)", () =>
        {
            using var temp = new Sandbox();
            var settings = new AutoSourcarrSettings { DataDir = temp.Path };
            using var database = new SqliteDatabase(settings);
            new SchemaMigrator(database).Initialize();
            var empty = new CatalogueStatusStats(database, () => settings).Build()["catalog"]!;
            Check.Equal(0L, empty["identity_reviews_open"]!.GetValue<long>());
            Check.Equal(0L, empty["mixed_entries_needs_review"]!.GetValue<long>());
            database.Write(DatabaseFile.Catalog, session =>
            {
                // Entry 1 has two links to review (counted once), entry 2 a confirmed one (not open).
                session.Execute("INSERT INTO portable_identity_reviews VALUES (1,'ref-a','needs-review','h','','t'),(1,'ref-b','needs-review','h','','t'),(2,'ref-c','confirmed','h','','t')");
                // Three findings: one open, one open but already reviewed, one without a conflict.
                session.Execute("""
                    INSERT INTO mixed_entry_findings(entry_id,fingerprint,state,evidence_count,record_count,partial,preferred_title,sort_title,search_text,evidence_json,checked_at)
                    VALUES (1,'f1','needs_review',1,2,0,'A','a','a','[]','t'),(2,'f2','needs_review',1,2,0,'B','b','b','[]','t'),(3,'f3','no_conflict',0,2,0,'C','c','c','[]','t')
                    """);
                return session.Execute("INSERT INTO mixed_entry_reviews(fingerprint,entry_id_hint,reviewed_at) VALUES ('f2',2,'t')");
            });
            var counted = new CatalogueStatusStats(database, () => settings).Build()["catalog"]!;
            Check.Equal(1L, counted["identity_reviews_open"]!.GetValue<long>());
            Check.Equal(1L, counted["mixed_entries_needs_review"]!.GetValue<long>());
        });

        suite.Add("status stats and runtime metrics: counts from both databases, bounded timing samples", () =>
        {
            using var temp = new Sandbox();
            var settings = new AutoSourcarrSettings { DataDir = temp.Path };
            using var database = new SqliteDatabase(settings);
            new SchemaMigrator(database).Initialize();
            database.Write(DatabaseFile.Catalog, session => session.Execute(
                "INSERT INTO entries(id, preferred_title, status, created_at, updated_at) VALUES (1,'A',1,'t','t'),(2,'B',2,'t','t')"));
            Directory.CreateDirectory(Path.Combine(temp.Path, "cover-cache"));
            File.WriteAllBytes(Path.Combine(temp.Path, "cover-cache", "1.img"), new byte[10]);
            var stats = new CatalogueStatusStats(database, () => settings).SnapshotAsync().GetAwaiter().GetResult();
            Check.Equal(2L, stats["catalog"]!["entries"]!.GetValue<long>());
            Check.Equal(2L, stats["catalog"]!["unmatched_entries"]!.GetValue<long>());
            Check.Equal(1L, stats["catalog"]!["publication_statuses"]!["Ongoing"]!.GetValue<long>());
            Check.Equal(10L, stats["cache"]!["cover_bytes"]!.GetValue<long>());
            Check.Equal(0L, stats["chapters"]!["virtual_chapters"]!.GetValue<long>());
            Check.True(stats["storage"]!["database_bytes"]!.GetValue<long>() > 0);

            var metrics = new RuntimeMetrics();
            for (var index = 0; index < 200; index++)
                using (metrics.Phase("projection")) { }
            using (metrics.Phase("quality_decode", 100))
                Check.Equal(100L, metrics.Snapshot().Decode.EncodedBytes);
            var row = metrics.Snapshot().Phases.Single(phase => phase.Phase == "projection");
            Check.True(row.Count == 200 && row.Samples == RuntimeMetrics.SamplesPerPhase && row.P50Ms is not null);
            Check.Equal(0L, metrics.Snapshot().Decode.Active);
            Check.Throws<ArgumentException>(() => metrics.Phase("https://example.org"));
        });
    }
}

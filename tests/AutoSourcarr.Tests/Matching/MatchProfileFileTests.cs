using System.Net;
using System.Text;
using System.Text.Json.Nodes;
using AutoSourcarr.Api;
using AutoSourcarr.Core.Compatibility;
using AutoSourcarr.Core.Matching.Decisions;
using AutoSourcarr.Core.Matching.Scoring;
using AutoSourcarr.Core.Persistence;
using AutoSourcarr.Core.Settings;
using AutoSourcarr.Core.Sources.Configuration;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;

namespace AutoSourcarr.Tests.Matching;

/// <summary>0.6.1 (MAT-7): matching profile files — export, strict reading, the preview, the whole-file refusals and the import.</summary>
public static class MatchProfileFileTests
{
    private sealed class World : IDisposable
    {
        private readonly Sandbox _temp = new();
        public SqliteDatabase Database { get; }
        public InMemoryDecisionLog Log { get; } = new();
        public object Gate { get; } = new();
        public MatchingPresetStore Presets { get; }
        public MatchingPolicyStore Policies { get; }
        public MatchProfileExchange Files { get; }
        public int RuleNotices { get; private set; }

        public World(params string[] sources)
        {
            Database = new SqliteDatabase(new AutoSourcarrSettings { DataDir = _temp.Path });
            new SchemaMigrator(Database).Initialize();
            foreach (var id in sources.Length > 0 ? sources : ["1001", "1002", "1003"]) MatchingFixtures.Source(Database, id, "Source " + id, "en");
            Presets = new MatchingPresetStore(Database, Gate, Log);
            Policies = new MatchingPolicyStore(Database, Gate, Log, committed: _ => RuleNotices++);
            Files = new MatchProfileExchange(Presets, Policies);
        }

        public string Group(string name) => Database.Write(DatabaseFile.Catalog, session =>
        {
            session.Execute("INSERT INTO source_groups(name,priority,created_at,updated_at) VALUES($name,5,'x','x')", ("$name", name));
            return Convert.ToString(session.Scalar("SELECT last_insert_rowid()"), System.Globalization.CultureInfo.InvariantCulture)!;
        });

        public void Rule(string scope, string subject, string direction, JsonObject rule) =>
            Policies.Write(new MatchingRuleKey(scope, subject, direction), rule, MatchingRuleConfiguration.Revision(Policies.Rules()), DecisionActor.User("owner"), "fixture");

        public void Profile(string name, string kind, JsonObject value)
        {
            var body = new JsonObject { ["revision"] = Presets.Configuration()["preset_revision"]!.GetValue<string>(), ["name"] = name, ["description"] = "About " + name };
            if (kind == "custom") body["rule"] = value; else { body["kind"] = kind; body["settings"] = value; }
            Presets.Save(body, null, DecisionActor.User("owner"));
        }

        /// <summary>Saved profiles (without local ids) and rules by subject, as comparable text.</summary>
        public string Rules()
        {
            var saved = Presets.Profiles().Where(profile => !profile.Builtin).OrderBy(profile => profile.Name, StringComparer.Ordinal)
                .Select(profile => profile.Name + "|" + profile.Description + "|" + profile.Kind + "|" + MatchProfileFile.Canonical(profile.Rule)!.ToJsonString() + "|" + MatchProfileFile.Canonical(profile.Settings)!.ToJsonString());
            var groups = Database.Read(DatabaseFile.Catalog, session => session.Query("SELECT id,name FROM source_groups").ToDictionary(row => row.Text("id"), row => row.Text("name")));
            var rules = Policies.Rules().OrderBy(pair => pair.Key.Scope + pair.Key.Direction, StringComparer.Ordinal)
                .Select(pair => pair.Key.Scope + ":" + (pair.Key.Scope == "group" ? groups[pair.Key.Subject] : pair.Key.Subject) + ":" + pair.Key.Direction + "=" + MatchProfileFile.Canonical(pair.Value)?.ToJsonString())
                .OrderBy(text => text, StringComparer.Ordinal);
            return string.Join("\n", saved.Concat(rules));
        }

        /// <summary>Every row of every table an import must never touch.</summary>
        public string Untouched() => Database.Read(DatabaseFile.Catalog, session =>
        {
            var text = new StringBuilder();
            foreach (var table in session.Query("SELECT name FROM sqlite_master WHERE type='table' AND name NOT LIKE 'sqlite_%' ORDER BY name").Select(row => row.Text("name")))
            {
                if (table is "matching_presets" or "matching_policies" or "decision_log") continue;
                text.Append(table).Append('\n');
                foreach (var row in session.Query("SELECT * FROM \"" + table + "\"" + (table == "settings" ? " WHERE key<>'" + MatchingPresetStore.SettingsKey + "'" : "")))
                    text.Append(string.Join("|", row.Select(pair => pair.Key + "=" + Convert.ToString(pair.Value, System.Globalization.CultureInfo.InvariantCulture)))).Append('\n');
            }
            return text.ToString();
        });

        public void Dispose() { Database.Dispose(); _temp.Dispose(); }
    }

    private static JsonObject Rule(double title, params (string Check, double Value)[] more)
    {
        var checks = new JsonObject { ["title"] = title };
        foreach (var (check, value) in more) checks[check] = value;
        return new JsonObject { ["enabled"] = true, ["checks"] = checks };
    }

    private static byte[] Bytes(JsonNode file) => Encoding.UTF8.GetBytes(file.ToJsonString(new System.Text.Json.JsonSerializerOptions { WriteIndented = true }));

    private static JsonObject File(World world, string name = "Shared rules") => (JsonObject)world.Files.Export(name, "For friends")["file"]!.DeepClone();

    private static JsonObject Import(World world, byte[] raw, string fileName = "shared.json")
    {
        var preview = world.Files.Preview(raw);
        Check.True(preview["refused"]!.GetValue<bool>() is false, "refused: " + preview["refusals"]!.ToJsonString());
        return world.Files.Apply(raw, preview["preview_token"]!.GetValue<string>(), fileName, DecisionActor.User("owner"));
    }

    /// <summary>A file with one custom profile whose rule is replaced by <paramref name="change"/>.</summary>
    private static string[] Refusals(World world, Action<JsonObject> change)
    {
        var file = MatchProfileFile.Header("Bad share", "", DateTimeOffset.UtcNow);
        file["profiles"] = new JsonArray(new JsonObject { ["name"] = "Good one", ["kind"] = "custom", ["rule"] = Rule(.97) });
        file["rules"] = new JsonArray(new JsonObject { ["scope"] = "source", ["source"] = new JsonObject { ["id"] = "1001", ["name"] = "Source 1001", ["lang"] = "en" }, ["direction"] = "external", ["rule"] = Rule(.98) });
        change(file);
        var raw = Bytes(file); var before = world.Rules();
        var preview = world.Files.Preview(raw);
        Check.True(preview["refused"]!.GetValue<bool>(), "the file must be refused");
        Check.True(preview["preview_token"] is null && preview["can_apply"]!.GetValue<bool>() is false, "a refused file has no token");
        // Refused whole: applying it changes nothing, not even the valid profile beside the bad value.
        Check.Equal(400, Check.Throws<MatchingProfileException>(() => world.Files.Apply(raw, new string('0', 64), "bad.json", DecisionActor.User("owner"))).Status);
        Check.Equal(before, world.Rules());
        return preview["refusals"]!.AsArray().Select(reason => reason!.GetValue<string>()).ToArray();
    }

    public static void Register(TestSuite suite)
    {
        suite.Add("matching profile file: the format is profile format 3 of the compatibility list and holds no instance data", () =>
        {
            var list = CompatibilityList.Current;
            Check.Equal(MatchProfileFile.FileVersion, list.ProfileFormat);
            // The version that introduced profile format 3; it does not move with later releases.
            Check.Equal("0.6.1", list.ProfileReaderAppVersion(MatchProfileFile.FileVersion) ?? "");
            using var world = new World("1001", "1002", "-1");
            var group = world.Group("Official");
            world.Profile("Careful", "simple", new JsonObject { ["strict_titles"] = true, ["require_creators"] = true });
            world.Rule("source", "1001", "external", Rule(.98, ("author", .9)));
            world.Rule("source", "-1", "internal", Rule(.99));
            world.Rule("group", group, "internal", new JsonObject { ["enabled"] = false, ["checks"] = new JsonObject() });
            var exported = world.Files.Export("  Shared rules ", "For friends");
            var file = (JsonObject)exported["file"]!;
            Check.Equal("autosourcarr-match-profile", file["format"]!.GetValue<string>()); Check.Equal(3, file["profile_format"]!.GetValue<int>());
            Check.Equal(CompatibilityList.RunningVersion, file["app_version"]!.GetValue<string>()); Check.Equal("Shared rules", file["name"]!.GetValue<string>());
            Check.Equal("For friends", file["description"]!.GetValue<string>()); Check.True(DateTimeOffset.TryParse(file["exported_at"]!.GetValue<string>(), out _));
            Check.Equal(1, exported["profiles"]!.GetValue<int>()); Check.Equal(2, exported["rules"]!.GetValue<int>());
            // The local source has no portable id: its rule stays here and is listed.
            Check.Equal(1, exported["not_exported"]!.AsArray().Count);
            var text = file.ToJsonString();
            // No local profile id, no group number, no revision, no timestamps of rows, no actor.
            foreach (var forbidden in new[] { "custom-", "\"id\":" + group, "revision", "updated_at", "owner", "\"subject\"" }) Check.True(!text.Contains(forbidden, StringComparison.Ordinal), "file contains " + forbidden);
            Check.Equal("Official", file["rules"]!.AsArray().Single(rule => rule!["scope"]!.GetValue<string>() == "group")!["group"]!["name"]!.GetValue<string>());
            Check.Equal(400, Check.Throws<MatchingProfileException>(() => world.Files.Export(new string('n', 81), "")).Status);
        });

        suite.Add("matching profile file: export then import on a second database gives the same rules, and says only future matching changes", () =>
        {
            using var first = new World();
            var group = first.Group("Official");
            first.Profile("Careful", "simple", new JsonObject { ["strict_titles"] = true, ["require_creators"] = true });
            first.Profile("Tuned", "advanced", new JsonObject { ["checks"] = new JsonObject { ["title"] = .96, ["tags"] = .6 }, ["year_tolerance"] = 0, ["weights"] = new JsonObject { ["cover"] = .02 } });
            first.Profile("Titles only", "custom", Rule(.99));
            first.Profile("Off", "custom", new JsonObject { ["enabled"] = false, ["checks"] = new JsonObject() });
            first.Rule("source", "1001", "external", Rule(.98, ("author", .9)));
            first.Rule("source", "1002", "internal", Rule(.95));
            first.Rule("group", group, "external", Rule(.97, ("summary", .9)));
            var raw = Bytes(File(first));

            using var second = new World();
            second.Group("Something else"); second.Group("Official");
            second.Profile("Titles only", "custom", Rule(.97));
            second.Rule("source", "1002", "internal", Rule(.95));
            var notices = second.RuleNotices; var untouched = second.Rules();
            var preview = second.Files.Preview(raw);
            Check.Equal(MatchProfileFile.Statement, preview["statement"]!.GetValue<string>());
            Check.Equal("{\"profiles_added\":3,\"profiles_changed\":1,\"profiles_deleted\":0,\"rules_added\":2,\"rules_changed\":0,\"rules_removed\":0,\"unchanged\":1,\"skipped\":0}", preview["counts"]!.ToJsonString());
            // Value by value: the changed profile shows its title check now and in the file, marked as changed.
            var changed = preview["profiles"]!.AsArray().Single(item => item!["label"]!.GetValue<string>() == "Titles only")!;
            Check.Equal("change", changed["action"]!.GetValue<string>());
            var title = changed["values"]!.AsArray().Single(value => value!["value"]!.GetValue<string>() == "Title check")!;
            Check.Equal("At least 97%|At least 99%|true", title["current"]!.GetValue<string>() + "|" + title["file"]!.GetValue<string>() + "|" + title["changed"]!.ToJsonString());
            Check.True(preview["profiles"]!.AsArray().Single(item => item!["label"]!.GetValue<string>() == "Careful")!["values"]!.AsArray().All(value => value!["current"] is null), "a new profile has no current values");
            Check.Equal(untouched, second.Rules()); Check.Equal(notices, second.RuleNotices); // the preview wrote nothing

            var result = second.Files.Apply(raw, preview["preview_token"]!.GetValue<string>(), "shared \"rules\".json", DecisionActor.User("owner"));
            Check.True(result["applied"]!.GetValue<bool>()); Check.Equal(MatchProfileFile.Statement, result["statement"]!.GetValue<string>());
            Check.Equal(first.Rules(), second.Rules());
            Check.Equal(notices + 1, second.RuleNotices);
            // Logged like a manual change: one entry, the admin as actor, file name and hash, and the profile before.
            var entry = second.Log.Entries[^1];
            Check.Equal("profile.import", entry.Kind); Check.Equal("owner", entry.Actor.Name);
            var hash = Convert.ToHexStringLower(System.Security.Cryptography.SHA256.HashData(raw));
            Check.True(entry.Reason.Contains("shared rules.json", StringComparison.Ordinal) && entry.Reason.Contains(hash, StringComparison.Ordinal), entry.Reason);
            Check.Equal(hash, entry.After!["file_sha256"]!.GetValue<string>()); Check.True(entry.Before!["file"] is JsonObject);
            // A scorer asked for a rule right after the import uses the imported profile (no stale cache).
            Check.Equal(0, second.Presets.OptionsForRule(Rule(.96, ("tags", .6))).YearTolerance);
            // Importing the same file again changes nothing and cannot be applied.
            var again = second.Files.Preview(raw);
            Check.True(again["can_apply"]!.GetValue<bool>() is false && again["changes"]!.GetValue<int>() == 0);
            Check.Equal(400, Check.Throws<MatchingProfileException>(() => second.Files.Apply(raw, again["preview_token"]!.GetValue<string>(), "x.json", DecisionActor.User("owner"))).Status);
        });

        suite.Add("matching profile file: the profile before an import is a file that undoes it", () =>
        {
            using var first = new World();
            first.Profile("New one", "custom", Rule(.99)); first.Profile("Shared name", "custom", Rule(.98));
            first.Rule("source", "1001", "external", Rule(.98)); first.Rule("source", "1002", "external", Rule(.99));
            using var second = new World();
            second.Profile("Shared name", "simple", new JsonObject { ["require_summary"] = true }); second.Profile("Mine", "custom", Rule(.95));
            second.Rule("source", "1002", "external", Rule(.96, ("tags", .5)));
            var original = second.Rules();
            var result = Import(second, Bytes(File(first)));
            Check.True(second.Rules() != original);
            Check.True(result["before_file_name"]!.GetValue<string>().StartsWith("AutoSourcarr-profile-before-import-", StringComparison.Ordinal));
            var before = (JsonObject)result["before_file"]!;
            Check.Equal("Profile before import", before["name"]!.GetValue<string>());
            // The added profile is deleted, the changed one restored, the added rule removed, the changed rule restored.
            var undo = second.Files.Preview(Bytes(before));
            Check.Equal("{\"profiles_added\":0,\"profiles_changed\":1,\"profiles_deleted\":1,\"rules_added\":0,\"rules_changed\":1,\"rules_removed\":1,\"unchanged\":1,\"skipped\":0}", undo["counts"]!.ToJsonString());
            Import(second, Bytes(before), "before.json");
            Check.Equal(original, second.Rules());
        });

        suite.Add("matching profile file: a newer file answers the version mismatch text and an older one is upgraded in memory", () =>
        {
            using var world = new World();
            world.Profile("Titles only", "custom", Rule(.99));
            var newer = File(world); newer["profile_format"] = 4; newer["min_app_version"] = "0.9.1"; newer["future_field"] = true;
            var error = Check.Throws<MatchingProfileException>(() => world.Files.Preview(Bytes(newer)));
            Check.Equal(409, error.Status); Check.Equal("Version mismatch: version 0.9.1 required", error.Message);
            newer.Remove("min_app_version"); newer["app_version"] = "0.8.0";
            Check.Equal("Version mismatch: version 0.8.0 required", Check.Throws<MatchingProfileException>(() => world.Files.Preview(Bytes(newer))).Message);
            newer["app_version"] = "not a version!";
            Check.Equal("Version mismatch: version 4 required", Check.Throws<MatchingProfileException>(() => world.Files.Apply(Bytes(newer), new string('0', 64), "n.json", DecisionActor.User("owner"))).Message);
            // Release lines: the format number decides, never the writer's version. A newer format from a later Blood
            // release is refused and named with its line; a file of this format written by 0.6.2 (the last all-C# release,
            // a higher number than blood-0.1.0) or by a later Blood release is read.
            newer["app_version"] = "blood-0.2.0";
            Check.Equal("Version mismatch: version blood-0.2.0 required", Check.Throws<MatchingProfileException>(() => world.Files.Preview(Bytes(newer))).Message);
            foreach (var writer in new[] { "0.6.2", "0.6.1", "blood-0.1.0", "blood-0.2.0" })
            {
                var same = File(world); same["app_version"] = writer;
                Check.Equal(writer, world.Files.Preview(Bytes(same))["app_version"]!.GetValue<string>());
            }

            // Profile format 1 (0.4.x): a name and a rule. It is read, upgraded and says so.
            using var target = new World();
            var old = new JsonObject
            {
                ["format"] = "autosourcarr-match-profile", ["profile_format"] = 1, ["app_version"] = "0.4.5", ["name"] = "Old share", ["exported_at"] = "2026-01-01T00:00:00Z",
                ["profiles"] = new JsonArray(new JsonObject { ["name"] = "From 0.4", ["rule"] = Rule(.97, ("author", .9)) }),
            };
            var preview = target.Files.Preview(Bytes(old));
            Check.Equal(1, preview["profile_format"]!.GetValue<int>());
            Check.True(preview["notes"]!.AsArray().Single()!.GetValue<string>().Contains("older profile format 1 (AutoSourcarr 0.4.0)", StringComparison.Ordinal), preview["notes"]!.ToJsonString());
            Import(target, Bytes(old));
            Check.Equal("custom", target.Presets.Profiles().Single(profile => profile.Name == "From 0.4").Kind);
            // What format 1 did not have is not accepted in a format 1 file.
            ((JsonObject)old["profiles"]![0]!)["kind"] = "simple";
            Check.True(target.Files.Preview(Bytes(old))["refused"]!.GetValue<bool>());
        });

        suite.Add("matching profile file: a title check below 0.94, a disabled edition or identity check and unknown names refuse the whole file", () =>
        {
            using var world = new World();
            world.Profile("Mine", "custom", Rule(.95));
            JsonObject First(JsonObject file) => (JsonObject)file["profiles"]![0]!;

            var floor = Refusals(world, file => file["profiles"]!.AsArray().Add(new JsonObject { ["name"] = "Loose", ["kind"] = "custom", ["rule"] = Rule(.93) }));
            Check.True(floor.Single().Contains("the title check is 93%, below the 94% minimum", StringComparison.Ordinal), floor[0]);
            Check.True(Refusals(world, file => ((JsonObject)file["rules"]![0]!)["rule"] = Rule(.9399)).Single().Contains("below the 94% minimum", StringComparison.Ordinal));
            Check.True(Refusals(world, file => { First(file)["kind"] = "advanced"; First(file)["rule"] = Rule(.5); }).Single().Contains("below the 94% minimum", StringComparison.Ordinal));

            // Edition and identity checks are not in the format at all: naming one, in any place, is an unknown name.
            foreach (var name in new[] { "edition", "identity", "editions_separate", "colour", "year" })
                Check.True(Refusals(world, file => ((JsonObject)First(file)["rule"]!["checks"]!)[name] = false).Single().Contains("edition and identity checks always apply", StringComparison.Ordinal), name);
            Check.True(Refusals(world, file => ((JsonObject)First(file)["rule"]!)["identity_checks"] = false).Single().Contains("does not know", StringComparison.Ordinal));
            Check.True(Refusals(world, file => { First(file)["kind"] = "advanced"; First(file)["settings"] = new JsonObject { ["editions_separate"] = false }; }).Single().Contains("Unknown advanced setting", StringComparison.Ordinal));
            Check.True(Refusals(world, file => { First(file)["kind"] = "simple"; First(file).Remove("rule"); First(file)["settings"] = new JsonObject { ["skip_identity"] = true }; }).Single().Contains("Unknown simple switch", StringComparison.Ordinal));
            Check.True(Refusals(world, file => First(file)["edition_checks"] = false).Single().Contains("does not know", StringComparison.Ordinal));
            Check.True(Refusals(world, file => ((JsonObject)file["rules"]![0]!)["force"] = true).Single().Contains("does not know", StringComparison.Ordinal));
            Check.True(Refusals(world, file => First(file)["kind"] = "ready-made").Single().Contains("kind must be", StringComparison.Ordinal));
            Check.True(Refusals(world, file => First(file)["name"] = "Strict metadata").Single().Contains("ready-made profile", StringComparison.Ordinal));
            Check.True(Refusals(world, file => ((JsonObject)file["rules"]![0]!["source"]!)["id"] = "local source").Single().Contains("not a portable source id", StringComparison.Ordinal));
            Check.True(Refusals(world, file => ((JsonObject)file["rules"]![0]!)["direction"] = "sideways").Single().Contains("direction must be", StringComparison.Ordinal));
            Check.True(Refusals(world, file => First(file)["rule"] = new JsonObject { ["enabled"] = true, ["checks"] = new JsonObject() }).Single().Contains("at least one check", StringComparison.Ordinal));
            Check.True(Refusals(world, file => file["profiles"]!.AsArray().Add(First(file).DeepClone())).Single().Contains("twice", StringComparison.Ordinal));
            // A simple profile whose written checks are looser than its switches is not what it says.
            Check.True(Refusals(world, file => { First(file)["kind"] = "simple"; First(file)["settings"] = new JsonObject { ["strict_titles"] = true }; First(file)["rule"] = Rule(.94); }).Single().Contains("do not match its simple switches", StringComparison.Ordinal));
            // Every reason is listed, not only the first.
            Check.Equal(2, Refusals(world, file => { First(file)["rule"] = Rule(.5); ((JsonObject)file["rules"]![0]!)["rule"] = Rule(.5); }).Length);
            // An unknown header field or a broken file is not read at all.
            var header = File(world); header["allow_below_floor"] = true;
            Check.Equal(400, Check.Throws<MatchingProfileException>(() => world.Files.Preview(Bytes(header))).Status);
        });

        suite.Add("matching profile file: advanced values outside the scorer's limits are refused, the limits themselves are accepted unchanged", () =>
        {
            using var world = new World();
            foreach (var (key, range) in MatchProfileFile.AdvancedRanges)
            {
                var step = range.Whole ? 1 : .001;
                foreach (var outside in new[] { range.Low - step, range.High + step })
                    Check.True(Refusals(world, file => { var profile = (JsonObject)file["profiles"]![0]!; profile["kind"] = "advanced"; profile["settings"] = new JsonObject { [key] = outside }; })
                        .Single().Contains(key + " is", StringComparison.Ordinal), key);
                // The table is the scorer's own clamp: a limit survives OptionsFor unchanged, the value outside it does not.
                foreach (var (inside, outside) in new[] { (range.Low, range.Low - step), (range.High, range.High + step) })
                {
                    string Effective(double value) => MatchProfiles.OptionsJson(MatchProfiles.OptionsFor(Rule(.94), new JsonObject { [key] = value }))[key]!.ToJsonString();
                    Check.Equal(MatchProfileFile.Plain(inside), MatchProfileFile.Plain(double.Parse(Effective(inside), System.Globalization.CultureInfo.InvariantCulture)));
                    Check.Equal(Effective(inside), Effective(outside));
                }
            }
            Check.True(Refusals(world, file => { var profile = (JsonObject)file["profiles"]![0]!; profile["kind"] = "advanced"; profile["settings"] = new JsonObject { ["weights"] = new JsonObject { ["cover"] = .06 } }; })
                .Single().Contains("cover weight", StringComparison.Ordinal));
            Check.True(Refusals(world, file => { var profile = (JsonObject)file["profiles"]![0]!; profile["kind"] = "advanced"; profile["settings"] = new JsonObject { ["year_tolerance"] = .5 }; })
                .Single().Contains("whole number", StringComparison.Ordinal));
            // A stored value outside the limits (the editor clamps when scoring) is exported as the value in use, so our own file is never refused.
            world.Profile("Wide", "advanced", new JsonObject { ["year_tolerance"] = 7, ["weights"] = new JsonObject { ["author"] = .5 } });
            var file = File(world);
            Check.Equal("{\"year_tolerance\":1,\"weights\":{\"author\":0.05}}", file["profiles"]![0]!["settings"]!.ToJsonString());
            using var other = new World();
            Check.True(other.Files.Preview(Bytes(file))["refused"]!.GetValue<bool>() is false);
        });

        suite.Add("matching profile file: unknown sources and groups are skipped and listed; the rest is applied", () =>
        {
            using var first = new World("1001", "1002", "7777");
            var group = first.Group("Scanlators");
            first.Rule("source", "1001", "external", Rule(.98)); first.Rule("source", "7777", "external", Rule(.99)); first.Rule("group", group, "internal", Rule(.97));
            using var second = new World("1001");
            var raw = Bytes(File(first));
            var preview = second.Files.Preview(raw);
            Check.True(preview["refused"]!.GetValue<bool>() is false);
            var skipped = preview["skipped"]!.AsArray();
            Check.Equal(2, skipped.Count);
            Check.True(skipped.Any(item => item!["label"]!.GetValue<string>() == "Source 7777 (en) · 7777" && item["reason"]!.GetValue<string>().Contains("does not have this source", StringComparison.Ordinal)), skipped.ToJsonString());
            Check.True(skipped.Any(item => item!["label"]!.GetValue<string>() == "Group “Scanlators”" && item["reason"]!.GetValue<string>().Contains("no source group with this name", StringComparison.Ordinal)));
            var result = second.Files.Apply(raw, preview["preview_token"]!.GetValue<string>(), "s.json", DecisionActor.User("owner"));
            Check.Equal(2, result["skipped"]!.AsArray().Count); Check.Equal(2, second.Log.Entries[^1].After!["skipped"]!.AsArray().Count);
            Check.Equal("source:1001:external", string.Join(",", second.Policies.Rules().Keys.Select(key => key.Scope + ":" + key.Subject + ":" + key.Direction)));
            // Once the group exists the skipped rule is no longer skipped: the old preview no longer fits.
            second.Group("scanlators");
            Check.Equal(0, second.Files.Preview(raw)["skipped"]!.AsArray().Count(item => item!["scope"]!.GetValue<string>() == "group"));
        });

        suite.Add("matching profile file: the preview token is bound to the file hash and to the current rules", () =>
        {
            using var first = new World();
            first.Profile("Titles only", "custom", Rule(.99)); first.Rule("source", "1001", "external", Rule(.98));
            var file = File(first); var raw = Bytes(file);
            using var second = new World();
            var before = second.Rules();
            var token = second.Files.Preview(raw)["preview_token"]!.GetValue<string>();
            Check.Equal(64, token.Length);
            // A changed file needs a new preview, even when only its description changed.
            var edited = (JsonObject)file.DeepClone(); edited["description"] = "Edited after the preview";
            var changed = (JsonObject)file.DeepClone(); ((JsonObject)changed["profiles"]![0]!)["rule"] = Rule(.95);
            foreach (var other in new[] { Bytes(edited), Bytes(changed), raw.Append((byte)' ').ToArray() })
                Check.Equal(409, Check.Throws<MatchingProfileException>(() => second.Files.Apply(other, token, "s.json", DecisionActor.User("owner"))).Status);
            Check.Equal(409, Check.Throws<MatchingProfileException>(() => second.Files.Apply(raw, "", "s.json", DecisionActor.User("owner"))).Status);
            Check.Equal(before, second.Rules()); Check.True(second.Log.Kinds.All(kind => kind != "profile.import"));
            // Rules changed in another window after the preview: preview again.
            second.Rule("source", "1002", "internal", Rule(.97));
            Check.Equal(409, Check.Throws<MatchingProfileException>(() => second.Files.Apply(raw, token, "s.json", DecisionActor.User("owner"))).Status);
            var fresh = second.Files.Preview(raw)["preview_token"]!.GetValue<string>();
            Check.True(fresh != token);
            second.Files.Apply(raw, fresh, "s.json", DecisionActor.User("owner"));
            // The same token cannot be used twice.
            Check.True(Check.Throws<MatchingProfileException>(() => second.Files.Apply(raw, fresh, "s.json", DecisionActor.User("owner"))).Status is 400 or 409);
        });

        suite.Add("matching profile file: existing matches and manual decisions are untouched by an import", () =>
        {
            using var first = new World();
            first.Profile("Titles only", "custom", Rule(.99)); first.Profile("Off", "custom", new JsonObject { ["enabled"] = false, ["checks"] = new JsonObject() });
            first.Rule("source", "1001", "external", Rule(.99, ("author", .95))); first.Rule("source", "1002", "internal", new JsonObject { ["enabled"] = false, ["checks"] = new JsonObject() });
            using var second = new World();
            var entry = MatchingFixtures.Entry(second.Database, "Witch Hat Atelier", "Kamome Shirahama");
            var other = MatchingFixtures.Entry(second.Database, "Witch Hat Atelier Kitchen");
            MatchingFixtures.Record(second.Database, entry, "1001", 11, "Witch Hat Atelier", "Kamome Shirahama");
            MatchingFixtures.Record(second.Database, entry, "1002", 22, "Witch Hat Atelier", "Shirahama Kamome");
            MatchingFixtures.Record(second.Database, other, "1001", 33, "Witch Hat Atelier Kitchen", variant: true);
            second.Database.Write(DatabaseFile.Catalog, session =>
            {
                session.Execute("INSERT INTO manual_separate_records(target_entry_id,source_id,source_manga_id,created_at,updated_at) VALUES($entry,'1002',44,'x','x')", ("$entry", entry));
                session.Execute("INSERT INTO manual_match_bindings(source_id,source_manga_id,group_id,entry_id_hint,source_title,created_at,updated_at) VALUES('1001',11,NULL,$entry,'Witch Hat Atelier','x','x')", ("$entry", entry));
                session.Execute("INSERT INTO duplicate_reviews VALUES($left,$right,'not_duplicate','x')", ("$left", entry), ("$right", other));
                session.Execute("INSERT INTO settings(key,value) VALUES('unrelated_setting','kept')");
                return 0;
            });
            var before = second.Untouched();
            Check.True(before.Contains("Witch Hat Atelier", StringComparison.Ordinal) && before.Contains("not_duplicate", StringComparison.Ordinal) && before.Contains("manual_separate_records", StringComparison.Ordinal));
            var result = Import(second, Bytes(File(first)));
            Check.Equal(2, result["counts"]!["profiles_added"]!.GetValue<int>()); Check.Equal(2, result["counts"]!["rules_added"]!.GetValue<int>());
            Check.Equal(before, second.Untouched());
            // Only the import itself is logged: no merge, split, match or review entry.
            Check.Equal("profile.import", string.Join(",", second.Log.Kinds));
        });

        suite.Add("matching profile file: strict JSON, the 256 KiB limit and clear errors", () =>
        {
            using var world = new World();
            world.Profile("Titles only", "custom", Rule(.99));
            var good = File(world).ToJsonString();
            string Refused(byte[] raw, int status = 400)
            {
                var error = Check.Throws<MatchingProfileException>(() => world.Files.Preview(raw));
                Check.Equal(status, error.Status);
                return error.Message;
            }
            Check.True(Refused([]).Contains("empty", StringComparison.Ordinal));
            Check.True(Refused(Encoding.UTF8.GetBytes(good.Replace("\"rules\":[]", "\"rules\":[],", StringComparison.Ordinal))).Contains("not valid JSON (line 1, position", StringComparison.Ordinal));
            Check.True(Refused(Encoding.UTF8.GetBytes("// shared\n" + good)).Contains("Comments, trailing commas", StringComparison.Ordinal));
            Check.True(Refused(Encoding.UTF8.GetBytes(good.Replace("{\"format\"", "{\"name\":\"x\",\"format\"", StringComparison.Ordinal))).Contains("twice", StringComparison.Ordinal));
            Check.True(Refused([0xFF, 0xFE, 0x7B]).Contains("not UTF-8", StringComparison.Ordinal));
            Check.True(Refused(Encoding.UTF8.GetBytes("[1,2]")).Contains("one JSON object", StringComparison.Ordinal));
            Check.True(Refused(Encoding.UTF8.GetBytes("{\"format\":\"autosourcarr-catalogue\"}")).Contains("not an AutoSourcarr matching profile file", StringComparison.Ordinal));
            Check.True(Refused(Encoding.UTF8.GetBytes(good.Replace("\"profile_format\":3", "\"profile_format\":\"3\"", StringComparison.Ordinal))).Contains("whole number", StringComparison.Ordinal));
            Check.True(Refused(Encoding.UTF8.GetBytes(good.Replace("\"profile_format\":3", "\"profile_format\":0", StringComparison.Ordinal))).Contains("whole number", StringComparison.Ordinal));
            var large = Encoding.UTF8.GetBytes(good.Replace("\"For friends\"", "\"" + new string('x', MatchProfileFile.MaximumBytes) + "\"", StringComparison.Ordinal));
            Check.Equal(MatchProfileFile.TooLarge, Refused(large, 413));
            // A byte order mark and indentation are fine; the hash is of the bytes as uploaded.
            byte[] marked = [0xEF, 0xBB, 0xBF, .. Bytes(JsonNode.Parse(good)!)];
            using var target = new World();
            Check.Equal(Convert.ToHexStringLower(System.Security.Cryptography.SHA256.HashData(marked)), target.Files.Preview(marked)["file_sha256"]!.GetValue<string>());
            // An empty share is refused with a reason rather than applied as a no-op.
            var empty = File(target);
            Check.True(target.Files.Preview(Bytes(empty))["refusals"]!.AsArray().Single()!.GetValue<string>().Contains("no profiles and no rules", StringComparison.Ordinal));
        });

        suite.Add("matching profile file HTTP v1: export, preview, apply and the refusals are admin-only routes", () => Http().GetAwaiter().GetResult());
    }

    private static async Task Http()
    {
        using var temp = new Sandbox();
        var settings = new AutoSourcarrSettings
        {
            DataDir = Path.Combine(temp.Path, "data"), SettingsConfigDir = Path.Combine(temp.Path, "config"), SourceEngineMode = "external",
            SourceSuwayomiUrl = "http://127.0.0.1:1", AdminToken = "configured-admin-token", AutosourcarrReaderApiToken = "configured-reader-token", AuthMethod = "forms",
        };
        var runtime = await ApplicationRuntime.CreateExternalForTestsAsync(settings, settings.SettingsConfigDir);
        IHost? host = null;
        try
        {
            var assets = Path.Combine(temp.Path, "assets"); Directory.CreateDirectory(assets);
            System.IO.File.WriteAllText(Path.Combine(assets, "index.html"), "app-page"); System.IO.File.WriteAllText(Path.Combine(assets, "login.html"), "login-page");
            host = new HostBuilder().ConfigureWebHost(web => web.UseTestServer().ConfigureServices(services => services.AddRouting())
                .Configure(app => runtime.ConfigureHttp(app, assets))).Build();
            await host.StartAsync();
            using var anonymous = host.GetTestClient();
            anonymous.DefaultRequestHeaders.TryAddWithoutValidation("Sec-Fetch-Site", "same-origin");
            using var admin = host.GetTestClient();
            admin.DefaultRequestHeaders.TryAddWithoutValidation("X-Admin-Token", "configured-admin-token");
            admin.DefaultRequestHeaders.TryAddWithoutValidation("Sec-Fetch-Site", "same-origin");
            async Task<(HttpStatusCode Status, JsonObject Body)> Send(HttpClient client, string path, byte[] body)
            {
                using var content = new ByteArrayContent(body); content.Headers.ContentType = new("application/json");
                using var response = await client.PostAsync(path, content);
                var text = await response.Content.ReadAsStringAsync();
                return (response.StatusCode, text.StartsWith('{') ? JsonNode.Parse(text)!.AsObject() : new JsonObject());
            }
            foreach (var route in new[] { "export", "preview", "apply" })
            {
                Check.True(AutoSourcarr.Api.Security.AccessPolicy.Required("POST", "/api/v1/matching-profile-file/" + route) == AutoSourcarr.Api.Security.AccessLevel.Admin, route + " is admin-only");
                Check.Equal(HttpStatusCode.Unauthorized, (await Send(anonymous, "/api/v1/matching-profile-file/" + route, "{}"u8.ToArray())).Status);
            }
            var saved = await Send(admin, "/api/v1/matching-presets", Encoding.UTF8.GetBytes(new JsonObject
            {
                ["revision"] = JsonNode.Parse(await admin.GetStringAsync("/api/v1/matching-presets"))!["preset_revision"]!.GetValue<string>(), ["name"] = "Titles only", ["rule"] = Rule(.99),
            }.ToJsonString()));
            Check.Equal(HttpStatusCode.Created, saved.Status);
            var exported = await Send(admin, "/api/v1/matching-profile-file/export", Encoding.UTF8.GetBytes("{\"name\":\"Shared rules\"}"));
            Check.Equal(HttpStatusCode.OK, exported.Status); Check.Equal(1, exported.Body["profiles"]!.GetValue<int>());
            Check.True(exported.Body["file_name"]!.GetValue<string>().EndsWith(".json", StringComparison.Ordinal));
            var file = (JsonObject)exported.Body["file"]!.DeepClone();
            ((JsonObject)file["profiles"]![0]!)["rule"] = Rule(.97, ("author", .9));
            var raw = Bytes(file);

            var newer = (JsonObject)file.DeepClone(); newer["profile_format"] = 9; newer["min_app_version"] = "1.2.0";
            var mismatch = await Send(admin, "/api/v1/matching-profile-file/preview", Bytes(newer));
            Check.Equal(HttpStatusCode.Conflict, mismatch.Status); Check.Equal("Version mismatch: version 1.2.0 required", mismatch.Body["detail"]!.GetValue<string>());
            Check.Equal(HttpStatusCode.RequestEntityTooLarge, (await Send(admin, "/api/v1/matching-profile-file/preview", new byte[MatchProfileFile.MaximumBytes + 1])).Status);
            Check.Equal(HttpStatusCode.BadRequest, (await Send(admin, "/api/v1/matching-profile-file/preview", "{not json"u8.ToArray())).Status);
            var loose = (JsonObject)file.DeepClone(); ((JsonObject)loose["profiles"]![0]!)["rule"] = Rule(.9);
            var refused = await Send(admin, "/api/v1/matching-profile-file/preview", Bytes(loose));
            Check.Equal(HttpStatusCode.OK, refused.Status); Check.True(refused.Body["refused"]!.GetValue<bool>() && refused.Body["preview_token"] is null);
            Check.Equal(HttpStatusCode.BadRequest, (await Send(admin, "/api/v1/matching-profile-file/apply?preview_token=" + new string('a', 64), Bytes(loose))).Status);

            var preview = await Send(admin, "/api/v1/matching-profile-file/preview", raw);
            Check.Equal(HttpStatusCode.OK, preview.Status); Check.Equal(1, preview.Body["counts"]!["profiles_changed"]!.GetValue<int>());
            var token = preview.Body["preview_token"]!.GetValue<string>();
            Check.Equal(HttpStatusCode.BadRequest, (await Send(admin, "/api/v1/matching-profile-file/apply", raw)).Status);
            Check.Equal(HttpStatusCode.Conflict, (await Send(admin, "/api/v1/matching-profile-file/apply?preview_token=" + token, raw.Append((byte)'\n').ToArray())).Status);
            var applied = await Send(admin, "/api/v1/matching-profile-file/apply?preview_token=" + token + "&file_name=shared.json", raw);
            Check.Equal(HttpStatusCode.OK, applied.Status); Check.True(applied.Body["before_file"] is JsonObject);
            var presets = JsonNode.Parse(await admin.GetStringAsync("/api/v1/matching-presets"))!["presets"]!.AsArray();
            Check.Equal("0.9", presets.Single(preset => preset!["name"]!.GetValue<string>() == "Titles only")!["rule"]!["checks"]!["author"]!.ToJsonString());
            // The decision log names the file, as it names a manual rule change.
            var decisions = await admin.GetStringAsync("/api/v1/decisions?limit=5");
            Check.True(decisions.Contains("profile.import", StringComparison.Ordinal) && decisions.Contains("shared.json", StringComparison.Ordinal), decisions);
        }
        finally
        {
            host?.Dispose();
            await runtime.DisposeAsync();
        }
    }
}

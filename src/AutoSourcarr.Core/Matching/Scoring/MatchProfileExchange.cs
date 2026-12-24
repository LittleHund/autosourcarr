using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json.Nodes;
using AutoSourcarr.Core.Catalogue.Sharing;
using AutoSourcarr.Core.Matching.Decisions;
using AutoSourcarr.Core.Persistence;
using AutoSourcarr.Core.Sources.Configuration;

namespace AutoSourcarr.Core.Matching.Scoring;

// 0.6.1 (MAT-7): what the profile file import needs from the preset store, inside the import's own transaction.
public sealed partial class MatchingPresetStore
{
    internal SqliteDatabase Database => database;
    internal object WriteGate => sourceWriteGate;
    internal IDecisionLog Decisions => decisions;
    internal static IReadOnlyList<MatchProfile> ProfilesIn(DatabaseSession session) => Profiles(session);
    internal static string RevisionIn(DatabaseSession session) => Revision(session);
    internal void ProfilesChanged() => Invalidate();

    /// <summary>Writes one saved profile exactly as <see cref="Save"/> stores it (the caller validated it and records the decision).</summary>
    internal void Put(DatabaseSession session, string? id, string name, string description, string kind, JsonObject rule, JsonObject settings)
    {
        id ??= "custom-" + Guid.NewGuid().ToString("D");
        session.Execute("""
            INSERT INTO matching_presets(id,name,description,rule_json,updated_at) VALUES($id,$name,$description,$rule,$time)
            ON CONFLICT(id) DO UPDATE SET name=excluded.name,description=excluded.description,rule_json=excluded.rule_json,updated_at=excluded.updated_at
            """, ("$id", id), ("$name", name), ("$description", description), ("$rule", SourceConfigurationJson.PythonJson(rule)),
            ("$time", SourceConfigurationJson.Timestamp(_clock)));
        var stored = StoredSettings(session);
        if (kind == "custom") stored.Remove(id); else stored[id] = new JsonObject { ["kind"] = kind, ["settings"] = settings.DeepClone() };
        WriteSettings(session, stored);
    }

    internal static void Drop(DatabaseSession session, string id)
    {
        session.Execute("DELETE FROM matching_presets WHERE id=$id", ("$id", id));
        var stored = StoredSettings(session);
        if (stored.Remove(id)) WriteSettings(session, stored);
    }
}

/// <summary>
/// 0.6.1 (MAT-7): export, preview and import of matching profile files (<see cref="MatchProfileFile"/>).
/// Export writes the saved profiles and the per-source / per-group rules of this instance. Import is two steps: the
/// preview shows, value by value, what the file would change, which rules name sources or groups this instance does not
/// have (skipped and listed) and every reason the file is refused; nothing is written. Applying needs the preview token,
/// which is bound to the file's sha256 and to the current profiles and rules, so a changed file or changed rules need a
/// new preview. One refusal refuses the whole file. Applying writes everything in one transaction, records one
/// "profile.import" decision (file name, sha256, before and after) and returns the profile before the import as a file
/// that can be imported to undo it.
/// Hard rule 1: only matching_presets, their settings and matching_policies are written; matches, manual decisions,
/// rejected matches and separate entries are never touched.
/// </summary>
public sealed class MatchProfileExchange(MatchingPresetStore presets, MatchingPolicyStore policies, TimeProvider? clock = null)
{
    private readonly TimeProvider _clock = clock ?? TimeProvider.System;
    private static readonly (string Key, string Label)[] CheckLabels = [("title", "Title check"), ("summary", "Summary check"), ("author", "Author / artist check"), ("tags", "Tag overlap check")];
    private static readonly (string Key, string Label)[] SettingLabels =
    [
        ("strict_titles", "Strict titles (97%)"), ("require_creators", "Require creators (90%)"), ("require_summary", "Require summaries (90%)"),
        ("require_identity_evidence", "Always require identity evidence"), ("exact_year", "Years must be equal"), ("generic_floor", "Floor for short titles"),
        ("author_agreement", "Creators agree from"), ("author_conflict", "Creators conflict below"), ("year_tolerance", "Allowed year gap"),
        ("cover_agreement_distance", "Covers agree up to distance"), ("cover_conflict_distance", "Covers conflict from distance"),
        ("summary_corroboration", "Summaries agree from"),
    ];
    private static readonly string[] Weights = ["author", "year", "cover", "summary"];

    private sealed record State(IReadOnlyList<MatchProfile> Saved, Dictionary<MatchingRuleKey, JsonObject?> Rules, IReadOnlyList<JsonObject> Sources,
        IReadOnlyList<JsonObject> Groups, string Revision);

    private sealed record Step(string Kind, MatchProfileFileProfile? Profile = null, string? ProfileId = null, MatchProfileFileRule? Rule = null, MatchingRuleKey Key = default);

    private sealed record Plan(JsonArray Profiles, JsonArray Rules, JsonArray Skipped, List<string> Refusals, List<Step> Steps, JsonObject Counts, string Token);

    /// <summary>{file_name, file, profiles, rules, not_exported}: the saved profiles and rules of this instance as a profile file.</summary>
    public JsonObject Export(string name, string description)
    {
        name = name.Trim(); description = description.Trim();
        if (name.Length == 0) name = "Matching profile of " + _clock.GetUtcNow().ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);
        if (!MatchProfileFile.NameAllowed(name)) throw new MatchingProfileException(400, "Use a file name of 1–80 characters without line breaks.");
        if (!MatchProfileFile.DescriptionAllowed(description)) throw new MatchingProfileException(400, "Descriptions are limited to 500 characters.");
        State state;
        lock (presets.WriteGate) state = presets.Database.Read(DatabaseFile.Catalog, Read);
        var notExported = new JsonArray();
        var file = Write(state, name, description, notExported);
        return new JsonObject
        {
            ["file_name"] = "AutoSourcarr-matching-profile-" + _clock.GetUtcNow().ToString("yyyy-MM-dd", CultureInfo.InvariantCulture) + ".json",
            ["profiles"] = ((JsonArray)file["profiles"]!).Count, ["rules"] = ((JsonArray)file["rules"]!).Count, ["not_exported"] = notExported, ["file"] = file,
        };
    }

    /// <summary>What importing the file would change. Writes nothing. See <see cref="MatchProfileFile.Decode"/> for the refusals that answer 400, 409 and 413.</summary>
    public JsonObject Preview(byte[] raw)
    {
        ArgumentNullException.ThrowIfNull(raw);
        var document = MatchProfileFile.Decode(raw);
        Plan plan;
        lock (presets.WriteGate) plan = presets.Database.Read(DatabaseFile.Catalog, session => Build(Read(session), document));
        return Describe(document, plan);
    }

    /// <summary>
    /// Imports the previewed file in one transaction. 409 when the file or this instance's profiles and rules differ from
    /// the preview; 400 when the file is refused (nothing is applied). <paramref name="fileName"/> is only recorded.
    /// </summary>
    public JsonObject Apply(byte[] raw, string previewToken, string fileName, DecisionActor actor)
    {
        ArgumentNullException.ThrowIfNull(raw); ArgumentNullException.ThrowIfNull(previewToken); ArgumentNullException.ThrowIfNull(actor);
        var document = MatchProfileFile.Decode(raw);
        fileName = new string((fileName ?? "").Where(character => character >= 32 && character != 127 && character is not ('/' or '\\' or '"')).ToArray()).Trim();
        if (fileName.Length > 120) fileName = fileName[..120];
        if (fileName.Length == 0) fileName = "matching-profile.json";
        JsonObject result;
        lock (presets.WriteGate)
        {
            result = presets.Database.Write(DatabaseFile.Catalog, session =>
            {
                var state = Read(session); var plan = Build(state, document);
                if (plan.Refusals.Count > 0) throw new MatchingProfileException(400, "The file was refused and nothing was changed: " + plan.Refusals[0]);
                if (plan.Steps.Count == 0) throw new MatchingProfileException(400, "This file would change nothing here: every value is already the same.");
                if (previewToken.Length == 0 || !CryptographicOperations.FixedTimeEquals(Encoding.ASCII.GetBytes(plan.Token), Encoding.UTF8.GetBytes(previewToken)))
                    throw new MatchingProfileException(409, "The file or the matching rules changed since the preview. Preview the file again; nothing was changed.");
                // The profile before the import, as a file: importing it puts the changed values back and removes what this import added.
                var before = Write(state, "Profile before import", "The matching profiles and rules of this instance before “" + Trim(document.Name, 60) + "” was imported. Import this file to undo that import.", new JsonArray());
                foreach (var step in plan.Steps)
                {
                    switch (step.Kind)
                    {
                        case "profile.put":
                            presets.Put(session, step.ProfileId, step.Profile!.Name, step.Profile.Description, step.Profile.Kind, step.Profile.Rule, step.Profile.Settings);
                            if (step.ProfileId is null) ((JsonArray)before["profiles"]!).Add(new JsonObject { ["name"] = step.Profile.Name, ["delete"] = true });
                            break;
                        case "profile.delete": MatchingPresetStore.Drop(session, step.ProfileId!); break;
                        case "rule.put":
                            session.Execute("""
                                INSERT INTO matching_policies(scope,subject,direction,rule_json,updated_at) VALUES($scope,$subject,$direction,$rule,$time)
                                ON CONFLICT(scope,subject,direction) DO UPDATE SET rule_json=excluded.rule_json,updated_at=excluded.updated_at
                                """, ("$scope", step.Key.Scope), ("$subject", step.Key.Subject), ("$direction", step.Key.Direction),
                                ("$rule", SourceConfigurationJson.PythonJson(step.Rule!.Rule)), ("$time", SourceConfigurationJson.Timestamp(_clock)));
                            if (!state.Rules.ContainsKey(step.Key)) ((JsonArray)before["rules"]!).Add(RuleJson(step.Rule, null));
                            break;
                        case "rule.remove":
                            session.Execute("DELETE FROM matching_policies WHERE scope=$scope AND subject=$subject AND direction=$direction",
                                ("$scope", step.Key.Scope), ("$subject", step.Key.Subject), ("$direction", step.Key.Direction));
                            break;
                    }
                }
                var summary = new JsonObject
                {
                    ["file_name"] = fileName, ["file_sha256"] = document.Sha256, ["name"] = document.Name, ["profile_format"] = document.FileVersion,
                    ["app_version"] = document.AppVersion, ["counts"] = plan.Counts.DeepClone(), ["skipped"] = plan.Skipped.DeepClone(),
                };
                var decision = presets.Decisions.Record(new("profile.import", actor, [], [],
                    "imported matching profile file " + fileName + " (“" + document.Name + "”, sha256 " + document.Sha256 + ")",
                    new JsonObject { ["file"] = before.DeepClone() }, (JsonObject)summary.DeepClone()));
                summary["applied"] = true; summary["decision_id"] = decision;
                summary["notes"] = new JsonArray(document.Notes.Select(note => (JsonNode)note).ToArray());
                summary["statement"] = MatchProfileFile.Statement;
                summary["before_file"] = before;
                summary["before_file_name"] = "AutoSourcarr-profile-before-import-" + _clock.GetUtcNow().ToString("yyyyMMdd-HHmmss", CultureInfo.InvariantCulture) + ".json";
                return summary;
            });
        }
        // As after a manual change: cached scorer options, the automatic gate and the duplicate snapshot re-read the rules.
        presets.ProfilesChanged(); policies.NotifyRulesChanged();
        return result;
    }

    private static State Read(DatabaseSession session)
    {
        var rules = session.Query("SELECT scope,subject,direction,rule_json FROM matching_policies").ToDictionary(
            row => new MatchingRuleKey(row.Text("scope"), row.Text("subject"), row.Text("direction")), row => MatchingRuleConfiguration.Validate(JsonNode.Parse(row.Text("rule_json"))));
        return new(MatchingPresetStore.ProfilesIn(session).Where(profile => !profile.Builtin).ToArray(), rules, SourceConfigurationStore.Sources(session),
            SourceConfigurationStore.Groups(session), MatchingPresetStore.RevisionIn(session) + ":" + MatchingRuleConfiguration.Revision(rules));
    }

    /// <summary>The instance's saved profiles and rules as a file. Rules of sources without a portable id, and of groups that no longer exist, are listed in <paramref name="notExported"/>.</summary>
    private JsonObject Write(State state, string name, string description, JsonArray notExported)
    {
        var file = MatchProfileFile.Header(name, description, _clock.GetUtcNow());
        file["profiles"] = new JsonArray(state.Saved.OrderBy(profile => profile.Name, StringComparer.OrdinalIgnoreCase).Select(profile => (JsonNode)new JsonObject
        {
            ["name"] = profile.Name, ["description"] = profile.Description, ["kind"] = profile.Kind is MatchProfiles.Simple or MatchProfiles.Advanced ? profile.Kind : "custom",
            ["rule"] = profile.Rule.DeepClone(), ["settings"] = profile.Kind == MatchProfiles.Advanced ? Effective(profile.Settings) : profile.Settings.DeepClone(),
        }).ToArray());
        var rules = new JsonArray();
        foreach (var pair in state.Rules.OrderBy(pair => pair.Key.Scope, StringComparer.Ordinal).ThenBy(pair => pair.Key.Subject, StringComparer.Ordinal).ThenBy(pair => pair.Key.Direction, StringComparer.Ordinal))
        {
            if (pair.Value is null) continue;
            if (pair.Key.Scope == "source")
            {
                var source = state.Sources.FirstOrDefault(row => SourceConfigurationJson.Text(row["source_id"]) == pair.Key.Subject);
                var label = SourceConfigurationJson.Text(source?["name"]);
                try { PortableIdentity.StableSource(pair.Key.Subject, canonical: true); }
                catch (ArgumentException)
                {
                    notExported.Add(new JsonObject { ["label"] = (label.Length > 0 ? label : "Source") + " · " + pair.Key.Subject, ["direction"] = pair.Key.Direction,
                        ["reason"] = "This source has no portable id (a local source), so its rule only makes sense on this instance." });
                    continue;
                }
                rules.Add(RuleJson(new("source", pair.Key.Subject, label, SourceConfigurationJson.Text(source?["lang"]), "", pair.Key.Direction, pair.Value), pair.Value));
            }
            else if (state.Groups.FirstOrDefault(row => SourceConfigurationJson.String(row["id"]) == pair.Key.Subject) is { } group)
                rules.Add(RuleJson(new("group", "", "", "", SourceConfigurationJson.Text(group["name"]), pair.Key.Direction, pair.Value), pair.Value));
            else notExported.Add(new JsonObject { ["label"] = "Group " + pair.Key.Subject, ["direction"] = pair.Key.Direction, ["reason"] = "This group no longer exists." });
        }
        file["rules"] = rules;
        return file;
    }

    /// <summary>Advanced settings as the scorer uses them: a stored value outside the scorer's limits is written as the limit it is
    /// clamped to, so a file this app wrote is never refused by this app.</summary>
    private static JsonObject Effective(JsonObject settings)
    {
        var copy = (JsonObject)settings.DeepClone();
        foreach (var (key, range) in MatchProfileFile.AdvancedRanges)
            if (MatchProfiles.Number(copy[key]) is { } number)
            {
                var value = Math.Clamp(range.Whole ? Math.Round(number) : number, range.Low, range.High);
                if (value != number) copy[key] = range.Whole ? JsonValue.Create((long)value) : JsonValue.Create(value);
            }
        if (copy["weights"] is JsonObject weights)
            foreach (var name in Weights)
                if (MatchProfiles.Number(weights[name]) is { } weight && (weight < 0 || weight > MatchProfileFile.MaximumWeight)) weights[name] = Math.Clamp(weight, 0, MatchProfileFile.MaximumWeight);
        return copy;
    }

    private static JsonObject RuleJson(MatchProfileFileRule rule, JsonObject? value)
    {
        var item = new JsonObject { ["scope"] = rule.Scope };
        if (rule.Scope == "source") item["source"] = new JsonObject { ["id"] = rule.SourceId, ["name"] = rule.SourceName, ["lang"] = rule.SourceLanguage };
        else item["group"] = new JsonObject { ["name"] = rule.GroupName };
        item["direction"] = rule.Direction; item["rule"] = value?.DeepClone();
        return item;
    }

    private static Plan Build(State state, MatchProfileDocument document)
    {
        var refusals = document.Refusals.ToList(); var steps = new List<Step>();
        var profiles = new JsonArray(); var rules = new JsonArray(); var skipped = new JsonArray();
        int added = 0, changed = 0, deleted = 0, same = 0, ruleAdded = 0, ruleChanged = 0, ruleRemoved = 0;
        foreach (var profile in document.Profiles)
        {
            var current = state.Saved.FirstOrDefault(saved => string.Equals(saved.Name, profile.Name, StringComparison.OrdinalIgnoreCase));
            var currentKind = current is null ? "" : current.Kind is MatchProfiles.Simple or MatchProfiles.Advanced ? current.Kind : "custom";
            var currentValues = current is null ? null : ProfileValues(currentKind, current.Description, current.Rule, current.Settings);
            string action;
            if (profile.Delete)
            {
                action = current is null ? "same" : "delete";
                if (current is not null) { steps.Add(new("profile.delete", profile, current.Id)); deleted++; } else same++;
                profiles.Add(Item(profile.Name, "", action, currentValues, null, current is null ? "This profile is not here, so there is nothing to delete." : "The file deletes this saved profile."));
                continue;
            }
            var fileValues = ProfileValues(profile.Kind, profile.Description, profile.Rule, profile.Settings);
            if (current is null) { action = "add"; added++; steps.Add(new("profile.put", profile)); }
            else if (currentKind == profile.Kind && current.Description == profile.Description && MatchProfileFile.Same(current.Rule, profile.Rule) && MatchProfileFile.Same(current.Settings, profile.Settings))
            { action = "same"; same++; }
            else { action = "change"; changed++; steps.Add(new("profile.put", profile, current.Id)); }
            profiles.Add(Item(profile.Name, "", action, currentValues, fileValues, ""));
        }
        if (state.Saved.Count + added - deleted > MatchProfileFile.MaximumProfiles)
            refusals.Add("This instance would have more than 200 saved profiles after the import. Delete profiles you no longer use first.");
        foreach (var rule in document.Rules)
        {
            string? subject = null; var reason = "";
            if (rule.Scope == "source")
            {
                if (state.Sources.Any(row => SourceConfigurationJson.Text(row["source_id"]) == rule.SourceId)) subject = rule.SourceId;
                else reason = "This instance does not have this source. Install or sync it first, then import the file again.";
            }
            else
            {
                var matches = state.Groups.Where(row => string.Equals(SourceConfigurationJson.Text(row["name"]), rule.GroupName, StringComparison.OrdinalIgnoreCase)).ToArray();
                if (matches.Length == 1) subject = SourceConfigurationJson.String(matches[0]["id"]);
                else reason = matches.Length == 0 ? "This instance has no source group with this name." : "This instance has more than one source group with this name.";
            }
            if (subject is null)
            {
                skipped.Add(new JsonObject { ["scope"] = rule.Scope, ["label"] = rule.Label, ["direction"] = rule.Direction, ["direction_label"] = MatchProfileFile.DirectionLabel(rule.Direction), ["reason"] = reason });
                continue;
            }
            var key = new MatchingRuleKey(rule.Scope, subject, rule.Direction);
            var current = state.Rules.GetValueOrDefault(key);
            string action;
            if (MatchProfileFile.Same(current, rule.Rule)) { action = "same"; same++; }
            else if (rule.Rule is null) { action = "remove"; ruleRemoved++; steps.Add(new("rule.remove", Rule: rule, Key: key)); }
            else if (current is null) { action = "add"; ruleAdded++; steps.Add(new("rule.put", Rule: rule, Key: key)); }
            else { action = "change"; ruleChanged++; steps.Add(new("rule.put", Rule: rule, Key: key)); }
            rules.Add(Item(rule.Label, MatchProfileFile.DirectionLabel(rule.Direction), action, RuleValues(current), RuleValues(rule.Rule), ""));
        }
        var counts = new JsonObject
        {
            ["profiles_added"] = added, ["profiles_changed"] = changed, ["profiles_deleted"] = deleted, ["rules_added"] = ruleAdded, ["rules_changed"] = ruleChanged,
            ["rules_removed"] = ruleRemoved, ["unchanged"] = same, ["skipped"] = skipped.Count,
        };
        // Bound to the file's bytes, to what the file would do here, and to the profiles and rules as they are now.
        var token = Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(document.Sha256 + "\n" + state.Revision + "\n" + profiles.ToJsonString() + "\n" + rules.ToJsonString()
            + "\n" + skipped.ToJsonString())));
        return new(profiles, rules, skipped, refusals, steps, counts, token);
    }

    private static JsonObject Describe(MatchProfileDocument document, Plan plan)
    {
        var refused = plan.Refusals.Count > 0;
        var changes = plan.Steps.Count;
        return new JsonObject
        {
            ["name"] = document.Name, ["description"] = document.Description, ["app_version"] = document.AppVersion, ["exported_at"] = document.ExportedAt,
            ["profile_format"] = document.FileVersion, ["file_sha256"] = document.Sha256,
            ["refused"] = refused, ["refusals"] = new JsonArray(plan.Refusals.Select(reason => (JsonNode)reason).ToArray()),
            ["notes"] = new JsonArray(document.Notes.Select(note => (JsonNode)note).ToArray()),
            ["profiles"] = plan.Profiles, ["rules"] = plan.Rules, ["skipped"] = plan.Skipped, ["counts"] = plan.Counts, ["changes"] = changes,
            // Nothing to confirm when the file is refused or would change nothing.
            ["can_apply"] = !refused && changes > 0, ["preview_token"] = refused ? null : plan.Token,
            ["statement"] = MatchProfileFile.Statement,
        };
    }

    /// <summary>One previewed profile or rule: every value as it is now and as the file has it, with the changed ones marked.</summary>
    private static JsonObject Item(string label, string direction, string action, List<(string Value, string Text)>? current, List<(string Value, string Text)>? file, string note)
    {
        var values = new JsonArray();
        foreach (var name in (current ?? []).Select(row => row.Value).Concat((file ?? []).Select(row => row.Value)).Distinct(StringComparer.Ordinal))
        {
            string? now = current?.FirstOrDefault(row => row.Value == name).Text, then = file?.FirstOrDefault(row => row.Value == name).Text;
            // A value only one side names is that side's default on the other (when the other side exists at all).
            if (current is not null) now ??= "Default"; if (file is not null) then ??= "Default";
            values.Add(new JsonObject { ["value"] = name, ["current"] = now, ["file"] = then, ["changed"] = action is not "same" && now != then });
        }
        return new JsonObject { ["label"] = label, ["direction_label"] = direction, ["action"] = action, ["note"] = note, ["values"] = values };
    }

    private static List<(string, string)> ProfileValues(string kind, string description, JsonObject rule, JsonObject settings)
    {
        var rows = new List<(string, string)>
        {
            ("Kind", kind == MatchProfiles.Simple ? "Simple" : kind == MatchProfiles.Advanced ? "Advanced" : "Checks only"),
            ("Description", description.Length > 0 ? description : "None"),
        };
        rows.AddRange(RuleValues(rule)!);
        foreach (var (key, label) in SettingLabels)
            if (settings[key] is JsonValue value) rows.Add((label, value.TryGetValue<bool>(out var on) ? on ? "On" : "Off" : MatchProfiles.Number(value) is { } number ? MatchProfileFile.Plain(number) : value.ToJsonString()));
        if (settings["weights"] is JsonObject weights)
            foreach (var name in Weights)
                if (MatchProfiles.Number(weights[name]) is { } weight) rows.Add(("Weight of " + name + " evidence", MatchProfileFile.Plain(weight)));
        return rows;
    }

    private static List<(string, string)>? RuleValues(JsonObject? rule)
    {
        if (rule is null) return [("Automatic matching", "Inherited (no own rule)"), .. CheckLabels.Select(check => (check.Label, "Inherited"))];
        var rows = new List<(string, string)> { ("Automatic matching", rule["enabled"] is JsonValue enabled && enabled.TryGetValue<bool>(out var on) && on ? "On" : "Off") };
        foreach (var (key, label) in CheckLabels)
            rows.Add((label, MatchProfiles.Number(rule["checks"]?[key]) is { } number ? "At least " + MatchProfileFile.Percent(number) : "Not required"));
        return rows;
    }

    private static string Trim(string text, int length) => text.Length <= length ? text : text[..length] + "…";
}

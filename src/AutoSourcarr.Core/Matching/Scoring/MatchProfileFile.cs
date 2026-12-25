using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using AutoSourcarr.Core.Catalogue.Sharing;
using AutoSourcarr.Core.Compatibility;
using AutoSourcarr.Core.Sources.Configuration;

namespace AutoSourcarr.Core.Matching.Scoring;

/// <summary>One profile of a matching profile file. <see cref="Delete"/>: the file asks to remove the saved profile of this name
/// (only the "Profile before import" file writes it, so an import can be undone).</summary>
public sealed record MatchProfileFileProfile(string Name, string Description, string Kind, JsonObject Rule, JsonObject Settings, bool Delete);

/// <summary>One per-source or per-group rule of a file. A source is named by its portable source id (the same id on every
/// instance, as in the catalogue sharing format), a group by its name. A null <see cref="Rule"/> means "no own rule: inherit".</summary>
public sealed record MatchProfileFileRule(string Scope, string SourceId, string SourceName, string SourceLanguage, string GroupName, string Direction, JsonObject? Rule)
{
    public string Subject => Scope == "source" ? SourceId : GroupName;
    public string Label => Scope == "source"
        ? (SourceName.Length > 0 ? SourceName : "Source") + (SourceLanguage.Length > 0 ? " (" + SourceLanguage + ")" : "") + " · " + SourceId
        : "Group “" + GroupName + "”";
}

/// <summary>A read file. <see cref="Refusals"/> lists every value the app will not take; one refusal refuses the whole file.</summary>
public sealed record MatchProfileDocument(string Name, string Description, string AppVersion, string ExportedAt, int FileVersion, string Sha256,
    IReadOnlyList<MatchProfileFileProfile> Profiles, IReadOnlyList<MatchProfileFileRule> Rules, IReadOnlyList<string> Refusals, IReadOnlyList<string> Notes);

/// <summary>
/// 0.6.1 (MAT-7): the matching profile file, a small human-readable JSON document that carries saved matching profiles and
/// the per-source / per-group matching rules from one instance to another (like TRaSH Guides for Sonarr). Its version is
/// <c>profile_format</c> of the compatibility list (PIPE-4). The file holds no instance data: sources are named by their
/// portable id, groups by name, and nothing else of the instance is written.
/// Hard rule 2: a file can only say what the editor lets an admin set. Every rule goes through
/// <see cref="MatchingRuleConfiguration.Validate"/> and every profile through <see cref="MatchProfiles.Build"/>, values
/// outside the scorer's limits are refused instead of clamped, and any name the app does not know refuses the whole file,
/// so a file cannot lower the 0.94 title floor or switch off an edition or identity check.
/// </summary>
public static partial class MatchProfileFile
{
    public const string Format = "autosourcarr-match-profile";
    /// <summary>The profile format this build writes (compatibility.json profile_format.version).</summary>
    public const int FileVersion = 3;
    public const int MaximumBytes = 256 * 1024;
    public const int MaximumProfiles = 200;
    public const int MaximumRules = 2000;
    public const string TooLarge = "The file is larger than 256 KiB. A matching profile file is small; choose the file AutoSourcarr exported.";
    /// <summary>Hard rule 1, shown with every preview and result.</summary>
    public const string Statement = "Importing a profile file only changes the rules used for matching from now on. Existing matches, manual decisions, rejected matches and separate entries stay exactly as they are.";
    private static readonly string[] HeaderFields = ["format", "profile_format", "app_version", "min_app_version", "name", "description", "exported_at", "profiles", "rules"];
    private static readonly string[] Checks = ["title", "summary", "author", "tags"];
    private static readonly UTF8Encoding Utf8 = new(false, true);

    /// <summary>The limits <see cref="MatchScoringOptions.Normalized"/> clamps advanced settings to. A file value outside them is
    /// refused: clamping it silently would make the file mean something other than what it says.</summary>
    internal static readonly IReadOnlyDictionary<string, (double Low, double High, bool Whole)> AdvancedRanges = new Dictionary<string, (double, double, bool)>(StringComparer.Ordinal)
    {
        ["generic_floor"] = (MatchScorer.GenericTitleFloor, 1, false), ["author_agreement"] = (.7, 1, false), ["author_conflict"] = (.35, .7, false),
        ["year_tolerance"] = (0, 1, true), ["cover_agreement_distance"] = (0, 12, true), ["cover_conflict_distance"] = (16, 32, true),
        ["summary_corroboration"] = (.7, 1, false),
    };
    internal const double MaximumWeight = .05;

    [GeneratedRegex(@"\A[0-9A-Za-z][0-9A-Za-z.+-]{0,63}\z", RegexOptions.CultureInvariant)]
    private static partial Regex VersionText();

    /// <summary>The header of a file this build writes; the caller adds profiles and rules.</summary>
    public static JsonObject Header(string name, string description, DateTimeOffset exportedAt) => new()
    {
        ["format"] = Format, ["profile_format"] = FileVersion, ["app_version"] = CompatibilityList.RunningVersion,
        // What an older reader names in its "Version mismatch: version X required".
        ["min_app_version"] = CompatibilityList.Current.ProfileReaderAppVersion(FileVersion) ?? CompatibilityList.RunningVersion,
        ["name"] = name, ["description"] = description,
        ["exported_at"] = exportedAt.UtcDateTime.ToString("yyyy-MM-ddTHH:mm:ssZ", CultureInfo.InvariantCulture),
    };

    public static bool NameAllowed(string name) => name.Length is > 0 and <= 80 && !name.Any(character => character < 32 || character == 127);
    public static bool DescriptionAllowed(string description) => description.Length <= 500 && !description.Any(character => character < 32 && character is not ('\n' or '\t'));

    /// <summary>
    /// Reads a file strictly (UTF-8, plain JSON, no duplicate names, at most 256 KiB). Not a profile file, or broken JSON:
    /// 400 with the place of the error. A newer <c>profile_format</c>: 409 with exactly "Version mismatch: version X
    /// required". An older one is read and upgraded in memory (a note says so). Values the app refuses are collected in
    /// <see cref="MatchProfileDocument.Refusals"/>.
    /// </summary>
    public static MatchProfileDocument Decode(ReadOnlySpan<byte> raw)
    {
        if (raw.IsEmpty) throw new MatchingProfileException(400, "The file is empty. Choose a matching profile file exported by AutoSourcarr.");
        if (raw.Length > MaximumBytes) throw new MatchingProfileException(413, TooLarge);
        var sha = Convert.ToHexStringLower(SHA256.HashData(raw));
        if (raw.StartsWith((ReadOnlySpan<byte>)[0xEF, 0xBB, 0xBF])) raw = raw[3..];
        JsonObject root;
        try
        {
            var text = Utf8.GetString(raw);
            var options = new JsonDocumentOptions { MaxDepth = 12 };
            using (var document = JsonDocument.Parse(text, options)) CheckDuplicates(document.RootElement);
            root = JsonNode.Parse(text, documentOptions: options) as JsonObject
                ?? throw new MatchingProfileException(400, "This is not a matching profile file: it must be one JSON object.");
        }
        catch (DecoderFallbackException) { throw new MatchingProfileException(400, "The file is not UTF-8 text. Choose a matching profile file exported by AutoSourcarr."); }
        catch (JsonException error)
        {
            throw new MatchingProfileException(400, "The file is not valid JSON" + (error.LineNumber is { } line
                ? " (line " + (line + 1).ToString(CultureInfo.InvariantCulture) + ", position " + ((error.BytePositionInLine ?? 0) + 1).ToString(CultureInfo.InvariantCulture) + ")" : "")
                + ". Comments, trailing commas and repeated names are not allowed.");
        }
        if (Text(root["format"]) != Format) throw new MatchingProfileException(400, "This is not an AutoSourcarr matching profile file (its format must be \"" + Format + "\").");
        if (!Whole(root["profile_format"], out var version) || version < 1) throw new MatchingProfileException(400, "profile_format must be a whole number of 1 or more.");
        if (version > FileVersion)
        {
            // X: the file's own min_app_version, else what the local compatibility list knows, else the writer, else the format number.
            var known = version <= int.MaxValue ? CompatibilityList.Current.ProfileReaderAppVersion((int)version) : null;
            throw new MatchingProfileException(409, CatalogueFormat.MismatchMessage(Version(root["min_app_version"]) ?? known ?? Version(root["app_version"])
                ?? version.ToString(CultureInfo.InvariantCulture)));
        }
        var unknown = root.Select(pair => pair.Key).Where(key => !HeaderFields.Contains(key)).ToArray();
        if (unknown.Length > 0) throw new MatchingProfileException(400, "The file has a field this app does not know: " + string.Join(", ", unknown) + ". Nothing was read.");
        var name = Text(root["name"])?.Trim() ?? "";
        if (!NameAllowed(name)) throw new MatchingProfileException(400, "The file needs a name of 1–80 characters without line breaks.");
        var description = root["description"] is null ? "" : Text(root["description"])?.Trim() ?? "\u0001";
        if (!DescriptionAllowed(description)) throw new MatchingProfileException(400, "The file's description must be text of at most 500 characters.");
        var app = Version(root["app_version"]) ?? throw new MatchingProfileException(400, "The file needs an app_version (the AutoSourcarr version that wrote it).");
        if (root["min_app_version"] is not null && Version(root["min_app_version"]) is null) throw new MatchingProfileException(400, "min_app_version must be a version number.");
        var exported = Text(root["exported_at"]) ?? "";
        if (!DateTimeOffset.TryParse(exported, CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal, out _) || exported.Length > 40)
            throw new MatchingProfileException(400, "The file needs exported_at, the date and time it was written (for example 2026-12-24T10:00:00Z).");
        var profileNodes = Array(root, "profiles"); var ruleNodes = Array(root, "rules");
        if (profileNodes.Count > MaximumProfiles) throw new MatchingProfileException(400, "A file holds at most 200 profiles.");
        if (ruleNodes.Count > MaximumRules) throw new MatchingProfileException(400, "A file holds at most 2000 rules.");

        var refusals = new List<string>(); var notes = new List<string>();
        if (version < FileVersion)
            notes.Add("This file uses the older profile format " + version.ToString(CultureInfo.InvariantCulture)
                + (CompatibilityList.Current.ProfileReaderAppVersion((int)version) is { } since ? " (AutoSourcarr " + since + ")" : "")
                + ". It was read and upgraded to format " + FileVersion.ToString(CultureInfo.InvariantCulture) + " in memory; the file itself is unchanged.");
        if (profileNodes.Count == 0 && ruleNodes.Count == 0) refusals.Add("The file holds no profiles and no rules.");
        var profiles = new List<MatchProfileFileProfile>(); var rules = new List<MatchProfileFileRule>();
        var readyMade = MatchProfiles.ReadyMadeProfiles().Select(profile => profile.Name).ToHashSet(StringComparer.OrdinalIgnoreCase);
        var names = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        for (var index = 0; index < profileNodes.Count; index++)
        {
            if (ReadProfile(profileNodes[index], index, (int)version, refusals) is not { } profile) continue;
            if (readyMade.Contains(profile.Name)) refusals.Add("Profile “" + profile.Name + "”: this is the name of a ready-made profile. Ready-made profiles are fixed and cannot be changed by a file.");
            else if (!names.Add(profile.Name)) refusals.Add("Profile “" + profile.Name + "” is in the file twice.");
            else profiles.Add(profile);
        }
        var keys = new HashSet<(string, string, string)>();
        for (var index = 0; index < ruleNodes.Count; index++)
        {
            if (ReadRule(ruleNodes[index], index, (int)version, refusals) is not { } rule) continue;
            if (!keys.Add((rule.Scope, rule.Scope == "group" ? rule.GroupName.ToUpperInvariant() : rule.SourceId, rule.Direction)))
                refusals.Add("Rule for " + rule.Label + " (" + DirectionLabel(rule.Direction) + ") is in the file twice.");
            else rules.Add(rule);
        }
        return new(name, description, app, exported, (int)version, sha, profiles, rules, refusals, notes);
    }

    private static MatchProfileFileProfile? ReadProfile(JsonNode? node, int index, int version, List<string> refusals)
    {
        var where = "Profile " + (index + 1).ToString(CultureInfo.InvariantCulture);
        if (node is not JsonObject item) { refusals.Add(where + " is not an object."); return null; }
        var name = Text(item["name"])?.Trim() ?? "";
        if (!NameAllowed(name)) { refusals.Add(where + " needs a name of 1–80 characters without line breaks."); return null; }
        where = "Profile “" + name + "”";
        // Version 1 is the 0.4.x preset (a rule only), version 2 adds the simple/advanced kind and settings, version 3 the undo entry.
        string[] allowed = version == 1 ? ["name", "description", "rule"] : version == 2 ? ["name", "description", "rule", "kind", "settings"] : ["name", "description", "rule", "kind", "settings", "delete"];
        var unknown = item.Select(pair => pair.Key).Where(key => !allowed.Contains(key)).ToArray();
        if (unknown.Length > 0) { refusals.Add(where + " has a name this app does not know: " + string.Join(", ", unknown) + "."); return null; }
        if (item["delete"] is { } delete)
        {
            if (delete is not JsonValue flag || !flag.TryGetValue<bool>(out var on) || !on || item.Count != 2) { refusals.Add(where + ": a delete entry is exactly {name, delete: true}."); return null; }
            return new(name, "", "", new JsonObject(), new JsonObject(), true);
        }
        var description = item["description"] is null ? "" : Text(item["description"])?.Trim() ?? "\u0001";
        if (!DescriptionAllowed(description)) { refusals.Add(where + ": the description must be text of at most 500 characters."); return null; }
        var kind = item["kind"] is null ? "custom" : Text(item["kind"]) ?? "";
        if (kind is not ("custom" or MatchProfiles.Simple or MatchProfiles.Advanced))
        { refusals.Add(where + ": kind must be custom, simple or advanced (ready-made profiles are fixed and are not part of a file)."); return null; }
        if (item["settings"] is not (null or JsonObject)) { refusals.Add(where + ": settings must be an object."); return null; }
        var settings = item["settings"] as JsonObject ?? new JsonObject();
        var before = refusals.Count;
        try
        {
            if (kind == "custom")
            {
                if (settings.Count > 0) refusals.Add(where + ": a custom profile has checks only; settings belong to simple and advanced profiles.");
                var rule = ReadRuleValue(item["rule"], where, refusals);
                return refusals.Count == before && rule is not null ? new(name, description, kind, rule, new JsonObject(), false) : null;
            }
            if (kind == MatchProfiles.Simple)
            {
                var (built, clean) = MatchProfiles.Build(kind, (JsonObject)settings.DeepClone());
                if (item["rule"] is not null && ReadRuleValue(item["rule"], where, refusals) is { } given && !Same(given, built))
                    refusals.Add(where + ": its checks do not match its simple switches. The checks of a simple profile follow from the switches.");
                return refusals.Count == before ? new(name, description, kind, built, clean, false) : null;
            }
            if (settings.ContainsKey("checks")) refusals.Add(where + ": the checks of an advanced profile belong in its rule, not in its settings.");
            var advancedRule = ReadRuleValue(item["rule"], where, refusals);
            if (advancedRule is not null && advancedRule["enabled"]!.GetValue<bool>() is false) refusals.Add(where + ": an advanced profile is always on; use a custom profile to switch automatic matching off.");
            foreach (var pair in settings)
            {
                if (AdvancedRanges.TryGetValue(pair.Key, out var range) && MatchProfiles.Number(pair.Value) is { } number
                    && (number < range.Low || number > range.High || range.Whole && number != Math.Floor(number)))
                    refusals.Add(where + ": " + pair.Key + " is " + Plain(number) + "; this app allows " + (range.Whole ? "a whole number from " : "") + Plain(range.Low) + " to " + Plain(range.High) + ".");
                if (pair.Key == "weights" && pair.Value is JsonObject weights)
                    foreach (var weight in weights)
                        if (MatchProfiles.Number(weight.Value) is { } value && (value < 0 || value > MaximumWeight))
                            refusals.Add(where + ": the " + weight.Key + " weight is " + Plain(value) + "; this app allows 0 to " + Plain(MaximumWeight) + ".");
            }
            if (refusals.Count > before || advancedRule is null) return null;
            var input = (JsonObject)settings.DeepClone(); input["checks"] = advancedRule["checks"]!.DeepClone();
            var (rule2, clean2) = MatchProfiles.Build(kind, input);
            return new(name, description, kind, rule2, clean2, false);
        }
        catch (MatchingProfileException error) { refusals.Add(where + ": " + error.Message); return null; }
    }

    private static MatchProfileFileRule? ReadRule(JsonNode? node, int index, int version, List<string> refusals)
    {
        var where = "Rule " + (index + 1).ToString(CultureInfo.InvariantCulture);
        if (node is not JsonObject item) { refusals.Add(where + " is not an object."); return null; }
        var scope = Text(item["scope"]) ?? ""; var direction = Text(item["direction"]) ?? "";
        if (scope is not ("source" or "group")) { refusals.Add(where + ": scope must be source or group."); return null; }
        if (direction is not ("internal" or "external")) { refusals.Add(where + ": direction must be internal (same source) or external (different sources)."); return null; }
        var unknown = item.Select(pair => pair.Key).Where(key => key is not ("scope" or "direction" or "rule") && key != scope).ToArray();
        if (unknown.Length > 0) { refusals.Add(where + " has a name this app does not know: " + string.Join(", ", unknown) + "."); return null; }
        if (item[scope] is not JsonObject subject) { refusals.Add(where + " needs a " + scope + " object."); return null; }
        string sourceId = "", sourceName = "", language = "", group = "";
        if (scope == "source")
        {
            if (subject.Any(pair => pair.Key is not ("id" or "name" or "lang"))) { refusals.Add(where + ": a source is {id, name, lang}."); return null; }
            sourceId = Text(subject["id"]) ?? ""; sourceName = Label(subject["name"]); language = Label(subject["lang"]);
            // The portable source id of the sharing format: the extension's own stable number, never a local or unknown source.
            try { PortableIdentity.StableSource(sourceId, canonical: true); }
            catch (ArgumentException) { refusals.Add(where + ": “" + Short(sourceId) + "” is not a portable source id."); return null; }
            where = "Rule for " + (sourceName.Length > 0 ? sourceName : "source") + " · " + sourceId + " (" + DirectionLabel(direction) + ")";
        }
        else
        {
            if (subject.Any(pair => pair.Key != "name")) { refusals.Add(where + ": a group is {name}."); return null; }
            group = Text(subject["name"])?.Trim() ?? "";
            if (!NameAllowed(group)) { refusals.Add(where + ": a group needs a name of 1–80 characters."); return null; }
            where = "Rule for group “" + group + "” (" + DirectionLabel(direction) + ")";
        }
        if (!item.ContainsKey("rule")) { refusals.Add(where + " has no rule."); return null; }
        if (item["rule"] is null)
        {
            if (version < FileVersion) { refusals.Add(where + ": profile format " + version.ToString(CultureInfo.InvariantCulture) + " has no empty rules."); return null; }
            return new(scope, sourceId, sourceName, language, group, direction, null);
        }
        var before = refusals.Count;
        var rule = ReadRuleValue(item["rule"], where, refusals);
        return rule is not null && refusals.Count == before ? new(scope, sourceId, sourceName, language, group, direction, rule) : null;
    }

    /// <summary>
    /// One rule {enabled, checks} with a plain reason for every refusal, then the released contract
    /// (<see cref="MatchingRuleConfiguration.Validate"/>) as the authority, exactly as the editor's save does.
    /// </summary>
    private static JsonObject? ReadRuleValue(JsonNode? node, string where, List<string> refusals)
    {
        if (node is not JsonObject rule) { refusals.Add(where + " needs a rule {enabled, checks}."); return null; }
        var before = refusals.Count;
        var unknown = rule.Select(pair => pair.Key).Where(key => key is not ("enabled" or "checks")).ToArray();
        if (unknown.Length > 0) refusals.Add(where + ": the rule has a name this app does not know: " + string.Join(", ", unknown) + ". A file can only set the title, summary, author and tags checks; the edition and identity checks always apply.");
        if (rule["enabled"] is not JsonValue enabled || !enabled.TryGetValue<bool>(out var active)) { refusals.Add(where + ": enabled must be true or false."); return null; }
        if (rule["checks"] is not JsonObject checks) { refusals.Add(where + ": checks must be an object."); return null; }
        foreach (var pair in checks)
        {
            if (!Checks.Contains(pair.Key))
            { refusals.Add(where + ": unknown check “" + Short(pair.Key) + "”. A file can only set the title, summary, author and tags checks; the edition and identity checks always apply and cannot be switched off."); continue; }
            if (MatchProfiles.Number(pair.Value) is not { } number) { refusals.Add(where + ": the " + pair.Key + " check must be a number between 0 and 1."); continue; }
            if (pair.Key == "title" && number < MatchScorer.MinimumFloor)
                refusals.Add(where + ": the title check is " + Percent(number) + ", below the 94% minimum. Automatic matching never goes below 94% title similarity.");
            else if (number < .01 || number > 1) refusals.Add(where + ": the " + pair.Key + " check is " + Percent(number) + "; it must be between 1% and 100%.");
        }
        if (active && checks.Count == 0) refusals.Add(where + ": a rule that is on needs at least one check.");
        if (refusals.Count > before) return null;
        try { return MatchingRuleConfiguration.Validate(rule); }
        catch (ArgumentException error) { refusals.Add(where + ": " + error.Message); return null; }
    }

    /// <summary>The same rule or settings whatever the number spelling or the order of names (0.970 is 0.97).</summary>
    internal static bool Same(JsonNode? left, JsonNode? right) => Canonical(left)?.ToJsonString() == Canonical(right)?.ToJsonString();

    internal static JsonNode? Canonical(JsonNode? node) => node switch
    {
        null => null,
        JsonObject item => new JsonObject(item.OrderBy(pair => pair.Key, StringComparer.Ordinal).Select(pair => KeyValuePair.Create(pair.Key, Canonical(pair.Value)))),
        JsonArray array => new JsonArray(array.Select(Canonical).ToArray()),
        JsonValue value when MatchProfiles.Number(value) is { } number => JsonValue.Create(number),
        _ => node.DeepClone(),
    };

    public static string DirectionLabel(string direction) => direction == "internal" ? "same source" : "different sources";
    internal static string Percent(double value) => Plain(Math.Round(value * 100, 2)) + "%";
    internal static string Plain(double value) => value.ToString("0.####", CultureInfo.InvariantCulture);

    private static void CheckDuplicates(JsonElement value)
    {
        if (value.ValueKind == JsonValueKind.Object)
        {
            var names = new HashSet<string>(StringComparer.Ordinal);
            foreach (var property in value.EnumerateObject())
            {
                if (!names.Add(property.Name)) throw new MatchingProfileException(400, "The file names “" + Short(property.Name) + "” twice in one object. Each name may appear once.");
                CheckDuplicates(property.Value);
            }
        }
        else if (value.ValueKind == JsonValueKind.Array) foreach (var item in value.EnumerateArray()) CheckDuplicates(item);
    }

    private static JsonArray Array(JsonObject root, string name) => root[name] switch
    {
        null => new JsonArray(),
        JsonArray array => array,
        _ => throw new MatchingProfileException(400, name + " must be a list."),
    };

    private static string? Text(JsonNode? node) => node is JsonValue value && value.GetValueKind() == JsonValueKind.String ? value.GetValue<string>() : null;
    private static string? Version(JsonNode? node) => Text(node) is { } text && VersionText().IsMatch(text) ? text : null;
    private static bool Whole(JsonNode? node, out long number)
    {
        number = 0;
        return node is JsonValue value && value.GetValueKind() == JsonValueKind.Number && long.TryParse(value.ToJsonString(), NumberStyles.None, CultureInfo.InvariantCulture, out number);
    }
    /// <summary>A display-only text of the file (source name, language): bounded, without control characters.</summary>
    private static string Label(JsonNode? node) => Text(node) is { } text ? Short(new string(text.Where(character => character >= 32 && character != 127).ToArray()).Trim()) : "";
    private static string Short(string text) => text.Length <= 80 ? text : text[..80] + "…";
}

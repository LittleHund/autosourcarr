using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using AutoSourcarr.Core.Catalogue.Gallery;
using AutoSourcarr.Core.Matching.Decisions;
using AutoSourcarr.Core.Persistence;
using AutoSourcarr.Core.Serialization;

namespace AutoSourcarr.Core.Catalogue.Tags;

/// <summary>One synonym: tags named <see cref="From"/> in <see cref="Namespace"/> count as <see cref="To"/>. Origin is "built-in" or "user".</summary>
public sealed record TagSynonym(string Namespace, string From, string To, string Origin);

public sealed class TagSynonymException(string message) : ArgumentException(message);

/// <summary>
/// The tag synonym map (MAT-3 evidence and gallery tag comparison): a small built-in vocabulary (the released 0.4.x
/// aliases plus unambiguous format words), user edits kept in the catalogue <c>settings</c> row <see cref="SettingsKey"/>,
/// and the reviewed same/different tag pairs (<c>tag_reviews</c>). Source tags stay stored exactly as the source sent
/// them; the map is applied whenever tags are compared, merged or used as edition evidence. A synonym never merges
/// entries on its own.
/// </summary>
public sealed class TagSynonyms(SqliteDatabase database)
{
    public const string SettingsKey = "tag_synonyms";
    public const int MaximumUserSynonyms = 2000;
    // The built-in vocabulary (the released 0.4.x aliases and the format words used as edition evidence, in the
    // namespaces tag, category and type) is in the matching core library (blood/autosourcarr_core/tags.blood,
    // TAG_BUILT_IN_FROM / TAG_BUILT_IN_TO); it is asked once. A failed call is not kept, so the next use asks again.
    private static readonly Lazy<IReadOnlyList<TagSynonym>> BuiltInList = new(BloodCore.BloodCatalogue.TagBuiltIn, LazyThreadSafetyMode.PublicationOnly);

    public static IReadOnlyList<TagSynonym> BuiltIn => BuiltInList.Value;

    /// <summary>The effective map (one catalogue read).</summary>
    public TagSynonymMap Load() => database.Read(DatabaseFile.Catalog, c => Load(c));

    /// <summary>The effective map inside the caller's catalogue session.</summary>
    public static TagSynonymMap Load(DatabaseSession catalog)
    {
        ArgumentNullException.ThrowIfNull(catalog);
        var user = ReadUser(catalog);
        var tags = new Dictionary<long, JsonObject>(); var reviews = new List<JsonObject>();
        foreach (var row in catalog.Query("SELECT r.left_id,r.right_id,r.decision,l.namespace lns,l.name lname,t.namespace rns,t.name rname FROM tag_reviews r JOIN tags l ON l.id=r.left_id JOIN tags t ON t.id=r.right_id ORDER BY r.left_id,r.right_id"))
        {
            var left = row.Integer("left_id"); var right = row.Integer("right_id");
            tags[left] = new() { ["id"] = left, ["namespace"] = row.Text("lns"), ["name"] = row.Text("lname") };
            tags[right] = new() { ["id"] = right, ["namespace"] = row.Text("rns"), ["name"] = row.Text("rname") };
            reviews.Add(new() { ["left_id"] = left, ["right_id"] = right, ["decision"] = row.Text("decision") });
        }
        var reviewed = reviews.Count == 0 ? new Dictionary<string, string>(StringComparer.Ordinal) : GalleryTagEquivalence.Mapping(tags.Values.ToArray(), reviews);
        return new TagSynonymMap(user, reviewed);
    }

    /// <summary>Replaces the user synonyms. <paramref name="expectedRevision"/> (when given) must match the current one.</summary>
    public TagSynonymMap Save(IReadOnlyList<TagSynonym> synonyms, string? expectedRevision, IDecisionLog decisions, DecisionActor actor)
    {
        ArgumentNullException.ThrowIfNull(synonyms); ArgumentNullException.ThrowIfNull(decisions); ArgumentNullException.ThrowIfNull(actor);
        var cleaned = Validate(synonyms);
        return database.Write(DatabaseFile.Catalog, c =>
        {
            var before = ReadUser(c);
            if (expectedRevision is { Length: > 0 } && expectedRevision != Revision(before))
                throw new InvalidOperationException("The synonyms changed since they were loaded. Reload and try again.");
            var json = Json(cleaned);
            c.Execute("INSERT INTO settings(key,value) VALUES($key,$value) ON CONFLICT(key) DO UPDATE SET value=excluded.value",
                ("$key", SettingsKey), ("$value", json.ToJsonString()));
            decisions.Record(new DecisionEvent("tags.synonyms", actor, [], [], "Tag synonyms edited",
                new JsonObject { ["synonyms"] = Json(before) }, new JsonObject { ["synonyms"] = json.DeepClone() }));
            return Load(c);
        });
    }

    /// <summary>Normalizes, de-duplicates and checks user synonyms (no self-loops except a deliberate built-in override, no cycles).</summary>
    public static IReadOnlyList<TagSynonym> Validate(IReadOnlyList<TagSynonym> synonyms)
    {
        ArgumentNullException.ThrowIfNull(synonyms);
        if (synonyms.Count > MaximumUserSynonyms) throw new TagSynonymException("At most " + MaximumUserSynonyms + " synonyms can be saved.");
        // The checks are in the matching core library (tags.blood, tag_validate): each entry in turn is normalized and
        // checked (a name and a meaning, no creator namespace, no self-mapping except to switch a built-in off, not
        // listed twice), then the whole list for loops; the answer is the cleaned list in order, or what is wrong.
        // An entry without a namespace value cannot be sent: the entries before it are checked first, as before.
        var count = 0;
        while (count < synonyms.Count && synonyms[count].Namespace is not null) count++;
        var answer = BloodCore.BloodCatalogue.TagValidate(synonyms, count);
        switch (answer.Code)
        {
            case 1: throw new TagSynonymException("Every synonym needs a tag name and the tag it means.");
            case 2: throw new TagSynonymException("Creator, character, parody and language names are never treated as synonyms.");
            case 3: throw new TagSynonymException("'" + synonyms[answer.Index].From + "' cannot be a synonym of itself.");
            case 4: throw new TagSynonymException("'" + synonyms[answer.Index].From + "' is listed twice.");
        }
        if (count < synonyms.Count) _ = synonyms[count].Namespace.Length; // the null reference the C# code met here
        if (answer.Code == 5) throw new TagSynonymException("Synonyms form a loop at '" + answer.Key + "'.");
        return answer.Cleaned;
    }

    public static string Revision(IReadOnlyList<TagSynonym> user) =>
        Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(CanonicalJson.Text(Json(user))))).ToLowerInvariant()[..16];

    internal static JsonArray Json(IEnumerable<TagSynonym> values) => new(values.Select(item => (JsonNode)new JsonObject
    { ["namespace"] = item.Namespace, ["from"] = item.From, ["to"] = item.To }).ToArray());

    private static List<TagSynonym> ReadUser(DatabaseSession c)
    {
        var result = new List<TagSynonym>();
        if (c.Scalar("SELECT value FROM settings WHERE key=$key", ("$key", SettingsKey)) is not string raw) return result;
        JsonNode? parsed;
        try { parsed = JsonNode.Parse(raw); } catch (JsonException) { return result; }
        if (parsed is not JsonArray array) return result;
        foreach (var item in array.OfType<JsonObject>())
        {
            var ns = item["namespace"] is JsonValue a && a.TryGetValue<string>(out var nsText) ? nsText : "tag";
            var from = item["from"] is JsonValue b && b.TryGetValue<string>(out var fromText) ? fromText : "";
            var to = item["to"] is JsonValue d && d.TryGetValue<string>(out var toText) ? toText : "";
            if (from.Length != 0 && to.Length != 0) result.Add(new TagSynonym(ns, from, to, "user"));
        }
        return result;
    }
}

/// <summary>An immutable effective synonym map. Keys are "namespace:normalized name".</summary>
public sealed class TagSynonymMap
{
    // The map as the matching core library takes it (the user's entries and the reviewed groups; the library adds the
    // built-in vocabulary, which user entries with the same name override). Following an entry to its canonical key
    // is the library's (blood/autosourcarr_core/tags.blood, TagMap; operations 225 and 226).
    private readonly byte[] _record;
    // Answers the library gave for keys outside Mapping, so that the same tag is not asked again and again.
    private readonly AutoSourcarr.Core.Collections.BoundedLruCache<string, string> _answers = new(4096);

    internal TagSynonymMap(IReadOnlyList<TagSynonym> user, IReadOnlyDictionary<string, string> reviewed)
    {
        User = user;
        _record = BloodCore.BloodCatalogue.TagMapRecord(user, reviewed);
        Revision = TagSynonyms.Revision(user);
        var (loop, mapping) = BloodCore.BloodCatalogue.TagMapKeys(_record);
        if (loop is not null) throw new TagSynonymException("Synonyms form a loop at '" + loop + "'.");
        Mapping = mapping;
    }

    // Made on first use (it asks the library for its keys); a failed call is not kept.
    private static readonly Lazy<TagSynonymMap> EmptyMap = new(() => new([], new Dictionary<string, string>(StringComparer.Ordinal)), LazyThreadSafetyMode.PublicationOnly);
    public static TagSynonymMap Empty => EmptyMap.Value;
    public IReadOnlyList<TagSynonym> User { get; }
    public string Revision { get; }
    /// <summary>Key → canonical key for every key the map knows; the form <see cref="GalleryTagEquivalence.CanonicalKeys"/> takes.</summary>
    public IReadOnlyDictionary<string, string> Mapping { get; }

    /// <summary>Built-in entries that no user entry overrides, followed by the user entries.</summary>
    public IReadOnlyList<TagSynonym> Effective => TagSynonyms.BuiltIn
        .Where(item => !User.Any(user => user.Namespace == item.Namespace && user.From == item.From)).Concat(User).ToArray();

    /// <summary>The canonical "namespace:name" of one tag name.</summary>
    public string Canonical(string ns, string name) =>
        CanonicalKey(new JsonObject { ["namespace"] = ns, ["name"] = name }) ?? CanonicalKey(ns + ":" + GalleryTagEquivalence.Normalize(name));

    /// <summary>The canonical key of a source tag value (string "ns:name" or {namespace,name}); null when it is not a tag.</summary>
    public string? CanonicalKey(JsonNode? tag) => GalleryTagEquivalence.Facts(tag) is { } parsed ? CanonicalKey(parsed.Key) : null;

    public IReadOnlySet<string> CanonicalKeys(IEnumerable<JsonNode?> tags)
    {
        ArgumentNullException.ThrowIfNull(tags);
        var result = new HashSet<string>(StringComparer.Ordinal);
        foreach (var tag in tags) if (CanonicalKey(tag) is { } key) result.Add(key);
        return result;
    }

    /// <summary>Adds "canonical" to each indexed tag ({namespace,name,normalized}) without changing the stored source fact.</summary>
    public IReadOnlyList<JsonObject> Annotate(IEnumerable<JsonObject> tags)
    {
        ArgumentNullException.ThrowIfNull(tags);
        return tags.Select(tag =>
        {
            var copy = (JsonObject)tag.DeepClone();
            copy["canonical"] = CanonicalKey(copy["namespace"]?.GetValue<string>() + ":" + copy["normalized"]?.GetValue<string>());
            return copy;
        }).ToArray();
    }

    internal string CanonicalKey(string key)
    {
        // Every key the map knows was answered when the map was made; other keys are asked once and remembered.
        if (Mapping.TryGetValue(key, out var known) || _answers.TryGet(key, out known)) return known;
        var answer = BloodCore.BloodCatalogue.TagCanonicalKey(_record, key) ?? throw new TagSynonymException("Synonyms form a loop at '" + key + "'.");
        _answers.Set(key, answer);
        return answer;
    }
}

// REFERENCE: the C# implementation as it shipped before Blood piece 4 (commit 3a55ea9: Catalogue/Gallery/GalleryTagEquivalence.cs
// and the pure parts of Catalogue/Tags/TagSynonyms.cs), kept in the test project only. The app does not contain this
// code: the Blood library (blood/autosourcarr_core) answers there, and the parity tests (BloodCatalogueParityTests)
// check the library against this file. Do not "fix" behaviour here: it defines what is correct.
using System.Security.Cryptography;
using System.Text;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using AutoSourcarr.Core.Catalogue.Gallery;
using AutoSourcarr.Core.Catalogue.Tags;
using AutoSourcarr.Core.Serialization;
// The general Unicode helpers stayed in the app as C# (they serve sign-in keys and sorts): the reference uses them as
// it always did. Inside the library the tag logic uses its own copies (cat_unicode.blood), checked against these.
using AutoSourcarr.Core.Unicode;

namespace AutoSourcarr.Tests.BloodCore.Reference;

internal static class GalleryTagEquivalenceReference
{
    private static readonly Dictionary<string, string> Aliases = new(StringComparer.Ordinal) { ["sci fi"]="science fiction",["sci-fi"]="science fiction",["scifi"]="science fiction",["full color"]="full colour",["full-color"]="full colour",["full-colour"]="full colour",["colour"]="color",["greyscale"]="grayscale",["one-shot"]="one shot",["oneshot"]="one shot" };
    private static readonly Dictionary<string, string> Namespaces = new(StringComparer.Ordinal) { ["artists"]="artist",["authors"]="author",["groups"]="circle",["group"]="circle",["languages"]="language",["characters"]="character",["parodies"]="parody",["genres"]="tag",["genre"]="tag",["tags"]="tag",["misc"]="tag",["general"]="tag" };
    internal static readonly Regex TagSpace = new(@"[\s\x1c-\x1f]+");
    internal static readonly Regex TagNamespace = new("^[a-zA-Z _-]{1,30}$");
    public static string Normalize(string value) => Regex.Replace(UnicodeCaseFold.Fold(value.Normalize(NormalizationForm.FormKC)).Replace('_', ' '), @"[\s\x1c-\x1f]+", " ").Trim();
    public static JsonObject? Tag(JsonNode? value)
    {
        string name, ns;
        if (value is JsonObject obj) { name = UnicodeCaseFold.Truncate(GalleryJson.First(obj["name"], obj["tag"]).Trim(), 200); ns = UnicodeCaseFold.Truncate(Normalize(GalleryJson.First(obj["namespace"], JsonValue.Create("tag"))), 50); }
        else
        {
            name = UnicodeCaseFold.Truncate(GalleryJson.String(value).Trim(), 200); ns = "tag"; var index = name.IndexOf(':');
            if (index >= 0 && Regex.IsMatch(name[..index], "^[a-zA-Z _-]{1,30}$") && name[(index + 1)..].Trim().Length > 0) { ns = Normalize(name[..index]); name = name[(index + 1)..].Trim(); }
        }
        ns = Namespaces.GetValueOrDefault(ns, ns);
        return name.Length == 0 || name.Any(character => character < 32) ? null : new() { ["namespace"] = ns, ["name"] = name, ["normalized"] = Normalize(name) };
    }
    public static IReadOnlySet<string> CanonicalKeys(IEnumerable<JsonNode?> tags, IReadOnlyDictionary<string, string>? mapping = null)
    {
        var result = new HashSet<string>(StringComparer.Ordinal);
        foreach (var value in tags)
        {
            var tag = Tag(value); if (tag is null) continue; var key = Key(tag); var automatic = Automatic(key);
            result.Add(mapping is not null && mapping.TryGetValue(key, out var found) ? found : mapping is not null && mapping.TryGetValue(automatic, out found) ? found : automatic);
        }
        return result;
    }
    public static IReadOnlyDictionary<string, string> Mapping(IReadOnlyList<JsonObject> rows, IReadOnlyList<JsonObject> reviews, bool strict = false)
    {
        var keys = rows.ToDictionary(row => GalleryJson.Integer(row["id"]), Key);
        var all = keys.Values.Concat(keys.Values.Select(Automatic)).ToHashSet(StringComparer.Ordinal);
        var parent = all.ToDictionary(key => key, key => key, StringComparer.Ordinal);
        var members = all.ToDictionary(key => key, key => new HashSet<string>([key], StringComparer.Ordinal), StringComparer.Ordinal);
        var blocked = reviews.Where(row => GalleryJson.String(row["decision"]) == "different").Select(row => (keys[GalleryJson.Integer(row["left_id"])], keys[GalleryJson.Integer(row["right_id"])])).ToArray();
        string Root(string key) { while (parent[key] != key) { parent[key] = parent[parent[key]]; key = parent[key]; } return key; }
        void Union(string left, string right, bool manual = false)
        {
            left = Root(left); right = Root(right); if (left == right) return;
            var conflict = blocked.Any(pair => members[left].Contains(pair.Item1) && members[right].Contains(pair.Item2) || members[left].Contains(pair.Item2) && members[right].Contains(pair.Item1));
            if (conflict) { if (strict && manual) throw new ArgumentException("This would contradict a Separate decision. Clear the conflicting review first."); return; }
            if (UnicodeCodePointComparer.Instance.Compare(left, right) > 0) (left, right) = (right, left);
            parent[right] = left; members[left].UnionWith(members[right]); members.Remove(right);
        }
        foreach (var row in reviews) if (GalleryJson.String(row["decision"]) == "same") Union(keys[GalleryJson.Integer(row["left_id"])], keys[GalleryJson.Integer(row["right_id"])], true);
        foreach (var key in all.Order(UnicodeCodePointComparer.Instance)) Union(key, Automatic(key));
        return all.ToDictionary(key => key, Root, StringComparer.Ordinal);
    }
    private static string Key(JsonObject tag) => GalleryJson.String(tag["namespace"]) + ":" + Normalize(GalleryJson.String(tag["name"]));
    private static string Automatic(string key)
    {
        var index = key.IndexOf(':'); var ns = key[..index]; var name = key[(index + 1)..];
        return ns + ":" + (ns is "tag" or "category" or "type" ? Aliases.GetValueOrDefault(name, name) : name);
    }
}

/// <summary>The pure parts of <c>TagSynonyms</c>: the built-in vocabulary, validation of user synonyms and the revision.</summary>
internal static class TagSynonymsReference
{
    public const int MaximumUserSynonyms = 2000;
    private static readonly string[] AliasNamespaces = ["tag", "category", "type"];
    private static readonly (string From, string To)[] BuiltInPairs =
    [
        // Released 0.4.x vocabulary (tag_store._ALIASES / GalleryTagEquivalence) — unchanged.
        ("sci fi", "science fiction"), ("sci-fi", "science fiction"), ("scifi", "science fiction"),
        ("full color", "full colour"), ("full-color", "full colour"), ("full-colour", "full colour"),
        ("colour", "color"), ("greyscale", "grayscale"), ("one-shot", "one shot"), ("oneshot", "one shot"),
        // Format words used as edition evidence (phase 8, MAT-3). Each names exactly one format.
        ("web comic", "webtoon"), ("webcomic", "webtoon"), ("web-comic", "webtoon"), ("long strip", "webtoon"), ("long-strip", "webtoon"),
        ("vertical scroll", "webtoon"), ("coloured", "colored"), ("full colored", "full colour"), ("full coloured", "full colour"),
        ("black & white", "monochrome"), ("black and white", "monochrome"), ("black-and-white", "monochrome"),
    ];

    public static IReadOnlyList<TagSynonym> BuiltIn { get; } = AliasNamespaces
        .SelectMany(ns => BuiltInPairs.Select(pair => new TagSynonym(ns, GalleryTagEquivalenceReference.Normalize(pair.From), GalleryTagEquivalenceReference.Normalize(pair.To), "built-in")))
        .ToArray();

    /// <summary>Normalizes, de-duplicates and checks user synonyms (no self-loops except a deliberate built-in override, no cycles).</summary>
    public static IReadOnlyList<TagSynonym> Validate(IReadOnlyList<TagSynonym> synonyms)
    {
        ArgumentNullException.ThrowIfNull(synonyms);
        if (synonyms.Count > MaximumUserSynonyms) throw new TagSynonymException("At most " + MaximumUserSynonyms + " synonyms can be saved.");
        var result = new Dictionary<(string, string), TagSynonym>();
        foreach (var value in synonyms)
        {
            var from = GalleryTagEquivalenceReference.Tag(new JsonObject { ["namespace"] = value.Namespace.Length == 0 ? "tag" : value.Namespace, ["name"] = value.From });
            var to = GalleryTagEquivalenceReference.Tag(new JsonObject { ["namespace"] = value.Namespace.Length == 0 ? "tag" : value.Namespace, ["name"] = value.To });
            if (from is null || to is null) throw new TagSynonymException("Every synonym needs a tag name and the tag it means.");
            var ns = from["namespace"]!.GetValue<string>();
            if (ns is "artist" or "author" or "circle" or "character" or "parody" or "language")
                throw new TagSynonymException("Creator, character, parody and language names are never treated as synonyms.");
            var key = (ns, from["normalized"]!.GetValue<string>());
            var target = to["normalized"]!.GetValue<string>();
            // A self-mapping is allowed only to switch a built-in synonym off.
            if (key.Item2 == target && !BuiltIn.Any(item => item.Namespace == ns && item.From == target))
                throw new TagSynonymException("'" + value.From + "' cannot be a synonym of itself.");
            if (!result.TryAdd(key, new TagSynonym(ns, key.Item2, target, "user")))
                throw new TagSynonymException("'" + value.From + "' is listed twice.");
        }
        var map = new TagSynonymMapReference(result.Values.ToArray(), new Dictionary<string, string>(StringComparer.Ordinal));
        foreach (var item in result.Values) _ = map.Canonical(item.Namespace, item.From); // throws on a cycle
        return result.Values.OrderBy(item => item.Namespace, StringComparer.Ordinal).ThenBy(item => item.From, StringComparer.Ordinal).ToArray();
    }

    public static string Revision(IReadOnlyList<TagSynonym> user) =>
        Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(CanonicalJson.Text(Json(user))))).ToLowerInvariant()[..16];

    internal static JsonArray Json(IEnumerable<TagSynonym> values) => new(values.Select(item => (JsonNode)new JsonObject
    { ["namespace"] = item.Namespace, ["from"] = item.From, ["to"] = item.To }).ToArray());
}

/// <summary>An immutable effective synonym map. Keys are "namespace:normalized name".</summary>
internal sealed class TagSynonymMapReference
{
    private readonly Dictionary<string, string> _direct = new(StringComparer.Ordinal);
    private readonly IReadOnlyDictionary<string, string> _reviewed;

    internal TagSynonymMapReference(IReadOnlyList<TagSynonym> user, IReadOnlyDictionary<string, string> reviewed)
    {
        User = user; _reviewed = reviewed;
        foreach (var item in TagSynonymsReference.BuiltIn) _direct[item.Namespace + ":" + item.From] = item.Namespace + ":" + item.To;
        // User entries override built-in ones with the same name (a self-mapping switches a built-in off).
        foreach (var item in user) _direct[item.Namespace + ":" + item.From] = item.Namespace + ":" + item.To;
        Revision = TagSynonymsReference.Revision(user);
        var mapping = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var key in _direct.Keys.Concat(_reviewed.Keys).Concat(_reviewed.Values)) mapping[key] = CanonicalKey(key);
        Mapping = mapping;
    }

    public static TagSynonymMapReference Empty { get; } = new([], new Dictionary<string, string>(StringComparer.Ordinal));
    public IReadOnlyList<TagSynonym> User { get; }
    public string Revision { get; }
    /// <summary>Key → canonical key for every key the map knows; the form <see cref="GalleryTagEquivalenceReference.CanonicalKeys"/> takes.</summary>
    public IReadOnlyDictionary<string, string> Mapping { get; }

    /// <summary>Built-in entries that no user entry overrides, followed by the user entries.</summary>
    public IReadOnlyList<TagSynonym> Effective => TagSynonymsReference.BuiltIn
        .Where(item => !User.Any(user => user.Namespace == item.Namespace && user.From == item.From)).Concat(User).ToArray();

    /// <summary>The canonical "namespace:name" of one tag name.</summary>
    public string Canonical(string ns, string name) =>
        CanonicalKey(new JsonObject { ["namespace"] = ns, ["name"] = name }) ?? CanonicalKey(ns + ":" + GalleryTagEquivalenceReference.Normalize(name));

    /// <summary>The canonical key of a source tag value (string "ns:name" or {namespace,name}); null when it is not a tag.</summary>
    public string? CanonicalKey(JsonNode? tag)
    {
        var parsed = GalleryTagEquivalenceReference.Tag(tag);
        return parsed is null ? null : CanonicalKey(parsed["namespace"]!.GetValue<string>() + ":" + parsed["normalized"]!.GetValue<string>());
    }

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
        var current = key; var seen = new HashSet<string>(StringComparer.Ordinal) { current };
        for (var step = 0; _direct.TryGetValue(current, out var next) && next != current; step++)
        {
            if (!seen.Add(next) || step > 16) throw new TagSynonymException("Synonyms form a loop at '" + key + "'.");
            current = next;
        }
        if (_reviewed.TryGetValue(current, out var reviewed)) return reviewed;
        return _reviewed.TryGetValue(key, out var original) ? original : current;
    }
}

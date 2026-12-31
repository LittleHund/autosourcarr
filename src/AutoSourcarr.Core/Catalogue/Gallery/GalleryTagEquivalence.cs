using System.Text.Json.Nodes;
using AutoSourcarr.Core.BloodCore;

namespace AutoSourcarr.Core.Catalogue.Gallery;

/// <summary>
/// Tag normalisation, parsing and grouping. The rules (normal form, namespaces, released aliases, groups of reviewed
/// tags) are in the matching core library (blood/autosourcarr_core/tags.blood, operations 220 – 222); this class reads
/// the JSON values and builds the results. A call the library does not answer throws <see cref="MatchingCoreException"/>;
/// text .NET cannot normalize throws <see cref="ArgumentException"/> as before.
/// </summary>
public static class GalleryTagEquivalence
{
    public static string Normalize(string value) => BloodCatalogue.TagNormalize(value);

    public static JsonObject? Tag(JsonNode? value) =>
        Facts(value) is { } tag ? new() { ["namespace"] = tag.Namespace, ["name"] = tag.Name, ["normalized"] = tag.Normalized } : null;

    /// <summary>What the library makes of one source tag value (text "ns:name" or {namespace,name}); null when it is not a tag.</summary>
    internal static TagFacts? Facts(JsonNode? value) => value is JsonObject obj
        ? BloodCatalogue.Tag(true, GalleryJson.First(obj["name"], obj["tag"]), GalleryJson.First(obj["namespace"], JsonValue.Create("tag")))
        : BloodCatalogue.Tag(false, GalleryJson.String(value), "");

    public static IReadOnlySet<string> CanonicalKeys(IEnumerable<JsonNode?> tags, IReadOnlyDictionary<string, string>? mapping = null)
    {
        var result = new HashSet<string>(StringComparer.Ordinal);
        foreach (var value in tags)
        {
            var tag = Facts(value); if (tag is null) continue; var key = tag.Key; var automatic = tag.AutomaticKey;
            result.Add(mapping is not null && mapping.TryGetValue(key, out var found) ? found : mapping is not null && mapping.TryGetValue(automatic, out found) ? found : automatic);
        }
        return result;
    }

    public static IReadOnlyDictionary<string, string> Mapping(IReadOnlyList<JsonObject> rows, IReadOnlyList<JsonObject> reviews, bool strict = false)
    {
        var tags = new List<(long, string, string)>(rows.Count);
        foreach (var row in rows) tags.Add((GalleryJson.Integer(row["id"]), GalleryJson.String(row["namespace"]), GalleryJson.String(row["name"])));
        var pairs = new List<(long, long, byte)>(reviews.Count);
        foreach (var row in reviews)
        {
            var decision = GalleryJson.String(row["decision"]);
            pairs.Add((GalleryJson.Integer(row["left_id"]), GalleryJson.Integer(row["right_id"]), decision == "same" ? (byte)1 : decision == "different" ? (byte)2 : (byte)0));
        }
        var answer = BloodCatalogue.TagMapping(strict, tags, pairs);
        var id = answer.Id.ToString(System.Globalization.CultureInfo.InvariantCulture);
        return answer.Code switch
        {
            0 => new Dictionary<string, string>(answer.Groups, StringComparer.Ordinal),
            1 => throw new ArgumentException("An item with the same key has already been added. Key: " + id),
            2 => throw new KeyNotFoundException("The given key '" + id + "' was not present in the dictionary."),
            _ => throw new ArgumentException("This would contradict a Separate decision. Clear the conflicting review first."),
        };
    }
}

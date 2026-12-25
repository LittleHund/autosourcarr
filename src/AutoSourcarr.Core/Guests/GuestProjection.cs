using System.Text.Json.Nodes;

namespace AutoSourcarr.Core.Guests;

/// <summary>
/// 0.6.2 (PERF-11, GST-1): what a guest snapshot may contain, as allow-lists. The catalogue reads return whole
/// database rows (SELECT *), so a field added later would reach guests by accident; here only the named fields are
/// copied and everything else is left out. What a guest sees is what the entry page shows a reader:
/// titles, description, people, genre, status, kind, cover address (the app's own cover route), the names of the
/// sources, each source record's title and its public page at the source (<c>real_url</c>), chapter counts, the
/// provider links, and the chapter list.
/// Never in a snapshot: how a record was matched (<c>confidence</c>, <c>match_type</c>, <c>locked</c>, manual flags,
/// identity scope), raw source metadata (<c>metadata_json</c>), the sources' own addresses (<c>base_url</c>,
/// <c>source_manga_url</c>, <c>thumbnail_url</c>, <c>icon_url</c>), source settings (priority, group, enabled flags),
/// normalized titles, error texts (<c>chapter_check_error</c>, <c>source_errors</c>), quality scores, and any file path.
/// </summary>
public static class GuestProjection
{
    private static readonly string[] CardFields =
    [
        "id", "canonical_id", "url", "preferred_title", "description", "description_for_extension", "status", "status_label", "author", "artist", "genre",
        "color_mode", "media_mode", "created_at", "updated_at", "match_count", "entry_match_count", "sources", "cover_url",
    ];
    private static readonly string[] TitleFields = ["title", "language", "title_type"];
    private static readonly string[] RecordFields =
    [
        "source_id", "source_manga_id", "source_name", "source_lang", "source_title", "real_url", "status", "last_checked",
        "chapter_count", "latest_chapter", "missing_chapter_count", "chapters_checked", "chapter_checked_at",
    ];
    private static readonly string[] IdentityFields = ["provider", "provider_name", "external_id", "external_url"];
    private static readonly string[] SourceFields = ["source_id", "name", "display_name", "lang", "supports_latest", "official"];
    private static readonly string[] ChapterFields =
    [
        "id", "url", "entry_id", "chapter_number", "volume_number", "display_name", "upload_date", "candidate_count",
        "serving_source_id", "serving_source_name", "serving_official", "content_access", "unlock_at",
    ];
    private static readonly string[] PageFields = ["page_size", "has_next_page", "has_more", "next_cursor", "cache_updated_at", "refreshing"];

    /// <summary>Every field name a snapshot can contain (for the test that a snapshot holds nothing else).</summary>
    public static IReadOnlySet<string> Allowed { get; } = new HashSet<string>(
        [.. CardFields, .. TitleFields, .. RecordFields, .. IdentityFields, .. SourceFields, .. ChapterFields, .. PageFields,
            "items", "titles", "matches", "source_variants", "identities"], StringComparer.Ordinal);

    private static JsonObject Pick(JsonObject row, string[] fields)
    {
        var result = new JsonObject();
        foreach (var field in fields)
            if (row.TryGetPropertyValue(field, out var value)) result[field] = value?.DeepClone();
        return result;
    }

    private static JsonArray Rows(JsonNode? rows, string[] fields) =>
        new((rows as JsonArray ?? []).OfType<JsonObject>().Select(row => (JsonNode)Pick(row, fields)).ToArray());

    /// <summary>One card of a list (the catalogue list, browse, search).</summary>
    public static JsonObject Card(JsonObject entry) => Pick(entry, CardFields);

    /// <summary>The entry page: the card plus titles, source records and provider links.</summary>
    public static JsonObject Entry(JsonObject entry)
    {
        var result = Card(entry);
        result["titles"] = Rows(entry["titles"], TitleFields);
        result["matches"] = Rows(entry["matches"], RecordFields);
        result["source_variants"] = Rows(entry["source_variants"], RecordFields);
        result["identities"] = Rows(entry["identities"], IdentityFields);
        return result;
    }

    /// <summary>A list answer: its cards and the paging fields; nothing about how the list was made (source errors, cache internals).</summary>
    public static JsonObject List(JsonObject answer)
    {
        var result = Pick(answer, PageFields);
        result["items"] = new JsonArray((answer["items"] as JsonArray ?? []).OfType<JsonObject>().Select(row => (JsonNode)Card(row)).ToArray());
        return result;
    }

    public static JsonObject Sources(JsonObject answer) => new() { ["items"] = Rows(answer["items"], SourceFields) };

    public static JsonObject Chapters(IEnumerable<JsonObject> chapters) =>
        new() { ["items"] = new JsonArray(chapters.Select(row => (JsonNode)Pick(row, ChapterFields)).ToArray()) };
}

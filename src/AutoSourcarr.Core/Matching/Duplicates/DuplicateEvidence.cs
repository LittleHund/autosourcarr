using System.Text.Json;
using System.Text.Json.Nodes;
using AutoSourcarr.Core.BloodCore;
using AutoSourcarr.Core.Catalogue;
using AutoSourcarr.Core.Catalogue.Sharing;
using AutoSourcarr.Core.Catalogue.Structure;
using AutoSourcarr.Core.Persistence;
using static AutoSourcarr.Core.Matching.Duplicates.DuplicateJson;

namespace AutoSourcarr.Core.Matching.Duplicates;

/// <summary>
/// Frozen evidence of entries for duplicate decisions (port of _entry_duplicate_evidence_snapshot,
/// _automatic_merge_member_snapshots, _entry_auto_merge_restore_snapshot and _entry_merge_score).
/// The native snapshot (NativeCatalogueEvidence.Snapshot) is extended with source-native <c>authors</c> and <c>year</c>.
/// </summary>
public sealed class DuplicateEvidence(Func<DatabaseSession, long, JsonObject> nativeSnapshot)
{
    public static long Canonical(DatabaseSession c, long id) => PortableIdentityResolver.Canonical(c, id);

    public JsonObject Snapshot(DatabaseSession c, long entryId)
    {
        ArgumentNullException.ThrowIfNull(c);
        entryId = Canonical(c, entryId);
        var snapshot = nativeSnapshot(c, entryId) ?? throw new InvalidDataException("Native snapshot owner returned no evidence");
        var authors = new List<string>(); long? year = null;
        foreach (var table in new[] { "source_matches", "source_variants" })
            foreach (var row in c.Query($"SELECT author,metadata_json FROM {table} WHERE entry_id=$p0 AND active=1 ORDER BY id", P(entryId)))
            {
                if (row.Text("author").Trim().Length != 0) authors.Add(row.Text("author").Trim());
                if (year is not null) continue;
                var found = Long(Metadata(row.Text("metadata_json"))["year"]);
                if (found is >= 1800 and <= 2200) year = found;
            }
        year ??= c.Query("SELECT year FROM identity_links WHERE entry_id=$p0 AND (locked=1 OR match_type='source-exact' OR match_type LIKE 'manual%') ORDER BY locked DESC,confidence DESC", P(entryId))
            .Select(row => row.Integer("year")).Where(value => value is >= 1800 and <= 2200).Select(value => (long?)value).FirstOrDefault();
        snapshot["authors"] = JArray(authors.Distinct(StringComparer.OrdinalIgnoreCase));
        if (year is { } y) snapshot["year"] = y;
        return snapshot;
    }

    /// <summary>Original members of an automatic group (automatic_merge_lineage), or the entry itself.</summary>
    public List<JsonObject> MemberSnapshots(DatabaseSession c, long entryId)
    {
        ArgumentNullException.ThrowIfNull(c);
        entryId = Canonical(c, entryId);
        var result = new List<JsonObject>();
        foreach (var row in c.Query("SELECT member_entry_id,snapshot_json FROM automatic_merge_lineage WHERE canonical_entry_id=$p0 ORDER BY member_entry_id", P(entryId)))
        {
            JsonObject? value;
            try { value = JsonNode.Parse(row.Text("snapshot_json", "{}")) as JsonObject; }
            catch (JsonException) { value = null; }
            if (value is null || value.Count == 0) continue;
            if (!value.ContainsKey("entry_id")) value["entry_id"] = row.Integer("member_entry_id");
            result.Add(value);
        }
        return result.Count != 0 ? result : [Snapshot(c, entryId)];
    }

    /// <summary>Enough ownership data to reverse an automatic merge (stored in automatic_merge_events).</summary>
    public JsonObject RestoreSnapshot(DatabaseSession c, long entryId)
    {
        ArgumentNullException.ThrowIfNull(c);
        entryId = Canonical(c, entryId);
        var entry = c.Query("SELECT * FROM entries WHERE id=$p0", P(entryId)).SingleOrDefault();
        if (entry is null) return new JsonObject();
        JsonArray Rows(string sql) => new(c.Query(sql, P(entryId)).Select(row => (JsonNode?)StructureSql.Json(row)).ToArray());
        return new JsonObject
        {
            ["entry"] = StructureSql.Json(entry),
            ["titles"] = Rows("SELECT * FROM titles WHERE entry_id=$p0 ORDER BY id"),
            ["matches"] = Rows("SELECT * FROM source_matches WHERE entry_id=$p0 AND active=1 ORDER BY id"),
            ["variants"] = Rows("SELECT * FROM source_variants WHERE entry_id=$p0 AND active=1 ORDER BY id"),
            ["identities"] = Rows("SELECT * FROM identity_links WHERE entry_id=$p0 ORDER BY id"),
            ["evidence"] = Snapshot(c, entryId),
        };
    }

    /// <summary>Review score of a candidate pair (_entry_merge_score); not an automatic merge permission.</summary>
    public static (double Score, string Reason) MergeScore(DatabaseSession c, long leftId, long rightId, JsonObject leftSnapshot, JsonObject rightSnapshot)
    {
        ArgumentNullException.ThrowIfNull(c); ArgumentNullException.ThrowIfNull(leftSnapshot); ArgumentNullException.ThrowIfNull(rightSnapshot);
        if (leftId == rightId) return (1, "same-entry");
        leftId = Canonical(c, leftId); rightId = Canonical(c, rightId);
        if (leftId == rightId) return (1, "same-entry-alias");
        if (Review(c, leftId, rightId) == "not_duplicate") return (0, "reviewed-not-duplicate");
        var edition = TextAutomaticMatchGate.EditionConflict(leftSnapshot, rightSnapshot);
        if (edition.Length != 0) return (0, edition.StartsWith("colored", StringComparison.Ordinal) ? "colored-monochrome-conflict" : "manga-webtoon-conflict");
        // The rows are read here; the score itself (titles, summaries, creators, one source twice, a shared identity)
        // is worked out by the Blood library (blood/autosourcarr_core/merge_score.blood). A call it does not answer
        // throws MatchingCoreException: there is then no score, and the pair is not merged on it.
        return BloodMatching.MergeScore(MergeRows(c, leftId, rightId));
    }

    /// <summary>What <see cref="MergeScore"/> reads for two different canonical entries (the reads of _entry_merge_score).</summary>
    internal static MergeScoreRows MergeRows(DatabaseSession c, long leftId, long rightId)
    {
        var leftAuthor = c.Scalar("SELECT author FROM entries WHERE id=$p0", P(leftId)) as string ?? "";
        var rightAuthor = c.Scalar("SELECT author FROM entries WHERE id=$p0", P(rightId)) as string ?? "";
        var leftMatches = c.Query("SELECT source_id,source_manga_id,source_manga_url,real_url,source_title,thumbnail_url,description,author FROM source_matches WHERE entry_id=$p0 AND active=1", P(leftId));
        var rightMatches = c.Query("SELECT source_id,source_manga_id,source_manga_url,real_url,source_title,thumbnail_url,description,author FROM source_matches WHERE entry_id=$p0 AND active=1", P(rightId));
        HashSet<(string, string)> Ids(long id) => c.Query("SELECT provider,external_id FROM identity_links WHERE entry_id=$p0 AND confidence>=0.94", P(id))
            .Where(row => row.Text("provider").Length != 0 && row.Text("external_id").Length != 0).Select(row => (row.Text("provider"), row.Text("external_id"))).ToHashSet();
        var sharedIdentity = Ids(leftId).Intersect(Ids(rightId)).Order().ToArray();
        static MergeTitleRow[] Rows(IReadOnlyList<JsonObject> rows) => rows.Select(row => new MergeTitleRow(Str(row["title"]), Str(row["title_type"]), Str(row["normalized"]))).ToArray();
        var leftRows = Rows(CatalogueMetadata.NativeTitleRows(c, leftId)); var rightRows = Rows(CatalogueMetadata.NativeTitleRows(c, rightId));
        var leftDescriptions = Descriptions(c, leftId); var rightDescriptions = Descriptions(c, rightId);
        // One record per source and entry (the last one read), for the sources both entries have a record of.
        var leftSources = leftMatches.GroupBy(row => row.Text("source_id"), StringComparer.Ordinal).ToDictionary(group => group.Key, group => group.Last(), StringComparer.Ordinal);
        var rightSources = rightMatches.GroupBy(row => row.Text("source_id"), StringComparer.Ordinal).ToDictionary(group => group.Key, group => group.Last(), StringComparer.Ordinal);
        static MergeSourceRow Source(DatabaseRow row) => new(row.Integer("source_manga_id"), row.Text("thumbnail_url"), row.Text("real_url"), row.Text("source_manga_url"),
            row.Text("source_title"), row.Text("author"), row.Text("description"));
        var sameSource = leftSources.Keys.Intersect(rightSources.Keys, StringComparer.Ordinal).Select(sid => (Source(leftSources[sid]), Source(rightSources[sid]))).ToArray();
        return new(leftAuthor, rightAuthor, leftRows, rightRows, leftDescriptions, rightDescriptions, sameSource, sharedIdentity.Length != 0 ? sharedIdentity[0] : null);
    }

    /// <summary>Entry, source and confident identity descriptions (_entry_descriptions).</summary>
    public static IReadOnlyList<string> Descriptions(DatabaseSession c, long entryId)
    {
        ArgumentNullException.ThrowIfNull(c);
        var values = new List<string>();
        if (c.Scalar("SELECT description FROM entries WHERE id=$p0", P(entryId)) is string own && own.Length != 0) values.Add(own);
        foreach (var sql in new[] { "SELECT description FROM source_matches WHERE entry_id=$p0 AND active=1 AND description<>''", "SELECT description FROM source_variants WHERE entry_id=$p0 AND active=1 AND description<>''", "SELECT description FROM identity_links WHERE entry_id=$p0 AND confidence>=0.90 AND description<>''" })
            values.AddRange(c.Query(sql, P(entryId)).Select(row => row.Text("description")).Where(value => value.Length != 0));
        return values.Distinct(StringComparer.Ordinal).ToArray();
    }

    /// <summary>The stored review of a pair: duplicate (same entry), not_duplicate, or "".</summary>
    public static string Review(DatabaseSession c, long left, long right)
    {
        ArgumentNullException.ThrowIfNull(c);
        left = Canonical(c, left); right = Canonical(c, right);
        if (left == right) return "duplicate";
        var (a, b) = Pair(left, right);
        return c.Scalar("SELECT decision FROM duplicate_reviews WHERE left_entry_id=$p0 AND right_entry_id=$p1", P(a, b)) as string ?? "";
    }

    internal static JsonObject Metadata(string raw)
    {
        try { return JsonNode.Parse(raw.Length == 0 ? "{}" : raw) as JsonObject ?? new JsonObject(); }
        catch (JsonException) { return new JsonObject(); }
    }
}

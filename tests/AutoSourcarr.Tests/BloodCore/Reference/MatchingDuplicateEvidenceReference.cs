// REFERENCE: the C# implementation as it shipped in 0.6.2 (commit 9c0039d; unchanged up to 3a55ea9), kept in the test
// project only. The app does not contain this code: the Blood library (blood/autosourcarr_core/merge_score.blood)
// answers there, and the parity tests (BloodMatchingParityTests) check the library against this file. Do not "fix"
// behaviour here: it defines what is correct.
// Only MergeScore moved (its score part; the database reads are still C# in the app). It is here twice:
//   MergeScore       the method as it was, database reads included; text functions are the references' (TextMatcherReference).
//   MergeScoreOnRows the same statements after the reads, on the rows the app's loader (DuplicateEvidence.MergeRows)
//                    hands to the library. Not part of 0.6.2: it exists so that the score part can be compared on
//                    hundreds of thousands of generated inputs without a database.
using System.Text.Json.Nodes;
using AutoSourcarr.Core.BloodCore;
using AutoSourcarr.Core.Catalogue;
using AutoSourcarr.Core.Matching.Duplicates;
using AutoSourcarr.Core.Persistence;
using static AutoSourcarr.Core.Matching.Duplicates.DuplicateJson;

namespace AutoSourcarr.Tests.BloodCore.Reference;

internal static class DuplicateEvidenceReference
{
    private static long Canonical(DatabaseSession c, long id) => DuplicateEvidence.Canonical(c, id);
    private static string Review(DatabaseSession c, long left, long right) => DuplicateEvidence.Review(c, left, right);
    private static IReadOnlyList<string> Descriptions(DatabaseSession c, long entryId) => DuplicateEvidence.Descriptions(c, entryId);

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
        var leftAuthor = c.Scalar("SELECT author FROM entries WHERE id=$p0", P(leftId)) as string ?? "";
        var rightAuthor = c.Scalar("SELECT author FROM entries WHERE id=$p0", P(rightId)) as string ?? "";
        var leftMatches = c.Query("SELECT source_id,source_manga_id,source_manga_url,real_url,source_title,thumbnail_url,description,author FROM source_matches WHERE entry_id=$p0 AND active=1", P(leftId));
        var rightMatches = c.Query("SELECT source_id,source_manga_id,source_manga_url,real_url,source_title,thumbnail_url,description,author FROM source_matches WHERE entry_id=$p0 AND active=1", P(rightId));
        HashSet<(string, string)> Ids(long id) => c.Query("SELECT provider,external_id FROM identity_links WHERE entry_id=$p0 AND confidence>=0.94", P(id))
            .Where(row => row.Text("provider").Length != 0 && row.Text("external_id").Length != 0).Select(row => (row.Text("provider"), row.Text("external_id"))).ToHashSet();
        var sharedIdentity = Ids(leftId).Intersect(Ids(rightId)).Order().ToArray();
        var leftRows = CatalogueMetadata.NativeTitleRows(c, leftId); var rightRows = CatalogueMetadata.NativeTitleRows(c, rightId);
        static string Field(JsonObject row, string name) => Str(row[name]);
        static bool Evidence(JsonObject row) => TextMatcherReference.IsMatchEvidenceTitle(Field(row, "title"), Field(row, "title_type")) && !Field(row, "title_type").StartsWith("translated-", StringComparison.Ordinal);
        var allLeft = leftRows.Select(row => Field(row, "normalized")).Where(value => value.Length != 0).ToHashSet(StringComparer.Ordinal);
        var allRight = rightRows.Select(row => Field(row, "normalized")).Where(value => value.Length != 0).ToHashSet(StringComparer.Ordinal);
        var normalizedOverlap = allLeft.Overlaps(allRight);
        var leftTitles = leftRows.Where(Evidence).Select(row => Field(row, "title")).ToArray();
        var rightTitles = rightRows.Where(Evidence).Select(row => Field(row, "title")).ToArray();
        var realOverlap = leftRows.Where(Evidence).Select(row => Field(row, "normalized")).ToHashSet(StringComparer.Ordinal)
            .Overlaps(rightRows.Where(Evidence).Select(row => Field(row, "normalized")));
        var machineOnly = normalizedOverlap && !realOverlap;
        var leftDescriptions = Descriptions(c, leftId); var rightDescriptions = Descriptions(c, rightId);
        var bestDescription = 0.0;
        foreach (var a in leftDescriptions) foreach (var b in rightDescriptions) bestDescription = Math.Max(bestDescription, TextMatcherReference.DescriptionSimilarity(a, b));
        var decision = TextMatcherReference.ScoreMatch(rightTitles, leftTitles, rightAuthor, leftAuthor, rightDescriptions.FirstOrDefault() ?? "", leftDescriptions);
        var score = decision.Score; var reason = decision.Reason;
        if (machineOnly)
        {
            if (bestDescription < 0.90) { score = Math.Min(score, 0.94); reason = "translated-title-needs-summary-corroboration"; }
            else reason = "translated-title+summary+" + reason;
        }
        if (bestDescription >= 0.90)
        {
            score = Math.Max(score, 0.995); reason = "description>=90%";
            if (leftAuthor.Length != 0 && rightAuthor.Length != 0 && TextMatcherReference.NameSimilarity(leftAuthor, rightAuthor) < 0.35) { score -= 0.08; reason += "-author"; }
        }
        var leftSources = leftMatches.GroupBy(row => row.Text("source_id"), StringComparer.Ordinal).ToDictionary(group => group.Key, group => group.Last(), StringComparer.Ordinal);
        var rightSources = rightMatches.GroupBy(row => row.Text("source_id"), StringComparer.Ordinal).ToDictionary(group => group.Key, group => group.Last(), StringComparer.Ordinal);
        var sameSource = false;
        foreach (var sid in leftSources.Keys.Intersect(rightSources.Keys, StringComparer.Ordinal))
        {
            var a = leftSources[sid]; var b = rightSources[sid];
            if (a.Integer("source_manga_id") == b.Integer("source_manga_id")) continue;
            var sameCover = a.Text("thumbnail_url").Length != 0 && a.Text("thumbnail_url") == b.Text("thumbnail_url");
            var samePage = a.Text("real_url").Length != 0 && a.Text("real_url") == b.Text("real_url") || a.Text("source_manga_url").Length != 0 && a.Text("source_manga_url") == b.Text("source_manga_url");
            var sameTitle = TextMatcherReference.NormalizeTitle(a.Text("source_title")) is { Length: > 0 } na && na == TextMatcherReference.NormalizeTitle(b.Text("source_title"));
            var authorOk = a.Text("author").Length == 0 || b.Text("author").Length == 0 || TextMatcherReference.NameSimilarity(a.Text("author"), b.Text("author")) >= 0.90;
            var descriptionOk = TextMatcherReference.DescriptionSimilarity(a.Text("description"), b.Text("description")) >= 0.90;
            var strong = samePage || authorOk && (sameTitle && (sameCover || descriptionOk) || normalizedOverlap && bestDescription >= 0.95);
            if (!strong) return (0, "same-source-conflict");
            sameSource = true;
        }
        if (sameSource) return (Math.Max(score, 0.999), "same-source-duplicate");
        if (sharedIdentity.Length != 0) return (Math.Max(score, 0.999), "shared-" + sharedIdentity[0].Item1 + "-identity:" + sharedIdentity[0].Item2);
        return (Math.Clamp(score, 0, 1), reason);
    }

    /// <summary>The statements of <see cref="MergeScore"/> after its database reads, on the rows already read.</summary>
    public static (double Score, string Reason) MergeScoreOnRows(MergeScoreRows rows)
    {
        var leftAuthor = rows.LeftAuthor; var rightAuthor = rows.RightAuthor;
        var leftRows = rows.LeftRows; var rightRows = rows.RightRows;
        static bool Evidence(MergeTitleRow row) => TextMatcherReference.IsMatchEvidenceTitle(row.Title, row.Type) && !row.Type.StartsWith("translated-", StringComparison.Ordinal);
        var allLeft = leftRows.Select(row => row.Normalized).Where(value => value.Length != 0).ToHashSet(StringComparer.Ordinal);
        var allRight = rightRows.Select(row => row.Normalized).Where(value => value.Length != 0).ToHashSet(StringComparer.Ordinal);
        var normalizedOverlap = allLeft.Overlaps(allRight);
        var leftTitles = leftRows.Where(Evidence).Select(row => row.Title).ToArray();
        var rightTitles = rightRows.Where(Evidence).Select(row => row.Title).ToArray();
        var realOverlap = leftRows.Where(Evidence).Select(row => row.Normalized).ToHashSet(StringComparer.Ordinal)
            .Overlaps(rightRows.Where(Evidence).Select(row => row.Normalized));
        var machineOnly = normalizedOverlap && !realOverlap;
        var leftDescriptions = rows.LeftDescriptions; var rightDescriptions = rows.RightDescriptions;
        var bestDescription = 0.0;
        foreach (var a in leftDescriptions) foreach (var b in rightDescriptions) bestDescription = Math.Max(bestDescription, TextMatcherReference.DescriptionSimilarity(a, b));
        var decision = TextMatcherReference.ScoreMatch(rightTitles, leftTitles, rightAuthor, leftAuthor, rightDescriptions.FirstOrDefault() ?? "", leftDescriptions);
        var score = decision.Score; var reason = decision.Reason;
        if (machineOnly)
        {
            if (bestDescription < 0.90) { score = Math.Min(score, 0.94); reason = "translated-title-needs-summary-corroboration"; }
            else reason = "translated-title+summary+" + reason;
        }
        if (bestDescription >= 0.90)
        {
            score = Math.Max(score, 0.995); reason = "description>=90%";
            if (leftAuthor.Length != 0 && rightAuthor.Length != 0 && TextMatcherReference.NameSimilarity(leftAuthor, rightAuthor) < 0.35) { score -= 0.08; reason += "-author"; }
        }
        var sameSource = false;
        foreach (var (a, b) in rows.SameSource)
        {
            if (a.MangaId == b.MangaId) continue;
            var sameCover = a.Thumbnail.Length != 0 && a.Thumbnail == b.Thumbnail;
            var samePage = a.RealUrl.Length != 0 && a.RealUrl == b.RealUrl || a.MangaUrl.Length != 0 && a.MangaUrl == b.MangaUrl;
            var sameTitle = TextMatcherReference.NormalizeTitle(a.Title) is { Length: > 0 } na && na == TextMatcherReference.NormalizeTitle(b.Title);
            var authorOk = a.Author.Length == 0 || b.Author.Length == 0 || TextMatcherReference.NameSimilarity(a.Author, b.Author) >= 0.90;
            var descriptionOk = TextMatcherReference.DescriptionSimilarity(a.Description, b.Description) >= 0.90;
            var strong = samePage || authorOk && (sameTitle && (sameCover || descriptionOk) || normalizedOverlap && bestDescription >= 0.95);
            if (!strong) return (0, "same-source-conflict");
            sameSource = true;
        }
        if (sameSource) return (Math.Max(score, 0.999), "same-source-duplicate");
        if (rows.SharedIdentity is { } shared) return (Math.Max(score, 0.999), "shared-" + shared.Provider + "-identity:" + shared.Id);
        return (Math.Clamp(score, 0, 1), reason);
    }
}

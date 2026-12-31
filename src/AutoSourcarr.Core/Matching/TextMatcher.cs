using System.Text.Json.Serialization;
using AutoSourcarr.Core.BloodCore;
using AutoSourcarr.Core.Collections;

namespace AutoSourcarr.Core.Matching;

public sealed record MatchDecision(
    [property: JsonPropertyName("score")] double Score,
    [property: JsonPropertyName("reason")] string Reason,
    [property: JsonPropertyName("title_score")] double TitleScore = 0,
    [property: JsonPropertyName("description_score")] double DescriptionScore = 0);

/// <summary>
/// Title and summary text for matching. The work is done by the Blood library (blood/README.md); this class is its
/// public face: it keeps what the library worked out about a text in bounded caches (keyed by the text) and calls the
/// library. Text .NET cannot normalize (a surrogate without its partner, U+FFFE) throws <see cref="ArgumentException"/>
/// where it always did; a call the library does not answer throws <see cref="MatchingCoreException"/>.
/// </summary>
public static partial class TextMatcher
{
    private static readonly BoundedLruCache<string, TitleFacts> Titles = new(32768);
    private static readonly BoundedLruCache<string, byte[]> CreatorFields = new(8192);
    private static readonly string[] MediaVariants = ["unknown", "webtoon", "manga"];
    private static readonly string[] ColorVariants = ["unknown", "monochrome", "colored"];

    /// <summary>Empties the result caches (tests and measurements).</summary>
    internal static void ClearCaches() { Titles.Clear(); Descriptions.Clear(); CreatorFields.Clear(); }

    /// <summary>What the library knows about a title; cached, so a title is prepared once.</summary>
    internal static TitleFacts Facts(string? title) => Titles.GetOrAdd(title ?? "", BloodText.Title);

    /// <summary>The prepared names of one creator field ("A, B and C"); cached.</summary>
    internal static byte[] Creators(string? field) => CreatorFields.GetOrAdd(field ?? "", BloodText.Creators);

    private static TitleFacts[] Facts(IEnumerable<string> titles) => titles.Select(Facts).ToArray();

    public static string NormalizeTitle(string? value) => Facts(value).Normalized;
    public static string TitleMediaVariant(string? value) => MediaVariants[Facts(value).Media];
    public static string MediaBaseTitle(string? value) => BloodText.MediaBaseTitle(value ?? "");
    public static string NormalizedMediaBase(string? value) => NormalizeTitle(MediaBaseTitle(value));
    public static string TitleColorVariant(string? value) => ColorVariants[Facts(value).Color];
    public static string ColorBaseTitle(string? value) => BloodText.ColorBaseTitle(value ?? "");
    public static string NormalizedColorBase(string? value) => NormalizeTitle(ColorBaseTitle(value));
    public static bool IsMeaningfulTitle(string? value) => Facts(value).Meaningful;
    public static bool IsSingleWordTitle(string? value) => Facts(value).SingleWord;

    public static bool IsMatchEvidenceTitle(string? value, string? titleType = "", bool primary = false) =>
        BloodText.IsMatchEvidenceTitle(Facts(value), titleType ?? "", primary);

    public static bool IsAliasFragment(string? value) => BloodText.IsAliasFragment(value ?? "");

    public static double TitleSimilarity(string? left, string? right) => BloodText.TitleSimilarity(Facts(left), Facts(right));
    public static double AutomaticTitleSimilarity(string? left, string? right) => BloodText.AutomaticTitleSimilarity(Facts(left), Facts(right));
    public static double NameSimilarity(string? left, string? right) => BloodText.NameSimilarity(Facts(left), Facts(right));

    public static (double Score, string Left, string Right) BestAutomaticTitleScore(IEnumerable<string> left, IEnumerable<string> right)
    {
        var candidates = right.ToArray();
        var titles = left.ToArray();
        var (score, a, b) = BloodText.BestAutomaticTitleScore(Facts(titles), Facts(candidates));
        return a < 0 ? (score, "", "") : (score, titles[a], candidates[b]);
    }

    public static (double Score, int Strong) BestTitleScore(IEnumerable<string> left, IEnumerable<string> right)
    {
        var a = Facts(left);
        return BloodText.BestTitleScore(a, Facts(right));
    }

    public static bool LooksEnglish(string? value) => BloodText.Looks(0, value ?? "");
    public static bool LooksRomanizedJapanese(string? value) => BloodText.Looks(1, value ?? "");
    public static bool LooksPreferredEnglish(string? value) => BloodText.Looks(2, value ?? "");

    public static string StripKnownSourceSuffix(string? value, IEnumerable<string>? sourceNames = null)
    {
        var names = sourceNames?.ToArray() ?? [];
        foreach (var name in names) ArgumentNullException.ThrowIfNull(name, nameof(sourceNames));
        return BloodText.StripKnownSourceSuffix(value ?? "", names);
    }

    public static MatchDecision ScoreMatch(IEnumerable<string> candidateTitles, IEnumerable<string> entryTitles,
        string candidateAuthor = "", string entryAuthor = "", string candidateDescription = "", IEnumerable<string>? entryDescriptions = null)
    {
        var candidates = Facts(candidateTitles);
        var entries = Facts(entryTitles);
        (TitleFacts, TitleFacts)? authors = candidateAuthor.Length > 0 && entryAuthor.Length > 0 ? (Facts(candidateAuthor), Facts(entryAuthor)) : null;
        return BloodText.ScoreMatch(candidates, entries, authors, Described(candidateDescription), Described(entryDescriptions ?? []));
    }
}

using AutoSourcarr.Core.BloodCore;
using AutoSourcarr.Core.Collections;

namespace AutoSourcarr.Core.Matching;

public static partial class TextMatcher
{
    private static readonly BoundedLruCache<string, DescriptionFacts> Descriptions = new(8192);

    /// <summary>What the library knows about a description (cleaned text, normalized form, meaningful or not); cached.</summary>
    internal static DescriptionFacts Described(string? description) => Descriptions.GetOrAdd(description ?? "", BloodText.Description);

    /// <summary>The descriptions that are not empty, prepared.</summary>
    private static DescriptionFacts[] Described(IEnumerable<string> descriptions) =>
        descriptions.Where(value => !string.IsNullOrEmpty(value)).Select(Described).ToArray();

    public static string CleanSummary(string? value) => Described(value).Clean;
    public static bool IsMeaningfulSummary(string? value) => Described(value).Meaningful;
    public static string NormalizeDescription(string? value) => Described(value).Normalized;

    public static double DescriptionSimilarity(string? left, string? right) => BloodText.DescriptionSimilarity(Described(left), Described(right));

    public static double BestDescriptionScore(string? candidate, IEnumerable<string> existing) =>
        BloodText.BestDescriptionScore(Described(candidate), Described(existing));
}

using AutoSourcarr.Core.BloodCore;

namespace AutoSourcarr.Core.Matching;

public static partial class TextMatcher
{
    /// <summary>
    /// The alternative titles a description lists under an "Alternative titles" header (and its variants), whole and
    /// without duplicates. The extraction runs in the Blood library (blood/autosourcarr_core/alias.blood).
    /// </summary>
    public static IReadOnlyList<string> ExtractAltTitles(string? description) =>
        string.IsNullOrEmpty(description) ? [] : BloodText.ExtractAltTitles(description);
}

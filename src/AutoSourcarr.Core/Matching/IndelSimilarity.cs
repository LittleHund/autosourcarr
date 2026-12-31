using AutoSourcarr.Core.BloodCore;

namespace AutoSourcarr.Core.Matching;

/// <summary>
/// Normalized insertion/deletion similarity used by the released matcher, on normalized (ASCII) text. Answered by the
/// Blood library (operations 85 and 86); text outside ASCII throws <see cref="ArgumentException"/>.
/// </summary>
internal static class IndelSimilarity
{
    public static double Ratio(string left, string right) => BloodScore.Similarity(85, "IndelSimilarity.Ratio", left, right);
    public static double TokenSet(string left, string right) => BloodScore.Similarity(86, "IndelSimilarity.TokenSet", left, right);
}

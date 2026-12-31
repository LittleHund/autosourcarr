// REFERENCE: the C# implementation as it shipped in 0.6.2 (commit 9c0039d), kept in the test project only. The app
// does not contain this code: the Blood library (blood/autosourcarr_core) answers there, and the parity tests
// (BloodParityTests) check the library against this file. Do not "fix" behaviour here: it defines what is correct.
using System.Reflection;
using System.Text;
using System.Text.Json;
using AutoSourcarr.Core.Matching.Scoring;

namespace AutoSourcarr.Tests.BloodCore.Reference;

internal static partial class TextMatcherReference
{
    /// <summary>Empties the reference's own result caches (measurements "without cache"); not part of 0.6.2.</summary>
    internal static void ClearCaches() { Titles.Clear(); Summaries.Clear(); Descriptions.Clear(); }
}

internal static class MatchScoringOptionsReference
{
    /// <summary><c>MatchScoringOptions.Normalized()</c> as it was written in C#.</summary>
    public static MatchScoringOptions NormalizedReference(this MatchScoringOptions options)
    {
        static double Clamp(double value, double low, double high, double fallback) => double.IsFinite(value) ? Math.Clamp(value, low, high) : fallback;
        var floor = Clamp(options.Floor, MatchScorerReference.MinimumFloor, 1, MatchScorerReference.MinimumFloor);
        return options with
        {
            Floor = floor,
            GenericFloor = Math.Max(Math.Max(floor, MatchScorerReference.GenericTitleFloor), Clamp(options.GenericFloor, 0, 1, MatchScorerReference.GenericTitleFloor)),
            YearTolerance = Math.Clamp(options.YearTolerance, 0, 1),
            AuthorAgreement = Clamp(options.AuthorAgreement, .7, 1, .85),
            AuthorConflict = Clamp(options.AuthorConflict, .35, .7, .5),
            CoverAgreementDistance = Math.Clamp(options.CoverAgreementDistance, 0, 12),
            CoverConflictDistance = Math.Clamp(options.CoverConflictDistance, 16, 32),
            SummaryCorroboration = Clamp(options.SummaryCorroboration, .7, 1, .82),
            RequiredAuthor = options.RequiredAuthor is { } author && double.IsFinite(author) ? Math.Clamp(author, .01, 1) : null,
            RequiredSummary = options.RequiredSummary is { } summary && double.IsFinite(summary) ? Math.Clamp(summary, .01, 1) : null,
            AuthorWeight = Clamp(options.AuthorWeight, 0, .05, .01),
            YearWeight = Clamp(options.YearWeight, 0, .05, .005),
            CoverWeight = Clamp(options.CoverWeight, 0, .05, .01),
            SummaryWeight = Clamp(options.SummaryWeight, 0, .05, .005),
        };
    }
}

internal static class UnicodePropertiesReference
{
    /// <summary>The embedded copy of unicode-properties.json (the table generator reads the same file).</summary>
    public const string Resource = "AutoSourcarr.Tests.BloodCore.Reference.unicode-properties.json";
    private static readonly Dictionary<string, int[][]> Ranges = Load();
    public static bool IsLetter(Rune rune) => Contains("letters", rune.Value);
    public static bool IsAlphanumeric(Rune rune) => Contains("alphanumeric", rune.Value);
    public static bool IsLatin(Rune rune) => Contains("latinLetters", rune.Value);
    public static bool IsLowerLatin(Rune rune) => Contains("lowerLatin", rune.Value);
    public static int Length(string value) => value.EnumerateRunes().Count();

    public static string[] Words(string text)
    {
        var words = new List<string>();
        var word = new StringBuilder();
        foreach (var rune in text.EnumerateRunes())
        {
            if (rune.Value == '_' || IsAlphanumeric(rune))
                word.Append(rune.ToString());
            else if (word.Length > 0)
            {
                words.Add(word.ToString());
                word.Clear();
            }
        }
        if (word.Length > 0) words.Add(word.ToString());
        return words.ToArray();
    }

    private static bool Contains(string key, int value)
    {
        var ranges = Ranges[key];
        var left = 0;
        var right = ranges.Length - 1;
        while (left <= right)
        {
            var middle = (left + right) / 2;
            if (value < ranges[middle][0]) right = middle - 1;
            else if (value > ranges[middle][1]) left = middle + 1;
            else return true;
        }
        return false;
    }

    private static Dictionary<string, int[][]> Load()
    {
        using var stream = Assembly.GetExecutingAssembly().GetManifestResourceStream(Resource)
            ?? throw new InvalidDataException("Missing matching Unicode properties.");
        using var json = JsonDocument.Parse(stream);
        return new[] { "letters", "alphanumeric", "latinLetters", "lowerLatin" }.ToDictionary(
            name => name, name => json.RootElement.GetProperty(name).Deserialize<int[][]>()!, StringComparer.Ordinal);
    }
}

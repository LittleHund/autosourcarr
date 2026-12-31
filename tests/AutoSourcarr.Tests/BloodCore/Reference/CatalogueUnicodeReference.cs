// REFERENCE: the C# implementation as it shipped before Blood piece 4 (commit 3a55ea9, src/AutoSourcarr.Core/Unicode),
// kept in the test project only. The app does not contain this code: the Blood library (blood/autosourcarr_core)
// answers there, and the parity tests (BloodCatalogueParityTests) check the library against this file. Do not "fix"
// behaviour here: it defines what is correct.
using System.Globalization;
using System.Text;
using System.Text.Json;

namespace AutoSourcarr.Tests.BloodCore.Reference;

/// <summary>Retained Unicode15 full case folding for persistent non-title identity keys.</summary>
internal static class UnicodeCaseFoldReference
{
    public const string Resource = "AutoSourcarr.Tests.BloodCore.Reference.unicode-casefold.json";
    private static readonly Lazy<IReadOnlyDictionary<int, string>> Mapping = new(Load);
    public static string Fold(string text)
    {
        var output = new StringBuilder(text.Length);
        foreach (var rune in text.EnumerateRunes()) output.Append(Mapping.Value.TryGetValue(rune.Value, out var folded) ? folded : rune.ToString());
        return output.ToString();
    }
    public static string Truncate(string text, int runes) => string.Concat(text.EnumerateRunes().Take(runes).Select(rune => rune.ToString()));
    internal static IReadOnlyDictionary<int, string> Load()
    {
        using var input = typeof(UnicodeCaseFoldReference).Assembly.GetManifestResourceStream(Resource)
            ?? throw new InvalidOperationException("Retained case-fold table is missing");
        using var document = JsonDocument.Parse(input);
        return document.RootElement.GetProperty("mapping").EnumerateObject().ToDictionary(item => int.Parse(item.Name, CultureInfo.InvariantCulture), item => item.Value.GetString()!);
    }
}

/// <summary>Python's ordinal Unicode code-point ordering, including retained lone surrogate values.</summary>
internal sealed class UnicodeCodePointComparerReference : IComparer<string>
{
    public static UnicodeCodePointComparerReference Instance { get; } = new();
    private UnicodeCodePointComparerReference() { }
    public int Compare(string? left, string? right)
    {
        if (ReferenceEquals(left, right)) return 0;
        if (left is null) return -1; if (right is null) return 1;
        var l = 0; var r = 0;
        while (l < left.Length && r < right.Length)
        {
            var a = Next(left, ref l); var b = Next(right, ref r); if (a != b) return a.CompareTo(b);
        }
        return l < left.Length ? 1 : r < right.Length ? -1 : 0;
    }
    private static int Next(string value, ref int index)
    {
        var first = value[index++];
        return char.IsHighSurrogate(first) && index < value.Length && char.IsLowSurrogate(value[index]) ? char.ConvertToUtf32(first, value[index++]) : first;
    }
}

/// <summary>Retained Unicode15 text boundaries, independent of the host culture/runtime tables.</summary>
internal static class UnicodeTextReference
{
    public static string Trim(string value)
    {
        var start = 0; var end = value.Length;
        while (start < end && Whitespace(value[start])) start++;
        while (end > start && Whitespace(value[end - 1])) end--;
        return start == 0 && end == value.Length ? value : value[start..end];
    }
    private static bool Whitespace(char value) => value is >= '\u0009' and <= '\u000d' or >= '\u001c' and <= '\u0020'
        or '\u0085' or '\u00a0' or '\u1680' or >= '\u2000' and <= '\u200a' or '\u2028' or '\u2029' or '\u202f' or '\u205f' or '\u3000';
}

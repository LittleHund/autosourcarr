using AutoSourcarr.Core.BloodCore;

namespace AutoSourcarr.Core.Unicode;

/// <summary>
/// Python's ordinal Unicode code-point ordering, including retained lone surrogate values. The ordering of two texts
/// is in the matching core library (blood/autosourcarr_core/cat_unicode.blood, operation 204).
/// </summary>
public sealed class UnicodeCodePointComparer : IComparer<string>
{
    public static UnicodeCodePointComparer Instance { get; } = new();
    private UnicodeCodePointComparer() { }
    public int Compare(string? left, string? right)
    {
        if (ReferenceEquals(left, right)) return 0;
        if (left is null) return -1; if (right is null) return 1;
        return BloodCatalogue.CompareCodePoints(left, right);
    }
}

// REFERENCE: the C# implementation as it shipped in 0.6.2 (commit 9c0039d; unchanged up to 3a55ea9), kept in the test
// project only. The app does not contain this code: the Blood library (blood/autosourcarr_core/profiles.blood)
// answers there, and the parity tests (BloodMatchingParityTests) check the library against this file. Do not "fix"
// behaviour here: it defines what is correct.
// Only the part that moved is here (Overlap); PolicyTags.Keys (JSON and the tag synonym map) is still C# in the app.
namespace AutoSourcarr.Tests.BloodCore.Reference;

internal static class PolicyTagsReference
{
    /// <summary>The best overlap (shared / all keys) of any non-empty left and right key set; null when either side has no tags.</summary>
    public static double? Overlap(IEnumerable<IReadOnlySet<string>> left, IEnumerable<IReadOnlySet<string>> right)
    {
        ArgumentNullException.ThrowIfNull(left); ArgumentNullException.ThrowIfNull(right);
        var a = left.Where(set => set.Count > 0).ToArray(); var b = right.Where(set => set.Count > 0).ToArray();
        if (a.Length == 0 || b.Length == 0) return null;
        return a.SelectMany(x => b.Select(y => (double)x.Intersect(y).Count() / x.Union(y).Count())).Max();
    }
}

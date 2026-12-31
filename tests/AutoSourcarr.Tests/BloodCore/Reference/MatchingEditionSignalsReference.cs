// REFERENCE: the C# implementation as it shipped in 0.6.2 (commit 9c0039d; unchanged up to 3a55ea9), kept in the test
// project only. The app does not contain this code: the Blood library (blood/autosourcarr_core/editions.blood)
// answers there, and the parity tests (BloodMatchingParityTests) check the library against this file. Do not "fix"
// behaviour here: it defines what is correct.
// Only the parts that moved are here (Decide, Combine, EditionDecision.Strong); collecting the signals
// (EditionSignals.Color / Media) is still C# in the app.
using AutoSourcarr.Core.Matching.Mixed;

namespace AutoSourcarr.Tests.BloodCore.Reference;

internal static class EditionSignalsReference
{
    /// <summary><c>EditionDecision.Strong</c> as it was written in C#.</summary>
    public static bool Strong(EditionDecision decision, double minimum) =>
        decision.Mode is "colored" or "monochrome" or "manga" or "webtoon" && decision.Confidence >= minimum;

    /// <summary>Decides one record (or one candidate) from its signals.</summary>
    public static EditionDecision Decide(IReadOnlyList<EditionSignal> signals)
    {
        ArgumentNullException.ThrowIfNull(signals);
        if (signals.Count == 0) return EditionDecision.Unknown;
        var weights = signals.GroupBy(signal => signal.Mode, StringComparer.Ordinal).ToDictionary(group => group.Key, group =>
        {
            // One value per kind of evidence: two tags saying the same thing are not independent.
            var kinds = group.GroupBy(signal => Kind(signal.Evidence), StringComparer.Ordinal).Select(kind => kind.Max(signal => signal.Confidence));
            return Math.Min(.995, 1 - kinds.Aggregate(1.0, (rest, value) => rest * (1 - Math.Clamp(value, 0, 1))));
        }, StringComparer.Ordinal);
        var ordered = weights.OrderByDescending(pair => pair.Value).ThenBy(pair => pair.Key, StringComparer.Ordinal).ToArray();
        var top = ordered[0]; var other = ordered.Length > 1 ? ordered[1].Value : 0;
        var confidence = Math.Round(Math.Max(0, top.Value - other / 2), 4);
        if (confidence <= 0 || ordered.Length > 1 && top.Value - other < .05) return new("unknown", 0, signals);
        return new(top.Key, confidence, signals);
    }

    /// <summary>Combines record decisions into the entry's mode: several strong modes make it "mixed" (the released rule).</summary>
    public static EditionDecision Combine(IEnumerable<EditionDecision> records, double minimum)
    {
        ArgumentNullException.ThrowIfNull(records);
        var all = records.ToArray(); var strong = all.Where(item => Strong(item, minimum)).ToArray();
        var evidence = all.SelectMany(item => item.Evidence).ToArray();
        var modes = strong.Select(item => item.Mode).Distinct(StringComparer.Ordinal).ToArray();
        if (modes.Length > 1) return new("mixed", strong.Min(item => item.Confidence), evidence);
        return modes.Length == 1 ? new EditionDecision(modes[0], strong.Max(item => item.Confidence), evidence) : new EditionDecision("unknown", 0, evidence);
    }

    private static string Kind(string evidence) { var index = evidence.IndexOf(':', StringComparison.Ordinal); return index < 0 ? evidence : evidence[..index]; }
}

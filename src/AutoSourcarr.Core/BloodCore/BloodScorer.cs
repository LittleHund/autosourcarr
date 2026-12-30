using System.Globalization;
using AutoSourcarr.Core.Matching.Scoring;

namespace AutoSourcarr.Core.BloodCore;

/// <summary>
/// <see cref="MatchScorer.Score"/> through the Blood library. The request carries both candidates and the options as
/// given (the library clamps them itself, the 0.94 floor included); the reply carries the decision with the matched
/// titles as positions. Two things stay in .NET because they are .NET's own text rules: the case-insensitive comparison
/// of the exact cover fingerprints, and the percent text of the "… is below …" details.
/// </summary>
internal static class BloodScorer
{
    public static ScoredMatchDecision Score(MatchCandidate left, MatchCandidate right, MatchScoringOptions? options)
    {
        var mode = BloodCoreSwitch.Active;
        if (mode == BloodCoreMode.CSharp) return MatchScorer.ScoreCSharp(left, right, options);
        var expected = mode == BloodCoreMode.Compare ? MatchScorer.ScoreCSharp(left, right, options) : null;
        var status = TryScore(left, right, options, out var decision, out var trap);
        if (status == BloodCoreLibrary.Ok && decision is not null)
        {
            BloodCoreSwitch.CountCall();
            if (expected is null) return decision;
            if (Difference(expected, decision) is { } difference)
                BloodCoreSwitch.Mismatch(BloodOperation.Score, Describe(left) + "\u0001" + Describe(right), difference.Expected, difference.Actual);
            return expected;
        }
        BloodCoreSwitch.Fallback(BloodOperation.Score, status == BloodCoreLibrary.Ok ? BloodCoreLibrary.BadInput : status, trap, Describe(left) + "\u0001" + Describe(right));
        return expected ?? BloodCoreSwitch.Answered(static input => MatchScorer.ScoreCSharp(input.left, input.right, input.options), (left, right, options));
    }

    /// <summary>The library's answer alone (parity tests call this directly). Status as in <see cref="BloodCoreLibrary"/>.</summary>
    public static int TryScore(MatchCandidate left, MatchCandidate right, MatchScoringOptions? options, out ScoredMatchDecision? decision, out string? trap)
    {
        decision = null; trap = null;
        if (!CanCross(left) || !CanCross(right)) return BloodCoreLibrary.BadInput;
        var settings = options ?? MatchScoringOptions.Default;
        var writer = new WireWriter(stackalloc byte[1024]);
        try
        {
            Write(ref writer, left);
            Write(ref writer, right);
            writer.Byte(left.CoverFingerprint.Length > 0 && string.Equals(left.CoverFingerprint, right.CoverFingerprint, StringComparison.OrdinalIgnoreCase) ? (byte)1 : (byte)0);
            writer.Double(settings.Floor); writer.Double(settings.GenericFloor);
            writer.Byte(settings.AlwaysRequireIdentityEvidence ? (byte)1 : (byte)0);
            writer.Int32(settings.YearTolerance);
            writer.Double(settings.AuthorAgreement); writer.Double(settings.AuthorConflict);
            writer.Int32(settings.CoverAgreementDistance); writer.Int32(settings.CoverConflictDistance);
            writer.Double(settings.SummaryCorroboration);
            writer.Byte(settings.RequiredAuthor.HasValue ? (byte)1 : (byte)0); writer.Double(settings.RequiredAuthor ?? 0);
            writer.Byte(settings.RequiredSummary.HasValue ? (byte)1 : (byte)0); writer.Double(settings.RequiredSummary ?? 0);
            writer.Double(settings.AuthorWeight); writer.Double(settings.YearWeight); writer.Double(settings.CoverWeight); writer.Double(settings.SummaryWeight);
            if (writer.Written.Length > BloodCoreLibrary.MaximumRequest) return BloodCoreLibrary.Limit;
            var status = BloodCoreLibrary.Call((uint)BloodOperation.Score, writer.Written, out var reply, out trap);
            if (status != BloodCoreLibrary.Ok) return status;
            try { decision = Read(reply, left, right); }
            catch (InvalidDataException) { return BloodCoreLibrary.BadInput; }
            return BloodCoreLibrary.Ok;
        }
        finally { writer.Dispose(); }
    }

    private static bool CanCross(MatchCandidate candidate)
    {
        if (candidate.Titles is null || candidate.Authors is null || candidate.CoverFingerprint is null || candidate.CoverPerceptualHash is null
            || candidate.ColorHint is null || candidate.MediaHint is null || candidate.Description is null) return false;
        foreach (var title in candidate.Titles) if (title is null || !BloodCoreLibrary.CanCross(title)) return false;
        foreach (var author in candidate.Authors) if (author is null || !BloodCoreLibrary.CanCross(author)) return false;
        return BloodCoreLibrary.CanCross(candidate.CoverPerceptualHash) && BloodCoreLibrary.CanCross(candidate.ColorHint)
            && BloodCoreLibrary.CanCross(candidate.MediaHint) && BloodCoreLibrary.CanCross(candidate.Description);
    }

    private static void Write(ref WireWriter writer, MatchCandidate candidate)
    {
        writer.Texts(candidate.Titles);
        writer.Texts(candidate.Authors);
        writer.Int32(candidate.Year is int year && year > 0 ? year : 0);
        writer.Text(candidate.CoverPerceptualHash);
        writer.Text(candidate.ColorHint);
        writer.Text(candidate.MediaHint);
        writer.Byte(candidate.Animated switch { true => 1, false => 0, null => 2 });
        writer.Text(candidate.Description);
    }

    private static ScoredMatchDecision Read(ReadOnlySpan<byte> reply, MatchCandidate left, MatchCandidate right)
    {
        var reader = new WireReader(reply);
        var score = reader.Double();
        var floorPassed = reader.Byte() != 0;
        var titleScore = reader.Double();
        var floor = reader.Double();
        var matchedLeft = reader.Int32(); var matchedRight = reader.Int32();
        if (matchedLeft < -1 || matchedLeft >= left.Titles.Count || matchedRight < -1 || matchedRight >= right.Titles.Count || (matchedLeft < 0) != (matchedRight < 0))
            throw new InvalidDataException("Blood reply names a title that does not exist.");
        var evidence = Items(ref reader);
        var blockers = Items(ref reader);
        if (!reader.AtEnd) throw new InvalidDataException("Blood reply is longer than its layout.");
        return new(score, floorPassed, titleScore, floor, matchedLeft < 0 ? "" : left.Titles[matchedLeft], matchedRight < 0 ? "" : right.Titles[matchedRight], evidence, blockers);
    }

    private static List<MatchEvidence> Items(ref WireReader reader)
    {
        var count = reader.UInt32();
        if (count > 64) throw new InvalidDataException("Blood reply lists too many items.");
        var items = new List<MatchEvidence>((int)count);
        for (var i = 0; i < count; i++)
        {
            var kind = reader.Text();
            var format = reader.Byte();
            var detail = reader.Text();
            var value = reader.Double();
            var other = reader.Double();
            if (format > 1) throw new InvalidDataException("Blood reply uses an unknown detail format.");
            // Format 1: the library names the two numbers, .NET writes them ("0.#" formatting is .NET's own rule).
            if (format == 1) detail = ScoredMatchDecision.Percent(value) + " is below " + ScoredMatchDecision.Percent(other);
            items.Add(new(kind, detail, value));
        }
        return items;
    }

    /// <summary>Null when both decisions are identical (numbers by their 64 raw bits); otherwise the first differing part.</summary>
    internal static (string Expected, string Actual)? Difference(ScoredMatchDecision expected, ScoredMatchDecision actual)
    {
        static bool Same(double a, double b) => BitConverter.DoubleToInt64Bits(a) == BitConverter.DoubleToInt64Bits(b);
        if (!Same(expected.Score, actual.Score)) return ("score " + BloodCoreSwitch.Bits(expected.Score), "score " + BloodCoreSwitch.Bits(actual.Score));
        if (!Same(expected.TitleScore, actual.TitleScore)) return ("title score " + BloodCoreSwitch.Bits(expected.TitleScore), "title score " + BloodCoreSwitch.Bits(actual.TitleScore));
        if (!Same(expected.Floor, actual.Floor)) return ("floor " + BloodCoreSwitch.Bits(expected.Floor), "floor " + BloodCoreSwitch.Bits(actual.Floor));
        if (expected.FloorPassed != actual.FloorPassed) return ("floor passed " + expected.FloorPassed, "floor passed " + actual.FloorPassed);
        if (!string.Equals(expected.MatchedLeft, actual.MatchedLeft, StringComparison.Ordinal) || !string.Equals(expected.MatchedRight, actual.MatchedRight, StringComparison.Ordinal))
            return ("matched " + expected.MatchedLeft + " / " + expected.MatchedRight, "matched " + actual.MatchedLeft + " / " + actual.MatchedRight);
        return Difference("evidence", expected.Evidence, actual.Evidence) ?? Difference("blockers", expected.Blockers, actual.Blockers);

        static (string, string)? Difference(string name, IReadOnlyList<MatchEvidence> a, IReadOnlyList<MatchEvidence> b)
        {
            static string Shown(IReadOnlyList<MatchEvidence> items) => string.Join("; ", items.Select(item => item.Kind + ": " + item.Detail + " = " + BloodCoreSwitch.Bits(item.Value)));
            if (a.Count != b.Count) return (name + " " + Shown(a), name + " " + Shown(b));
            for (var i = 0; i < a.Count; i++)
                if (!string.Equals(a[i].Kind, b[i].Kind, StringComparison.Ordinal) || !string.Equals(a[i].Detail, b[i].Detail, StringComparison.Ordinal) || !Same(a[i].Value, b[i].Value))
                    return (name + " " + Shown(a), name + " " + Shown(b));
            return null;
        }
    }

    private static string Describe(MatchCandidate candidate) =>
        string.Join("\u0002", candidate.Titles ?? []) + "\u0003" + string.Join("\u0002", candidate.Authors ?? []) + "\u0003"
        + (candidate.Year?.ToString(CultureInfo.InvariantCulture) ?? "") + "\u0003" + candidate.CoverPerceptualHash + "\u0003" + candidate.Description;
}

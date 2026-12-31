using AutoSourcarr.Core.Matching;
using AutoSourcarr.Core.Matching.Scoring;

namespace AutoSourcarr.Core.BloodCore;

/// <summary>
/// The scorer operations of the matching core (operations 50 – 79, blood/autosourcarr_core/ops_score.blood). Requests
/// carry the prepared records of titles, creator fields and descriptions (<see cref="TextMatcher"/> caches them) and
/// the options as given; the library clamps the options itself, the 0.94 floor included. Two details of a decision are
/// put together here because they are .NET's own text rules or text only this side has: the percent text of the
/// "… is below …" details ("0.#" formatting), and the two matched titles of the title evidence.
/// </summary>
internal static class BloodScore
{
    private const uint ScoreOp = 50, TitleScoreOp = 51, MissingWordPenaltyOp = 52, EditionOp = 53, AuthorEvidenceOp = 54, CreatorsDivergeOp = 55, SamePersonOp = 56,
        NormalizeOptionsOp = 57;

    public static ScoredMatchDecision Score(MatchCandidate left, MatchCandidate right, MatchScoringOptions? options)
    {
        var writer = new WireWriter(stackalloc byte[2048]);
        try
        {
            // A description is prepared only when both sides have one: otherwise the scorer never looks at it.
            var descriptions = left.Description.Length > 0 && right.Description.Length > 0;
            Write(ref writer, left, descriptions);
            Write(ref writer, right, descriptions);
            Cover(ref writer, left.CoverFingerprint, right.CoverFingerprint);
            Write(ref writer, options ?? MatchScoringOptions.Default);
            return Read(MatchingCore.Call(ScoreOp, "Score", writer.Written), left, right);
        }
        finally { writer.Dispose(); }
    }

    private static void Write(ref WireWriter writer, MatchCandidate candidate, bool description)
    {
        writer.UInt32((uint)candidate.Titles.Count);
        foreach (var title in candidate.Titles) writer.Record(TextMatcher.Facts(title).Record);
        Creators(ref writer, candidate.Authors);
        writer.Int32(candidate.Year is int year && year > 0 ? year : 0);
        writer.Text(candidate.CoverPerceptualHash);
        writer.Text(candidate.ColorHint);
        writer.Text(candidate.MediaHint);
        writer.Byte(candidate.Animated switch { true => 1, false => 0, null => 2 });
        writer.Bool(description);
        if (description) writer.Record(TextMatcher.Described(candidate.Description).Record);
    }

    private static void Creators(ref WireWriter writer, IReadOnlyList<string> fields)
    {
        writer.UInt32((uint)fields.Count);
        foreach (var field in fields) writer.Record(TextMatcher.Creators(field));
    }

    /// <summary>
    /// The exact cover fingerprints. ASCII text (what fingerprints are) is compared by the library. Case rules outside
    /// ASCII are .NET's own tables, so for such text .NET's OrdinalIgnoreCase answer is sent instead.
    /// </summary>
    private static void Cover(ref WireWriter writer, string left, string right)
    {
        if (System.Text.Ascii.IsValid(left) && System.Text.Ascii.IsValid(right))
        {
            writer.Byte(2); writer.Ascii(left); writer.Ascii(right);
        }
        else writer.Bool(left.Length > 0 && string.Equals(left, right, StringComparison.OrdinalIgnoreCase));
    }

    private static void Write(ref WireWriter writer, MatchScoringOptions settings)
    {
        writer.Double(settings.Floor); writer.Double(settings.GenericFloor);
        writer.Bool(settings.AlwaysRequireIdentityEvidence);
        writer.Int32(settings.YearTolerance);
        writer.Double(settings.AuthorAgreement); writer.Double(settings.AuthorConflict);
        writer.Int32(settings.CoverAgreementDistance); writer.Int32(settings.CoverConflictDistance);
        writer.Double(settings.SummaryCorroboration);
        writer.Bool(settings.RequiredAuthor.HasValue); writer.Double(settings.RequiredAuthor ?? 0);
        writer.Bool(settings.RequiredSummary.HasValue); writer.Double(settings.RequiredSummary ?? 0);
        writer.Double(settings.AuthorWeight); writer.Double(settings.YearWeight); writer.Double(settings.CoverWeight); writer.Double(settings.SummaryWeight);
    }

    private static ScoredMatchDecision Read(ReadOnlySpan<byte> reply, MatchCandidate left, MatchCandidate right)
    {
        var reader = new WireReader(reply);
        var score = reader.Double();
        var floorPassed = reader.Bool();
        var titleScore = reader.Double();
        var floor = reader.Double();
        var matchedLeft = reader.Int32(); var matchedRight = reader.Int32();
        if (matchedLeft < -1 || matchedLeft >= left.Titles.Count || matchedRight < -1 || matchedRight >= right.Titles.Count || (matchedLeft < 0) != (matchedRight < 0))
            throw MatchingCore.MalformedReply();
        var titleLeft = matchedLeft < 0 ? "" : left.Titles[matchedLeft] ?? "";
        var titleRight = matchedRight < 0 ? "" : right.Titles[matchedRight] ?? "";
        var evidence = Items(ref reader, titleLeft, titleRight);
        var blockers = Items(ref reader, titleLeft, titleRight);
        reader.End();
        return new(score, floorPassed, titleScore, floor, titleLeft, titleRight, evidence, blockers);
    }

    private static List<MatchEvidence> Items(ref WireReader reader, string titleLeft, string titleRight)
    {
        var count = reader.UInt32();
        if (count > 64) throw MatchingCore.MalformedReply();
        var items = new List<MatchEvidence>((int)count);
        for (var i = 0; i < count; i++)
        {
            var kind = reader.Ascii();
            var format = reader.Byte();
            var detail = reader.Ascii();
            var value = reader.Double();
            var other = reader.Double();
            detail = format switch
            {
                0 => detail,
                // The library names the two numbers, .NET writes them ("0.#" formatting is .NET's own rule).
                1 => ScoredMatchDecision.Percent(value) + " is below " + ScoredMatchDecision.Percent(other),
                2 => titleLeft + " ↔ " + titleRight,
                _ => throw MatchingCore.MalformedReply(),
            };
            items.Add(new(kind, detail, value));
        }
        return items;
    }

    private static bool ReadBool(ReadOnlySpan<byte> reply)
    {
        var reader = new WireReader(reply);
        var value = reader.Bool();
        reader.End();
        return value;
    }

    public static double TitleScore(TitleFacts left, TitleFacts right)
    {
        var writer = new WireWriter(stackalloc byte[512]);
        try
        {
            writer.Record(left.Record); writer.Record(right.Record);
            var reader = new WireReader(MatchingCore.Call(TitleScoreOp, "TitleScore", writer.Written));
            var value = reader.Double();
            reader.End();
            return value;
        }
        finally { writer.Dispose(); }
    }

    public static double MissingWordPenalty(string normalizedLeft, string normalizedRight)
    {
        var writer = new WireWriter(stackalloc byte[512]);
        try
        {
            writer.Text(normalizedLeft); writer.Text(normalizedRight);
            var reader = new WireReader(MatchingCore.Call(MissingWordPenaltyOp, "MissingWordPenalty", writer.Written));
            var value = reader.Double();
            reader.End();
            return value;
        }
        finally { writer.Dispose(); }
    }

    /// <summary>
    /// <paramref name="question"/>: 0 ColorEdition (answer 0 unknown, 1 monochrome, 2 colored), 1 MediaEdition (0 unknown,
    /// 1 webtoon, 2 manga, 3 novel), 2 IsAnimated (0, 1).
    /// </summary>
    public static byte Edition(byte question, string hint, bool? animated, IReadOnlyList<string> titles)
    {
        var writer = new WireWriter(stackalloc byte[1024]);
        try
        {
            writer.Byte(question); writer.Text(hint);
            writer.Byte(animated switch { true => 1, false => 0, null => 2 });
            writer.UInt32((uint)titles.Count);
            foreach (var title in titles) writer.Record(TextMatcher.Facts(title).Record);
            var reader = new WireReader(MatchingCore.Call(EditionOp, "Edition", writer.Written));
            var answer = reader.Byte();
            reader.End();
            if (answer > 3) throw MatchingCore.MalformedReply();
            return answer;
        }
        finally { writer.Dispose(); }
    }

    /// <summary>The state (0 missing, 1 agree, 2 conflict, 3 neutral) and the best name similarity.</summary>
    public static (byte State, double Score) AuthorEvidence(IReadOnlyList<string> left, IReadOnlyList<string> right, MatchScoringOptions options)
    {
        var writer = new WireWriter(stackalloc byte[1024]);
        try
        {
            Creators(ref writer, left); Creators(ref writer, right); Write(ref writer, options);
            var reader = new WireReader(MatchingCore.Call(AuthorEvidenceOp, "AuthorEvidence", writer.Written));
            var result = (reader.Byte(), reader.Double());
            reader.End();
            if (result.Item1 > 3) throw MatchingCore.MalformedReply();
            return result;
        }
        finally { writer.Dispose(); }
    }

    public static bool CreatorsDiverge(IReadOnlyList<string> left, IReadOnlyList<string> right)
    {
        var writer = new WireWriter(stackalloc byte[1024]);
        try
        {
            Creators(ref writer, left); Creators(ref writer, right);
            return ReadBool(MatchingCore.Call(CreatorsDivergeOp, "CreatorsDiverge", writer.Written));
        }
        finally { writer.Dispose(); }
    }

    public static bool SamePerson(TitleFacts left, TitleFacts right)
    {
        var writer = new WireWriter(stackalloc byte[512]);
        try
        {
            writer.Record(left.Record); writer.Record(right.Record);
            return ReadBool(MatchingCore.Call(SamePersonOp, "SamePerson", writer.Written));
        }
        finally { writer.Dispose(); }
    }

    /// <summary><see cref="MatchScoringOptions.Normalized"/>: the clamped options (the title floor never below 0.94).</summary>
    public static MatchScoringOptions Normalized(MatchScoringOptions options)
    {
        var writer = new WireWriter(stackalloc byte[256]);
        try
        {
            Write(ref writer, options);
            var reader = new WireReader(MatchingCore.Call(NormalizeOptionsOp, "MatchScoringOptions.Normalized", writer.Written));
            double floor = reader.Double(), genericFloor = reader.Double();
            var always = reader.Bool();
            var yearTolerance = reader.Int32();
            double authorAgreement = reader.Double(), authorConflict = reader.Double();
            int coverAgreement = reader.Int32(), coverConflict = reader.Int32();
            var summaryCorroboration = reader.Double();
            var hasAuthor = reader.Bool(); var requiredAuthor = reader.Double();
            var hasSummary = reader.Bool(); var requiredSummary = reader.Double();
            double authorWeight = reader.Double(), yearWeight = reader.Double(), coverWeight = reader.Double(), summaryWeight = reader.Double();
            reader.End();
            return options with
            {
                Floor = floor, GenericFloor = genericFloor, AlwaysRequireIdentityEvidence = always, YearTolerance = yearTolerance,
                AuthorAgreement = authorAgreement, AuthorConflict = authorConflict, CoverAgreementDistance = coverAgreement, CoverConflictDistance = coverConflict,
                SummaryCorroboration = summaryCorroboration, RequiredAuthor = hasAuthor ? requiredAuthor : null, RequiredSummary = hasSummary ? requiredSummary : null,
                AuthorWeight = authorWeight, YearWeight = yearWeight, CoverWeight = coverWeight, SummaryWeight = summaryWeight,
            };
        }
        finally { writer.Dispose(); }
    }

    /// <summary>
    /// The similarity numbers on normalized text (operations 85 and 86, ops_primitives.blood). Text outside ASCII is
    /// refused with <see cref="ArgumentException"/>, as the C# code refused it.
    /// </summary>
    public static double Similarity(uint operation, string name, string left, string right)
    {
        var writer = new WireWriter(stackalloc byte[512]);
        try
        {
            writer.Text(left); writer.Text(right);
            var reader = new WireReader(MatchingCore.Call(operation, name, writer.Written));
            var value = reader.Double();
            reader.End();
            return value;
        }
        finally { writer.Dispose(); }
    }
}

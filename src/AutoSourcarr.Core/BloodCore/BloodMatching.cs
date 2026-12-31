using AutoSourcarr.Core.Matching;
using AutoSourcarr.Core.Matching.Mixed;
using AutoSourcarr.Core.Matching.Scoring;

namespace AutoSourcarr.Core.BloodCore;

/// <summary>
/// The numbers of one stored matching rule ({checks}) and of the simple or advanced settings beside it, read from JSON
/// by <see cref="MatchProfiles.OptionsFor"/>; null is "not given". <see cref="HasSettings"/> is false when the profile
/// has no settings object at all.
/// </summary>
internal readonly record struct ProfileNumbers(double? Title, double? Author, double? Summary, bool HasSettings, bool RequireIdentityEvidence, bool ExactYear,
    double? GenericFloor, double? AuthorAgreement, double? AuthorConflict, double? YearTolerance, double? CoverAgreementDistance, double? CoverConflictDistance,
    double? SummaryCorroboration, double? AuthorWeight, double? YearWeight, double? CoverWeight, double? SummaryWeight);

/// <summary>One native title row of an entry: the title, its type and the normalized form the catalogue stored for it.</summary>
internal readonly record struct MergeTitleRow(string Title, string Type, string Normalized);

/// <summary>One active source record of an entry (source_matches), as far as the merge score looks at it.</summary>
internal readonly record struct MergeSourceRow(long MangaId, string Thumbnail, string RealUrl, string MangaUrl, string Title, string Author, string Description);

/// <summary>
/// What <c>DuplicateEvidence.MergeScore</c> read from the database for two entries. Descriptions are never empty.
/// <see cref="SameSource"/> holds, per source both entries have a record of, the left and the right record;
/// <see cref="SharedIdentity"/> is the first confident external identity both entries carry.
/// </summary>
internal sealed record MergeScoreRows(string LeftAuthor, string RightAuthor, IReadOnlyList<MergeTitleRow> LeftRows, IReadOnlyList<MergeTitleRow> RightRows,
    IReadOnlyList<string> LeftDescriptions, IReadOnlyList<string> RightDescriptions, IReadOnlyList<(MergeSourceRow Left, MergeSourceRow Right)> SameSource,
    (string Provider, string Id)? SharedIdentity);

/// <summary>
/// The matching-logic operations of the matching core (operations 100 – 199, blood/autosourcarr_core/ops_matching.blood):
/// page colour analysis on decoded pixels, edition decisions, the number work of matching profiles, tag overlap and the
/// merge score of two entries. Each method writes one request, makes one call and reads one reply; the logic is in the
/// library. A call the library does not answer throws <see cref="MatchingCoreException"/>: there is no result, so
/// nothing is matched on it.
/// </summary>
internal static class BloodMatching
{
    private const uint PageInspectOp = 102, PageClassifyOp = 103, PageLongStripOp = 104, PageSampleIndexesOp = 105, EditionDecideOp = 106, EditionCombineOp = 107,
        EditionStrongOp = 108, TagOverlapOp = 109, OptionsForOp = 110, OptionsStricterOp = 111, OptionsCombineOp = 112, MergeScoreOp = 113;

    // ---- page colour analysis ----

    /// <summary><see cref="PageColorAnalysis.Inspect"/> on the RGB bytes of one page (3 per pixel).</summary>
    public static (double ColoredFraction, double MeanSaturation, int HueBins) Inspect(ReadOnlySpan<byte> rgb)
    {
        var writer = new WireWriter(stackalloc byte[512]);
        try
        {
            writer.UInt32((uint)rgb.Length); writer.Record(rgb);
            var reader = new WireReader(MatchingCore.Call(PageInspectOp, "PageColorAnalysis.Inspect", writer.Written));
            var result = (reader.Double(), reader.Double(), reader.Int32());
            reader.End();
            if (result.Item3 is < 0 or > 12) throw MatchingCore.MalformedReply();
            return result;
        }
        finally { writer.Dispose(); }
    }

    /// <summary><see cref="PageColorAnalysis.Classify"/>; the mode is 0 unknown, 1 monochrome, 2 colored.</summary>
    public static (byte Mode, double Confidence, double ColoredFraction) Classify(IReadOnlyList<PageColorSample> samples, double coloredPixelFraction)
    {
        var writer = new WireWriter(stackalloc byte[512]);
        try
        {
            writer.Double(coloredPixelFraction);
            writer.UInt32((uint)samples.Count);
            foreach (var sample in samples) { writer.Double(sample.ColoredFraction); writer.Double(sample.MeanSaturation); writer.Int32(sample.HueBins); }
            var reader = new WireReader(MatchingCore.Call(PageClassifyOp, "PageColorAnalysis.Classify", writer.Written));
            var result = (reader.Byte(), reader.Double(), reader.Double());
            reader.End();
            if (result.Item1 > 2) throw MatchingCore.MalformedReply();
            return result;
        }
        finally { writer.Dispose(); }
    }

    public static bool LongStrip(IReadOnlyList<PageColorSample> samples)
    {
        var writer = new WireWriter(stackalloc byte[512]);
        try
        {
            writer.UInt32((uint)samples.Count);
            foreach (var sample in samples) { writer.Int32(sample.Width); writer.Int32(sample.Height); }
            return ReadBool(MatchingCore.Call(PageLongStripOp, "PageColorAnalysis.LongStrip", writer.Written));
        }
        finally { writer.Dispose(); }
    }

    public static int[] SampleIndexes(int count, int sampleCount)
    {
        var writer = new WireWriter(stackalloc byte[16]);
        try
        {
            writer.Int32(count); writer.Int32(sampleCount);
            var reader = new WireReader(MatchingCore.Call(PageSampleIndexesOp, "PageColorAnalysis.SampleIndexes", writer.Written));
            var found = reader.UInt32();
            if (found > 6) throw MatchingCore.MalformedReply();
            var indexes = new int[found];
            for (var i = 0; i < indexes.Length; i++)
            {
                indexes[i] = reader.Int32();
                if (indexes[i] < 0 || indexes[i] >= count) throw MatchingCore.MalformedReply();
            }
            reader.End();
            return indexes;
        }
        finally { writer.Dispose(); }
    }

    // ---- editions ----

    /// <summary>
    /// <see cref="EditionSignals.Decide"/>: the position of a signal that carries the decided mode (-1: unknown) and the
    /// confidence.
    /// </summary>
    public static (int Index, double Confidence) Decide(IReadOnlyList<EditionSignal> signals)
    {
        var writer = new WireWriter(stackalloc byte[1024]);
        try
        {
            writer.UInt32((uint)signals.Count);
            foreach (var signal in signals)
            {
                ArgumentNullException.ThrowIfNull(signal.Mode, nameof(signals)); ArgumentNullException.ThrowIfNull(signal.Evidence, nameof(signals));
                writer.Text(signal.Mode); writer.Text(signal.Evidence); writer.Double(signal.Confidence);
            }
            var reader = new WireReader(MatchingCore.Call(EditionDecideOp, "EditionSignals.Decide", writer.Written));
            var result = (reader.Int32(), reader.Double());
            reader.End();
            if (result.Item1 < -1 || result.Item1 >= signals.Count) throw MatchingCore.MalformedReply();
            return result;
        }
        finally { writer.Dispose(); }
    }

    /// <summary><see cref="EditionSignals.Combine"/>: 0 unknown, 1 colored, 2 monochrome, 3 manga, 4 webtoon, 5 mixed, and the confidence.</summary>
    public static (byte Mode, double Confidence) Combine(IReadOnlyList<EditionDecision> decisions, double minimum)
    {
        var writer = new WireWriter(stackalloc byte[1024]);
        try
        {
            writer.Double(minimum);
            writer.UInt32((uint)decisions.Count);
            foreach (var decision in decisions) { writer.Text(decision.Mode); writer.Double(decision.Confidence); }
            var reader = new WireReader(MatchingCore.Call(EditionCombineOp, "EditionSignals.Combine", writer.Written));
            var result = (reader.Byte(), reader.Double());
            reader.End();
            if (result.Item1 > 5) throw MatchingCore.MalformedReply();
            return result;
        }
        finally { writer.Dispose(); }
    }

    /// <summary><see cref="EditionDecision.Strong"/>.</summary>
    public static bool Strong(string? mode, double confidence, double minimum)
    {
        var writer = new WireWriter(stackalloc byte[128]);
        try
        {
            writer.Text(mode); writer.Double(confidence); writer.Double(minimum);
            return ReadBool(MatchingCore.Call(EditionStrongOp, "EditionDecision.Strong", writer.Written));
        }
        finally { writer.Dispose(); }
    }

    // ---- policy tags ----

    /// <summary><see cref="PolicyTags.Overlap"/>; keys are compared by UTF-16 unit, a null key is its own key.</summary>
    public static double? Overlap(IReadOnlyList<IReadOnlySet<string>> left, IReadOnlyList<IReadOnlySet<string>> right)
    {
        var writer = new WireWriter(stackalloc byte[2048]);
        try
        {
            KeySets(ref writer, left); KeySets(ref writer, right);
            var reader = new WireReader(MatchingCore.Call(TagOverlapOp, "PolicyTags.Overlap", writer.Written));
            double? result = reader.Bool() ? reader.Double() : null;
            reader.End();
            return result;
        }
        finally { writer.Dispose(); }
    }

    private static void KeySets(ref WireWriter writer, IReadOnlyList<IReadOnlySet<string>> sets)
    {
        writer.UInt32((uint)sets.Count);
        foreach (var set in sets)
        {
            // A set that says it is empty is empty, as the C# code read it.
            string[] keys = set.Count > 0 ? [.. set] : [];
            writer.UInt32((uint)keys.Length);
            foreach (var key in keys)
            {
                writer.Bool(key is not null);
                if (key is not null) writer.Text(key);
            }
        }
    }

    // ---- matching profiles ----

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

    /// <summary>The options of a reply, as a copy of <paramref name="basis"/> with every value the library answered.</summary>
    private static MatchScoringOptions Read(ref WireReader reader, MatchScoringOptions basis)
    {
        double floor = reader.Double(), genericFloor = reader.Double();
        var always = reader.Bool();
        var yearTolerance = reader.Int32();
        double authorAgreement = reader.Double(), authorConflict = reader.Double();
        int coverAgreement = reader.Int32(), coverConflict = reader.Int32();
        var summaryCorroboration = reader.Double();
        var hasAuthor = reader.Bool(); var requiredAuthor = reader.Double();
        var hasSummary = reader.Bool(); var requiredSummary = reader.Double();
        double authorWeight = reader.Double(), yearWeight = reader.Double(), coverWeight = reader.Double(), summaryWeight = reader.Double();
        return basis with
        {
            Floor = floor, GenericFloor = genericFloor, AlwaysRequireIdentityEvidence = always, YearTolerance = yearTolerance,
            AuthorAgreement = authorAgreement, AuthorConflict = authorConflict, CoverAgreementDistance = coverAgreement, CoverConflictDistance = coverConflict,
            SummaryCorroboration = summaryCorroboration, RequiredAuthor = hasAuthor ? requiredAuthor : null, RequiredSummary = hasSummary ? requiredSummary : null,
            AuthorWeight = authorWeight, YearWeight = yearWeight, CoverWeight = coverWeight, SummaryWeight = summaryWeight,
        };
    }

    private static void Number(ref WireWriter writer, double? value)
    {
        writer.Bool(value.HasValue);
        if (value is { } number) writer.Double(number);
    }

    /// <summary><see cref="MatchProfiles.OptionsFor"/>: the options the numbers stand for, starting from <paramref name="defaults"/>, clamped.</summary>
    public static MatchScoringOptions OptionsFor(MatchScoringOptions defaults, in ProfileNumbers numbers)
    {
        var writer = new WireWriter(stackalloc byte[512]);
        try
        {
            Write(ref writer, defaults);
            Number(ref writer, numbers.Title); Number(ref writer, numbers.Author); Number(ref writer, numbers.Summary);
            writer.Bool(numbers.HasSettings);
            if (numbers.HasSettings)
            {
                writer.Bool(numbers.RequireIdentityEvidence); writer.Bool(numbers.ExactYear);
                Number(ref writer, numbers.GenericFloor); Number(ref writer, numbers.AuthorAgreement); Number(ref writer, numbers.AuthorConflict);
                Number(ref writer, numbers.YearTolerance); Number(ref writer, numbers.CoverAgreementDistance); Number(ref writer, numbers.CoverConflictDistance);
                Number(ref writer, numbers.SummaryCorroboration);
                Number(ref writer, numbers.AuthorWeight); Number(ref writer, numbers.YearWeight); Number(ref writer, numbers.CoverWeight); Number(ref writer, numbers.SummaryWeight);
            }
            var reader = new WireReader(MatchingCore.Call(OptionsForOp, "MatchProfiles.OptionsFor", writer.Written));
            var result = Read(ref reader, defaults);
            reader.End();
            return result;
        }
        finally { writer.Dispose(); }
    }

    public static MatchScoringOptions Stricter(MatchScoringOptions first, MatchScoringOptions second)
    {
        var writer = new WireWriter(stackalloc byte[256]);
        try
        {
            Write(ref writer, first); Write(ref writer, second);
            var reader = new WireReader(MatchingCore.Call(OptionsStricterOp, "MatchProfiles.Stricter", writer.Written));
            var result = Read(ref reader, first);
            reader.End();
            return result;
        }
        finally { writer.Dispose(); }
    }

    /// <summary><see cref="MatchProfiles.Combine"/>: null when there are no options.</summary>
    public static MatchScoringOptions? Combine(IReadOnlyList<MatchScoringOptions> options)
    {
        var writer = new WireWriter(stackalloc byte[1024]);
        try
        {
            writer.UInt32((uint)options.Count);
            foreach (var item in options) Write(ref writer, item);
            var reader = new WireReader(MatchingCore.Call(OptionsCombineOp, "MatchProfiles.Combine", writer.Written));
            var found = reader.Bool();
            if (found != options.Count > 0) throw MatchingCore.MalformedReply();
            var result = found ? Read(ref reader, options[0]) : null;
            reader.End();
            return result;
        }
        finally { writer.Dispose(); }
    }

    // ---- duplicate evidence ----

    private static void Author(ref WireWriter writer, string author)
    {
        writer.Bool(author.Length != 0);
        writer.Record(TextMatcher.Facts(author).Record);
    }

    private static void TitleRows(ref WireWriter writer, IReadOnlyList<MergeTitleRow> rows)
    {
        writer.UInt32((uint)rows.Count);
        foreach (var row in rows) { writer.Record(TextMatcher.Facts(row.Title).Record); writer.Text(row.Type); writer.Text(row.Normalized); }
    }

    private static void Descriptions(ref WireWriter writer, IReadOnlyList<string> descriptions)
    {
        writer.UInt32((uint)descriptions.Count);
        foreach (var description in descriptions) writer.Record(TextMatcher.Described(description).Record);
    }

    private static void SourceRow(ref WireWriter writer, in MergeSourceRow row)
    {
        writer.UInt32(unchecked((uint)row.MangaId)); writer.UInt32(unchecked((uint)(row.MangaId >> 32)));
        writer.Text(row.Thumbnail); writer.Text(row.RealUrl); writer.Text(row.MangaUrl);
        writer.Record(TextMatcher.Facts(row.Title).Record);
        Author(ref writer, row.Author);
        writer.Record(TextMatcher.Described(row.Description).Record);
    }

    /// <summary>
    /// The score part of <c>DuplicateEvidence.MergeScore</c> on the rows it read. Throws <see cref="ArgumentException"/>
    /// for text .NET cannot normalize where the C# code threw it.
    /// </summary>
    public static (double Score, string Reason) MergeScore(MergeScoreRows rows)
    {
        foreach (var description in rows.LeftDescriptions.Concat(rows.RightDescriptions))
            if (string.IsNullOrEmpty(description)) throw new InvalidOperationException("A description of a merge score is empty.");
        var writer = new WireWriter(stackalloc byte[4096]);
        try
        {
            Author(ref writer, rows.LeftAuthor); Author(ref writer, rows.RightAuthor);
            TitleRows(ref writer, rows.LeftRows); TitleRows(ref writer, rows.RightRows);
            Descriptions(ref writer, rows.LeftDescriptions); Descriptions(ref writer, rows.RightDescriptions);
            writer.Record(TextMatcher.Described(rows.RightDescriptions.Count > 0 ? rows.RightDescriptions[0] : "").Record);
            writer.UInt32((uint)rows.SameSource.Count);
            foreach (var (left, right) in rows.SameSource) { SourceRow(ref writer, left); SourceRow(ref writer, right); }
            writer.Bool(rows.SharedIdentity is not null);
            var reader = new WireReader(MatchingCore.Call(MergeScoreOp, "DuplicateEvidence.MergeScore", writer.Written));
            var score = reader.Double();
            var identity = reader.Bool();
            var reason = reader.Ascii();
            reader.End();
            if (!identity) return (score, reason);
            // The library says the shared identity decides; its name is text only this side has.
            if (rows.SharedIdentity is not { } shared || reason.Length != 0) throw MatchingCore.MalformedReply();
            return (score, "shared-" + shared.Provider + "-identity:" + shared.Id);
        }
        finally { writer.Dispose(); }
    }

    private static bool ReadBool(ReadOnlySpan<byte> reply)
    {
        var reader = new WireReader(reply);
        var value = reader.Bool();
        reader.End();
        return value;
    }
}

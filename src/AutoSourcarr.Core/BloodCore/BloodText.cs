using AutoSourcarr.Core.Matching;

namespace AutoSourcarr.Core.BloodCore;

/// <summary>
/// What the matching core worked out about one title (blood/autosourcarr_core/facts.blood, <c>Title</c>). The library
/// makes the record once; <see cref="TextMatcher"/> keeps it in its bounded cache and hands it back to the operations
/// that compare titles. A title .NET cannot normalize is <see cref="Invalid"/>: reading anything that needs its
/// normalized form throws <see cref="ArgumentException"/>, as the C# code did.
/// </summary>
internal sealed class TitleFacts
{
    private readonly string _normalized;
    private readonly byte _flags, _color, _media;

    /// <summary>The record as the library wrote it; requests carry these bytes.</summary>
    public byte[] Record { get; }
    public bool Invalid => (_flags & 1) != 0;

    internal TitleFacts(ReadOnlySpan<byte> reply)
    {
        var reader = new WireReader(reply);
        _flags = reader.Byte(); _color = reader.Byte(); _media = reader.Byte();
        _normalized = reader.Ascii();
        _ = reader.Field(); // the edition base, used by the library only
        reader.End();
        if (_color > 2 || _media > 2) throw MatchingCore.MalformedReply();
        Record = reply.ToArray();
    }

    private byte Valid(byte value) => Invalid ? throw MatchingCore.InvalidText() : value;

    /// <summary><see cref="TextMatcher.NormalizeTitle"/>.</summary>
    public string Normalized => Invalid ? throw MatchingCore.InvalidText() : _normalized;
    public bool Meaningful => (Valid(_flags) & 2) != 0;
    public bool SingleWord => (Valid(_flags) & 16) != 0;
    public bool Distinctive => (Valid(_flags) & 32) != 0;
    /// <summary>0 unknown, 1 monochrome, 2 colored.</summary>
    public byte Color => Valid(_color);
    /// <summary>0 unknown, 1 webtoon, 2 manga.</summary>
    public byte Media => Valid(_media);
}

/// <summary>One description: its cleaned text, its normalized form and whether it is a meaningful summary (facts.blood, <c>Description</c>).</summary>
internal sealed class DescriptionFacts
{
    private readonly string _clean, _normalized;
    private readonly byte _flags;

    public byte[] Record { get; }
    public bool Invalid => (_flags & 1) != 0;

    internal DescriptionFacts(ReadOnlySpan<byte> reply)
    {
        var reader = new WireReader(reply);
        _flags = reader.Byte();
        _normalized = reader.Ascii();
        Record = reply[..(reply.Length - reader.Remaining)].ToArray();
        _clean = reader.Text();
        reader.End();
        if (_flags > 3) throw MatchingCore.MalformedReply();
    }

    /// <summary><see cref="TextMatcher.CleanSummary"/>.</summary>
    public string Clean => Invalid ? throw MatchingCore.InvalidText() : _clean;
    /// <summary><see cref="TextMatcher.NormalizeDescription"/>.</summary>
    public string Normalized => Invalid ? throw MatchingCore.InvalidText() : _normalized;
    public bool Meaningful => Invalid ? throw MatchingCore.InvalidText() : (_flags & 2) != 0;
}

/// <summary>
/// The text operations of the matching core (operations 10 – 49, blood/autosourcarr_core/ops_text.blood). Each method
/// writes one request, makes one call and reads one reply; the logic is in the library.
/// </summary>
internal static class BloodText
{
    private const uint TitleFactsOp = 10, MediaBaseTitleOp = 11, ColorBaseTitleOp = 12, EditionBaseTitleOp = 13, DescriptionFactsOp = 14, CreatorFactsOp = 15,
        MatchEvidenceTitleOp = 16, AliasFragmentOp = 17, LooksOp = 18, StripSourceSuffixOp = 19, ExtractAltTitlesOp = 20, TitleSimilarityOp = 21,
        AutomaticTitleSimilarityOp = 22, NameSimilarityOp = 23, BestTitleScoreOp = 24, BestAutomaticTitleScoreOp = 25, DescriptionSimilarityOp = 26,
        BestDescriptionScoreOp = 27, ScoreMatchOp = 28;

    public static TitleFacts Title(string title)
    {
        var writer = new WireWriter(stackalloc byte[512]);
        try
        {
            writer.Text(title);
            return new(MatchingCore.Call(TitleFactsOp, "title facts", writer.Written));
        }
        finally { writer.Dispose(); }
    }

    public static DescriptionFacts Description(string description)
    {
        var writer = new WireWriter(stackalloc byte[1024]);
        try
        {
            writer.Text(description);
            return new(MatchingCore.Call(DescriptionFactsOp, "description facts", writer.Written));
        }
        finally { writer.Dispose(); }
    }

    /// <summary>The prepared names of one creator field (facts.blood, <c>names_of</c>), kept as the library's record.</summary>
    public static byte[] Creators(string field)
    {
        var writer = new WireWriter(stackalloc byte[512]);
        try
        {
            writer.Text(field);
            return MatchingCore.Call(CreatorFactsOp, "creator facts", writer.Written).ToArray();
        }
        finally { writer.Dispose(); }
    }

    private static string TextToText(uint operation, string name, string text)
    {
        var writer = new WireWriter(stackalloc byte[512]);
        try
        {
            writer.Text(text);
            var reader = new WireReader(MatchingCore.Call(operation, name, writer.Written));
            var result = reader.Text();
            reader.End();
            return result;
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

    private static double ReadDouble(ReadOnlySpan<byte> reply)
    {
        var reader = new WireReader(reply);
        var value = reader.Double();
        reader.End();
        return value;
    }

    public static string MediaBaseTitle(string title) => TextToText(MediaBaseTitleOp, "MediaBaseTitle", title);
    public static string ColorBaseTitle(string title) => TextToText(ColorBaseTitleOp, "ColorBaseTitle", title);
    public static string EditionBaseTitle(string title) => TextToText(EditionBaseTitleOp, "EditionBaseTitle", title);

    public static bool IsMatchEvidenceTitle(TitleFacts title, string titleType, bool primary)
    {
        var writer = new WireWriter(stackalloc byte[512]);
        try
        {
            writer.Record(title.Record); writer.Text(titleType); writer.Bool(primary);
            return ReadBool(MatchingCore.Call(MatchEvidenceTitleOp, "IsMatchEvidenceTitle", writer.Written));
        }
        finally { writer.Dispose(); }
    }

    public static bool IsAliasFragment(string text)
    {
        var writer = new WireWriter(stackalloc byte[512]);
        try
        {
            writer.Text(text);
            return ReadBool(MatchingCore.Call(AliasFragmentOp, "IsAliasFragment", writer.Written));
        }
        finally { writer.Dispose(); }
    }

    /// <summary><paramref name="question"/>: 0 LooksEnglish, 1 LooksRomanizedJapanese, 2 LooksPreferredEnglish.</summary>
    public static bool Looks(byte question, string text)
    {
        var writer = new WireWriter(stackalloc byte[512]);
        try
        {
            writer.Byte(question); writer.Text(text);
            return ReadBool(MatchingCore.Call(LooksOp, "Looks", writer.Written));
        }
        finally { writer.Dispose(); }
    }

    public static string StripKnownSourceSuffix(string text, IReadOnlyList<string> sourceNames)
    {
        var writer = new WireWriter(stackalloc byte[1024]);
        try
        {
            writer.Text(text); writer.Texts(sourceNames);
            var reader = new WireReader(MatchingCore.Call(StripSourceSuffixOp, "StripKnownSourceSuffix", writer.Written));
            var result = reader.Text();
            reader.End();
            return result;
        }
        finally { writer.Dispose(); }
    }

    public static string[] ExtractAltTitles(string description)
    {
        var writer = new WireWriter(stackalloc byte[1024]);
        try
        {
            writer.Text(description);
            var reader = new WireReader(MatchingCore.Call(ExtractAltTitlesOp, "ExtractAltTitles", writer.Written));
            var count = reader.UInt32();
            if (count > reader.Remaining / 4) throw MatchingCore.MalformedReply();
            var titles = new string[count];
            for (var i = 0; i < titles.Length; i++) titles[i] = reader.Text();
            reader.End();
            return titles;
        }
        finally { writer.Dispose(); }
    }

    private static double TwoTitles(uint operation, string name, TitleFacts left, TitleFacts right)
    {
        var writer = new WireWriter(stackalloc byte[512]);
        try
        {
            writer.Record(left.Record); writer.Record(right.Record);
            return ReadDouble(MatchingCore.Call(operation, name, writer.Written));
        }
        finally { writer.Dispose(); }
    }

    public static double TitleSimilarity(TitleFacts left, TitleFacts right) => TwoTitles(TitleSimilarityOp, "TitleSimilarity", left, right);
    public static double AutomaticTitleSimilarity(TitleFacts left, TitleFacts right) => TwoTitles(AutomaticTitleSimilarityOp, "AutomaticTitleSimilarity", left, right);
    public static double NameSimilarity(TitleFacts left, TitleFacts right) => TwoTitles(NameSimilarityOp, "NameSimilarity", left, right);

    internal static void Titles(ref WireWriter writer, IReadOnlyList<TitleFacts> titles)
    {
        writer.UInt32((uint)titles.Count);
        foreach (var title in titles) writer.Record(title.Record);
    }

    private static void Descriptions(ref WireWriter writer, IReadOnlyList<DescriptionFacts> descriptions)
    {
        writer.UInt32((uint)descriptions.Count);
        foreach (var description in descriptions) writer.Record(description.Record);
    }

    public static (double Score, int Strong) BestTitleScore(IReadOnlyList<TitleFacts> left, IReadOnlyList<TitleFacts> right)
    {
        var writer = new WireWriter(stackalloc byte[1024]);
        try
        {
            Titles(ref writer, left); Titles(ref writer, right);
            var reader = new WireReader(MatchingCore.Call(BestTitleScoreOp, "BestTitleScore", writer.Written));
            var result = (reader.Double(), reader.Int32());
            reader.End();
            return result;
        }
        finally { writer.Dispose(); }
    }

    /// <summary>The best score and the positions of the two titles in the lists (-1: none).</summary>
    public static (double Score, int Left, int Right) BestAutomaticTitleScore(IReadOnlyList<TitleFacts> left, IReadOnlyList<TitleFacts> right)
    {
        var writer = new WireWriter(stackalloc byte[1024]);
        try
        {
            Titles(ref writer, left); Titles(ref writer, right);
            var reader = new WireReader(MatchingCore.Call(BestAutomaticTitleScoreOp, "BestAutomaticTitleScore", writer.Written));
            var result = (reader.Double(), reader.Int32(), reader.Int32());
            reader.End();
            if (result.Item2 < -1 || result.Item2 >= left.Count || result.Item3 < -1 || result.Item3 >= right.Count || (result.Item2 < 0) != (result.Item3 < 0))
                throw MatchingCore.MalformedReply();
            return result;
        }
        finally { writer.Dispose(); }
    }

    public static double DescriptionSimilarity(DescriptionFacts left, DescriptionFacts right)
    {
        var writer = new WireWriter(stackalloc byte[1024]);
        try
        {
            writer.Record(left.Record); writer.Record(right.Record);
            return ReadDouble(MatchingCore.Call(DescriptionSimilarityOp, "DescriptionSimilarity", writer.Written));
        }
        finally { writer.Dispose(); }
    }

    /// <summary><paramref name="existing"/>: the descriptions that are not empty.</summary>
    public static double BestDescriptionScore(DescriptionFacts candidate, IReadOnlyList<DescriptionFacts> existing)
    {
        var writer = new WireWriter(stackalloc byte[1024]);
        try
        {
            writer.Record(candidate.Record); Descriptions(ref writer, existing);
            return ReadDouble(MatchingCore.Call(BestDescriptionScoreOp, "BestDescriptionScore", writer.Written));
        }
        finally { writer.Dispose(); }
    }

    /// <summary><paramref name="authors"/>: both author texts, given only when neither is empty.</summary>
    public static MatchDecision ScoreMatch(IReadOnlyList<TitleFacts> candidateTitles, IReadOnlyList<TitleFacts> entryTitles, (TitleFacts Candidate, TitleFacts Entry)? authors,
        DescriptionFacts candidateDescription, IReadOnlyList<DescriptionFacts> entryDescriptions)
    {
        var writer = new WireWriter(stackalloc byte[2048]);
        try
        {
            Titles(ref writer, candidateTitles); Titles(ref writer, entryTitles);
            writer.Bool(authors is not null);
            if (authors is { } pair) { writer.Record(pair.Candidate.Record); writer.Record(pair.Entry.Record); }
            writer.Record(candidateDescription.Record); Descriptions(ref writer, entryDescriptions);
            var reader = new WireReader(MatchingCore.Call(ScoreMatchOp, "ScoreMatch", writer.Written));
            double score = reader.Double(), title = reader.Double(), description = reader.Double();
            var reason = reader.Ascii();
            reader.End();
            return new(score, reason, title, description);
        }
        finally { writer.Dispose(); }
    }
}

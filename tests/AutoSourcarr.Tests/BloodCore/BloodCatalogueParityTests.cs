using System.Globalization;
using System.Text;
using System.Text.Json.Nodes;
using AutoSourcarr.Core.BloodCore;
using AutoSourcarr.Core.Catalogue.Chapters;
using AutoSourcarr.Core.Catalogue.Gallery;
using AutoSourcarr.Core.Catalogue.Tags;
using AutoSourcarr.Core.Unicode;
using AutoSourcarr.Tests.BloodCore.Reference;
using static AutoSourcarr.Tests.BloodCore.BloodParity;

namespace AutoSourcarr.Tests.BloodCore;

/// <summary>
/// Exact parity of the catalogue area (operations 200 – 299, Blood piece 4): the app's public methods, answered by the
/// Blood library, against the C# code they replaced (BloodCore/Reference/Catalogue*.cs), on fixture texts and on at
/// least 200,000 generated inputs per function. Text is compared ordinally, numbers by their 64 raw bits, and an
/// exception must be the same exception with the same message (for text .NET cannot normalize: ArgumentException on
/// both sides; the wording of that one differs since piece 2).
/// The four general Unicode helpers (<c>UnicodeCaseFold.Fold</c>, <c>.Truncate</c>, <c>UnicodeText.Trim</c>,
/// <c>UnicodeCodePointComparer.Compare</c>) are C# in the app; the library's own copies of them (operations 202 – 205,
/// used inside the chapter and tag logic) are compared here against those app methods.
/// </summary>
internal static class BloodCatalogueParityTests
{
    // The library's copies of the Unicode helpers, shaped like the app methods they are compared with.
    private static string LibraryFold(string text) => BloodCatalogue.CaseFold(text);
    private static string LibraryTruncate(string text, int runes) => BloodCatalogue.Truncate(text, runes);
    private static string LibraryTrim(string text)
    {
        var (start, end) = BloodCatalogue.RetainedTrim(text);
        return text[start..end];
    }
    // The order of two texts; a missing text (null) is the comparer's own business in C# and never reaches the library.
    private static int LibraryCompare(string? left, string? right) =>
        left is null || right is null ? UnicodeCodePointComparer.Instance.Compare(left, right) : BloodCatalogue.CompareCodePoints(left, right);

    public static void Register(TestSuite suite)
    {
        suite.Add("blood parity: catalogue tables are the generator's and the catalogue operations refuse malformed requests", Tables);
        suite.Add("blood parity: case folding, truncation, trimming, digits and tag normal form for every code point", CodePoints);
        suite.Add("blood parity: case folding, truncation, trimming and code point order on fixture texts and 200,000 generated texts", UnicodeTexts);
        suite.Add("blood parity: chapter labels (digits, parse, resolve, title, display name) on fixture texts and 200,000 generated labels", ChapterLabels);
        suite.Add("blood parity: chapter arithmetic (part numbers, order) is bit-identical on 200,000 generated inputs each", ChapterNumbersParity);
        suite.Add("blood parity: season continuation plans and continued numbers on 200,000 generated chapter lists", Seasons);
        suite.Add("blood parity: tag normal form, tag parsing and canonical keys on fixture texts and 200,000 generated tags", Tags);
        suite.Add("blood parity: tag groups from 200,000 generated tag and review lists", TagGroups);
        suite.Add("blood parity: synonym validation and synonym maps on 200,000 generated lists each", Synonyms);
    }

    private static string Number(long value) => value.ToString("N0", CultureInfo.InvariantCulture);
    private static string Raw(double value) => BitConverter.DoubleToInt64Bits(value).ToString("X16", CultureInfo.InvariantCulture);

    /// <summary>The result of a function as text, or which exception it threw. The library not answering is never an outcome: it fails the test.</summary>
    private static string Outcome(Func<string> function)
    {
        try { return function(); }
        catch (TagSynonymException error) { return "<TagSynonymException: " + error.Message + ">"; }
        catch (KeyNotFoundException error) { return "<KeyNotFoundException: " + error.Message + ">"; }
        catch (NullReferenceException) { return "<NullReferenceException>"; }
        catch (ArgumentException error)
        {
            // Text .NET cannot normalize: .NET's own message in the reference, the library's message in the app.
            return error.Message.StartsWith("This would contradict", StringComparison.Ordinal) || error.Message.StartsWith("An item with the same key", StringComparison.Ordinal)
                ? "<ArgumentException: " + error.Message + ">" : Threw;
        }
    }

    // ---- tables and the boundary of the area ----

    private static readonly uint[] Operations = [200, 202, 203, 204, 205, 209, 210, 211, 212, 213, 214, 215, 216, 217, 220, 221, 222, 223, 224, 225, 226];

    private static void Tables()
    {
        Check.Equal(BloodCatalogueTables.CurrentFingerprint(), BloodCatalogue.Tables());
        foreach (var operation in Operations)
        {
            // One stray byte is never a request of this area: too short for the ones that take something, too long for the others.
            var status = Call(operation, (ref WireWriter writer) => writer.Byte(0xFF), out _, out _);
            Check.True(status == BloodCoreLibrary.BadInput, "Operation " + operation + " answered status " + status + " to a malformed request.");
        }
        foreach (var operation in new uint[] { 201, 206, 207, 208, 218, 219, 227, 250, 299 })
            Check.True(Call(operation, (ref WireWriter _) => { }, out _, out _) == BloodCoreLibrary.UnknownOperation, "Operation " + operation + " must be unknown.");
        // A list that claims more items than the request holds is refused, not read past its end.
        Check.True(Call(216, (ref WireWriter writer) => writer.UInt32(5), out _, out _) == BloodCoreLibrary.BadInput, "A short chapter list must be refused.");
        Check.True(Call(224, (ref WireWriter writer) => writer.UInt32(uint.MaxValue), out _, out _) is BloodCoreLibrary.BadInput or BloodCoreLibrary.Limit, "An impossible count must be refused.");
        var builtIn = TagSynonyms.BuiltIn; var reference = TagSynonymsReference.BuiltIn;
        Check.Equal(reference.Count, builtIn.Count);
        for (var i = 0; i < reference.Count; i++) Check.Equal(reference[i], builtIn[i]);
    }

    // ---- every code point ----

    private static void CodePoints()
    {
        var tally = new Tally("catalogue code points");
        for (var codePoint = 0; codePoint <= 0x10FFFF; codePoint++)
        {
            // A surrogate value is one unit on its own: text .NET strings can hold and JSON from a source can carry.
            var one = codePoint is >= 0xD800 and <= 0xDFFF ? ((char)codePoint).ToString() : char.ConvertFromUtf32(codePoint);
            var inside = "A" + one + "ß";
            tally.Same("Fold", one, UnicodeCaseFold.Fold(one), LibraryFold(one));
            tally.Same("Fold", inside, UnicodeCaseFold.Fold(inside), LibraryFold(inside));
            tally.Same("Truncate", inside, UnicodeCaseFold.Truncate(inside, 2), LibraryTruncate(inside, 2));
            tally.Same("Trim", one, UnicodeText.Trim(one + "x" + one), LibraryTrim(one + "x" + one));
            tally.Same("Compare", one, Sign(UnicodeCodePointComparer.Instance.Compare(one, "\uFF5E")), Sign(LibraryCompare(one, "\uFF5E")));
            tally.Same("Digits", one, ChapterNumbersReference.Digits(inside), BloodCatalogue.ChapterDigits(inside, separators: false));
            tally.Same("RegexText", one, ChapterNumbersReference.RegexText(inside), ChapterNumbers.RegexText(inside));
            tally.Same("Normalize", inside, () => GalleryTagEquivalenceReference.Normalize(inside), () => GalleryTagEquivalence.Normalize(inside));
            // A digit of any script is read as its ASCII digit: "Chapter <digit>".
            var label = "Chapter " + one;
            tally.Same("Parse", label, Parsed(ChapterNumberingReference.Parse(label)), Parsed(ChapterNumbering.Parse(label)));
        }
        tally.Finish("0 to 10FFFF, surrogate values as single units");
        Check.True(tally.Count("Fold") == 2 * 0x110000 && tally.Count("Parse") == 0x110000, "Every code point must be compared.");
    }

    private static string Sign(int value) => value.ToString(CultureInfo.InvariantCulture);

    // ---- Unicode helpers on texts ----

    private static readonly string[] OrderPieces =
        ["a", "b", "", "\uD7FF", "\uD800", "\uDBFF", "\uDC00", "\uDFFF", "\uE000", "\uFF5E", "\uFFFF", "\uD800\uDC00", "\uD83D\uDE00", "\uDBFF\uDFFF", "\uDC00\uD800", "\0", "é", "e\u0301"];

    private static string OrderText(Random random)
    {
        var text = new StringBuilder();
        for (var count = random.Next(0, 6); count > 0; count--) text.Append(OrderPieces[random.Next(OrderPieces.Length)]);
        return text.ToString();
    }

    private static void UnicodeTexts()
    {
        var tally = new Tally("catalogue unicode");
        var corpus = new BloodCorpus(Seed + 41);
        var random = new Random(Seed + 42);
        void Compare(string text)
        {
            tally.Same("Fold", text, UnicodeCaseFold.Fold(text), LibraryFold(text));
            var runes = random.Next(8) switch { 0 => -1, 1 => 0, 2 => int.MaxValue, 3 => int.MinValue, 4 => 200, _ => random.Next(1, 40) };
            tally.Same("Truncate", text + "|" + runes, UnicodeCaseFold.Truncate(text, runes), LibraryTruncate(text, runes));
            var padded = random.Next(3) == 0 ? corpus.CodePoints(1) + text + corpus.CodePoints(1) : text;
            tally.Same("Trim", padded, UnicodeText.Trim(padded), LibraryTrim(padded));
        }
        var fixtures = 0;
        foreach (var text in FixtureTexts()) { fixtures++; Compare(text); }
        string? previous = null;
        for (var i = 0; i < Generated; i++)
        {
            var text = random.Next(5) switch { 0 => corpus.CodePoints(random.Next(0, 12)), 1 => OrderText(random), _ => corpus.Title() };
            Compare(text);
            // Order: unrelated texts, texts that share a start, a text with itself, and the missing text (null).
            var left = random.Next(3) == 0 ? OrderText(random) : text;
            var right = random.Next(6) switch { 0 => left, 1 => left + OrderText(random), 2 => previous, 3 => null, 4 => OrderText(random) + left, _ => OrderText(random) };
            if (random.Next(40) == 0) left = null!;
            tally.Same("Compare", left + "|" + right, Sign(UnicodeCodePointComparer.Instance.Compare(left, right)), Sign(LibraryCompare(left, right)));
            tally.Same("Compare", right + "|" + left, Sign(UnicodeCodePointComparer.Instance.Compare(right, left)), Sign(LibraryCompare(right, left)));
            previous = text;
        }
        tally.Finish(Number(fixtures) + " fixture texts, " + Number(Generated) + " generated texts (seed " + (Seed + 41) + ")");
        tally.RequireEach();
    }

    // ---- chapter labels ----

    private static readonly string[] ChapterWords =
    [
        "chapter", "Chapter", "CHAPTER", "chapitre", "Chap", "capítulo", "CAPÍTULO", "capitulo", "cap", "kapitel", "\u212Aapitel", "episode", "Episode", "épisode", "ÉPISODE",
        "episodio", "ep", "Ep", "EP", "ch", "Ch", "CH", "act", "Act", "stage", "\u017Ftage", "lesson", "round", "bölüm", "BÖLÜM", "chương", "CHƯƠNG", "глава", "ГЛАВА", "Глава",
        "no.", "No.", "nº", "Nº", "n°", "number", "Number", "#", "c", "C", "e", "E", "chapters", "xchapter", "ｃｈａｐｔｅｒ", "chap\u0131ter", "\u0130ch", "extra", "side story",
    ];
    private static readonly string[] WordJoins = ["", "", " ", " ", " ", ".", ". ", " : ", ":", " # ", "#", " - ", "-", "  ", ".:", " . ", "\t", "\u001C", "\u00A0", "\n", " -", "- ", ".#", " .", "\u3000"];
    private static readonly string[] PartWords = ["part", "Part", "PART", "pt", "Pt.", "parte", "partie", "teil", "Teil", "前編", "前篇", "後編", "後篇", "后篇", "parts", "apart"];
    private static readonly string[] VolumeWords = ["volume", "Volume", "VOL", "Vol.", "vol", "tome", "tomo", "band", "v", "V", "volumes", "\u0056ol"];
    private static readonly string[] SeasonMarkers =
        ["S2", "s02", "S3", "Season 3", "season-4", "S.5", "[S2]", "(Season 2)", "S 2", "season2", "S1000", "S0", "Season 0", "s2e5", "S1", "Season 1", "S2:", "\u017F2", "SEASON 12", "S-3", "s_7", "Season  9", "xS2", "S2x"];
    private static readonly string[] CjkForms = ["第{0}話", "第 {0} 话", "{0}話", "{0}화", "제{0}화", "第{0}章", "{0}回", "第{0}集", "第{0}篇", "第{0}節", "第{0}节", "第{0}巻", "{0}卷", "{0}권", "第 {0} 권", "{0} 話", "제 {0}"];
    private static readonly string[] SegmentJoins = [" ", " ", " ", ": ", " - ", "", ", ", " – ", " — ", ".", " | ", ") ", "] ", " [", " (", "\t", "\n", "  ", "\u001D", ":", "-", ","];
    private static readonly string[] PlainTitles = ["The Beginning", "Final", "Extra", "Omake", "a new day", "Side Story", "始まり", "끝", "Prologue", "100 Days", "No. 6", "Part of me", "Vol", "Stage Fright", "epic"];
    private static readonly int[] DigitZeros = [0x30, 0x30, 0x30, 0x30, 0x30, 0x30, 0x660, 0x6F0, 0x966, 0xFF10, 0x1D7CE, 0x1D7EC, 0xE50, 0x1810];

    private static string Digits(Random random, int count)
    {
        var zero = DigitZeros[random.Next(DigitZeros.Length)];
        var text = new StringBuilder();
        for (var i = 0; i < count; i++) text.Append(char.ConvertFromUtf32(zero + random.Next(10)));
        return text.ToString();
    }

    /// <summary>A chapter number as labels write it: mostly short, sometimes with a fraction, a letter, a sign or one digit too many.</summary>
    private static string LabelNumber(Random random)
    {
        var text = new StringBuilder();
        if (random.Next(15) == 0) text.Append(random.Next(3) == 0 ? "−" : "-");
        text.Append(Digits(random, random.Next(12) == 0 ? random.Next(5, 9) : random.Next(1, 4)));
        if (random.Next(4) == 0) text.Append(random.Next(8) == 0 ? "," : ".").Append(Digits(random, random.Next(10) == 0 ? random.Next(5, 9) : random.Next(1, 3)));
        switch (random.Next(14))
        {
            case 0: text.Append((char)('a' + random.Next(8))); break;
            case 1: text.Append((char)('A' + random.Next(8))); break;
            case 2: text.Append("abz"[random.Next(3)]).Append('x'); break;
            case 3: text.Append(random.Next(2) == 0 ? ".5." : ","); break;
            case 4: text.Append('話'); break;
        }
        return text.ToString();
    }

    private static string Label(Random random, BloodCorpus corpus)
    {
        var text = new StringBuilder();
        if (random.Next(12) == 0) text.Append(random.Next(2) == 0 ? "  " : "[");
        for (var count = random.Next(1, 6); count > 0; count--)
        {
            switch (random.Next(11))
            {
                case 0: text.Append(SeasonMarkers[random.Next(SeasonMarkers.Length)]); break;
                case 1: text.Append(VolumeWords[random.Next(VolumeWords.Length)]).Append(WordJoins[random.Next(WordJoins.Length)]).Append(LabelNumber(random)); break;
                case 2: case 3: case 4: text.Append(ChapterWords[random.Next(ChapterWords.Length)]).Append(WordJoins[random.Next(WordJoins.Length)]).Append(LabelNumber(random)); break;
                case 5: text.Append(string.Format(CultureInfo.InvariantCulture, CjkForms[random.Next(CjkForms.Length)], LabelNumber(random))); break;
                case 6: text.Append(PartWords[random.Next(PartWords.Length)]).Append(WordJoins[random.Next(WordJoins.Length)]).Append(random.Next(4) == 0 ? "" : LabelNumber(random)); break;
                case 7: text.Append(PlainTitles[random.Next(PlainTitles.Length)]); break;
                case 8: text.Append(random.Next(3) == 0 ? corpus.Title() : corpus.CodePoints(random.Next(1, 4))); break;
                case 9: text.Append(LabelNumber(random)); break;
                default: text.Append(ChapterWords[random.Next(ChapterWords.Length)]); break;
            }
            if (count > 1) text.Append(SegmentJoins[random.Next(SegmentJoins.Length)]);
        }
        // A surrogate without its partner now and then: labels are never normalized, so they are read, not refused.
        if (random.Next(60) == 0) text.Insert(random.Next(text.Length + 1), (char)random.Next(0xD800, 0xE000));
        if (random.Next(12) == 0) text.Append(random.Next(2) == 0 ? " " : "\n");
        return text.ToString();
    }

    private static string Parsed(ParsedChapterName? parsed) => parsed is null ? "null"
        : Raw(parsed.Number) + "|" + parsed.Part.ToString(CultureInfo.InvariantCulture) + "|" + Raw(parsed.Volume) + "|" + parsed.Season.ToString(CultureInfo.InvariantCulture) + "|" + parsed.Word;

    private static double OwnNumber(Random random, ParsedChapterName? parsed) => random.Next(12) switch
    {
        0 => -1,
        1 or 2 or 3 => parsed?.Number ?? random.Next(0, 50),
        4 => (parsed?.Number ?? 3) + 1e-10,
        5 => parsed is null ? 0 : ChapterNumberingReference.WithPart(parsed.Number, parsed.Part),
        6 => random.Next(0, 300),
        7 => Math.Round(random.NextDouble() * 200, random.Next(0, 7)),
        8 => new[] { double.NaN, double.PositiveInfinity, double.NegativeInfinity, -0.0, 1e17, -5.5, 0.0, double.Epsilon }[random.Next(8)],
        9 => (parsed?.Number ?? 3) + 50,
        _ => random.Next(0, 20) + random.Next(0, 10) / 10.0,
    };

    private static void CompareLabel(Tally tally, Random random, string label, ref long numbered, ref long parts)
    {
        tally.Same("RegexText", label, ChapterNumbersReference.RegexText(label), ChapterNumbers.RegexText(label));
        tally.Same("Digits", label, ChapterNumbersReference.Digits(label), BloodCatalogue.ChapterDigits(label, separators: false));
        var expected = ChapterNumberingReference.Parse(label);
        tally.Same("Parse", label, Parsed(expected), Parsed(ChapterNumbering.Parse(label)));
        if (expected is not null) numbered++;
        if (expected is { Part: > 0 }) parts++;
        tally.Same("Title", label, ChapterNumberingReference.Title(label), ChapterNumbering.Title(label));
        var number = OwnNumber(random, expected);
        tally.Same("Resolve", label + "|" + Raw(number), Raw(ChapterNumberingReference.Resolve(number, label)), Raw(ChapterNumbering.Resolve(number, label)));
        var shown = OwnNumber(random, expected);
        tally.Same("DisplayName", label + "|" + Raw(shown), () => ChapterNumberingReference.DisplayName(shown, label), () => ChapterNumbering.DisplayName(shown, label));
    }

    private static void ChapterLabels()
    {
        var tally = new Tally("chapter labels");
        var corpus = new BloodCorpus(Seed + 43);
        var random = new Random(Seed + 44);
        long numbered = 0, parts = 0; var fixtures = 0;
        foreach (var label in new[] { null, "", " ", "Chapter 10 Part 2", "Part 4 Chapter 10", "S2 Ep. 1", "Vol.3 Ch.12b: Title", "第12話 前編", "Episode -2", "Ch. 10.5", "No. 7", "c12", "v3c12", "#5" })
        {
            tally.Same("Parse", label ?? "<null>", Parsed(ChapterNumberingReference.Parse(label)), Parsed(ChapterNumbering.Parse(label)));
            tally.Same("Title", label ?? "<null>", ChapterNumberingReference.Title(label), ChapterNumbering.Title(label));
            tally.Same("DisplayName", label ?? "<null>", () => ChapterNumberingReference.DisplayName(41, label), () => ChapterNumbering.DisplayName(41, label));
        }
        foreach (var text in FixtureTexts())
        {
            if (text.Length > 600) continue;
            fixtures++;
            CompareLabel(tally, random, text, ref numbered, ref parts);
        }
        for (var i = 0; i < Generated; i++) CompareLabel(tally, random, Label(random, corpus), ref numbered, ref parts);
        tally.Finish(Number(fixtures) + " fixture texts, " + Number(Generated) + " generated labels (seed " + (Seed + 44) + "), " + Number(numbered) + " with a number, " + Number(parts) + " with a part");
        tally.RequireEach();
        Check.True(numbered > 80_000 && parts > 8_000 && numbered < tally.Count("Parse") - 20_000, "The generated labels must be numbered, unnumbered and in parts.");
    }

    // ---- chapter arithmetic ----

    private static double AnyNumber(Random random) => random.Next(14) switch
    {
        0 => BitConverter.Int64BitsToDouble(random.NextInt64()),
        1 => new[] { double.NaN, double.PositiveInfinity, double.NegativeInfinity, -0.0, 0.0, double.Epsilon, double.MaxValue, -1, 1e16, 9999999999999998, 1e15, 4503599627370496 }[random.Next(12)],
        2 => -random.Next(0, 50) - random.NextDouble(),
        3 => random.Next(0, 1_000_000),
        4 => Math.Floor(random.NextDouble() * 1e16),
        5 => Math.Floor(random.NextDouble() * 1e10),
        6 => random.Next(0, 3000) + random.Next(0, 1_000_000) / 1e6,
        7 => Math.Floor(random.NextDouble() * 4e9) * 1e6,
        _ => random.Next(0, 2000),
    };

    private static int AnyPart(Random random) => random.Next(10) switch
    {
        0 => new[] { int.MaxValue, int.MinValue, 0, -1, 9, 10, 18, 19, 100 }[random.Next(9)],
        1 => random.Next(),
        2 => -random.Next(0, 5),
        _ => random.Next(0, 25),
    };

    private static void ChapterNumbersParity()
    {
        var tally = new Tally("chapter arithmetic");
        var random = new Random(Seed + 45);
        long changed = 0;
        for (var i = 0; i < Generated; i++)
        {
            var number = AnyNumber(random); var part = AnyPart(random);
            var expected = ChapterNumberingReference.WithPart(number, part);
            if (Raw(expected) != Raw(number)) changed++;
            tally.Same("WithPart", Raw(number) + "|" + part, Raw(expected), Raw(ChapterNumbering.WithPart(number, part)));
            var left = AnyNumber(random); var right = random.Next(5) == 0 ? left : AnyNumber(random);
            tally.Same("Compare", Raw(left) + "|" + Raw(right), Sign(ChapterNumberingReference.Compare(left, right)), Sign(ChapterNumbering.Compare(left, right)));
        }
        // Every part of every chapter up to 3000: the numbers the catalogue files chapters under.
        for (var chapter = 0; chapter <= 3000; chapter++)
            for (var part = 0; part <= 20; part++)
                tally.Same("WithPart", chapter + "|" + part, Raw(ChapterNumberingReference.WithPart(chapter, part)), Raw(ChapterNumbering.WithPart(chapter, part)));
        tally.Finish(Number(changed) + " generated numbers got a part");
        tally.RequireEach();
        Check.True(changed > 40_000, "The generated numbers must take parts.");
    }

    // ---- seasons ----

    private static readonly string[] SeasonNames = ["Ep. {0}", "Episode {0}", "S1 Ep. {0}", "S2 Ep. {0}", "Season 2 - {0}", "S3 Ep. {0}", "[S3] {0}", "S4 #{0}", "S5 {0}", "Season 7 Ep {0}", "S0 Ep. {0}", "s２ ep {0}", "S999 {0}", "S2", "", "S 3 Chapter {0}"];

    private static string Plan(IReadOnlyDictionary<int, double> offsets) =>
        string.Join(",", offsets.OrderBy(item => item.Key).Select(item => item.Key.ToString(CultureInfo.InvariantCulture) + "=" + Raw(item.Value)));

    private static void Seasons()
    {
        var tally = new Tally("seasons");
        var random = new Random(Seed + 46);
        long continued = 0;
        for (var i = 0; i < Generated; i++)
        {
            var chapters = new List<(double Number, string Name)>();
            // Seasons that start again at 1, seasons that count on, gaps, unnumbered chapters and numbers that are not numbers.
            var seasons = random.Next(1, 5); var next = 1.0;
            for (var season = 0; season < seasons; season++)
            {
                var name = SeasonNames[random.Next(SeasonNames.Length)];
                if (random.Next(3) != 0) next = random.Next(4) == 0 ? random.Next(0, 5) + random.Next(0, 2) / 2.0 : 1;
                for (var count = random.Next(0, 5); count > 0; count--)
                {
                    var number = random.Next(25) switch { 0 => -1, 1 => double.NaN, 2 => double.PositiveInfinity, 3 => -0.0, 4 => next + 0.5, _ => next };
                    chapters.Add((number, random.Next(30) == 0 ? null! : string.Format(CultureInfo.InvariantCulture, name, number)));
                    next += random.Next(6) == 0 ? random.Next(2, 40) : 1;
                }
            }
            if (random.Next(4) == 0) chapters = chapters.OrderBy(_ => random.Next()).ToList();
            var expected = SeasonContinuationReference.Plan(chapters); var actual = SeasonContinuation.Plan(chapters);
            if (expected.Continues) continued++;
            tally.Same("Plan", string.Join(";", chapters.Select(chapter => Raw(chapter.Number) + " " + chapter.Name)), Flag(expected.Continues) + " " + Plan(expected.Offsets), Flag(actual.Continues) + " " + Plan(actual.Offsets));
            var probe = chapters.Count > 0 && random.Next(4) != 0 ? chapters[random.Next(chapters.Count)] : (AnyNumber(random), SeasonNames[random.Next(SeasonNames.Length)]);
            tally.Same("Apply", Raw(probe.Item1) + " " + probe.Item2, Raw(expected.Apply(probe.Item1, probe.Item2)), Raw(actual.Apply(probe.Item1, probe.Item2)));
        }
        tally.Finish(Number(continued) + " lists with a continued season");
        tally.RequireEach();
        Check.True(continued > 30_000 && continued < Generated - 30_000, "The generated lists must hold continued and plain seasons.");
    }

    // ---- tags ----

    private static readonly string[] TagNames =
    [
        "sci fi", "Sci-Fi", "SCIFI", "scifi", "science fiction", "Full Color", "full_colour", "full-color", "full-colour", "colour", "color", "greyscale", "grayscale", "one-shot",
        "oneshot", "one shot", "webtoon", "web comic", "Web_Comic", "long strip", "long-strip", "vertical scroll", "coloured", "black & white", "black-and-white", "monochrome",
        "isekai", "Isekai", "romance", "ＲＯＭＡＮＣＥ", "action", "Straße", "strasse", "ΑΒΓ", "café", "cafe\u0301", "  spaced   out  ", "tab\tbed", "a\u001Cb", "x:y", "a", "b", "c",
        "d", "", " ", "new\nline", "bell\u0007", "İstanbul", "ǅ", "ﬁne", "㍍", "A_B__C", "\u001F", "_", "x\u00A0y", "tag", "full  color", "ONE-SHOT",
    ];
    private static readonly string[] TagNamespaces =
    [
        "tag", "tag", "tag", "tags", "Tag", "TAG", "genre", "genres", "Genre", "category", "type", "artist", "artists", "author", "authors", "group", "groups", "circle",
        "character", "characters", "parody", "parodies", "language", "languages", "misc", "general", "other", "female", "male", "tag ", "ta_g", "série", "a b", "a-b", "Ｔａｇ",
        "abcdefghijklmnopqrstuvwxyz abcd", "abcdefghijklmnopqrstuvwxyz abc", "tag2", "", " ",
    ];

    private static string TagName(Random random, BloodCorpus corpus) => random.Next(14) switch
    {
        0 => corpus.CodePoints(random.Next(1, 5)),
        1 => corpus.Title(),
        2 => new string('x', random.Next(195, 206)) + (random.Next(2) == 0 ? "😀😀😀" : " y z"),
        3 => TagNames[random.Next(TagNames.Length)].ToUpperInvariant(),
        4 => " " + TagNames[random.Next(TagNames.Length)] + "\t",
        _ => TagNames[random.Next(TagNames.Length)],
    };

    private static string TagNamespace(Random random, BloodCorpus corpus) => random.Next(20) switch
    {
        0 => corpus.CodePoints(random.Next(1, 4)),
        1 => new string('n', random.Next(45, 56)),
        _ => TagNamespaces[random.Next(TagNamespaces.Length)],
    };

    private static JsonNode? TagValue(Random random, BloodCorpus corpus)
    {
        var name = TagName(random, corpus);
        switch (random.Next(16))
        {
            case 0: return null;
            case 1: return JsonValue.Create(random.Next(0, 3));
            case 2: return JsonValue.Create(random.Next(2) == 0);
            case 3: return new JsonArray(name);
            case 4: case 5: case 6:
                {
                    var tag = new JsonObject();
                    if (random.Next(8) != 0) tag[random.Next(4) == 0 ? "tag" : "name"] = random.Next(25) == 0 ? JsonValue.Create(7) : name;
                    if (random.Next(15) == 0) tag["tag"] = TagName(random, corpus);
                    if (random.Next(3) != 0) tag["namespace"] = random.Next(30) switch { 0 => JsonValue.Create(5), 1 => JsonValue.Create(true), 2 => null, _ => TagNamespace(random, corpus) };
                    return tag;
                }
            case 7: return name;
            default:
                // The text form: "namespace:name" with what sources put around the colon.
                var colon = new[] { ":", ":", ":", " : ", ": ", " :", "\n:", "::", ":\n", "：" }[random.Next(10)];
                return TagNamespace(random, corpus) + colon + name;
        }
    }

    private static string TagText(JsonObject? tag) => tag is null ? "null" : tag.ToJsonString();

    private static void Tags()
    {
        var tally = new Tally("tags");
        var corpus = new BloodCorpus(Seed + 47);
        var random = new Random(Seed + 48);
        var fixtures = 0; long tags = 0;
        foreach (var text in FixtureTexts())
        {
            fixtures++;
            tally.Same("Normalize", text, () => GalleryTagEquivalenceReference.Normalize(text), () => GalleryTagEquivalence.Normalize(text));
            if (text.Length > 600) continue;
            JsonNode value = text;
            tally.Same("Tag", text, () => TagText(GalleryTagEquivalenceReference.Tag(value)), () => TagText(GalleryTagEquivalence.Tag(value)));
        }
        var mapping = new Dictionary<string, string>(StringComparer.Ordinal)
        {
            ["tag:science fiction"] = "tag:sf", ["tag:isekai"] = "tag:another world", ["tag:sci-fi"] = "tag:sci-fi", ["category:color"] = "tag:color", ["artist:a"] = "artist:b",
        };
        for (var i = 0; i < Generated; i++)
        {
            var name = random.Next(3) == 0 ? TagNamespace(random, corpus) + "_" + TagName(random, corpus) : TagName(random, corpus);
            tally.Same("Normalize", name, () => GalleryTagEquivalenceReference.Normalize(name), () => GalleryTagEquivalence.Normalize(name));
            var value = TagValue(random, corpus);
            var shown = value?.ToJsonString() ?? "null";
            var expected = Outcome(() => TagText(GalleryTagEquivalenceReference.Tag(value)));
            if (expected != "null" && expected != Threw) tags++;
            tally.Same("Tag", shown, expected, Outcome(() => TagText(GalleryTagEquivalence.Tag(value))));
            var list = new[] { value, TagValue(random, corpus), TagValue(random, corpus) };
            var known = random.Next(3) == 0 ? null : mapping;
            tally.Same("CanonicalKeys", string.Join(" ", list.Select(item => item?.ToJsonString() ?? "null")),
                Outcome(() => string.Join("\n", GalleryTagEquivalenceReference.CanonicalKeys(list, known).Order(StringComparer.Ordinal))),
                Outcome(() => string.Join("\n", GalleryTagEquivalence.CanonicalKeys(list, known).Order(StringComparer.Ordinal))));
        }
        tally.Finish(Number(fixtures) + " fixture texts, " + Number(Generated) + " generated tags (seed " + (Seed + 48) + "), " + Number(tags) + " are tags");
        tally.RequireEach();
        Check.True(tags > 100_000 && tally.Threw > 500, "The generated values must hold tags, values that are no tags and text .NET refuses.");
    }

    // ---- tag groups ----

    private static readonly string[] GroupNames = ["sci fi", "Sci-Fi", "scifi", "science fiction", "SF", "colour", "color", "Color", "full color", "full colour", "one-shot", "one shot", "isekai", "a", "b", "c", "x:y", "", "é", "e\u0301", "\uFF5E", "😀"];
    private static readonly string[] GroupNamespaces = ["tag", "tag", "tag", "category", "type", "artist", "a:b", "", "tag:x"];
    private static readonly string[] Decisions = ["same", "same", "same", "different", "different", "skip", "", "Same"];

    private static (JsonObject[] Rows, JsonObject[] Reviews) GroupInput(Random random, BloodCorpus corpus)
    {
        var rows = new JsonObject[random.Next(0, 9)];
        for (var i = 0; i < rows.Length; i++)
        {
            var id = random.Next(60) == 0 ? random.Next(1, rows.Length + 1) : i + 1;
            var name = random.Next(40) == 0 ? corpus.CodePoints(random.Next(1, 4)) : GroupNames[random.Next(GroupNames.Length)];
            rows[i] = new JsonObject { ["id"] = random.Next(50) == 0 ? (long)int.MaxValue * 4 + id : id, ["namespace"] = GroupNamespaces[random.Next(GroupNamespaces.Length)], ["name"] = name };
            if (random.Next(80) == 0) rows[i].Remove("namespace");
        }
        var reviews = new JsonObject[rows.Length == 0 ? random.Next(0, 2) : random.Next(0, 6)];
        for (var i = 0; i < reviews.Length; i++)
        {
            long Id() => random.Next(50) == 0 ? rows.Length + 5 : rows.Length == 0 ? 1 : GalleryJson.Integer(rows[random.Next(rows.Length)]["id"]);
            reviews[i] = new JsonObject { ["left_id"] = Id(), ["right_id"] = Id(), ["decision"] = Decisions[random.Next(Decisions.Length)] };
        }
        return (rows, reviews);
    }

    private static string Pairs(IReadOnlyDictionary<string, string> mapping) => string.Join("\n", mapping.Select(item => item.Key + " → " + item.Value));

    private static void TagGroups()
    {
        var tally = new Tally("tag groups");
        var corpus = new BloodCorpus(Seed + 49);
        var random = new Random(Seed + 50);
        long joined = 0, refused = 0;
        for (var i = 0; i < Generated; i++)
        {
            var (rows, reviews) = GroupInput(random, corpus);
            var strict = random.Next(3) == 0;
            var expected = Outcome(() => Pairs(GalleryTagEquivalenceReference.Mapping(rows, reviews, strict)));
            if (expected.StartsWith('<')) refused++;
            else if (expected.Split('\n').Any(line => line.Length > 0 && line.Split(" → ") is [var key, var group] && key != group)) joined++;
            tally.Same("Mapping", new JsonArray(rows.Select(row => (JsonNode)row.DeepClone()).ToArray()).ToJsonString() + " " + new JsonArray(reviews.Select(row => (JsonNode)row.DeepClone()).ToArray()).ToJsonString() + " " + strict,
                expected, Outcome(() => Pairs(GalleryTagEquivalence.Mapping(rows, reviews, strict))));
        }
        tally.Finish(Number(joined) + " lists with a joined group, " + Number(refused) + " refused (an id twice, an unknown id, a contradiction, text .NET refuses)");
        tally.RequireEach();
        Check.True(joined > 60_000 && refused > 5_000, "The generated lists must hold joined groups and refused lists.");
    }

    // ---- synonyms ----

    private static readonly string[] SynonymNames = ["a", "b", "c", "d", "A", "scifi", "sci-fi", "sci fi", "science fiction", "colour", "color", "full color", "full colour", "", " ", "x_y", "x y", "café", "cafe\u0301", "webtoon", "long strip", "tag", "e:f", "\u0007"];
    private static readonly string[] SynonymNamespaces = ["tag", "tag", "tag", "", "category", "type", "artist", "genres", "Tag", "weird", "language", "authors", "tags", "a:b"];

    private static TagSynonym Synonym(Random random, BloodCorpus corpus)
    {
        string Name() => random.Next(40) == 0 ? corpus.CodePoints(random.Next(1, 4)) : random.Next(60) == 0 ? null! : SynonymNames[random.Next(SynonymNames.Length)];
        return new TagSynonym(random.Next(40) == 0 ? corpus.CodePoints(1) : SynonymNamespaces[random.Next(SynonymNamespaces.Length)], Name(), Name(), random.Next(2) == 0 ? "user" : "anything");
    }

    private static string Listed(IEnumerable<TagSynonym> synonyms) => string.Join("\n", synonyms.Select(item => item.Namespace + "|" + item.From + "|" + item.To + "|" + item.Origin));

    private static void Synonyms()
    {
        var tally = new Tally("synonyms");
        var corpus = new BloodCorpus(Seed + 51);
        var random = new Random(Seed + 52);
        var many = Enumerable.Range(0, TagSynonyms.MaximumUserSynonyms + 1).Select(i => new TagSynonym("tag", "n" + i, "m" + i, "user")).ToArray();
        tally.Same("Validate", "2001 entries", Outcome(() => Listed(TagSynonymsReference.Validate(many))), Outcome(() => Listed(TagSynonyms.Validate(many))));
        tally.Same("Validate", "2000 entries", Outcome(() => Listed(TagSynonymsReference.Validate(many[..^1]))), Outcome(() => Listed(TagSynonyms.Validate(many[..^1]))));
        TagSynonym[] holed = [new("tag", "a", "b", "user"), new(null!, "c", "d", "user"), new("tag", "a", "b", "user")];
        tally.Same("Validate", "an entry without a namespace value", Outcome(() => Listed(TagSynonymsReference.Validate(holed))), Outcome(() => Listed(TagSynonyms.Validate(holed))));
        long valid = 0, loops = 0, maps = 0, mapLoops = 0;
        for (var i = 0; i < Generated; i++)
        {
            var list = Enumerable.Range(0, random.Next(0, 7)).Select(_ => Synonym(random, corpus)).ToArray();
            var expected = Outcome(() => Listed(TagSynonymsReference.Validate(list)));
            if (!expected.StartsWith('<')) valid++; else if (expected.Contains("loop", StringComparison.Ordinal)) loops++;
            tally.Same("Validate", Listed(list), expected, Outcome(() => Listed(TagSynonyms.Validate(list))));

            // A map as the catalogue loads it: the stored entries as they are (not validated again) and the reviewed groups.
            var user = random.Next(3) == 0 && !expected.StartsWith('<') ? TagSynonymsReference.Validate(list).ToArray()
                : list.Where(item => item.Namespace is not null && item.From is not null && item.To is not null).ToArray();
            var reviewed = new Dictionary<string, string>(StringComparer.Ordinal);
            if (random.Next(2) == 0)
            {
                var (rows, reviews) = GroupInput(random, corpus);
                try { foreach (var (member, group) in GalleryTagEquivalenceReference.Mapping(rows, reviews)) reviewed[member] = group; }
                catch (Exception error) when (error is ArgumentException or KeyNotFoundException) { }
            }
            for (var extra = random.Next(0, 3); extra > 0; extra--)
                reviewed[SynonymNamespaces[random.Next(3)] + ":" + SynonymNames[random.Next(SynonymNames.Length)]] = "tag:" + SynonymNames[random.Next(SynonymNames.Length)];
            var shown = Listed(user) + "\n#\n" + Pairs(reviewed);
            TagSynonymMapReference? referenceMap = null; TagSynonymMap? map = null;
            var made = Outcome(() => { referenceMap = new TagSynonymMapReference(user, reviewed); return referenceMap.Revision + "\n" + Pairs(referenceMap.Mapping) + "\n#\n" + Listed(referenceMap.Effective); });
            tally.Same("Map", shown, made, Outcome(() => { map = new TagSynonymMap(user, reviewed); return map.Revision + "\n" + Pairs(map.Mapping) + "\n#\n" + Listed(map.Effective); }));
            if (referenceMap is null || map is null) { mapLoops++; continue; }
            maps++;
            var ns = SynonymNamespaces[random.Next(SynonymNamespaces.Length)]; var name = random.Next(4) == 0 ? TagName(random, corpus) : SynonymNames[random.Next(SynonymNames.Length)];
            tally.Same("Canonical", shown + "\n" + ns + "|" + name, Outcome(() => referenceMap.Canonical(ns, name)), Outcome(() => map.Canonical(ns, name)));
            var value = TagValue(random, corpus);
            tally.Same("CanonicalKey", shown + "\n" + (value?.ToJsonString() ?? "null"), Outcome(() => referenceMap.CanonicalKey(value) ?? "null"), Outcome(() => map.CanonicalKey(value) ?? "null"));
            // Any key at all, known to the map or not, also asked of the library directly (the map answers known keys itself).
            var key = random.Next(3) == 0 && referenceMap.Mapping.Count > 0 ? referenceMap.Mapping.Keys.ElementAt(random.Next(referenceMap.Mapping.Count)) : ns + ":" + name;
            var canonical = referenceMap.CanonicalKey(key);
            tally.Same("CanonicalKey(text)", shown + "\n" + key, canonical, map.CanonicalKey(key));
            tally.Same("CanonicalKey(library)", shown + "\n" + key, canonical, BloodCatalogue.TagCanonicalKey(BloodCatalogue.TagMapRecord(user, reviewed), key) ?? "<loop>");
            var annotate = new[] { new JsonObject { ["namespace"] = ns, ["name"] = name, ["normalized"] = name }, new JsonObject { ["name"] = name } };
            tally.Same("Annotate", shown + "\n" + ns + "|" + name, string.Join("\n", referenceMap.Annotate(annotate).Select(item => item.ToJsonString())), string.Join("\n", map.Annotate(annotate).Select(item => item.ToJsonString())));
            var several = new[] { value, TagValue(random, corpus) };
            tally.Same("CanonicalKeys", shown, Outcome(() => string.Join("\n", referenceMap.CanonicalKeys(several).Order(StringComparer.Ordinal))), Outcome(() => string.Join("\n", map.CanonicalKeys(several).Order(StringComparer.Ordinal))));
        }
        tally.Finish(Number(valid) + " valid lists, " + Number(loops) + " lists with a loop, " + Number(maps) + " maps, " + Number(mapLoops) + " stored lists that loop");
        Check.True(tally.Count("Validate") >= Generated && tally.Count("Map") >= Generated, "Validation and maps must be compared on every generated list.");
        // Loops among stored entries end a map before it can be asked; the questions are asked of every map that exists.
        foreach (var function in new[] { "Canonical", "CanonicalKey", "CanonicalKey(text)", "CanonicalKey(library)", "Annotate", "CanonicalKeys" })
            Check.True(tally.Count(function) >= 150_000, function + " was compared on only " + tally.Count(function) + " maps.");
        Check.True(valid > 30_000 && loops > 300 && mapLoops > 300, "The generated lists must hold valid lists and loops.");
    }
}

using System.Diagnostics;
using System.Globalization;
using System.Text;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using AutoSourcarr.Core.BloodCore;
using AutoSourcarr.Core.Matching;
using AutoSourcarr.Core.Matching.Scoring;
using AutoSourcarr.Tests.Matching;
using Unidecode.NET;

namespace AutoSourcarr.Tests.BloodCore;

/// <summary>
/// The Blood boundary (blood/README.md): its rules, and exact parity of the Blood library with the C# code it may
/// replace. Both implementations run on the same inputs and must give identical output; numbers are compared by their
/// 64 raw bits. Without the library the tests report "SKIP" and pass, unless AUTOSOURCARR_BLOOD_REQUIRED=1.
/// </summary>
public static class BloodParityTests
{
    public const string RequiredVariable = "AUTOSOURCARR_BLOOD_REQUIRED";
    private const int Seed = 20261230;
    private const int GeneratedTitles = 200_000;
    private const int GeneratedPairs = 200_000;

    public static void Register(TestSuite suite)
    {
        suite.Add("blood parity: boundary version, table fingerprint, statuses and limits", Guarded(Boundary));
        suite.Add("blood parity: a trap inside the library is contained and reported, and the process goes on", Guarded(Traps));
        suite.Add("blood parity: Unicode normalization (NFKC) equals .NET for every code point and for random sequences", Guarded(Normalization));
        suite.Add("blood parity: transliteration equals Unidecode.NET for every code point", Guarded(Transliteration));
        suite.Add("blood parity: every matching expression gives the same first match, replacement and split as .NET", Guarded(Expressions));
        suite.Add("blood parity: title functions on fixture texts, labelled pairs and 200,000 generated titles", Guarded(Titles));
        suite.Add("blood parity: summary functions on fixture texts and generated summaries", Guarded(Summaries));
        suite.Add("blood parity: similarity numbers are bit-identical", Guarded(Numbers));
        suite.Add("blood parity: decisions for labelled pairs and 200,000 generated pairs are identical", Guarded(Decisions));
        suite.Add("blood parity: concurrent calls from many threads give the same results", Guarded(Concurrency));
        suite.Add("blood parity: the switch falls back, compares and logs within bounds", Guarded(Switch));
        suite.Add("blood parity: without the library the app runs on C# and says so", MissingLibrary);
    }

    private static Action Guarded(Action test) => () =>
    {
        if (BloodCoreLibrary.Load() is { } problem)
        {
            if (Environment.GetEnvironmentVariable(RequiredVariable) == "1") throw new InvalidOperationException("The Blood library is required here, but " + problem + ".");
            Console.WriteLine("SKIP Blood library not built: " + problem + " (build it with blood/build.sh or blood/build.ps1)");
            return;
        }
        // The C# side of every comparison is the C# implementation alone, whatever mode the run was started with.
        BloodCoreSwitch.Force(BloodCoreMode.CSharp);
        try { test(); }
        finally { BloodCoreSwitch.Force(ForcedByRunner); }
    };

    // ---- direct calls ----

    private static int Call(BloodOperation operation, ReadOnlySpan<byte> request, out byte[] reply, out string? trap)
    {
        var status = BloodCoreLibrary.Call((uint)operation, request, out var span, out trap);
        reply = span.ToArray();
        return status;
    }

    private static byte[] Ok(BloodOperation operation, ReadOnlySpan<byte> request)
    {
        var status = Call(operation, request, out var reply, out var trap);
        if (status != BloodCoreLibrary.Ok) throw new InvalidOperationException(operation + " answered status " + status + " " + trap);
        return reply;
    }

    private static string Text(BloodOperation operation, string input) => Encoding.UTF8.GetString(Ok(operation, Encoding.UTF8.GetBytes(input)));
    private static byte Code(BloodOperation operation, string input) => Ok(operation, Encoding.UTF8.GetBytes(input))[0];

    private static byte[] Fields(params string[] texts)
    {
        var writer = new WireWriter(stackalloc byte[256]);
        try
        {
            foreach (var text in texts) writer.Text(text);
            return writer.Written.ToArray();
        }
        finally { writer.Dispose(); }
    }

    private static double Number(BloodOperation operation, string left, string right) => BitConverter.ToDouble(Ok(operation, Fields(left, right)));

    private static string Shown(string value) =>
        "\"" + string.Concat((value.Length <= 120 ? value : value[..120] + "…").Select(c => c is < ' ' or > '~' ? "\\u" + ((int)c).ToString("X4", CultureInfo.InvariantCulture) : c.ToString())) + "\"";

    private sealed class Tally(string what)
    {
        private readonly List<string> _examples = [];
        public long Compared, Different, Refused;
        public void Same(string function, string input, string expected, string actual)
        {
            Compared++;
            if (string.Equals(expected, actual, StringComparison.Ordinal)) return;
            Different++;
            if (_examples.Count < 12) _examples.Add(function + "(" + Shown(input) + "): C#=" + Shown(expected) + " Blood=" + Shown(actual));
        }
        public void Finish(string detail = "")
        {
            Console.WriteLine("blood parity [" + what + "]: " + Compared.ToString("N0", CultureInfo.InvariantCulture) + " comparisons, " + Different + " different, "
                + Refused.ToString("N0", CultureInfo.InvariantCulture) + " inputs C# refuses or that cannot cross" + (detail.Length > 0 ? "; " + detail : ""));
            if (Different > 0) throw new InvalidOperationException(what + ": " + Different + " of " + Compared + " comparisons differ.\n" + string.Join('\n', _examples));
        }
    }

    private static string Bits(double value) => BloodCoreSwitch.Bits(value);

    // ---- the boundary ----

    private static void Boundary()
    {
        var info = BloodCoreLibrary.Info() ?? throw new InvalidOperationException("The library does not answer the info call.");
        Check.True(info.Version.Length > 0);
        // The library must have been generated from exactly the expressions, classes and tables this C# build has.
        Check.Equal(BloodTableGenerator.Fingerprint(), info.Fingerprint);
        Check.Equal(BloodCoreLibrary.UnknownOperation, Call((BloodOperation)9999, default, out _, out _));
        Check.Equal(BloodCoreLibrary.BadInput, Call(BloodOperation.NormalizeTitle, [0xC3], out _, out _));
        Check.Equal(BloodCoreLibrary.BadInput, Call(BloodOperation.NormalizeTitle, [0xED, 0xA0, 0x80], out _, out _)); // an encoded surrogate
        Check.Equal(BloodCoreLibrary.BadInput, Call(BloodOperation.NormalizeTitle, [0xC0, 0x80], out _, out _)); // overlong
        Check.Equal(BloodCoreLibrary.BadInput, Call(BloodOperation.NormalizeTitle, [0xF4, 0x90, 0x80, 0x80], out _, out _)); // above U+10FFFF
        Check.Equal(BloodCoreLibrary.BadInput, Call(BloodOperation.Score, [1, 2, 3], out _, out _));
        Check.Equal(BloodCoreLibrary.BadInput, Call(BloodOperation.TitleScore, Fields("a", "b", "c"), out _, out _)); // trailing bytes
        Check.Equal(BloodCoreLibrary.BadInput, Call(BloodOperation.RegexFirst, [0xFF, 0xFF, 0, 0, 0, 0, 0, 0], out _, out _)); // no such expression
        Check.Equal(BloodCoreLibrary.Limit, Call(BloodOperation.NormalizeTitle, new byte[BloodCoreLibrary.MaximumRequest + 1], out _, out _));
        // A reply larger than the first buffer: the library says how much it needs and the second call succeeds.
        var longTitle = string.Join(' ', Enumerable.Repeat("long", 5000));
        Check.Equal(TextMatcher.NormalizeTitleCSharp(longTitle), Text(BloodOperation.NormalizeTitle, longTitle));
        // An expression that needs more steps than the library allows is refused, not left running.
        var hostile = new string('-', 60000);
        var status = Call(BloodOperation.RegexFirst, RegexRequest(PatternIndex("SOURCE_SUFFIX_SEPARATOR_RE"), hostile + "|"), out _, out _);
        Check.True(status is BloodCoreLibrary.Limit or BloodCoreLibrary.Ok, "hostile expression input answered status " + status);
        Check.True(!BloodCoreLibrary.CanCross("a\uD800b") && !BloodCoreLibrary.CanCross("\uDC00") && !BloodCoreLibrary.CanCross("x\uFFFE") && !BloodCoreLibrary.CanCross("\uD83D"));
        Check.True(BloodCoreLibrary.CanCross("a\uD83D\uDE00b\uFFFF\uFFFD") && BloodCoreLibrary.CanCross(""));
    }

    private static void Traps()
    {
        foreach (var (kind, name) in new[] { ((byte)1, "bounds_check"), ((byte)2, "integer_overflow"), ((byte)3, "division_by_zero") })
        {
            var status = Call(BloodOperation.TrapProbe, [kind], out var reply, out var trap);
            Check.Equal(BloodCoreLibrary.Trapped, status);
            Check.Equal(0, reply.Length);
            Check.True(trap is not null && trap.Contains(name, StringComparison.Ordinal), "trap text: " + trap);
            // The library keeps working on this thread after a trap.
            Check.Equal("after the trap", Text(BloodOperation.NormalizeTitle, "After the Trap!"));
        }
        Check.Equal(BloodCoreLibrary.Ok, Call(BloodOperation.TrapProbe, [0], out _, out var none));
        Check.True(none is null);
        // Traps on other threads, at the same time as ordinary calls.
        var failures = 0;
        Parallel.For(0, 64, new ParallelOptions { MaxDegreeOfParallelism = 16 }, i =>
        {
            for (var round = 0; round < 200; round++)
            {
                var trapped = Call(BloodOperation.TrapProbe, [(byte)(1 + (i + round) % 3)], out _, out var text) == BloodCoreLibrary.Trapped && text is not null;
                var fine = Text(BloodOperation.NormalizeTitle, "Title " + i) == "title " + i.ToString(CultureInfo.InvariantCulture);
                if (!trapped || !fine) Interlocked.Increment(ref failures);
            }
        });
        Check.Equal(0, failures);
    }

    // ---- building blocks ----

    private static void Normalization()
    {
        var tally = new Tally("NFKC");
        for (var codePoint = 0; codePoint <= 0x10FFFF; codePoint++)
        {
            if (codePoint is >= 0xD800 and <= 0xDFFF) continue;
            var text = char.ConvertFromUtf32(codePoint);
            string expected;
            try { expected = text.Normalize(NormalizationForm.FormKC); }
            catch (ArgumentException) { tally.Refused++; continue; }
            tally.Same("nfkc", text, expected, Text(BloodOperation.Nfkc, text));
        }
        var corpus = new BloodCorpus(Seed + 1);
        for (var i = 0; i < 300_000; i++)
        {
            var text = corpus.CodePoints(1 + i % 9);
            string expected;
            try { expected = text.Normalize(NormalizationForm.FormKC); }
            catch (ArgumentException) { tally.Refused++; continue; }
            tally.Same("nfkc", text, expected, Text(BloodOperation.Nfkc, text));
        }
        tally.Finish("tables: Unicode " + BloodTableGenerator.NormalizationUnicodeVersion);
    }

    private static void Transliteration()
    {
        var tally = new Tally("Unidecode");
        for (var codePoint = 0; codePoint <= 0x10FFFF; codePoint++)
        {
            if (codePoint is >= 0xD800 and <= 0xDFFF or 0xFFFE) continue;
            var text = char.ConvertFromUtf32(codePoint);
            tally.Same("unidecode", text, Unidecoder.Unidecode(text, UnidecodeAlgorithm.Complete, null).ToLowerInvariant(), Text(BloodOperation.AsciiFold, text));
        }
        var corpus = new BloodCorpus(Seed + 2);
        for (var i = 0; i < 100_000; i++)
        {
            var text = corpus.CodePoints(1 + i % 12);
            if (!BloodCoreLibrary.CanCross(text)) { tally.Refused++; continue; }
            tally.Same("unidecode", text, Unidecoder.Unidecode(text, UnidecodeAlgorithm.Complete, null).ToLowerInvariant(), Text(BloodOperation.AsciiFold, text));
        }
        tally.Finish();
    }

    private static int PatternIndex(string name)
    {
        var patterns = BloodTableGenerator.Patterns();
        for (var i = 0; i < patterns.Count; i++) if (patterns[i].Name == name) return i;
        throw new InvalidOperationException("No expression " + name);
    }

    private static byte[] RegexRequest(int pattern, string text, string? replacement = null, bool group = false)
    {
        var writer = new WireWriter(stackalloc byte[256]);
        try
        {
            writer.UInt32((uint)pattern);
            if (replacement is not null) writer.Byte(group ? (byte)1 : (byte)0);
            writer.Text(text);
            if (replacement is not null) writer.Text(replacement);
            return writer.Written.ToArray();
        }
        finally { writer.Dispose(); }
    }

    private static readonly string[] Extra = [" ", "  ", "\n", "(", ")", "[", "]", ":", "-", "*", "**", "<", ">", "/", "!", "?", "~", "（", "）", "【", "】", "'", "’", "&", ".", ",", "|", "–", "—", "•", "_", "x", "a b"];

    private static void Expressions()
    {
        var tally = new Tally("expressions");
        var corpus = new BloodCorpus(Seed + 3);
        var patterns = BloodTableGenerator.Patterns();
        long matches = 0, fewest = long.MaxValue;
        for (var index = 0; index < patterns.Count; index++)
        {
            var (name, regex) = patterns[index];
            var matchedBefore = matches;
            for (var round = 0; round < 4000; round++)
            {
                var text = corpus.NearPattern(regex, Extra);
                if (!BloodCoreLibrary.CanCross(text)) { tally.Refused++; continue; }
                var expected = regex.Match(text);
                var reply = Ok(BloodOperation.RegexFirst, RegexRequest(index, text));
                var reader = new WireReader(reply);
                var found = reader.Byte() == 1;
                string Describe(bool success, int start, int length, int groupStart, int groupLength) =>
                    success ? start + "+" + length + (groupStart >= 0 ? " g" + groupStart + "+" + groupLength : "") : "no match";
                var actual = "no match";
                if (found)
                {
                    int start = reader.Int32(), end = reader.Int32(), groupStart = reader.Int32(), groupEnd = reader.Int32();
                    actual = Describe(true, start, end - start, groupStart, groupEnd - groupStart);
                }
                var group = expected.Success && expected.Groups.Count > 1 && expected.Groups[1].Success ? expected.Groups[1] : null;
                tally.Same(name + ".Match", text, Describe(expected.Success, expected.Index, expected.Length, group?.Index ?? -1, group?.Length ?? 0), actual);
                if (expected.Success) matches++;
                if (round % 4 == 0)
                {
                    tally.Same(name + ".Replace", text, regex.Replace(text, "_"), Encoding.UTF8.GetString(Ok(BloodOperation.RegexReplace, RegexRequest(index, text, "_"))));
                    if (regex.GetGroupNumbers().Length > 1)
                        tally.Same(name + ".Replace$1", text, regex.Replace(text, "$1"), Encoding.UTF8.GetString(Ok(BloodOperation.RegexReplace, RegexRequest(index, text, "", group: true))));
                    else
                    {
                        var split = new WireReader(Ok(BloodOperation.RegexSplit, RegexRequest(index, text)));
                        var parts = new string[split.UInt32()];
                        for (var i = 0; i < parts.Length; i++) parts[i] = split.Text();
                        tally.Same(name + ".Split", text, string.Join('\u0001', regex.Split(text)), string.Join('\u0001', parts));
                    }
                }
            }
            fewest = Math.Min(fewest, matches - matchedBefore);
        }
        tally.Finish(patterns.Count + " expressions, " + matches.ToString("N0", CultureInfo.InvariantCulture) + " of the texts matched (fewest for one expression: " + fewest + ")");
        Check.True(fewest >= 40, "The generated texts must match every expression often enough to exercise it.");
    }

    // ---- the ported functions ----

    private static IReadOnlyList<string> FixtureTexts()
    {
        var root = Path.Combine(AppContext.BaseDirectory, "Fixtures");
        var files = Directory.EnumerateFiles(root, "*.json", SearchOption.AllDirectories).Order(StringComparer.Ordinal).ToList();
        // The owner's private duplicate set is optional input (never required): the environment variable or a local copy.
        if (Environment.GetEnvironmentVariable(DuplicateTestSet.EnvironmentVariable) is { Length: > 0 } own && File.Exists(own)) files.Add(own);
        var texts = BloodCorpus.FixtureTexts(files).ToList();
        if (JsonNode.Parse(MatchScorerTests.KnownPairs)?["pairs"] is JsonArray pairs)
            foreach (var pair in pairs)
                foreach (var side in new[] { pair?["a"], pair?["b"] })
                    foreach (var key in new[] { "titles", "authors" })
                        if (side?[key] is JsonArray values) texts.AddRange(values.Select(value => value!.GetValue<string>()));
        return texts.Distinct(StringComparer.Ordinal).ToArray();
    }

    private static void CompareTitle(Tally tally, string title, ref long variants)
    {
        if (!BloodCoreLibrary.CanCross(title))
        {
            // C# refuses this text (ArgumentException from string.Normalize) unless it is plain ASCII; it never crosses.
            tally.Refused++;
            return;
        }
        var normalized = TextMatcher.NormalizeTitleCSharp(title);
        tally.Same("NormalizeTitle", title, normalized, Text(BloodOperation.NormalizeTitle, title));
        var media = TextMatcher.TitleMediaVariantCSharp(title);
        var color = TextMatcher.TitleColorVariantCSharp(title);
        tally.Same("TitleMediaVariant", title, media, Code(BloodOperation.TitleMediaVariant, title) switch { 1 => "webtoon", 2 => "manga", 0 => "unknown", var other => "code " + other });
        tally.Same("TitleColorVariant", title, color, Code(BloodOperation.TitleColorVariant, title) switch { 1 => "monochrome", 2 => "colored", 0 => "unknown", var other => "code " + other });
        tally.Same("MediaBaseTitle", title, TextMatcher.MediaBaseTitleCSharp(title), Text(BloodOperation.MediaBaseTitle, title));
        tally.Same("ColorBaseTitle", title, TextMatcher.ColorBaseTitleCSharp(title), Text(BloodOperation.ColorBaseTitle, title));
        tally.Same("EditionBaseTitle", title, MatchScorer.EditionBaseTitle(title), Text(BloodOperation.EditionBaseTitle, title));
        if (media != "unknown" || color != "unknown") variants++;
    }

    private static void Titles()
    {
        var tally = new Tally("titles");
        long variants = 0;
        var fixtures = FixtureTexts();
        var fixtureTitles = 0;
        foreach (var text in fixtures)
        {
            if (text.Length > 600) continue;
            fixtureTitles++;
            CompareTitle(tally, text, ref variants);
        }
        var corpus = new BloodCorpus(Seed);
        for (var i = 0; i < GeneratedTitles; i++) CompareTitle(tally, corpus.Title(), ref variants);
        tally.Finish(fixtureTitles.ToString("N0", CultureInfo.InvariantCulture) + " fixture texts, " + GeneratedTitles.ToString("N0", CultureInfo.InvariantCulture)
            + " generated titles (seed " + Seed + "), " + variants.ToString("N0", CultureInfo.InvariantCulture) + " with an edition label");
        Check.True(variants > 10_000);
    }

    private static void Summaries()
    {
        var tally = new Tally("summaries");
        long kept = 0, meaningful = 0;
        void Compare(string text)
        {
            if (!BloodCoreLibrary.CanCross(text)) { tally.Refused++; return; }
            var clean = TextMatcher.CleanSummaryCore(text);
            tally.Same("CleanSummary", text, clean, Text(BloodOperation.CleanSummary, text));
            tally.Same("NormalizeDescription", text, TextMatcher.NormalizeDescriptionCSharp(text), Text(BloodOperation.NormalizeDescription, text));
            var isMeaningful = TextMatcher.IsMeaningfulSummaryCSharp(text);
            tally.Same("IsMeaningfulSummary", text, isMeaningful ? "1" : "0", Code(BloodOperation.IsMeaningfulSummary, text).ToString(CultureInfo.InvariantCulture));
            if (clean.Length > 0) kept++;
            if (isMeaningful) meaningful++;
        }
        var fixtures = FixtureTexts().Where(text => text.Length is >= 20 and <= 6000).ToArray();
        // Every fixture text with white space is a possible description; at most 40,000 of them, evenly spread.
        var step = Math.Max(1, fixtures.Length / 40_000);
        var used = 0;
        for (var i = 0; i < fixtures.Length; i += step) { Compare(fixtures[i]); used++; }
        var corpus = new BloodCorpus(Seed + 4);
        const int generated = 40_000;
        for (var i = 0; i < generated; i++) Compare(corpus.Summary());
        tally.Finish(used.ToString("N0", CultureInfo.InvariantCulture) + " fixture texts, " + generated.ToString("N0", CultureInfo.InvariantCulture) + " generated summaries, "
            + kept.ToString("N0", CultureInfo.InvariantCulture) + " kept text, " + meaningful.ToString("N0", CultureInfo.InvariantCulture) + " meaningful");
        Check.True(meaningful > 5_000);
    }

    private static void Numbers()
    {
        var tally = new Tally("numbers");
        var corpus = new BloodCorpus(Seed + 5);
        for (var i = 0; i < 100_000; i++)
        {
            var left = corpus.Ascii(9);
            var right = i % 3 == 0 ? corpus.Variant(left) : corpus.Ascii(9);
            if (!left.All(char.IsAscii) || !right.All(char.IsAscii)) continue;
            tally.Same("IndelSimilarity.Ratio", left + "|" + right, Bits(IndelSimilarity.Ratio(left, right)), Bits(Number(BloodOperation.IndelRatio, left, right)));
            tally.Same("IndelSimilarity.TokenSet", left + "|" + right, Bits(IndelSimilarity.TokenSet(left, right)), Bits(Number(BloodOperation.TokenSet, left, right)));
        }
        // Long texts: more than one 64-bit word in the bit-parallel state.
        for (var i = 0; i < 2_000; i++)
        {
            var left = corpus.Ascii(120);
            var right = corpus.Variant(left).ToLowerInvariant();
            if (!left.All(char.IsAscii) || !right.All(char.IsAscii)) continue;
            tally.Same("IndelSimilarity.Ratio", left + "|" + right, Bits(IndelSimilarity.Ratio(left, right)), Bits(Number(BloodOperation.IndelRatio, left, right)));
        }
        var titles = Enumerable.Range(0, 20_000).Select(_ => corpus.Title()).Where(title => BloodCoreLibrary.CanCross(title)).ToArray();
        long positive = 0;
        for (var i = 0; i < 100_000; i++)
        {
            var left = titles[i % titles.Length];
            var right = i % 4 == 0 ? titles[(i * 7 + 3) % titles.Length] : corpus.Variant(left);
            if (!BloodCoreLibrary.CanCross(right)) { tally.Refused++; continue; }
            var expected = MatchScorer.TitleScoreCSharp(left, right);
            if (expected > 0) positive++;
            tally.Same("TitleScore", left + "|" + right, Bits(expected), Bits(Number(BloodOperation.TitleScore, left, right)));
        }
        var summaries = Enumerable.Range(0, 3_000).Select(_ => corpus.Summary()).Where(text => BloodCoreLibrary.CanCross(text)).ToArray();
        long similar = 0;
        for (var i = 0; i < 20_000; i++)
        {
            var left = summaries[i % summaries.Length];
            var right = i % 3 == 0 ? summaries[(i * 5 + 1) % summaries.Length] : left + " " + corpus.Ascii(1 + i % 12);
            var expected = TextMatcher.DescriptionSimilarity(left, right);
            if (expected > 0) similar++;
            tally.Same("DescriptionSimilarity", left + "|" + right, Bits(expected), Bits(Number(BloodOperation.DescriptionSimilarity, left, right)));
        }
        tally.Finish(positive.ToString("N0", CultureInfo.InvariantCulture) + " title scores above 0, " + similar.ToString("N0", CultureInfo.InvariantCulture) + " description similarities above 0");
        Check.True(positive > 20_000 && similar > 2_000);
    }

    private static void Decisions()
    {
        var tally = new Tally("decisions");
        long automatic = 0, floorPassed = 0, blocked = 0;
        var kinds = new SortedDictionary<string, long>(StringComparer.Ordinal);
        void Compare(MatchCandidate left, MatchCandidate right, MatchScoringOptions? options)
        {
            ScoredMatchDecision expected;
            try { expected = MatchScorer.ScoreCSharp(left, right, options); }
            catch (ArgumentException)
            {
                // C# refuses text with a surrogate that has no partner or with U+FFFE; the switch then lets C# answer (and throw).
                tally.Refused++;
                return;
            }
            var status = BloodScorer.TryScore(left, right, options, out var actual, out var trap);
            if (status == BloodCoreLibrary.BadInput) { tally.Refused++; return; }
            if (status != BloodCoreLibrary.Ok || actual is null) throw new InvalidOperationException("Score answered status " + status + " " + trap);
            var difference = BloodScorer.Difference(expected, actual);
            var input = string.Join(" | ", left.Titles) + " <> " + string.Join(" | ", right.Titles);
            tally.Same("Score", input, difference?.Expected ?? "", difference?.Actual ?? "");
            tally.Same("Score.Reason", input, expected.Reason, actual.Reason);
            tally.Same("Score.ToJson", input, expected.ToJson().ToJsonString(), actual.ToJson().ToJsonString());
            if (expected.AutomaticMatch) automatic++;
            if (expected.FloorPassed) floorPassed++;
            if (expected.Blockers.Count > 0) blocked++;
            foreach (var item in expected.Blockers) kinds[item.Kind] = kinds.GetValueOrDefault(item.Kind) + 1;
            foreach (var item in expected.Evidence) kinds["+" + item.Kind] = kinds.GetValueOrDefault("+" + item.Kind) + 1;
        }

        // The labelled pairs of the scorer tests, the synthetic duplicate set and, when present, the owner's own set.
        var labelled = 0;
        var sets = new List<JsonNode?> { JsonNode.Parse(MatchScorerTests.KnownPairs), JsonNode.Parse(File.ReadAllText(DuplicateTestSet.SyntheticPath)) };
        foreach (var path in new[] { Environment.GetEnvironmentVariable(DuplicateTestSet.EnvironmentVariable), DuplicateTestSet.UserPath })
            if (path is { Length: > 0 } && File.Exists(path)) { sets.Add(JsonNode.Parse(File.ReadAllText(path))); break; }
        foreach (var set in sets)
            foreach (var pair in set?["pairs"] as JsonArray ?? [])
            {
                if (pair?["a"] is not JsonObject a || pair["b"] is not JsonObject b) continue;
                Compare(MatchCandidate.FromJson(a), MatchCandidate.FromJson(b), null);
                Compare(MatchCandidate.FromJson(b), MatchCandidate.FromJson(a), new MatchScoringOptions { AlwaysRequireIdentityEvidence = true, RequiredAuthor = .9, RequiredSummary = .5 });
                labelled++;
            }

        var corpus = new BloodCorpus(Seed + 6);
        var titles = Enumerable.Range(0, 30_000).Select(_ => corpus.Title()).Where(title => title.Length < 300).ToArray();
        var summaries = Enumerable.Range(0, 4_000).Select(_ => corpus.Summary()).ToArray();
        for (var i = 0; i < GeneratedPairs; i++)
        {
            var (left, right) = corpus.Pair(titles, summaries);
            Compare(left, right, corpus.Options());
        }
        tally.Finish(labelled.ToString("N0", CultureInfo.InvariantCulture) + " labelled pairs (both directions), " + GeneratedPairs.ToString("N0", CultureInfo.InvariantCulture)
            + " generated pairs (seed " + (Seed + 6) + "); automatic matches " + automatic.ToString("N0", CultureInfo.InvariantCulture) + ", floor passed "
            + floorPassed.ToString("N0", CultureInfo.InvariantCulture) + ", blocked " + blocked.ToString("N0", CultureInfo.InvariantCulture) + "; "
            + string.Join(", ", kinds.Select(kind => kind.Key + " " + kind.Value.ToString(CultureInfo.InvariantCulture))));
        // The generated pairs must reach every kind of blocker and evidence the scorer knows.
        foreach (var kind in new[] { "edition-colour", "edition-media", "edition-animated", "author", "author-required", "year", "cover", "summary-required", "identity-evidence", "+title", "+author", "+year", "+cover", "+summary" })
            Check.True(kinds.GetValueOrDefault(kind) > 50, "The generated pairs reach '" + kind + "' only " + kinds.GetValueOrDefault(kind) + " times.");
        Check.True(automatic > 500 && floorPassed > 2_000);
    }

    private static void Concurrency()
    {
        var corpus = new BloodCorpus(Seed + 7);
        var titles = Enumerable.Range(0, 4_000).Select(_ => corpus.Title()).Where(title => title.Length < 300 && BloodCoreLibrary.CanCross(title)).ToArray();
        var summaries = Enumerable.Range(0, 500).Select(_ => corpus.Summary()).ToArray();
        var normalized = titles.Select(TextMatcher.NormalizeTitleCSharp).ToArray();
        var pairs = Enumerable.Range(0, 2_000).Select(_ => corpus.Pair(titles, summaries)).ToArray();
        // Expected answers, worked out on one thread: the C# decision, or null where C# refuses the text or the pair
        // cannot cross the boundary (TryScore then answers BadInput on every thread; that is a refusal, not a difference).
        var cannotCross = new List<int>();
        var decisions = pairs.Select(pair =>
        {
            try
            {
                var expected = MatchScorer.ScoreCSharp(pair.Left, pair.Right, null);
                if (BloodScorer.TryScore(pair.Left, pair.Right, null, out _, out _) != BloodCoreLibrary.BadInput) return expected;
                cannotCross.Add(Array.IndexOf(pairs, pair));
                return null;
            }
            catch (ArgumentException) { return null; }
        }).ToArray();
        var refused = decisions.Count(decision => decision is null);
        long wrongTitle = 0, wrongStatus = 0, wrongDecision = 0, wrongAgain = 0, calls = 0;
        var threads = Math.Max(8, Environment.ProcessorCount);

        bool TitleRight(int i) => Text(BloodOperation.NormalizeTitle, titles[i]) == normalized[i];
        // 0 right, 1 another status than Ok, 2 another decision.
        int DecisionWrong(int i)
        {
            var status = BloodScorer.TryScore(pairs[i].Left, pairs[i].Right, null, out var actual, out _);
            return status != BloodCoreLibrary.Ok || actual is null ? 1 : BloodScorer.Difference(decisions[i]!, actual) is null ? 0 : 2;
        }
        void Run(bool withTitles, bool withDecisions)
        {
            var workers = Enumerable.Range(0, threads).Select(worker => new Thread(() =>
            {
                for (var round = 0; round < 3; round++)
                {
                    for (var i = worker; withTitles && i < titles.Length; i++)
                    {
                        Interlocked.Increment(ref calls);
                        if (TitleRight(i)) continue;
                        Interlocked.Increment(ref wrongTitle);
                        if (!TitleRight(i)) Interlocked.Increment(ref wrongAgain);
                    }
                    for (var i = worker % 7; withDecisions && i < pairs.Length; i++)
                    {
                        if (decisions[i] is null) continue;
                        Interlocked.Increment(ref calls);
                        var wrong = DecisionWrong(i);
                        if (wrong == 0) continue;
                        Interlocked.Increment(ref wrong == 1 ? ref wrongStatus : ref wrongDecision);
                        if (DecisionWrong(i) != 0) Interlocked.Increment(ref wrongAgain);
                    }
                }
            })).ToArray();
            foreach (var worker in workers) worker.Start();
            foreach (var worker in workers) worker.Join();
        }

        var watch = Stopwatch.StartNew();
        Run(withTitles: true, withDecisions: false);
        Run(withTitles: false, withDecisions: true);
        Run(withTitles: true, withDecisions: true);
        // Thread-pool use as the app does it, and short-lived threads coming and going.
        Parallel.For(0, 20_000, i => { Interlocked.Increment(ref calls); if (!TitleRight(i % titles.Length)) Interlocked.Increment(ref wrongTitle); });
        for (var i = 0; i < 300; i++)
        {
            var index = i;
            var thread = new Thread(() => { Interlocked.Increment(ref calls); if (!TitleRight(index)) Interlocked.Increment(ref wrongTitle); });
            thread.Start(); thread.Join();
        }
        Console.WriteLine("blood parity [concurrency]: " + threads + " threads, " + calls.ToString("N0", CultureInfo.InvariantCulture) + " calls in "
            + watch.ElapsedMilliseconds.ToString("N0", CultureInfo.InvariantCulture) + " ms; wrong titles " + wrongTitle + ", wrong statuses " + wrongStatus
            + ", wrong decisions " + wrongDecision + ", still wrong when asked again " + wrongAgain + "; " + refused + " of " + pairs.Length + " pairs left out (C# refuses them or they cannot cross; C# answers but the text cannot cross: pairs "
            + string.Join(", ", cannotCross) + ")");
        Check.Equal(0L, wrongTitle + wrongStatus + wrongDecision);
    }

    // ---- the switch ----

    private static void Switch()
    {
        var lines = new List<string>();
        try
        {
            BloodCoreSwitch.SetLog(line => { lock (lines) lines.Add(line); });
            BloodCoreSwitch.Force(BloodCoreMode.Blood);
            Check.Equal(BloodCoreMode.Blood, BloodCoreSwitch.Active);
            var before = BloodCoreSwitch.Status();
            Check.Equal("spy x family", TextMatcher.NormalizeTitle("SPY x FAMILY!"));
            Check.Equal("colored", TextMatcher.TitleColorVariant("One Piece (Full Color)"));
            Check.Equal("webtoon", TextMatcher.TitleMediaVariant("Solo Leveling [Webtoon]"));
            Check.Equal("One Piece", TextMatcher.ColorBaseTitle("One Piece (Full Color)"));
            Check.True(MatchScorer.Score(new() { Titles = ["Attack on Titan"], Year = 2009 }, new() { Titles = ["ATTACK ON TITAN"], Year = 2009 }).AutomaticMatch);
            var afterCalls = BloodCoreSwitch.Status();
            Check.True(afterCalls.BloodCalls - before.BloodCalls >= 5 && afterCalls.Fallbacks == before.Fallbacks && afterCalls.Mismatches == before.Mismatches,
                "calls " + (afterCalls.BloodCalls - before.BloodCalls) + ", fallbacks " + (afterCalls.Fallbacks - before.Fallbacks));
            // Text C# refuses is answered by C#: the same exception as without the library.
            Check.Throws<ArgumentException>(() => TextMatcher.NormalizeTitle("broken \uD83D title"));
            Check.Throws<ArgumentException>(() => TextMatcher.NormalizeTitle("marker \uFFFE"));
            Check.Throws<ArgumentException>(() => MatchScorer.Score(new() { Titles = ["broken \uDE00 title"] }, new() { Titles = ["other"] }));
            // Three calls were answered by C#. The third one's C# code asks for NormalizeTitle of the same broken text, which
            // cannot cross either: that is part of the same answer and is not counted a second time.
            Check.Equal(3L, BloodCoreSwitch.Status().Fallbacks - before.Fallbacks);
            Check.Throws<ArgumentNullException>(() => MatchScorer.Score(null!, new()));

            BloodCoreSwitch.Force(BloodCoreMode.Compare);
            Check.Equal(BloodCoreMode.Compare, BloodCoreSwitch.Active);
            Check.Equal("wanpanman", TextMatcher.NormalizeTitle("ワンパンマン"));
            Check.True(TextMatcher.IsMeaningfulSummary("A long enough summary about a hero who fights monsters every single day of the week and wins."));
            Check.True(!MatchScorer.Score(new() { Titles = ["One Piece"] }, new() { Titles = ["One Piece (Colored)"] }).AutomaticMatch);
            var compared = BloodCoreSwitch.Status();
            Check.True(compared.BloodCalls - afterCalls.BloodCalls >= 3 && compared.Mismatches == before.Mismatches,
                "compare mode: calls " + (compared.BloodCalls - afterCalls.BloodCalls) + ", differences " + (compared.Mismatches - before.Mismatches));
            // Differences are counted without limit and logged with the input's hash and both results, at most MaximumLogLines lines.
            lock (lines) lines.Clear();
            var real = BloodCoreSwitch.SnapshotCounters();
            BloodCoreSwitch.RestoreCounters([0, 0, 0, 0, 0], logBudgetOnly: true);
            for (var i = 0; i < BloodCoreSwitch.MaximumLogLines + 60; i++) BloodCoreSwitch.Mismatch(BloodOperation.NormalizeTitle, "input " + i, "expected", "actual");
            Check.Equal((long)BloodCoreSwitch.MaximumLogLines + 60, BloodCoreSwitch.Status().Mismatches - compared.Mismatches);
            lock (lines)
            {
                Check.True(lines.Count <= BloodCoreSwitch.MaximumLogLines, lines.Count + " lines logged");
                Check.True(lines[0].Contains("sha256:", StringComparison.Ordinal) && lines[0].Contains("C#=\"expected\"", StringComparison.Ordinal) && lines[0].Contains("Blood=\"actual\"", StringComparison.Ordinal), lines[0]);
                Check.True(!lines[0].Contains("input 0", StringComparison.Ordinal), "the input itself is not logged");
            }
            // The provoked differences are not differences of this run.
            BloodCoreSwitch.RestoreCounters(real);
            Check.Equal(BloodCoreMode.Blood, BloodCoreSwitch.Parse(" Blood "));
            Check.Equal(BloodCoreMode.CSharp, BloodCoreSwitch.Parse("anything else"));
        }
        finally
        {
            BloodCoreSwitch.SetLog(null);
            BloodCoreSwitch.Force(ForcedByRunner);
        }
    }

    /// <summary>The mode the test run was started with (<c>--blood-core</c>); tests that change the mode put it back.</summary>
    internal static BloodCoreMode? ForcedByRunner { get; set; }

    private static void MissingLibrary()
    {
        using var temp = new Sandbox();
        var start = new ProcessStartInfo(Environment.ProcessPath!) { WorkingDirectory = temp.Path, UseShellExecute = false, CreateNoWindow = true, RedirectStandardOutput = true, RedirectStandardError = true };
        start.ArgumentList.Add("exec"); start.ArgumentList.Add("--runtimeconfig");
        start.ArgumentList.Add(Path.Combine(AppContext.BaseDirectory, "AutoSourcarr.Tests.runtimeconfig.json"));
        start.ArgumentList.Add(typeof(BloodParityTests).Assembly.Location);
        start.ArgumentList.Add("--blood-missing-probe");
        start.Environment[BloodCoreLibrary.LibraryPathVariable] = Path.Combine(temp.Path, "no-such-library");
        using var child = Process.Start(start) ?? throw new InvalidOperationException("The probe did not start.");
        var output = child.StandardOutput.ReadToEnd() + child.StandardError.ReadToEnd();
        child.WaitForExit();
        Check.True(child.ExitCode == 0, "probe exit " + child.ExitCode + ": " + output);
    }

    /// <summary>Child process of <see cref="MissingLibrary"/>: the library path points nowhere.</summary>
    public static int MissingLibraryProbe()
    {
        var lines = new List<string>();
        BloodCoreSwitch.SetLog(lines.Add);
        foreach (var mode in new[] { "blood", "compare" })
        {
            BloodCoreSwitch.Configure(mode);
            var status = BloodCoreSwitch.Status();
            if (BloodCoreSwitch.Active != BloodCoreMode.CSharp || status.Requested != mode || status.Active != "csharp" || status.LibraryLoaded) return 3;
            if (!status.Message.Contains("not installed", StringComparison.Ordinal)) return 4;
            if (TextMatcher.NormalizeTitle("SPY×FAMILY") != "spyxfamily") return 5;
            if (!MatchScorer.Score(new() { Titles = ["Attack on Titan"], Year = 2009 }, new() { Titles = ["ATTACK ON TITAN"], Year = 2009 }).AutomaticMatch) return 6;
        }
        // Said once per configuration, not per call.
        return lines.Count == 2 && lines.All(line => line.Contains("not installed", StringComparison.Ordinal)) ? 0 : 7;
    }

    // ---- measurements (tool mode --blood-measure) ----

    public static int Measure(TextWriter output)
    {
        if (BloodCoreLibrary.Load() is { } problem) { output.WriteLine("Blood library not available: " + problem); return 2; }
        BloodCoreSwitch.Force(BloodCoreMode.CSharp);
        var corpus = new BloodCorpus(Seed + 8);
        var titles = Enumerable.Range(0, 6_000).Select(_ => corpus.Title()).Where(title => title.Length is > 0 and < 120 && BloodCoreLibrary.CanCross(title)).Take(2_000).ToArray();
        var summaries = Enumerable.Range(0, 400).Select(_ => corpus.Summary()).ToArray();
        var pairs = Enumerable.Range(0, 4_000).Select(_ => corpus.Pair(titles, summaries))
            .Where(pair => { try { MatchScorer.ScoreCSharp(pair.Left, pair.Right, null); return BloodScorer.TryScore(pair.Left, pair.Right, null, out _, out _) == BloodCoreLibrary.Ok; } catch (ArgumentException) { return false; } })
            .Take(2_000).ToArray();
        var plainPairs = pairs.Select(pair => (Left: pair.Left with { Description = "" }, Right: pair.Right with { Description = "" })).ToArray();
        output.WriteLine($"inputs: {titles.Length} titles (average {titles.Average(title => title.Length):F1} UTF-16 units), {pairs.Length} candidate pairs "
            + $"(average {pairs.Average(pair => pair.Left.Titles.Count + pair.Right.Titles.Count):F1} titles per pair, {pairs.Count(pair => pair.Left.Description.Length > 0 && pair.Right.Description.Length > 0)} with two summaries)");

        static double Nanoseconds(int rounds, int perRound, Action round)
        {
            round(); // warm-up
            var best = double.MaxValue;
            for (var i = 0; i < rounds; i++)
            {
                var watch = Stopwatch.StartNew();
                round();
                best = Math.Min(best, watch.Elapsed.TotalNanoseconds / perRound);
            }
            return best;
        }

        long sink = 0;
        var infoRequest = Array.Empty<byte>();
        output.WriteLine($"empty call through the boundary (info):       {Nanoseconds(5, 200_000, () => { for (var i = 0; i < 200_000; i++) sink += BloodCoreLibrary.Call(1, infoRequest, out _, out _); }),10:F0} ns");
        output.WriteLine($"NormalizeTitle, C# (no cache):                {Nanoseconds(7, titles.Length, () => { foreach (var title in titles) sink += TextMatcher.NormalizeTitleCSharp(title).Length; }),10:F0} ns per call");
        BloodCoreSwitch.Force(BloodCoreMode.Blood);
        output.WriteLine($"NormalizeTitle, Blood incl. boundary (no cache):{Nanoseconds(7, titles.Length, () => { foreach (var title in titles) sink += BloodCoreSwitch.Text(BloodOperation.NormalizeTitle, title, TextMatcher.NormalizeTitleCSharp).Length; }),8:F0} ns per call");
        BloodCoreSwitch.Force(BloodCoreMode.CSharp);
        output.WriteLine($"Score, C#, caches warm (as the app runs):     {Nanoseconds(7, pairs.Length, () => { foreach (var pair in pairs) sink += MatchScorer.ScoreCSharp(pair.Left, pair.Right, null).Evidence.Count; }),10:F0} ns per call");
        output.WriteLine($"Score, C#, caches emptied before every call:  {Nanoseconds(3, pairs.Length, () => { foreach (var pair in pairs) { TextMatcher.ClearCaches(); sink += MatchScorer.ScoreCSharp(pair.Left, pair.Right, null).Evidence.Count; } }),10:F0} ns per call");
        output.WriteLine($"Score, Blood incl. boundary (has no cache):   {Nanoseconds(7, pairs.Length, () => { foreach (var pair in pairs) { BloodScorer.TryScore(pair.Left, pair.Right, null, out var decision, out _); sink += decision!.Evidence.Count; } }),10:F0} ns per call");
        output.WriteLine($"Score without summaries, C#, caches warm:     {Nanoseconds(7, pairs.Length, () => { foreach (var pair in plainPairs) sink += MatchScorer.ScoreCSharp(pair.Left, pair.Right, null).Evidence.Count; }),10:F0} ns per call");
        output.WriteLine($"Score without summaries, C#, caches emptied:  {Nanoseconds(3, pairs.Length, () => { foreach (var pair in plainPairs) { TextMatcher.ClearCaches(); sink += MatchScorer.ScoreCSharp(pair.Left, pair.Right, null).Evidence.Count; } }),10:F0} ns per call");
        output.WriteLine($"Score without summaries, Blood incl. boundary:{Nanoseconds(7, pairs.Length, () => { foreach (var pair in plainPairs) { BloodScorer.TryScore(pair.Left, pair.Right, null, out var decision, out _); sink += decision!.Evidence.Count; } }),10:F0} ns per call");

        // Memory over 1,000,000 calls: working set and managed heap, sampled every 100,000 calls.
        static string Memory()
        {
            using var process = Process.GetCurrentProcess();
            process.Refresh();
            return $"working set {process.WorkingSet64 / 1048576.0,7:F1} MiB, private {process.PrivateMemorySize64 / 1048576.0,7:F1} MiB, managed {GC.GetTotalMemory(true) / 1048576.0,6:F1} MiB";
        }
        output.WriteLine("memory before the loop:        " + Memory());
        for (var block = 1; block <= 10; block++)
        {
            for (var i = 0; i < 90_000; i++) sink += Text(BloodOperation.NormalizeTitle, titles[i % titles.Length]).Length;
            for (var i = 0; i < 10_000; i++) { BloodScorer.TryScore(pairs[i % pairs.Length].Left, pairs[i % pairs.Length].Right, null, out var decision, out _); sink += decision!.Evidence.Count; }
            output.WriteLine($"memory after {block * 100_000,9:N0} calls: " + Memory());
        }
        // Threads that come and go (each calls the library once it starts).
        for (var block = 1; block <= 4; block++)
        {
            for (var i = 0; i < 500; i++)
            {
                var index = i;
                var thread = new Thread(() => { for (var k = 0; k < 20; k++) Interlocked.Add(ref sink, Text(BloodOperation.NormalizeTitle, titles[(index + k) % titles.Length]).Length); });
                thread.Start(); thread.Join();
            }
            output.WriteLine($"memory after {block * 500,5} short threads: " + Memory());
        }
        output.WriteLine("checksum " + sink.ToString(CultureInfo.InvariantCulture));
        return 0;
    }
}

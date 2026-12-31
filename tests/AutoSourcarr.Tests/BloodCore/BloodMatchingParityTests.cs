using System.Globalization;
using System.Text.Json.Nodes;
using AutoSourcarr.Core.BloodCore;
using AutoSourcarr.Core.Matching.Duplicates;
using AutoSourcarr.Core.Matching.Mixed;
using AutoSourcarr.Core.Matching.Scoring;
using AutoSourcarr.Core.Persistence;
using AutoSourcarr.Core.Sources;
using AutoSourcarr.Tests.BloodCore.Reference;
using AutoSourcarr.Tests.Matching;
using static AutoSourcarr.Tests.BloodCore.BloodParity;

namespace AutoSourcarr.Tests.BloodCore;

/// <summary>
/// Exact parity of the matching logic that moved into the Blood library (operations 100 – 199, blood/README.md): page
/// colour analysis, edition decisions, the number work of matching profiles, tag overlap and the merge score. The
/// app's public method (answered by the library) is compared with the C# reference (BloodCore/Reference/Matching*.cs)
/// on fixtures and on at least 200,000 generated inputs per function; numbers are compared by their 64 raw bits.
/// </summary>
internal static class BloodMatchingParityTests
{
    private const uint FirstOperation = 102, LastOperation = 114, HsvOp = 114;

    public static void Register(TestSuite suite)
    {
        suite.Add("blood parity: page colour analysis for every colour and on 200,000 generated inputs each", PageColour);
        suite.Add("blood parity: edition decisions on 200,000 generated inputs each", Editions);
        suite.Add("blood parity: matching profile options and tag overlap on 200,000 generated inputs each", Profiles);
        suite.Add("blood parity: the merge score on 200,000 generated row sets and on entries in a database", MergeScores);
        suite.Add("blood parity: matching logic the library does not answer is an error, never a result, and malformed requests never trap", Unanswered);
    }

    private static string Number(long value) => value.ToString("N0", CultureInfo.InvariantCulture);

    /// <summary>A double from a range, or one of the values arithmetic treats specially.</summary>
    private static double Odd(Random random, double low, double high) => random.Next(30) switch
    {
        0 => double.NaN, 1 => double.PositiveInfinity, 2 => double.NegativeInfinity, 3 => -0.0, 4 => 0.0, 5 => double.Epsilon, 6 => -1, 7 => 2, 8 => low, 9 => high,
        10 => BitConverter.Int64BitsToDouble(unchecked((long)0xFFF8000000000001UL)),
        _ => low + random.NextDouble() * (high - low),
    };

    private static T Pick<T>(Random random, IReadOnlyList<T> values) => values[random.Next(values.Count)];

    // ---- page colour ----

    private static string Shown(PageColorSample sample) =>
        Bits(sample.ColoredFraction) + "|" + Bits(sample.MeanSaturation) + "|" + sample.HueBins + "|" + sample.Width + "x" + sample.Height;

    private static byte[] Raster(Random random)
    {
        var pixels = random.Next(12) switch { 0 => 0, 1 => random.Next(200, 3000), _ => random.Next(1, 48) };
        var rgb = new byte[pixels * 3 + (random.Next(8) == 0 ? random.Next(1, 3) : 0)];
        var kind = random.Next(7);
        int hue = random.Next(256), spread = random.Next(1, 60);
        for (var i = 0; i + 2 < rgb.Length; i += 3)
        {
            switch (kind)
            {
                case 0: random.NextBytes(rgb.AsSpan(i, 3)); break;
                case 1: rgb[i] = rgb[i + 1] = rgb[i + 2] = (byte)random.Next(256); break; // grey
                case 2: // a scan tint: one colour family, varying brightness
                    var light = random.Next(256);
                    rgb[i] = (byte)Math.Clamp(light + hue % 40, 0, 255); rgb[i + 1] = (byte)Math.Clamp(light + hue % 23, 0, 255); rgb[i + 2] = (byte)light;
                    break;
                case 3: rgb[i] = (byte)random.Next(238, 256); rgb[i + 1] = (byte)random.Next(238, 256); rgb[i + 2] = (byte)random.Next(238, 256); break; // paper
                case 4: rgb[i] = (byte)random.Next(0, 22); rgb[i + 1] = (byte)random.Next(0, 22); rgb[i + 2] = (byte)random.Next(0, 22); break; // ink
                case 5: // a few flat colours
                    var flat = random.Next(5) * 51 + spread;
                    rgb[i] = (byte)(flat * 3 % 256); rgb[i + 1] = (byte)(flat * 7 % 256); rgb[i + 2] = (byte)(flat * 13 % 256);
                    break;
                default: // mostly grey with some colour
                    if (random.Next(spread) == 0) random.NextBytes(rgb.AsSpan(i, 3)); else rgb[i] = rgb[i + 1] = rgb[i + 2] = (byte)random.Next(256);
                    break;
            }
        }
        return rgb;
    }

    private static void PageColour()
    {
        // Every colour: hue, saturation and value of each of the 16,777,216 RGB values, 65,536 per call.
        long colours = 0, wrong = 0;
        var block = new byte[65536 * 3];
        for (var red = 0; red < 256; red++)
        {
            for (var rest = 0; rest < 65536; rest++) { block[rest * 3] = (byte)red; block[rest * 3 + 1] = (byte)(rest >> 8); block[rest * 3 + 2] = (byte)rest; }
            var reply = Ok(HsvOp, (ref WireWriter writer) => { writer.UInt32((uint)block.Length); writer.Record(block); });
            Check.Equal(block.Length, reply.Length);
            for (var rest = 0; rest < 65536; rest++)
            {
                var (h, s, v) = PageColorAnalysisReference.Hsv((byte)red, (byte)(rest >> 8), (byte)rest);
                colours++;
                if (reply[rest * 3] == h && reply[rest * 3 + 1] == s && reply[rest * 3 + 2] == v) continue;
                if (wrong++ < 5) Console.WriteLine("blood parity [page colour]: rgb " + red + "," + (rest >> 8) + "," + (rest & 255) + " reference " + h + "," + s + "," + v
                    + " library " + reply[rest * 3] + "," + reply[rest * 3 + 1] + "," + reply[rest * 3 + 2]);
            }
        }
        Check.Equal(0L, wrong);

        var tally = new Tally("page colour");
        var random = new Random(Seed + 100);
        long coloredPages = 0, modes = 0, strips = 0;
        var seen = new List<PageColorSample>();
        void Inspect(PageRaster page)
        {
            var expected = PageColorAnalysisReference.Inspect(page);
            tally.Same("Inspect", page.Rgb.Length + " bytes", Shown(expected), Shown(PageColorAnalysis.Inspect(page)));
            if (expected.HueBins >= 3) coloredPages++;
            if (seen.Count < 4096) seen.Add(expected); else seen[random.Next(seen.Count)] = expected;
        }
        // Fixtures: nothing, one pixel, a page of one colour for a few colours, a full-size sample of noise.
        Inspect(new PageRaster(0, 0, [], 0, 0));
        Inspect(new PageRaster(800, 1200, [1, 2], 1, 1));
        foreach (var colour in new byte[][] { [255, 0, 0], [0, 255, 0], [0, 0, 255], [128, 128, 128], [255, 255, 255], [0, 0, 0], [17, 18, 19], [242, 243, 244], [120, 100, 80] })
            Inspect(new PageRaster(256, 256, Enumerable.Repeat(colour, 64).SelectMany(pixel => pixel).ToArray(), 8, 8));
        var noise = new byte[256 * 256 * 3]; random.NextBytes(noise);
        Inspect(new PageRaster(1600, 2400, noise, 256, 256));
        for (var i = 0; i < Generated; i++)
        {
            var size = random.Next(6) == 0 ? (random.Next(-2, 3), random.Next(-2, 3)) : (random.Next(1, 3000), random.Next(1, 12000));
            Inspect(new PageRaster(size.Item1, size.Item2, Raster(random), 16, 16));
        }

        PageColorSample Sample() => random.Next(3) == 0 && seen.Count > 0
            ? Pick(random, seen) with { Width = random.Next(-1, 2000), Height = random.Next(-1, 9000) }
            : new(Odd(random, 0, 1), Odd(random, 0, 0.4), random.Next(-1, 14), random.Next(8) == 0 ? Pick(random, Sizes) : random.Next(0, 2000), random.Next(8) == 0 ? Pick(random, Sizes) : random.Next(0, 9000));
        for (var i = 0; i < Generated; i++)
        {
            var samples = Enumerable.Range(0, random.Next(12) == 0 ? 0 : random.Next(1, 9)).Select(_ => Sample()).ToArray();
            // Often every page of a chapter is alike, so that every vote ratio occurs.
            if (samples.Length > 1 && random.Next(3) == 0) for (var k = 1; k < samples.Length; k++) if (random.Next(4) != 0) samples[k] = samples[0];
            var fraction = random.Next(3) == 0 ? Odd(random, -0.1, 0.7) : 0.05;
            var input = samples.Length + " samples, fraction " + Bits(fraction) + ": " + string.Join("; ", samples.Select(Shown));
            var expected = PageColorAnalysisReference.Classify(samples, fraction);
            var actual = PageColorAnalysis.Classify(samples, fraction);
            tally.Same("Classify", input, expected.Mode + "|" + Bits(expected.Confidence) + "|" + Bits(expected.ColoredFraction), actual.Mode + "|" + Bits(actual.Confidence) + "|" + Bits(actual.ColoredFraction));
            if (expected.Mode != "unknown") modes++;
            var strip = PageColorAnalysisReference.LongStrip(samples);
            tally.Same("LongStrip", input, Flag(strip), Flag(PageColorAnalysis.LongStrip(samples)));
            if (strip) strips++;
            var count = random.Next(5) switch { 0 => Pick(random, Sizes), 1 => random.Next(int.MaxValue), _ => random.Next(0, 60) };
            var wanted = random.Next(6) == 0 ? Pick(random, Sizes) : random.Next(-2, 10);
            tally.Same("SampleIndexes", count + " pages, " + wanted + " wanted", string.Join(",", PageColorAnalysisReference.SampleIndexes(count, wanted)),
                string.Join(",", PageColorAnalysis.SampleIndexes(count, wanted)));
        }
        tally.Finish(Number(colours) + " colours through hsv (0 different); " + Number(coloredPages) + " pages with three or more hue families, " + Number(modes)
            + " classified colored or monochrome, " + Number(strips) + " long strips");
        tally.RequireEach();
        Check.True(coloredPages > 5_000 && modes > 50_000 && strips > 5_000, "The generated pages must reach every outcome.");
    }

    private static readonly int[] Sizes = [int.MinValue, int.MinValue + 1, -1, 0, 1, 2, 3, 5, 6, 7, 1000, 715827883, 1073741824, int.MaxValue - 1, int.MaxValue];

    // ---- editions ----

    private static readonly string[] Modes = ["colored", "monochrome", "manga", "webtoon", "colored", "monochrome", "manga", "webtoon", "unknown", "mixed", "", "Colored", "colored ", "色", "\uD83D", "a", "b"];
    private static readonly string[] Evidences =
    [
        "title-marker", "chapter-pages", "tag:full colour", "tag:color", "tag:monochrome", "tag:webtoon", "tag:manga", "description", "source-type:tapas.io",
        "chapter-pages:long-strip", "chapter-pages:paged", ":", "", "tag", "tag:", "a:b:c", "タグ:色", "tag\uD83D:x",
    ];
    private static readonly double[] Confidences = [.995, .75, .7, .85, .8, .9, .6, .99, .45, 1, 0, .05, .5, .049999, .050001];

    /// <summary>
    /// A confidence; every NaN is double.NaN. Where two NaNs with different payloads meet in one calculation, the
    /// payload that survives depends on the order of the machine instructions the compiler chose (neither .NET nor
    /// LLVM defines it), so lists that mix payloads are compared with the payload set aside ("Decide, NaN payloads").
    /// </summary>
    private static double Confidence(Random random) => OneNaN(AnyConfidence(random));

    private static double AnyConfidence(Random random) => random.Next(4) switch { 0 => Odd(random, -0.2, 1.2), 1 => random.NextDouble(), _ => Pick(random, Confidences) };
    private static double OneNaN(double value) => double.IsNaN(value) ? double.NaN : value;

    private static string Shown(EditionDecision decision) =>
        decision.Mode + "|" + Bits(decision.Confidence) + "|" + string.Join(";", decision.Evidence.Select(signal => signal.Axis + "/" + signal.Mode + "/" + signal.Evidence + "/" + Bits(signal.Confidence)));

    private static EditionSignal[] Signals(Random random)
    {
        // Few modes and kinds per list, so that modes and kinds repeat.
        var modes = Enumerable.Range(0, random.Next(1, 4)).Select(_ => Pick(random, Modes)).ToArray();
        var kinds = Enumerable.Range(0, random.Next(1, 5)).Select(_ => Pick(random, Evidences)).ToArray();
        return Enumerable.Range(0, random.Next(15) == 0 ? 0 : random.Next(1, 9)).Select(_ => new EditionSignal(random.Next(2) == 0 ? "color" : "media", Pick(random, modes), Confidence(random), Pick(random, kinds))).ToArray();
    }

    private static readonly string[] Genres = ["Action", "Full Colour", "Color", "Colored", "Monochrome", "Grayscale", "Webtoon", "Manga", "Japanese Manga", "Romance", "artist:someone", "language:english"];
    private static readonly string[] Hosts = ["https://www.webtoons.com/en", "https://tapas.io", "https://m.tappytoon.com/x", "https://mangadex.org", "", "not a url", "https://comic.naver.com"];
    private static readonly string[] EditionPhrases =
    [
        "", "", "A story about a hero.", "The full color edition of the classic.", "Digital colored comics.", "Printed in full colour.", "The black and white version.",
        "Official webtoon version, vertical scroll.", "The tankobon edition.", "A long-strip format comic in full color.", "The monochrome release and the colored edition.",
    ];
    private static readonly string[] PageEvidence = ["chapter-pages", "chapter-pages;long-strip", "chapter-pages;paged", "title-marker", "", "chapter-pages;paged;long-strip"];

    private static EditionRecordFacts Facts(Random random, BloodCorpus corpus, IReadOnlyList<string> titles)
    {
        var pages = random.Next(3) == 0 ? null : new EditionPageProfile(Pick(random, ["colored", "monochrome", "unknown"]), Confidence(random), Pick(random, PageEvidence), random.Next(0, 6));
        return new("source", random.Next(1, 1000), Pick(random, titles), string.Join(Pick(random, [", ", ";", "/", "|"]), Enumerable.Range(0, random.Next(0, 4)).Select(_ => Pick(random, Genres))),
            Pick(random, EditionPhrases), Enumerable.Range(0, random.Next(0, 4)).Select(_ => Pick(random, Genres)).ToArray(), "Source", Pick(random, Hosts), pages);
    }

    private static void Editions()
    {
        var tally = new Tally("editions");
        var random = new Random(Seed + 101);
        var corpus = new BloodCorpus(Seed + 102);
        var decided = new SortedDictionary<string, long>(StringComparer.Ordinal);
        long strongCount = 0;
        void Decide(IReadOnlyList<EditionSignal> signals)
        {
            var expected = EditionSignalsReference.Decide(signals);
            var actual = EditionSignals.Decide(signals);
            var input = string.Join("; ", signals.Select(signal => signal.Mode + "/" + signal.Evidence + "/" + Bits(signal.Confidence)));
            // The evidence of a decision is the list it was decided from, or (no signals) the shared empty decision.
            tally.Same("Decide", input, Shown(expected) + "|" + ReferenceEquals(expected.Evidence, signals) + "|" + ReferenceEquals(expected, EditionDecision.Unknown),
                Shown(actual) + "|" + ReferenceEquals(actual.Evidence, signals) + "|" + ReferenceEquals(actual, EditionDecision.Unknown));
            decided[expected.Mode] = decided.GetValueOrDefault(expected.Mode) + 1;
        }
        // Fixtures: the cases of the edition tests, and signals as the app collects them from titles, tags, hosts, pages and descriptions.
        Decide([]);
        Decide([new("color", "colored", .995, "title-marker")]);
        Decide([new("color", "colored", .995, "title-marker"), new("color", "monochrome", .7, "tag:monochrome")]);
        Decide([new("media", "manga", .85, "tag:manga"), new("media", "webtoon", .85, "tag:webtoon")]);
        Decide([new("color", "colored", .75, "tag:color"), new("color", "colored", .75, "tag:colored"), new("color", "colored", .6, "description")]);
        var titles = Enumerable.Range(0, 3_000).Select(_ => corpus.Title()).Where(title => title.Length < 200 && Result(() => TextMatcherReference.NormalizeTitle(title)) != Threw).ToArray();
        long collected = 0;
        for (var i = 0; i < 20_000; i++)
        {
            var facts = Facts(random, corpus, titles);
            foreach (var signals in new[] { EditionSignals.Color(facts), EditionSignals.Media(facts) })
            {
                if (signals.Count > 0) collected++;
                Decide(signals);
            }
        }
        for (var i = 0; i < Generated; i++)
        {
            // NaNs of two payloads in one list: the same mode, and a NaN where the reference has one.
            var signals = Signals(random).Select(signal => signal with { Confidence = random.Next(3) == 0 ? Odd(random, 0, 1) : signal.Confidence }).ToArray();
            static string Plain(EditionDecision decision) => decision.Mode + "|" + Bits(OneNaN(decision.Confidence));
            tally.Same("Decide, NaN payloads", string.Join("; ", signals.Select(signal => signal.Mode + "/" + signal.Evidence + "/" + Bits(signal.Confidence))),
                Plain(EditionSignalsReference.Decide(signals)), Plain(EditionSignals.Decide(signals)));
        }
        for (var i = 0; i < Generated; i++)
        {
            Decide(Signals(random));
            var decisions = Enumerable.Range(0, random.Next(12) == 0 ? 0 : random.Next(1, 7))
                .Select(_ => new EditionDecision(Pick(random, Modes), Confidence(random), random.Next(3) == 0 ? Signals(random) : [])).ToArray();
            var minimum = random.Next(3) switch { 0 => Odd(random, 0.3, 1), 1 => .78, _ => random.NextDouble() };
            var input = "minimum " + Bits(minimum) + ": " + string.Join("; ", decisions.Select(decision => decision.Mode + "/" + Bits(decision.Confidence)));
            var combined = EditionSignalsReference.Combine(decisions, minimum);
            tally.Same("Combine", input, Shown(combined), Shown(EditionSignals.Combine(decisions, minimum)));
            decided["combined " + combined.Mode] = decided.GetValueOrDefault("combined " + combined.Mode) + 1;
            var one = decisions.Length > 0 ? decisions[0] : new EditionDecision(Pick(random, Modes), Confidence(random), []);
            var strong = EditionSignalsReference.Strong(one, minimum);
            tally.Same("Strong", one.Mode + "/" + Bits(one.Confidence) + " minimum " + Bits(minimum), Flag(strong), Flag(one.Strong(minimum)));
            if (strong) strongCount++;
        }
        tally.Finish(Number(collected) + " signal lists collected by the app from generated records; outcomes: "
            + string.Join(", ", decided.Select(item => (item.Key.Length == 0 ? "(empty)" : BloodParity.Shown(item.Key)) + " " + Number(item.Value))) + "; " + Number(strongCount) + " strong");
        tally.RequireEach();
        foreach (var mode in new[] { "colored", "monochrome", "manga", "webtoon", "unknown", "combined colored", "combined monochrome", "combined manga", "combined webtoon", "combined mixed", "combined unknown" })
            Check.True(decided.GetValueOrDefault(mode) > 1_000, "The generated inputs must reach the outcome " + mode + ".");
        Check.True(strongCount > 20_000 && collected > 10_000);
    }

    // ---- profiles and tags ----

    private static MatchScoringOptions AnyOptions(Random random, BloodCorpus corpus)
    {
        if (random.Next(3) == 0 && corpus.Options() is { } usual) return usual;
        int Whole(int low, int high) => random.Next(10) == 0 ? Pick(random, Sizes) : random.Next(low, high);
        return new MatchScoringOptions
        {
            Floor = Odd(random, 0.5, 1.05), GenericFloor = Odd(random, 0, 1.05), AlwaysRequireIdentityEvidence = random.Next(3) == 0, YearTolerance = Whole(-2, 4),
            AuthorAgreement = Odd(random, 0.5, 1.1), AuthorConflict = Odd(random, 0.2, 0.8), CoverAgreementDistance = Whole(-3, 20), CoverConflictDistance = Whole(10, 40),
            SummaryCorroboration = Odd(random, 0.5, 1.1), RequiredAuthor = random.Next(3) == 0 ? Odd(random, -0.1, 1.1) : null, RequiredSummary = random.Next(3) == 0 ? Odd(random, -0.1, 1.1) : null,
            AuthorWeight = Odd(random, -0.01, 0.07), YearWeight = Odd(random, -0.01, 0.07), CoverWeight = Odd(random, -0.01, 0.07), SummaryWeight = Odd(random, -0.01, 0.07),
        };
    }

    private static readonly string[] WrittenNumbers = ["1e999", "-1e999", "0.1e1", "-0", "1E-400", "12345678901234567890", "0.94", "0.9400000000000001", "1.0", "0.5", "1.5", "2.5", "-0.5", "8.5", "21.5", "2147483647.5", "-2147483649", "4294967296", "1e300"];

    /// <summary>A JSON value where a number is expected: mostly a number in range, sometimes out of range, written oddly, or not a number at all.</summary>
    private static JsonNode? Value(Random random, double low, double high) => random.Next(14) switch
    {
        0 => null,
        1 => JsonValue.Create("0.97"),
        2 => JsonValue.Create(random.Next(2) == 0),
        3 => JsonNode.Parse(Pick(random, WrittenNumbers)),
        4 => JsonValue.Create(random.Next(-3, 40)),
        5 => JsonValue.Create(random.Next(2) == 0 ? 1e300 : -1e300),
        6 => new JsonObject(),
        7 => JsonValue.Create((decimal)Math.Round(low + random.NextDouble() * (high - low), 3)),
        8 => JsonValue.Create((float)(low + random.NextDouble() * (high - low))),
        _ => JsonValue.Create(low + random.NextDouble() * (high - low)),
    };

    private static JsonObject? Members(Random random, params (string Key, double Low, double High)[] keys)
    {
        if (random.Next(8) == 0) return null;
        var result = new JsonObject();
        foreach (var (key, low, high) in keys)
            if (random.Next(3) != 0 && Value(random, low, high) is { } value) result[key] = value;
        return result;
    }

    private static (JsonObject? Rule, JsonObject? Settings) Profile(Random random)
    {
        var rule = random.Next(10) == 0 ? null : new JsonObject { ["enabled"] = true };
        if (rule is not null && random.Next(10) != 0)
            rule["checks"] = random.Next(15) == 0 ? JsonValue.Create("none") : Members(random, ("title", .9, 1), ("author", .5, 1), ("summary", .5, 1), ("tags", .3, 1));
        var settings = random.Next(3) == 0 ? null : Members(random, ("generic_floor", .9, 1), ("author_agreement", .6, 1.05), ("author_conflict", .3, .75), ("year_tolerance", -1, 3),
            ("cover_agreement_distance", -2, 16), ("cover_conflict_distance", 12, 36), ("summary_corroboration", .6, 1.05));
        if (settings is not null)
        {
            foreach (var flag in new[] { "require_identity_evidence", "exact_year" })
                if (random.Next(3) == 0) settings[flag] = random.Next(6) == 0 ? JsonValue.Create(1) : JsonValue.Create(random.Next(3) != 0);
            if (random.Next(2) == 0) settings["weights"] = random.Next(12) == 0 ? JsonValue.Create(3) : Members(random, ("author", -.01, .07), ("year", -.01, .07), ("cover", -.01, .07), ("summary", -.01, .07));
        }
        return (rule, settings);
    }

    private static readonly string[] Keys = ["tag:action", "tag:drama", "tag:romance", "tag:isekai", "tag:full colour", "artist:a", "artist:b", "parody:x", "", "tag:Action", "tag:action ", "タグ:色", "\uD83D", "a", "ab", "b"];

    private static IReadOnlySet<string>[] KeySets(Random random) => Enumerable.Range(0, random.Next(0, 4)).Select(_ =>
    {
        var set = new HashSet<string>(random.Next(4) == 0 ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal);
        for (var k = random.Next(6) == 0 ? 0 : random.Next(1, 8); k > 0; k--) set.Add(random.Next(30) == 0 ? null! : Pick(random, Keys));
        return (IReadOnlySet<string>)set;
    }).ToArray();

    private static void Profiles()
    {
        var tally = new Tally("profiles and tags");
        var random = new Random(Seed + 103);
        var corpus = new BloodCorpus(Seed + 104);
        long withSettings = 0, overlaps = 0, partial = 0;
        void OptionsFor(JsonObject? rule, JsonObject? settings)
        {
            var input = (rule?.ToJsonString() ?? "null") + " " + (settings?.ToJsonString() ?? "null");
            var actual = MatchProfiles.OptionsFor(rule, settings);
            tally.Same("OptionsFor", input, Options(MatchProfilesReference.OptionsFor(rule, settings)), Options(actual));
            // Hard rule 2: whatever a profile says, the title floor stays at or above 0.94.
            Check.True(actual.Floor >= MatchScorer.MinimumFloor && actual.GenericFloor >= MatchScorer.GenericTitleFloor, input);
        }
        // Fixtures: the released presets, every combination of the simple switches, and the profiles of the scorer tests.
        foreach (var preset in MatchProfiles.ReadyMadeProfiles())
        {
            OptionsFor(preset.Rule, null);
            tally.Same("OptionsFor", preset.Id, Options(MatchProfilesReference.OptionsFor(preset.Rule, null)), Options(preset.Options));
        }
        for (var switches = 0; switches < 1 << MatchProfiles.SimpleSwitches.Count; switches++)
        {
            var chosen = new JsonObject();
            for (var bit = 0; bit < MatchProfiles.SimpleSwitches.Count; bit++) if ((switches >> bit & 1) == 1) chosen[MatchProfiles.SimpleSwitches[bit]] = true;
            var (rule, settings) = MatchProfiles.Build(MatchProfiles.Simple, chosen);
            OptionsFor(rule, settings);
        }
        OptionsFor(null, null);
        OptionsFor(new JsonObject { ["checks"] = new JsonObject { ["title"] = .5 } }, new JsonObject { ["year_tolerance"] = 0.5, ["cover_agreement_distance"] = 4.5, ["weights"] = new JsonObject { ["author"] = 1 } });
        for (var i = 0; i < Generated; i++)
        {
            var (rule, settings) = Profile(random);
            if (settings is not null) withSettings++;
            OptionsFor(rule, settings);

            MatchScoringOptions first = AnyOptions(random, corpus), second = random.Next(6) == 0 ? first : AnyOptions(random, corpus);
            tally.Same("Stricter", Options(first) + " + " + Options(second), Options(MatchProfilesReference.Stricter(first, second)), Options(MatchProfiles.Stricter(first, second)));
            var several = Enumerable.Range(0, random.Next(10) == 0 ? 0 : random.Next(1, 5)).Select(k => k == 0 ? first : k == 1 ? second : AnyOptions(random, corpus)).ToArray();
            static string Maybe(MatchScoringOptions? options) => options is null ? "none" : Options(options);
            var combined = MatchProfiles.Combine(several);
            tally.Same("Combine", string.Join(" + ", several.Select(Options)), Maybe(MatchProfilesReference.Combine(several)), Maybe(combined));
            Check.True(combined is null || combined.Floor >= MatchScorer.MinimumFloor);

            IReadOnlySet<string>[] left = KeySets(random), right = random.Next(5) == 0 ? left : KeySets(random);
            var overlap = PolicyTagsReference.Overlap(left, right);
            static string Shown(double? value) => value is { } number ? Bits(number) : "none";
            tally.Same("Overlap", string.Join(" / ", left.Select(set => string.Join(",", set))) + " <> " + string.Join(" / ", right.Select(set => string.Join(",", set))),
                Shown(overlap), Shown(PolicyTags.Overlap(left, right)));
            if (overlap is not null) overlaps++;
            if (overlap is > 0 and < 1) partial++;
        }
        tally.Finish(Number(withSettings) + " profiles with settings, " + Number(overlaps) + " tag overlaps found, " + Number(partial) + " of them partial");
        tally.RequireEach();
        Check.True(withSettings > 100_000 && overlaps > 50_000 && partial > 20_000);
    }

    // ---- merge score ----

    private static string Shown((double Score, string Reason) score) => Bits(score.Score) + "|" + score.Reason;

    private static void MergeScores()
    {
        var tally = new Tally("merge score");
        var random = new Random(Seed + 105);
        var corpus = new BloodCorpus(Seed + 106);
        var titles = Enumerable.Range(0, 4_000).Select(_ => corpus.Title()).Where(title => title.Length < 160).ToArray();
        var valid = titles.Where(title => Result(() => TextMatcherReference.NormalizeTitle(title)) != Threw && title.Length > 0).ToArray();
        var summaries = Enumerable.Range(0, 400).Select(_ => corpus.Summary()).Where(summary => summary.Length is > 0 and < 1500).ToArray();
        var creators = Enumerable.Range(0, 200).Select(_ => corpus.Creator()).ToArray();
        string[] kinds = ["source", "source-variant", "preferred", "translated-en", "translated-ja", "matched-alias", "cached", "alias", "main-library", "", "Translated-EN", " source "];
        string[] addresses = ["", "", "https://a.example/1", "https://a.example/2", "/manga/1", "/manga/2"];
        static string Normal(string title) { var text = Result(() => TextMatcherReference.NormalizeTitle(title)); return text == Threw ? "" : text; }
        var reasons = new SortedDictionary<string, long>(StringComparer.Ordinal);

        MergeTitleRow Row(string title) => new(title, random.Next(12) == 0 ? corpus.Kind() ?? "" : Pick(random, kinds), random.Next(15) switch { 0 => "", 1 => Pick(random, valid), _ => Normal(title) });
        MergeSourceRow Source(string title) => new(random.Next(1, 4), Pick(random, addresses), Pick(random, addresses), Pick(random, addresses), title,
            random.Next(2) == 0 ? "" : Pick(random, creators), random.Next(2) == 0 ? "" : Pick(random, summaries));
        MergeScoreRows Rows()
        {
            // A related pair most of the time: the right entry repeats or varies titles, creators and summaries of the left one.
            var own = Enumerable.Range(0, random.Next(1, 4)).Select(_ => random.Next(20) == 0 ? Pick(random, titles) : Pick(random, valid)).ToArray();
            var related = random.Next(10) < 7;
            string Other() => related && random.Next(4) != 0 ? random.Next(3) == 0 ? corpus.Variant(Pick(random, own)) : Pick(random, own) : Pick(random, valid);
            var leftRows = Enumerable.Range(0, random.Next(12) == 0 ? 0 : random.Next(1, 4)).Select(_ => Row(Pick(random, own))).ToArray();
            var rightRows = Enumerable.Range(0, random.Next(12) == 0 ? 0 : random.Next(1, 4)).Select(_ => Row(Other())).ToArray();
            var leftAuthor = random.Next(3) == 0 ? "" : Pick(random, creators);
            var rightAuthor = random.Next(3) == 0 ? "" : related && random.Next(2) == 0 ? leftAuthor : Pick(random, creators);
            var leftDescriptions = Enumerable.Range(0, random.Next(0, 3)).Select(_ => Pick(random, summaries)).Distinct(StringComparer.Ordinal).ToArray();
            var rightDescriptions = Enumerable.Range(0, random.Next(0, 3)).Select(_ => related && leftDescriptions.Length > 0 && random.Next(3) != 0 ? Pick(random, leftDescriptions) : Pick(random, summaries))
                .Distinct(StringComparer.Ordinal).ToArray();
            var sameSource = Enumerable.Range(0, random.Next(4) == 0 ? random.Next(1, 3) : 0).Select(_ =>
            {
                var left = Source(Pick(random, own));
                var right = Source(Other());
                if (random.Next(3) == 0) right = right with { Description = left.Description, Author = left.Author };
                return (left, right);
            }).ToArray();
            return new(leftAuthor, rightAuthor, leftRows, rightRows, leftDescriptions, rightDescriptions, sameSource, random.Next(6) == 0 ? ("anilist", random.Next(1, 99).ToString(CultureInfo.InvariantCulture)) : null);
        }
        for (var i = 0; i < Generated; i++)
        {
            var rows = Rows();
            var expected = Result(() => Shown(DuplicateEvidenceReference.MergeScoreOnRows(rows)));
            var input = rows.LeftAuthor + " | " + string.Join(" / ", rows.LeftRows.Select(row => row.Title + "(" + row.Type + ")")) + " <> " + rows.RightAuthor + " | "
                + string.Join(" / ", rows.RightRows.Select(row => row.Title + "(" + row.Type + ")")) + " sources " + rows.SameSource.Count + " identity " + (rows.SharedIdentity is not null);
            tally.Same("MergeScore (rows)", input, expected, Result(() => Shown(BloodMatching.MergeScore(rows))));
            var reason = expected == Threw ? expected : expected[(expected.IndexOf('|', StringComparison.Ordinal) + 1)..];
            reason = reason.StartsWith("shared-", StringComparison.Ordinal) ? "shared identity" : reason;
            reasons[reason] = reasons.GetValueOrDefault(reason) + 1;
        }
        foreach (var reason in new[] { "title", "same-source-conflict", "same-source-duplicate", "shared identity", "translated-title-needs-summary-corroboration", "description>=90%", "description>=90%-author", Threw })
            Check.True(reasons.GetValueOrDefault(reason) > 200, "The generated rows must reach the reason " + reason + ": " + reasons.GetValueOrDefault(reason));

        // The whole method on entries in a database: the 0.6.2 method (reads included) against the app's.
        var good = summaries.Where(summary => Result(() => TextMatcherReference.CleanSummary(summary)) != Threw).ToArray();
        var names = creators.Where(name => Result(() => TextMatcherReference.NormalizeTitle(name)) != Threw).ToArray();
        long pairs = 0;
        using (var fixture = new DuplicateFixture())
        {
            var entries = new List<long>();
            for (var i = 0; i < 64; i++)
            {
                // Titles, creators, summaries and sources repeat, so that entries are related in every way.
                var own = Enumerable.Range(0, random.Next(1, 4)).Select(_ => valid[random.Next(24)]).Distinct(StringComparer.Ordinal).ToArray();
                var entry = fixture.Entry(own, random.Next(3) == 0 ? [] : [names[random.Next(6)]], random.Next(2) == 0 ? 2000 + random.Next(4) : null,
                    random.Next(2) == 0 ? "shared-" + random.Next(4).ToString(CultureInfo.InvariantCulture) : null, description: random.Next(2) == 0 ? "" : good[random.Next(8)]);
                entries.Add(entry);
                fixture.Database.Write(DatabaseFile.Catalog, c =>
                {
                    if (random.Next(3) == 0)
                        c.Execute("INSERT OR IGNORE INTO titles(entry_id,title,normalized,title_type) VALUES($p0,$p1,$p2,$p3)", ("$p0", entry), ("$p1", valid[random.Next(24)]),
                            ("$p2", Normal(valid[random.Next(24)])), ("$p3", random.Next(2) == 0 ? "translated-en" : "alias"));
                    if (random.Next(3) == 0)
                        c.Execute("INSERT INTO identity_links(entry_id,provider,external_id,confidence,description,last_checked) VALUES($p0,$p1,$p2,$p3,$p4,'t')", ("$p0", entry),
                            ("$p1", random.Next(2) == 0 ? "anilist" : "mal"), ("$p2", random.Next(5).ToString(CultureInfo.InvariantCulture)), ("$p3", random.Next(4) == 0 ? .5 : .97),
                            ("$p4", random.Next(2) == 0 ? "" : good[random.Next(8)]));
                    c.Execute("UPDATE source_matches SET thumbnail_url=$p1,real_url=$p2 WHERE entry_id=$p0", ("$p0", entry), ("$p1", "https://covers.example/" + random.Next(3).ToString(CultureInfo.InvariantCulture)),
                        ("$p2", random.Next(2) == 0 ? "" : "https://pages.example/" + random.Next(2).ToString(CultureInfo.InvariantCulture)));
                    return 0;
                });
            }
            fixture.Database.Write(DatabaseFile.Catalog, c =>
            {
                for (var k = 0; k < 40; k++)
                {
                    var (a, b) = DuplicateJson.Pair(Pick(random, entries), Pick(random, entries));
                    if (a != b) c.Execute("INSERT OR REPLACE INTO duplicate_reviews(left_entry_id,right_entry_id,decision,reviewed_at) VALUES($p0,$p1,$p2,'t')", ("$p0", a), ("$p1", b), ("$p2", k % 2 == 0 ? "not_duplicate" : "duplicate"));
                }
                return 0;
            });
            fixture.Database.Read(DatabaseFile.Catalog, c =>
            {
                var snapshots = entries.ToDictionary(entry => entry, entry => fixture.Evidence.Snapshot(c, entry));
                foreach (var left in entries)
                    foreach (var right in entries)
                    {
                        var expected = Result(() => Shown(DuplicateEvidenceReference.MergeScore(c, left, right, snapshots[left], snapshots[right])));
                        tally.Same("MergeScore (database)", left + " <> " + right, expected, Result(() => Shown(DuplicateEvidence.MergeScore(c, left, right, snapshots[left], snapshots[right]))));
                        var reason = expected == Threw ? expected : expected[(expected.IndexOf('|', StringComparison.Ordinal) + 1)..];
                        reason = "database: " + (reason.StartsWith("shared-", StringComparison.Ordinal) ? "shared identity" : reason);
                        reasons[reason] = reasons.GetValueOrDefault(reason) + 1;
                        pairs++;
                    }
                return 0;
            });
        }
        tally.Finish(Number(pairs) + " pairs of 64 entries in a database; reasons: " + string.Join(", ", reasons.Select(item => item.Key + " " + Number(item.Value))));
        Check.True(tally.Count("MergeScore (rows)") >= Generated && tally.Count("MergeScore (database)") == 64 * 64);
        foreach (var reason in new[] { "same-entry", "reviewed-not-duplicate", "same-source-duplicate", "same-source-conflict", "shared identity", "title" })
            Check.True(reasons.GetValueOrDefault("database: " + reason) > 0, "The entries must reach the reason " + reason + ".");
    }

    // ---- when the library does not answer ----

    private static void Unanswered()
    {
        // Malformed requests: every operation of the area answers with a status, never with a trap (status 0), and the
        // library works afterwards. These are raw calls, so they are not counted as refused calls of the app.
        var random = new Random(Seed + 107);
        var statuses = new SortedDictionary<int, long>();
        for (var operation = FirstOperation; operation <= LastOperation; operation++)
        {
            Check.Equal(BloodCoreLibrary.BadInput, Call(operation, default(ReadOnlySpan<byte>), out _, out _));
            for (var i = 0; i < 20_000; i++)
            {
                var request = new byte[random.Next(0, 220)];
                random.NextBytes(request);
                // Small counts and flags first, so that requests get past the first fields.
                if (random.Next(2) == 0) for (var k = 0; k < request.Length; k++) if (random.Next(3) != 0) request[k] = (byte)random.Next(0, 3);
                var status = Call(operation, request, out _, out var trap);
                Check.True(status is BloodCoreLibrary.Ok or BloodCoreLibrary.BadInput or BloodCoreLibrary.Limit or BloodCoreLibrary.InvalidText,
                    "Operation " + operation + " answered status " + status + " " + trap + " for " + Convert.ToHexString(request));
                statuses[status] = statuses.GetValueOrDefault(status) + 1;
            }
        }
        // Well-formed requests, cut short and with single bytes changed: these get past the first fields.
        var valid = new (uint Operation, Build Build)[]
        {
            (102, (ref WireWriter w) => { w.UInt32(9); w.Record([1, 2, 3, 200, 10, 10, 9, 9, 9]); }),
            (103, (ref WireWriter w) => { w.Double(.05); w.UInt32(2); w.Double(.4); w.Double(.2); w.Int32(5); w.Double(0); w.Double(0); w.Int32(0); }),
            (104, (ref WireWriter w) => { w.UInt32(2); w.Int32(800); w.Int32(9000); w.Int32(800); w.Int32(1200); }),
            (105, (ref WireWriter w) => { w.Int32(40); w.Int32(4); }),
            (106, (ref WireWriter w) => { w.UInt32(2); w.Text("colored"); w.Text("tag:color"); w.Double(.75); w.Text("monochrome"); w.Text("description"); w.Double(.6); }),
            (107, (ref WireWriter w) => { w.Double(.78); w.UInt32(2); w.Text("colored"); w.Double(.9); w.Text("manga"); w.Double(.8); }),
            (108, (ref WireWriter w) => { w.Text("webtoon"); w.Double(.9); w.Double(.78); }),
            (109, (ref WireWriter w) =>
            {
                for (var side = 0; side < 2; side++) { w.UInt32(1); w.UInt32(3); w.Bool(true); w.Text("tag:a"); w.Bool(false); w.Bool(true); w.Text("tag:b"); }
            }),
            (114, (ref WireWriter w) => { w.UInt32(6); w.Record([1, 2, 3, 4, 5, 6]); }),
        };
        foreach (var (operation, build) in valid)
        {
            byte[] request = [];
            Ok(operation, (ref WireWriter w) => { build(ref w); request = w.Written.ToArray(); });
            for (var i = 0; i < 20_000; i++)
            {
                var changed = i % 2 == 0 ? request[..random.Next(request.Length)] : (byte[])request.Clone();
                for (var k = random.Next(0, 3); k > 0 && changed.Length > 0; k--) changed[random.Next(changed.Length)] = (byte)(random.Next(3) == 0 ? random.Next(256) : random.Next(4));
                var status = Call(operation, changed, out _, out var trap);
                Check.True(status is BloodCoreLibrary.Ok or BloodCoreLibrary.BadInput or BloodCoreLibrary.Limit or BloodCoreLibrary.InvalidText,
                    "Operation " + operation + " answered status " + status + " " + trap + " for " + Convert.ToHexString(changed));
                statuses[status] = statuses.GetValueOrDefault(status) + 1;
            }
        }
        Console.WriteLine("blood parity [matching, malformed requests]: " + string.Join(", ", statuses.Select(item => "status " + item.Key + " " + Number(item.Value))) + "; no trap");
        Check.True(statuses.GetValueOrDefault(BloodCoreLibrary.Ok) > 1_000 && statuses.GetValueOrDefault(BloodCoreLibrary.BadInput) > 1_000);

        var lines = new List<string>();
        var before = MatchingCore.SnapshotCounters();
        try
        {
            MatchingCore.SetLog(line => { lock (lines) lines.Add(line); });
            lock (lines) lines.Clear(); // lines that waited for a sink belong to earlier tests
            // Over the size limit of a request: no colour profile, an error for the caller.
            var page = new PageRaster(4000, 4000, new byte[BloodCoreLibrary.MaximumRequest + 16], 2000, 2000);
            var error = Check.Throws<MatchingCoreException>(() => PageColorAnalysis.Inspect(page));
            Check.True(error.Message.Contains("size limit", StringComparison.Ordinal), error.Message);
            // More tag key sets than one overlap may compare: no overlap, an error; the rule that asked for tags does not pass.
            var many = Enumerable.Range(0, 3_000).Select(i => (IReadOnlySet<string>)new HashSet<string>(Enumerable.Range(0, 6).Select(k => "k" + (i + k).ToString(CultureInfo.InvariantCulture)))).ToArray();
            Check.Throws<MatchingCoreException>(() => PolicyTags.Overlap(many, many));
            // Nothing is kept from a failed call: the next ordinary calls work.
            Check.Equal(1d, PolicyTags.Overlap([many[0]], [many[0]]));
            Check.Equal(0, PageColorAnalysis.Inspect(new PageRaster(1, 1, [128, 128, 128], 1, 1)).HueBins);
            // Hard rule 3: the app's own failure, never a source outage or a missing title.
            Check.True(SourceResultTracker.IsLocal(error));
            Check.Equal(2L, MatchingCore.Status().Refused - before[2]);
            Check.Equal(0L, MatchingCore.Status().Traps - before[3]);
            lock (lines)
            {
                Check.Equal(2, lines.Count);
                Check.True(lines[0].Contains("PageColorAnalysis.Inspect was not answered", StringComparison.Ordinal) && lines[1].Contains("PolicyTags.Overlap was not answered", StringComparison.Ordinal), string.Join(" / ", lines));
            }
        }
        finally
        {
            MatchingCore.SetLog(null);
            // The provoked refusals are not refusals of this run.
            MatchingCore.RestoreCounters(before);
        }
    }
}

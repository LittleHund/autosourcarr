using System.Globalization;
using AutoSourcarr.Core.Matching;
using AutoSourcarr.Core.Matching.Scoring;
using AutoSourcarr.Tests.BloodCore.Reference;
using static AutoSourcarr.Tests.BloodCore.BloodParity;

namespace AutoSourcarr.Tests.BloodCore;

/// <summary>
/// Exact parity of every ported function: the app's public method (answered by the Blood library) against the C#
/// reference of 0.6.2 (BloodCore/Reference), on the fixture texts and on at least 200,000 generated inputs per function.
/// Text is compared ordinally, numbers by their 64 raw bits, and text .NET cannot normalize must make both sides throw
/// ArgumentException in exactly the same cases.
/// </summary>
internal static class BloodFunctionParityTests
{
    public static void Register(TestSuite suite)
    {
        suite.Add("blood parity: title functions on fixture texts and 200,000 generated titles", Titles);
        suite.Add("blood parity: title kinds are lower-cased as .NET does, for every UTF-16 unit", Kinds);
        suite.Add("blood parity: summary functions on fixture texts and 200,000 generated descriptions", Summaries);
        suite.Add("blood parity: alternative titles from fixture texts and 200,000 generated descriptions", Aliases);
        suite.Add("blood parity: source suffixes on 200,000 generated titles", SourceSuffixes);
        suite.Add("blood parity: similarity numbers are bit-identical on 200,000 generated pairs each", Numbers);
        suite.Add("blood parity: best scores of title lists and the released text score on 200,000 generated pairs each", Lists);
        suite.Add("blood parity: editions, creators and options on 200,000 generated inputs each", Parts);
        suite.Add("blood parity: decisions for labelled pairs and 200,000 generated pairs are identical", Decisions);
    }

    private static string Number(int value) => value.ToString("N0", CultureInfo.InvariantCulture);

    // ---- titles ----

    private static void CompareTitle(Tally tally, string title, BloodCorpus corpus, ref long variants)
    {
        tally.Same("NormalizeTitle", title, () => TextMatcherReference.NormalizeTitle(title), () => TextMatcher.NormalizeTitle(title));
        var media = Result(() => TextMatcherReference.TitleMediaVariant(title));
        var color = Result(() => TextMatcherReference.TitleColorVariant(title));
        tally.Same("TitleMediaVariant", title, media, Result(() => TextMatcher.TitleMediaVariant(title)));
        tally.Same("TitleColorVariant", title, color, Result(() => TextMatcher.TitleColorVariant(title)));
        tally.Same("MediaBaseTitle", title, () => TextMatcherReference.MediaBaseTitle(title), () => TextMatcher.MediaBaseTitle(title));
        tally.Same("ColorBaseTitle", title, () => TextMatcherReference.ColorBaseTitle(title), () => TextMatcher.ColorBaseTitle(title));
        tally.Same("NormalizedMediaBase", title, () => TextMatcherReference.NormalizedMediaBase(title), () => TextMatcher.NormalizedMediaBase(title));
        tally.Same("NormalizedColorBase", title, () => TextMatcherReference.NormalizedColorBase(title), () => TextMatcher.NormalizedColorBase(title));
        tally.Same("EditionBaseTitle", title, () => MatchScorerReference.EditionBaseTitle(title), () => MatchScorer.EditionBaseTitle(title));
        tally.Same("IsDistinctive", title, () => Flag(MatchScorerReference.IsDistinctive(title)), () => Flag(MatchScorer.IsDistinctive(title)));
        tally.Same("IsMeaningfulTitle", title, () => Flag(TextMatcherReference.IsMeaningfulTitle(title)), () => Flag(TextMatcher.IsMeaningfulTitle(title)));
        tally.Same("IsSingleWordTitle", title, () => Flag(TextMatcherReference.IsSingleWordTitle(title)), () => Flag(TextMatcher.IsSingleWordTitle(title)));
        tally.Same("IsAliasFragment", title, () => Flag(TextMatcherReference.IsAliasFragment(title)), () => Flag(TextMatcher.IsAliasFragment(title)));
        tally.Same("LooksEnglish", title, () => Flag(TextMatcherReference.LooksEnglish(title)), () => Flag(TextMatcher.LooksEnglish(title)));
        tally.Same("LooksRomanizedJapanese", title, () => Flag(TextMatcherReference.LooksRomanizedJapanese(title)), () => Flag(TextMatcher.LooksRomanizedJapanese(title)));
        tally.Same("LooksPreferredEnglish", title, () => Flag(TextMatcherReference.LooksPreferredEnglish(title)), () => Flag(TextMatcher.LooksPreferredEnglish(title)));
        var kind = corpus.Kind(); var primary = corpus.Coin();
        tally.Same("IsMatchEvidenceTitle", title + "|" + kind + "|" + primary, () => Flag(TextMatcherReference.IsMatchEvidenceTitle(title, kind, primary)),
            () => Flag(TextMatcher.IsMatchEvidenceTitle(title, kind, primary)));
        if (media is "webtoon" or "manga" || color is "monochrome" or "colored") variants++;
    }

    private static void Titles()
    {
        var tally = new Tally("titles");
        long variants = 0;
        var corpus = new BloodCorpus(Seed);
        var fixtureTitles = 0;
        foreach (var text in FixtureTexts())
        {
            if (text.Length > 600) continue;
            fixtureTitles++;
            CompareTitle(tally, text, corpus, ref variants);
        }
        for (var i = 0; i < Generated; i++) CompareTitle(tally, corpus.Title(), corpus, ref variants);
        tally.Finish(Number(fixtureTitles) + " fixture texts, " + Number(Generated) + " generated titles (seed " + Seed + "), " + variants.ToString("N0", CultureInfo.InvariantCulture) + " with an edition label");
        tally.RequireEach();
        Check.True(variants > 10_000 && tally.Threw > 10_000, "The generated titles must contain edition labels and text .NET refuses.");
    }

    private static void Kinds()
    {
        // A one-word title is evidence only for a trusted kind, so the answer shows how the kind was read.
        var tally = new Tally("title kinds");
        string[] kinds = ["source", "source-variant", "main-library", "matched-alias", "cached", "cached-title", "translated-en", "alias"];
        for (var unit = 0; unit < 65536; unit++)
        {
            var c = (char)unit;
            foreach (var kind in kinds)
                foreach (var changed in new[] { c + kind[1..], kind[..2] + c + kind[3..], c + kind, kind + c, char.ToUpperInvariant(kind[0]) + kind[1..^1] + c })
                    foreach (var title in new[] { "Berserk", "One Piece" })
                        tally.Same("IsMatchEvidenceTitle", title + "|" + changed, () => Flag(TextMatcherReference.IsMatchEvidenceTitle(title, changed)), () => Flag(TextMatcher.IsMatchEvidenceTitle(title, changed)));
        }
        tally.Finish("every UTF-16 unit at the start, inside, before and after eight kinds");
    }

    // ---- summaries and alternative titles ----

    private static string Description(BloodCorpus corpus, int index) => (index % 4) switch { 0 => corpus.AliasDescription(), _ => corpus.Summary() };

    private static void Summaries()
    {
        var tally = new Tally("summaries");
        long kept = 0, meaningful = 0;
        void Compare(string text)
        {
            var clean = Result(() => TextMatcherReference.CleanSummary(text));
            tally.Same("CleanSummary", text, clean, Result(() => TextMatcher.CleanSummary(text)));
            tally.Same("NormalizeDescription", text, () => TextMatcherReference.NormalizeDescription(text), () => TextMatcher.NormalizeDescription(text));
            var isMeaningful = Result(() => Flag(TextMatcherReference.IsMeaningfulSummary(text)));
            tally.Same("IsMeaningfulSummary", text, isMeaningful, Result(() => Flag(TextMatcher.IsMeaningfulSummary(text))));
            if (clean.Length > 0 && clean != Threw) kept++;
            if (isMeaningful == "true") meaningful++;
        }
        var fixtures = FixtureTexts().Where(text => text.Length is >= 20 and <= 6000).ToArray();
        foreach (var text in fixtures) Compare(text);
        var corpus = new BloodCorpus(Seed + 4);
        for (var i = 0; i < Generated; i++) Compare(Description(corpus, i));
        tally.Finish(Number(fixtures.Length) + " fixture texts, " + Number(Generated) + " generated descriptions, " + kept.ToString("N0", CultureInfo.InvariantCulture)
            + " kept text, " + meaningful.ToString("N0", CultureInfo.InvariantCulture) + " meaningful");
        tally.RequireEach();
        Check.True(meaningful > 20_000 && tally.Threw > 300);
    }

    private static void Aliases()
    {
        var tally = new Tally("alternative titles");
        long found = 0, withAliases = 0, most = 0;
        void Compare(string text)
        {
            var expected = Result(() => string.Join('\u0001', TextMatcherReference.ExtractAltTitles(text)));
            tally.Same("ExtractAltTitles", text, expected, Result(() => string.Join('\u0001', TextMatcher.ExtractAltTitles(text))));
            if (expected.Length == 0 || expected == Threw) return;
            var count = expected.Count(c => c == '\u0001') + 1;
            found += count; withAliases++; most = Math.Max(most, count);
        }
        var fixtures = FixtureTexts().Where(text => text.Length is >= 20 and <= 6000).ToArray();
        foreach (var text in fixtures) Compare(text);
        var corpus = new BloodCorpus(Seed + 9);
        for (var i = 0; i < Generated; i++) Compare(i % 8 == 0 ? corpus.Summary() : corpus.AliasDescription());
        Compare(""); Compare("Alternative titles:"); Compare("Alternative titles: A Tale of\nTwo Cities");
        tally.Finish(Number(fixtures.Length) + " fixture texts, " + Number(Generated) + " generated descriptions; " + withAliases.ToString("N0", CultureInfo.InvariantCulture)
            + " with alternative titles, " + found.ToString("N0", CultureInfo.InvariantCulture) + " titles in all, at most " + most + " in one");
        tally.RequireEach();
        Check.True(withAliases > 50_000 && most >= 25 && tally.Threw > 300, "The generated descriptions must list alternative titles (found in " + withAliases + ", at most " + most + ").");
    }

    private static void SourceSuffixes()
    {
        var tally = new Tally("source suffixes");
        var corpus = new BloodCorpus(Seed + 10);
        long stripped = 0;
        for (var i = 0; i < Generated; i++)
        {
            var sources = corpus.Sources();
            var title = corpus.Suffixed(sources);
            var names = i % 50 == 0 ? null : sources;
            var expected = Result(() => TextMatcherReference.StripKnownSourceSuffix(title, names));
            tally.Same("StripKnownSourceSuffix", title + "|" + string.Join("|", sources), expected, Result(() => TextMatcher.StripKnownSourceSuffix(title, names)));
            if (expected != Threw && expected.Length < title.Trim().Length - 2) stripped++;
        }
        tally.Finish(stripped.ToString("N0", CultureInfo.InvariantCulture) + " titles lost a suffix");
        tally.RequireEach();
        Check.True(stripped > 20_000, "Only " + stripped + " generated titles had a known source suffix.");
    }

    // ---- numbers ----

    private static void Numbers()
    {
        var tally = new Tally("numbers");
        var corpus = new BloodCorpus(Seed + 5);
        var titles = Enumerable.Range(0, 30_000).Select(_ => corpus.Title()).Where(title => title.Length < 400).ToArray();
        long positive = 0, similar = 0;
        for (var i = 0; i < Generated; i++)
        {
            // Normalized text (what the similarity numbers are defined on), now and then with doubled spaces.
            var left = corpus.Ascii(9);
            var right = i % 3 == 0 ? corpus.Variant(left).ToLowerInvariant() : corpus.Ascii(9);
            if (i % 40 == 0) { left = corpus.Ascii(120); right = corpus.Variant(left).ToLowerInvariant(); } // more than one 64-bit word of state
            if (i % 97 == 0) right = corpus.Title(); // text outside ASCII: both sides refuse it, or answer before they look at it
            var both = left + "|" + right;
            tally.Same("IndelSimilarity.Ratio", both, () => Bits(IndelSimilarityReference.Ratio(left, right)), () => Bits(IndelSimilarity.Ratio(left, right)));
            var ascii = System.Text.Ascii.IsValid(left) && System.Text.Ascii.IsValid(right);
            // TokenSet on text outside ASCII: the library always refuses it (see blood/README.md, behaviour changes); compared on ASCII.
            var tokenRight = ascii ? right : corpus.Ascii(9);
            tally.Same("IndelSimilarity.TokenSet", left + "|" + tokenRight, () => Bits(IndelSimilarityReference.TokenSet(left, tokenRight)), () => Bits(IndelSimilarity.TokenSet(left, tokenRight)));
            tally.Same("MissingWordPenalty", left + "|" + tokenRight, () => Bits(MatchScorerReference.MissingWordPenalty(left, tokenRight)), () => Bits(MatchScorer.MissingWordPenalty(left, tokenRight)));

            var a = titles[i % titles.Length];
            var b = i % 4 == 0 ? titles[(i * 7 + 3) % titles.Length] : corpus.Variant(a);
            var pair = a + "|" + b;
            var score = Result(() => Bits(MatchScorerReference.TitleScore(a, b)));
            if (score != Threw && !score.StartsWith("0 ", StringComparison.Ordinal)) positive++;
            tally.Same("TitleScore", pair, score, Result(() => Bits(MatchScorer.TitleScore(a, b))));
            tally.Same("TitleSimilarity", pair, () => Bits(TextMatcherReference.TitleSimilarity(a, b)), () => Bits(TextMatcher.TitleSimilarity(a, b)));
            tally.Same("AutomaticTitleSimilarity", pair, () => Bits(TextMatcherReference.AutomaticTitleSimilarity(a, b)), () => Bits(TextMatcher.AutomaticTitleSimilarity(a, b)));
            var x = i % 5 == 0 ? a : corpus.Creator();
            var y = i % 3 == 0 ? string.Join(' ', x.Split(' ').Reverse()) : i % 7 == 0 ? b : corpus.Creator();
            tally.Same("NameSimilarity", x + "|" + y, () => Bits(TextMatcherReference.NameSimilarity(x, y)), () => Bits(TextMatcher.NameSimilarity(x, y)));
            tally.Same("SamePerson", x + "|" + y, () => Flag(MatchScorerReference.SamePerson(x, y)), () => Flag(MatchScorer.SamePerson(x, y)));
        }
        // Descriptions: 12,000 texts (summaries and close variants of them), compared in 200,000 pairs.
        var summaries = new List<string>();
        for (var i = 0; i < 4_000; i++)
        {
            var summary = corpus.Summary();
            summaries.Add(summary);
            summaries.Add(summary + " " + corpus.Ascii(1 + i % 12));
            summaries.Add(i % 2 == 0 ? summary.Replace("the", "a", StringComparison.Ordinal) : summary.Length > 30 ? summary[..^(1 + i % 25)] : summary);
        }
        for (var i = 0; i < Generated; i++)
        {
            var left = summaries[i % summaries.Count];
            var right = (i % 3) switch { 0 => summaries[(i * 5 + 1) % summaries.Count], 1 => summaries[i / 3 * 3 % summaries.Count + 1], _ => summaries[i / 3 * 3 % summaries.Count + 2] };
            var expected = Result(() => Bits(TextMatcherReference.DescriptionSimilarity(left, right)));
            if (expected != Threw && !expected.StartsWith("0 ", StringComparison.Ordinal)) similar++;
            tally.Same("DescriptionSimilarity", left + "|" + right, expected, Result(() => Bits(TextMatcher.DescriptionSimilarity(left, right))));
            string?[] existing = (i % 6) switch
            {
                0 => [], 1 => [right], 2 => ["", right, null], 3 => [summaries[(i * 11) % summaries.Count], right, left],
                4 => [null, ""], _ => [right, summaries[(i * 13 + 5) % summaries.Count]],
            };
            tally.Same("BestDescriptionScore", left + "|" + string.Join("|", existing), () => Bits(TextMatcherReference.BestDescriptionScore(left, existing!)), () => Bits(TextMatcher.BestDescriptionScore(left, existing!)));
        }
        tally.Finish(positive.ToString("N0", CultureInfo.InvariantCulture) + " title scores above 0, " + similar.ToString("N0", CultureInfo.InvariantCulture) + " description similarities above 0");
        tally.RequireEach();
        Check.True(positive > 40_000 && similar > 20_000, "title scores above 0: " + positive + ", description similarities above 0: " + similar);
    }

    // ---- lists ----

    private static void Lists()
    {
        var tally = new Tally("title lists");
        var corpus = new BloodCorpus(Seed + 11);
        var titles = Enumerable.Range(0, 30_000).Select(_ => corpus.Title()).Where(title => title.Length < 300).ToArray();
        var summaries = Enumerable.Range(0, 4_000).Select(_ => corpus.Summary()).ToArray();
        long strong = 0, corroborated = 0;
        for (var i = 0; i < Generated; i++)
        {
            var (left, right) = corpus.Pair(titles, summaries);
            var input = string.Join(" | ", left.Titles) + " <> " + string.Join(" | ", right.Titles);
            var best = Result(() => { var (score, count) = TextMatcherReference.BestTitleScore(left.Titles, right.Titles); return Bits(score) + "/" + count; });
            tally.Same("BestTitleScore", input, best, Result(() => { var (score, count) = TextMatcher.BestTitleScore(left.Titles, right.Titles); return Bits(score) + "/" + count; }));
            if (best != Threw && !best.EndsWith("/0", StringComparison.Ordinal)) strong++;
            tally.Same("BestAutomaticTitleScore", input,
                () => { var (score, a, b) = TextMatcherReference.BestAutomaticTitleScore(left.Titles, right.Titles); return Bits(score) + "/" + a + "/" + b; },
                () => { var (score, a, b) = TextMatcher.BestAutomaticTitleScore(left.Titles, right.Titles); return Bits(score) + "/" + a + "/" + b; });
            var candidateAuthor = left.Authors.Count > 0 ? left.Authors[0] : "";
            var entryAuthor = right.Authors.Count > 0 ? right.Authors[0] : "";
            string[]? descriptions = (i % 5) switch { 0 => null, 1 => [], 2 => [right.Description, "", summaries[i % summaries.Length]], _ => [right.Description] };
            static string Text(MatchDecision decision) => Bits(decision.Score) + "|" + decision.Reason + "|" + Bits(decision.TitleScore) + "|" + Bits(decision.DescriptionScore);
            var released = Result(() => Text(TextMatcherReference.ScoreMatch(left.Titles, right.Titles, candidateAuthor, entryAuthor, left.Description, descriptions)));
            tally.Same("ScoreMatch", input, released, Result(() => Text(TextMatcher.ScoreMatch(left.Titles, right.Titles, candidateAuthor, entryAuthor, left.Description, descriptions))));
            if (released.Contains("+", StringComparison.Ordinal) || released.Contains("-author", StringComparison.Ordinal) || released.Contains("description>=90%", StringComparison.Ordinal)) corroborated++;
        }
        tally.Finish(strong.ToString("N0", CultureInfo.InvariantCulture) + " pairs with a title pair at 0.97 or above, " + corroborated.ToString("N0", CultureInfo.InvariantCulture)
            + " released scores changed by a description or an author");
        tally.RequireEach();
        Check.True(strong > 20_000 && corroborated > 20_000, "strong " + strong + ", corroborated " + corroborated);
    }

    // ---- candidates ----

    /// <summary>Now and then adds text .NET refuses to a creator or a description, or a cover fingerprint outside ASCII.</summary>
    private static (MatchCandidate Left, MatchCandidate Right) Spoil(Random random, (MatchCandidate Left, MatchCandidate Right) pair)
    {
        var (left, right) = pair;
        return random.Next(70) switch
        {
            0 => (left with { Authors = [.. left.Authors, "Broken \uD83D Name"] }, right),
            1 => (left, right with { Authors = [.. right.Authors, "Name\uFFFE", "Other Name"] }),
            2 => (left with { Description = left.Description + " \uDE00" }, right),
            3 => (left, right with { Description = "\uFFFE" + right.Description }),
            4 => (left with { Authors = ["Hiromu Arakawa, \uDC00"] }, right with { Authors = ["Arakawa Hiromu"] }),
            5 => (left with { CoverFingerprint = "ǅcover" }, right with { CoverFingerprint = "ǆCOVER" }),
            6 => (left with { CoverFingerprint = "\u212Aey" }, right with { CoverFingerprint = "key" }),
            7 => (left with { CoverFingerprint = "straße" }, right with { CoverFingerprint = "STRASSE" }),
            8 => (left with { CoverFingerprint = "é1" }, right with { CoverFingerprint = "É1" }),
            _ => pair,
        };
    }

    private static void Parts()
    {
        var tally = new Tally("editions, creators, options");
        var corpus = new BloodCorpus(Seed + 12);
        var random = new Random(Seed + 13);
        var titles = Enumerable.Range(0, 30_000).Select(_ => corpus.Title()).Where(title => title.Length < 300).ToArray();
        var summaries = Enumerable.Range(0, 2_000).Select(_ => corpus.Summary()).ToArray();
        var states = new SortedDictionary<string, long>(StringComparer.Ordinal);
        long diverge = 0;
        for (var i = 0; i < Generated; i++)
        {
            var (left, right) = Spoil(random, corpus.Pair(titles, summaries));
            var candidate = i % 2 == 0 ? left : right;
            var input = string.Join(" | ", candidate.Titles) + " hints " + candidate.ColorHint + "/" + candidate.MediaHint + "/" + candidate.Animated;
            tally.Same("ColorEdition", input, () => MatchScorerReference.ColorEdition(candidate), () => MatchScorer.ColorEdition(candidate));
            tally.Same("MediaEdition", input, () => MatchScorerReference.MediaEdition(candidate), () => MatchScorer.MediaEdition(candidate));
            tally.Same("IsAnimated", input, () => Flag(MatchScorerReference.IsAnimated(candidate)), () => Flag(MatchScorer.IsAnimated(candidate)));
            var options = corpus.Options();
            var names = string.Join(" | ", left.Authors) + " <> " + string.Join(" | ", right.Authors);
            var evidence = Result(() => { var (state, score) = MatchScorerReference.AuthorEvidence(left.Authors, right.Authors, options); return state + "/" + Bits(score); });
            tally.Same("AuthorEvidence", names, evidence, Result(() => { var (state, score) = MatchScorer.AuthorEvidence(left.Authors, right.Authors, options); return state + "/" + Bits(score); }));
            var stateName = evidence == Threw ? evidence : evidence[..evidence.IndexOf('/', StringComparison.Ordinal)];
            states[stateName] = states.GetValueOrDefault(stateName) + 1;
            var diverging = Result(() => Flag(MatchScorerReference.CreatorsDiverge(left.Authors, right.Authors)));
            if (diverging == "true") diverge++;
            tally.Same("CreatorsDiverge", names, diverging, Result(() => Flag(MatchScorer.CreatorsDiverge(left.Authors, right.Authors))));
            var settings = options ?? new MatchScoringOptions { Floor = random.NextDouble() * 2 - .5, GenericFloor = random.NextDouble() * 2 - .5, YearTolerance = random.Next(-5, 6) };
            tally.Same("MatchScoringOptions.Normalized", Options(settings), () => Options(settings.NormalizedReference()), () => Options(settings.Normalized()));
            // Hard rule 2: whatever is asked for, the floor the library works with is never below 0.94.
            Check.True(settings.Normalized().Floor >= MatchScorer.MinimumFloor && settings.Normalized().GenericFloor >= MatchScorer.GenericTitleFloor);
        }
        tally.Finish("author evidence: " + string.Join(", ", states.Select(item => item.Key + " " + item.Value.ToString("N0", CultureInfo.InvariantCulture))) + "; creators diverge " + diverge.ToString("N0", CultureInfo.InvariantCulture));
        tally.RequireEach();
        foreach (var state in new[] { "missing", "agree", "conflict", "neutral", Threw })
            Check.True(states.GetValueOrDefault(state) > 300, "Author evidence '" + state + "' was reached only " + states.GetValueOrDefault(state) + " times.");
        Check.True(diverge > 1_000);
    }

    private static void Decisions()
    {
        var tally = new Tally("decisions");
        long automatic = 0, floorPassed = 0, blocked = 0;
        var kinds = new SortedDictionary<string, long>(StringComparer.Ordinal);
        void Compare(MatchCandidate left, MatchCandidate right, MatchScoringOptions? options)
        {
            var input = string.Join(" | ", left.Titles) + " <> " + string.Join(" | ", right.Titles);
            ScoredMatchDecision? expected = null;
            var reference = Result(() => Decision(expected = MatchScorerReference.Score(left, right, options)));
            tally.Same("Score", input, reference, Result(() => Decision(MatchScorer.Score(left, right, options))));
            if (expected is null) return;
            if (expected.AutomaticMatch) automatic++;
            if (expected.FloorPassed) floorPassed++;
            if (expected.Blockers.Count > 0) blocked++;
            foreach (var item in expected.Blockers) kinds[item.Kind] = kinds.GetValueOrDefault(item.Kind) + 1;
            foreach (var item in expected.Evidence) kinds["+" + item.Kind] = kinds.GetValueOrDefault("+" + item.Kind) + 1;
        }

        // The labelled pairs of the scorer tests, the synthetic duplicate set and, when present, the owner's own set.
        var labelled = 0;
        foreach (var (a, b) in LabelledPairs())
        {
            Compare(a, b, null);
            Compare(b, a, new MatchScoringOptions { AlwaysRequireIdentityEvidence = true, RequiredAuthor = .9, RequiredSummary = .5 });
            labelled++;
        }

        var corpus = new BloodCorpus(Seed + 6);
        var random = new Random(Seed + 14);
        var titles = Enumerable.Range(0, 30_000).Select(_ => corpus.Title()).Where(title => title.Length < 300).ToArray();
        var summaries = Enumerable.Range(0, 4_000).Select(_ => corpus.Summary()).ToArray();
        for (var i = 0; i < Generated; i++)
        {
            var (left, right) = Spoil(random, corpus.Pair(titles, summaries));
            Compare(left, right, corpus.Options());
        }
        tally.Finish(Number(labelled) + " labelled pairs (both directions), " + Number(Generated) + " generated pairs (seed " + (Seed + 6) + "); automatic matches "
            + automatic.ToString("N0", CultureInfo.InvariantCulture) + ", floor passed " + floorPassed.ToString("N0", CultureInfo.InvariantCulture) + ", blocked "
            + blocked.ToString("N0", CultureInfo.InvariantCulture) + "; " + string.Join(", ", kinds.Select(kind => kind.Key + " " + kind.Value.ToString(CultureInfo.InvariantCulture))));
        tally.RequireEach();
        // The generated pairs must reach every kind of blocker and evidence the scorer knows.
        foreach (var kind in new[] { "edition-colour", "edition-media", "edition-animated", "author", "author-required", "year", "cover", "summary-required", "identity-evidence", "+title", "+author", "+year", "+cover", "+summary" })
            Check.True(kinds.GetValueOrDefault(kind) > 50, "The generated pairs reach '" + kind + "' only " + kinds.GetValueOrDefault(kind) + " times.");
        Check.True(automatic > 500 && floorPassed > 2_000 && tally.Threw > 2_000);
    }
}

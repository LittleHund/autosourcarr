using System.Diagnostics;
using System.Globalization;
using System.Text;
using AutoSourcarr.Core.BloodCore;
using AutoSourcarr.Core.Matching;
using AutoSourcarr.Core.Matching.Scoring;
using AutoSourcarr.Core.Sources;
using AutoSourcarr.Tests.BloodCore.Reference;
using Unidecode.NET;
using static AutoSourcarr.Tests.BloodCore.BloodParity;

namespace AutoSourcarr.Tests.BloodCore;

/// <summary>
/// The Blood boundary (blood/README.md): its rules, the building blocks of the library against .NET, what a caller
/// gets when the library does not answer, and what happens without the library. The ported functions themselves are
/// compared with the C# reference in <see cref="BloodFunctionParityTests"/>.
/// </summary>
public static class BloodParityTests
{
    private const uint Info = 1, TrapProbe = 2, TitleFacts = 10, Nfkc = 80, AsciiFold = 81, RegexFirst = 82, RegexReplace = 83, RegexSplit = 84;

    public static void Register(TestSuite suite)
    {
        suite.Add("blood parity: boundary version, table fingerprint, statuses, limits and the areas of operations", Boundary);
        suite.Add("blood parity: a trap inside the library is contained and reported, and the process goes on", Traps);
        suite.Add("blood parity: Unicode normalization (NFKC) equals .NET for every code point and for random sequences", Normalization);
        suite.Add("blood parity: transliteration equals Unidecode.NET for every code point", Transliteration);
        suite.Add("blood parity: every matching expression gives the same first match, replacement and split as .NET", Expressions);
        BloodFunctionParityTests.Register(suite);
        BloodMatchingParityTests.Register(suite);
        BloodCatalogueParityTests.Register(suite);
        BloodFilesParityTests.Register(suite);
        suite.Add("blood parity: concurrent calls from many threads give the same results", Concurrency);
        suite.Add("blood parity: a call the library does not answer is an error, never a match, and is counted and logged within bounds", Refusals);
        suite.Add("blood parity: text .NET cannot normalize throws where 0.6.2 threw and nowhere else", InvalidText);
        suite.Add("blood parity: the Status card names the library, its versions and its counters", StatusCard);
        suite.Add("blood parity: without a usable library nothing starts, and one message says what is wrong and where the library is expected", MissingLibrary);
    }

    private static string Title(string text) => new TitleFacts(Ok(TitleFacts, (ref WireWriter writer) => writer.Text(text))).Normalized;

    // ---- the boundary ----

    private static void Boundary()
    {
        var info = new WireReader(Ok(Info, (ref WireWriter _) => { }));
        var version = info.Ascii(); var tables = info.Ascii();
        Check.True(version.Length > 0 && info.AtEnd);
        // The library must have been generated from exactly the expressions, classes and tables the reference code has,
        // and the app must expect exactly that library.
        Check.Equal(BloodTableGenerator.Fingerprint(), tables);
        Check.Equal(BloodTableGenerator.Fingerprint(), BloodCoreLibrary.ExpectedTables);
        var status = MatchingCore.Status();
        Check.True(status.Ready && status.LibraryVersion == version && status.Tables == tables && status.BoundaryVersion == BloodCoreLibrary.ExpectedAbi);
        // The known answers of the start-up self-check are the reference's answers.
        foreach (var (title, normalized) in MatchingCore.KnownTitles) Check.Equal(TextMatcherReference.NormalizeTitle(title), normalized);

        // Operation numbers: unknown ones are refused in every area, and every area answers its probe.
        foreach (var unknown in new uint[] { 0, 3, 9, 29, 49, 58, 79, 87, 99, 101, 199, 201, 299, 301, 399, 400, 9999, uint.MaxValue })
            Check.Equal(BloodCoreLibrary.UnknownOperation, Call(unknown, default(ReadOnlySpan<byte>), out _, out _));
        foreach (var area in new uint[] { 100, 200, 300 })
            Check.Equal(area, new WireReader(Ok(area, (ref WireWriter _) => { })).UInt32());

        // Malformed requests are refused, not guessed at.
        Check.Equal(BloodCoreLibrary.BadInput, Call(TitleFacts, [1, 0, 0, 0, 0x41], out _, out _)); // half a UTF-16 unit
        Check.Equal(BloodCoreLibrary.BadInput, Call(TitleFacts, [5, 0, 0, 0, 0x41, 0], out _, out _)); // shorter than its length
        Check.Equal(BloodCoreLibrary.BadInput, Call(TitleFacts, [1, 0, 0, 0, 0x41, 0, 7], out _, out _)); // trailing byte
        Check.Equal(BloodCoreLibrary.BadInput, Call(50, [1, 2, 3], out _, out _));
        Check.Equal(BloodCoreLibrary.BadInput, Call(Info, [0], out _, out _));
        Check.Equal(BloodCoreLibrary.BadInput, Call(RegexFirst, [0xFF, 0xFF, 0, 0, 0, 0, 0, 0], out _, out _)); // no such expression
        // A prepared record that the library did not write: flags it does not know, text outside ASCII, an edition out of range.
        var record = TextMatcher.Facts("One Piece").Record;
        byte[] Changed(int at, byte value) { var copy = (byte[])record.Clone(); copy[at] = value; return [.. copy, .. record]; }
        Check.Equal(BloodCoreLibrary.Ok, Call(51, [.. record, .. record], out _, out _));
        Check.Equal(BloodCoreLibrary.BadInput, Call(51, Changed(0, 0xFF), out _, out _));
        Check.Equal(BloodCoreLibrary.BadInput, Call(51, Changed(1, 3), out _, out _));
        Check.Equal(BloodCoreLibrary.BadInput, Call(51, Changed(7, 0xC3), out _, out _));
        Check.Equal(BloodCoreLibrary.BadInput, Call(51, record, out _, out _));
        Check.Equal(BloodCoreLibrary.Limit, Call(TitleFacts, new byte[BloodCoreLibrary.MaximumRequest + 1], out _, out _));

        // A reply larger than the first buffer: the library says how much it needs and the second call succeeds.
        var longTitle = string.Join(' ', Enumerable.Repeat("long", 5000));
        Check.Equal(TextMatcherReference.NormalizeTitle(longTitle), Title(longTitle));
        // An expression that needs more steps than the library allows is refused, not left running.
        var hostile = new string('-', 60000) + "|";
        var hostileStatus = Call(RegexFirst, (ref WireWriter writer) => { writer.UInt32((uint)PatternIndex("SOURCE_SUFFIX_SEPARATOR_RE")); writer.Text(hostile); }, out _, out _);
        Check.True(hostileStatus is BloodCoreLibrary.Limit or BloodCoreLibrary.Ok, "hostile expression input answered status " + hostileStatus);
    }

    private static void Traps()
    {
        var before = MatchingCore.SnapshotCounters();
        foreach (var (kind, name) in new[] { ((byte)1, "bounds_check"), ((byte)2, "integer_overflow"), ((byte)3, "division_by_zero") })
        {
            var status = Call(TrapProbe, [kind], out var reply, out var trap);
            Check.Equal(BloodCoreLibrary.Trapped, status);
            Check.Equal(0, reply.Length);
            Check.True(trap is not null && trap.Contains(name, StringComparison.Ordinal), "trap text: " + trap);
            // The library keeps working on this thread after a trap.
            Check.Equal("after the trap", Title("After the Trap!"));
        }
        Check.Equal(BloodCoreLibrary.Ok, Call(TrapProbe, [0], out _, out var none));
        Check.True(none is null);
        // Traps on other threads, at the same time as ordinary calls.
        var failures = 0;
        Parallel.For(0, 64, new ParallelOptions { MaxDegreeOfParallelism = 16 }, i =>
        {
            for (var round = 0; round < 200; round++)
            {
                var trapped = Call(TrapProbe, [(byte)(1 + (i + round) % 3)], out _, out var text) == BloodCoreLibrary.Trapped && text is not null;
                var fine = Title("Title " + i) == "title " + i.ToString(CultureInfo.InvariantCulture);
                if (!trapped || !fine) Interlocked.Increment(ref failures);
            }
        });
        Check.Equal(0, failures);
        // Through the app's own call path a trap is an error for the caller, counted as a trap.
        var error = Check.Throws<MatchingCoreException>(() => MatchingCore.Call(TrapProbe, "trap probe", [1]));
        Check.True(error.Message.Contains("internal fault", StringComparison.Ordinal) && !error.Message.Contains("bounds_check", StringComparison.Ordinal), error.Message);
        Check.Equal(1L, MatchingCore.Status().Traps - before[3]);
        MatchingCore.RestoreCounters(before);
    }

    // ---- building blocks ----

    private static string NfkcOf(string text)
    {
        var status = Call(Nfkc, (ref WireWriter writer) => writer.Text(text), out var reply, out var trap);
        if (status == BloodCoreLibrary.InvalidText) return Threw;
        if (status != BloodCoreLibrary.Ok) throw new InvalidOperationException("NFKC answered status " + status + " " + trap);
        return new WireReader(reply).Text();
    }

    private static void Normalization()
    {
        var tally = new Tally("NFKC");
        // Every UTF-16 unit on its own (surrogates and U+FFFE included: .NET refuses them), then every other code point.
        for (var unit = 0; unit < 65536; unit++)
        {
            var text = ((char)unit).ToString();
            tally.Same("nfkc", text, Result(() => text.Normalize(NormalizationForm.FormKC)), NfkcOf(text));
        }
        for (var codePoint = 0x10000; codePoint <= 0x10FFFF; codePoint++)
        {
            var text = char.ConvertFromUtf32(codePoint);
            tally.Same("nfkc", text, Result(() => text.Normalize(NormalizationForm.FormKC)), NfkcOf(text));
        }
        var corpus = new BloodCorpus(Seed + 1);
        for (var i = 0; i < 300_000; i++)
        {
            var text = i % 25 == 0 ? corpus.Title() : corpus.CodePoints(1 + i % 9);
            if (text.Length > 400) continue;
            tally.Same("nfkc", text, Result(() => text.Normalize(NormalizationForm.FormKC)), NfkcOf(text));
        }
        tally.Finish("tables: Unicode " + BloodTableGenerator.NormalizationUnicodeVersion);
        Check.True(tally.Threw > 2_049, "Text .NET refuses must be part of the comparison.");
    }

    private static string FoldOf(string text) => new WireReader(Ok(AsciiFold, (ref WireWriter writer) => writer.Text(text))).Ascii();

    private static bool Normalizable(string text)
    {
        try { _ = text.Normalize(NormalizationForm.FormKC); return true; }
        catch (ArgumentException) { return false; }
    }

    private static void Transliteration()
    {
        // The library transliterates only text it has normalized, so only text .NET accepts is compared.
        var tally = new Tally("Unidecode");
        for (var codePoint = 0; codePoint <= 0x10FFFF; codePoint++)
        {
            if (codePoint is >= 0xD800 and <= 0xDFFF or 0xFFFE) continue;
            var text = char.ConvertFromUtf32(codePoint);
            tally.Same("unidecode", text, Unidecoder.Unidecode(text, UnidecodeAlgorithm.Complete, null).ToLowerInvariant(), FoldOf(text));
        }
        var corpus = new BloodCorpus(Seed + 2);
        for (var i = 0; i < 100_000; i++)
        {
            var text = corpus.CodePoints(1 + i % 12);
            if (!Normalizable(text)) continue;
            tally.Same("unidecode", text, Unidecoder.Unidecode(text, UnidecodeAlgorithm.Complete, null).ToLowerInvariant(), FoldOf(text));
        }
        tally.Finish();
    }

    private static int PatternIndex(string name)
    {
        var patterns = BloodTableGenerator.Patterns();
        for (var i = 0; i < patterns.Count; i++) if (patterns[i].Name == name) return i;
        throw new InvalidOperationException("No expression " + name);
    }

    private static readonly string[] Extra = [" ", "  ", "\n", "(", ")", "[", "]", ":", "-", "*", "**", "<", ">", "/", "!", "?", "~", "（", "）", "【", "】", "'", "’", "&", ".", ",", "|", "–", "—", "•", "_", "x", "a b", "\uD83D", "\uDE00", "\uFFFE"];

    private static void Expressions()
    {
        // Text with a surrogate without its partner crosses the boundary now and is matched unit by unit, as .NET does.
        var tally = new Tally("expressions");
        var corpus = new BloodCorpus(Seed + 3);
        var patterns = BloodTableGenerator.Patterns();
        long matches = 0, fewest = long.MaxValue;
        for (var index = 0; index < patterns.Count; index++)
        {
            var (name, regex) = patterns[index];
            var pattern = (uint)index;
            var matchedBefore = matches;
            for (var round = 0; round < 6100; round++)
            {
                var text = corpus.NearPattern(regex, Extra);
                var expected = regex.Match(text);
                var reader = new WireReader(Ok(RegexFirst, (ref WireWriter writer) => { writer.UInt32(pattern); writer.Text(text); }));
                var found = reader.Byte() == 1;
                static string Describe(bool success, int start, int length, int groupStart, int groupLength) =>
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
                if (round % 4 != 0) continue;
                tally.Same(name + ".Replace", text, regex.Replace(text, "_"),
                    new WireReader(Ok(RegexReplace, (ref WireWriter writer) => { writer.UInt32(pattern); writer.Bool(false); writer.Text(text); writer.Text("_"); })).Text());
                if (regex.GetGroupNumbers().Length > 1)
                    tally.Same(name + ".Replace$1", text, regex.Replace(text, "$1"),
                        new WireReader(Ok(RegexReplace, (ref WireWriter writer) => { writer.UInt32(pattern); writer.Bool(true); writer.Text(text); writer.Text(""); })).Text());
                else
                {
                    var split = new WireReader(Ok(RegexSplit, (ref WireWriter writer) => { writer.UInt32(pattern); writer.Text(text); }));
                    var parts = new string[split.UInt32()];
                    for (var i = 0; i < parts.Length; i++) parts[i] = split.Text();
                    tally.Same(name + ".Split", text, string.Join('\u0001', regex.Split(text)), string.Join('\u0001', parts));
                }
            }
            fewest = Math.Min(fewest, matches - matchedBefore);
        }
        tally.Finish(patterns.Count + " expressions, " + matches.ToString("N0", CultureInfo.InvariantCulture) + " of the texts matched (fewest for one expression: " + fewest + ")");
        Check.True(fewest >= 40 && tally.Compared > Generated, "The generated texts must match every expression often enough to exercise it.");
    }

    // ---- threads ----

    private static void Concurrency()
    {
        var corpus = new BloodCorpus(Seed + 7);
        var titles = Enumerable.Range(0, 4_000).Select(_ => corpus.Title()).Where(title => title.Length < 300).ToArray();
        var summaries = Enumerable.Range(0, 500).Select(_ => corpus.Summary()).ToArray();
        // Expected answers, worked out on one thread by the reference.
        var normalized = titles.Select(title => Result(() => TextMatcherReference.NormalizeTitle(title))).ToArray();
        var pairs = Enumerable.Range(0, 2_000).Select(_ => corpus.Pair(titles, summaries)).ToArray();
        var decisions = pairs.Select(pair => Result(() => Decision(MatchScorerReference.Score(pair.Left, pair.Right, null)))).ToArray();
        var refused = decisions.Count(decision => decision == Threw);
        long wrongTitle = 0, wrongDecision = 0, wrongAgain = 0, calls = 0;
        var threads = Math.Max(32, Environment.ProcessorCount);
        var before = MatchingCore.SnapshotCounters();

        // Straight into the library (no cache on the way), and through the app's public method (shared caches).
        bool TitleRight(int i, bool direct) => Result(() => direct ? BloodText.Title(titles[i]).Normalized : TextMatcher.NormalizeTitle(titles[i])) == normalized[i];
        bool DecisionRight(int i) => Result(() => Decision(MatchScorer.Score(pairs[i].Left, pairs[i].Right, null))) == decisions[i];
        void Run(bool withTitles, bool withDecisions, bool clearing)
        {
            var workers = Enumerable.Range(0, threads).Select(worker => new Thread(() =>
            {
                for (var round = 0; round < 3; round++)
                {
                    for (var i = worker; withTitles && i < titles.Length; i++)
                    {
                        Interlocked.Increment(ref calls);
                        var direct = (i + worker) % 2 == 0;
                        if (TitleRight(i, direct)) continue;
                        Interlocked.Increment(ref wrongTitle);
                        if (!TitleRight(i, direct)) Interlocked.Increment(ref wrongAgain);
                    }
                    for (var i = worker % 7; withDecisions && i < pairs.Length; i++)
                    {
                        Interlocked.Increment(ref calls);
                        // One thread in eight keeps emptying the caches, so prepared records are made again while others use them.
                        if (clearing && worker % 8 == 0 && i % 50 == 0) TextMatcher.ClearCaches();
                        if (DecisionRight(i)) continue;
                        Interlocked.Increment(ref wrongDecision);
                        if (!DecisionRight(i)) Interlocked.Increment(ref wrongAgain);
                    }
                }
            })).ToArray();
            foreach (var worker in workers) worker.Start();
            foreach (var worker in workers) worker.Join();
        }

        var watch = Stopwatch.StartNew();
        Run(withTitles: true, withDecisions: false, clearing: false);
        Run(withTitles: false, withDecisions: true, clearing: false);
        Run(withTitles: true, withDecisions: true, clearing: true);
        // Thread-pool use as the app does it, and short-lived threads coming and going.
        Parallel.For(0, 20_000, i => { Interlocked.Increment(ref calls); if (!TitleRight(i % titles.Length, true)) Interlocked.Increment(ref wrongTitle); });
        for (var i = 0; i < 300; i++)
        {
            var index = i;
            var thread = new Thread(() => { Interlocked.Increment(ref calls); if (!TitleRight(index, true)) Interlocked.Increment(ref wrongTitle); });
            thread.Start(); thread.Join();
        }
        var after = MatchingCore.Status();
        Console.WriteLine("blood parity [concurrency]: " + threads + " threads, " + calls.ToString("N0", CultureInfo.InvariantCulture) + " comparisons in "
            + watch.ElapsedMilliseconds.ToString("N0", CultureInfo.InvariantCulture) + " ms (" + (after.Calls - before[0]).ToString("N0", CultureInfo.InvariantCulture)
            + " library calls); wrong titles " + wrongTitle + ", wrong decisions " + wrongDecision + ", still wrong when asked again " + wrongAgain + "; " + refused + " of "
            + pairs.Length + " pairs are text .NET refuses (both sides must throw)");
        Check.Equal(0L, wrongTitle + wrongDecision);
        Check.Equal(0L, after.Refused - before[2] + after.Traps - before[3]);
        Check.True(threads >= 32 && refused > 0);
    }

    // ---- when the library does not answer ----

    private static void Refusals()
    {
        var lines = new List<string>();
        var before = MatchingCore.SnapshotCounters();
        try
        {
            MatchingCore.SetLog(line => { lock (lines) lines.Add(line); });
            // Lines that waited for a sink (written by earlier tests that provoke a refusal or trap while no log is
            // attached) arrive first; they are shown, not counted here.
            lock (lines)
            {
                foreach (var waiting in lines) Console.WriteLine("blood parity [refusals]: line waiting from an earlier test: " + waiting);
                lines.Clear();
            }
            // Over the size limit (8 MiB of request): no answer, an error for the caller. 0.6.2 answered such text in C#.
            var huge = new string('a', BloodCoreLibrary.MaximumRequest / 2 + 16);
            var error = Check.Throws<MatchingCoreException>(() => TextMatcher.NormalizeTitle(huge));
            Check.True(error.Message.Contains("size limit", StringComparison.Ordinal), error.Message);
            Check.Throws<MatchingCoreException>(() => MatchScorer.Score(new() { Titles = [huge] }, new() { Titles = ["One Piece"] }));
            Check.Throws<MatchingCoreException>(() => TextMatcher.TitleSimilarity(huge, "One Piece"));
            Check.Throws<MatchingCoreException>(() => TextMatcher.ExtractAltTitles("Alternative titles: " + huge));
            // The automatic gates get the same error: no decision exists, so nothing is merged or attached.
            var snapshot = new System.Text.Json.Nodes.JsonObject { ["titles"] = new System.Text.Json.Nodes.JsonArray(huge) };
            var (gateLeft, gateRight) = ScoredAutomaticMatchGate.Candidates(snapshot, snapshot);
            Check.Throws<MatchingCoreException>(() => MatchScorer.Score(gateLeft, gateRight));
            // A failed call is not kept: the next ordinary call works, and the same text fails again (nothing was cached).
            Check.Equal("one piece", TextMatcher.NormalizeTitle("One Piece"));
            Check.Throws<MatchingCoreException>(() => TextMatcher.NormalizeTitle(huge));
            // Hard rule 3: this is the app's own failure, never a source outage or a missing title.
            Check.True(SourceResultTracker.IsLocal(error) && SourceResultTracker.IsLocal(new AggregateException(error)));
            Check.True(!SourceResultTracker.IsLocal(new InvalidOperationException("other")));

            var counted = MatchingCore.Status();
            Check.Equal(6L, counted.Refused - before[2]);
            Check.Equal(0L, counted.Traps - before[3]);
            lock (lines)
            {
                Check.Equal(6, lines.Count);
                Check.True(lines[0].Contains("title facts was not answered", StringComparison.Ordinal) && lines[0].Contains("sha256:", StringComparison.Ordinal)
                    && lines[0].Contains("Nothing was matched", StringComparison.Ordinal), lines[0]);
                Check.True(lines.All(line => !line.Contains("aaaa", StringComparison.Ordinal)), "the text itself is not logged");
                lines.Clear();
            }
            // Counting goes on without limit; at most MaximumLogLines lines are logged per start.
            for (var i = 0; i < MatchingCore.MaximumLogLines + 60; i++)
                Check.Throws<MatchingCoreException>(() => MatchingCore.Call(9999, "probe " + i, default));
            Check.Equal(6L + MatchingCore.MaximumLogLines + 60, MatchingCore.Status().Refused - before[2]);
            lock (lines)
            {
                Check.True(lines.Count <= MatchingCore.MaximumLogLines, lines.Count + " lines logged");
                Check.True(lines[^1].Contains("further lines are not logged", StringComparison.Ordinal), lines[^1]);
            }
        }
        finally
        {
            MatchingCore.SetLog(null);
            // The provoked refusals are not refusals of this run.
            MatchingCore.RestoreCounters(before);
        }
    }

    private static void InvalidText()
    {
        const string broken = "broken \uD83D title", marker = "marker \uFFFE";
        var before = MatchingCore.Status();
        // Thrown as before (0.6.2: ArgumentException from string.Normalize) ...
        Check.Throws<ArgumentException>(() => TextMatcher.NormalizeTitle(broken));
        Check.Throws<ArgumentException>(() => TextMatcher.NormalizeTitle(marker));
        Check.Throws<ArgumentException>(() => TextMatcher.TitleColorVariant(broken));
        Check.Throws<ArgumentException>(() => TextMatcher.CleanSummary(marker));
        Check.Throws<ArgumentException>(() => TextMatcher.TitleSimilarity("One Piece", broken));
        Check.Throws<ArgumentException>(() => MatchScorer.Score(new() { Titles = ["broken \uDE00 title"] }, new() { Titles = ["other"] }));
        Check.Throws<ArgumentException>(() => MatchScorer.Score(new() { Titles = ["A"], Authors = [broken] }, new() { Titles = ["B"], Authors = ["Name"] }));
        Check.Throws<ArgumentException>(() => MatchScorer.Score(new() { Titles = ["A"], Description = marker }, new() { Titles = ["B"], Description = "Some other description." }));
        Check.Throws<ArgumentException>(() => TextMatcher.ExtractAltTitles("Alternative titles: " + broken));
        Check.Throws<ArgumentNullException>(() => MatchScorer.Score(null!, new()));
        // ... and not where 0.6.2 did not look at the text: the same answers as the reference.
        Check.Equal(TextMatcherReference.LooksEnglish(broken), TextMatcher.LooksEnglish(broken));
        Check.Equal(0d, TextMatcher.TitleSimilarity("N/A", broken)); // the first title is not meaningful: the second is never read
        Check.True(MatchScorer.Score(new() { Titles = ["Attack on Titan"], Year = 2009, Description = marker }, new() { Titles = ["ATTACK ON TITAN"], Year = 2009 }).AutomaticMatch);
        Check.True(!MatchScorer.Score(new() { Titles = ["Attack on Titan"], Authors = [broken] }, new() { Titles = ["Attack on Titan"] }).Blockers.Any());
        Check.Equal("novel", MatchScorer.MediaEdition(new() { Titles = [broken, "Title (Light Novel)"] }));
        Check.Equal("colored", MatchScorer.ColorEdition(new() { Titles = [broken], ColorHint = "colored" }));
        Check.True(TextMatcher.IsAliasFragment(" \t- ") && TextMatcher.ExtractAltTitles(broken).Count == 0);
        // Such text is counted on its own; it is neither a refused call nor a trap.
        var after = MatchingCore.Status();
        Check.True(after.InvalidText - before.InvalidText >= 9 && after.Refused == before.Refused && after.Traps == before.Traps);
    }

    private static void StatusCard()
    {
        var card = AutoSourcarr.Api.ApplicationRuntime.BloodCoreService();
        var message = card["message"]!.GetValue<string>();
        var status = MatchingCore.Status();
        Check.Equal("Matching core", card["label"]!.GetValue<string>());
        Check.Equal("running", card["state"]!.GetValue<string>());
        Check.True(message.Contains("Blood library " + status.LibraryVersion, StringComparison.Ordinal) && message.Contains("boundary version 2", StringComparison.Ordinal)
            && message.Contains("tables " + status.Tables![..12], StringComparison.Ordinal) && message.Contains("calls answered", StringComparison.Ordinal)
            && message.Contains(" 0 refused, 0 trapped", StringComparison.Ordinal), message);
        var before = MatchingCore.SnapshotCounters();
        try
        {
            Check.Throws<MatchingCoreException>(() => MatchingCore.Call(9999, "probe", default));
            Check.Throws<MatchingCoreException>(() => MatchingCore.Call(TrapProbe, "trap probe", [2]));
            card = AutoSourcarr.Api.ApplicationRuntime.BloodCoreService();
            Check.Equal("degraded", card["state"]!.GetValue<string>());
            Check.True(card["message"]!.GetValue<string>().Contains(" 1 refused, 1 trapped", StringComparison.Ordinal), card["message"]!.GetValue<string>());
        }
        finally { MatchingCore.RestoreCounters(before); }
    }

    // ---- without the library ----

    private static (int ExitCode, string Output) Child(string assembly, string? library, params string[] arguments)
    {
        using var temp = new Sandbox();
        var start = new ProcessStartInfo(Environment.ProcessPath!) { WorkingDirectory = temp.Path, UseShellExecute = false, CreateNoWindow = true, RedirectStandardOutput = true, RedirectStandardError = true };
        start.ArgumentList.Add("exec"); start.ArgumentList.Add("--runtimeconfig");
        start.ArgumentList.Add(Path.Combine(AppContext.BaseDirectory, "AutoSourcarr.Tests.runtimeconfig.json"));
        start.ArgumentList.Add("--depsfile"); start.ArgumentList.Add(Path.Combine(AppContext.BaseDirectory, "AutoSourcarr.Tests.deps.json"));
        start.ArgumentList.Add(assembly);
        foreach (var argument in arguments) start.ArgumentList.Add(argument);
        start.Environment[BloodCoreLibrary.LibraryPathVariable] = library ?? Path.Combine(temp.Path, "no-such-library");
        // The app itself refuses to start outside its Linux image unless a development source host is named.
        start.Environment["AUTOSOURCARR_SOURCE_HOST_JAR"] = Path.Combine(temp.Path, "no-source-host.jar");
        using var child = Process.Start(start) ?? throw new InvalidOperationException("The child process did not start.");
        var error = child.StandardError.ReadToEndAsync();
        var output = child.StandardOutput.ReadToEnd() + error.GetAwaiter().GetResult();
        child.WaitForExit();
        var files = Directory.EnumerateFileSystemEntries(temp.Path).Select(Path.GetFileName).ToArray();
        if (files.Length > 0) output += "\nFILES WRITTEN: " + string.Join(", ", files);
        return (child.ExitCode, output);
    }

    private static void MissingLibrary()
    {
        var tests = typeof(BloodParityTests).Assembly.Location;
        var app = typeof(AutoSourcarr.Api.ApplicationRuntime).Assembly.Location;
        // The library file is missing.
        var probe = Child(tests, null, "--blood-missing-probe", "missing");
        Check.True(probe.ExitCode == 0, "probe exit " + probe.ExitCode + ": " + probe.Output);
        // A file that is not the library (here: a .NET assembly, which loads but has none of the exports, or does not load).
        probe = Child(tests, typeof(Unidecoder).Assembly.Location, "--blood-missing-probe", "foreign");
        Check.True(probe.ExitCode == 0, "probe exit " + probe.ExitCode + ": " + probe.Output);
        // The test runner itself stops at once with one line instead of running any test.
        var run = Child(tests, null, "--filter", "matching");
        Check.True(run.ExitCode == 2 && run.Output.Contains("The tests cannot run: The matching core library", StringComparison.Ordinal) && !run.Output.Contains("PASS", StringComparison.Ordinal), run.Output);
        // The app: one line, exit code 78 (as for a configuration it cannot read), nothing written, before any configuration is read.
        var started = Child(app, null);
        Check.True(started.ExitCode == 78, "app exit " + started.ExitCode + ": " + started.Output);
        var message = started.Output.Trim();
        Check.True(message.StartsWith("AutoSourcarr cannot start: The matching core library (" + BloodCoreLibrary.FileName + ") cannot be used: the file is missing. It is expected at ", StringComparison.Ordinal)
            && message.Contains("no-such-library", StringComparison.Ordinal) && message.Contains("sh blood/build.sh", StringComparison.Ordinal) && !message.Contains('\n'), message);
    }

    /// <summary>Child process of <see cref="MissingLibrary"/>: the library path points nowhere, or at a file that is not the library.</summary>
    public static int MissingLibraryProbe(string kind)
    {
        var expected = kind == "missing" ? "the file is missing" : "the file ";
        MatchingCoreUnavailableException? first = null;
        try { MatchingCore.EnsureReady(); return 3; }
        catch (MatchingCoreUnavailableException error) { first = error; }
        if (!first.Message.Contains(expected, StringComparison.Ordinal) || !first.Message.Contains(BloodCoreLibrary.ExpectedPath, StringComparison.Ordinal)) { Console.Error.WriteLine(first.Message); return 4; }
        if (kind == "foreign" && !first.Message.Contains("could not be loaded", StringComparison.Ordinal) && !first.Message.Contains("not the AutoSourcarr matching core", StringComparison.Ordinal)) { Console.Error.WriteLine(first.Message); return 5; }
        // No operation has an answer: each one reports the same problem; none returns a value that could pass for "no match".
        Func<object?>[] operations =
        [
            () => TextMatcher.NormalizeTitle("SPY×FAMILY"), () => TextMatcher.TitleSimilarity("a b", "a b"), () => TextMatcher.ExtractAltTitles("Alternative titles: X Y"),
            () => MatchScorer.Score(new() { Titles = ["Attack on Titan"], Year = 2009 }, new() { Titles = ["ATTACK ON TITAN"], Year = 2009 }),
            () => MatchScoringOptions.Default.Normalized(), () => TextMatcher.LooksEnglish("abc"),
        ];
        foreach (var operation in operations)
        {
            try { operation(); return 6; }
            catch (MatchingCoreUnavailableException error) { if (error.Message != first.Message) return 7; }
        }
        var status = MatchingCore.Status();
        return !status.Ready && status.Message == first.Message && status.Calls == 0 ? 0 : 8;
    }

    /// <summary>Prints the reference's answers for the titles of the start-up self-check (after the tables or the titles change).</summary>
    public static int PrintKnownAnswers()
    {
        foreach (var (title, _) in MatchingCore.KnownTitles)
            Console.WriteLine("(\"" + title + "\", \"" + TextMatcherReference.NormalizeTitle(title) + "\"),");
        return 0;
    }

    // ---- measurements (tool mode --blood-measure) ----

    public static int Measure(TextWriter output)
    {
        try { MatchingCore.EnsureReady(); }
        catch (MatchingCoreUnavailableException error) { output.WriteLine(error.Message); return 2; }
        // The same inputs as piece 1 measured (seed + 8): 2,000 titles, 2,000 candidate pairs both implementations answer.
        var corpus = new BloodCorpus(Seed + 8);
        var titles = Enumerable.Range(0, 6_000).Select(_ => corpus.Title()).Where(title => title.Length is > 0 and < 120 && Normalizable(title)).Take(2_000).ToArray();
        var summaries = Enumerable.Range(0, 400).Select(_ => corpus.Summary()).ToArray();
        var pairs = Enumerable.Range(0, 4_000).Select(_ => corpus.Pair(titles, summaries))
            .Where(pair => Result(() => Decision(MatchScorerReference.Score(pair.Left, pair.Right, null))) != Threw).Take(2_000).ToArray();
        var plainPairs = pairs.Select(pair => (Left: pair.Left with { Description = "" }, Right: pair.Right with { Description = "" })).ToArray();
        output.WriteLine($"inputs: {titles.Length} titles (average {titles.Average(title => title.Length):F1} UTF-16 units), {pairs.Length} candidate pairs "
            + $"(average {pairs.Average(pair => pair.Left.Titles.Count + pair.Right.Titles.Count):F1} titles per pair, {pairs.Count(pair => pair.Left.Description.Length > 0 && pair.Right.Description.Length > 0)} with two summaries)");
        foreach (var pair in pairs)
            if (Decision(MatchScorerReference.Score(pair.Left, pair.Right, null)) != Decision(MatchScorer.Score(pair.Left, pair.Right, null))) { output.WriteLine("The two implementations differ on a measured pair."); return 1; }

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
        var empty = Array.Empty<byte>();
        output.WriteLine($"empty call through the boundary (info):            {Nanoseconds(5, 200_000, () => { for (var i = 0; i < 200_000; i++) sink += BloodCoreLibrary.Call(1, empty, out _, out _); }),10:F0} ns");
        output.WriteLine($"NormalizeTitle, C# reference, no cache:            {Nanoseconds(7, titles.Length, () => { foreach (var title in titles) { TextMatcherReference.ClearCaches(); sink += TextMatcherReference.NormalizeTitle(title).Length; } }),10:F0} ns per call");
        output.WriteLine($"NormalizeTitle, Blood incl. boundary, no cache:    {Nanoseconds(7, titles.Length, () => { foreach (var title in titles) sink += BloodText.Title(title).Normalized.Length; }),10:F0} ns per call");
        output.WriteLine("Score, caches warm (as the app runs):");
        output.WriteLine($"  C# reference (0.6.2):                            {Nanoseconds(7, pairs.Length, () => { foreach (var pair in pairs) sink += MatchScorerReference.Score(pair.Left, pair.Right, null).Evidence.Count; }),10:F0} ns per call");
        output.WriteLine($"  Blood (the app):                                 {Nanoseconds(7, pairs.Length, () => { foreach (var pair in pairs) sink += MatchScorer.Score(pair.Left, pair.Right, null).Evidence.Count; }),10:F0} ns per call");
        output.WriteLine("Score, caches emptied before every call:");
        output.WriteLine($"  C# reference (0.6.2):                            {Nanoseconds(3, pairs.Length, () => { foreach (var pair in pairs) { TextMatcherReference.ClearCaches(); sink += MatchScorerReference.Score(pair.Left, pair.Right, null).Evidence.Count; } }),10:F0} ns per call");
        output.WriteLine($"  Blood (the app):                                 {Nanoseconds(3, pairs.Length, () => { foreach (var pair in pairs) { TextMatcher.ClearCaches(); sink += MatchScorer.Score(pair.Left, pair.Right, null).Evidence.Count; } }),10:F0} ns per call");
        output.WriteLine("Score without summaries, caches warm:");
        output.WriteLine($"  C# reference (0.6.2):                            {Nanoseconds(7, pairs.Length, () => { foreach (var pair in plainPairs) sink += MatchScorerReference.Score(pair.Left, pair.Right, null).Evidence.Count; }),10:F0} ns per call");
        output.WriteLine($"  Blood (the app):                                 {Nanoseconds(7, pairs.Length, () => { foreach (var pair in plainPairs) sink += MatchScorer.Score(pair.Left, pair.Right, null).Evidence.Count; }),10:F0} ns per call");
        output.WriteLine("Score without summaries, caches emptied before every call:");
        output.WriteLine($"  C# reference (0.6.2):                            {Nanoseconds(3, pairs.Length, () => { foreach (var pair in plainPairs) { TextMatcherReference.ClearCaches(); sink += MatchScorerReference.Score(pair.Left, pair.Right, null).Evidence.Count; } }),10:F0} ns per call");
        output.WriteLine($"  Blood (the app):                                 {Nanoseconds(3, pairs.Length, () => { foreach (var pair in plainPairs) { TextMatcher.ClearCaches(); sink += MatchScorer.Score(pair.Left, pair.Right, null).Evidence.Count; } }),10:F0} ns per call");
        output.WriteLine($"TitleSimilarity, caches warm, C# reference:        {Nanoseconds(7, titles.Length, () => { for (var i = 0; i < titles.Length; i++) sink += (long)(TextMatcherReference.TitleSimilarity(titles[i], titles[(i * 7 + 1) % titles.Length]) * 8); }),10:F0} ns per call");
        output.WriteLine($"TitleSimilarity, caches warm, Blood (the app):     {Nanoseconds(7, titles.Length, () => { for (var i = 0; i < titles.Length; i++) sink += (long)(TextMatcher.TitleSimilarity(titles[i], titles[(i * 7 + 1) % titles.Length]) * 8); }),10:F0} ns per call");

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
            for (var i = 0; i < 90_000; i++) sink += BloodText.Title(titles[i % titles.Length]).Record.Length;
            for (var i = 0; i < 10_000; i++) { if (i % 500 == 0) TextMatcher.ClearCaches(); sink += MatchScorer.Score(pairs[i % pairs.Length].Left, pairs[i % pairs.Length].Right, null).Evidence.Count; }
            output.WriteLine($"memory after {block * 100_000,9:N0} calls: " + Memory());
        }
        // Threads that come and go (each calls the library once it starts).
        for (var block = 1; block <= 4; block++)
        {
            for (var i = 0; i < 500; i++)
            {
                var index = i;
                var thread = new Thread(() => { for (var k = 0; k < 20; k++) Interlocked.Add(ref sink, BloodText.Title(titles[(index + k) % titles.Length]).Record.Length); });
                thread.Start(); thread.Join();
            }
            output.WriteLine($"memory after {block * 500,5} short threads: " + Memory());
        }
        var status = MatchingCore.Status();
        output.WriteLine($"library calls {status.Calls}, refused {status.Refused}, traps {status.Traps}; checksum {sink.ToString(CultureInfo.InvariantCulture)}");
        return 0;
    }
}

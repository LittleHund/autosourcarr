using System.Globalization;
using System.Text.Json.Nodes;
using AutoSourcarr.Core.BloodCore;
using AutoSourcarr.Core.Matching.Scoring;
using AutoSourcarr.Tests.Matching;

namespace AutoSourcarr.Tests.BloodCore;

/// <summary>
/// What the parity tests share: raw calls into the library, the tally of comparisons, and the inputs (fixture texts,
/// labelled pairs, generated text with a fixed seed). "Reference" is the C# implementation of 0.6.2 kept in
/// BloodCore/Reference; "library" is the Blood library, reached through the app's public methods unless a test says
/// otherwise. A result is the returned value or, for text .NET cannot normalize, the fact that ArgumentException was thrown.
/// </summary>
internal static class BloodParity
{
    public const int Seed = 20261230;
    /// <summary>Generated inputs per function (the fixtures and labelled pairs come on top).</summary>
    public const int Generated = 200_000;
    public const string Threw = "<ArgumentException>";

    public delegate void Build(ref WireWriter writer);

    /// <summary>One raw call: the status and a copy of the reply.</summary>
    public static int Call(uint operation, Build build, out byte[] reply, out string? trap)
    {
        var writer = new WireWriter(stackalloc byte[512]);
        try
        {
            build(ref writer);
            var status = BloodCoreLibrary.Call(operation, writer.Written, out var span, out trap);
            reply = span.ToArray();
            return status;
        }
        finally { writer.Dispose(); }
    }

    public static int Call(uint operation, ReadOnlySpan<byte> request, out byte[] reply, out string? trap)
    {
        var status = BloodCoreLibrary.Call(operation, request, out var span, out trap);
        reply = span.ToArray();
        return status;
    }

    public static byte[] Ok(uint operation, Build build)
    {
        var status = Call(operation, build, out var reply, out var trap);
        if (status != BloodCoreLibrary.Ok) throw new InvalidOperationException("Operation " + operation + " answered status " + status + " " + trap);
        return reply;
    }

    public static string Shown(string value) =>
        "\"" + string.Concat((value.Length <= 120 ? value : value[..120] + "…").Select(c => c is < ' ' or > '~' ? "\\u" + ((int)c).ToString("X4", CultureInfo.InvariantCulture) : c.ToString())) + "\"";

    public static string Bits(double value) =>
        value.ToString("R", CultureInfo.InvariantCulture) + " (0x" + BitConverter.DoubleToInt64Bits(value).ToString("X16", CultureInfo.InvariantCulture) + ")";

    /// <summary>The result of a function as text; "threw" when it refuses the text the way .NET's normalization does.</summary>
    public static string Result(Func<string> function)
    {
        try { return function(); }
        catch (ArgumentException) { return Threw; }
    }

    public static string Flag(bool value) => value ? "true" : "false";

    public sealed class Tally(string what)
    {
        private readonly List<string> _examples = [];
        private readonly SortedDictionary<string, long> _perFunction = new(StringComparer.Ordinal);
        public long Compared, Different, Threw;

        public void Same(string function, string input, string expected, string actual)
        {
            Compared++;
            _perFunction[function] = _perFunction.GetValueOrDefault(function) + 1;
            if (expected == BloodParity.Threw) Threw++;
            if (string.Equals(expected, actual, StringComparison.Ordinal)) return;
            Different++;
            if (_examples.Count < 12) _examples.Add(function + "(" + Shown(input) + "): reference=" + Shown(expected) + " library=" + Shown(actual));
        }

        /// <summary>Compares the outcome (value or thrown ArgumentException) of the reference and of the library.</summary>
        public void Same(string function, string input, Func<string> reference, Func<string> library) => Same(function, input, Result(reference), Result(library));

        public long Count(string function) => _perFunction.GetValueOrDefault(function);

        public void Finish(string detail = "")
        {
            Console.WriteLine("blood parity [" + what + "]: " + Compared.ToString("N0", CultureInfo.InvariantCulture) + " comparisons, " + Different + " different; "
                + Threw.ToString("N0", CultureInfo.InvariantCulture) + " of them are text .NET refuses (both must throw); per function: "
                + string.Join(", ", _perFunction.Select(item => item.Key + " " + item.Value.ToString("N0", CultureInfo.InvariantCulture))) + (detail.Length > 0 ? "; " + detail : ""));
            if (Different > 0) throw new InvalidOperationException(what + ": " + Different + " of " + Compared + " comparisons differ.\n" + string.Join('\n', _examples));
        }

        /// <summary>Every function of the group must have been compared on at least <see cref="Generated"/> inputs.</summary>
        public void RequireEach(long minimum = Generated)
        {
            foreach (var (function, count) in _perFunction)
                Check.True(count >= minimum, function + " was compared on only " + count + " inputs.");
        }
    }

    private static IReadOnlyList<string>? _fixtureTexts;

    /// <summary>Every text of every JSON fixture, of the labelled pairs and of the synthetic duplicate set (and of the owner's own set when present).</summary>
    public static IReadOnlyList<string> FixtureTexts()
    {
        if (_fixtureTexts is not null) return _fixtureTexts;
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
        return _fixtureTexts = texts.Distinct(StringComparer.Ordinal).ToArray();
    }

    /// <summary>The labelled candidate pairs: the scorer tests' own, the synthetic duplicate set and, when present, the owner's set.</summary>
    public static IEnumerable<(MatchCandidate Left, MatchCandidate Right)> LabelledPairs()
    {
        var sets = new List<JsonNode?> { JsonNode.Parse(MatchScorerTests.KnownPairs), JsonNode.Parse(File.ReadAllText(DuplicateTestSet.SyntheticPath)) };
        foreach (var path in new[] { Environment.GetEnvironmentVariable(DuplicateTestSet.EnvironmentVariable), DuplicateTestSet.UserPath })
            if (path is { Length: > 0 } && File.Exists(path)) { sets.Add(JsonNode.Parse(File.ReadAllText(path))); break; }
        foreach (var set in sets)
            foreach (var pair in set?["pairs"] as JsonArray ?? [])
                if (pair?["a"] is JsonObject a && pair["b"] is JsonObject b) yield return (MatchCandidate.FromJson(a), MatchCandidate.FromJson(b));
    }

    /// <summary>Null when both decisions are identical (numbers by their 64 raw bits); otherwise the first differing part of each.</summary>
    public static (string Expected, string Actual)? Difference(ScoredMatchDecision expected, ScoredMatchDecision actual)
    {
        static bool Same(double a, double b) => BitConverter.DoubleToInt64Bits(a) == BitConverter.DoubleToInt64Bits(b);
        if (!Same(expected.Score, actual.Score)) return ("score " + Bits(expected.Score), "score " + Bits(actual.Score));
        if (!Same(expected.TitleScore, actual.TitleScore)) return ("title score " + Bits(expected.TitleScore), "title score " + Bits(actual.TitleScore));
        if (!Same(expected.Floor, actual.Floor)) return ("floor " + Bits(expected.Floor), "floor " + Bits(actual.Floor));
        if (expected.FloorPassed != actual.FloorPassed) return ("floor passed " + expected.FloorPassed, "floor passed " + actual.FloorPassed);
        if (!string.Equals(expected.MatchedLeft, actual.MatchedLeft, StringComparison.Ordinal) || !string.Equals(expected.MatchedRight, actual.MatchedRight, StringComparison.Ordinal))
            return ("matched " + expected.MatchedLeft + " / " + expected.MatchedRight, "matched " + actual.MatchedLeft + " / " + actual.MatchedRight);
        return Items("evidence", expected.Evidence, actual.Evidence) ?? Items("blockers", expected.Blockers, actual.Blockers);

        static (string, string)? Items(string name, IReadOnlyList<MatchEvidence> a, IReadOnlyList<MatchEvidence> b)
        {
            static string Shown(IReadOnlyList<MatchEvidence> items) => string.Join("; ", items.Select(item => item.Kind + ": " + item.Detail + " = " + Bits(item.Value)));
            if (a.Count != b.Count) return (name + " " + Shown(a), name + " " + Shown(b));
            for (var i = 0; i < a.Count; i++)
                if (!string.Equals(a[i].Kind, b[i].Kind, StringComparison.Ordinal) || !string.Equals(a[i].Detail, b[i].Detail, StringComparison.Ordinal) || !Same(a[i].Value, b[i].Value))
                    return (name + " " + Shown(a), name + " " + Shown(b));
            return null;
        }
    }

    /// <summary>A whole decision as one text (every field, numbers by raw bits, Reason and ToJson).</summary>
    public static string Decision(ScoredMatchDecision decision) =>
        Bits(decision.Score) + "|" + decision.FloorPassed + "|" + Bits(decision.TitleScore) + "|" + Bits(decision.Floor) + "|" + decision.MatchedLeft + "|" + decision.MatchedRight + "|"
        + string.Join(";", decision.Evidence.Select(item => item.Kind + ":" + item.Detail + "=" + Bits(item.Value))) + "|"
        + string.Join(";", decision.Blockers.Select(item => item.Kind + ":" + item.Detail + "=" + Bits(item.Value))) + "|" + decision.Reason + "|" + decision.ToJson().ToJsonString();

    public static string Options(MatchScoringOptions options) =>
        string.Join("|", Bits(options.Floor), Bits(options.GenericFloor), options.AlwaysRequireIdentityEvidence, options.YearTolerance, Bits(options.AuthorAgreement),
            Bits(options.AuthorConflict), options.CoverAgreementDistance, options.CoverConflictDistance, Bits(options.SummaryCorroboration),
            options.RequiredAuthor is { } author ? Bits(author) : "none", options.RequiredSummary is { } summary ? Bits(summary) : "none",
            Bits(options.AuthorWeight), Bits(options.YearWeight), Bits(options.CoverWeight), Bits(options.SummaryWeight));
}

using System.Globalization;
using System.Reflection;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using AutoSourcarr.Core.Matching;
using AutoSourcarr.Core.Matching.Scoring;
using Unidecode.NET;

namespace AutoSourcarr.Tests.BloodCore;

/// <summary>
/// Writes the generated data files of the Blood library (blood/autosourcarr_core/gen_*.blood):
/// <c>dotnet run --project tests/AutoSourcarr.Tests -c Release --no-build -- --write-blood-tables &lt;ucd-dir&gt; blood/autosourcarr_core</c>.
/// Sources: the expressions (patterns.json of the app and the [GeneratedRegex] methods of the reference code in BloodCore/Reference),
/// .NET's character classes (asked from the running regex engine, then checked against the Unicode Character Database),
/// the Unidecode.NET package's table (asked from the package), unicode-properties.json, and the Unicode Character
/// Database files for normalization (<c>blood/tools/fetch-ucd.sh</c> downloads and verifies them).
/// </summary>
internal static class BloodTableGenerator
{
    /// <summary>ICU in .NET 10 on the release image (libicu 74) and on Windows 11 normalizes with Unicode 15.1 data.</summary>
    public const string NormalizationUnicodeVersion = "15.1.0";
    /// <summary>.NET 10's own character categories (char.IsLetter, regex classes) are Unicode 16.0.</summary>
    public const string CategoryUnicodeVersion = "16.0.0";

    private static readonly string[] GeneratedTextMatcher = ["MultipleSpaces", "Interrogative", "HtmlBreak", "CreditFooter"];
    private static readonly string[] GeneratedMatchScorer = ["NovelLabel", "AnimationLabel", "NameSeparator"];

    /// <summary>Every expression the matching text code uses, in a fixed order: (Blood constant name, the live Regex).</summary>
    public static IReadOnlyList<(string Name, Regex Regex)> Patterns()
    {
        var result = new List<(string, Regex)>();
        using (var stream = typeof(TextMatcher).Assembly.GetManifestResourceStream("AutoSourcarr.Core.Matching.patterns.json")!)
        using (var json = JsonDocument.Parse(stream))
            foreach (var property in json.RootElement.EnumerateObject())
                result.Add((property.Name.TrimStart('_'), TextPatterns.Get(property.Name)));
        foreach (var name in GeneratedTextMatcher) result.Add((Constant(name), Generated(typeof(Reference.TextMatcherReference), name)));
        foreach (var name in GeneratedMatchScorer) result.Add((Constant(name), Generated(typeof(Reference.MatchScorerReference), name)));
        return result;
    }

    private static Regex Generated(Type owner, string name) =>
        (Regex)owner.GetMethod(name, BindingFlags.NonPublic | BindingFlags.Static)!.Invoke(null, null)!;

    private static string Constant(string pascal) =>
        string.Concat(pascal.Select((c, i) => i > 0 && char.IsUpper(c) ? "_" + c : c.ToString())).ToUpperInvariant();

    /// <summary>
    /// Identifies what the tables were generated from: expressions and options, .NET's character classes, the
    /// Unidecode table and unicode-properties.json. The library reports the value it was built with; a test recomputes it.
    /// </summary>
    public static string Fingerprint()
    {
        using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        void Add(string text) => hash.AppendData(Encoding.UTF8.GetBytes(text + "\n"));
        foreach (var (name, regex) in Patterns()) Add(name + "\t" + (int)(regex.Options & (RegexOptions.IgnoreCase | RegexOptions.Multiline)) + "\t" + regex);
        var classes = new byte[65536];
        for (var c = 0; c < 65536; c++)
            classes[c] = (byte)((char.IsWhiteSpace((char)c) ? 1 : 0) | (char.IsLetter((char)c) ? 2 : 0) | (WordBoundary.IsMatch(((char)c).ToString()) ? 4 : 0));
        hash.AppendData(classes);
        var table = new StringBuilder();
        for (var cp = 0x80; cp <= 0x10FFFF; cp++)
            if (cp is < 0xD800 or > 0xDFFF && new Rune(cp).Unidecode() is { Length: > 0 } text) table.Append(cp).Append('=').Append(text).Append('\n');
        Add(table.ToString());
        using var properties = typeof(BloodTableGenerator).Assembly.GetManifestResourceStream(Reference.UnicodePropertiesReference.Resource)!;
        using var copy = new MemoryStream();
        properties.CopyTo(copy);
        hash.AppendData(copy.ToArray());
        Add("nfkc " + NormalizationUnicodeVersion);
        return Convert.ToHexStringLower(hash.GetHashAndReset());
    }

    private static readonly Regex WordBoundary = new(@"\A\b", RegexOptions.CultureInvariant);

    public static int Run(string ucdDirectory, string outputDirectory)
    {
        var normalization = UnicodeData.Load(Path.Combine(ucdDirectory, NormalizationUnicodeVersion));
        var categories = UnicodeData.Load(Path.Combine(ucdDirectory, CategoryUnicodeVersion));
        Directory.CreateDirectory(outputDirectory);
        var problems = new List<string>();
        Write(outputDirectory, "gen_nfkc.blood", Nfkc(normalization, problems));
        Write(outputDirectory, "gen_unidecode.blood", UnidecodeTable(problems));
        Write(outputDirectory, "gen_patterns.blood", PatternTables(categories, problems));
        Write(outputDirectory, "gen_extra.blood", ExtraTables(problems));
        foreach (var problem in problems) Console.Error.WriteLine("PROBLEM " + problem);
        Console.WriteLine(problems.Count == 0 ? "Blood tables written, fingerprint " + Fingerprint() : problems.Count + " problem(s)");
        return problems.Count == 0 ? 0 : 1;
    }

    /// <summary>
    /// Writes gen_extra.blood alone (<c>--write-blood-extra-tables &lt;blood/autosourcarr_core&gt;</c>): it needs no Unicode
    /// Character Database files, only the running code (expressions, unicode-properties.json, .NET's lower-casing).
    /// </summary>
    public static int RunExtra(string outputDirectory)
    {
        var problems = new List<string>();
        Write(outputDirectory, "gen_extra.blood", ExtraTables(problems));
        foreach (var problem in problems) Console.Error.WriteLine("PROBLEM " + problem);
        Console.WriteLine(problems.Count == 0 ? "gen_extra.blood written" : problems.Count + " problem(s)");
        return problems.Count == 0 ? 0 : 1;
    }

    /// <summary>The UTF-16 units a match of the expression can begin with, and whether it can match nothing.</summary>
    private static (bool[] Units, bool Nullable) First(Node node, ClassTable classes, bool ignoreCase)
    {
        switch (node)
        {
            case Unit unit:
                {
                    var set = new bool[65536];
                    var ranges = classes.Ranges[classes.Of(unit.Source, ignoreCase)];
                    for (var i = 0; i < ranges.Length; i += 2)
                        for (var c = ranges[i]; c <= ranges[i + 1]; c++) set[c] = true;
                    return (set, false);
                }
            case Assertion: return (new bool[65536], true);
            case Capture capture: return First(capture.Item, classes, ignoreCase);
            case Repeat repeat:
                {
                    var (set, nullable) = First(repeat.Item, classes, ignoreCase);
                    return (set, nullable || repeat.Minimum == 0);
                }
            case Alternation alternation:
                {
                    var set = new bool[65536]; var nullable = false;
                    foreach (var branch in alternation.Branches)
                    {
                        var (units, empty) = First(branch, classes, ignoreCase);
                        for (var c = 0; c < 65536; c++) set[c] |= units[c];
                        nullable |= empty;
                    }
                    return (set, nullable);
                }
            case Sequence sequence:
                {
                    var set = new bool[65536];
                    foreach (var item in sequence.Items)
                    {
                        var (units, empty) = First(item, classes, ignoreCase);
                        for (var c = 0; c < 65536; c++) set[c] |= units[c];
                        if (!empty) return (set, false);
                    }
                    return (set, true);
                }
            default: throw new NotSupportedException(node.GetType().Name);
        }
    }

    /// <summary>
    /// gen_extra.blood: per expression the units a match can begin with (the matcher skips every other start position),
    /// the Latin ranges of unicode-properties.json, and the units outside ASCII that .NET's ToLowerInvariant turns into
    /// an ASCII character (title kinds are compared lower-cased).
    /// </summary>
    private static string ExtraTables(List<string> problems)
    {
        var classes = new ClassTable();
        var any = new List<int>(); var low = new List<ulong>(); var high = new List<ulong>(); var offsets = new List<int>(); var ranges = new List<int>();
        foreach (var (name, regex) in Patterns())
        {
            offsets.Add(ranges.Count / 2);
            bool[] units; bool nullable;
            try
            {
                var parser = new Parser(regex.ToString());
                var tree = parser.Parse(regex.Options);
                (units, nullable) = First(tree, classes, parser.IgnoreCase);
            }
            catch (Exception error) when (error is NotSupportedException or FormatException or IndexOutOfRangeException or ArgumentOutOfRangeException)
            {
                problems.Add(name + ": " + error.Message);
                any.Add(1); low.Add(0); high.Add(0);
                continue;
            }
            any.Add(nullable ? 1 : 0);
            ulong lowBits = 0, highBits = 0;
            for (var c = 0; c < 128; c++)
                if (units[c]) { if (c < 64) lowBits |= 1UL << c; else highBits |= 1UL << (c - 64); }
            low.Add(lowBits); high.Add(highBits);
            for (var c = 128; c < 65536; c++)
            {
                if (!units[c]) continue;
                var end = c;
                while (end + 1 < 65536 && units[end + 1]) end++;
                ranges.Add(c); ranges.Add(end);
                c = end;
            }
        }
        offsets.Add(ranges.Count / 2);

        var lowerFrom = new List<int>(); var lowerTo = new List<int>();
        for (var c = 128; c < 65536; c++)
        {
            var lower = char.ToLowerInvariant((char)c);
            if (lower >= 128) continue;
            lowerFrom.Add(c); lowerTo.Add(lower);
        }
        // A whole string is lower-cased unit by unit; a pair of surrogates never becomes an ASCII character.
        for (var c = 0; c < 65536; c++)
            if (((char)c).ToString().ToLowerInvariant() != char.ToLowerInvariant((char)c).ToString()) { problems.Add($"ToLowerInvariant of a string differs from the character at U+{c:X4}"); break; }

        using var stream = typeof(BloodTableGenerator).Assembly.GetManifestResourceStream(Reference.UnicodePropertiesReference.Resource)!;
        using var json = JsonDocument.Parse(stream);
        int[] Property(string key) => json.RootElement.GetProperty(key).EnumerateArray().SelectMany(range => new[] { range[0].GetInt32(), range[1].GetInt32() }).ToArray();

        var output = new StringBuilder(Header("Per expression of gen_patterns.blood: the UTF-16 units a match can begin with (FIRST_ANY 1: the expression can match\n"
            + "// nothing, every start position is tried; otherwise ASCII units are bits of FIRST_ASCII_LOW/HIGH and the others are the inclusive ranges\n"
            + "// FIRST_RANGES[2 * FIRST_OFFSETS[p] .. 2 * FIRST_OFFSETS[p + 1]]). Then the Latin ranges of unicode-properties.json and the units outside\n"
            + "// ASCII that .NET " + Environment.Version.ToString(2) + " lower-cases (ToLowerInvariant) to an ASCII character."));
        Array(output, "FIRST_ANY", "u8", any);
        Array(output, "FIRST_ASCII_LOW", "u64", low);
        Array(output, "FIRST_ASCII_HIGH", "u64", high);
        Array(output, "FIRST_OFFSETS", "u32", offsets);
        Array(output, "FIRST_RANGES", "u16", ranges);
        Array(output, "PROPERTY_LATIN_LETTERS", "u32", Property("latinLetters"));
        Array(output, "PROPERTY_LOWER_LATIN", "u32", Property("lowerLatin"));
        Array(output, "LOWER_ASCII_FROM", "u16", lowerFrom);
        Array(output, "LOWER_ASCII_TO", "u8", lowerTo);
        return output.ToString();
    }

    private static void Write(string directory, string name, string content) =>
        File.WriteAllText(Path.Combine(directory, name), content.Replace("\r\n", "\n", StringComparison.Ordinal), new UTF8Encoding(false));

    private static string Header(string what) =>
        "namespace autosourcarr_core\n\n// GENERATED by tests/AutoSourcarr.Tests/BloodCore/BloodTableGenerator.cs (--write-blood-tables). Do not edit.\n// " + what + "\n\n";

    private static void Array<T>(StringBuilder output, string name, string type, IReadOnlyList<T> values) where T : notnull
    {
        output.Append("const ").Append(name).Append(": [").Append(type).Append("; ").Append(values.Count).Append("] = [");
        for (var i = 0; i < values.Count; i++)
        {
            if (i % 20 == 0) output.Append("\n    ");
            output.Append(Convert.ToString(values[i], CultureInfo.InvariantCulture)).Append(i + 1 < values.Count ? ", " : "");
        }
        output.Append("\n]\n\n");
    }

    // ---- Unicode Character Database ----

    internal sealed class UnicodeData
    {
        public Dictionary<int, int> CombiningClass { get; } = [];
        public Dictionary<int, (bool Compatibility, int[] Mapping)> Decomposition { get; } = [];
        public Dictionary<int, string> Category { get; } = [];
        public HashSet<int> CompositionExclusions { get; } = [];

        public static UnicodeData Load(string directory)
        {
            var data = new UnicodeData();
            var rangeStart = 0;
            foreach (var line in File.ReadLines(Path.Combine(directory, "UnicodeData.txt")))
            {
                var fields = line.Split(';');
                var codePoint = int.Parse(fields[0], NumberStyles.HexNumber, CultureInfo.InvariantCulture);
                if (fields[1].EndsWith(", First>", StringComparison.Ordinal)) { rangeStart = codePoint; continue; }
                if (fields[1].EndsWith(", Last>", StringComparison.Ordinal))
                {
                    for (var i = rangeStart; i <= codePoint; i++) data.Category[i] = fields[2];
                    continue;
                }
                data.Category[codePoint] = fields[2];
                if (fields[3] != "0") data.CombiningClass[codePoint] = int.Parse(fields[3], CultureInfo.InvariantCulture);
                if (fields[5].Length == 0) continue;
                var parts = fields[5].Split(' ');
                var compatibility = parts[0].StartsWith('<');
                data.Decomposition[codePoint] = (compatibility, parts.Skip(compatibility ? 1 : 0).Select(part => int.Parse(part, NumberStyles.HexNumber, CultureInfo.InvariantCulture)).ToArray());
            }
            foreach (var line in File.ReadLines(Path.Combine(directory, "CompositionExclusions.txt")))
            {
                var text = line.Split('#')[0].Trim();
                if (text.Length > 0) data.CompositionExclusions.Add(int.Parse(text, NumberStyles.HexNumber, CultureInfo.InvariantCulture));
            }
            return data;
        }

        public void FullDecomposition(int codePoint, List<int> output)
        {
            if (Decomposition.TryGetValue(codePoint, out var entry)) foreach (var part in entry.Mapping) FullDecomposition(part, output);
            else output.Add(codePoint);
        }
    }

    private static string Nfkc(UnicodeData data, List<string> problems)
    {
        var keys = data.Decomposition.Keys.Order().ToArray();
        var offsets = new List<int>(); var pool = new List<int>();
        foreach (var key in keys)
        {
            offsets.Add(pool.Count);
            data.FullDecomposition(key, pool);
        }
        offsets.Add(pool.Count);
        var classKeys = data.CombiningClass.Keys.Order().ToArray();
        // Primary composites: canonical pairs that are not excluded, whose first character is a starter and that are starters themselves.
        var pairs = new SortedDictionary<ulong, int>();
        foreach (var (codePoint, entry) in data.Decomposition)
            if (!entry.Compatibility && entry.Mapping.Length == 2 && !data.CompositionExclusions.Contains(codePoint)
                && !data.CombiningClass.ContainsKey(codePoint) && !data.CombiningClass.ContainsKey(entry.Mapping[0]))
                pairs[((ulong)entry.Mapping[0] << 32) | (uint)entry.Mapping[1]] = codePoint;
        var plainBelow = Math.Min(keys[0], Math.Min(classKeys[0], pairs.Keys.Min(pair => (int)(pair & 0xFFFFFFFF))));
        if (plainBelow > 0x1100) problems.Add("unexpected first normalization-relevant code point");

        var output = new StringBuilder(Header("Unicode " + NormalizationUnicodeVersion + " normalization data (UnicodeData.txt, CompositionExclusions.txt). "
            + "Copyright Unicode, Inc.; see NOTICES/Unicode-LICENSE.txt.\n// NFKD_KEYS: code points with a decomposition; NFKD_POOL[NFKD_OFFSETS[i]..NFKD_OFFSETS[i+1]]: its full compatibility decomposition."));
        output.Append("/// Code points below this value are unchanged by NFKC and never interact with their neighbours.\n");
        output.Append("const NFKC_PLAIN_BELOW: u32 = ").Append(plainBelow).Append("\n\n");
        Array(output, "NFKD_KEYS", "u32", keys);
        Array(output, "NFKD_OFFSETS", "u32", offsets);
        Array(output, "NFKD_POOL", "u32", pool);
        Array(output, "CCC_KEYS", "u32", classKeys);
        Array(output, "CCC_VALUES", "u8", classKeys.Select(key => data.CombiningClass[key]).ToArray());
        Array(output, "COMPOSE_KEYS", "u64", pairs.Keys.ToArray());
        Array(output, "COMPOSE_VALUES", "u32", pairs.Values.ToArray());
        return output.ToString();
    }

    private static string UnidecodeTable(List<string> problems)
    {
        // The package indexes rows by codePoint >> 8 and columns by codePoint & 0xff; every answer is ASCII text.
        var rows = new SortedDictionary<int, string[]>();
        for (var codePoint = 0x80; codePoint <= 0x10FFFF; codePoint++)
        {
            if (codePoint is >= 0xD800 and <= 0xDFFF) continue;
            var text = new Rune(codePoint).Unidecode() ?? "";
            if (text != Unidecoder.Unidecode(char.ConvertFromUtf32(codePoint), UnidecodeAlgorithm.Complete, null)) problems.Add($"Unidecode differs between rune and text for U+{codePoint:X}");
            if (text.Length == 0) continue;
            if (text.Any(c => c > 0x7f)) problems.Add($"Unidecode answer for U+{codePoint:X} is not ASCII");
            if (!rows.TryGetValue(codePoint >> 8, out var row)) rows[codePoint >> 8] = row = Enumerable.Repeat("", 256).ToArray();
            // The app lower-cases the whole transliteration (ToLowerInvariant on ASCII text), so the table stores lower case.
            row[codePoint & 0xff] = text.ToLowerInvariant();
        }
        var rowIndex = Enumerable.Repeat(0xFFFF, rows.Keys.Max() + 1).ToArray();
        var offsets = new List<int>(); var pool = new StringBuilder();
        var block = 0;
        foreach (var (high, row) in rows)
        {
            rowIndex[high] = block++;
            foreach (var text in row) { offsets.Add(pool.Length); pool.Append(text); }
        }
        offsets.Add(pool.Length);
        var output = new StringBuilder(Header("Transliteration table of Unidecode.NET " + typeof(Unidecoder).Assembly.GetName().Version?.ToString(3)
            + " (MIT; see NOTICES/Unidecode.NET-LICENSE.txt), lower-cased.\n// UNIDECODE_ROWS[cp >> 8] is a block number (65535: none); the text of cp is "
            + "UNIDECODE_POOL[UNIDECODE_OFFSETS[block * 256 + (cp & 255)]..next offset]."));
        Array(output, "UNIDECODE_ROWS", "u16", rowIndex);
        Array(output, "UNIDECODE_OFFSETS", "u32", offsets);
        Array(output, "UNIDECODE_POOL", "u8", pool.ToString().Select(c => (int)c).ToArray());
        return output.ToString();
    }

    // ---- Expressions ----

    private abstract record Node;
    private sealed record Unit(string Source) : Node;
    private sealed record Sequence(IReadOnlyList<Node> Items) : Node;
    private sealed record Alternation(IReadOnlyList<Node> Branches) : Node;
    private sealed record Repeat(Node Item, int Minimum, int Maximum, bool Lazy) : Node; // Maximum -1: unbounded
    private sealed record Capture(Node Item, int Index) : Node;
    private sealed record Assertion(int Kind) : Node; // 5 line/text start, 6 line/text end, 7 word boundary

    private sealed class Parser(string pattern)
    {
        private int _at;
        public int Captures { get; private set; }
        public bool IgnoreCase { get; private set; }
        public bool Multiline { get; private set; }

        public Node Parse(RegexOptions options)
        {
            IgnoreCase = options.HasFlag(RegexOptions.IgnoreCase);
            Multiline = options.HasFlag(RegexOptions.Multiline);
            while (pattern.AsSpan(_at).StartsWith("(?") && pattern.IndexOf(')', _at) is var close and > 0 && pattern[(_at + 2)..close].All(c => c is 'i' or 'm'))
            {
                foreach (var flag in pattern[(_at + 2)..close]) { if (flag == 'i') IgnoreCase = true; else Multiline = true; }
                _at = close + 1;
            }
            var node = ParseAlternation();
            if (_at != pattern.Length) throw new NotSupportedException("Unbalanced expression: " + pattern);
            return node;
        }

        private Node ParseAlternation()
        {
            var branches = new List<Node> { ParseSequence() };
            while (_at < pattern.Length && pattern[_at] == '|') { _at++; branches.Add(ParseSequence()); }
            return branches.Count == 1 ? branches[0] : new Alternation(branches);
        }

        private Node ParseSequence()
        {
            var items = new List<Node>();
            while (_at < pattern.Length && pattern[_at] is not ('|' or ')'))
            {
                var atom = ParseAtom();
                if (_at < pattern.Length && pattern[_at] is '*' or '+' or '?' or '{')
                {
                    if (atom is Assertion) throw new NotSupportedException("Quantified assertion: " + pattern);
                    var (minimum, maximum) = pattern[_at] switch { '*' => (0, -1), '+' => (1, -1), '?' => (0, 1), _ => Braces() };
                    _at++;
                    var lazy = _at < pattern.Length && pattern[_at] == '?';
                    if (lazy) _at++;
                    if (_at < pattern.Length && pattern[_at] is '+' or '*' or '{') throw new NotSupportedException("Stacked quantifier: " + pattern);
                    atom = new Repeat(atom, minimum, maximum, lazy);
                }
                items.Add(atom);
            }
            return items.Count == 1 ? items[0] : new Sequence(items);
        }

        private (int, int) Braces()
        {
            var close = pattern.IndexOf('}', _at);
            var parts = pattern[(_at + 1)..close].Split(',');
            _at = close;
            var minimum = int.Parse(parts[0], CultureInfo.InvariantCulture);
            return (minimum, parts.Length == 1 ? minimum : parts[1].Length == 0 ? -1 : int.Parse(parts[1], CultureInfo.InvariantCulture));
        }

        private Node ParseAtom()
        {
            var c = pattern[_at];
            switch (c)
            {
                case '(':
                    {
                        _at++;
                        var capture = true;
                        if (pattern.AsSpan(_at).StartsWith("?:")) { _at += 2; capture = false; }
                        else if (pattern[_at] == '?') throw new NotSupportedException("Group construct: " + pattern);
                        var index = capture ? ++Captures : 0;
                        var inner = ParseAlternation();
                        if (_at >= pattern.Length || pattern[_at] != ')') throw new NotSupportedException("Unclosed group: " + pattern);
                        _at++;
                        return capture ? new Capture(inner, index) : inner;
                    }
                case '[':
                    {
                        var start = _at++;
                        if (pattern[_at] == '^') _at++;
                        while (pattern[_at] != ']')
                        {
                            if (pattern[_at] == '[') throw new NotSupportedException("Nested class: " + pattern);
                            _at += pattern[_at] == '\\' ? 2 : 1;
                        }
                        _at++;
                        return new Unit(pattern[start.._at]);
                    }
                case '\\':
                    {
                        var escaped = pattern[_at + 1];
                        _at += 2;
                        if (escaped == 'b') return new Assertion(7);
                        if (escaped is 's' or 'S' or 'w' or 'W' or 'd' or 'D' || !char.IsLetterOrDigit(escaped)) return new Unit("\\" + escaped);
                        throw new NotSupportedException("Escape \\" + escaped + ": " + pattern);
                    }
                case '^': _at++; return new Assertion(5);
                case '$': _at++; return new Assertion(6);
                case '.': _at++; return new Unit(".");
                case '*' or '+' or '?' or '{' or '}' or ']':
                    throw new NotSupportedException("Unexpected '" + c + "': " + pattern);
                default:
                    if (char.IsSurrogate(c)) throw new NotSupportedException("Astral literal: " + pattern);
                    _at++;
                    return new Unit(Regex.Escape(c.ToString()));
            }
        }
    }

    private sealed class ClassTable
    {
        private readonly Dictionary<string, int> _bySource = new(StringComparer.Ordinal);
        private readonly Dictionary<string, int> _byContent = new(StringComparer.Ordinal);
        public List<int[]> Ranges { get; } = [];

        /// <summary>The set of UTF-16 units the running .NET regex engine accepts for this one-unit expression.</summary>
        public int Of(string source, bool ignoreCase)
        {
            var key = (ignoreCase ? "i:" : "c:") + source;
            if (_bySource.TryGetValue(key, out var known)) return known;
            var probe = new Regex(@"\A(?:" + source + @")\z", RegexOptions.CultureInvariant | (ignoreCase ? RegexOptions.IgnoreCase : RegexOptions.None));
            return _bySource[key] = Add(c => probe.IsMatch(((char)c).ToString()));
        }

        public int Add(Func<int, bool> member)
        {
            var ranges = new List<int>();
            for (var c = 0; c < 65536; c++)
            {
                if (!member(c)) continue;
                var end = c;
                while (end + 1 < 65536 && member(end + 1)) end++;
                ranges.Add(c); ranges.Add(end);
                c = end;
            }
            var content = string.Join(',', ranges);
            if (_byContent.TryGetValue(content, out var known)) return known;
            Ranges.Add(ranges.ToArray());
            return _byContent[content] = Ranges.Count - 1;
        }
    }

    private sealed class Compiler(ClassTable classes, bool ignoreCase, bool multiline)
    {
        public List<int> Code { get; } = [];
        private int Emit(int op, int a = 0, int b = 0) { Code.Add(op); Code.Add(a); Code.Add(b); return Code.Count / 3 - 1; }
        private int Next => Code.Count / 3;

        public void Compile(Node node)
        {
            switch (node)
            {
                case Unit unit:
                    {
                        var id = classes.Of(unit.Source, ignoreCase);
                        var ranges = classes.Ranges[id];
                        if (ranges.Length == 2 && ranges[0] == ranges[1]) Emit(8, ranges[0]); else Emit(1, id);
                        break;
                    }
                case Sequence sequence:
                    foreach (var item in sequence.Items) Compile(item);
                    break;
                case Alternation alternation:
                    {
                        var exits = new List<int>();
                        for (var i = 0; i < alternation.Branches.Count; i++)
                        {
                            if (i + 1 == alternation.Branches.Count) { Compile(alternation.Branches[i]); break; }
                            var split = Emit(2);
                            Code[split * 3 + 1] = Next;
                            Compile(alternation.Branches[i]);
                            exits.Add(Emit(3));
                            Code[split * 3 + 2] = Next;
                        }
                        foreach (var exit in exits) Code[exit * 3 + 1] = Next;
                        break;
                    }
                case Capture capture:
                    Emit(4, capture.Index * 2);
                    Compile(capture.Item);
                    Emit(4, capture.Index * 2 + 1);
                    break;
                case Assertion assertion:
                    Emit(assertion.Kind, assertion.Kind == 7 ? 0 : multiline ? 1 : 0);
                    break;
                case Repeat repeat:
                    {
                        for (var i = 0; i < repeat.Minimum; i++) Compile(repeat.Item);
                        if (repeat.Maximum < 0)
                        {
                            if (Nullable(repeat.Item)) throw new NotSupportedException("Unbounded loop over an expression that can match nothing.");
                            var split = Emit(2);
                            var body = Next;
                            Compile(repeat.Item);
                            Emit(3, split);
                            Branch(split, body, Next, repeat.Lazy);
                        }
                        else
                        {
                            var splits = new List<int>();
                            for (var i = repeat.Minimum; i < repeat.Maximum; i++)
                            {
                                var split = Emit(2);
                                splits.Add(split);
                                Code[split * 3 + 1] = Next;
                                Compile(repeat.Item);
                            }
                            foreach (var split in splits) Branch(split, Code[split * 3 + 1], Next, repeat.Lazy);
                        }
                        break;
                    }
                default: throw new NotSupportedException(node.GetType().Name);
            }
        }

        private void Branch(int split, int body, int exit, bool lazy)
        {
            Code[split * 3 + 1] = lazy ? exit : body;
            Code[split * 3 + 2] = lazy ? body : exit;
        }

        private static bool Nullable(Node node) => node switch
        {
            Unit => false,
            Assertion => true,
            Sequence sequence => sequence.Items.All(Nullable),
            Alternation alternation => alternation.Branches.Any(Nullable),
            Capture capture => Nullable(capture.Item),
            Repeat repeat => repeat.Minimum == 0 || Nullable(repeat.Item),
            _ => true,
        };

        public void Finish() => Emit(0);
    }

    private static readonly ClassTable SampleClasses = new();
    private static readonly Dictionary<Regex, (Node Tree, bool IgnoreCase)> SampleTrees = [];

    /// <summary>
    /// Random text spelled by the expression (assertions are not honoured, so it matches often, not always). The parity
    /// tests put it between other text to compare the Blood matcher with .NET on inputs that reach deep into each expression.
    /// </summary>
    public static string Sample(Regex regex, Random random)
    {
        (Node Tree, bool IgnoreCase) parsed;
        lock (SampleTrees)
        {
            if (!SampleTrees.TryGetValue(regex, out parsed))
            {
                var parser = new Parser(regex.ToString());
                var tree = parser.Parse(regex.Options);
                SampleTrees[regex] = parsed = (tree, parser.IgnoreCase);
            }
        }
        var text = new StringBuilder();
        void Walk(Node node)
        {
            switch (node)
            {
                case Unit unit:
                    {
                        int[] ranges;
                        lock (SampleClasses) ranges = SampleClasses.Ranges[SampleClasses.Of(unit.Source, parsed.IgnoreCase)];
                        if (ranges.Length == 0) break;
                        // Large classes ("anything but >"): mostly plain letters and spaces, sometimes any member.
                        if (ranges.Length > 8 && random.Next(8) != 0)
                        {
                            var plain = "ab c1-é漢"[random.Next(8)];
                            if (Contains(ranges, plain)) { text.Append(plain); break; }
                        }
                        var range = random.Next(ranges.Length / 2);
                        var c = (char)random.Next(ranges[range * 2], Math.Min(ranges[range * 2 + 1], ranges[range * 2] + 40) + 1);
                        text.Append(char.IsSurrogate(c) ? 'z' : c);
                        break;
                    }
                case Sequence sequence: foreach (var item in sequence.Items) Walk(item); break;
                case Alternation alternation: Walk(alternation.Branches[random.Next(alternation.Branches.Count)]); break;
                case Capture capture: Walk(capture.Item); break;
                case Repeat repeat:
                    {
                        var most = repeat.Maximum < 0 ? repeat.Minimum + 3 : Math.Min(repeat.Maximum, repeat.Minimum + 3);
                        var count = random.Next(repeat.Minimum, most + 1);
                        for (var i = 0; i < count; i++) Walk(repeat.Item);
                        break;
                    }
            }
        }
        Walk(parsed.Tree);
        return text.ToString();
    }

    private static string PatternTables(UnicodeData categories, List<string> problems)
    {
        var classes = new ClassTable();
        var whitespace = classes.Add(c => char.IsWhiteSpace((char)c));
        var letter = classes.Add(c => char.IsLetter((char)c));
        var boundaryWord = classes.Add(c => WordBoundary.IsMatch(((char)c).ToString()));
        var regexSpace = classes.Of(@"\s", false);
        var regexWord = classes.Of(@"\w", false);
        // The classes come from the running .NET; they must be exactly what the Unicode Character Database says for .NET 10's version.
        string Category(int c) => categories.Category.GetValueOrDefault(c, "Cn");
        for (var c = 0; c < 65536; c++)
        {
            var category = Category(c);
            var isWord = category[0] == 'L' || category is "Mn" or "Nd" or "Pc";
            var isSpace = category[0] == 'Z' || c is >= 9 and <= 13 or 0x85;
            if (char.IsLetter((char)c) != (category[0] == 'L')) problems.Add($"char.IsLetter differs from Unicode {CategoryUnicodeVersion} at U+{c:X4}");
            if (char.IsWhiteSpace((char)c) != isSpace) problems.Add($"char.IsWhiteSpace differs from Unicode {CategoryUnicodeVersion} at U+{c:X4}");
            if (Contains(classes.Ranges[regexSpace], c) != isSpace) problems.Add($"regex \\s differs from Unicode {CategoryUnicodeVersion} at U+{c:X4}");
            if (Contains(classes.Ranges[regexWord], c) != isWord) problems.Add($"regex \\w differs from Unicode {CategoryUnicodeVersion} at U+{c:X4}");
            if (Contains(classes.Ranges[boundaryWord], c) != (isWord || c is 0x200C or 0x200D)) problems.Add($"regex \\b differs from Unicode {CategoryUnicodeVersion} at U+{c:X4}");
            if (problems.Count > 20) break;
        }

        var patterns = Patterns();
        var programOffsets = new List<int>(); var captureCounts = new List<int>(); var code = new List<int>();
        var names = new StringBuilder();
        for (var index = 0; index < patterns.Count; index++)
        {
            var (name, regex) = patterns[index];
            if ((regex.Options & ~(RegexOptions.IgnoreCase | RegexOptions.Multiline | RegexOptions.CultureInvariant | RegexOptions.Compiled)) != 0)
                problems.Add(name + " uses options the generator does not model: " + regex.Options);
            var parser = new Parser(regex.ToString());
            Node tree;
            try { tree = parser.Parse(regex.Options); }
            catch (Exception error) when (error is NotSupportedException or FormatException or IndexOutOfRangeException or ArgumentOutOfRangeException)
            {
                problems.Add(name + ": " + error.Message);
                continue;
            }
            var compiler = new Compiler(classes, parser.IgnoreCase, parser.Multiline);
            compiler.Compile(tree);
            compiler.Finish();
            programOffsets.Add(code.Count / 3);
            captureCounts.Add(parser.Captures);
            code.AddRange(compiler.Code);
            names.Append("/// ").Append(regex.ToString().Replace("\n", "\\n", StringComparison.Ordinal)).Append('\n');
            names.Append("const P_").Append(name).Append(": u64 = ").Append(index).Append("\n");
        }
        programOffsets.Add(code.Count / 3);

        var classOffsets = new List<int>(); var classRanges = new List<int>(); var asciiLow = new List<ulong>(); var asciiHigh = new List<ulong>();
        foreach (var ranges in classes.Ranges)
        {
            classOffsets.Add(classRanges.Count / 2);
            classRanges.AddRange(ranges);
            ulong low = 0, high = 0;
            for (var c = 0; c < 128; c++)
                if (Contains(ranges, c)) { if (c < 64) low |= 1UL << c; else high |= 1UL << (c - 64); }
            asciiLow.Add(low); asciiHigh.Add(high);
        }
        classOffsets.Add(classRanges.Count / 2);

        using var stream = typeof(BloodTableGenerator).Assembly.GetManifestResourceStream(Reference.UnicodePropertiesReference.Resource)!;
        using var json = JsonDocument.Parse(stream);
        int[] Property(string key) => json.RootElement.GetProperty(key).EnumerateArray().SelectMany(range => new[] { range[0].GetInt32(), range[1].GetInt32() }).ToArray();

        var output = new StringBuilder(Header("Matching expressions compiled for the backtracking matcher in regex.blood, .NET " + Environment.Version.ToString(2)
            + " character classes (Unicode " + CategoryUnicodeVersion + "; Copyright Unicode, Inc., see NOTICES/Unicode-LICENSE.txt)\n// and the ranges of "
            + "tests/AutoSourcarr.Tests/BloodCore/Reference/unicode-properties.json.\n// Instruction: (op, a, b). 0 match; 1 unit in class a; 2 try a then b; 3 jump a; 4 save slot a; "
            + "5 start (a=1: of a line); 6 end (a=1: of a line); 7 word boundary; 8 unit a.\n// Targets are instruction numbers inside the expression's own program."));
        output.Append("/// What the tables were generated from (BloodTableGenerator.Fingerprint).\n");
        output.Append("const TABLES_FINGERPRINT: str = \"").Append(Fingerprint()).Append("\"\n\n");
        output.Append(names).Append('\n');
        output.Append("/// char.IsWhiteSpace (also what string.Trim() removes).\nconst CLASS_WHITESPACE: u64 = ").Append(whitespace).Append('\n');
        output.Append("/// char.IsLetter on one UTF-16 unit.\nconst CLASS_LETTER: u64 = ").Append(letter).Append('\n');
        output.Append("/// The units \\b treats as word characters.\nconst CLASS_BOUNDARY_WORD: u64 = ").Append(boundaryWord).Append("\n\n");
        // Jump targets are stored relative to the program start already (each compiler starts at 0).
        Array(output, "PROGRAM_OFFSETS", "u32", programOffsets);
        Array(output, "PROGRAM_CAPTURES", "u8", captureCounts);
        Array(output, "PROGRAM_CODE", "u32", code);
        Array(output, "CLASS_OFFSETS", "u32", classOffsets);
        Array(output, "CLASS_RANGES", "u16", classRanges);
        Array(output, "CLASS_ASCII_LOW", "u64", asciiLow);
        Array(output, "CLASS_ASCII_HIGH", "u64", asciiHigh);
        Array(output, "PROPERTY_LETTERS", "u32", Property("letters"));
        Array(output, "PROPERTY_ALPHANUMERIC", "u32", Property("alphanumeric"));
        return output.ToString();
    }

    private static bool Contains(int[] ranges, int c)
    {
        for (var i = 0; i < ranges.Length; i += 2)
            if (c >= ranges[i] && c <= ranges[i + 1]) return true;
        return false;
    }
}

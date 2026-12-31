using System.Text;
using System.Text.Json;
using AutoSourcarr.Core.Matching.Scoring;

namespace AutoSourcarr.Tests.BloodCore;

/// <summary>
/// Deterministic inputs for the Blood parity tests: generated titles, summaries, candidates and options (fixed seed), and
/// every text of the JSON test fixtures.
/// </summary>
internal sealed class BloodCorpus(int seed)
{
    private readonly Random _random = new(seed);

    private static readonly string[] Words =
    [
        "the", "a", "an", "of", "no", "wa", "ga", "o", "wo", "to", "ni", "de", "and", "x", "attack", "on", "titan", "shingeki", "kyojin", "kyoujin",
        "one", "piece", "punch", "man", "onepunch", "full", "metal", "fullmetal", "alchemist", "hero", "academia", "boku", "my", "solo", "leveling",
        "tower", "god", "re", "zero", "starting", "life", "in", "another", "world", "isekai", "tensei", "shitara", "slime", "datta", "ken", "sword",
        "art", "online", "progressive", "dragon", "ball", "super", "naruto", "boruto", "next", "generations", "part", "season", "vol", "volume",
        "side", "story", "gaiden", "spin", "off", "sequel", "ex", "colored", "color", "colour", "coloured", "webtoon", "novel", "anthology", "remake",
        "ii", "iii", "iv", "vi", "vii", "viii", "ix", "after", "before", "origin", "final", "special", "extra", "returns", "chapter", "arc", "movie",
        "animated", "motion", "comic", "manga", "version", "edition", "adaptation", "light", "web", "black", "white", "monochrome", "official",
        "digital", "kimetsu", "yaiba", "sousou", "frieren", "beyond", "journey", "end", "tongari", "boushi", "atelier", "witch", "hat", "shoujo",
        "shounen", "sensei", "kun", "chan", "sama", "girl", "boy", "love", "war", "is", "kaguya", "spy", "family", "jujutsu", "kaisen", "blue", "lock",
        "1", "2", "3", "7", "8", "10", "100", "2nd", "3rd", "0", "12345", "ragnarok", "brotherhood", "quintessential", "quintuplets", "toubun",
        "hanayome", "n", "na", "none", "null", "unknown", "untitled", "title", "alternative", "other", "names", "synonyms", "aliases", "stored",
        "ou", "oo", "uu", "aa", "toukyou", "tokyo", "ghoul", "yuusha", "yusha", "daa", "kaa", "really", "still", "right",
    ];

    private static readonly string[] Editions =
    [
        " (Full Color)", " [Colored]", " (Colour Edition)", " - Full Colour", " 【カラー版】", " （フルカラー）", " 彩色版", " 全彩", " 컬러판", " [채색]",
        " (Official Color)", " Digital Colour", " - Monochrome", " (Monochrome Edition)", " （白黒）", " [B&W]", " (black and white)", " モノクロ版",
        " 흑백판", " (Black & White)", " b & w", " (Webtoon)", " [WEBTOON]", " Webtoon Edition", " adaptation: webtoon", " 웹툰판", " ウェブトゥーン版",
        " (Manga)", " Manga Version", " version: manga", " 漫画版", " マンガ版", " 만화판", " 망가판", " (Light Novel)", " [LN]", " (WN)", " Web Novel",
        " Novel Edition", " - Novel", " — novel", " (Novel)", " [Animated]", " (Animation)", " Motion Comic", " Animated Version", " (motion comic)",
        " Color Ver.", " colour ver", " full-color", " FULL COLOR", "(colored)", "[ colored ]", " : colored", " – coloured", " — digital color",
    ];

    private static readonly string[] Separators = [" ", " ", " ", " ", "-", ": ", " - ", " ~ ", "×", " x ", ", ", "!", "? ", ".", " & ", "&", "  ", "\t", "'", "’", " – ", " — ", "_", "/", " | ", "・"];

    private static readonly string[] Placeholders =
        ["N/A", "n/a", "na", "N A", "None", "null", "Unknown", "untitled", "No Title", "no alternative titles", "No Synonyms", "no aliases", "no other stored titles", "no other names", "NO ASSOCIATED NAME"];

    private static readonly string[] Names =
    [
        "Hiromu Arakawa", "Arakawa Hiromu", "Tatsuya Endo", "Endou Tatsuya", "ONE", "Yusuke Murata", "Murata Yuusuke", "Koyoharu Gotouge", "Gotōge Koyoharu",
        "Tatsuki Fujimoto", "Fujimoto Tatsuki", "Gege Akutami", "芥見下々", "尾田栄一郎", "Eiichiro Oda", "Oda Eiichirou", "Chugong", "추공", "SIU", "Kim Carnby",
        "Naoki Urasawa", "Kentaro Miura", "Kentarou Miura", "Neko Kurage", "Nekokurage", "Writer Lee", "Writer Park", "Kugane Maruyama", "Posuka Demizu",
        "Kaiu Shirai", "Аркадий Стругацкий", "Борис Стругацкий", "Jean-Luc Picard", "José García", "Müller", "Sensei", "Akasaka Aka sensei", "Aka Akasaka",
        "CLAMP", "Peach-Pit", "Lee", "Park", "Kim", "O", "", " ", "Ａｋａ", "Yukinobu Tatsu", "Tatsu Yukinobu", "Inoue Kenji", "Kenji Inoue", "D.P", "Carnby Kim",
    ];

    private static readonly string[] NameJoins = [", ", " & ", " and ", "、", "・", " / ", "×", "; ", ",", " AND ", " and", "and ", "&"];

    private static readonly (int Low, int High)[] Ranges =
    [
        (0x3040, 0x30FF), (0xFF61, 0xFF9F), (0x4E00, 0x9FFF), (0xAC00, 0xD7A3), (0x1100, 0x11FF), (0x0400, 0x04FF), (0x0370, 0x03FF), (0x0600, 0x06FF),
        (0xFB50, 0xFDFF), (0xFE70, 0xFEFF), (0x0590, 0x05FF), (0x0E00, 0x0E7F), (0x0900, 0x097F), (0x1F300, 0x1FAFF), (0x1D400, 0x1D7FF), (0x2460, 0x24FF),
        (0x3200, 0x33FF), (0xFB00, 0xFB06), (0x0300, 0x036F), (0x1AB0, 0x1AFF), (0x20D0, 0x20FF), (0x00A0, 0x024F), (0x1E00, 0x1EFF), (0x2000, 0x206F),
        (0xFF00, 0xFF60), (0x2100, 0x214F), (0x2150, 0x218F), (0x0000, 0x001F), (0x007F, 0x009F), (0x0020, 0x007E), (0x3000, 0x303F), (0xFE30, 0xFE4F),
        (0x1F100, 0x1F2FF), (0x2F00, 0x2FDF), (0x3130, 0x318F), (0xA640, 0xA69F), (0x1CC00, 0x1CEBF), (0x0000, 0xFFFF), (0x10000, 0x10FFFF), (0xF900, 0xFAFF),
        (0x2E80, 0x2EFF), (0xFDD0, 0xFDEF), (0xFFF0, 0xFFFF), (0x1F1E6, 0x1F1FF), (0xE0000, 0xE007F), (0x1F3FB, 0x1F3FF), (0x0080, 0x00BF),
    ];

    private static readonly string[] Whitespace = [" ", "\t", "\n", "\r", "\v", "\f", "\u0085", "\u00A0", "\u1680", "\u2000", "\u2003", "\u2009", "\u200A", "\u2028", "\u2029", "\u202F", "\u205F", "\u3000", "\u001C", "\u001F", "\u200B", "\u200C", "\u200D", "\uFEFF", "\u0000"];

    private string Pick(string[] values) => values[_random.Next(values.Length)];

    public string CodePoints(int count)
    {
        var text = new StringBuilder();
        for (var i = 0; i < count; i++)
        {
            var (low, high) = Ranges[_random.Next(Ranges.Length)];
            var codePoint = _random.Next(low, high + 1);
            if (codePoint is >= 0xD800 and <= 0xDFFF) codePoint = 0x3042;
            text.Append(char.ConvertFromUtf32(codePoint));
        }
        return text.ToString();
    }

    private string Phrase(int words)
    {
        var text = new StringBuilder();
        for (var i = 0; i < words; i++)
        {
            if (i > 0) text.Append(Pick(Separators));
            var word = Pick(Words);
            text.Append(_random.Next(6) switch { 0 => word.ToUpperInvariant(), 1 => char.ToUpperInvariant(word[0]) + word[1..], 2 => Accent(word), 3 => Fullwidth(word), _ => word });
        }
        return text.ToString();
    }

    private string Accent(string word)
    {
        var text = new StringBuilder();
        foreach (var c in word)
        {
            text.Append(c);
            if (!char.IsAsciiLetter(c)) continue;
            switch (_random.Next(5))
            {
                case 0: text.Append((char)_random.Next(0x300, 0x370)); break;
                case 1: text.Append((char)_random.Next(0x300, 0x370)).Append((char)_random.Next(0x300, 0x370)); break;
                case 2: text.Length--; text.Append((c.ToString() + (char)_random.Next(0x300, 0x315)).Normalize(NormalizationForm.FormC)); break;
            }
        }
        return text.ToString();
    }

    private static string Fullwidth(string word) => string.Concat(word.Select(c => c is > ' ' and < (char)0x7F ? (char)(c + 0xFEE0) : c == ' ' ? '\u3000' : c));

    /// <summary>One varied title. Titles that C# refuses (a surrogate without its partner, U+FFFE) are part of the corpus.</summary>
    public string Title()
    {
        switch (_random.Next(100))
        {
            case 0: return "";
            case 1: return string.Concat(Enumerable.Range(0, _random.Next(1, 6)).Select(_ => Pick(Whitespace)));
            case 2: return Pick(Placeholders);
            case 3: return Phrase(_random.Next(200, 2500)); // very long
            case 4: return CodePoints(_random.Next(1, 4)) + (_random.Next(3) switch { 0 => "\uD83D", 1 => "\uDE00", _ => "\uDE00\uD83D" }) + Phrase(1); // invalid surrogates
            case 5: return Phrase(2) + "\uFFFE";
        }
        var text = new StringBuilder();
        var segments = _random.Next(1, 4);
        for (var i = 0; i < segments; i++)
        {
            switch (_random.Next(12))
            {
                case 0: case 1: case 2: case 3: case 4: text.Append(Phrase(_random.Next(1, 6))); break;
                case 5: text.Append(CodePoints(_random.Next(1, 12))); break;
                case 6: text.Append(Pick(Editions)); break;
                case 7: text.Append(Fullwidth(Phrase(_random.Next(1, 4)) + Pick(Editions))); break;
                case 8: text.Append(Pick(Whitespace)).Append(Phrase(_random.Next(1, 3))).Append(Pick(Whitespace)); break;
                case 9: text.Append(Pick(Separators)).Append(CodePoints(_random.Next(1, 5))).Append(Pick(Separators)); break;
                case 10: text.Append(Pick(Editions).ToUpperInvariant()); break;
                default: text.Append(Phrase(_random.Next(1, 3))).Append(Pick(Editions)); break;
            }
        }
        if (_random.Next(8) == 0) text.Append(Pick(Editions));
        return text.ToString();
    }

    /// <summary>A title that is close to <paramref name="title"/>: the differences the scorer has to judge.</summary>
    public string Variant(string title)
    {
        if (title.Length == 0) return Phrase(2);
        switch (_random.Next(14))
        {
            case 0: return title.ToUpperInvariant();
            case 1: return title.ToLowerInvariant();
            case 2: return title + " " + Pick(Words);
            case 3: return title + Pick(Editions);
            case 4: return title.Replace(" ", "", StringComparison.Ordinal);
            case 5: return title.Replace("ou", "o", StringComparison.Ordinal).Replace("uu", "u", StringComparison.Ordinal);
            case 6: return title.Replace(" ", Pick(Separators), StringComparison.Ordinal);
            case 7: { var at = _random.Next(title.Length); return char.IsSurrogate(title[at]) ? title : title.Remove(at, 1); }
            case 8: { var at = _random.Next(title.Length + 1); return title.Insert(at, ((char)_random.Next('a', 'z' + 1)).ToString()); }
            case 9: { var parts = title.Split(' '); return parts.Length < 2 ? title + " 2" : string.Join(' ', parts.Skip(_random.Next(2)).Take(parts.Length - 1)); }
            case 10: return Fullwidth(title);
            case 11: return title + " " + _random.Next(1, 12).ToString(System.Globalization.CultureInfo.InvariantCulture);
            case 12: { var parts = title.Split(' '); return string.Join(' ', parts.Reverse()); }
            default: return title;
        }
    }

    private static readonly string[] SummaryLines =
    [
        "Alternative titles: Foo, Bar", "**Synonyms**: baz", "Alt. Names - quux", "Associated Name(s): X", "Other names:", "aliases", "Author: Someone", "- Artists: A, B",
        "**Genres**: action, drama", "Status: ongoing", "• Publisher: Shueisha", "Original Language: Japanese", "(Source: MangaDex)", "[from MangaUpdates]", "Summary from Comick.",
        "Description from Line Webtoon", "Note: this is a note", "Volume Extras: none", "Official translations: English", "**External links**: none", "Related series: none",
        "Where to read: nowhere", "Chronology of works in this universe: first", "Original Webtoon: yes", "", " ", "---", "<br>", "<br/>", "<BR />", "N/A", "none",
    ];

    private static readonly string[] SummaryInline =
    [
        " [link](https://example.org/a) ", " ![cover](http://example.org/i.png) ", " https://example.org/x?y=1 ", " www.example.org/z ", " <b>bold</b> ", " <i>it</i> ", " **strong** ",
        " *em* ", " __u__ ", " ~~gone~~ ", " `code` ", " (from MangaDex)", " from Webtoon.", " summary from mangaupdates )", " Alternative titles: A; B", " synonyms: C",
        " Official Translation: D", "<br>", "<br />", " (Source: X) ", " [a](b)[c](d) ", " ]( ", " [unclosed", " <unclosed", " http://", " HTTPS://EXAMPLE.ORG ",
    ];

    public string Summary()
    {
        if (_random.Next(40) == 0) return Title();
        var text = new StringBuilder();
        var lines = _random.Next(1, 7);
        for (var line = 0; line < lines; line++)
        {
            if (line > 0) text.Append(_random.Next(5) switch { 0 => "\r\n", 1 => "<br>", 2 => "\n\n", _ => "\n" });
            if (_random.Next(5) == 0) { text.Append(Pick(SummaryLines)); continue; }
            var sentences = _random.Next(1, 5);
            for (var sentence = 0; sentence < sentences; sentence++)
            {
                text.Append(_random.Next(12) switch
                {
                    0 => CodePoints(_random.Next(3, 30)),
                    1 => string.Join(' ', Enumerable.Repeat(Pick(Words), _random.Next(5, 40))),
                    2 => Fullwidth(Phrase(_random.Next(3, 10))),
                    _ => Phrase(_random.Next(4, 22)),
                });
                text.Append(_random.Next(4) == 0 ? Pick(SummaryInline) : ". ");
            }
        }
        return text.ToString();
    }

    private string Mutate(string summary) => _random.Next(4) switch
    {
        0 => summary,
        1 => summary + " " + Phrase(_random.Next(1, 8)),
        2 => summary.Length > 20 ? summary[..(summary.Length - _random.Next(1, 20))] : summary,
        _ => summary.Replace(Pick(Words), Pick(Words), StringComparison.Ordinal),
    };

    private string Hash()
    {
        switch (_random.Next(12))
        {
            case 0: return "";
            case 1: return "xyz";
            case 2: return "0123456789abcdef0";
            case 3: return "1F\0\0";
            case 4: return " 1f";
            case 5: return "1f ";
            case 6: return "0x1f";
            case 7: return "１２";
            case 8: return "\0";
            case 9: return _random.NextInt64().ToString("X", System.Globalization.CultureInfo.InvariantCulture);
            default: return _random.NextInt64().ToString("x16", System.Globalization.CultureInfo.InvariantCulture);
        }
    }

    private static string Near(string hash, Random random)
    {
        if (!ulong.TryParse(hash, System.Globalization.NumberStyles.AllowHexSpecifier, System.Globalization.CultureInfo.InvariantCulture, out var value)) return hash;
        var flips = random.Next(0, 30);
        for (var i = 0; i < flips; i++) value ^= 1UL << random.Next(64);
        return value.ToString(random.Next(2) == 0 ? "x16" : "X16", System.Globalization.CultureInfo.InvariantCulture);
    }

    private string[] Authors()
    {
        var count = _random.Next(10) switch { 0 or 1 or 2 => 0, 3 or 4 or 5 or 6 => 1, 7 or 8 => 2, _ => 3 };
        var authors = new string[count];
        for (var i = 0; i < count; i++)
            authors[i] = _random.Next(5) == 0 ? Pick(Names) + Pick(NameJoins) + Pick(Names) : _random.Next(12) == 0 ? CodePoints(_random.Next(1, 6)) : Pick(Names);
        return authors;
    }

    private int? Year() => _random.Next(8) switch { 0 or 1 or 2 => null, 3 => 0, 4 => -_random.Next(1, 3000), _ => _random.Next(1950, 2027) };

    private string Hint(string[] known) => _random.Next(6) switch { 0 or 1 or 2 => "", 3 => Pick(known), 4 => Pick(known).ToUpperInvariant(), _ => Pick(Words) };

    private static readonly string[] ColorHints = ["colored", "monochrome"];
    private static readonly string[] MediaHints = ["manga", "webtoon", "novel"];

    /// <summary>A pair of candidates: usually related, so that scores, evidence and blockers of every kind occur.</summary>
    public (MatchCandidate Left, MatchCandidate Right) Pair(IReadOnlyList<string> titles, IReadOnlyList<string> summaries)
    {
        string Any() => titles[_random.Next(titles.Count)];
        var leftTitles = Enumerable.Range(0, _random.Next(10) == 0 ? 0 : _random.Next(1, 4)).Select(_ => _random.Next(3) == 0 ? Any() : Phrase(_random.Next(1, 6))).ToArray();
        var related = _random.Next(10) < 7 && leftTitles.Length > 0;
        var rightTitles = Enumerable.Range(0, _random.Next(12) == 0 ? 0 : _random.Next(1, 4))
            .Select(_ => related && _random.Next(4) != 0 ? Variant(leftTitles[_random.Next(leftTitles.Length)]) : _random.Next(3) == 0 ? Any() : Phrase(_random.Next(1, 6))).ToArray();
        var leftAuthors = Authors();
        var rightAuthors = _random.Next(3) == 0 ? leftAuthors.Select(name => _random.Next(3) == 0 ? string.Join(' ', name.Split(' ').Reverse()) : name).ToArray() : Authors();
        var leftYear = Year();
        var rightYear = _random.Next(3) == 0 && leftYear is int year ? year + _random.Next(-2, 3) : Year();
        var cover = _random.Next(4) == 0 ? Hash() : "";
        var leftHash = Hash();
        var leftSummary = _random.Next(10) < 4 ? summaries[_random.Next(summaries.Count)] : "";
        var left = new MatchCandidate
        {
            Titles = leftTitles, Authors = leftAuthors, Year = leftYear, CoverFingerprint = cover, CoverPerceptualHash = leftHash,
            ColorHint = Hint(ColorHints), MediaHint = Hint(MediaHints), Animated = _random.Next(4) switch { 0 => true, 1 => false, _ => null }, Description = leftSummary,
        };
        var right = new MatchCandidate
        {
            Titles = rightTitles, Authors = rightAuthors, Year = rightYear,
            CoverFingerprint = _random.Next(3) switch { 0 => cover, 1 => cover.ToUpperInvariant(), _ => _random.Next(4) == 0 ? Hash() : "" },
            CoverPerceptualHash = _random.Next(2) == 0 ? Near(leftHash, _random) : Hash(),
            ColorHint = _random.Next(2) == 0 ? left.ColorHint : Hint(ColorHints), MediaHint = _random.Next(2) == 0 ? left.MediaHint : Hint(MediaHints),
            Animated = _random.Next(2) == 0 ? left.Animated : _random.Next(4) switch { 0 => true, 1 => false, _ => null },
            Description = leftSummary.Length > 0 && _random.Next(3) != 0 ? Mutate(leftSummary) : _random.Next(10) < 3 ? summaries[_random.Next(summaries.Count)] : "",
        };
        return (left, right);
    }

    private double Odd(double low, double high) => _random.Next(40) switch
    {
        0 => double.NaN, 1 => double.PositiveInfinity, 2 => double.NegativeInfinity, 3 => -0.0, 4 => double.Epsilon, 5 => -1, 6 => 2,
        _ => low + _random.NextDouble() * (high - low),
    };

    public MatchScoringOptions? Options()
    {
        if (_random.Next(10) < 6) return _random.Next(2) == 0 ? null : MatchScoringOptions.Default;
        return new MatchScoringOptions
        {
            Floor = Odd(0.5, 1.05), GenericFloor = Odd(0, 1.05), AlwaysRequireIdentityEvidence = _random.Next(3) == 0, YearTolerance = _random.Next(-2, 4),
            AuthorAgreement = Odd(0.5, 1.1), AuthorConflict = Odd(0.2, 0.8), CoverAgreementDistance = _random.Next(-3, 20), CoverConflictDistance = _random.Next(10, 40),
            SummaryCorroboration = Odd(0.5, 1.1), RequiredAuthor = _random.Next(3) == 0 ? Odd(-0.1, 1.1) : null, RequiredSummary = _random.Next(3) == 0 ? Odd(-0.1, 1.1) : null,
            AuthorWeight = Odd(-0.01, 0.07), YearWeight = Odd(-0.01, 0.07), CoverWeight = Odd(-0.01, 0.07), SummaryWeight = Odd(-0.01, 0.07),
        };
    }

    private static readonly string[] AliasHeaders =
    [
        "Alternative titles:", "Alternative Titles", "**Alternative names**:", "Alternate title -", "alt. names:", "Alt Titles:", "Associated Name(s):", "Associated Names",
        "Synonyms:", "synonym", "Other names:", "Aliases:", "**Aliases**", "  ALTERNATIVE TITLES  :", "Alternative titles: ", "Other name -",
    ];

    private static readonly string[] AliasJoins = [" / ", " / ", "|", " | ", ";", "; ", "•", " • ", ", ", ", ", ",", "\n", "\n", "\n- ", "\n• ", " /", "/ ", " - "];

    private static readonly string[] Wrappers =
        ["(", ")", "[", "]", "{", "}", "（", "）", "［", "］", "｛", "｝", "「", "」", "『", "』", "【", "】", "〈", "〉", "《", "》", "〔", "〕", "“", "”", "‘", "’", "\"", "~", "～", "〜", "?", "!", "?~", "!～"];

    private static readonly string[] Fragments =
        ["Didn't you?", "right?", "Really!", "~Still here~", "～did you know～", "Isn't it?", "Don't!~", "I can't?", "you won't!", "Was it?", "the", "of the", "A Story of", "and", "to the", "with"];

    private static readonly string[] StopLines = ["Genres: action", "Note: nothing", "Status: ongoing", "Official Site: x", "Summary: a story", "Original Language (Japanese): yes", "", "", " "];

    /// <summary>One alias as a description lists it: a title, sometimes wrapped, quoted, cut in two or only a fragment.</summary>
    private string Alias() => _random.Next(14) switch
    {
        0 => Pick(Fragments),
        1 => Pick(Wrappers) + Phrase(_random.Next(1, 4)) + Pick(Wrappers),
        2 => Phrase(_random.Next(1, 3)) + " " + Pick(Wrappers) + Phrase(_random.Next(1, 3)) + Pick(AliasJoins) + Phrase(1) + Pick(Wrappers),
        3 => CodePoints(_random.Next(1, 8)),
        4 => Phrase(_random.Next(1, 4)) + " " + Pick(Fragments),
        5 => Pick(Words),
        6 => "~" + Phrase(_random.Next(1, 3)) + "~ " + Phrase(_random.Next(1, 3)),
        7 => "\"" + Phrase(_random.Next(1, 3)) + Pick(AliasJoins) + Phrase(1) + "\"",
        8 => Phrase(_random.Next(260, 300)),
        9 => Title(),
        10 => Pick(Placeholders),
        _ => Phrase(_random.Next(1, 6)),
    };

    /// <summary>A description with an alias section: header variants, every separator, brackets, quotes, tildes, comma lists, stop headers.</summary>
    public string AliasDescription()
    {
        var text = new StringBuilder();
        if (_random.Next(3) != 0) text.Append(Phrase(_random.Next(3, 15))).Append(_random.Next(2) == 0 ? ".\n" : ".\r\n\r\n");
        var sections = _random.Next(1, 3);
        for (var section = 0; section < sections; section++)
        {
            text.Append(Pick(AliasHeaders));
            text.Append(_random.Next(3) switch { 0 => "\n", 1 => " ", _ => "" });
            var count = _random.Next(0, _random.Next(20) == 0 ? 45 : 9);
            for (var i = 0; i < count; i++)
            {
                if (i > 0) text.Append(Pick(AliasJoins));
                text.Append(Alias());
            }
            text.Append(_random.Next(4) switch { 0 => "\n\n", 1 => "\n" + Pick(StopLines) + "\n", 2 => "\r\n", _ => "\n" });
            if (_random.Next(3) == 0) text.Append(Phrase(_random.Next(2, 10))).Append('\n');
        }
        if (_random.Next(4) == 0) text.Append(Summary());
        return text.ToString();
    }

    private static readonly string[] SourceNames =
    [
        "MangaDex", "Asura Scans", "Asura Scans (EN)", "Reaper Scans [en]", "Flame Comics", "Comick", "Bato.to", "MANGA Plus", "Webtoons (ID)", "Tapas", "Leviatan Scans",
        "Night Scans", "LINE Webtoon", "ComicK (all)", "Manga Kakalot", "Team X", "X", "Scans", " scans", "漫画", "カクヨム", "Ｍａｎｇａｄｅｘ", "Luminous Scans [pt-br]", "", " ",
    ];

    private static readonly string[] SuffixJoins = [" - ", " – ", " — ", " | ", " · ", " • ", "-", " -- ", " |", "| ", " : ", " ", "  -  ", " —— "];

    public string[] Sources() => Enumerable.Range(0, _random.Next(0, 5)).Select(_ => _random.Next(12) == 0 ? CodePoints(_random.Next(1, 5)) : Pick(SourceNames)).ToArray();

    /// <summary>A title that often ends in a source name the way sources write it ("Title - Asura Scans").</summary>
    public string Suffixed(string[] sources)
    {
        var title = _random.Next(6) == 0 ? Title() : Phrase(_random.Next(1, 5));
        if (title.Length > 400) title = title[..400];
        var name = sources.Length > 0 && _random.Next(4) != 0 ? Pick(sources) : Pick(SourceNames);
        return _random.Next(8) switch
        {
            0 => title,
            1 => title + Pick(SuffixJoins) + name.ToUpperInvariant(),
            2 => title + Pick(SuffixJoins) + name.Replace(" Scans", "", StringComparison.Ordinal),
            3 => name + Pick(SuffixJoins) + title,
            4 => title + Pick(SuffixJoins) + Pick(Words),
            5 => Pick(SuffixJoins) + name,
            _ => title + Pick(SuffixJoins) + name,
        };
    }

    private static readonly string[] Kinds =
    [
        "", "source", "Source", "SOURCE-VARIANT", "source-variant", "main-library", " main-library ", "matched-alias", "Matched-Alias", "cached", "CACHED", "cached-title",
        "translated-en", "Translated-JA", "translated-", "translated", "description-alias", "alias", "metadata", "manual", "\u212Aached", "cac\u0125ed", "sourc\u00E9", "ｓｏｕｒｃｅ",
    ];

    /// <summary>A title type as the catalogue stores it (and a few it never stores).</summary>
    public string? Kind() => _random.Next(40) switch { 0 => null, 1 => CodePoints(_random.Next(1, 4)), 2 => Pick(Whitespace) + Pick(Kinds) + Pick(Whitespace), _ => Pick(Kinds) };

    public bool Coin() => _random.Next(2) == 0;
    public int Next(int maximum) => _random.Next(maximum);

    /// <summary>One creator name, sometimes a field of several names.</summary>
    public string Creator() => _random.Next(8) switch { 0 => Pick(Names) + Pick(NameJoins) + Pick(Names), 1 => CodePoints(_random.Next(1, 6)), 2 => Variant(Pick(Names)), _ => Pick(Names) };

    public string[] CreatorFields() => Authors();

    public string Ascii(int maximum)
    {
        var words = _random.Next(0, maximum);
        return string.Join(_random.Next(8) == 0 ? "  " : " ", Enumerable.Range(0, words).Select(_ => _random.Next(5) == 0 ? Pick(Words) + Pick(Words) : Pick(Words)));
    }

    /// <summary>
    /// Text around samples the expression itself spells (<see cref="BloodTableGenerator.Sample"/>), sometimes damaged,
    /// so that random text often matches the expression or nearly matches it.
    /// </summary>
    public string NearPattern(System.Text.RegularExpressions.Regex regex, string[] extra)
    {
        var text = new StringBuilder();
        var count = _random.Next(0, 5);
        for (var i = 0; i < count; i++)
        {
            switch (_random.Next(12))
            {
                case 0: text.Append(Pick(Whitespace)); break;
                case 1: text.Append(' '); break;
                case 2: text.Append(CodePoints(1)); break;
                case 3: text.Append(Pick(Words)); break;
                case 4: text.Append(Pick(extra)); break;
                case 5: text.Append(BloodTableGenerator.Sample(regex, _random).ToUpperInvariant()); break;
                case 6:
                    {
                        var sample = BloodTableGenerator.Sample(regex, _random);
                        text.Append(sample.Length > 1 ? sample.Remove(_random.Next(sample.Length), 1) : sample); // one unit missing
                        break;
                    }
                default: text.Append(BloodTableGenerator.Sample(regex, _random)); break;
            }
        }
        return text.ToString();
    }

    /// <summary>Every text of the JSON fixtures the tests ship (any depth), without duplicates.</summary>
    public static IReadOnlyList<string> FixtureTexts(IEnumerable<string> files)
    {
        var seen = new HashSet<string>(StringComparer.Ordinal);
        void Walk(JsonElement element)
        {
            switch (element.ValueKind)
            {
                case JsonValueKind.String: seen.Add(element.GetString()!); break;
                case JsonValueKind.Array: foreach (var item in element.EnumerateArray()) Walk(item); break;
                case JsonValueKind.Object: foreach (var property in element.EnumerateObject()) { seen.Add(property.Name); Walk(property.Value); } break;
            }
        }
        foreach (var file in files)
        {
            try
            {
                using var document = JsonDocument.Parse(File.ReadAllBytes(file));
                Walk(document.RootElement);
            }
            catch (JsonException) { }
        }
        return seen.Order(StringComparer.Ordinal).ToArray();
    }
}

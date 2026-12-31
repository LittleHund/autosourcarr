using AutoSourcarr.Core.Catalogue.Chapters;
using AutoSourcarr.Core.Catalogue.Tags;

namespace AutoSourcarr.Core.BloodCore;

/// <summary>What the library makes of one source tag (tags.blood, <c>tag_parse</c>): its namespace, its name as the
/// source wrote it, the normalized name, its key "namespace:normalized" and that key with the released alias applied.</summary>
internal sealed record TagFacts(string Namespace, string Name, string Normalized, string Key, string AutomaticKey);

/// <summary>
/// The catalogue operations of the matching core (operations 200 – 299, blood/autosourcarr_core/ops_catalogue.blood):
/// chapter numbering, tag normalisation, grouping and synonyms, case folding and code point order. Each method writes
/// one request, makes one call and reads one reply; the logic is in the library. A call the library does not answer
/// throws <see cref="MatchingCoreException"/>; there is no C# implementation to fall back on.
/// </summary>
internal static class BloodCatalogue
{
    private const uint CaseFoldOp = 205, TruncateOp = 202, RetainedTrimOp = 203, CompareCodePointsOp = 204, TablesOp = 209, ChapterDigitsOp = 210,
        ChapterParseOp = 211, ChapterWithPartOp = 212, ChapterResolveOp = 213, ChapterTitleOp = 214, ChapterCompareOp = 215, SeasonPlanOp = 216,
        SeasonApplyOp = 217, TagNormalizeOp = 220, TagParseOp = 221, TagMappingOp = 222, TagBuiltInOp = 223, TagValidateOp = 224, TagMapKeysOp = 225,
        TagCanonicalKeyOp = 226;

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

    // ---- Unicode ----
    // The app does not call these four: UnicodeCaseFold, UnicodeText and UnicodeCodePointComparer are C# (they serve
    // sign-in identity keys, package checks, canonical JSON and sorts, and must not depend on the library). The library
    // has its own copies for the chapter and tag logic; these methods exist so the parity tests can check the copies
    // against the C# originals.

    public static string CaseFold(string text) => TextToText(CaseFoldOp, "case fold", text);

    public static string Truncate(string text, int runes)
    {
        var writer = new WireWriter(stackalloc byte[512]);
        try
        {
            writer.Text(text); writer.Int32(runes);
            var reader = new WireReader(MatchingCore.Call(TruncateOp, "truncate", writer.Written));
            var result = reader.Text();
            reader.End();
            return result;
        }
        finally { writer.Dispose(); }
    }

    /// <summary>The range <c>UnicodeText.Trim</c> keeps.</summary>
    public static (int Start, int End) RetainedTrim(string text)
    {
        var writer = new WireWriter(stackalloc byte[512]);
        try
        {
            writer.Text(text);
            var reader = new WireReader(MatchingCore.Call(RetainedTrimOp, "trim", writer.Written));
            var start = reader.UInt32(); var end = reader.UInt32();
            reader.End();
            if (start > end || end > (uint)text.Length) throw MatchingCore.MalformedReply();
            return ((int)start, (int)end);
        }
        finally { writer.Dispose(); }
    }

    private static int Sign(ref WireReader reader)
    {
        var value = reader.Int32();
        reader.End();
        return value is -1 or 0 or 1 ? value : throw MatchingCore.MalformedReply();
    }

    public static int CompareCodePoints(string left, string right)
    {
        var writer = new WireWriter(stackalloc byte[512]);
        try
        {
            writer.Text(left); writer.Text(right);
            var reader = new WireReader(MatchingCore.Call(CompareCodePointsOp, "code point order", writer.Written));
            return Sign(ref reader);
        }
        finally { writer.Dispose(); }
    }

    /// <summary>The fingerprint of the generated tables of this area (gen_catalogue.blood) in the loaded library.</summary>
    public static string Tables()
    {
        var reader = new WireReader(MatchingCore.Call(TablesOp, "catalogue tables", []));
        var result = reader.Ascii();
        reader.End();
        return result;
    }

    // ---- chapters ----

    public static string ChapterDigits(string text, bool separators)
    {
        var writer = new WireWriter(stackalloc byte[512]);
        try
        {
            writer.Bool(separators); writer.Text(text);
            var reader = new WireReader(MatchingCore.Call(ChapterDigitsOp, "chapter digits", writer.Written));
            var result = reader.Text();
            reader.End();
            return result;
        }
        finally { writer.Dispose(); }
    }

    public static ParsedChapterName? ChapterParse(string name)
    {
        var writer = new WireWriter(stackalloc byte[512]);
        try
        {
            writer.Text(name);
            var reader = new WireReader(MatchingCore.Call(ChapterParseOp, "chapter parse", writer.Written));
            if (!reader.Bool()) { reader.End(); return null; }
            var number = reader.Double(); var part = reader.Int32(); var volume = reader.Double(); var season = reader.Int32(); var word = reader.Byte();
            reader.End();
            if (word > 2) throw MatchingCore.MalformedReply();
            return new(number, part, volume, season, (ChapterNumberWord)word);
        }
        finally { writer.Dispose(); }
    }

    public static double ChapterWithPart(double number, int part)
    {
        var writer = new WireWriter(stackalloc byte[16]);
        try
        {
            writer.Double(number); writer.Int32(part);
            var reader = new WireReader(MatchingCore.Call(ChapterWithPartOp, "chapter with part", writer.Written));
            var result = reader.Double();
            reader.End();
            return result;
        }
        finally { writer.Dispose(); }
    }

    public static double ChapterResolve(double number, string name)
    {
        var writer = new WireWriter(stackalloc byte[512]);
        try
        {
            writer.Double(number); writer.Text(name);
            var reader = new WireReader(MatchingCore.Call(ChapterResolveOp, "chapter resolve", writer.Written));
            var result = reader.Double();
            reader.End();
            return result;
        }
        finally { writer.Dispose(); }
    }

    public static string ChapterTitle(string name) => TextToText(ChapterTitleOp, "chapter title", name);

    public static int ChapterCompare(double left, double right)
    {
        var writer = new WireWriter(stackalloc byte[16]);
        try
        {
            writer.Double(left); writer.Double(right);
            var reader = new WireReader(MatchingCore.Call(ChapterCompareOp, "chapter order", writer.Written));
            return Sign(ref reader);
        }
        finally { writer.Dispose(); }
    }

    private static Dictionary<int, double> Offsets(ref WireReader reader)
    {
        var count = reader.UInt32();
        var offsets = new Dictionary<int, double>();
        for (var i = 0u; i < count; i++)
        {
            var season = reader.Int32(); var offset = reader.Double();
            if (!offsets.TryAdd(season, offset)) throw MatchingCore.MalformedReply();
        }
        reader.End();
        return offsets;
    }

    /// <summary>The offsets by season of <c>SeasonContinuation.Plan</c>.</summary>
    public static Dictionary<int, double> SeasonPlan(IEnumerable<(double Number, string Name)> chapters)
    {
        var writer = new WireWriter(stackalloc byte[1024]);
        try
        {
            // The count is known only after the walk: the list is written first and the count in front of it after.
            var body = new WireWriter(stackalloc byte[1024]);
            try
            {
                var count = 0u;
                foreach (var (number, name) in chapters) { body.Double(number); body.Text(name ?? ""); count++; }
                writer.UInt32(count); writer.Record(body.Written);
            }
            finally { body.Dispose(); }
            var reader = new WireReader(MatchingCore.Call(SeasonPlanOp, "season plan", writer.Written));
            return Offsets(ref reader);
        }
        finally { writer.Dispose(); }
    }

    public static double SeasonApply(double number, string name, IReadOnlyDictionary<int, double> offsets)
    {
        var writer = new WireWriter(stackalloc byte[512]);
        try
        {
            writer.Double(number); writer.Text(name); writer.UInt32((uint)offsets.Count);
            foreach (var (season, offset) in offsets) { writer.Int32(season); writer.Double(offset); }
            var reader = new WireReader(MatchingCore.Call(SeasonApplyOp, "season apply", writer.Written));
            var result = reader.Double();
            reader.End();
            return result;
        }
        finally { writer.Dispose(); }
    }

    // ---- tags ----

    public static string TagNormalize(string value) => TextToText(TagNormalizeOp, "tag normalize", value);

    /// <summary><c>GalleryTagEquivalence.Tag</c> without its JSON: <paramref name="structured"/> says the value was an
    /// object with <paramref name="name"/> and <paramref name="ns"/>; otherwise it was the text <paramref name="name"/>.
    /// Null when it is not a tag.</summary>
    public static TagFacts? Tag(bool structured, string name, string ns)
    {
        var writer = new WireWriter(stackalloc byte[512]);
        try
        {
            writer.Bool(structured); writer.Text(name); writer.Text(ns);
            var reader = new WireReader(MatchingCore.Call(TagParseOp, "tag", writer.Written));
            if (!reader.Bool()) { reader.End(); return null; }
            var result = new TagFacts(reader.Text(), reader.Text(), reader.Text(), reader.Text(), reader.Text());
            reader.End();
            return result;
        }
        finally { writer.Dispose(); }
    }

    /// <summary>The answer of the grouping: <see cref="Code"/> 0 with the groups, or 1 (id twice), 2 (id unknown) with
    /// <see cref="Id"/>, or 3 (a "same" review contradicts a "different" one).</summary>
    internal readonly record struct TagGroups(int Code, long Id, List<KeyValuePair<string, string>> Groups);

    /// <summary>An id: the 64 bits of the long, low half first.</summary>
    private static void Id(ref WireWriter writer, long value) { writer.UInt32((uint)value); writer.UInt32((uint)(value >> 32)); }

    /// <summary><c>GalleryTagEquivalence.Mapping</c>: decisions are 1 same, 2 different, 0 anything else.</summary>
    public static TagGroups TagMapping(bool strict, IReadOnlyList<(long Id, string Namespace, string Name)> rows, IReadOnlyList<(long Left, long Right, byte Decision)> reviews)
    {
        var writer = new WireWriter(stackalloc byte[1024]);
        try
        {
            writer.Bool(strict);
            writer.UInt32((uint)rows.Count);
            foreach (var (id, ns, name) in rows) { Id(ref writer, id); writer.Text(ns); writer.Text(name); }
            writer.UInt32((uint)reviews.Count);
            foreach (var (left, right, decision) in reviews) { Id(ref writer, left); Id(ref writer, right); writer.Byte(decision); }
            var reader = new WireReader(MatchingCore.Call(TagMappingOp, "tag groups", writer.Written));
            var code = reader.Byte();
            var groups = new List<KeyValuePair<string, string>>();
            long subject = 0;
            if (code == 0)
            {
                var count = reader.UInt32();
                for (var i = 0u; i < count; i++) groups.Add(new(reader.Text(), reader.Text()));
            }
            else if (code is 1 or 2) { var low = reader.UInt32(); subject = (long)(low | ((ulong)reader.UInt32() << 32)); }
            else if (code != 3) throw MatchingCore.MalformedReply();
            reader.End();
            return new(code, subject, groups);
        }
        finally { writer.Dispose(); }
    }

    private static List<TagSynonym> Synonyms(ref WireReader reader, string origin)
    {
        var count = reader.UInt32();
        var result = new List<TagSynonym>();
        for (var i = 0u; i < count; i++) result.Add(new TagSynonym(reader.Text(), reader.Text(), reader.Text(), origin));
        return result;
    }

    public static IReadOnlyList<TagSynonym> TagBuiltIn()
    {
        var reader = new WireReader(MatchingCore.Call(TagBuiltInOp, "built-in synonyms", []));
        var result = Synonyms(ref reader, "built-in");
        reader.End();
        return result.ToArray();
    }

    /// <summary>The answer of the validation: <see cref="Code"/> 0 with the cleaned entries; 1 to 4 with the position
    /// of the entry at fault (no name, protected namespace, means itself, listed twice); 5 with the key of a loop.</summary>
    internal readonly record struct TagValidation(int Code, int Index, string Key, IReadOnlyList<TagSynonym> Cleaned);

    /// <summary><c>TagSynonyms.Validate</c> for the first <paramref name="count"/> entries.</summary>
    public static TagValidation TagValidate(IReadOnlyList<TagSynonym> synonyms, int count)
    {
        var writer = new WireWriter(stackalloc byte[1024]);
        try
        {
            writer.UInt32((uint)count);
            for (var i = 0; i < count; i++) { writer.Text(synonyms[i].Namespace); writer.Text(synonyms[i].From); writer.Text(synonyms[i].To); }
            var reader = new WireReader(MatchingCore.Call(TagValidateOp, "synonym validation", writer.Written));
            var code = reader.Byte();
            TagValidation result;
            if (code == 0) result = new(0, 0, "", Synonyms(ref reader, "user").ToArray());
            else if (code is >= 1 and <= 4)
            {
                var index = reader.UInt32();
                if (index >= (uint)count) throw MatchingCore.MalformedReply();
                result = new(code, (int)index, "", []);
            }
            else if (code == 5) result = new(5, 0, reader.Text(), []);
            else throw MatchingCore.MalformedReply();
            reader.End();
            return result;
        }
        finally { writer.Dispose(); }
    }

    /// <summary>A synonym map as requests carry it: the user's entries, then the reviewed groups.</summary>
    public static byte[] TagMapRecord(IReadOnlyList<TagSynonym> user, IReadOnlyDictionary<string, string> reviewed)
    {
        var writer = new WireWriter(stackalloc byte[1024]);
        try
        {
            writer.UInt32((uint)user.Count);
            foreach (var item in user) { writer.Text(item.Namespace); writer.Text(item.From); writer.Text(item.To); }
            writer.UInt32((uint)reviewed.Count);
            foreach (var (key, group) in reviewed) { writer.Text(key); writer.Text(group); }
            return writer.Written.ToArray();
        }
        finally { writer.Dispose(); }
    }

    /// <summary><c>TagSynonymMap.Mapping</c>: the canonical key of every key the map knows, or the key of a loop.</summary>
    public static (string? Loop, Dictionary<string, string> Mapping) TagMapKeys(ReadOnlySpan<byte> record)
    {
        var reader = new WireReader(MatchingCore.Call(TagMapKeysOp, "synonym map", record));
        var mapping = new Dictionary<string, string>(StringComparer.Ordinal);
        if (reader.Bool())
        {
            var loop = reader.Text();
            reader.End();
            return (loop, mapping);
        }
        var count = reader.UInt32();
        for (var i = 0u; i < count; i++)
        {
            var key = reader.Text();
            mapping[key] = reader.Text();
        }
        reader.End();
        return (null, mapping);
    }

    /// <summary><c>TagSynonymMap.CanonicalKey</c> of one key; null when the entries form a loop.</summary>
    public static string? TagCanonicalKey(ReadOnlySpan<byte> record, string key)
    {
        var writer = new WireWriter(stackalloc byte[1024]);
        try
        {
            writer.Record(record); writer.Text(key);
            var reader = new WireReader(MatchingCore.Call(TagCanonicalKeyOp, "canonical tag", writer.Written));
            var result = reader.Bool() ? null : reader.Text();
            reader.End();
            return result;
        }
        finally { writer.Dispose(); }
    }
}

using System.Globalization;
using System.IO.Compression;
using System.Text;
using AutoSourcarr.Core.BloodCore;
using AutoSourcarr.Core.Imports.Backup;
using AutoSourcarr.Core.Sources.Repositories;
using AutoSourcarr.Core.Sources.Repositories.Generated;
using AutoSourcarr.Tests.BloodCore.Reference;
using Google.Protobuf;
using static AutoSourcarr.Tests.BloodCore.BloodParity;

namespace AutoSourcarr.Tests.BloodCore;

/// <summary>
/// The file parsers of the Blood library (operations 310 – 312) against the C# code they replaced, which read the
/// same bytes with the generated Google.Protobuf parsers (BloodCore/Reference/Files*.cs). The inputs are what an
/// outsider can send: the repository's sample files, documents written by a schema-aware generator (known fields,
/// unknown fields, other wire types, groups, odd but valid varints), and the same damaged: cut short, lengths that lie,
/// bits flipped, bytes inserted and removed, groups nested past the limit. A result is everything the app's public
/// method returns, or the refusal with its message. "Not decodable" messages are compared without the old parser's
/// own wording, and a reference that fails with another exception than its own refusal counts as a refusal.
/// </summary>
internal static class BloodFilesParityTests
{
    private const string NotDecodable = "Backup could not be decoded as a Mihon/Tachiyomi protobuf backup";
    private const string IndexNotDecodable = "Extension index could not be decoded as index.pb protobuf";
    private const string RecordTooLarge = "A single record of the backup (one manga with all its chapters) is larger than 8 MiB; this backup cannot be read";
    private static readonly Uri PbUrl = new("https://raw.githubusercontent.com/keiyoushi/extensions/repo/index.pb");

    public static void Register(TestSuite suite)
    {
        suite.Add("blood parity: index.pb documents are read as the generated protobuf parser read them (samples, generated, damaged and hostile documents)", IndexDocuments);
        suite.Add("blood parity: Mihon and Tachiyomi backups are read as the generated protobuf parser read them (samples, generated, damaged and hostile backups)", Backups);
        suite.Add("blood parity: the backup limits are enforced by the check and by the reading alike, on what the generated parser reads, also across windows", BackupCounts);
        suite.Add("blood parity: a backup read in windows gives the same result, and a record larger than a window is refused", BackupWindows);
        suite.Add("blood parity: backup limits and lengths that overflowed the old reader's counters", BackupLimitsAndHostileLengths);
    }

    // ---- outcomes ----

    private sealed class Outcomes
    {
        public long Accepted, Refused;
        /// <summary>Exceptions of the reference other than its own refusal, by type: counted as "not decodable".</summary>
        public readonly SortedDictionary<string, long> Unclean = new(StringComparer.Ordinal);
        public int Dumped;

        public string Detail() => Accepted.ToString("N0", CultureInfo.InvariantCulture) + " accepted, " + Refused.ToString("N0", CultureInfo.InvariantCulture) + " refused by both"
            + (Unclean.Count == 0 ? "" : "; the reference failed without its own refusal on " + string.Join(", ", Unclean.Select(item => item.Value.ToString("N0", CultureInfo.InvariantCulture) + " inputs with " + item.Key)));
    }

    private static string Hex(ReadOnlySpan<byte> data) => data.Length <= 64 ? Convert.ToHexString(data) : Convert.ToHexString(data[..64]) + "…(" + data.Length + " bytes)";

    private static void Compare(Tally tally, Outcomes outcomes, string function, byte[] data, string expected, string actual)
    {
        if (expected.StartsWith("refused: ", StringComparison.Ordinal)) outcomes.Refused++; else outcomes.Accepted++;
        if (!string.Equals(expected, actual, StringComparison.Ordinal) && outcomes.Dumped++ < 6 && data.Length <= 8192)
            Console.WriteLine("blood parity difference in " + function + ", input " + Convert.ToHexString(data) + "\n  reference: " + BloodParity.Shown(expected) + "\n  library:   " + BloodParity.Shown(actual));
        tally.Same(function, Hex(data), expected, actual);
    }

    private static void Append(StringBuilder text, string? value) => text.Append(value is null ? "<null>" : value).Append('\u0001');
    private static void Append(StringBuilder text, long value) => text.Append(value.ToString(CultureInfo.InvariantCulture)).Append('\u0001');

    private static string Shown(RepositoryIndex index)
    {
        var text = new StringBuilder();
        Append(text, index.Name); Append(text, index.BadgeLabel); Append(text, index.IsLegacy ? 1 : 0); Append(text, index.Extensions.Count);
        foreach (var row in index.Extensions)
        {
            Append(text, row.Name); Append(text, row.Package); Append(text, row.Lang); Append(text, row.ApkUrl); Append(text, row.IconUrl); Append(text, row.JarUrl);
            Append(text, row.LibraryVersion); Append(text, row.VersionCode); Append(text, row.VersionName); Append(text, row.ContentWarning); Append(text, row.Nsfw ? 1 : 0);
            Append(text, row.Sources.Count);
            foreach (var source in row.Sources) { Append(text, source.Id); Append(text, source.Name); Append(text, source.Lang); Append(text, source.BaseUrl); }
        }
        return text.ToString();
    }

    private static string Shown(BackupLibrary library)
    {
        var text = new StringBuilder();
        Append(text, library.Format); Append(text, library.Compression); Append(text, library.Version); Append(text, library.Categories); Append(text, library.ExtensionRepos);
        Append(text, library.Sources.Count);
        foreach (var source in library.Sources) { Append(text, source.SourceId); Append(text, source.Name); }
        Append(text, library.Manga.Count);
        foreach (var item in library.Manga)
        {
            Append(text, item.Source); Append(text, item.SourceName); Append(text, item.Url); Append(text, item.Title); Append(text, item.Artist); Append(text, item.Author);
            Append(text, item.Description); Append(text, item.Genre.Count); foreach (var genre in item.Genre) Append(text, genre);
            Append(text, item.Status); Append(text, item.ThumbnailUrl); Append(text, item.DateAdded); Append(text, item.Favorite ? 1 : 0); Append(text, item.Version);
            Append(text, item.Notes); Append(text, item.Initialized ? 1 : 0); Append(text, item.Chapters); Append(text, item.ReadChapters); Append(text, item.Tracking);
            Append(text, item.ExcludedScanlators.Count); foreach (var scanlator in item.ExcludedScanlators) Append(text, scanlator);
        }
        // The JSON the import stores must be the same too.
        text.Append(library.ToJson().ToJsonString());
        return text.ToString();
    }

    private static string IndexOutcome(Func<RepositoryIndex> parse, Outcomes? reference)
    {
        try { return Shown(parse()); }
        catch (InvalidDataException error) { return "refused: " + error.Message; }
        catch (MatchingCoreException error) { return "NOT ANSWERED: " + error.Message; }
        catch (Exception error) when (reference is not null)
        {
            reference.Unclean[error.GetType().Name] = reference.Unclean.GetValueOrDefault(error.GetType().Name) + 1;
            return "refused: " + IndexNotDecodable;
        }
    }

    private static string BackupOutcome(Func<BackupLibrary> read, Outcomes? reference)
    {
        try { return Shown(read()); }
        catch (BackupDecodeException error) { return "refused: " + (error.Message.StartsWith(NotDecodable, StringComparison.Ordinal) ? NotDecodable : error.Message); }
        catch (MatchingCoreException error) { return "NOT ANSWERED: " + error.Message; }
        catch (Exception error) when (reference is not null)
        {
            reference.Unclean[error.GetType().Name] = reference.Unclean.GetValueOrDefault(error.GetType().Name) + 1;
            return "refused: " + NotDecodable;
        }
    }

    // ---- the generator ----

    /// <summary>Kinds: V varint, T text, B bytes, F fixed32, M message, P varint that may be packed, L Tachiyomi's legacy source bytes.</summary>
    private sealed record Field(int Number, char Kind, string? Message = null);

    private static Field[] Fields(string kinds, params (int Number, string Message)[] messages)
    {
        // "1T 2T 5V": number and kind; message fields are given separately.
        var fields = kinds.Split(' ', StringSplitOptions.RemoveEmptyEntries).Select(item => new Field(int.Parse(item[..^1], CultureInfo.InvariantCulture), item[^1])).ToList();
        fields.AddRange(messages.Select(item => new Field(item.Number, 'M', item.Message)));
        return [.. fields];
    }

    private static readonly Dictionary<string, Field[]> IndexSchema = new(StringComparer.Ordinal)
    {
        ["Document"] = Fields("1T 2T", (101, "List"), (101, "List")),
        ["List"] = Fields("", (1, "Extension")),
        ["Extension"] = Fields("1T 2T 4T 5V 6T 7V", (3, "Resources"), (3, "Resources"), (8, "Source"), (8, "Source"), (8, "Source")),
        ["Resources"] = Fields("1T 1T 2T 501T"),
        ["Source"] = Fields("1V 2T 3T 4T"),
    };

    private static readonly Dictionary<string, Field[]> BackupSchema = new(StringComparer.Ordinal)
    {
        ["Backup"] = Fields("100L", (1, "Manga"), (1, "Manga"), (1, "Manga"), (1, "Manga"), (2, "Category"), (101, "Source"), (101, "Source"), (104, "Preference"), (105, "SourcePreferences"), (106, "Repo")),
        ["Manga"] = Fields("1V 2B 3T 4T 5T 6T 7T 8V 9T 10T 11V 12V 13V 14V 15V 17P 100V 101V 102B 103V 105V 106V 107V 108T 109V 110T 111V 112B 113V",
            (16, "Chapter"), (16, "Chapter"), (16, "Chapter"), (18, "Tracking"), (104, "History")),
        ["Chapter"] = Fields("1T 2T 3T 4V 4V 5V 6V 7V 8V 9F 10V 11V 12V 13B"),
        ["Category"] = Fields("1T 2V 3V 100V"),
        ["Source"] = Fields("1T 1T 2V 2V"),
        ["Tracking"] = Fields("1V 2V 3V 4T 5T 6F 7V 8F 9V 10V 11V 12V 100V"),
        ["History"] = Fields("1T 2V 3V"),
        ["Preference"] = Fields("1T 2B"),
        ["SourcePreferences"] = Fields("1T", (2, "Preference")),
        ["Repo"] = Fields("1T 2T 3T 4T 5T 6T 7V 8T"),
    };

    private sealed class Wire
    {
        public readonly List<byte> Bytes = [];
        /// <summary>Five-byte lengths to be set, once the absolute position is known, to 2^31 minus that position plus Delta.</summary>
        public readonly List<(int At, int Delta)> Patches = [];

        public void Add(Wire child)
        {
            foreach (var (at, delta) in child.Patches) Patches.Add((at + Bytes.Count, delta));
            Bytes.AddRange(child.Bytes);
        }
    }

    private sealed class Fuzzer(int seed, Dictionary<string, Field[]> schema)
    {
        public readonly Random Random = new(seed);
        /// <summary>How likely one construct is written wrongly (0 for a document that must be readable).</summary>
        private double _chaos;

        private static readonly string[] Texts =
        [
            "", "", "a", "en", "ja", "all", "en", "1.4", "1.4.12", "Tachiyomi: Asura Scans", "Tachiyomi: ", "MangaDex", "eu.kanade.tachiyomi.extension.en.asurascans",
            "https://cdn.example/apk/asura.apk", "apk/asura.apk", "icon/asura.png", "../jar/asura.jar", "//cdn.example/x.apk", "javascript:alert(1)", "ftp://example.org/x.apk",
            "http://[::1", " ", "  spaced name  ", "\t", "https://asura.example", "/manga/solo-leveling", "Solo Leveling", "進撃の巨人", "Gotōge Koyoharu", "😀 emoji", "Action",
            "Scanlator A", "{\"k\":1}", "a note\nwith lines", "HTTP://UPPER.EXAMPLE/A.APK", "https://user:pw@host.example:8443/p?q=1#f",
        ];

        private static readonly byte[][] BrokenTexts =
        [
            [0xff], [0xc3], [0xe2, 0x82], [0xed, 0xa0, 0x80], [0xc0, 0x80], [0xf8, 0x88, 0x80, 0x80, 0x80], [0x61, 0x80, 0x62], [0xf0, 0x9f, 0x98], [0xf4, 0x90, 0x80, 0x80], [0xef, 0xbf, 0xbe],
            [0x20, 0xff, 0x20], [0x00], [0x41, 0x00, 0x42],
        ];

        private static readonly ulong[] Numbers =
        [
            0, 0, 1, 1, 2, 3, 4, 5, 7, 42, 127, 128, 300, 16383, 16384, int.MaxValue, 1UL << 31, uint.MaxValue, 1UL << 32, (1UL << 32) + 2, (1UL << 32) + 3,
            ulong.MaxValue, 1UL << 63, (1UL << 63) | 5, unchecked((ulong)-1234567890123L), long.MaxValue, 1700000000000,
        ];

        private bool Chance(double probability) => Random.NextDouble() < probability;

        public byte[] Document(string root, int most)
        {
            var roll = Random.Next(100);
            _chaos = roll < 45 ? 0 : roll < 80 ? 0.004 : 0.03;
            var wire = Message(root, most);
            var bytes = wire.Bytes.ToArray();
            foreach (var (at, delta) in wire.Patches)
            {
                var value = unchecked((uint)(0x80000000L - (at + 5) + delta));
                for (var index = 0; index < 5; index++) bytes[at + index] = (byte)((value >> (7 * index) & 0x7f) | (index < 4 ? 0x80u : 0));
            }
            return bytes;
        }

        private static int Most(string message) => message switch { "Manga" => 16, "List" => 12, "Extension" => 12, "Backup" => 10, _ => 6 };

        private Wire Message(string name, int most)
        {
            var wire = new Wire();
            var fields = schema[name];
            for (var left = Random.Next(most + 1); left > 0; left--) One(wire, fields);
            return wire;
        }

        private void One(Wire wire, Field[] fields)
        {
            if (Chance(_chaos)) { Broken(wire); return; }
            var roll = Random.NextDouble();
            if (roll < 0.82) Known(wire, fields[Random.Next(fields.Length)]);
            else if (roll < 0.88) WrongWire(wire, fields[Random.Next(fields.Length)]);
            else if (roll < 0.96) Unknown(wire);
            else Group(wire);
        }

        public void Varint(List<byte> bytes, ulong value)
        {
            var start = bytes.Count;
            while (value >= 0x80) { bytes.Add((byte)(value | 0x80)); value >>= 7; }
            bytes.Add((byte)value);
            var length = bytes.Count - start;
            if (length < 10 && Chance(0.03))
            {
                // Valid but not the shortest form: zero groups appended, ten bytes at most.
                bytes[^1] |= 0x80;
                for (var pad = Random.Next(10 - length); pad > 0; pad--) bytes.Add(0x80);
                bytes.Add(0);
            }
            else if (length == 10 && Chance(0.3)) bytes[^1] = (byte)(bytes[^1] | Random.Next(1, 64) << 1); // bits past the 64th are dropped
            if (Chance(_chaos * 0.2))
            {
                // Ten bytes that all continue: never valid.
                bytes.RemoveRange(start, bytes.Count - start);
                for (var index = 0; index < 10; index++) bytes.Add((byte)(0x80 | Random.Next(128)));
                bytes.Add((byte)Random.Next(128));
            }
        }

        private void Tag(Wire wire, long field, int type)
        {
            var value = (ulong)field << 3 | (uint)type;
            if (Chance(0.01)) value |= (ulong)Random.Next(1, 1 << 20) << 32; // only the low 32 bits are the tag
            Varint(wire.Bytes, value);
        }

        private void Length(Wire wire, int actual, bool patch = false)
        {
            if (Chance(_chaos))
            {
                switch (Random.Next(patch ? 12 : 9))
                {
                    case 0: Varint(wire.Bytes, (ulong)Math.Max(0, actual - 1)); return;
                    case 1: Varint(wire.Bytes, (ulong)actual + 1); return;
                    case 2: Varint(wire.Bytes, (ulong)(actual + Random.Next(2, 300))); return;
                    case 3: Varint(wire.Bytes, 0); return;
                    case 4: Varint(wire.Bytes, 0x7fffffff); return;
                    case 5: Varint(wire.Bytes, 0x80000000); return;
                    case 6: Varint(wire.Bytes, 0xffffffff); return;
                    case 7: Varint(wire.Bytes, 0x7f000000); return;
                    case 8: Varint(wire.Bytes, (uint)actual | 0xffffffff00000000); return;
                    default:
                        wire.Patches.Add((wire.Bytes.Count, Random.Next(-2, 3)));
                        wire.Bytes.AddRange([0x80, 0x80, 0x80, 0x80, 0x00]);
                        return;
                }
            }
            // Valid: only the low 32 bits of a length count.
            Varint(wire.Bytes, Chance(0.004) ? (uint)actual | (ulong)Random.Next(1, 1000) << 32 : (uint)actual);
        }

        private byte[] Text()
        {
            var roll = Random.Next(100);
            if (roll < 70) return Encoding.UTF8.GetBytes(Texts[Random.Next(Texts.Length)]);
            if (roll < 80) return Encoding.UTF8.GetBytes(Texts[Random.Next(Texts.Length)] + " " + Random.Next(1000).ToString(CultureInfo.InvariantCulture));
            if (roll < 90) return BrokenTexts[Random.Next(BrokenTexts.Length)];
            if (roll < 97) { var bytes = new byte[Random.Next(1, 14)]; Random.NextBytes(bytes); return bytes; }
            return Encoding.UTF8.GetBytes(string.Concat(Enumerable.Repeat(Texts[Random.Next(Texts.Length)] + " ", Random.Next(20, 200))));
        }

        private ulong Number() => Chance(0.8) ? Numbers[Random.Next(Numbers.Length)] : Chance(0.5) ? (ulong)Random.Next(0, 5000) : (ulong)Random.NextInt64();

        private void Delimited(Wire wire, long field, byte[] payload)
        {
            Tag(wire, field, 2);
            Length(wire, payload.Length);
            wire.Bytes.AddRange(payload);
        }

        private void Known(Wire wire, Field field)
        {
            switch (field.Kind)
            {
                case 'V': Tag(wire, field.Number, 0); Varint(wire.Bytes, Number()); break;
                case 'T' or 'B': Delimited(wire, field.Number, Text()); break;
                case 'F': Tag(wire, field.Number, 5); wire.Bytes.AddRange(BitConverter.GetBytes(Random.Next())); break;
                case 'L': Delimited(wire, field.Number, LegacySource()); break;
                case 'P':
                    if (Chance(0.4)) { Tag(wire, field.Number, 0); Varint(wire.Bytes, Number()); break; }
                    var packed = new Wire();
                    if (Chance(0.3)) { Tag(packed, 8, 0); Varint(packed.Bytes, Number()); } // also readable as a field, should the length be taken as empty
                    else for (var left = Random.Next(6); left > 0; left--) Varint(packed.Bytes, Number());
                    Tag(wire, field.Number, 2);
                    Length(wire, packed.Bytes.Count, patch: true);
                    wire.Add(packed);
                    break;
                default:
                    var child = Message(field.Message!, Most(field.Message!));
                    Tag(wire, field.Number, 2);
                    Length(wire, child.Bytes.Count, patch: true);
                    wire.Add(child);
                    break;
            }
        }

        private void Payload(Wire wire, int type)
        {
            switch (type)
            {
                case 0: Varint(wire.Bytes, Number()); break;
                case 1: wire.Bytes.AddRange(BitConverter.GetBytes(Random.NextInt64())); break;
                case 5: wire.Bytes.AddRange(BitConverter.GetBytes(Random.Next())); break;
                default: var bytes = Text(); Length(wire, bytes.Length); wire.Bytes.AddRange(bytes); break;
            }
        }

        private static readonly int[] PlainTypes = [0, 1, 2, 5];

        private void WrongWire(Wire wire, Field field)
        {
            var expected = field.Kind switch { 'V' or 'P' => 0, 'F' => 5, _ => 2 };
            var type = PlainTypes[Random.Next(PlainTypes.Length)];
            if (type == expected) type = expected == 1 ? 0 : 1;
            Tag(wire, field.Number, type);
            Payload(wire, type);
        }

        private void Unknown(Wire wire)
        {
            long number = Random.Next(10) switch { 0 => Random.Next(1, 200), 1 => 536870911, _ => Random.Next(2000, 3000) };
            var type = PlainTypes[Random.Next(PlainTypes.Length)];
            Tag(wire, number, type);
            Payload(wire, type);
        }

        private void Group(Wire wire)
        {
            var roll = Random.Next(100);
            var depth = roll < 60 ? 1 : roll < 85 ? Random.Next(2, 5) : roll < 95 ? Random.Next(94, 103) : roll < 98 ? 1000 : 20000;
            var numbers = new long[depth];
            for (var index = 0; index < depth; index++) numbers[index] = depth > 8 ? 1 : Random.Next(1, 40);
            foreach (var number in numbers) Tag(wire, number, 3);
            for (var left = Random.Next(3); left > 0; left--) Unknown(wire);
            if (Chance(_chaos * 3))
            {
                switch (Random.Next(3))
                {
                    case 0: numbers[Random.Next(depth)] += 1; break;         // an end tag of another field
                    case 1: numbers = numbers[1..]; break;                    // the last end tag is missing
                    default: Tag(wire, numbers[^1], 4); break;                 // one end tag too many
                }
            }
            for (var index = numbers.Length - 1; index >= 0; index--) Tag(wire, numbers[index], 4);
        }

        private void Broken(Wire wire)
        {
            switch (Random.Next(5))
            {
                case 0: Tag(wire, Random.Next(1, 40), 4); break;                                  // an end tag without its start
                case 1: Tag(wire, Random.Next(1, 40), Random.Next(6, 8)); break;                  // wire types that do not exist
                case 2: wire.Bytes.Add((byte)Random.Next(8)); Payload(wire, 0); break;            // field number 0
                case 3: wire.Bytes.Add((byte)(0x80 | Random.Next(128))); break;                   // a byte that makes the next tag part of a varint
                default: var bytes = new byte[Random.Next(1, 7)]; Random.NextBytes(bytes); wire.Bytes.AddRange(bytes); break;
            }
        }

        /// <summary>Tachiyomi's BrokenBackupSource { 0: name, 1: sourceId }: written as it was, with odd fields and damage.</summary>
        private byte[] LegacySource()
        {
            var wire = new Wire();
            for (var left = Random.Next(5); left > 0; left--)
            {
                switch (Random.Next(12))
                {
                    case < 4: Varint(wire.Bytes, 2); var name = Text(); Varint(wire.Bytes, (ulong)name.Length); wire.Bytes.AddRange(name); break;
                    case < 8: Varint(wire.Bytes, 8); Varint(wire.Bytes, Number()); break;
                    case 8: Varint(wire.Bytes, (ulong)Random.Next(0, 64)); Varint(wire.Bytes, Number()); break;
                    case 9: wire.Bytes.Add((byte)(Random.Next(0, 8) << 3 | 1)); wire.Bytes.AddRange(BitConverter.GetBytes(Random.NextInt64()).AsSpan(0, Random.Next(6, 9)).ToArray()); break;
                    case 10: wire.Bytes.Add((byte)(Random.Next(0, 8) << 3 | 5)); wire.Bytes.AddRange(BitConverter.GetBytes(Random.Next())); break;
                    default: var bytes = new byte[Random.Next(1, 5)]; Random.NextBytes(bytes); wire.Bytes.AddRange(bytes); break;
                }
            }
            return [.. wire.Bytes];
        }

        private static readonly byte[] Special = [0x00, 0xff, 0x80, 0x7f, 0x01, 0x0a, 0x0b, 0x0c, 0x12, 0x82];

        /// <summary>Damage of the kind a broken download, a bad disk or an attacker produces.</summary>
        public byte[] Damage(byte[] data)
        {
            var bytes = new List<byte>(data);
            for (var left = Random.Next(1, 4); left > 0; left--)
            {
                var at = bytes.Count == 0 ? 0 : Random.Next(bytes.Count);
                switch (Random.Next(8))
                {
                    case 0: bytes.RemoveRange(at, bytes.Count - at); break;                                           // cut short
                    case 1 or 2: if (bytes.Count > 0) bytes[at] ^= (byte)(1 << Random.Next(8)); break;                 // one bit
                    case 3: if (bytes.Count > 0) bytes[at] = Special[Random.Next(Special.Length)]; break;
                    case 4: var extra = new byte[Random.Next(1, 9)]; Random.NextBytes(extra); bytes.InsertRange(at, extra); break;
                    case 5: bytes.RemoveRange(at, Math.Min(bytes.Count - at, Random.Next(1, 9))); break;
                    case 6: bytes.InsertRange(at, bytes.GetRange(at, Math.Min(bytes.Count - at, Random.Next(1, 40)))); break; // a stretch twice
                    default: if (bytes.Count > 0) bytes[at] = (byte)Random.Next(256); break;
                }
            }
            return [.. bytes];
        }

        public byte[] Next(string root, int most)
        {
            var document = Document(root, most);
            return Chance(0.3) ? Damage(document) : document;
        }
    }

    // ---- index.pb ----

    /// <summary>Documents the reference serializer writes: the shapes of a real repository index.</summary>
    private static IEnumerable<byte[]> IndexSamples()
    {
        var keiyoushi = new IndexDocument { Name = "Keiyoushi", BadgeLabel = "KEI", ExtensionList = new IndexExtensionList() };
        var langs = new[] { "en", "ja", "es", "pt-BR", "all", "zh-Hans", "ko" };
        for (var index = 0; index < 60; index++)
        {
            var row = new IndexExtension
            {
                Name = "Tachiyomi: Source " + index, Pkg = "eu.kanade.tachiyomi.extension." + langs[index % langs.Length].ToLowerInvariant() + ".source" + index,
                Resources = new IndexResources { ApkUrl = "apk/tachiyomi-" + index + "-v1.4." + index + ".apk", IconUrl = "icon/source" + index + ".png", JarUrl = index % 3 == 0 ? "jar/source" + index + ".jar" : "" },
                Lib = "1.4", Code = index, Version = "1.4." + index, ContentWarning = index % 4,
            };
            for (var source = 0; source <= index % 4; source++)
                row.Sources.Add(new IndexSource { Id = unchecked(long.MinValue + index * 7919L * (source + 1)), Name = "Source " + index, Lang = index % 5 == 0 ? langs[source % langs.Length] : langs[index % langs.Length], BaseUrl = "https://source" + index + ".example" });
            keiyoushi.ExtensionList.Extensions.Add(row);
        }
        yield return keiyoushi.ToByteArray();
        yield return new IndexDocument { ExtensionList = new IndexExtensionList() }.ToByteArray();
        yield return new IndexDocument { Name = "No list" }.ToByteArray();
        yield return new IndexDocument
        {
            Name = "Odd rows", ExtensionList = new IndexExtensionList
            {
                Extensions =
                {
                    new IndexExtension { Name = "No package", Resources = new IndexResources { ApkUrl = "apk/none.apk" } },
                    new IndexExtension { Name = "No resources", Pkg = "eu.kanade.tachiyomi.extension.en.none" },
                    new IndexExtension { Name = "Script", Pkg = "eu.kanade.tachiyomi.extension.en.script", Resources = new IndexResources { ApkUrl = "javascript:alert(1)" } },
                    new IndexExtension { Name = "Tachiyomi: Minimal", Pkg = "p", Resources = new IndexResources { ApkUrl = "https://cdn.example/a.apk" }, ContentWarning = -1, Code = long.MinValue,
                        Sources = { new IndexSource { Id = long.MinValue }, new IndexSource { Id = long.MaxValue, Lang = "ja" } } },
                },
            },
        }.ToByteArray();
        // The list split over two occurrences of field 101, and a row whose resources come in two parts.
        var first = new IndexDocument { Name = "Split", ExtensionList = new IndexExtensionList { Extensions = { new IndexExtension { Name = "One", Pkg = "one", Resources = new IndexResources { ApkUrl = "apk/one.apk" } } } } }.ToByteArray();
        var second = new IndexDocument { BadgeLabel = "S", ExtensionList = new IndexExtensionList { Extensions = { new IndexExtension { Name = "Two", Pkg = "two", Resources = new IndexResources { ApkUrl = "apk/two.apk" } } } } }.ToByteArray();
        yield return [.. first, .. second];
        var half = new IndexExtension { Name = "Halves", Pkg = "halves", Resources = new IndexResources { ApkUrl = "apk/old.apk", IconUrl = "icon/kept.png" } }.ToByteArray();
        var other = new IndexExtension { Resources = new IndexResources { ApkUrl = "apk/new.apk", JarUrl = "jar/new.jar" }, Version = "2" }.ToByteArray();
        byte[] merged = [.. half, .. other];
        var list = new List<byte> { 0x0a }; list.AddRange(LengthBytes(merged.Length)); list.AddRange(merged);
        var document = new List<byte> { 0xaa, 0x06 }; document.AddRange(LengthBytes(list.Count)); document.AddRange(list);
        yield return [.. document];
    }

    private static byte[] LengthBytes(int value)
    {
        var bytes = new List<byte>();
        var rest = (uint)value;
        while (rest >= 0x80) { bytes.Add((byte)(rest | 0x80)); rest >>= 7; }
        bytes.Add((byte)rest);
        return [.. bytes];
    }

    private static void IndexDocuments()
    {
        var tally = new Tally("index.pb");
        var outcomes = new Outcomes();
        void One(byte[] data)
        {
            if (data.Length == 0) data = [0x0a, 0x00]; // an empty body is refused before any parser sees it
            Compare(tally, outcomes, "ExtensionIndex.Parse", data,
                IndexOutcome(() => ExtensionIndexReference.Parse(data, PbUrl), outcomes), IndexOutcome(() => ExtensionIndex.Parse(data, PbUrl), null));
        }

        var fuzzer = new Fuzzer(Seed + 310, IndexSchema);
        var samples = IndexSamples().ToArray();
        foreach (var sample in samples)
        {
            One(sample);
            for (var cut = 0; cut < sample.Length && cut < 400; cut++) One(sample[..cut]);
            for (var round = 0; round < 4000; round++) One(fuzzer.Damage(sample));
        }
        var listed = outcomes.Accepted;
        Check.True(listed > 2000, "The damaged sample documents must still be readable often enough.");
        for (var index = 0; index < Generated; index++)
        {
            // Half of the generated documents are an extension list from the start, so that rows are reached.
            One(index % 2 == 0 ? fuzzer.Next("Document", 5) : Listed(fuzzer));
        }
        tally.Finish(samples.Length + " sample documents with every cut and 4,000 damaged copies each, " + Number(Generated) + " generated documents (seed " + (Seed + 310) + "); " + outcomes.Detail());
        tally.RequireEach();
        Check.True(outcomes.Accepted > 20000 && outcomes.Refused > 20000, "Both readable and unreadable documents must be well represented.");
    }

    private static string Number(long value) => value.ToString("N0", CultureInfo.InvariantCulture);

    /// <summary>A document whose field 101 holds a generated list (possibly damaged afterwards).</summary>
    private static byte[] Listed(Fuzzer fuzzer)
    {
        var list = fuzzer.Document("List", 8);
        var document = new List<byte>();
        if (fuzzer.Random.Next(3) == 0) document.AddRange([0x0a, 0x04, 0x52, 0x65, 0x70, 0x6f]);
        document.AddRange([0xaa, 0x06]); document.AddRange(LengthBytes(list.Length)); document.AddRange(list);
        byte[] bytes = [.. document];
        return fuzzer.Random.Next(100) < 25 ? fuzzer.Damage(bytes) : bytes;
    }

    // ---- backups ----

    private static IEnumerable<(string Name, byte[] Bytes)> BackupSamples()
    {
        var folder = Path.Combine(AppContext.BaseDirectory, "Fixtures", "backups");
        foreach (var file in Directory.EnumerateFiles(folder).Order(StringComparer.Ordinal))
            if (file.EndsWith(".tachibk", StringComparison.Ordinal) || file.EndsWith(".gz", StringComparison.Ordinal)) yield return (Path.GetFileName(file), File.ReadAllBytes(file));
    }

    private static byte[] Expand(byte[] gzip)
    {
        using var input = new GZipStream(new MemoryStream(gzip, writable: false), CompressionMode.Decompress);
        using var output = new MemoryStream();
        input.CopyTo(output);
        return output.ToArray();
    }

    private static byte[] Usable(byte[] data) => data.Length == 0 ? [0x12, 0x00] : data; // an empty file is refused before any parser sees it

    private static void Backups()
    {
        var tally = new Tally("backups");
        var outcomes = new Outcomes();
        void One(byte[] data)
        {
            data = Usable(data);
            Compare(tally, outcomes, "MihonBackupReader.Read", data,
                BackupOutcome(() => MihonBackupReaderReference.Read(data), outcomes), BackupOutcome(() => MihonBackupReader.Read(data), null));
        }

        var fuzzer = new Fuzzer(Seed + 312, BackupSchema);
        var samples = BackupSamples().ToArray();
        Check.True(samples.Length >= 8, "The sample backups of the repository must be present.");
        foreach (var (_, bytes) in samples)
        {
            One(bytes);                                  // the file as it is (gzip, or a raw protobuf body)
            var plain = bytes.Length > 2 && bytes[0] == 0x1f && bytes[1] == 0x8b ? Expand(bytes) : bytes;
            One(plain);
            for (var cut = 0; cut < plain.Length; cut++) One(plain[..cut]);
            for (var round = 0; round < 3000; round++) One(fuzzer.Damage(plain));
            for (var round = 0; round < 200; round++) One(fuzzer.Damage(bytes)); // damage to the file itself (for gzip: mostly refused before the parser)
        }
        Check.True(outcomes.Accepted > 3000, "The damaged sample backups must still be readable often enough.");
        for (var index = 0; index < Generated; index++) One(fuzzer.Next("Backup", 10));
        tally.Finish(samples.Length + " sample backups (as files, expanded, every cut, 3,000 damaged copies each), " + Number(Generated) + " generated backups (seed " + (Seed + 312) + "); " + outcomes.Detail());
        tally.RequireEach();
        Check.True(outcomes.Accepted > 20000 && outcomes.Refused > 20000, "Both readable and unreadable backups must be well represented.");
    }

    // ---- the count before reading ----

    /// <summary>
    /// What the limits must answer, from what the generated parser read (not from the old count, MihonBackupReader.
    /// CountManga, which stopped quietly at a group or an odd tag and so counted fewer records than the parser then
    /// built). Null: the generated parser refuses the bytes, and then any refusal is right, but never "Ok".
    /// Otherwise the first thing over a limit in file order: a top-level record longer than the window
    /// (<paramref name="window"/> 0: no windows), the manga after <paramref name="maximumRecords"/>, a manga with more
    /// chapters than <paramref name="maximumChapters"/>.
    /// </summary>
    private static BackupCountOutcome? LimitsReference(byte[] data, int maximumRecords, int maximumChapters, int window)
    {
        AutoSourcarr.Core.Imports.Backup.Generated.Backup parsed;
        try { parsed = AutoSourcarr.Core.Imports.Backup.Generated.Backup.Parser.ParseFrom(data); }
        catch (Exception error) when (error is InvalidProtocolBufferException or IndexOutOfRangeException or ArgumentOutOfRangeException or OutOfMemoryException) { return null; }
        var position = 0; var manga = 0;
        while (position < data.Length)
        {
            var at = position;
            var key = Record(data, ref position);
            if (window > 0 && position - at > window) return BackupCountOutcome.RecordTooLarge;
            if ((uint)key != 10) continue;
            if (++manga > maximumRecords) return BackupCountOutcome.TooManyManga;
            if (parsed.Manga[manga - 1].Chapters.Count > maximumChapters) return BackupCountOutcome.TooManyChapters;
        }
        Check.Equal(parsed.Manga.Count, manga);
        return BackupCountOutcome.Ok;
    }

    /// <summary>Steps over one top-level field (a group with everything in it) of bytes the generated parser accepted; returns its tag.</summary>
    private static ulong Record(ReadOnlySpan<byte> data, ref int position)
    {
        TryVarint(data, ref position, out var first);
        var key = first; var open = 0;
        do
        {
            switch ((int)(key & 7))
            {
                case 0: TryVarint(data, ref position, out _); break;
                case 1: position += 8; break;
                case 5: position += 4; break;
                case 2: TryVarint(data, ref position, out var size); position += (int)(uint)size; break;
                case 3: open++; break;
                case 4: open--; break;
                default: throw new InvalidOperationException("The reference accepted a wire type that does not exist.");
            }
            if (open > 0) TryVarint(data, ref position, out key);
        } while (open > 0);
        return first;
    }

    private static bool TryVarint(ReadOnlySpan<byte> data, ref int position, out ulong value)
    {
        value = 0;
        for (var shift = 0; shift < 64 && position < data.Length; shift += 7)
        {
            var current = data[position++];
            value |= (ulong)(current & 0x7f) << shift;
            if ((current & 0x80) == 0) return true;
        }
        return false;
    }

    private static void BackupCounts()
    {
        var tally = new Tally("backup count");
        var fuzzer = new Fuzzer(Seed + 311, BackupSchema);
        var seen = new long[5];
        for (var index = 0; index < Generated; index++)
        {
            var data = fuzzer.Next("Backup", 12);
            var records = fuzzer.Random.Next(0, 6); var chapters = fuzzer.Random.Next(0, 4);
            foreach (var window in new[] { 0, fuzzer.Random.Next(32, 400) })
            {
                var reference = LimitsReference(data, records, chapters, window);
                seen[(int)(reference ?? BackupCountOutcome.NotReadable)]++;
                var input = Hex(data) + " limits " + records + "/" + chapters + (window == 0 ? "" : " window " + window);
                // The check and the reading must each give this answer on their own: neither relies on the other.
                tally.Same(window == 0 ? "the check" : "the check in windows", input, Limits(reference), Limits(data, records, chapters, window, read: false, reference is null));
                tally.Same(window == 0 ? "the reading" : "the reading in windows", input, Limits(reference), Limits(data, records, chapters, window, read: true, reference is null));
            }
        }
        tally.Finish(Number(Generated) + " generated backups with limits of 0 to 5 manga and 0 to 3 chapters, each checked and read whole and in windows of 32 to 399 bytes (seed " + (Seed + 311) + "); expected outcomes: "
            + string.Join(", ", Enum.GetValues<BackupCountOutcome>().Select(outcome => outcome + " " + Number(seen[(int)outcome]))));
        tally.RequireEach();
        Check.True(seen.All(count => count > 2000), "Every outcome must be well represented.");
    }

    private static string Limits(BackupCountOutcome? reference) => reference is { } outcome ? outcome.ToString() : "refused";

    /// <summary>The library's answer; where the generated parser refuses the bytes, every refusal counts the same.</summary>
    private static string Limits(byte[] data, int records, int chapters, int window, bool read, bool anyRefusal)
    {
        BloodFiles.WindowForTests = window;
        try
        {
            var outcome = BackupCountOutcome.Ok;
            if (!read) outcome = BloodFiles.BackupCount(data, records, chapters);
            else
            {
                var facts = BloodFiles.BackupParse(data, records, chapters, out outcome);
                if (facts is null == (outcome == BackupCountOutcome.Ok)) return "a result and a refusal at once";
                if (facts is not null && (facts.Manga.Count > records || facts.Manga.Any(manga => manga.Item.Chapters > chapters))) return "a result over the limits";
            }
            return anyRefusal && outcome != BackupCountOutcome.Ok ? "refused" : outcome.ToString();
        }
        catch (MatchingCoreException error) { return "NOT ANSWERED: " + error.Message; }
        finally { BloodFiles.WindowForTests = 0; }
    }

    // ---- windows ----

    /// <summary>The longest top-level field (tag, length and content) of a backup the reference accepted.</summary>
    private static int LongestRecord(ReadOnlySpan<byte> data)
    {
        var position = 0; var longest = 0;
        while (position < data.Length)
        {
            var at = position;
            Record(data, ref position);
            longest = Math.Max(longest, position - at);
        }
        return longest;
    }

    private static void BackupWindows()
    {
        var tally = new Tally("backup windows");
        var outcomes = new Outcomes();
        var fuzzer = new Fuzzer(Seed + 313, BackupSchema);
        long tooLarge = 0, whole = 0;
        const int Inputs = 120_000;
        for (var index = 0; index < Inputs; index++)
        {
            var data = Usable(fuzzer.Next("Backup", 12));
            if (data.Length >= 2 && data[0] == 0x1f && data[1] == 0x8b) continue; // gzip: the windows are over the expanded bytes
            var window = fuzzer.Random.Next(32, 600);
            var expected = BackupOutcome(() => MihonBackupReaderReference.Read(data), outcomes);
            string actual;
            BloodFiles.WindowForTests = window;
            try { actual = BackupOutcome(() => MihonBackupReader.Read(data), null); }
            finally { BloodFiles.WindowForTests = 0; }
            var refused = expected.StartsWith("refused: ", StringComparison.Ordinal);
            if (!refused && LongestRecord(data) > window)
            {
                // Readable as a whole, but one record is longer than the window: exactly this refusal.
                tooLarge++;
                expected = "refused: " + RecordTooLarge;
            }
            else if (refused && actual == "refused: " + RecordTooLarge)
            {
                // Unreadable either way; with windows the first thing noticed may be the record that does not fit.
                tooLarge++;
                expected = actual;
            }
            else whole++;
            Compare(tally, outcomes, "MihonBackupReader.Read in windows", data, expected, actual);
        }

        // Real windows (8 MiB minus the request's own fields): a backup of several windows, and records around the limit.
        var big = new MemoryStream();
        var filler = new Fuzzer(Seed + 314, BackupSchema);
        var expandedSample = Expand(BackupSamples().First(sample => sample.Name == "mihon-0.21.tachibk").Bytes);
        while (big.Length < 20 * 1024 * 1024)
        {
            big.Write(expandedSample);
            big.Write(Clean(filler));
            // An unknown field of 150 to 250 KiB, so that the backup grows without reaching the limit of manga.
            var blob = new byte[filler.Random.Next(150_000, 250_000)];
            filler.Random.NextBytes(blob);
            big.Write([0xfa, 0x7d]); big.Write(LengthBytes(blob.Length)); big.Write(blob);
        }
        var several = big.ToArray();
        Check.True(!BackupOutcome(() => MihonBackupReaderReference.Read(several), null).StartsWith("refused: ", StringComparison.Ordinal), "The reference reads the 20 MiB backup.");
        Compare(tally, outcomes, "MihonBackupReader.Read, 20 MiB", [], BackupOutcome(() => MihonBackupReaderReference.Read(several), outcomes), BackupOutcome(() => MihonBackupReader.Read(several), null));
        foreach (var extra in new[] { -1, 0, 1 })
        {
            // One manga whose record is exactly the window, one byte shorter and one byte longer (tag 1 + length 4 + content).
            var content = BloodFiles.BackupWindow + extra - 5;
            var record = new byte[5 + content + expandedSample.Length];
            record[0] = 0x0a;
            LengthBytes(content).CopyTo(record, 1);
            // The content is one description (field 6) filling the record.
            record[5] = 0x32;
            LengthBytes(content - 5).CopyTo(record, 6);
            record.AsSpan(10, content - 5).Fill((byte)'d');
            expandedSample.CopyTo(record, 5 + content);
            var reference = BackupOutcome(() => MihonBackupReaderReference.Read(record), outcomes);
            Check.True(!reference.StartsWith("refused: ", StringComparison.Ordinal), "The reference reads a backup with one large manga.");
            Compare(tally, outcomes, "MihonBackupReader.Read, record of window " + (extra < 0 ? "- 1" : extra == 0 ? "" : "+ 1"), [],
                extra <= 0 ? reference : "refused: " + RecordTooLarge, BackupOutcome(() => MihonBackupReader.Read(record), null));
        }
        tally.Finish(Number(Inputs) + " generated backups read in windows of 32 to 599 bytes (seed " + (Seed + 313) + "): " + Number(whole) + " with the same outcome as read whole, "
            + Number(tooLarge) + " refused because a record is longer than the window; one backup of 20 MiB in real windows; records of exactly, one below and one above the real window; " + outcomes.Detail());
        Check.True(whole > 20000 && tooLarge > 5000 && outcomes.Accepted > 5000, "Windows must both split readable backups and meet records that do not fit.");
    }

    /// <summary>A generated backup the reference accepts (tried until one is).</summary>
    private static byte[] Clean(Fuzzer fuzzer)
    {
        while (true)
        {
            var data = fuzzer.Document("Backup", 10);
            if (data.Length == 0) continue;
            try { _ = MihonBackupReaderReference.Read(data); return data; }
            catch (Exception error) when (error is BackupDecodeException or IndexOutOfRangeException or OutOfMemoryException or ArgumentException) { }
        }
    }

    // ---- limits and hostile lengths ----

    private static byte[] Repeat(byte[] unit, int count)
    {
        var bytes = new byte[unit.Length * count];
        for (var index = 0; index < count; index++) unit.CopyTo(bytes, index * unit.Length);
        return bytes;
    }

    private static void BackupLimitsAndHostileLengths()
    {
        var tally = new Tally("backup limits and hostile lengths");
        var outcomes = new Outcomes();
        void Backup(string what, byte[] data) =>
            Compare(tally, outcomes, "MihonBackupReader.Read: " + what, data.Length <= 8192 ? data : [], BackupOutcome(() => MihonBackupReaderReference.Read(data), outcomes), BackupOutcome(() => MihonBackupReader.Read(data), null));
        void Index(string what, byte[] data) =>
            Compare(tally, outcomes, "ExtensionIndex.Parse: " + what, data.Length <= 8192 ? data : [], IndexOutcome(() => ExtensionIndexReference.Parse(data, PbUrl), outcomes), IndexOutcome(() => ExtensionIndex.Parse(data, PbUrl), null));

        byte[] manga = [0x0a, 0x00], chapter = [0x82, 0x01, 0x00];
        var bypasses = 0;
        const string TooManyManga = "refused: Backup has too many manga records", TooManyChapters = "refused: A backup manga has more than 20000 chapters";
        // A backup the old code let through although it is over a limit: its count before reading (CountManga) stopped
        // quietly at a group, at a tag written with bits above the 32nd and at a packed length past its counter, and
        // the parser then built every record. The reference (that old code) must still accept it here, with more
        // records than the limit, which shows the bypass; the app must refuse it.
        void Bypass(string what, byte[] data, string refusal, int records, int chaptersOfFirst)
        {
            BackupLibrary old;
            try { old = MihonBackupReaderReference.Read(data); }
            catch (BackupDecodeException error) { throw new InvalidOperationException("The old reader was expected to accept this backup (" + what + "): " + error.Message); }
            Check.Equal(records, old.Manga.Count);
            Check.Equal(chaptersOfFirst, old.Manga[0].Chapters);
            Check.True(records > MihonBackupReader.MaxRecords || chaptersOfFirst > MihonBackupReader.MaxChaptersPerManga, "over a limit: " + what);
            bypasses++;
            Compare(tally, outcomes, "MihonBackupReader.Read, over a limit behind what the old count did not understand: " + what, [], refusal, BackupOutcome(() => MihonBackupReader.Read(data), null));
        }

        // The limits themselves (100,000 manga, 20,000 chapters per manga): exactly at the limit is read, one over is not.
        Backup("100,000 manga", Repeat(manga, MihonBackupReader.MaxRecords));
        Backup("100,001 manga", Repeat(manga, MihonBackupReader.MaxRecords + 1));
        Backup("100,001 manga behind a category", [0x12, 0x00, .. Repeat(manga, MihonBackupReader.MaxRecords + 1)]);
        Backup("100,000 manga, one with its tag written with bits above the 32nd", [.. Repeat(manga, MihonBackupReader.MaxRecords - 1), 0x8a, 0x80, 0x80, 0x80, 0x10, 0x00]);
        Backup("100,000 manga behind a group", [0x9b, 0x06, 0x9c, 0x06, .. Repeat(manga, MihonBackupReader.MaxRecords)]);
        Bypass("100,001 manga, one with its tag written with bits above the 32nd", [.. Repeat(manga, MihonBackupReader.MaxRecords), 0x8a, 0x80, 0x80, 0x80, 0x10, 0x00], TooManyManga, MihonBackupReader.MaxRecords + 1, 0);
        Bypass("100,001 manga behind a group", [0x9b, 0x06, 0x9c, 0x06, .. Repeat(manga, MihonBackupReader.MaxRecords + 1)], TooManyManga, MihonBackupReader.MaxRecords + 1, 0);
        Bypass("300,000 manga behind a group", [0x9b, 0x06, 0x9c, 0x06, .. Repeat(manga, 3 * MihonBackupReader.MaxRecords)], TooManyManga, 3 * MihonBackupReader.MaxRecords, 0);
        foreach (var extra in new[] { 0, 1 })
        {
            var chapters = Repeat(chapter, MihonBackupReader.MaxChaptersPerManga + extra);
            Backup("a manga with 20,00" + extra + " chapters", [0x0a, .. LengthBytes(chapters.Length), .. chapters]);
            Backup("the second manga with 20,00" + extra + " chapters", [.. manga, 0x0a, .. LengthBytes(chapters.Length), .. chapters, .. manga]);
            byte[] grouped = [0x0a, .. LengthBytes(chapters.Length + 2), 0x0b, 0x0c, .. chapters];
            // A packed list (field 17) with a length the old parser took as empty: its count stopped there.
            byte[] packed = [0x0a, .. LengthBytes(chapters.Length + 7), 0x8a, 0x01, 0xff, 0xff, 0xff, 0xff, 0x07, .. chapters];
            if (extra == 0)
            {
                Backup("a manga with 20,000 chapters behind a group", grouped);
                Backup("a manga with 20,000 chapters behind a packed length past the counter", packed);
            }
            else
            {
                Bypass("a manga with 20,001 chapters behind a group", grouped, TooManyChapters, 1, MihonBackupReader.MaxChaptersPerManga + 1);
                Bypass("a manga with 20,001 chapters behind a packed length past the counter", packed, TooManyChapters, 1, MihonBackupReader.MaxChaptersPerManga + 1);
            }
        }
        // The limit of manga across the end of a real window (8 MiB): manga of about 100 bytes, so that 100,000 of them
        // are 10 MiB and the count runs over two windows.
        byte[] wide = [0x0a, 100, 0x1a, 98, .. Enumerable.Repeat((byte)'t', 98)];
        Check.True(wide.Length * (long)MihonBackupReader.MaxRecords > BloodFiles.BackupWindow, "two windows");
        Backup("100,000 manga over two windows", Repeat(wide, MihonBackupReader.MaxRecords));
        Backup("100,001 manga over two windows", Repeat(wide, MihonBackupReader.MaxRecords + 1));
        Bypass("100,001 manga over two windows behind a group", [0x9b, 0x06, 0x9c, 0x06, .. Repeat(wide, MihonBackupReader.MaxRecords + 1)], TooManyManga, MihonBackupReader.MaxRecords + 1, 0);
        // Small limits across small windows, at the limit and one over: the check and the reading each on their own.
        foreach (var window in new[] { 32, 33, 47, 64 })
            foreach (var limit in new[] { 1, 2, 7, 40 })
                foreach (var extra in new[] { 0, 1 })
                {
                    // Manga of 12 bytes with two chapters each, a group in front of every second one.
                    byte[] unit = [0x0a, 0x0a, 0x1a, 0x02, 0x74, 0x74, 0x82, 0x01, 0x00, 0x82, 0x01, 0x00];
                    var data = new List<byte>();
                    for (var index = 0; index < limit + extra; index++) { if (index % 2 == 1) data.AddRange([0x9b, 0x06, 0x9c, 0x06]); data.AddRange(unit); }
                    byte[] bytes = [.. data];
                    var expected = extra == 0 ? "Ok" : "TooManyManga";
                    tally.Same("limits across small windows", "manga " + (limit + extra) + " of " + limit + ", window " + window, expected, Limits(bytes, limit, 2, window, read: false, false));
                    tally.Same("limits across small windows", "manga " + (limit + extra) + " of " + limit + ", window " + window + ", reading", expected, Limits(bytes, limit, 2, window, read: true, false));
                    tally.Same("limits across small windows", "chapters 2 of " + (2 - extra) + ", window " + window, extra == 0 ? "Ok" : "TooManyChapters", Limits(bytes, limit + 1, 2 - extra, window, read: false, false));
                    tally.Same("limits across small windows", "chapters 2 of " + (2 - extra) + ", window " + window + ", reading", extra == 0 ? "Ok" : "TooManyChapters", Limits(bytes, limit + 1, 2 - extra, window, read: true, false));
                }
        // Lengths at the edge of the old reader's 32-bit position counter. A packed list (manga field 17) whose length
        // carried that counter past its end was taken as empty and reading went on behind the length; a message with
        // such a length made the old reader fail without its own refusal. `at` is where the length's five bytes end.
        byte[] Edge(byte[] before, int delta, byte[] after)
        {
            var value = unchecked((uint)(0x80000000L - (before.Length + 5) + delta));
            var length = new byte[5];
            for (var index = 0; index < 5; index++) length[index] = (byte)((value >> (7 * index) & 0x7f) | (index < 4 ? 0x80u : 0));
            return [.. before, .. length, .. after];
        }
        foreach (var delta in new[] { -3, -2, -1, 0, 1, 2, 3 })
        {
            // manga { packed categories with the edge length, then source = 5 } — the manga's own length cannot be right
            // for both readings, so both forms are tried: the manga ends behind the length, or the file ends there.
            Backup("packed length at the edge " + delta + ", nothing behind", Edge([0x0a, 0x07, 0x8a, 0x01], delta, []));
            Backup("packed length at the edge " + delta + ", a field behind", Edge([0x0a, 0x09, 0x8a, 0x01], delta, [0x08, 0x05]));
            Backup("packed length at the edge " + delta + " behind a manga", Edge([.. manga, 0x0a, 0x09, 0x8a, 0x01], delta, [0x08, 0x05]));
            Backup("manga length at the edge " + delta, Edge([0x0a], delta, [0x08, 0x05]));
            Backup("chapter length at the edge " + delta, Edge([0x0a, 0x09, 0x82, 0x01], delta, [0x20, 0x01]));
            Index("extension list length at the edge " + delta, Edge([0xaa, 0x06], delta, [0x0a, 0x00]));
            Index("extension length at the edge " + delta, Edge([0xaa, 0x06, 0x09, 0x0a], delta, [0x12, 0x01, 0x70]));
        }
        foreach (var length in new uint[] { 0x7fffffff, 0x80000000, 0xffffffff, 0x7f000000 })
        {
            byte[] bytes = [.. LengthBytes(unchecked((int)length))];
            Backup("packed length " + length.ToString("X8", CultureInfo.InvariantCulture), [0x0a, (byte)(4 + bytes.Length), 0x8a, 0x01, .. bytes, 0x08, 0x05]);
            Backup("title length " + length.ToString("X8", CultureInfo.InvariantCulture), [0x0a, (byte)(1 + bytes.Length), 0x1a, .. bytes]);
            Backup("top-level unknown length " + length.ToString("X8", CultureInfo.InvariantCulture), [0xfa, 0x7d, .. bytes]);
            Index("name length " + length.ToString("X8", CultureInfo.InvariantCulture), [0x0a, .. bytes]);
            Index("list length " + length.ToString("X8", CultureInfo.InvariantCulture), [0xaa, 0x06, .. bytes]);
        }
        // Nesting: 100 groups are read, 101 are not, and a million do not reach the stack.
        foreach (var depth in new[] { 96, 97, 98, 99, 100, 101, 5000, 1_000_000 })
        {
            byte[] groups = [.. Repeat([0x0b], depth), .. Repeat([0x0c], depth)];
            Backup(depth + " nested groups before a manga", [.. groups, .. manga]);
            Backup(depth + " nested groups inside a manga", depth > 100_000 ? [.. manga] : [0x0a, .. LengthBytes(groups.Length), .. groups]);
            Index(depth + " nested groups before the list", [.. groups, 0xaa, 0x06, 0x00]);
            if (depth <= 5000) Index(depth + " nested groups inside a source", Nested(groups, 0x42, 0x0a, 0xaa06));
        }
        tally.Finish(outcomes.Detail() + "; " + bypasses + " backups over a limit that the old reader accepted are refused");
        Check.True(tally.Compared > 100 && outcomes.Accepted > 10 && outcomes.Refused > 30 && bypasses == 6);
    }

    /// <summary>Wraps content into length-delimited fields, innermost tag first (a two-byte tag is given as its two bytes).</summary>
    private static byte[] Nested(byte[] content, params int[] tags)
    {
        foreach (var tag in tags)
        {
            byte[] head = tag > 0xff ? [(byte)(tag >> 8), (byte)tag] : [(byte)tag];
            content = [.. head, .. LengthBytes(content.Length), .. content];
        }
        return content;
    }
}

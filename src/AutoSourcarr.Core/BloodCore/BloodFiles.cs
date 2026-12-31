using System.Text;
using AutoSourcarr.Core.Imports.Backup;

namespace AutoSourcarr.Core.BloodCore;

/// <summary>One source of an index.pb extension row, as the library read it (no rule applied yet).</summary>
internal sealed record IndexSourceFacts(long Id, string Name, string Lang, string BaseUrl);

/// <summary>One index.pb extension row as the library read it. <see cref="HasResources"/> is false when the row has no resources message.</summary>
internal sealed record IndexExtensionFacts(string Name, string Pkg, bool HasResources, string ApkUrl, string IconUrl, string JarUrl,
    string Lib, long Code, string Version, int ContentWarning, IReadOnlyList<IndexSourceFacts> Sources);

/// <summary>An index.pb document as the library read it. <see cref="HasExtensionList"/> is false when field 101 is absent.</summary>
internal sealed record IndexFacts(string Name, string BadgeLabel, bool HasExtensionList, IReadOnlyList<IndexExtensionFacts> Extensions);

/// <summary>
/// One manga of a backup as the library read it. <see cref="Item"/> has every field except the source name and the URL;
/// <see cref="Url"/> is the URL's bytes (the reader decodes them strictly); <see cref="Dates"/> are the bits that date the
/// backup (blood/autosourcarr_core/mihon_backup.blood).
/// </summary>
internal sealed record BackupMangaFacts(BackupMangaItem Item, byte[] Url, byte Dates);

/// <summary>What the library read from a decoded backup, all windows together.</summary>
internal sealed class BackupFacts
{
    public List<BackupMangaFacts> Manga { get; } = [];
    /// <summary>BackupSource entries (field 101), in file order.</summary>
    public List<BackupSourceName> Sources { get; } = [];
    /// <summary>Tachiyomi's legacy source entries (field 100) that could be read, in file order.</summary>
    public List<BackupSourceName> LegacySources { get; } = [];
    /// <summary>All field-100 entries, the unreadable ones included.</summary>
    public int LegacyEntries { get; set; }
    public int Categories { get; set; }
    public int ExtensionRepos { get; set; }
    /// <summary>An extension repository carries a field only Mihon 0.20+ writes.</summary>
    public bool NewerExtensionRepo { get; set; }
    /// <summary>Every manga's <see cref="BackupMangaFacts.Dates"/> bits together.</summary>
    public byte Dates { get; set; }
}

/// <summary>
/// How reading a backup ended. Everything but <see cref="Ok"/> refuses the whole backup. <see cref="NotReadable"/>: not
/// a protobuf backup the reader understands (never "within the limits" for what it did not understand).
/// </summary>
internal enum BackupCountOutcome { Ok, TooManyManga, TooManyChapters, RecordTooLarge, NotReadable }

/// <summary>
/// The file parsers of the Blood library (operations 300 – 399, blood/autosourcarr_core/ops_files.blood): the messages of
/// an index.pb document and of a Mihon/Tachiyomi backup. The bytes come from outside. The library only reads: what is
/// accepted, refused or installed is decided by the callers (<c>ExtensionIndex</c>, <c>MihonBackupReader</c>), which
/// also keep the size limits, gzip and every text rule of .NET. A file the library cannot read comes back as "not
/// readable" (null); a call the library does not answer throws <see cref="MatchingCoreException"/>, and nothing is
/// imported or listed (there is no second implementation).
/// </summary>
internal static class BloodFiles
{
    private const uint IndexPb = 310, BackupCountOperation = 311, BackupParseOperation = 312;
    /// <summary>Most bytes of a backup sent in one call; the rest of the request is the operation's own fields.</summary>
    internal const int BackupWindow = BloodCoreLibrary.MaximumRequest - 64;
    /// <summary>Tests only: a smaller window on this thread (at least 32 bytes), so that window ends are exercised with small files.</summary>
    [ThreadStatic] internal static int WindowForTests;
    private static int WindowSize => WindowForTests >= 32 ? Math.Min(WindowForTests, BackupWindow) : BackupWindow;

    // Text: the reader the app used before (Google.Protobuf) decoded with Encoding.UTF8, which replaces invalid
    // sequences by U+FFFD. That rule is .NET's own and stays here; the library hands over the bytes.
    private static string Text(ReadOnlySpan<byte> bytes) => bytes.IsEmpty ? "" : Encoding.UTF8.GetString(bytes);

    private static ulong UInt64(ref WireReader reader)
    {
        ulong low = reader.UInt32();
        return low | (ulong)reader.UInt32() << 32;
    }

    private static void UInt64(ref WireWriter writer, ulong value)
    {
        writer.UInt32((uint)value);
        writer.UInt32((uint)(value >> 32));
    }

    /// <summary>A count the reply announces; each item takes at least <paramref name="least"/> bytes, so a count the rest of the reply cannot hold is a malformed reply.</summary>
    private static int Count(ref WireReader reader, int least)
    {
        var count = reader.UInt32();
        if (count > (uint)(reader.Remaining / least)) throw MatchingCore.MalformedReply();
        return (int)count;
    }

    private static string[] Texts(ref WireReader reader)
    {
        var texts = new string[Count(ref reader, 4)];
        for (var index = 0; index < texts.Length; index++) texts[index] = Text(reader.Field());
        return texts;
    }

    // ---- index.pb ----

    /// <summary>Reads an index.pb document; null when it is not a readable protobuf message.</summary>
    public static IndexFacts? Index(ReadOnlySpan<byte> data)
    {
        var reader = new WireReader(MatchingCore.Call(IndexPb, "IndexPb", data));
        if (!reader.Bool()) { reader.End(); return null; }
        var name = Text(reader.Field()); var badge = Text(reader.Field());
        var listed = reader.Bool();
        var extensions = new IndexExtensionFacts[Count(ref reader, 2)];
        for (var index = 0; index < extensions.Length; index++)
        {
            var mask = reader.Byte() | reader.Byte() << 8;
            if ((mask & ~0x7ff) != 0) throw MatchingCore.MalformedReply();
            var rowName = (mask & 1) != 0 ? Text(reader.Field()) : "";
            var pkg = (mask & 2) != 0 ? Text(reader.Field()) : "";
            var apk = (mask & 8) != 0 ? Text(reader.Field()) : "";
            var icon = (mask & 16) != 0 ? Text(reader.Field()) : "";
            var jar = (mask & 32) != 0 ? Text(reader.Field()) : "";
            var lib = (mask & 64) != 0 ? Text(reader.Field()) : "";
            var code = (mask & 128) != 0 ? unchecked((long)UInt64(ref reader)) : 0;
            var version = (mask & 256) != 0 ? Text(reader.Field()) : "";
            var warning = (mask & 512) != 0 ? reader.Int32() : 0;
            IndexSourceFacts[] sources = [];
            if ((mask & 1024) != 0)
            {
                sources = new IndexSourceFacts[Count(ref reader, 1)];
                for (var item = 0; item < sources.Length; item++)
                {
                    var sourceMask = reader.Byte();
                    if ((sourceMask & ~0xf) != 0) throw MatchingCore.MalformedReply();
                    var id = (sourceMask & 1) != 0 ? unchecked((long)UInt64(ref reader)) : 0;
                    var sourceName = (sourceMask & 2) != 0 ? Text(reader.Field()) : "";
                    var lang = (sourceMask & 4) != 0 ? Text(reader.Field()) : "";
                    var baseUrl = (sourceMask & 8) != 0 ? Text(reader.Field()) : "";
                    sources[item] = new(id, sourceName, lang, baseUrl);
                }
            }
            extensions[index] = new(rowName, pkg, (mask & 4) != 0, apk, icon, jar, lib, code, version, warning, sources);
        }
        reader.End();
        return new(name, badge, listed, extensions);
    }

    // ---- Mihon / Tachiyomi backup ----
    //
    // A decoded backup can be larger than one request may be, so it is sent in windows. Every window starts at a
    // top-level field; the library answers where it stopped and the next window starts there. A top-level field that
    // does not fit into one window (BackupWindow) cannot be read: the backup is refused.

    //
    // The two limits (most manga, most chapters of one manga) are the caller's. They are enforced where the result is
    // built, three times over: the library refuses the manga or chapter over the limit before it reads it, in the
    // check and in the reading alike (both run the same function of the library, so they cannot read a file
    // differently); and this class counts again while it adds what the library returned.

    /// <summary>
    /// The check that runs before anything is kept: the whole backup is read by the library with the same function
    /// that <see cref="BackupParse"/> uses, and the result is thrown away.
    /// </summary>
    public static BackupCountOutcome BackupCount(ReadOnlySpan<byte> data, int maximumRecords, int maximumChaptersPerManga) =>
        Windows(data, maximumRecords, maximumChaptersPerManga, null);

    /// <summary>
    /// Reads the messages of a decoded backup. Null when the backup is refused; <paramref name="outcome"/> says why.
    /// A backup with more manga than <paramref name="maximumRecords"/>, or with a manga of more chapters than
    /// <paramref name="maximumChaptersPerManga"/>, is refused as a whole, whatever <see cref="BackupCount"/> said.
    /// </summary>
    public static BackupFacts? BackupParse(ReadOnlySpan<byte> data, int maximumRecords, int maximumChaptersPerManga, out BackupCountOutcome outcome)
    {
        var facts = new BackupFacts();
        outcome = Windows(data, maximumRecords, maximumChaptersPerManga, facts);
        return outcome == BackupCountOutcome.Ok ? facts : null;
    }

    /// <summary>Sends the backup window by window; with <paramref name="facts"/> the reading (operation 312), without the check (311).</summary>
    private static BackupCountOutcome Windows(ReadOnlySpan<byte> data, int maximumRecords, int maximumChaptersPerManga, BackupFacts? facts)
    {
        ArgumentOutOfRangeException.ThrowIfNegative(maximumRecords);
        ArgumentOutOfRangeException.ThrowIfNegative(maximumChaptersPerManga);
        Span<byte> scratch = stackalloc byte[32];
        var capacity = WindowSize;
        long offset = 0, counted = 0;
        while (offset < data.Length)
        {
            var window = data.Slice((int)offset, (int)Math.Min(capacity, data.Length - offset));
            var last = offset + window.Length == data.Length;
            var writer = new WireWriter(scratch);
            try
            {
                writer.Bool(last); UInt64(ref writer, (ulong)offset);
                writer.UInt32((uint)maximumRecords); writer.UInt32((uint)maximumChaptersPerManga); writer.UInt32((uint)counted);
                writer.Record(window);
                var reader = facts is null
                    ? new WireReader(MatchingCore.Call(BackupCountOperation, "BackupCount", writer.Written))
                    : new WireReader(MatchingCore.Call(BackupParseOperation, "BackupParse", writer.Written));
                var answer = reader.Byte();
                if (answer != 1)
                {
                    reader.End();
                    return answer switch
                    {
                        0 => BackupCountOutcome.NotReadable,
                        2 => BackupCountOutcome.TooManyManga,
                        3 => BackupCountOutcome.TooManyChapters,
                        _ => throw MatchingCore.MalformedReply(),
                    };
                }
                var consumed = UInt64(ref reader); var need = UInt64(ref reader);
                if (consumed > (ulong)window.Length || last && consumed != (ulong)window.Length) throw MatchingCore.MalformedReply();
                long found;
                if (facts is null) found = reader.UInt32();
                else
                {
                    var before = facts.Manga.Count;
                    var refusal = Window(ref reader, facts, maximumRecords, maximumChaptersPerManga);
                    if (refusal != BackupCountOutcome.Ok) return refusal;
                    found = facts.Manga.Count - before;
                }
                reader.End();
                // Counted here as well: the library was told the limit, and a reply over it is not taken on trust.
                counted += found;
                if (counted > maximumRecords) return BackupCountOutcome.TooManyManga;
                if (consumed == 0)
                {
                    // The first field of a full window does not end inside it. When the file is too short for the
                    // field's own length the backup is truncated; otherwise the record is larger than a window.
                    if (window.Length != capacity || found != 0) throw MatchingCore.MalformedReply();
                    return need == 0 || need <= (ulong)(data.Length - offset) ? BackupCountOutcome.RecordTooLarge : BackupCountOutcome.NotReadable;
                }
                offset += (long)consumed;
            }
            finally { writer.Dispose(); }
        }
        return BackupCountOutcome.Ok;
    }

    /// <summary>Adds what one window holds. Anything but Ok: a limit is passed and nothing more is added.</summary>
    private static BackupCountOutcome Window(ref WireReader reader, BackupFacts facts, int maximumRecords, int maximumChaptersPerManga)
    {
        facts.Categories = checked(facts.Categories + (int)Math.Min(reader.UInt32(), int.MaxValue));
        facts.ExtensionRepos = checked(facts.ExtensionRepos + (int)Math.Min(reader.UInt32(), int.MaxValue));
        facts.NewerExtensionRepo |= reader.Bool();
        facts.LegacyEntries = checked(facts.LegacyEntries + (int)Math.Min(reader.UInt32(), int.MaxValue));
        for (var left = Count(ref reader, 1); left > 0; left--) facts.Sources.Add(Source(ref reader));
        for (var left = Count(ref reader, 1); left > 0; left--) facts.LegacySources.Add(Source(ref reader));
        for (var left = Count(ref reader, 3); left > 0; left--)
        {
            // Refused before the record over the limit is added.
            if (facts.Manga.Count >= maximumRecords) return BackupCountOutcome.TooManyManga;
            var manga = Manga(ref reader);
            if (manga.Item.Chapters > maximumChaptersPerManga) return BackupCountOutcome.TooManyChapters;
            facts.Dates |= manga.Dates;
            facts.Manga.Add(manga);
        }
        return BackupCountOutcome.Ok;
    }

    private static BackupSourceName Source(ref WireReader reader)
    {
        var mask = reader.Byte();
        if ((mask & ~3) != 0) throw MatchingCore.MalformedReply();
        var id = (mask & 1) != 0 ? unchecked((long)UInt64(ref reader)) : 0;
        return new(id, (mask & 2) != 0 ? Text(reader.Field()) : "");
    }

    private static BackupMangaFacts Manga(ref WireReader reader)
    {
        var mask = reader.Byte() | reader.Byte() << 8;
        var source = (mask & 1) != 0 ? unchecked((long)UInt64(ref reader)) : 0;
        var url = (mask & 2) != 0 ? reader.Field().ToArray() : [];
        var title = (mask & 4) != 0 ? Text(reader.Field()) : "";
        var artist = (mask & 8) != 0 ? Text(reader.Field()) : null;
        var author = (mask & 16) != 0 ? Text(reader.Field()) : null;
        var description = (mask & 32) != 0 ? Text(reader.Field()) : null;
        var thumbnail = (mask & 64) != 0 ? Text(reader.Field()) : null;
        string[] genre = (mask & 128) != 0 ? Texts(ref reader) : [];
        var status = (mask & 256) != 0 ? reader.Int32() : 0;
        var dateAdded = (mask & 512) != 0 ? unchecked((long)UInt64(ref reader)) : 0;
        var version = (mask & 2048) != 0 ? unchecked((long)UInt64(ref reader)) : 0;
        var notes = (mask & 4096) != 0 ? Text(reader.Field()) : "";
        int chapters = 0, read = 0, tracking = 0;
        if ((mask & 16384) != 0)
        {
            chapters = reader.Int32(); read = reader.Int32(); tracking = reader.Int32();
            if (chapters < 0 || read < 0 || read > chapters || tracking < 0) throw MatchingCore.MalformedReply();
        }
        string[] excluded = (mask & 32768) != 0 ? Texts(ref reader) : [];
        var dates = reader.Byte();
        if ((dates & 0x80) != 0) throw MatchingCore.MalformedReply();
        return new(new BackupMangaItem
        {
            Source = source, Title = title, Artist = artist, Author = author, Description = description, Genre = genre, Status = status,
            ThumbnailUrl = thumbnail, DateAdded = dateAdded, Favorite = (mask & 1024) == 0, Version = version, Notes = notes,
            Initialized = (mask & 8192) != 0, Chapters = chapters, ReadChapters = read, Tracking = tracking, ExcludedScanlators = excluded,
        }, url, dates);
    }
}

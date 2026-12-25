using System.IO.Compression;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace AutoSourcarr.Core.Guests.Requests;

/// <summary>
/// 0.6.2 (GST-3): the approved requests as a Mihon backup file, so that an approval goes through the one existing
/// import path (<c>ImportRuns.AcceptUpload</c>: decode, run, rows, the automatic gate, the Imports review) and nothing
/// of it is copied here. Only the title, people, description, genres and status are written. Every row is a library
/// entry (favorite), in the order given, so row n of the import is request n. Never written: the source id, the
/// source's address of the title (the import accepts an exact source address without looking at the title, so a
/// guest could pick any entry with it) and the cover address (the app must not fetch an address a guest chose).
/// <see cref="Reduce"/> is the other direction: a guest's own backup cut down to those fields before it is decoded.
/// </summary>
public static class GuestRequestBackup
{
    /// <summary>The fields of a request row (the keys of <c>BackupMangaItem.ToJson</c> the import uses).</summary>
    public static readonly IReadOnlyList<string> RowKeys = ["title", "author", "artist", "description", "genre", "status"];

    /// <summary>A gzip-compressed backup (the .tachibk container) with one manga per row.</summary>
    public static byte[] Write(IReadOnlyList<JsonObject> rows)
    {
        ArgumentNullException.ThrowIfNull(rows);
        using var body = new MemoryStream();
        foreach (var row in rows)
        {
            using var manga = new MemoryStream();
            // No source id and no address (fields 1 and 2), whatever the stored row holds: the import must find the
            // entry by the title through its gate, never by a source address a guest named (hard rule 2).
            Bytes(manga, 3, Encoding.UTF8.GetBytes(Text(row, "title")));
            foreach (var (field, key) in new[] { (4, "artist"), (5, "author"), (6, "description") })
                if (Text(row, key) is { Length: > 0 } value) Bytes(manga, field, Encoding.UTF8.GetBytes(value));
            if (row["genre"] is JsonArray genres)
                foreach (var genre in genres)
                    if (genre is JsonValue item && item.TryGetValue<string>(out var name) && name.Length > 0) Bytes(manga, 7, Encoding.UTF8.GetBytes(name));
            if (Long(row, "status") is > 0 and <= int.MaxValue and var status) Varint(manga, 8, (ulong)status);
            Varint(manga, 100, 1); // favorite: a request is a library entry
            Bytes(body, 1, manga.ToArray());
        }
        using var output = new MemoryStream();
        using (var gzip = new GZipStream(output, CompressionLevel.Fastest, leaveOpen: true)) body.WriteTo(gzip);
        return output.ToArray();
    }

    /// <summary>A guest's backup may decode to this much (an admin's: 64 MiB) and hold this many titles.</summary>
    public const int GuestDecodedBytes = 24 * 1024 * 1024, GuestTextBytes = 64 * 1024;
    /// <summary>0.6.2 (security read 58, finding 2): per title the genres a request keeps (<c>GuestRequests.Clean</c> takes 50
    /// of 100 characters), what the cut-down backup may weigh in all, and how many fields the scan steps over before it
    /// gives up. A real backup of 24 MiB holds well under a million fields; 5,000 titles with long descriptions are a few MiB.</summary>
    public const int GuestGenres = 50, GuestGenreBytes = 400, GuestReducedBytes = 16 * 1024 * 1024, GuestFields = 4_000_000;

    /// <summary>
    /// 0.6.2 (review of f86ee4b): a guest's backup, cut down BEFORE it is decoded, so a small upload cannot become a large
    /// allocation. The gzip is read up to <see cref="GuestDecodedBytes"/> and no further; the protobuf is walked without
    /// building it; the scan stops with a refusal at title number <paramref name="maximumTitles"/> + 1; of each title
    /// only the fields a request keeps are copied (title, people, description, genres, status, favorite), each text up
    /// to <see cref="GuestTextBytes"/>. Chapters, history, tracking, categories, preferences, the source id, the
    /// source address and the cover address are skipped where they stand. 0.6.2 (security read 58, finding 2): a field
    /// that occurs again is not copied again. Of title, artist, author, description, status and favorite only the LAST
    /// occurrence is kept (the one a protobuf reader takes); of the genres the first <see cref="GuestGenres"/>. Before
    /// that a 22 KB gzip with 7.5 million one-byte genres became 750 MiB of strings and JSON nodes in the decoder. The
    /// scan also stops with a refusal past <see cref="GuestFields"/> fields or <see cref="GuestReducedBytes"/> of output.
    /// The answer is a plain protobuf backup that
    /// the import's own reader (<c>MihonBackupReader.Read</c>) decodes. The admin import does not come through here.
    /// </summary>
    /// <exception cref="Imports.Backup.BackupDecodeException">Too large, too many titles, or not a readable backup.</exception>
    public static byte[] Reduce(byte[] upload, int maximumTitles)
    {
        ArgumentNullException.ThrowIfNull(upload);
        static Imports.Backup.BackupDecodeException Refuse(string message) => new(message);
        if (upload.Length == 0) throw Refuse("Backup file is empty");
        const string TooLarge = "This backup is too large to send as requests (more than 24 MiB when unpacked). Ask an admin to import it.";
        if (upload.Length > GuestDecodedBytes) throw Refuse(TooLarge);
        byte[] raw = upload; var length = upload.Length;
        if (upload.Length >= 2 && upload[0] == 0x1f && upload[1] == 0x8b)
        {
            // Unpacked in steps into a buffer that grows with what is really there, and stopped at the limit.
            using var unpacked = new MemoryStream();
            try
            {
                using var gzip = new GZipStream(new MemoryStream(upload, writable: false), CompressionMode.Decompress);
                var chunk = new byte[81920]; int read;
                while ((read = gzip.Read(chunk, 0, chunk.Length)) > 0)
                {
                    if (unpacked.Length + read > GuestDecodedBytes) throw Refuse(TooLarge);
                    unpacked.Write(chunk, 0, read);
                }
            }
            catch (Exception error) when (error is InvalidDataException or IOException && error is not Imports.Backup.BackupDecodeException) { throw Refuse("Invalid gzip backup: " + error.Message); }
            raw = unpacked.GetBuffer(); length = (int)unpacked.Length;
        }
        var data = raw.AsSpan(0, length);
        var first = data.IndexOfAnyExcept(" \t\n\r"u8);
        if (first >= 0 && data[first] is (byte)'{' or (byte)'[') throw Refuse("JSON backups are not supported by current Mihon backup format");
        const string TooMuch = "This backup holds more than can be sent as requests. Ask an admin to import it.";
        using var output = new MemoryStream();
        using var manga = new MemoryStream();
        var position = 0; var titles = 0; var fields = 0;
        Span<(int Begin, int End)> single = stackalloc (int, int)[6]; // title, artist, author, description, status, favorite
        while (position < data.Length)
        {
            if (!Field(data, ref position, out var field, out var wire, out var start, out var size)) throw Refuse("Backup could not be decoded as a Mihon/Tachiyomi protobuf backup");
            if (++fields > GuestFields) throw Refuse(TooMuch);
            if (field != 1 || wire != 2) continue; // categories, sources, preferences, extension stores: not needed
            if (++titles > maximumTitles)
                throw Refuse("This backup has more than " + maximumTitles.ToString(System.Globalization.CultureInfo.InvariantCulture) + " titles. Ask an admin to import it.");
            manga.SetLength(0); single.Clear();
            var inner = data.Slice(start, size); var at = 0; var genres = 0;
            while (at < inner.Length)
            {
                var begin = at;
                if (!Field(inner, ref at, out var number, out var kind, out _, out var bytes)) throw Refuse("Backup could not be decoded as a Mihon/Tachiyomi protobuf backup");
                if (++fields > GuestFields) throw Refuse(TooMuch);
                var slot = number switch { 3 => 0, 4 => 1, 5 => 2, 6 => 3, 8 => 4, 100 => 5, _ => -1 };
                if (slot >= 0) { if (slot < 4 ? kind == 2 && bytes <= GuestTextBytes : kind == 0) single[slot] = (begin, at); }
                else if (number == 7 && kind == 2 && bytes is > 0 and <= GuestGenreBytes && genres < GuestGenres) { manga.Write(inner[begin..at]); genres++; }
            }
            foreach (var (begin, end) in single)
                if (end > begin) manga.Write(inner[begin..end]);
            Bytes(output, 1, manga.ToArray());
            if (output.Length > GuestReducedBytes) throw Refuse(TooMuch);
        }
        if (titles == 0) throw Refuse("No manga entries were found in the backup");
        return output.ToArray();
    }

    /// <summary>Steps over one protobuf field: its number and wire type, and for a length-delimited one where its bytes are. False: not readable.</summary>
    private static bool Field(ReadOnlySpan<byte> data, ref int position, out ulong field, out int wire, out int start, out int size)
    {
        field = 0; wire = 0; start = 0; size = 0;
        if (!TryVarint(data, ref position, out var key)) return false;
        field = key >> 3; wire = (int)(key & 7);
        switch (wire)
        {
            case 0: return TryVarint(data, ref position, out _);
            case 1: position += 8; return position <= data.Length;
            case 5: position += 4; return position <= data.Length;
            case 2:
                if (!TryVarint(data, ref position, out var count) || count > (ulong)(data.Length - position)) return false;
                start = position; size = (int)count; position += size;
                return true;
            default: return false;
        }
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

    private static string Text(JsonObject row, string key) => row[key] is JsonValue value && value.TryGetValue<string>(out var text) ? text : "";

    // A value read from stored JSON converts to long; one made in memory from an int does not, so both are asked.
    private static long Long(JsonObject row, string key) => row[key] is not JsonValue value || value.GetValueKind() != JsonValueKind.Number ? 0
        : value.TryGetValue<long>(out var number) ? number : value.TryGetValue<int>(out var small) ? small : 0;

    private static void Raw(Stream stream, ulong value)
    {
        while (value >= 0x80) { stream.WriteByte((byte)(value | 0x80)); value >>= 7; }
        stream.WriteByte((byte)value);
    }

    private static void Varint(Stream stream, int field, ulong value) { Raw(stream, (ulong)field << 3); Raw(stream, value); }

    private static void Bytes(Stream stream, int field, byte[] value)
    {
        Raw(stream, ((ulong)field << 3) | 2);
        Raw(stream, (ulong)value.Length);
        stream.Write(value);
    }
}

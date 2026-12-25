using System.IO.Compression;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace AutoSourcarr.Core.Guests.Requests;

/// <summary>
/// 0.6.2 (GST-3): the approved requests as a Mihon backup file, so that an approval goes through the one existing
/// import path (<c>ImportRuns.AcceptUpload</c>: decode, run, rows, the automatic gate, the Imports review) and nothing
/// of it is copied here. Only what the import reads is written: source id and name, the source's own address of the
/// title, title, people, description, genres and status. Every row is a library entry (favorite), in the order given,
/// so row n of the import is request n. The cover address of a guest's file is never written: the app must not fetch
/// an address a guest chose.
/// </summary>
public static class GuestRequestBackup
{
    /// <summary>The fields of a request row (the keys of <c>BackupMangaItem.ToJson</c> the import uses).</summary>
    public static readonly IReadOnlyList<string> RowKeys = ["source", "sourceName", "url", "title", "author", "artist", "description", "genre", "status"];

    /// <summary>A gzip-compressed backup (the .tachibk container) with one manga per row.</summary>
    public static byte[] Write(IReadOnlyList<JsonObject> rows)
    {
        ArgumentNullException.ThrowIfNull(rows);
        using var body = new MemoryStream();
        var names = new Dictionary<long, string>();
        foreach (var row in rows)
        {
            using var manga = new MemoryStream();
            var source = Long(row, "source");
            Varint(manga, 1, unchecked((ulong)source));
            Bytes(manga, 2, Encoding.UTF8.GetBytes(Text(row, "url")));
            Bytes(manga, 3, Encoding.UTF8.GetBytes(Text(row, "title")));
            foreach (var (field, key) in new[] { (4, "artist"), (5, "author"), (6, "description") })
                if (Text(row, key) is { Length: > 0 } value) Bytes(manga, field, Encoding.UTF8.GetBytes(value));
            if (row["genre"] is JsonArray genres)
                foreach (var genre in genres)
                    if (genre is JsonValue item && item.TryGetValue<string>(out var name) && name.Length > 0) Bytes(manga, 7, Encoding.UTF8.GetBytes(name));
            if (Long(row, "status") is > 0 and <= int.MaxValue and var status) Varint(manga, 8, (ulong)status);
            Varint(manga, 100, 1); // favorite: a request is a library entry
            Bytes(body, 1, manga.ToArray());
            if (Text(row, "sourceName") is { Length: > 0 } sourceName) names.TryAdd(source, sourceName);
        }
        foreach (var (id, name) in names)
        {
            using var source = new MemoryStream();
            Bytes(source, 1, Encoding.UTF8.GetBytes(name));
            Varint(source, 2, unchecked((ulong)id));
            Bytes(body, 101, source.ToArray());
        }
        using var output = new MemoryStream();
        using (var gzip = new GZipStream(output, CompressionLevel.Fastest, leaveOpen: true)) body.WriteTo(gzip);
        return output.ToArray();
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

using System.Security.Cryptography;

namespace AutoSourcarr.Core.Imaging;

/// <summary>The sizes a cover can be asked for besides the original.</summary>
public enum CoverSize { Original, Thumb, Large }

/// <summary>
/// 0.6.3: smaller copies of covers. Lists showed every cover at its original size (up to several megabytes for a tile
/// about 200 pixels wide). A copy is made once from the cached cover, kept in the same cover cache under a derived key,
/// and leaves with its cover (CoverCache clears derived keys when a cover is written or cleared). A cover that cannot be
/// resized, or is already small, is stored unchanged as its own copy, so a list never waits for the same work twice.
/// </summary>
public sealed class CoverThumbnails(CoverCache cache, int concurrent = 2)
{
    public const int ThumbWidth = 400, LargeWidth = 1000;
    /// <summary>A cover at most this wide and this small is served as it is.</summary>
    private const int KeepBytes = 160 * 1024;
    private const string ThumbSuffix = "-thumb", LargeSuffix = "-large";
    private readonly SemaphoreSlim _slots = new(Math.Max(1, concurrent));

    public static CoverSize Parse(string? value) => value switch { "thumb" => CoverSize.Thumb, "large" => CoverSize.Large, _ => CoverSize.Original };
    public static string Key(string coverKey, CoverSize size) => size switch
    { CoverSize.Thumb => coverKey + ThumbSuffix, CoverSize.Large => coverKey + LargeSuffix, _ => coverKey };
    /// <summary>The keys of the copies of one cover; none for a key that is itself a copy.</summary>
    public static string[] DerivedKeys(string coverKey) =>
        coverKey.EndsWith(ThumbSuffix, StringComparison.Ordinal) || coverKey.EndsWith(LargeSuffix, StringComparison.Ordinal)
            ? [] : [coverKey + ThumbSuffix, coverKey + LargeSuffix];
    public static int Width(CoverSize size) => size == CoverSize.Thumb ? ThumbWidth : LargeWidth;

    /// <summary>The stored copy, only while its cover is still in the cache (a cover that expired is fetched again first).</summary>
    public async Task<CoverData?> ReadAsync(string coverKey, CoverSize size, CancellationToken token)
    {
        if (size == CoverSize.Original || !cache.IsCached(coverKey)) return null;
        return await cache.ReadAsync(Key(coverKey, size), token).ConfigureAwait(false);
    }

    /// <summary>Makes and stores the copy of a cover that is in the cache under <paramref name="coverKey"/>.</summary>
    public async Task<CoverData> MakeAsync(string coverKey, CoverSize size, CoverData original, CancellationToken token)
    {
        if (size == CoverSize.Original) return original;
        await _slots.WaitAsync(token).ConfigureAwait(false);
        CoverData copy;
        try { copy = await Task.Run(() => Resize(original, Width(size)), token).ConfigureAwait(false); }
        finally { _slots.Release(); }
        await cache.WriteAsync(Key(coverKey, size), copy, token).ConfigureAwait(false);
        return copy;
    }

    internal static CoverData Resize(CoverData original, int width)
    {
        try
        {
            using var image = RasterImages.Open(original.Content.ToArray(), strict: false);
            if (image.Width <= width && original.Content.Length <= KeepBytes) return original;
            var bytes = image.ToJpegThumbnail(width);
            // A copy that is not smaller is not worth a second format.
            return bytes.Length < original.Content.Length ? new(bytes, "image/jpeg") : original;
        }
        // An image the bounded decoder refuses is still the cover the source gave: it is served unchanged.
        catch (Exception error) when (error is InvalidDataException or IOException or ImageMagick.MagickException) { return original; }
    }

    /// <summary>A strong validator for the bytes as served.</summary>
    public static string ETag(CoverData cover) => "\"" + Convert.ToHexStringLower(SHA256.HashData(cover.Content.Span).AsSpan(0, 12)) + "\"";
}

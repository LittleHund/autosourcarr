using AutoSourcarr.Core.Settings;

namespace AutoSourcarr.Api.Http;

/// <summary>
/// 0.6.0: the app icon is a setting (APP_ICON). Every page asks for /app-icon/&lt;file&gt; (and browsers for /favicon.ico)
/// and gets the file of the chosen set: static/icons for "classic", static/icons/&lt;set&gt; for the others. Only the four
/// known file names are served, and an unknown or incomplete set falls back to the classic file.
/// </summary>
public static partial class AppIcons
{
    public const string Default = "classic";

    /// <summary>The files every set has, with their content types.</summary>
    public static IReadOnlyDictionary<string, string> Files { get; } = new Dictionary<string, string>(StringComparer.Ordinal)
    {
        ["favicon.ico"] = "image/x-icon",
        ["app-icon-32.png"] = "image/png",
        ["app-icon-64.png"] = "image/png",
        ["app-icon-192.png"] = "image/png",
    };

    /// <summary>The icon sets APP_ICON accepts (the setting's allowed values).</summary>
    public static IReadOnlyList<string> Sets { get; } =
        AutoSourcarrSettings.Definitions.First(definition => definition.Key == "APP_ICON").AllowedValues;

    /// <summary>The file to send for a set, or null when the name is not an icon file or nothing exists on disk.</summary>
    public static (string Path, string ContentType)? Resolve(string staticRoot, string? set, string file)
    {
        if (!Files.TryGetValue(file, out var type))
            return null;
        var icons = Path.Combine(staticRoot, "icons");
        if (set is not null && set != Default && Sets.Contains(set, StringComparer.Ordinal) && File.Exists(Path.Combine(icons, set, file)))
            return (Path.Combine(icons, set, file), type);
        var classic = Path.Combine(icons, file);
        return File.Exists(classic) ? (classic, type) : null;
    }

    /// <summary>The set a setting value stands for: an unknown or missing name is the classic set.</summary>
    public static string Known(string? set) => set is not null && Sets.Contains(set, StringComparer.Ordinal) ? set : Default;

    /// <summary>
    /// 0.6.1: the answer for an icon route. 0.6.0 sent Last-Modified only, and in the image every icon file has the same
    /// modification time: a browser or proxy that held the classic icon asked "changed since?", got 304 for the newly
    /// chosen set and kept the old picture. Now the validator is an ETag that names the set (with the file's size and
    /// time), no Last-Modified is sent, so a date-only question from an old cached copy gets the file again.
    /// </summary>
    public static IResult Result(HttpContext context, string staticRoot, string? set, string file)
    {
        if (Resolve(staticRoot, set, file) is not { } icon) return Results.NotFound();
        var info = new FileInfo(icon.Path);
        context.Response.Headers.CacheControl = "no-cache";
        var tag = string.Create(System.Globalization.CultureInfo.InvariantCulture, $"\"{Known(set)}-{info.Length:x}-{info.LastWriteTimeUtc.Ticks:x}\"");
        // A stream, not the path: the path overload adds the file's Last-Modified on its own. The result closes the stream.
        return Results.Stream(new FileStream(icon.Path, FileMode.Open, FileAccess.Read, FileShare.Read | FileShare.Delete), icon.ContentType,
            entityTag: new Microsoft.Net.Http.Headers.EntityTagHeaderValue(tag));
    }

    /// <summary>
    /// 0.6.1: a page's HTML with the chosen set in every icon address (/app-icon/x.png?v=gold), so the address itself
    /// changes with the setting and a cache in front of the app cannot hand out the previous icon.
    /// </summary>
    public static string Links(string html, string? set) => IconAddress().Replace(html, "$1?v=" + Known(set) + "\"");

    [System.Text.RegularExpressions.GeneratedRegex("((?:href|src)=\"/app-icon/[a-z0-9.-]+)\"")]
    private static partial System.Text.RegularExpressions.Regex IconAddress();
}

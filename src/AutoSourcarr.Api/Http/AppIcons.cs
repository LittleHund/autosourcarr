using AutoSourcarr.Core.Settings;

namespace AutoSourcarr.Api.Http;

/// <summary>
/// 0.6.0: the app icon is a setting (APP_ICON). Every page asks for /app-icon/&lt;file&gt; (and browsers for /favicon.ico)
/// and gets the file of the chosen set: static/icons for "classic", static/icons/&lt;set&gt; for the others. Only the four
/// known file names are served, and an unknown or incomplete set falls back to the classic file.
/// </summary>
public static class AppIcons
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
}

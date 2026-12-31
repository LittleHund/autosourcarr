using AutoSourcarr.Core.BloodCore;

namespace AutoSourcarr.Core.Unicode;

/// <summary>
/// Retained Unicode15 full case folding for persistent non-title identity keys. The folding and its table are in the
/// matching core library (blood/autosourcarr_core/cat_unicode.blood, operations 205 and 202); a call the library does
/// not answer throws <see cref="MatchingCoreException"/>.
/// </summary>
public static class UnicodeCaseFold
{
    public static string Fold(string text) => text.Length == 0 ? "" : BloodCatalogue.CaseFold(text);
    public static string Truncate(string text, int runes) => text.Length == 0 ? "" : BloodCatalogue.Truncate(text, runes);
}

using AutoSourcarr.Core.BloodCore;

namespace AutoSourcarr.Core.Unicode;

/// <summary>
/// Retained Unicode15 text boundaries, independent of the host culture/runtime tables. The white space rule is in the
/// matching core library (blood/autosourcarr_core/cat_unicode.blood, operation 203).
/// </summary>
public static class UnicodeText
{
    public static string Trim(string value)
    {
        if (value.Length == 0) return value;
        var (start, end) = BloodCatalogue.RetainedTrim(value);
        return start == 0 && end == value.Length ? value : value[start..end];
    }
}

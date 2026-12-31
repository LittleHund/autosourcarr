using System.Globalization;
using System.Text.RegularExpressions;

namespace AutoSourcarr.Core.Compatibility;

/// <summary>How another release relates to the running one (see <see cref="ReleaseVersion.Relation"/>).</summary>
public enum ReleaseRelation
{
    /// <summary>An earlier release this build descends from: what it wrote is read and upgraded.</summary>
    Older,
    Same,
    /// <summary>A later release of the same line, or a release of a line this build does not descend from.</summary>
    Newer,
}

/// <summary>
/// A release version with its line. AutoSourcarr has two version series: the all-C# line with plain numbers
/// ("0.6.2", image tags <c>0.6.2</c> and <c>latest</c>) and the Blood line ("blood-0.1.0", image tags
/// <c>blood-0.1.0</c> and <c>blood-latest</c>), which continues from 0.6.2 and counts from 0.1.0 again. A version is
/// written <c>&lt;line&gt;-&lt;number&gt;</c>; no line means the C# line. Numbers are only compared inside one line: 0.6.2
/// is not "newer" than blood-0.1.0 because 0.6 is more than 0.1.
/// </summary>
public readonly partial record struct ReleaseVersion(string Line, Version Number)
{
    /// <summary>The line name of the Blood line.</summary>
    public const string BloodLine = "blood";

    /// <summary>The last all-C# release, where the Blood line started. A named line reads what plain versions up to
    /// this one wrote; a plain version above it is a release this build does not know.</summary>
    public static readonly Version LastSharedRelease = new(0, 6, 2);

    /// <summary>"0.6.2" or "blood-0.1.0": an optional line (a lower-case word) and exactly three numbers.</summary>
    public static bool TryParse(string? text, out ReleaseVersion version)
    {
        version = default;
        if (text is null || Pattern().Match(text) is not { Success: true } match) return false;
        version = new(match.Groups[1].Value, new Version(
            int.Parse(match.Groups[2].ValueSpan, NumberStyles.None, CultureInfo.InvariantCulture),
            int.Parse(match.Groups[3].ValueSpan, NumberStyles.None, CultureInfo.InvariantCulture),
            int.Parse(match.Groups[4].ValueSpan, NumberStyles.None, CultureInfo.InvariantCulture)));
        return true;
    }

    /// <summary>The version as it is shown and tagged: "0.6.2", "blood-0.1.0".</summary>
    public override string ToString() => Number is null ? "" : (Line.Length == 0 ? "" : Line + "-") + Number.ToString(3);

    /// <summary>The line of a version text ("" for the C# line), or null when the text is not a release version.</summary>
    public static string? LineOf(string? text) => TryParse(text, out var version) ? version.Line : null;

    /// <summary>The tag an image of this line is published under besides its version: <c>latest</c>, <c>blood-latest</c>.</summary>
    public static string LatestTag(string line) => line.Length == 0 ? "latest" : line + "-latest";

    /// <summary>
    /// What <paramref name="other"/> is for a build running <paramref name="running"/>. Same line: by number. A named
    /// line meeting a plain version: older up to <see cref="LastSharedRelease"/> (its own past), newer above it. The
    /// C# line meeting a named line, and two different named lines: newer (never read as if it were older data).
    /// </summary>
    public static ReleaseRelation Relation(ReleaseVersion running, ReleaseVersion other)
    {
        if (string.Equals(running.Line, other.Line, StringComparison.Ordinal))
            return other.Number.CompareTo(running.Number) switch { < 0 => ReleaseRelation.Older, 0 => ReleaseRelation.Same, _ => ReleaseRelation.Newer };
        if (running.Line.Length > 0 && other.Line.Length == 0)
            return other.Number <= LastSharedRelease ? ReleaseRelation.Older : ReleaseRelation.Newer;
        return ReleaseRelation.Newer;
    }

    /// <summary>The same for texts; null when either is not a release version.</summary>
    public static ReleaseRelation? Relation(string? running, string? other) =>
        TryParse(running, out var a) && TryParse(other, out var b) ? Relation(a, b) : null;

    /// <summary>True when <paramref name="candidate"/> is a later release of the line <paramref name="current"/> is on.
    /// What an update notice may announce: never a release of another line.</summary>
    public static bool IsUpdate(string? candidate, string? current) =>
        TryParse(candidate, out var a) && TryParse(current, out var b) && string.Equals(a.Line, b.Line, StringComparison.Ordinal) && a.Number > b.Number;

    [GeneratedRegex(@"\A(?:([a-z][a-z0-9]{0,15})-)?(\d{1,4})\.(\d{1,4})\.(\d{1,6})\z", RegexOptions.CultureInvariant)]
    private static partial Regex Pattern();
}

using System.Globalization;
using AutoSourcarr.Core.BloodCore;
using AutoSourcarr.Core.Reader;

namespace AutoSourcarr.Core.Catalogue.Chapters;

/// <summary>What a chapter label says about its place: the chapter number, a part within it (0 = none), the volume
/// (-1 = none), the season (1 when unmarked) and which kind of word gave the number.</summary>
public sealed record ParsedChapterName(double Number, int Part, double Volume, int Season, ChapterNumberWord Word);

public enum ChapterNumberWord { Chapter, Part, Volume }

/// <summary>
/// CHAP-1: chapter numbers from any numbering word (Chapter, Ch., Episode, Ep., Act, Stage, No., #, Part, Vol., 第…話,
/// …화 and similar), and parts kept apart: "Chapter 10 Part 2" is chapter 10.2, after part 1 (10.1) and the whole
/// chapter 10. CHAP-2: seasons keep counting (<see cref="SeasonContinuation"/>).
/// The reading of labels and the arithmetic are in the matching core library (blood/autosourcarr_core/chapters.blood,
/// operations 210 – 217); a call the library does not answer throws <see cref="MatchingCoreException"/>. Writing a
/// number as text (<see cref="DisplayName"/>, <see cref="ChapterNumbers.Format"/>) is .NET's and stays here.
/// </summary>
public static class ChapterNumbering
{
    /// <summary>Reads a chapter label; null when it names no number at all.</summary>
    public static ParsedChapterName? Parse(string? name) => BloodCatalogue.ChapterParse(name ?? "");

    /// <summary>The number a chapter part is filed under: part 1..9 of chapter 10 → 10.1..10.9, later parts 10.91…10.99.</summary>
    public static double WithPart(double number, int part) => BloodCatalogue.ChapterWithPart(number, part);

    /// <summary>The chapter number to file under: the source's own number (refined by an explicit part of that same
    /// number), or the number the label names; -1 when neither has one.</summary>
    public static double Resolve(double number, string name) => BloodCatalogue.ChapterResolve(number, name ?? "");

    /// <summary>The label with its season, volume, chapter-number and part prefix removed (the chapter's own title).</summary>
    public static string Title(string? name) => BloodCatalogue.ChapterTitle(name ?? "");

    /// <summary>
    /// The reader's chapter name. A continued season reads "Chapter 41: S2 Ch.1: Title"; a part reads
    /// "Chapter 10 Part 2: Title"; everything else keeps the released naming (<see cref="ChapterResolver.DisplayName"/>).
    /// </summary>
    public static string DisplayName(double number, string? name)
    {
        var raw = name ?? "";
        if (number < 0) return ChapterResolver.DisplayName(number, raw);
        var parsed = Parse(raw);
        if (parsed is { Word: ChapterNumberWord.Chapter, Season: > 1 } season && season.Number >= 0)
        {
            var own = WithPart(season.Number, season.Part);
            if (number > own + 1e-9)
            {
                var title = Title(raw);
                return "Chapter " + ChapterNumbers.Format(number) + ": S" + season.Season.ToString(CultureInfo.InvariantCulture) + " Ch." + ChapterNumbers.Format(own) + (title.Length == 0 ? "" : ": " + title);
            }
        }
        if (parsed is { Word: ChapterNumberWord.Chapter, Part: > 0 } part && Math.Abs(WithPart(part.Number, part.Part) - number) < 1e-9 && part.Number == Math.Floor(part.Number))
        {
            var title = Title(raw);
            return "Chapter " + ChapterNumbers.Format(part.Number) + " Part " + part.Part.ToString(CultureInfo.InvariantCulture) + (title.Length == 0 ? "" : ": " + title);
        }
        return ChapterResolver.DisplayName(number, raw);
    }

    /// <summary>Orders chapters for reading: by number (part 1 before part 2), unnumbered chapters last.</summary>
    public static int Compare(double left, double right) => BloodCatalogue.ChapterCompare(left, right);
}

/// <summary>
/// CHAP-2: a source that starts counting again at a new season ("S2 Ep. 1") keeps counting on from the previous season:
/// season 2 chapter 1 follows the last chapter of season 1. Planned from one source record's complete chapter list.
/// Seasons that already continue the numbering, or whose previous season is missing, keep their own numbers.
/// The plan and its use are worked out in the matching core library (operations 216 and 217); this class keeps the plan.
/// </summary>
public sealed class SeasonContinuation
{
    private readonly IReadOnlyDictionary<int, double> _offsets;
    private SeasonContinuation(IReadOnlyDictionary<int, double> offsets) => _offsets = offsets;
    public static SeasonContinuation None { get; } = new(new Dictionary<int, double>());
    public bool Continues => _offsets.Count > 0;
    /// <summary>The planned offset of each continued season.</summary>
    internal IReadOnlyDictionary<int, double> Offsets => _offsets;

    public static SeasonContinuation Plan(IEnumerable<(double Number, string Name)> chapters)
    {
        ArgumentNullException.ThrowIfNull(chapters);
        var offsets = BloodCatalogue.SeasonPlan(chapters);
        return offsets.Count == 0 ? None : new(offsets);
    }

    /// <summary>The continued number of one chapter of the planned list (unchanged when its season is not continued).</summary>
    public double Apply(double number, string name) =>
        // Nothing is planned for most records: then there is nothing to ask the library.
        _offsets.Count == 0 ? number : BloodCatalogue.SeasonApply(number, name ?? "", _offsets);
}

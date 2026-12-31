using AutoSourcarr.Core.BloodCore;

namespace AutoSourcarr.Core.Matching.Scoring;

/// <summary>
/// Thresholds and weights one matching profile uses. Every value is clamped by <see cref="Normalized"/>: the title floor
/// never goes below 0.94, a year gap above one year always blocks, and editions always stay separate.
/// </summary>
public sealed record MatchScoringOptions
{
    public double Floor { get; init; } = MatchScorer.MinimumFloor;
    /// <summary>Floor for generic titles (one or two short words): at least max(Floor, 0.985), and they also need identity evidence.</summary>
    public double GenericFloor { get; init; } = MatchScorer.GenericTitleFloor;
    /// <summary>When true every automatic match needs agreeing author, year, cover or summary evidence, not only generic titles.</summary>
    public bool AlwaysRequireIdentityEvidence { get; init; }
    /// <summary>Largest allowed year gap (0 or 1).</summary>
    public int YearTolerance { get; init; } = 1;
    public double AuthorAgreement { get; init; } = .85;
    /// <summary>Below this similarity two Latin-script creator names are a confident mismatch and block.</summary>
    public double AuthorConflict { get; init; } = .5;
    public int CoverAgreementDistance { get; init; } = 8;
    public int CoverConflictDistance { get; init; } = 22;
    public double SummaryCorroboration { get; init; } = .82;
    /// <summary>Required author similarity (matching rule "author" check); missing creators then block.</summary>
    public double? RequiredAuthor { get; init; }
    /// <summary>Required summary similarity (matching rule "summary" check); missing summaries then block.</summary>
    public double? RequiredSummary { get; init; }
    /// <summary>Confidence added to the score for each agreeing kind of evidence (advanced profiles change these weights).</summary>
    public double AuthorWeight { get; init; } = .01;
    public double YearWeight { get; init; } = .005;
    public double CoverWeight { get; init; } = .01;
    public double SummaryWeight { get; init; } = .005;

    public static MatchScoringOptions Default { get; } = new();

    /// <summary>
    /// The options with every value clamped (the title floor at 0.94 or above, year tolerance 0 or 1, …). The clamping is
    /// done by the Blood library, which applies it again to every decision it makes.
    /// </summary>
    public MatchScoringOptions Normalized() => BloodScore.Normalized(this);
}

/// <summary>
/// The one automatic-matching scorer (MAT-1..MAT-4). Titles are compared whole (each title against each alternative
/// title, never split) with the released indel similarity plus a symmetric missing-word penalty: a word of either title
/// that the other title does not cover lowers the score (numbers, sequel and edition words strongly). Identity evidence
/// (creators, year, cover, summary) can raise confidence, and a confident mismatch blocks even a 1.0 title. Editions
/// (colored/monochrome, manga/webtoon/novel, animated/still) are decided from hints and title labels and never match.
/// The scorer itself is the Blood library (blood/autosourcarr_core/scorer.blood and decision.blood, blood/README.md);
/// this class is its public face. A pair the library cannot score throws (<see cref="MatchingCoreException"/>, or
/// <see cref="ArgumentException"/> for text .NET cannot normalize): it is never a match.
/// </summary>
public static class MatchScorer
{
    public const double MinimumFloor = .94;
    public const double GenericTitleFloor = .985;
    private static readonly string[] ColorEditions = ["unknown", "monochrome", "colored"];
    private static readonly string[] MediaEditions = ["unknown", "webtoon", "manga", "novel"];
    private static readonly string[] AuthorStates = ["missing", "agree", "conflict", "neutral"];

    public static ScoredMatchDecision Score(MatchCandidate left, MatchCandidate right, MatchScoringOptions? options = null)
    {
        ArgumentNullException.ThrowIfNull(left); ArgumentNullException.ThrowIfNull(right);
        return BloodScore.Score(left, right, options);
    }

    /// <summary>Whole-title similarity on edition-free titles: indel ratio minus the symmetric missing-word penalty.</summary>
    public static double TitleScore(string? left, string? right) => BloodScore.TitleScore(TextMatcher.Facts(left), TextMatcher.Facts(right));

    /// <summary>
    /// Symmetric token coverage of two normalized titles: every word of either side that the other side does not cover
    /// costs 0.03 (0.01 for particles/articles, 0.08 for numbers, roman numerals, sequel and edition words). Romanisation
    /// variants (ou/oo/uu, wo/o), compounds ("full metal" / "fullmetal") and close spellings count as covered.
    /// </summary>
    public static double MissingWordPenalty(string normalizedLeft, string normalizedRight)
    {
        ArgumentNullException.ThrowIfNull(normalizedLeft); ArgumentNullException.ThrowIfNull(normalizedRight);
        return BloodScore.MissingWordPenalty(normalizedLeft, normalizedRight);
    }

    /// <summary>The title without colour, media, novel or animation labels (editions are judged separately).</summary>
    public static string EditionBaseTitle(string title)
    {
        ArgumentNullException.ThrowIfNull(title);
        return BloodText.EditionBaseTitle(title);
    }

    /// <summary>Distinctive titles may match on title alone: three or more words, or 18+ normalized characters.</summary>
    public static bool IsDistinctive(string title)
    {
        ArgumentNullException.ThrowIfNull(title);
        return TextMatcher.Facts(title).Distinctive;
    }

    public static string ColorEdition(MatchCandidate candidate)
    {
        ArgumentNullException.ThrowIfNull(candidate);
        return ColorEditions[BloodScore.Edition(0, candidate.ColorHint, candidate.Animated, candidate.Titles)];
    }

    public static string MediaEdition(MatchCandidate candidate)
    {
        ArgumentNullException.ThrowIfNull(candidate);
        return MediaEditions[BloodScore.Edition(1, candidate.MediaHint, candidate.Animated, candidate.Titles)];
    }

    public static bool IsAnimated(MatchCandidate candidate)
    {
        ArgumentNullException.ThrowIfNull(candidate);
        return BloodScore.Edition(2, "", candidate.Animated, candidate.Titles) == 1;
    }

    /// <summary>"agree", "conflict", "neutral" or "missing", with the best name similarity.</summary>
    public static (string State, double Score) AuthorEvidence(IReadOnlyList<string> left, IReadOnlyList<string> right, MatchScoringOptions? options = null)
    {
        ArgumentNullException.ThrowIfNull(left); ArgumentNullException.ThrowIfNull(right);
        var (state, score) = BloodScore.AuthorEvidence(left, right, options ?? MatchScoringOptions.Default);
        return (AuthorStates[state], score);
    }

    /// <summary>
    /// True when each side names a Latin-script creator who is nobody on the other side (<see cref="SamePerson"/>).
    /// Sides naming a non-Latin creator are never judged (no transliteration).
    /// </summary>
    public static bool CreatorsDiverge(IReadOnlyList<string> left, IReadOnlyList<string> right)
    {
        ArgumentNullException.ThrowIfNull(left); ArgumentNullException.ThrowIfNull(right);
        return BloodScore.CreatorsDiverge(left, right);
    }

    /// <summary>
    /// Two creator names that are one person: every name part of the shorter name is a part of the longer one (exact after
    /// the romanisation fold, or 80% similar for parts of four or more letters, any order), or the names written without
    /// spaces are 90% similar ("Nekokurage" / "Neko Kurage"). Shared generic parts alone never make one person
    /// ("Writer Lee" / "Writer Park").
    /// </summary>
    public static bool SamePerson(string left, string right) => BloodScore.SamePerson(TextMatcher.Facts(left), TextMatcher.Facts(right));
}

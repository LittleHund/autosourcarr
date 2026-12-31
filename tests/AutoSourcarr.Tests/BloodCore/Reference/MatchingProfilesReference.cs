// REFERENCE: the C# implementation as it shipped in 0.6.2 (commit 9c0039d; unchanged up to 3a55ea9), kept in the test
// project only. The app does not contain this code: the Blood library (blood/autosourcarr_core/profiles.blood)
// answers there, and the parity tests (BloodMatchingParityTests) check the library against this file. Do not "fix"
// behaviour here: it defines what is correct.
// Only the parts that moved are here (OptionsFor, Stricter, Combine); they end with the reference of
// MatchScoringOptions.Normalized (ReferenceSupport.cs) where the app's code called Normalized().
using System.Globalization;
using System.Text.Json;
using System.Text.Json.Nodes;
using AutoSourcarr.Core.Matching.Scoring;

namespace AutoSourcarr.Tests.BloodCore.Reference;

internal static class MatchProfilesReference
{
    /// <summary>Scorer options for a stored rule plus optional simple/advanced settings.</summary>
    public static MatchScoringOptions OptionsFor(JsonObject? rule, JsonObject? settings)
    {
        var options = MatchScoringOptions.Default;
        if (rule?["checks"] is JsonObject checks)
        {
            if (Number(checks["title"]) is { } title) options = options with { Floor = title };
            if (Number(checks["author"]) is { } author) options = options with { RequiredAuthor = author };
            if (Number(checks["summary"]) is { } summary) options = options with { RequiredSummary = summary };
        }
        if (settings is not null)
        {
            if (Flag(settings["require_identity_evidence"])) options = options with { AlwaysRequireIdentityEvidence = true };
            if (Flag(settings["exact_year"])) options = options with { YearTolerance = 0 };
            options = options with
            {
                GenericFloor = Number(settings["generic_floor"]) ?? options.GenericFloor,
                AuthorAgreement = Number(settings["author_agreement"]) ?? options.AuthorAgreement,
                AuthorConflict = Number(settings["author_conflict"]) ?? options.AuthorConflict,
                YearTolerance = Number(settings["year_tolerance"]) is { } years ? (int)Math.Round(years) : options.YearTolerance,
                CoverAgreementDistance = Number(settings["cover_agreement_distance"]) is { } near ? (int)Math.Round(near) : options.CoverAgreementDistance,
                CoverConflictDistance = Number(settings["cover_conflict_distance"]) is { } far ? (int)Math.Round(far) : options.CoverConflictDistance,
                SummaryCorroboration = Number(settings["summary_corroboration"]) ?? options.SummaryCorroboration,
            };
            if (settings["weights"] is JsonObject weights)
                options = options with
                {
                    AuthorWeight = Number(weights["author"]) ?? options.AuthorWeight,
                    YearWeight = Number(weights["year"]) ?? options.YearWeight,
                    CoverWeight = Number(weights["cover"]) ?? options.CoverWeight,
                    SummaryWeight = Number(weights["summary"]) ?? options.SummaryWeight,
                };
        }
        return options.NormalizedReference();
    }

    /// <summary>The stricter of two option sets (higher floors and requirements, smaller tolerances); weights come from <paramref name="first"/>.</summary>
    public static MatchScoringOptions Stricter(MatchScoringOptions first, MatchScoringOptions second)
    {
        ArgumentNullException.ThrowIfNull(first); ArgumentNullException.ThrowIfNull(second);
        static double? Max(double? a, double? b) => a is null ? b : b is null ? a : Math.Max(a.Value, b.Value);
        return (first with
        {
            Floor = Math.Max(first.Floor, second.Floor), GenericFloor = Math.Max(first.GenericFloor, second.GenericFloor),
            AlwaysRequireIdentityEvidence = first.AlwaysRequireIdentityEvidence || second.AlwaysRequireIdentityEvidence,
            YearTolerance = Math.Min(first.YearTolerance, second.YearTolerance),
            AuthorAgreement = Math.Max(first.AuthorAgreement, second.AuthorAgreement), AuthorConflict = Math.Max(first.AuthorConflict, second.AuthorConflict),
            CoverAgreementDistance = Math.Min(first.CoverAgreementDistance, second.CoverAgreementDistance),
            CoverConflictDistance = Math.Min(first.CoverConflictDistance, second.CoverConflictDistance),
            SummaryCorroboration = Math.Max(first.SummaryCorroboration, second.SummaryCorroboration),
            RequiredAuthor = Max(first.RequiredAuthor, second.RequiredAuthor), RequiredSummary = Max(first.RequiredSummary, second.RequiredSummary),
        }).NormalizedReference();
    }

    /// <summary>The stricter combination of several option sets, or null when there are none.</summary>
    public static MatchScoringOptions? Combine(IEnumerable<MatchScoringOptions> options)
    {
        ArgumentNullException.ThrowIfNull(options);
        MatchScoringOptions? result = null;
        foreach (var item in options) result = result is null ? item.NormalizedReference() : Stricter(result, item);
        return result;
    }

    internal static double? Number(JsonNode? node) => node is JsonValue value && value.GetValueKind() == JsonValueKind.Number
        && double.TryParse(value.ToJsonString(), NumberStyles.Float, CultureInfo.InvariantCulture, out var number) && double.IsFinite(number) ? number : null;
    internal static bool Flag(JsonNode? node) => node is JsonValue value && value.TryGetValue<bool>(out var flag) && flag;
}

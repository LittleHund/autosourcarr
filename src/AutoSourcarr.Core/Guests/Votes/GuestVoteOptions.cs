using System.Globalization;

namespace AutoSourcarr.Core.Guests.Votes;

/// <summary>
/// 0.6.2 (GST-6, GST-7): the four settings of guest voting and of the guests' live source search, as saved. Each is an
/// environment variable and a Settings field; a change applies without a restart.
/// </summary>
/// <param name="Votes">GUEST_VOTES: guests may vote on duplicate pairs and suggest pairs.</param>
/// <param name="NotifyScore">GUEST_VOTE_NOTIFY_SCORE: admins are told once when a pair's score reaches this (0: never).</param>
/// <param name="DifferentScore">GUEST_VOTE_DIFFERENT_SCORE: a pair whose score is at or below minus this is marked "probably different" (0: never).</param>
/// <param name="LiveSearch">GUEST_LIVE_SEARCH: guests may search one title on one source live.</param>
public sealed record GuestVoteOptions(bool Votes, int NotifyScore, int DifferentScore, bool LiveSearch)
{
    public const string VotesKey = "GUEST_VOTES", NotifyKey = "GUEST_VOTE_NOTIFY_SCORE", DifferentKey = "GUEST_VOTE_DIFFERENT_SCORE", LiveSearchKey = "GUEST_LIVE_SEARCH";
    public const int DefaultNotifyScore = 5, DefaultDifferentScore = 3, MaximumScore = 1000;
    public static readonly IReadOnlyList<string> Keys = [VotesKey, NotifyKey, DifferentKey, LiveSearchKey];

    public static GuestVoteOptions Default { get; } = new(true, DefaultNotifyScore, DefaultDifferentScore, true);
    /// <summary>What applies while the settings cannot be read: nothing is taken from guests (fail closed).</summary>
    public static GuestVoteOptions Closed { get; } = new(false, 0, DefaultDifferentScore, false);

    /// <summary>The four values out of the effective settings; a value that is missing or outside its limits is the default.</summary>
    public static GuestVoteOptions From(IReadOnlyDictionary<string, string?> values, GuestVoteOptions? fallback = null)
    {
        ArgumentNullException.ThrowIfNull(values);
        fallback ??= Default;
        static bool Flag(string? text, bool otherwise) => bool.TryParse(text?.Trim(), out var flag) ? flag : otherwise;
        static int Number(string? text, int otherwise) =>
            int.TryParse(text?.Trim(), NumberStyles.None, CultureInfo.InvariantCulture, out var number) && number <= MaximumScore ? number : otherwise;
        return new(Flag(values.GetValueOrDefault(VotesKey), fallback.Votes), Number(values.GetValueOrDefault(NotifyKey), fallback.NotifyScore),
            Number(values.GetValueOrDefault(DifferentKey), fallback.DifferentScore), Flag(values.GetValueOrDefault(LiveSearchKey), fallback.LiveSearch));
    }

    /// <summary>The limit check of the two score settings for the settings editor; null when fine or another key.</summary>
    public static string? NumberProblem(string key, double number) => key is NotifyKey or DifferentKey && number is < 0 or > MaximumScore
        ? FormattableString.Invariant($"{(key == NotifyKey ? "Vote score that notifies admins" : "Vote score that marks a pair as probably different")}: use 0 (off) to {MaximumScore}.") : null;
}

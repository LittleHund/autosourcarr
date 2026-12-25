using System.Globalization;
using AutoSourcarr.Api.Endpoints;
using AutoSourcarr.Core.Guests.FindMerge;
using AutoSourcarr.Core.Guests.Votes;
using AutoSourcarr.Core.Notifications;
using AutoSourcarr.Core.Settings;

namespace AutoSourcarr.Api;

/// <summary>
/// 0.6.2 (GST-6, GST-7): guest votes on duplicate pairs and the find-and-merge live search. Built once when the HTTP
/// side is set up (<see cref="VoteServices"/>): the vote store over the catalogue database, its one link into the
/// duplicate review (a person's merge or "different works" decision closes voting for the pair inside the decision's
/// own transaction and takes the tally into its reason; nothing goes the other way: a vote never calls the review),
/// the live search on the job queue, the admins' notification and the live topic <c>votes</c>.
/// Not in safe mode: there is no catalogue to vote on, and the routes answer 503.
/// </summary>
internal sealed partial class ApplicationRuntime
{
    // A reference, so a reader on another request sees one whole value or the other.
    private Tuple<long, GuestVoteOptions>? _voteOptions;

    /// <summary>For the tests: the vote services of the running app.</summary>
    internal VotesV1Services? VotesForTests => _apiV1?.Votes;
    /// <summary>For the tests: the remembered vote settings are read anew at the next use.</summary>
    internal void ForgetVoteOptionsForTests() => _voteOptions = null;

    private VotesV1Services? VoteServices()
    {
        if (_upgrade?.SafeMode == true || _database is not { } database || _apiV1 is not { } api) return null;
        var store = new GuestVotes(database, VoteOptionsNow);
        var search = new GuestLiveSearch(database) { Jobs = Jobs };
        // The source runtime does not exist in every host (tests, a start that failed before it): then live search answers "not available".
        if (_source is not null) search.Search = (sourceId, title, token) => SourceRuntime.Client.FetchSourceMangaAsync(sourceId, "SEARCH", 1, title, token);
        var duplicates = api.Duplicates;
        var services = new VotesV1Services
        {
            Store = store, Search = search, Options = VoteOptionsNow, Groups = duplicates is null ? null : duplicates.GroupsCached,
            // Once per pair, when its score first reaches GUEST_VOTE_NOTIFY_SCORE. The hub decides who gets it
            // (NotificationAccess: admins and the owner only, each by their own choices) and never throws.
            Passed = receipt => _notifications?.Raise(NotificationKinds.DuplicateVotes, VoteNotice(receipt)),
            // For the admins' pages only: the event stream is not readable by guests, and the event names no guest and no
            // pair. Votes come in bursts (quick review), so the topic is pulsed, not published per vote.
            Changed = (_, _, change) => Events.Debounce("votes", LiveWindow, change),
        };
        if (duplicates is not null)
        {
            // The decision closes voting, in the decision's own transaction; the tally goes into the decision's reason.
            duplicates.VotesClosing = (catalog, left, right, decision, actor) =>
            {
                var tally = store.Close(catalog, left, right, decision, actor.Name);
                Events.Debounce("votes", LiveWindow, "closed");
                return tally;
            };
            var before = duplicates.Changed;
            duplicates.Changed = change => { before?.Invoke(change); services.ListChanged(); };
        }
        return services;
    }

    /// <summary>The text of the notification: which pair and its tally. Titles are the catalogue's; no guest is named.</summary>
    internal static string VoteNotice(GuestVoteReceipt receipt) =>
        "Guests voted \"" + receipt.LeftTitle + "\" and \"" + receipt.RightTitle + "\" up as the same work: " + receipt.Up.ToString(CultureInfo.InvariantCulture) + " for, "
        + receipt.Down.ToString(CultureInfo.InvariantCulture) + " against. Nothing is merged until an admin decides under Duplicates.";

    /// <summary>The four vote settings as saved (a change applies without a restart), read at most every five seconds.
    /// Settings that cannot be read switch guest voting and guest live search off until they can be read again (fail closed).</summary>
    private GuestVoteOptions VoteOptionsNow()
    {
        if (_voteOptions is { } cached && Environment.TickCount64 - cached.Item1 is >= 0 and < 5000) return cached.Item2;
        var options = new GuestVoteOptions(Settings.GuestVotes, Math.Clamp(Settings.GuestVoteNotifyScore, 0, GuestVoteOptions.MaximumScore),
            Math.Clamp(Settings.GuestVoteDifferentScore, 0, GuestVoteOptions.MaximumScore), Settings.GuestLiveSearch);
        try { if (_apiV1 is { } api) options = GuestVoteOptions.From(api.Editor.Effective(), options); }
        catch (Exception error) when (error is ConfigurationException or IOException or UnauthorizedAccessException) { options = GuestVoteOptions.Closed; }
        _voteOptions = Tuple.Create(Environment.TickCount64, options);
        return options;
    }
}

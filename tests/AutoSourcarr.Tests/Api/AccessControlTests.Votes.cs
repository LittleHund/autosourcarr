using System.Globalization;
using System.Net;
using System.Net.Http.Json;
using System.Text.Json.Nodes;
using AutoSourcarr.Api;
using AutoSourcarr.Api.Endpoints;
using AutoSourcarr.Api.Security;
using AutoSourcarr.Core.Accounts;
using AutoSourcarr.Core.Guests;
using AutoSourcarr.Core.Guests.FindMerge;
using AutoSourcarr.Core.Guests.Votes;
using AutoSourcarr.Core.Jobs;
using AutoSourcarr.Core.Notifications;
using AutoSourcarr.Core.Persistence;
using AutoSourcarr.Core.Settings;
using AutoSourcarr.Core.Sources;

namespace AutoSourcarr.Tests.Api;

/// <summary>
/// 0.6.2 (GST-6, GST-7 server part): guest votes on duplicate pairs and the find-and-merge live search. The store tests
/// use a database and a clock of their own; the route tests run the whole app like the route matrix, with real guest
/// devices, a guest account and the real duplicate review as the admin's decision.
/// </summary>
public static partial class AccessControlTests
{
    private static void RegisterVotes(TestSuite suite)
    {
        suite.Add("guest votes: one changeable vote per identity and pair (+1, -1, removed), only for a pair on the list, and a vote changes nothing in the catalogue", VotesOneChangeable);
        suite.Add("guest votes: accuracy counts closed pairs only, a decision answers the tally for its log entry, and a rejected pair shows as rejected and takes no vote", VoteAccuracy);
        suite.Add("guest votes: the lists sort by score both ways, are paged and bounded, admins are told once when a pair passes the score, and a guest's list names no other voter", VoteLists);
        suite.Add("guest votes: suggested pairs join the list with a +1 and a daily bound; pairs merged elsewhere close, a gone entry keeps its pair and a rebuilt catalogue gets it back; votes travel in a backup and stay through a reset", VoteSuggestAndReconcile);
        suite.Add("guest live search: it runs as the lowest-priority job behind admin and background work, its answer is kept and shared, it counts toward the limit, and a timeout or deferral is never kept as not found", () => LiveSearchJob().GetAwaiter().GetResult());
        suite.Add("guest vote routes: guests vote and nobody else does; a vote never merges; the write asks again whether the guest stands; the admin's review closes voting and logs the votes; guests never see a voter", () => VoteRoutes().GetAwaiter().GetResult());
        suite.Add("guest find-and-merge routes: a suggestion joins the list with a +1 and a rejected pair shows as rejected; a live search is queued, shared, counted against the request limit and never kept when it timed out; the settings exist", () => FindMergeRoutes().GetAwaiter().GetResult());
    }

    private sealed class VoteRig : IDisposable
    {
        private readonly Sandbox _temp = new();
        public long Now = 1_800_000_000;
        public GuestVoteOptions Options = GuestVoteOptions.Default;
        public HashSet<(long, long)> Listed = [];
        public SqliteDatabase Database { get; }
        public GuestVotes Store { get; }
        public long[] Entries { get; }
        public VoteRig(int entries = 6)
        {
            Database = new(new AutoSourcarrSettings { DataDir = _temp.Path });
            new SchemaMigrator(Database).Initialize();
            Store = new(Database, () => Options, () => DateTimeOffset.FromUnixTimeSeconds(Now));
            Entries = Enumerable.Range(0, entries).Select(index => ReportEntry(Database, "Title " + index, ("1001", 500 + index))).ToArray();
        }
        public void List(long left, long right) => Listed.Add((Math.Min(left, right), Math.Max(left, right)));
        public IReadOnlyList<GuestListedPair> Pairs => Listed.Select(pair => new GuestListedPair(pair.Item1, pair.Item2, 0.9)).ToArray();
        public GuestVoteReceipt Vote(string who, long left, long right, int vote) =>
            Store.Commit(Store.Prepare(left, right, (a, b) => Listed.Contains((a, b))), new GuestVoter("guest:" + who, who), vote, CancellationToken.None);
        /// <summary>What the duplicate review does inside its own transaction when a person decides.</summary>
        public string? Decide(long left, long right, string decision) => Database.Write(DatabaseFile.Catalog, catalog =>
        {
            if (decision == GuestVotes.NotDuplicate)
                catalog.Execute("INSERT INTO duplicate_reviews(left_entry_id,right_entry_id,decision,reviewed_at) VALUES($l,$r,'not_duplicate','2026-01-01')", ("$l", Math.Min(left, right)), ("$r", Math.Max(left, right)));
            return Store.Close(catalog, Math.Min(left, right), Math.Max(left, right), decision, "owner");
        });
        public long Count(string sql) => ReportScalar(Database, DatabaseFile.Catalog, sql);
        public void Dispose() { Database.Dispose(); _temp.Dispose(); }
    }

    private static string Join(JsonObject list, Func<JsonObject, object?> pick) => string.Join(',', list["items"]!.AsArray().Select(item => Convert.ToString(pick(item!.AsObject()), CultureInfo.InvariantCulture)));

    // ---- the store ------------------------------------------------------------------------------------------------------

    private static void VotesOneChangeable()
    {
        using var rig = new VoteRig();
        var e = rig.Entries;
        rig.List(e[0], e[1]);
        var before = Library(rig.Database);
        var first = rig.Vote("sam", e[1], e[0], 1);
        Check.True(first is { Status: GuestVotes.Voted, Vote: 1, Score: 1, Up: 1, Down: 0, Created: true, Passed: false } && first.Left == e[0] && first.Right == e[1], "a +1, the pair with the smaller id first: " + first);
        var changed = rig.Vote("sam", e[0], e[1], -1);
        Check.True(changed is { Status: GuestVotes.Voted, Vote: -1, Score: -1, Created: false } && changed.PairId == first.PairId, "the same guest again changes the one vote: " + changed);
        Check.Equal(1L, rig.Count("SELECT COUNT(*) FROM guest_votes"));
        var other = rig.Vote("kim", e[0], e[1], 1);
        Check.True(other is { Score: 0, Up: 1, Down: 1 } && rig.Count("SELECT COUNT(*) FROM guest_votes") == 2, "another identity has its own vote: " + other);
        var removed = rig.Vote("sam", e[0], e[1], 0);
        Check.True(removed is { Status: GuestVotes.Removed, Score: 1, Up: 1, Down: 0 } && rig.Count("SELECT COUNT(*) FROM guest_votes") == 1, "removed: " + removed);
        Check.Equal(GuestVotes.Removed, rig.Vote("sam", e[0], e[1], 0).Status); // taking back what is not there is not an error
        Check.Equal(1L, rig.Count("SELECT COUNT(*) FROM guest_vote_pairs"));
        // Only a pair of the duplicates list (or a suggested one) can be voted on; two ids of one entry are no pair.
        Check.Equal(GuestVotes.NotListed, rig.Vote("sam", e[2], e[3], 1).Status);
        Check.True(rig.Vote("sam", e[2], e[3], 0).Status == GuestVotes.Removed && rig.Count("SELECT COUNT(*) FROM guest_vote_pairs") == 1, "taking back a vote never makes a row");
        Check.Equal(GuestVotes.SameEntry, rig.Vote("sam", e[0], e[0], 1).Status);
        Check.True(Throws<GuestVoteException>(() => rig.Vote("sam", e[0], 424242, 1)) is { Status: 404 }, "an entry that does not exist");
        // GUEST_VOTES off: nothing is taken, and what exists stays.
        rig.Options = GuestVoteOptions.Default with { Votes = false };
        Check.True(rig.Vote("lee", e[0], e[1], 1).Status == GuestVotes.Off && rig.Vote("kim", e[0], e[1], 0).Status == GuestVotes.Off && rig.Count("SELECT COUNT(*) FROM guest_votes") == 1, "switched off");
        rig.Options = GuestVoteOptions.Default;
        Check.Equal(2L, rig.Count("SELECT COUNT(*) FROM guest_vote_pairs WHERE status='open'") + rig.Count("SELECT COUNT(*) FROM guest_votes"));
        // Hard rule 1: no entry, match, review, decision or chapter row changed. The votes are the only rows written.
        Check.Equal(before, Library(rig.Database));
        // An entry that went away between the read and the write: asked again with the write.
        var draft = rig.Store.Prepare(e[0], e[1], (_, _) => true);
        rig.Database.Write(DatabaseFile.Catalog, catalog => catalog.Execute("DELETE FROM entries WHERE id=$id", ("$id", e[1])));
        Check.True(rig.Store.Commit(draft, new GuestVoter("guest:lee", "lee"), 1, CancellationToken.None).Status == GuestVotes.Gone && rig.Count("SELECT COUNT(*) FROM guest_votes") == 1, "gone meanwhile: nothing written");
    }

    private static T? Throws<T>(Action action) where T : Exception
    {
        try { action(); } catch (T error) { return error; }
        return null;
    }

    private static void VoteAccuracy()
    {
        using var rig = new VoteRig();
        var e = rig.Entries;
        rig.List(e[0], e[1]); rig.List(e[2], e[3]); rig.List(e[4], e[5]);
        rig.Vote("sam", e[0], e[1], 1); rig.Vote("sam", e[2], e[3], -1); rig.Vote("sam", e[4], e[5], 1);
        rig.Vote("kim", e[0], e[1], -1); rig.Vote("kim", e[2], e[3], -1);
        rig.Vote("lee", e[4], e[5], 1);
        // Nothing is decided: nobody has an accuracy, whatever they voted.
        Check.True(rig.Store.Accuracy("guest:sam") is { Closed: 0, Matched: 0, Share: null }, "open pairs never count");
        Check.Equal(",,", Join(rig.Store.Voters("votes", 50, 0), voter => voter["accuracy"]?.GetValue<double>()));
        // The decision closes voting and answers the tally its log entry carries.
        Check.Equal("guest votes: 1 for, 1 against, score 0", rig.Decide(e[0], e[1], GuestVotes.Duplicate));
        Check.Equal("guest votes: 0 for, 2 against, score -2", rig.Decide(e[3], e[2], GuestVotes.NotDuplicate));
        Check.True(rig.Decide(e[0], e[1], GuestVotes.Duplicate) is null, "closed already: nothing to close, nothing to log");
        Check.True(rig.Database.Write(DatabaseFile.Catalog, catalog => rig.Store.Close(catalog, e[0], e[5], GuestVotes.Duplicate, "owner")) is null, "a pair nobody voted on");
        Check.Equal("merged|owner|duplicate|1|1", rig.Database.Read(DatabaseFile.Catalog, catalog => catalog.Query("SELECT status||'|'||closed_by||'|'||decision||'|'||up||'|'||down AS line FROM guest_vote_pairs WHERE left_entry_id=$l", ("$l", e[0])).Single().Text("line")));
        Check.True(rig.Store.Accuracy("guest:sam") is { Closed: 2, Matched: 2, Share: 1.0 }, "sam: +1 on the merged pair, -1 on the rejected one");
        Check.True(rig.Store.Accuracy("guest:kim") is { Closed: 2, Matched: 1, Share: 0.5 }, "kim: -1 on the merged pair did not match");
        Check.True(rig.Store.Accuracy("guest:lee") is { Closed: 0, Share: null }, "lee's only vote is on an open pair");
        var best = rig.Store.Voters("accuracy-desc", 50, 0);
        Check.Equal("sam:3:2:2:1,kim:2:2:1:0.5,lee:1:0:0:", Join(best, voter => $"{voter["name"]}:{voter["votes"]}:{voter["closed"]}:{voter["matched"]}:{voter["accuracy"]}"));
        Check.Equal("kim,sam,lee", Join(rig.Store.Voters("accuracy-asc", 50, 0), voter => voter["name"]!.GetValue<string>()));
        Check.Equal("sam,kim,lee", Join(rig.Store.Voters("votes", 50, 0), voter => voter["name"]!.GetValue<string>()));
        Check.True(Join(rig.Store.Voters("votes", 1, 1), voter => voter["name"]!.GetValue<string>()) == "kim" && rig.Store.Voters("votes", 1, 1)["has_more"]!.GetValue<bool>(), "paged");
        Check.True(Throws<ArgumentException>(() => rig.Store.Voters("name", 50, 0)) is not null, "an unknown sort is refused");
        // A rejected pair takes no vote, from anybody, and no new row; guests see it as rejected.
        var rows = rig.Count("SELECT COUNT(*) FROM guest_vote_pairs") + rig.Count("SELECT COUNT(*) FROM guest_votes");
        Check.Equal(GuestVotes.Rejected, rig.Vote("lee", e[2], e[3], 1).Status);
        Check.Equal(GuestVotes.Rejected, rig.Vote("sam", e[2], e[3], 0).Status);
        Check.Equal(rows, rig.Count("SELECT COUNT(*) FROM guest_vote_pairs") + rig.Count("SELECT COUNT(*) FROM guest_votes"));
        var rejected = rig.Store.GuestList("guest:lee", rig.Pairs, "rejected", "similarity", false, 50, 0);
        Check.True(rejected["items"]!.AsArray().Count == 1 && rejected["items"]![0]!["status"]!.GetValue<string>() == "rejected" && !rejected["items"]![0]!["can_vote"]!.GetValue<bool>()
            && rejected["items"]![0]!["left"]!["id"]!.GetValue<long>() == e[2], rejected.ToJsonString());
        Check.Equal("rejected", rig.Store.GuestPair("guest:lee", e[3], e[2], null)!["status"]!.GetValue<string>());
        // The open list no longer has it, although the (older) duplicates list still names it. (The merged pair left the
        // duplicates list with its merge.)
        rig.Listed.Remove((e[0], e[1]));
        var open = rig.Store.GuestList("guest:sam", rig.Pairs, "open", "similarity", false, 50, 0);
        Check.Equal(e[4].ToString(CultureInfo.InvariantCulture), Join(open, item => item["left"]!["id"]!.GetValue<long>()));
        // "Mine" keeps the closed ones, with whether the vote matched.
        var mine = rig.Store.GuestList("guest:kim", rig.Pairs, "mine", "similarity", false, 50, 0);
        Check.Equal("rejected:true,merged:false", Join(mine, item => item["status"] + ":" + item["matched"]));
        Check.True(mine["my_accuracy"]!["closed"]!.GetValue<long>() == 2 && mine["my_accuracy"]!["share"]!.GetValue<double>() == 0.5, mine["my_accuracy"]!.ToJsonString());
    }

    private static void VoteLists()
    {
        using var rig = new VoteRig(8);
        var e = rig.Entries;
        rig.Options = GuestVoteOptions.Default with { NotifyScore = 2, DifferentScore = 2 };
        rig.List(e[0], e[1]); rig.List(e[2], e[3]); rig.List(e[4], e[5]);
        // Told once, at the vote that first brings the score there; never again for that pair.
        Check.True(!rig.Vote("sam", e[0], e[1], 1).Passed, "score 1 of 2");
        Check.True(rig.Vote("kim", e[0], e[1], 1).Passed, "score 2: admins are told");
        Check.True(!rig.Vote("lee", e[0], e[1], 1).Passed && !rig.Vote("lee", e[0], e[1], 0).Passed && !rig.Vote("lee", e[0], e[1], 1).Passed, "not again, also not when it falls and rises");
        rig.Vote("lee", e[0], e[1], 0);
        rig.Vote("sam", e[2], e[3], -1); rig.Vote("kim", e[2], e[3], -1);
        var suggested = rig.Store.Suggest([rig.Store.Prepare(e[6], e[7], null, suggested: true)], new GuestVoter("guest:lee", "lee"), CancellationToken.None);
        Check.True(suggested.Single() is { Status: GuestVotes.Voted, Created: true, Score: 1 }, "a suggested pair");

        // The admins' list: by score, both ways, with who voted.
        var high = rig.Store.AdminList("open", "score-desc", 50, 0);
        Check.Equal("2,1,-2", Join(high, item => item["score"]!.GetValue<long>()));
        Check.Equal("-2,1,2", Join(rig.Store.AdminList("open", "score-asc", 50, 0), item => item["score"]!.GetValue<long>()));
        Check.Equal("true:false,false:false,false:true", Join(high, item => item["passed"] + ":" + item["probably_different"]));
        Check.Equal("sam+kim,lee,sam+kim", Join(high, item => string.Join('+', item["voters"]!.AsArray().Select(voter => voter!["name"]!.GetValue<string>()))));
        Check.True(high["items"]![1]!["suggested_by"]!["identity"]!.GetValue<string>() == "guest:lee" && high["items"]![0]!["suggested_by"] is null && high["items"]![0]!["target"]!.GetValue<string>() == "ok", high.ToJsonString());
        // Paged and bounded.
        var page = rig.Store.AdminList("open", "score-desc", 1, 1);
        Check.True(Join(page, item => item["score"]!.GetValue<long>()) == "1" && page["has_more"]!.GetValue<bool>() && page["total"]!.GetValue<long>() == 3, page.ToJsonString());
        Check.True(rig.Store.AdminList("open", "score-desc", 100_000, 0)["limit"]!.GetValue<int>() == GuestVotes.MaxPage && !rig.Store.AdminList("open", "recent", 50, 2)["has_more"]!.GetValue<bool>(), "at most 100 a page");
        Check.True(Throws<ArgumentException>(() => rig.Store.AdminList("open", "name", 50, 0)) is not null && Throws<ArgumentException>(() => rig.Store.AdminList("all", "recent", 50, 0)) is not null, "unknown sort and state are refused");

        // The guests' list: the pairs of the duplicates list and the suggested ones, by score both ways, with the own vote only.
        var sam = rig.Store.GuestList("guest:sam", rig.Pairs, "open", "score-desc", false, 50, 0);
        Check.Equal("2:1,1:0,0:0,-2:-1", Join(sam, item => item["score"] + ":" + item["my_vote"]));
        Check.Equal("-2,0,1,2", Join(rig.Store.GuestList("guest:sam", rig.Pairs, "open", "score-asc", false, 50, 0), item => item["score"]!.GetValue<long>()));
        Check.Equal("False,True,False,False", Join(sam, item => item["suggested"]!.GetValue<bool>()));
        var text = sam.ToJsonString();
        Check.True(!text.Contains("kim", StringComparison.Ordinal) && !text.Contains("lee", StringComparison.Ordinal) && !text.Contains("guest:", StringComparison.Ordinal) && !text.Contains("voter", StringComparison.Ordinal)
            && !text.Contains("suggested_by", StringComparison.Ordinal) && !text.Contains("closed_by", StringComparison.Ordinal), "a guest's list names nobody: " + text);
        Check.Equal("author,cover_url,id,sources,title", string.Join(',', sam["items"]![0]!["left"]!.AsObject().Select(pair => pair.Key).Order(StringComparer.Ordinal)));
        Check.Equal("can_vote,left,matched,my_vote,right,score,similarity,status,suggested,votes", string.Join(',', sam["items"]![0]!.AsObject().Select(pair => pair.Key).Order(StringComparer.Ordinal)));
        // Quick review: what this guest has not voted on yet, one at a time.
        var todo = rig.Store.GuestList("guest:sam", rig.Pairs, "open", "score-desc", true, 1, 0);
        Check.True(todo["items"]!.AsArray().Count == 1 && todo["total"]!.GetValue<long>() == 2 && todo["has_more"]!.GetValue<bool>() && todo["items"]![0]!["my_vote"]!.GetValue<int>() == 0, todo.ToJsonString());
        var last = rig.Store.GuestList("guest:sam", rig.Pairs, "open", "score-desc", false, 3, 3);
        Check.True(last["items"]!.AsArray().Count == 1 && !last["has_more"]!.GetValue<bool>() && last["total"]!.GetValue<long>() == 4, last.ToJsonString());
        Check.Equal(GuestVotes.MaxPage, rig.Store.GuestList(null, rig.Pairs, "open", "similarity", false, 100_000, 0)["limit"]!.GetValue<int>());
        Check.True(Throws<ArgumentException>(() => rig.Store.GuestList("guest:sam", rig.Pairs, "open", "name", false, 50, 0)) is not null, "an unknown sort is refused");
        // The number of open pairs is bounded: past it a new pair is refused, an existing one still takes votes.
        Check.Equal(5000, GuestVotes.MaxOpenPairs);
    }

    private static void VoteSuggestAndReconcile()
    {
        using var rig = new VoteRig(10);
        var e = rig.Entries;
        var sam = new GuestVoter("guest:sam", "sam");
        IReadOnlyList<GuestVoteDraft> Among(params long[] ids) => ids.SelectMany((left, index) => ids.Skip(index + 1).Select(right => rig.Store.Prepare(left, right, null, suggested: true))).ToArray();
        var before = Library(rig.Database);
        // Three picks are three pairs, each with the guest's +1. Nothing is merged.
        var three = rig.Store.Suggest(Among(e[0], e[1], e[2]), sam, CancellationToken.None);
        Check.True(three.Count == 3 && three.All(receipt => receipt is { Status: GuestVotes.Voted, Created: true, Vote: 1, Score: 1 }), "three pairs: " + string.Join(';', three));
        Check.True(rig.Count("SELECT COUNT(*) FROM guest_vote_pairs WHERE origin='suggested' AND created_by='guest:sam'") == 3 && rig.Count("SELECT COUNT(*) FROM guest_votes WHERE vote=1") == 3, "stored with the +1");
        Check.Equal(before, Library(rig.Database));
        // A rejected pair is answered as rejected and stays rejected; a pair that is there gets the +1 and is not new.
        rig.Database.Write(DatabaseFile.Catalog, catalog => catalog.Execute("INSERT INTO duplicate_reviews(left_entry_id,right_entry_id,decision,reviewed_at) VALUES($l,$r,'not_duplicate','2026-01-01')", ("$l", e[3]), ("$r", e[4])));
        var mixed = rig.Store.Suggest([.. Among(e[3], e[4]), .. Among(e[0], e[1])], new GuestVoter("guest:kim", "kim"), CancellationToken.None);
        Check.True(mixed[0].Status == GuestVotes.Rejected && mixed[1] is { Status: GuestVotes.Voted, Created: false, Score: 2 } && rig.Count("SELECT COUNT(*) FROM guest_vote_pairs") == 3, "rejected, and joined: " + string.Join(';', mixed));
        // 30 new suggested pairs per identity in 24 hours.
        var many = rig.Store.Suggest(Among(e), new GuestVoter("guest:lee", "lee"), CancellationToken.None); // 45 pairs: 3 exist, 1 is rejected, 41 would be new
        Check.Equal(GuestVotes.MaxSuggestionsPerDay, many.Count(receipt => receipt is { Status: GuestVotes.Voted, Created: true }));
        Check.True(many.Count(receipt => receipt.Status == GuestVotes.Limit) == 11 && many.Count(receipt => receipt.Status == GuestVotes.Rejected) == 1 && many.Count(receipt => receipt is { Status: GuestVotes.Voted, Created: false }) == 3, "the rest is over the daily bound");
        rig.Now += 86_401;
        Check.True(rig.Store.Suggest(Among(e), new GuestVoter("guest:lee", "lee"), CancellationToken.None).Count(receipt => receipt.Created) == 11, "a day later");

        // Entry 1 was merged into entry 0 on another page (or automatically): the pair (0,1) closes as merged, and the
        // pair (1,2) is now the pair (0,2), which exists: the two become one, one vote per voter.
        rig.Database.Write(DatabaseFile.Catalog, catalog =>
        {
            catalog.Execute("INSERT INTO entry_aliases(old_entry_id,canonical_entry_id,merged_at) VALUES($old,$new,'2026-01-02')", ("$old", e[1]), ("$new", e[0]));
            catalog.Execute("DELETE FROM source_matches WHERE entry_id=$old", ("$old", e[1]));
            return catalog.Execute("DELETE FROM entries WHERE id=$old", ("$old", e[1]));
        });
        var pairs = rig.Count("SELECT COUNT(*) FROM guest_vote_pairs WHERE status='open'");
        rig.Store.Reconcile(force: true);
        Check.Equal("merged||duplicate|3|0", rig.Database.Read(DatabaseFile.Catalog, catalog => catalog.Query("SELECT status||'|'||closed_by||'|'||decision||'|'||up||'|'||down AS line FROM guest_vote_pairs WHERE left_entry_id=$l AND right_entry_id=$r", ("$l", e[0]), ("$r", e[1])).Single().Text("line")));
        Check.Equal(0L, rig.Count("SELECT COUNT(*) FROM guest_vote_pairs WHERE status='open' AND (left_entry_id=" + e[1] + " OR right_entry_id=" + e[1] + ")"));
        Check.True(rig.Count("SELECT COUNT(*) FROM guest_vote_pairs WHERE status='open'") < pairs - 1 && rig.Count("SELECT up FROM guest_vote_pairs WHERE status='open' AND left_entry_id=" + e[0] + " AND right_entry_id=" + e[2]) == 2, "(1,2) was folded into (0,2): sam and lee, once each");
        Check.True(rig.Store.Accuracy("guest:sam") is { Closed: 1, Matched: 1 }, "the pair that was merged elsewhere counts as decided");

        // Entry 2 is gone: its pairs are kept (never deleted), hidden from guests, and shown to admins as gone.
        rig.Database.Write(DatabaseFile.Catalog, catalog => { catalog.Execute("DELETE FROM source_matches WHERE entry_id=$id", ("$id", e[2])); return catalog.Execute("DELETE FROM entries WHERE id=$id", ("$id", e[2])); });
        var open = rig.Count("SELECT COUNT(*) FROM guest_vote_pairs WHERE status='open'");
        rig.Store.Reconcile(force: true);
        Check.Equal(open, rig.Count("SELECT COUNT(*) FROM guest_vote_pairs WHERE status='open'"));
        var admins = rig.Store.AdminList("open", "score-desc", 100, 0);
        Check.True(admins["items"]!.AsArray().Any(item => item!["target"]!.GetValue<string>() == "gone" && item["right"]!["id"]!.GetValue<long>() == e[2] && item["right"]!["title"]!.GetValue<string>() == "Title 2"), "gone, with the title it had");
        var guests = rig.Store.GuestList("guest:sam", [], "open", "score-desc", false, 100, 0);
        Check.True(guests["items"]!.AsArray().All(item => item!["left"]!["id"]!.GetValue<long>() != e[2] && item["right"]!["id"]!.GetValue<long>() != e[2]), "a guest is not shown a pair with a missing entry");
        // A reset rebuilt the catalogue: the same source record is on a new entry id, and the pair is attached to it again.
        var rebuilt = ReportEntry(rig.Database, "Title 2", ("1001", 502));
        rig.Store.Reconcile(force: true);
        Check.True(rig.Count("SELECT COUNT(*) FROM guest_vote_pairs WHERE status='open' AND (left_entry_id=" + e[2] + " OR right_entry_id=" + e[2] + ")") == 0
            && rig.Count("SELECT COUNT(*) FROM guest_vote_pairs WHERE status='open' AND left_entry_id=" + e[0] + " AND right_entry_id=" + rebuilt) == 1, "attached again by its source records");
        Check.True(rig.Store.AdminList("open", "score-desc", 100, 0)["items"]!.AsArray().All(item => item!["target"]!.GetValue<string>() == "ok"), "nothing is gone any more");

        // Votes travel in a backup (they are in catalog.sqlite) and stay through both resets.
        using var temp = new Sandbox();
        var config = Directory.CreateDirectory(Path.Combine(temp.Path, "config")).FullName;
        var store = new AutoSourcarr.Core.Backup.InstanceBackupStore(Path.Combine(temp.Path, "data"), config, rig.Database, "0.6.2-test");
        var summary = store.Create("manual", "test");
        var copy = Path.Combine(temp.Path, "catalog-from-backup.sqlite");
        using (var zip = System.IO.Compression.ZipFile.OpenRead(store.FilePath(summary.Id)))
        using (var source = zip.GetEntry("databases/catalog.sqlite")!.Open())
        using (var target = File.Create(copy)) source.CopyTo(target);
        using (var connection = new Microsoft.Data.Sqlite.SqliteConnection(new Microsoft.Data.Sqlite.SqliteConnectionStringBuilder { DataSource = copy, Mode = Microsoft.Data.Sqlite.SqliteOpenMode.ReadOnly, Pooling = false }.ToString()))
        {
            connection.Open();
            using var command = connection.CreateCommand();
            command.CommandText = "SELECT COUNT(*) FROM guest_votes v JOIN guest_vote_pairs p ON p.id=v.pair_id WHERE v.voter_key='guest:sam'";
            Check.Equal(rig.Count("SELECT COUNT(*) FROM guest_votes WHERE voter_key='guest:sam'"), Convert.ToInt64(command.ExecuteScalar(), CultureInfo.InvariantCulture));
        }
        foreach (var table in new[] { GuestVotes.PairTable, GuestVotes.VoteTable, GuestLiveSearch.Table })
            Check.True(!AutoSourcarr.Core.Catalogue.Maintenance.CatalogueMaintenance.ResetCatalogTables.Contains(table) && !AutoSourcarr.Core.Catalogue.Maintenance.CatalogueMaintenance.FullResetCatalogTables.Contains(table), table + " stays through a reset");
        Check.True(AutoSourcarr.Core.Catalogue.Maintenance.CatalogueMaintenance.NormalResetSummary.Contains("Guest votes on duplicate pairs stay", StringComparison.Ordinal), "the reset's own text says so");
    }

    // ---- the live search --------------------------------------------------------------------------------------------------

    private static async Task<JsonObject> Settled(GuestLiveSearch search, string id)
    {
        for (var round = 0; round < 400; round++)
        {
            if (search.Peek(id) is { } known && known["status"]!.GetValue<string>() != GuestLiveSearch.Searching) return known;
            await Task.Delay(25);
        }
        throw new TimeoutException("The search job did not finish.");
    }

    /// <summary>A source that answers by title: "slow" never answers, "deferred" is deferred locally, "empty" finds nothing.</summary>
    private static Func<string, string, CancellationToken, Task<JsonObject>> FakeSource(List<string> calls) => async (source, title, token) =>
    {
        lock (calls) calls.Add(title);
        if (title.StartsWith("slow", StringComparison.Ordinal)) await Task.Delay(Timeout.Infinite, token);
        if (title.StartsWith("deferred", StringComparison.Ordinal)) throw new SourceWorkDeferredException("The source host is busy");
        if (title.StartsWith("empty", StringComparison.Ordinal)) return new JsonObject { ["mangas"] = new JsonArray(), ["hasNextPage"] = false };
        return new JsonObject
        {
            ["mangas"] = new JsonArray(
                new JsonObject { ["id"] = 500, ["title"] = "Title 0 at the source", ["author"] = "An Author", ["thumbnailUrl"] = "https://source.example/cover.jpg", ["url"] = "/manga/500", ["description"] = "a long text" },
                new JsonObject { ["id"] = 990_001, ["title"] = "Not in the catalogue", ["thumbnailUrl"] = "https://source.example/other.jpg" }),
            ["hasNextPage"] = false,
        };
    };

    private static async Task LiveSearchJob()
    {
        using var rig = new VoteRig(2);
        await using var queue = new JobQueue(new TaskRegistry(), options: new JobQueueOptions { Workers = 1 });
        var calls = new List<string>();
        var order = new List<string>();
        var search = new GuestLiveSearch(rig.Database, () => DateTimeOffset.FromUnixTimeSeconds(rig.Now)) { Jobs = queue };
        var source = FakeSource(calls);
        search.Search = async (id, title, token) => { lock (order) order.Add("guest"); return await source(id, title, token); };
        Check.True(GuestLiveSearch.Job.Priority == JobPriority.Low && Enum.GetValues<JobPriority>().Max() == JobPriority.Low && GuestLiveSearch.Job.RunLimit == 1, "the lowest priority there is, one at a time");
        Check.True(search.SourceName("1001") == "Source 1001" && search.SourceName("nope") is null, "a source that can be searched");

        // The one worker is busy. Queued behind it: background work, then the guest's search, then an admin's task.
        using var release = new ManualResetEventSlim();
        var busy = queue.Enqueue(new JobType("test-blocker", "Blocker"), "", _ => { release.Wait(TimeSpan.FromSeconds(30)); return Task.CompletedTask; });
        var background = queue.Enqueue(new JobType("test-background", "Background", JobPriority.Low), "", _ => { lock (order) order.Add("background"); return Task.CompletedTask; });
        var id = GuestLiveSearch.Id("1001", "Title 0");
        Check.True(search.Peek(id) is null && search.Reserve(id, "1001", "Source 1001", "Title 0"), "not known yet: taken");
        var charge = search.Charge("guest:sam", "sam", "1001", "Title 0", limit: 3, days: 7, requestsUsed: 1, CancellationToken.None);
        Check.True(charge > 0 && search.Used("guest:sam", rig.Now - 7 * 86400) == 1, "counted");
        Check.True(search.Start(id, charge, admin: false), "queued");
        Check.Equal(GuestLiveSearch.Searching, search.Peek(id)!["status"]!.GetValue<string>());
        // Somebody else asking for the same title on the same source joins it: no second search.
        Check.True(!search.Reserve(GuestLiveSearch.Id("1001", "  title   0 "), "1001", "Source 1001", "Title 0") && GuestLiveSearch.Id("1001", "TITLE 0") == id && GuestLiveSearch.Id("1002", "Title 0") != id, "one search per source and title");
        var admin = queue.Enqueue(new JobType("test-admin", "Admin task"), "", _ => { lock (order) order.Add("admin"); return Task.CompletedTask; });
        release.Set();
        await Task.WhenAll(busy.Completion, background.Completion, admin.Completion);
        var done = await Settled(search, id);
        Check.Equal("admin,background,guest", string.Join(',', order)); // never ahead of admin work, nor of background work queued before it

        // The answer: what a guest may see, with the entry when the title is in the catalogue.
        var results = done["results"]!.AsArray();
        Check.True(done["status"]!.GetValue<string>() == GuestLiveSearch.Done && done["found"]!.GetValue<int>() == 2 && results[0]!["in_catalogue"]!.GetValue<bool>() && results[0]!["entry_id"]!.GetValue<long>() == rig.Entries[0]
            && results[0]!["entry_title"]!.GetValue<string>() == "Title 0" && !results[1]!["in_catalogue"]!.GetValue<bool>() && results[1]!["entry_id"] is null, done.ToJsonString());
        Check.Equal("artist,author,entry_id,entry_title,in_catalogue,source_id,source_manga_id,title", string.Join(',', results[0]!.AsObject().Select(pair => pair.Key).Order(StringComparer.Ordinal)));
        Check.True(!done.ToJsonString().Contains("source.example", StringComparison.Ordinal) && !done.ToJsonString().Contains("/manga/500", StringComparison.Ordinal) && !done.ToJsonString().Contains("a long text", StringComparison.Ordinal), "no address of the source");
        // Kept and shared: asked again, it is known and nothing is searched.
        Check.True(!search.Reserve(id, "1001", "Source 1001", "Title 0") && calls.Count == 1 && search.Used("guest:sam", 0) == 1, "from the kept answer");
        rig.Now += (long)search.KeepFor.TotalSeconds + 1;
        Check.True(search.Peek(id) is null, "kept for six hours, not for ever");

        // The limit: requests and searches together. The third of 3 is refused in the write that would count it.
        Check.True(search.Charge("guest:sam", "sam", "1001", "Another", 3, 7, requestsUsed: 1, CancellationToken.None) > 0, "the second search: 1 request + 2 searches = 3");
        Check.Equal(0L, search.Charge("guest:sam", "sam", "1001", "A third", 3, 7, requestsUsed: 1, CancellationToken.None));
        Check.True(search.Charge("guest:sam", "sam", "1001", "No limit", 0, 7, requestsUsed: 500, CancellationToken.None) > 0 && search.Charge("guest:kim", "kim", "1001", "Kim's", 3, 7, 0, CancellationToken.None) > 0, "0 is no limit; another guest has their own count");
        var used = search.Used("guest:sam", 0);

        // A search that timed out here: unavailable, never "nothing found", not kept, and what it cost is given back.
        search.Timeout = TimeSpan.FromMilliseconds(150);
        foreach (var title in new[] { "slow title", "deferred title" })
        {
            var failing = GuestLiveSearch.Id("1001", title);
            Check.True(search.Reserve(failing, "1001", "Source 1001", title), title);
            var cost = search.Charge("guest:sam", "sam", "1001", title, 0, 7, 0, CancellationToken.None);
            Check.Equal(used + 1, search.Used("guest:sam", 0));
            Check.True(search.Start(failing, cost, admin: false), title);
            var failed = await Settled(search, failing);
            Check.True(failed["status"]!.GetValue<string>() == GuestLiveSearch.Unavailable && failed["results"] is null && failed["found"] is null && failed["retry_after_seconds"]!.GetValue<long>() > 0, title + ": " + failed.ToJsonString());
            Check.Equal(used, search.Used("guest:sam", 0)); // given back
            Check.True(!search.Reserve(failing, "1001", "Source 1001", title), "not hammered: asked again only after a minute");
            rig.Now += (long)search.RetryAfter.TotalSeconds + 1;
            Check.True(search.Peek(failing) is null && search.Reserve(failing, "1001", "Source 1001", title), title + " is forgotten, not remembered as missing");
            search.Release(failing);
        }
        // A source that answered with nothing is an answer: found 0, kept.
        search.Timeout = TimeSpan.FromSeconds(30);
        var empty = GuestLiveSearch.Id("1001", "empty title");
        Check.True(search.Reserve(empty, "1001", "Source 1001", "empty title") && search.Start(empty, 0, admin: true), "an admin's search");
        var nothing = await Settled(search, empty);
        Check.True(nothing["status"]!.GetValue<string>() == GuestLiveSearch.Done && nothing["found"]!.GetValue<int>() == 0, nothing.ToJsonString());
        // Without a queue or a source there is no search, and nothing is counted.
        var off = new GuestLiveSearch(rig.Database);
        Check.True(!off.Available && off.Reserve(empty, "1001", "Source 1001", "empty title") && !off.Start(empty, 0, admin: false) && off.Peek(empty) is null, "not available: given back");
    }

    // ---- the routes -----------------------------------------------------------------------------------------------------

    private static JsonArray Snapshot(params (long Left, long Right, double Score)[] pairs) => new(pairs.Select(pair => (JsonNode)new JsonObject
    {
        ["group_id"] = pair.Left + "-" + pair.Right, ["entry_ids"] = new JsonArray(pair.Left, pair.Right),
        ["pairs"] = new JsonArray(new JsonObject { ["left_id"] = pair.Left, ["right_id"] = pair.Right, ["title_score"] = pair.Score, ["merge_score"] = pair.Score, ["eligible"] = false }),
    }).ToArray());

    private static async Task VoteRoutes()
    {
        using var temp = new Sandbox();
        await using var app = await Start(temp.Path, Settings(temp.Path) with { GuestAccess = "invite", GuestVoteNotifyScore = 2 });
        var database = app.Runtime.Database;
        var accounts = app.Runtime.Access!.Accounts;
        var votes = app.Runtime.VotesForTests!;
        var a = ReportEntry(database, "Solo Story", ("1001", 501));
        var b = ReportEntry(database, "Solo Story (Colour)", ("1002", 502));
        var c = ReportEntry(database, "Other Story", ("1001", 601));
        var d = ReportEntry(database, "Other Story Deluxe", ("1002", 602));
        var e = ReportEntry(database, "Third Story", ("1001", 701));
        votes.Groups = () => Snapshot((a, b, 0.97), (c, d, 0.91));
        votes.ListChanged();
        var owner = accounts.CreateOwner("owner", "owner-password");
        var gina = accounts.CreateUser("gina", "guest-password", Role.Guest);
        var (samToken, samInvite, _) = await Join(app, "Sam");
        var (kimToken, kimInvite, _) = await Join(app, "Kim");
        var (_, readerKey) = accounts.CreateKey("Phone", "reader", Role.Reader);
        var (_, scriptKey) = accounts.CreateKey("Viewer", "script", Role.Guest);
        using var sam = app.Client(Site(GuestCookie(samToken)));
        using var kim = app.Client(Site(GuestCookie(kimToken)));
        using var guestAccount = app.Client(Site(("Cookie", AccessControlMiddleware.SessionCookie + "=" + accounts.IssueSession(gina.Id))));
        using var admin = app.Client(Site(("Cookie", AccessControlMiddleware.SessionCookie + "=" + accounts.IssueSession(owner.Id))));
        var raised = new List<string>();
        var notify = votes.Passed;
        votes.Passed = receipt => { raised.Add(ApplicationRuntime.VoteNotice(receipt)); notify?.Invoke(receipt); };
        JsonObject Pair(long left, long right, int vote) => new() { ["left_entry_id"] = left, ["right_entry_id"] = right, ["vote"] = vote };
        const string Vote = "/api/v1/guest/duplicates/vote";
        long Rows() => ReportScalar(database, DatabaseFile.Catalog, "SELECT COUNT(*) FROM guest_votes");
        var before = Library(database);
        var grouping = app.Runtime.NotificationHubForTests!.Status()["grouping"]!.GetValue<int>();

        // The duplicates list, as a guest reads it.
        var list = (await sam.GetFromJsonAsync<JsonObject>("/api/v1/guest/duplicates"))!;
        Check.True(list["items"]!.AsArray().Count == 2 && list["voting"]!.GetValue<bool>() && list["list_ready"]!.GetValue<bool>() && list["items"]![0]!["left"]!["title"]!.GetValue<string>() == "Solo Story"
            && list["items"]![0]!["similarity"]!.GetValue<double>() == 0.97 && list["items"]![0]!["left"]!["sources"]![0]!.GetValue<string>() == "Source 1001", list.ToJsonString());

        // Three guests (two devices and a guest account) vote on one pair; one of them changes their mind.
        var first = await Send(sam, Vote, Pair(b, a, 1));
        Check.True(first.Status == HttpStatusCode.OK && first.Body["my_vote"]!.GetValue<int>() == 1 && first.Body["score"]!.GetValue<long>() == 1 && first.Body["left_entry_id"]!.GetValue<long>() == a, first.Body.ToJsonString());
        Check.Equal("left_entry_id,my_vote,right_entry_id,score,status,votes", string.Join(',', first.Body.Select(pair => pair.Key).Order(StringComparer.Ordinal))); // nothing about who voted
        Check.Equal(-1, (await Send(kim, Vote, Pair(a, b, -1))).Body["my_vote"]!.GetValue<int>());
        Check.Equal(1L, (await Send(guestAccount, Vote, Pair(a, b, 1))).Body["score"]!.GetValue<long>());
        var changed = await Send(sam, Vote, Pair(a, b, -1));
        Check.True(changed.Body["score"]!.GetValue<long>() == -1 && changed.Body["votes"]!.GetValue<long>() == 3 && Rows() == 3, "one changeable vote per identity: " + changed.Body.ToJsonString());
        var taken = await Send(sam, Vote, Pair(a, b, 0));
        Check.True(taken.Body["my_vote"]!.GetValue<int>() == 0 && taken.Body["score"]!.GetValue<long>() == 0 && Rows() == 2, "taken back: " + taken.Body.ToJsonString());
        await Send(sam, Vote, Pair(a, b, -1));
        // A vote never merges and never writes a review or a decision: the library is what it was.
        Check.Equal(before, Library(database));
        Check.Equal(0, raised.Count);

        // What a guest reads: the tally and the own vote; never another voter.
        var kimList = (await kim.GetFromJsonAsync<JsonObject>("/api/v1/guest/duplicates?sort=score-asc"))!;
        var kimText = kimList.ToJsonString();
        Check.True(kimList["items"]![0]!["my_vote"]!.GetValue<int>() == -1 && kimList["items"]![0]!["score"]!.GetValue<long>() == -1 && kimList["items"]![0]!["votes"]!.GetValue<long>() == 3, kimText);
        Check.True(!kimText.Contains("Sam", StringComparison.Ordinal) && !kimText.Contains("gina", StringComparison.Ordinal) && !kimText.Contains(samInvite, StringComparison.Ordinal) && !kimText.Contains("guest:", StringComparison.Ordinal)
            && !kimText.Contains("account:", StringComparison.Ordinal) && !kimText.Contains("voter", StringComparison.Ordinal), "no other voter: " + kimText);
        Check.Equal(1, (await kim.GetFromJsonAsync<JsonObject>("/api/v1/guest/duplicates?unvoted=true&limit=1"))!["items"]!.AsArray().Count); // quick review: the next pair
        Check.Equal(1, (await kim.GetFromJsonAsync<JsonObject>("/api/v1/guest/duplicates?state=mine"))!["items"]!.AsArray().Count);
        // The identity is never taken from the request.
        Check.Equal(-1, (await kim.GetFromJsonAsync<JsonObject>("/api/v1/guest/duplicates?identity=account:" + gina.Id + "&sort=score-asc"))!["items"]![0]!["my_vote"]!.GetValue<int>());
        Check.Equal(HttpStatusCode.BadRequest, (await kim.GetAsync("/api/v1/guest/duplicates?sort=name")).StatusCode);
        Check.Equal(HttpStatusCode.BadRequest, (await kim.GetAsync("/api/v1/guest/duplicates?state=all")).StatusCode);
        Check.Equal(HttpStatusCode.UnprocessableEntity, (await kim.GetAsync("/api/v1/guest/duplicates?limit=101")).StatusCode); // at most 100 a page

        // The admins' list: by score both ways, with who voted and the review's evidence for the pair.
        await Send(guestAccount, Vote, Pair(c, d, 1));
        var tally = (await admin.GetFromJsonAsync<JsonObject>("/api/v1/duplicates/votes?sort=score-asc"))!;
        Check.Equal("-1,1", Join(tally, item => item["score"]!.GetValue<long>()));
        Check.Equal("1,-1", Join((await admin.GetFromJsonAsync<JsonObject>("/api/v1/duplicates/votes"))!, item => item["score"]!.GetValue<long>()));
        Check.Equal($"guest:{samInvite}:-1,guest:{kimInvite}:-1,account:{gina.Id}:1", string.Join(',', tally["items"]![0]!["voters"]!.AsArray().OrderBy(voter => Array.IndexOf(["Sam", "Kim", "gina"], voter!["name"]!.GetValue<string>()))
            .Select(voter => voter!["identity"] + ":" + voter["vote"])));
        Check.True(tally["items"]![0]!["evidence"]!["title_score"]!.GetValue<double>() == 0.97 && tally["notify_score"]!.GetValue<int>() == 2, tally.ToJsonString());
        Check.Equal(HttpStatusCode.BadRequest, (await admin.GetAsync("/api/v1/duplicates/votes?sort=name")).StatusCode);

        // Who may not: an admin (they decide), a reader key, a script key, nobody; a guest reaches no admin route.
        Check.Equal(HttpStatusCode.Forbidden, (await Send(admin, Vote, Pair(c, d, 1))).Status);
        Check.Equal(HttpStatusCode.OK, (await admin.GetAsync("/api/v1/guest/duplicates")).StatusCode); // an admin may look at the guests' list; it has no votes of theirs
        foreach (var key in new[] { readerKey, scriptKey })
        {
            using var keyed = app.Client(Site(("X-Api-Key", key)));
            Check.Equal(HttpStatusCode.Forbidden, (await Send(keyed, Vote, Pair(c, d, 1))).Status);
            Check.Equal(HttpStatusCode.Forbidden, (await keyed.GetAsync("/api/v1/guest/duplicates")).StatusCode);
            Check.Equal(HttpStatusCode.Forbidden, (await keyed.GetAsync("/api/v1/duplicates/votes")).StatusCode);
        }
        using (var anonymous = app.Client(Site()))
        {
            Check.Equal(HttpStatusCode.Unauthorized, (await Send(anonymous, Vote, Pair(c, d, 1))).Status);
            Check.Equal(HttpStatusCode.Unauthorized, (await anonymous.GetAsync("/api/v1/guest/duplicates")).StatusCode);
        }
        using (var crossSite = app.Client(("Sec-Fetch-Site", "cross-site"), GuestCookie(samToken)))
            Check.Equal(HttpStatusCode.Forbidden, (await Send(crossSite, Vote, Pair(c, d, 1))).Status);
        foreach (var guest in new[] { sam, guestAccount })
        {
            Check.Equal(HttpStatusCode.Forbidden, (await guest.GetAsync("/api/v1/duplicates/votes")).StatusCode);
            Check.Equal(HttpStatusCode.Forbidden, (await guest.GetAsync("/api/v1/duplicates/votes/voters")).StatusCode);
            // The decision itself is not a guest's: a vote is the only thing a guest can do to a pair.
            Check.Equal(HttpStatusCode.Forbidden, (await Send(guest, "/api/v1/duplicates/review", new() { ["left_entry_id"] = a, ["right_entry_id"] = b, ["decision"] = "duplicate" })).Status);
        }
        Check.True(AccessPolicy.GuestWrites.Contains(AccessPolicy.GuestVotePath) && AccessPolicy.GuestWrites.Contains(AccessPolicy.GuestSuggestPath) && AccessPolicy.GuestWrites.Contains(AccessPolicy.GuestLiveSearchPath), "the three writes are named in the policy");
        Check.True(AccessPolicy.Required("POST", Vote) == AccessLevel.Guest && AccessPolicy.Required("PUT", Vote) == AccessLevel.Admin && AccessPolicy.Required("DELETE", Vote) == AccessLevel.Admin
            && AccessPolicy.Required("POST", Vote + "/1") == AccessLevel.Admin && AccessPolicy.Required("GET", "/api/v1/duplicates/votes") == AccessLevel.Admin
            && AccessPolicy.Required("POST", "/api/v1/duplicates/review") == AccessLevel.Admin, "a guest's vote, nothing beside it; the decision stays an admin's");

        // What is sent is checked.
        Check.Equal(HttpStatusCode.BadRequest, (await Send(sam, Vote)).Status);
        Check.Equal(HttpStatusCode.BadRequest, (await Send(sam, Vote, Pair(a, a, 1))).Status);
        Check.Equal(HttpStatusCode.BadRequest, (await Send(sam, Vote, Pair(a, b, 2))).Status);
        Check.Equal(HttpStatusCode.BadRequest, (await Send(sam, Vote, new() { ["left_entry_id"] = "abc", ["right_entry_id"] = b, ["vote"] = 1 })).Status);
        Check.Equal(HttpStatusCode.NotFound, (await Send(sam, Vote, Pair(a, 424242, 1))).Status);
        Check.Equal(HttpStatusCode.NotFound, (await Send(sam, Vote, Pair(a, e, 1))).Status); // not on the duplicates list
        Check.Equal(HttpStatusCode.RequestEntityTooLarge, (await Send(sam, Vote, new() { ["left_entry_id"] = a, ["right_entry_id"] = b, ["vote"] = 1, ["note"] = new string('x', 3000) })).Status);

        // The per-minute limit, counted before anything is looked at; another guest is not affected.
        votes.VoteBurst = new(2, TimeSpan.FromMinutes(1));
        Check.Equal(HttpStatusCode.NotFound, (await Send(sam, Vote, Pair(a, 424242, 1))).Status);
        Check.Equal(HttpStatusCode.NotFound, (await Send(sam, Vote, Pair(a, 424242, 1))).Status);
        using (var limited = await sam.PostAsync(Vote, Json(Pair(a, b, 1))))
            Check.True(limited.StatusCode == HttpStatusCode.TooManyRequests && limited.Headers.RetryAfter is not null, "the third try in a minute: " + limited.StatusCode);
        Check.Equal(HttpStatusCode.OK, (await Send(kim, Vote, Pair(a, b, -1))).Status);
        votes.VoteBurst = new(1_000_000, TimeSpan.FromMinutes(1));

        // The write asks again whether the guest stands: what ends a guest between the check and the write ends the vote.
        var rows = Rows();
        votes.BeforeWrite = () => accounts.EndSessions(gina.Id); // the guest account signs out everywhere
        var held = await Send(guestAccount, Vote, Pair(a, b, -1));
        Check.True(held.Status == HttpStatusCode.Forbidden && held.Body["detail"]!.GetValue<string>() == VotesV1Endpoints.GuestGone, "a guest account that signed out meanwhile: " + held.Status);
        votes.BeforeWrite = () => accounts.RevokeGuestInvite(kimInvite); // the invite is revoked
        Check.Equal(HttpStatusCode.Forbidden, (await Send(kim, Vote, Pair(c, d, 1))).Status);
        var policy = accounts.GuestPolicy;
        votes.BeforeWrite = () => accounts.GuestPolicy = () => GuestOptions.Off; // guest access is switched off
        Check.Equal(HttpStatusCode.Forbidden, (await Send(sam, Vote, Pair(c, d, 1))).Status);
        votes.BeforeWrite = null;
        Check.True(rows == Rows() && ReportScalar(database, DatabaseFile.Catalog, "SELECT score FROM guest_vote_pairs WHERE left_entry_id=" + c) == 1, "nothing was written by the three");
        Check.Equal(HttpStatusCode.Unauthorized, (await Send(sam, Vote, Pair(c, d, 1))).Status); // while guest access is off a device token is nobody
        accounts.GuestPolicy = policy;
        // A revoked guest's vote stays in the tally (the admins still see who cast it).
        Check.True((await admin.GetStringAsync("/api/v1/duplicates/votes")).Contains("guest:" + kimInvite, StringComparison.Ordinal), "the vote of a revoked guest stays");

        // Admins are told once, when the score first reaches GUEST_VOTE_NOTIFY_SCORE (2 here).
        using var guestAgain = app.Client(Site(("Cookie", AccessControlMiddleware.SessionCookie + "=" + accounts.IssueSession(gina.Id))));
        Check.Equal(2L, (await Send(sam, Vote, Pair(c, d, 1))).Body["score"]!.GetValue<long>());
        Check.True(raised.Count == 1 && raised[0].Contains("Other Story", StringComparison.Ordinal) && raised[0].Contains("2 for, 0 against", StringComparison.Ordinal) && !raised[0].Contains("Sam", StringComparison.Ordinal), string.Join('|', raised));
        await Send(sam, Vote, Pair(c, d, 0)); await Send(sam, Vote, Pair(c, d, 1));
        Check.True(raised.Count == 1 && NotificationKinds.Find(NotificationKinds.DuplicateVotes) is { Urgent: false } && app.Runtime.NotificationHubForTests!.Status()["grouping"]!.GetValue<int>() == grouping + 1, "raised once, through the notification hub");
        Check.Equal(before, Library(database)); // still: nothing but votes

        // ---- the admin's decision: the existing review, the admin as actor, the votes in its log entry -----------------
        long Decisions() => ReportScalar(database, DatabaseFile.Catalog, "SELECT COUNT(*) FROM decision_log");
        var decisions = Decisions();
        var rejected = await Send(admin, "/api/v1/duplicates/review", new() { ["left_entry_id"] = a, ["right_entry_id"] = b, ["decision"] = "not_duplicate" });
        Check.True(rejected.Status == HttpStatusCode.OK && rejected.Body["decision"]!.GetValue<string>() == "not_duplicate", rejected.Body.ToJsonString());
        Check.Equal(decisions + 1, Decisions());
        var decision = database.Read(DatabaseFile.Catalog, catalog => catalog.Query("SELECT * FROM decision_log ORDER BY id DESC LIMIT 1").Single());
        Check.True(decision.Text("kind") == "review.duplicate" && decision.Text("actor_kind") == "user" && decision.Text("actor_name") == "owner"
            && decision.Text("reason").Contains("guest votes: 1 for, 2 against, score -1", StringComparison.Ordinal), "the review's own entry, with the admin as actor and the votes: " + decision.Text("kind") + " / " + decision.Text("actor_name") + " / " + decision.Text("reason"));
        Check.Equal("rejected|owner|not_duplicate", database.Read(DatabaseFile.Catalog, catalog => catalog.Query("SELECT status||'|'||closed_by||'|'||decision AS line FROM guest_vote_pairs WHERE left_entry_id=$l", ("$l", a)).Single().Text("line")));
        // Voting for that pair is closed, and guests see it as rejected.
        rows = Rows();
        Check.Equal(HttpStatusCode.Conflict, (await Send(sam, Vote, Pair(a, b, 1))).Status);
        Check.Equal(HttpStatusCode.Conflict, (await Send(sam, Vote, Pair(a, b, 0))).Status);
        Check.Equal(rows, Rows());
        var shown = (await sam.GetFromJsonAsync<JsonObject>("/api/v1/guest/duplicates?state=rejected"))!;
        Check.True(shown["items"]!.AsArray().Count == 1 && shown["items"]![0]!["status"]!.GetValue<string>() == "rejected" && !shown["items"]![0]!["can_vote"]!.GetValue<bool>() && !shown.ToJsonString().Contains("owner", StringComparison.Ordinal), shown.ToJsonString());
        Check.True((await sam.GetFromJsonAsync<JsonObject>("/api/v1/guest/duplicates"))!["items"]!.AsArray().All(item => item!["left"]!["id"]!.GetValue<long>() != a), "not on the open list any more, although the snapshot still has it");
        Check.Equal("rejected", (await sam.GetFromJsonAsync<JsonObject>($"/api/v1/guest/duplicates/pair?left={b}&right={a}"))!["status"]!.GetValue<string>());
        Check.Equal("open", (await sam.GetFromJsonAsync<JsonObject>($"/api/v1/guest/duplicates/pair?left={c}&right={d}"))!["status"]!.GetValue<string>());
        Check.Equal("not-listed", (await sam.GetFromJsonAsync<JsonObject>($"/api/v1/guest/duplicates/pair?left={c}&right={e}"))!["status"]!.GetValue<string>());
        Check.Equal(HttpStatusCode.NotFound, (await sam.GetAsync($"/api/v1/guest/duplicates/pair?left={c}&right=424242")).StatusCode);

        // The merge: the existing review merges, as the admin, and its log entry carries the votes.
        await Send(guestAgain, Vote, Pair(c, d, 1));
        decisions = Decisions();
        var merged = await Send(admin, "/api/v1/duplicates/review", new() { ["left_entry_id"] = c, ["right_entry_id"] = d, ["decision"] = "duplicate" });
        Check.True(merged.Status == HttpStatusCode.OK && merged.Body["merged"]!.GetValue<bool>(), merged.Body.ToJsonString());
        decision = database.Read(DatabaseFile.Catalog, catalog => catalog.Query("SELECT * FROM decision_log WHERE kind='merge.manual' ORDER BY id DESC LIMIT 1").Single());
        Check.True(Decisions() > decisions && decision.Text("actor_name") == "owner" && decision.Text("reason").Contains("guest votes: 2 for, 0 against, score +2", StringComparison.Ordinal), decision.Text("reason"));
        Check.Equal("merged|owner|duplicate", database.Read(DatabaseFile.Catalog, catalog => catalog.Query("SELECT status||'|'||closed_by||'|'||decision AS line FROM guest_vote_pairs WHERE left_entry_id=$l", ("$l", c)).Single().Text("line")));
        Check.Equal(HttpStatusCode.Conflict, (await Send(sam, Vote, Pair(c, d, 1))).Status); // one entry now: nothing to vote on
        var closed = (await admin.GetFromJsonAsync<JsonObject>("/api/v1/duplicates/votes?state=closed&sort=recent"))!;
        Check.Equal("duplicate:owner,not_duplicate:owner", Join(closed, item => item["closed"]!["decision"] + ":" + item["closed"]!["by"]));

        // Accuracy, from the two closed pairs only: Sam -1 on the rejected and +1 on the merged pair, gina +1 on both.
        var voters = (await admin.GetFromJsonAsync<JsonObject>("/api/v1/duplicates/votes/voters"))!;
        Check.Equal("Sam:2:2:1,Kim:1:1:1,gina:2:1:0.5", Join(voters, voter => $"{voter["name"]}:{voter["closed"]}:{voter["matched"]}:{voter["accuracy"]}"));
        var samMine = (await sam.GetFromJsonAsync<JsonObject>("/api/v1/guest/duplicates?state=mine"))!;
        Check.True(samMine["my_accuracy"]!["share"]!.GetValue<double>() == 1.0 && !samMine.ToJsonString().Contains("owner", StringComparison.Ordinal) && !samMine.ToJsonString().Contains("gina", StringComparison.Ordinal), samMine.ToJsonString());
    }

    private static async Task FindMergeRoutes()
    {
        using var temp = new Sandbox();
        await using var app = await Start(temp.Path, Settings(temp.Path) with { GuestAccess = "invite", GuestRequestLimit = 2 });
        var database = app.Runtime.Database;
        var accounts = app.Runtime.Access!.Accounts;
        var votes = app.Runtime.VotesForTests!;
        var search = votes.Search;
        var calls = new List<string>();
        search.Search = FakeSource(calls);
        var a = ReportEntry(database, "Title 0", ("1001", 500));
        var b = ReportEntry(database, "Title Zero", ("1002", 800));
        var c = ReportEntry(database, "Other Story", ("1001", 601));
        accounts.CreateOwner("owner", "owner-password");
        var gina = accounts.CreateUser("gina", "guest-password", Role.Guest);
        var (samToken, samInvite, _) = await Join(app, "Sam");
        var (_, readerKey) = accounts.CreateKey("Phone", "reader", Role.Reader);
        using var sam = app.Client(Site(GuestCookie(samToken)));
        using var guestAccount = app.Client(Site(("Cookie", AccessControlMiddleware.SessionCookie + "=" + accounts.IssueSession(gina.Id))));
        using var admin = app.Client(Site(("X-Admin-Token", "configured-admin-token")));
        const string Suggest = "/api/v1/guest/duplicates/suggest", Search = "/api/v1/guest/find-merge/search";
        var before = Library(database);
        votes.SuggestBurst = new(1_000_000, TimeSpan.FromMinutes(1)); votes.SearchBurst = new(1_000_000, TimeSpan.FromMinutes(1)); // the per-minute limits are checked on their own below

        // ---- suggest ---------------------------------------------------------------------------------------------------
        // An entry and a source copy (taken as the entry it belongs to): the pair joins the list with the guest's +1.
        var suggested = await Send(sam, Suggest, new() { ["picks"] = new JsonArray(new JsonObject { ["entry_id"] = a }, new JsonObject { ["source_id"] = "1002", ["source_manga_id"] = 800 }) });
        Check.True(suggested.Status == HttpStatusCode.OK && suggested.Body["suggested"]!.GetValue<int>() == 1 && suggested.Body["pairs"]![0]!["status"]!.GetValue<string>() == "suggested"
            && suggested.Body["pairs"]![0]!["my_vote"]!.GetValue<int>() == 1 && suggested.Body["pairs"]![0]!["right_entry_id"]!.GetValue<long>() == b, suggested.Body.ToJsonString());
        var joined = await Send(guestAccount, Suggest, new() { ["picks"] = new JsonArray(new JsonObject { ["entry_id"] = b }, new JsonObject { ["entry_id"] = a }) });
        Check.True(joined.Body["pairs"]![0]!["status"]!.GetValue<string>() == "voted" && joined.Body["pairs"]![0]!["score"]!.GetValue<long>() == 2 && joined.Body["voted"]!.GetValue<int>() == 1, joined.Body.ToJsonString());
        Check.Equal(before, Library(database)); // a suggestion merges nothing
        var guestList = (await guestAccount.GetFromJsonAsync<JsonObject>("/api/v1/guest/duplicates"))!;
        Check.True(guestList["items"]!.AsArray().Count == 1 && guestList["items"]![0]!["suggested"]!.GetValue<bool>() && !guestList.ToJsonString().Contains("Sam", StringComparison.Ordinal) && !guestList["list_ready"]!.GetValue<bool>(), guestList.ToJsonString());
        var adminList = (await admin.GetFromJsonAsync<JsonObject>("/api/v1/duplicates/votes"))!;
        Check.True(adminList["items"]![0]!["origin"]!.GetValue<string>() == "suggested" && adminList["items"]![0]!["suggested_by"]!["identity"]!.GetValue<string>() == "guest:" + samInvite && adminList["items"]![0]!["evidence"] is null, adminList.ToJsonString());
        // A pair an admin rejected shows as rejected: no row, no vote.
        database.Write(DatabaseFile.Catalog, catalog => catalog.Execute("INSERT INTO duplicate_reviews(left_entry_id,right_entry_id,decision,reviewed_at) VALUES($l,$r,'not_duplicate','2026-01-01')", ("$l", a), ("$r", c)));
        var refused = await Send(sam, Suggest, new() { ["picks"] = new JsonArray(new JsonObject { ["entry_id"] = a }, new JsonObject { ["entry_id"] = c }) });
        Check.True(refused.Status == HttpStatusCode.OK && refused.Body["pairs"]![0]!["status"]!.GetValue<string>() == "rejected" && refused.Body["rejected"]!.GetValue<int>() == 1 && refused.Body["pairs"]![0]!["my_vote"]!.GetValue<int>() == 0
            && ReportScalar(database, DatabaseFile.Catalog, "SELECT COUNT(*) FROM guest_vote_pairs") == 1, refused.Body.ToJsonString());
        // What is sent is checked; a source copy that is not in the catalogue cannot be merged.
        Check.Equal(HttpStatusCode.BadRequest, (await Send(sam, Suggest)).Status);
        Check.Equal(HttpStatusCode.BadRequest, (await Send(sam, Suggest, new() { ["picks"] = new JsonArray(new JsonObject { ["entry_id"] = a }) })).Status);
        Check.Equal(HttpStatusCode.BadRequest, (await Send(sam, Suggest, new() { ["picks"] = new JsonArray(Enumerable.Range(0, 7).Select(_ => (JsonNode)new JsonObject { ["entry_id"] = a }).ToArray()) })).Status);
        Check.Equal(HttpStatusCode.NotFound, (await Send(sam, Suggest, new() { ["picks"] = new JsonArray(new JsonObject { ["entry_id"] = a }, new JsonObject { ["source_id"] = "1001", ["source_manga_id"] = 990_001 }) })).Status);
        Check.Equal(HttpStatusCode.Conflict, (await Send(sam, Suggest, new() { ["picks"] = new JsonArray(new JsonObject { ["entry_id"] = a }, new JsonObject { ["source_id"] = "1001", ["source_manga_id"] = 500 }) })).Status);
        Check.Equal(HttpStatusCode.Forbidden, (await Send(admin, Suggest, new() { ["picks"] = new JsonArray(new JsonObject { ["entry_id"] = a }, new JsonObject { ["entry_id"] = b }) })).Status);
        // Ended between the check and the write: nothing is stored.
        var rows = ReportScalar(database, DatabaseFile.Catalog, "SELECT COUNT(*) FROM guest_votes");
        votes.BeforeWrite = () => accounts.EndSessions(gina.Id);
        Check.Equal(HttpStatusCode.Forbidden, (await Send(guestAccount, Suggest, new() { ["picks"] = new JsonArray(new JsonObject { ["entry_id"] = b }, new JsonObject { ["entry_id"] = c }) })).Status);
        votes.BeforeWrite = null;
        Check.Equal(rows, ReportScalar(database, DatabaseFile.Catalog, "SELECT COUNT(*) FROM guest_votes"));
        using var gina2 = app.Client(Site(("Cookie", AccessControlMiddleware.SessionCookie + "=" + accounts.IssueSession(gina.Id))));

        // ---- live search -----------------------------------------------------------------------------------------------
        long Used(string who) => search.Used(who, 0);
        async Task<JsonObject> Finished(HttpClient client, JsonObject started)
        {
            await Settled(search, started["id"]!.GetValue<string>());
            return (await client.GetFromJsonAsync<JsonObject>("/api/v1/guest/find-merge/searches/" + started["id"]!.GetValue<string>()))!;
        }
        var started = await Send(sam, Search, new() { ["source_id"] = "1001", ["title"] = "  Title   0 " });
        Check.True(started.Status == HttpStatusCode.Accepted && started.Body["status"]!.GetValue<string>() == "searching" && Used("guest:" + samInvite) == 1, started.Status + " " + started.Body.ToJsonString());
        var done = await Finished(sam, started.Body);
        Check.True(done["status"]!.GetValue<string>() == "done" && done["found"]!.GetValue<int>() == 2 && done["results"]![0]!["entry_id"]!.GetValue<long>() == a && !done["results"]![1]!["in_catalogue"]!.GetValue<bool>()
            && !done.ToJsonString().Contains("source.example", StringComparison.Ordinal), done.ToJsonString());
        // The job that ran it is a guest's job of the lowest priority.
        Check.Equal(JobPriority.Low, GuestLiveSearch.Job.Priority);
        // Kept and shared: another guest asking for the same title gets it at once, nothing is searched and nothing is counted.
        var shared = await Send(gina2, Search, new() { ["source_id"] = "1001", ["title"] = "title 0" });
        Check.True(shared.Status == HttpStatusCode.OK && shared.Body["status"]!.GetValue<string>() == "done" && calls.Count == 1 && Used("account:" + gina.Id) == 0, shared.Status + " after " + calls.Count + " searches");
        // It counts toward the guest's request limit (2 here): the second search is the last one.
        var second = await Send(sam, Search, new() { ["source_id"] = "1001", ["title"] = "Other Story" });
        Check.True(second.Status == HttpStatusCode.Accepted && Used("guest:" + samInvite) == 2, second.Status.ToString());
        await Finished(sam, second.Body);
        using (var over = await sam.PostAsync(Search, Json(new() { ["source_id"] = "1001", ["title"] = "A third title" })))
            Check.True(over.StatusCode == HttpStatusCode.TooManyRequests && over.Headers.RetryAfter is not null && calls.Count == 2 && Used("guest:" + samInvite) == 2, "the limit of requests and searches: " + over.StatusCode);
        Check.True(search.Peek(GuestLiveSearch.Id("1001", "A third title")) is null, "a refused search is not left behind as running");
        // A search that timed out: unavailable, not "nothing found", not kept, and it cost the guest nothing.
        search.Timeout = TimeSpan.FromMilliseconds(800);
        var slow = await Send(gina2, Search, new() { ["source_id"] = "1001", ["title"] = "slow title" });
        Check.True(slow.Status == HttpStatusCode.Accepted && Used("account:" + gina.Id) == 1, slow.Status.ToString());
        var failed = await Finished(gina2, slow.Body);
        Check.True(failed["status"]!.GetValue<string>() == "unavailable" && failed["results"] is null && failed["found"] is null && Used("account:" + gina.Id) == 0, failed.ToJsonString());
        search.Timeout = TimeSpan.FromSeconds(30);
        // An admin uses the same route without a count.
        var byAdmin = await Send(admin, Search, new() { ["source_id"] = "1001", ["title"] = "empty shelf" });
        Check.Equal(HttpStatusCode.Accepted, byAdmin.Status);
        Check.Equal(0, (await Finished(admin, byAdmin.Body))["found"]!.GetValue<int>());
        Check.Equal(0L, ReportScalar(database, DatabaseFile.Catalog, "SELECT COUNT(*) FROM guest_live_searches WHERE searcher_key NOT LIKE 'guest:%' AND searcher_key NOT LIKE 'account:%'"));
        // Checked: the source, the title; who may not.
        Check.Equal(HttpStatusCode.NotFound, (await Send(gina2, Search, new() { ["source_id"] = "nope", ["title"] = "Title" })).Status);
        Check.Equal(HttpStatusCode.BadRequest, (await Send(gina2, Search, new() { ["source_id"] = "1001", ["title"] = "x" })).Status);
        Check.Equal(HttpStatusCode.BadRequest, (await Send(gina2, Search, new() { ["source_id"] = "1001", ["title"] = new string('x', 121) })).Status);
        Check.Equal(HttpStatusCode.BadRequest, (await gina2.GetAsync("/api/v1/guest/find-merge/searches/nope")).StatusCode);
        Check.Equal(HttpStatusCode.NotFound, (await gina2.GetAsync("/api/v1/guest/find-merge/searches/" + new string('a', 32))).StatusCode);
        using (var keyed = app.Client(Site(("X-Api-Key", readerKey))))
        {
            Check.Equal(HttpStatusCode.Forbidden, (await Send(keyed, Search, new() { ["source_id"] = "1001", ["title"] = "Title 0" })).Status);
            Check.Equal(HttpStatusCode.Forbidden, (await keyed.GetAsync("/api/v1/guest/find-merge/searches/" + started.Body["id"]!.GetValue<string>())).StatusCode);
        }
        using (var anonymous = app.Client(Site()))
            Check.Equal(HttpStatusCode.Unauthorized, (await Send(anonymous, Search, new() { ["source_id"] = "1001", ["title"] = "Title 0" })).Status);
        // Ended between the check and the write: nothing is started and nothing is counted.
        var searches = calls.Count;
        votes.BeforeWrite = () => accounts.EndSessions(gina.Id);
        Check.Equal(HttpStatusCode.Forbidden, (await Send(gina2, Search, new() { ["source_id"] = "1001", ["title"] = "Held title" })).Status);
        votes.BeforeWrite = null;
        Check.True(calls.Count == searches && search.Peek(GuestLiveSearch.Id("1001", "Held title")) is null && Used("account:" + gina.Id) == 0, "nothing started for a guest who is gone");
        // The per-minute limit of starts.
        using var gina3 = app.Client(Site(("Cookie", AccessControlMiddleware.SessionCookie + "=" + accounts.IssueSession(gina.Id))));
        votes.SearchBurst = new(1, TimeSpan.FromMinutes(1));
        Check.Equal(HttpStatusCode.OK, (await Send(gina3, Search, new() { ["source_id"] = "1001", ["title"] = "Title 0" })).Status);
        using (var limited = await gina3.PostAsync(Search, Json(new() { ["source_id"] = "1001", ["title"] = "Title 0" })))
            Check.True(limited.StatusCode == HttpStatusCode.TooManyRequests && limited.Headers.RetryAfter is not null, "the second start in a minute: " + limited.StatusCode);
        votes.SearchBurst = new(1_000_000, TimeSpan.FromMinutes(1));

        // ---- the settings ----------------------------------------------------------------------------------------------
        var defaults = new AutoSourcarrSettings();
        Check.True(defaults is { GuestVotes: true, GuestVoteNotifyScore: 5, GuestVoteDifferentScore: 3, GuestLiveSearch: true } && GuestVoteOptions.Keys.All(key => AutoSourcarrSettings.Definitions.Any(definition => definition.Key == key)), "four settings with their defaults");
        foreach (var key in GuestVoteOptions.Keys)
        {
            var entry = SettingsSchema.Entries.Single(item => item.Key == key);
            Check.True(entry.Group == "Security" && entry.ComposeVariable == key, key + ": " + entry.Group + " / " + entry.ComposeVariable);
        }
        var revision = (await admin.GetFromJsonAsync<JsonObject>("/api/v1/settings"))!["revision"]!.GetValue<string>();
        Check.Equal(HttpStatusCode.BadRequest, (await admin.PutAsync("/api/v1/settings", Json(new() { ["revision"] = revision, ["values"] = new JsonObject { [GuestVoteOptions.NotifyKey] = 1001 } }))).StatusCode);
        Check.Equal(HttpStatusCode.BadRequest, (await admin.PutAsync("/api/v1/settings", Json(new() { ["revision"] = revision, ["values"] = new JsonObject { [GuestVoteOptions.DifferentKey] = -1 } }))).StatusCode);
        Check.Equal(HttpStatusCode.OK, (await admin.PutAsync("/api/v1/settings", Json(new() { ["revision"] = revision, ["values"] = new JsonObject { [GuestVoteOptions.LiveSearchKey] = false, [GuestVoteOptions.VotesKey] = false, [GuestVoteOptions.DifferentKey] = 1 } }))).StatusCode);
        app.Runtime.ForgetVoteOptionsForTests();
        // Like the request rules, these give guests a standing right: an admin account or the admin token sets them, not a script key.
        var (_, robotKey) = accounts.CreateKey("Robot", "script", Role.Admin);
        using (var robot = app.Client(Site(("X-Api-Key", robotKey))))
        {
            var current = (await robot.GetFromJsonAsync<JsonObject>("/api/v1/settings"))!["revision"]!.GetValue<string>();
            Check.Equal(HttpStatusCode.Forbidden, (await robot.PutAsync("/api/v1/settings", Json(new() { ["revision"] = current, ["values"] = new JsonObject { [GuestVoteOptions.LiveSearchKey] = true } }))).StatusCode);
        }
        // In force without a restart: guests neither search live nor vote or suggest; an admin still searches.
        Check.Equal(HttpStatusCode.Conflict, (await Send(gina3, Search, new() { ["source_id"] = "1001", ["title"] = "Another title" })).Status);
        Check.Equal(HttpStatusCode.Conflict, (await Send(gina3, Suggest, new() { ["picks"] = new JsonArray(new JsonObject { ["entry_id"] = b }, new JsonObject { ["entry_id"] = c }) })).Status);
        Check.Equal(HttpStatusCode.Conflict, (await Send(gina3, "/api/v1/guest/duplicates/vote", new() { ["left_entry_id"] = a, ["right_entry_id"] = b, ["vote"] = -1 })).Status);
        Check.True(!(await gina3.GetFromJsonAsync<JsonObject>("/api/v1/guest/duplicates"))!["voting"]!.GetValue<bool>(), "the list says that voting is off");
        Check.Equal(HttpStatusCode.Accepted, (await Send(admin, Search, new() { ["source_id"] = "1001", ["title"] = "Admin title" })).Status);
        Check.Equal(1, (await admin.GetFromJsonAsync<JsonObject>("/api/v1/duplicates/votes"))!["different_score"]!.GetValue<int>());
    }
}

using AutoSourcarr.Core.Guests.FindMerge;
using AutoSourcarr.Core.Persistence;
using FluentMigrator;

namespace AutoSourcarr.Core.Guests.Votes;

/// <summary>
/// 0.6.2 (GST-6, GST-7): guest votes on duplicate pairs, and the count of live source searches guests started.
/// <list type="bullet">
/// <item><c>guest_vote_pairs</c>: one row per pair of entries that has (or had) votes or was suggested by a guest.
/// <c>open_key</c> is "left:right" (the smaller entry id first) while voting is open and NULL once it is closed; its
/// unique index makes "one open pair per two entries" true whatever two requests do at the same moment. A closed row
/// keeps the tally and the decision (<c>duplicate</c> or <c>not_duplicate</c>), which is what accuracy is computed
/// from. The titles and source records are what the two entries were when the row was made: shown when an entry is
/// gone, and used to find it again after a reset rebuilt the catalogue under new ids.</item>
/// <item><c>guest_votes</c>: one row per voter and pair (unique), +1 or -1. Removing a vote deletes the row.</item>
/// <item><c>guest_live_searches</c>: one row per live source search a guest started (not per cached answer); counted
/// with the guest's requests against the request limit (GST-4). It holds no result.</item>
/// </list>
/// Times are Unix seconds. All three stay through a database reset and a full reset (they are in neither table list
/// of CatalogueMaintenance): a vote is something a person sent, not something the catalogue can rebuild.
/// </summary>
[Migration(2026122631, "catalog: guest votes on duplicate pairs and the count of guest live searches")]
[Tags(SchemaMigrator.CatalogTag)]
public sealed class CatalogGuestVotes : ForwardOnlyMigration
{
    public override void Up()
    {
        Create.Table(GuestVotes.PairTable)
            .WithColumn("id").AsInt64().PrimaryKey().Identity()
            .WithColumn("left_entry_id").AsInt64().NotNullable()
            .WithColumn("right_entry_id").AsInt64().NotNullable()
            .WithColumn("open_key").AsString().Nullable()
            .WithColumn("status").AsString().NotNullable().WithDefaultValue(GuestVotes.Open)
            .WithColumn("origin").AsString().NotNullable().WithDefaultValue(GuestVotes.OriginList)
            .WithColumn("created_by").AsString().NotNullable().WithDefaultValue("")
            .WithColumn("created_by_name").AsString().NotNullable().WithDefaultValue("")
            .WithColumn("up").AsInt64().NotNullable().WithDefaultValue(0)
            .WithColumn("down").AsInt64().NotNullable().WithDefaultValue(0)
            .WithColumn("score").AsInt64().NotNullable().WithDefaultValue(0)
            .WithColumn("left_title").AsString().NotNullable().WithDefaultValue("")
            .WithColumn("right_title").AsString().NotNullable().WithDefaultValue("")
            .WithColumn("left_records_json").AsString().NotNullable().WithDefaultValue("[]")
            .WithColumn("right_records_json").AsString().NotNullable().WithDefaultValue("[]")
            .WithColumn("created_at").AsInt64().NotNullable()
            .WithColumn("updated_at").AsInt64().NotNullable()
            .WithColumn("notified_at").AsInt64().NotNullable().WithDefaultValue(0)
            .WithColumn("closed_at").AsInt64().NotNullable().WithDefaultValue(0)
            .WithColumn("closed_by").AsString().NotNullable().WithDefaultValue("")
            .WithColumn("decision").AsString().NotNullable().WithDefaultValue("");
        Create.Index("ux_guest_vote_pairs_open").OnTable(GuestVotes.PairTable).OnColumn("open_key").Ascending().WithOptions().Unique();
        Create.Index("idx_guest_vote_pairs_status").OnTable(GuestVotes.PairTable).OnColumn("status").Ascending().OnColumn("score").Ascending();

        Create.Table(GuestVotes.VoteTable)
            .WithColumn("id").AsInt64().PrimaryKey().Identity()
            .WithColumn("pair_id").AsInt64().NotNullable()
            .WithColumn("voter_key").AsString().NotNullable()
            .WithColumn("voter_name").AsString().NotNullable().WithDefaultValue("")
            .WithColumn("vote").AsInt64().NotNullable()
            .WithColumn("created_at").AsInt64().NotNullable()
            .WithColumn("updated_at").AsInt64().NotNullable();
        Create.Index("ux_guest_votes").OnTable(GuestVotes.VoteTable)
            .OnColumn("pair_id").Ascending().OnColumn("voter_key").Ascending().WithOptions().Unique();
        Create.Index("idx_guest_votes_voter").OnTable(GuestVotes.VoteTable)
            .OnColumn("voter_key").Ascending().OnColumn("updated_at").Ascending();

        Create.Table(GuestLiveSearch.Table)
            .WithColumn("id").AsInt64().PrimaryKey().Identity()
            .WithColumn("searcher_key").AsString().NotNullable()
            .WithColumn("searcher_name").AsString().NotNullable().WithDefaultValue("")
            .WithColumn("source_id").AsString().NotNullable()
            .WithColumn("query").AsString().NotNullable()
            .WithColumn("created_at").AsInt64().NotNullable();
        Create.Index("idx_guest_live_searches_key").OnTable(GuestLiveSearch.Table)
            .OnColumn("searcher_key").Ascending().OnColumn("created_at").Ascending();
    }
}

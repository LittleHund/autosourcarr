using FluentMigrator;

namespace AutoSourcarr.Core.Persistence.Migrations;

/// <summary>
/// 0.6.2 (GST-3, GST-4): guest requests. One row per requested title (<c>guest_requests</c>: pending, approved,
/// completed or declined) and one row per guest who asked for it (<c>guest_request_requesters</c>), which is also what
/// the request limit counts. Titles are kept by their normalized form and the row a guest sent, never by an entry
/// id, so the rows stay true over a catalogue reset; neither reset clears these tables.
/// </summary>
[Migration(2026122611, "catalog: guest requests and their requesters")]
[Tags(SchemaMigrator.CatalogTag)]
public sealed class CatalogGuestRequests : ForwardOnlyMigration
{
    public override void Up()
    {
        Create.Table("guest_requests")
            .WithColumn("id").AsInt64().NotNullable().PrimaryKey().Identity()
            .WithColumn("title_key").AsString(int.MaxValue).NotNullable()
            .WithColumn("title").AsString(int.MaxValue).NotNullable()
            .WithColumn("status").AsString(int.MaxValue).NotNullable()
            .WithColumn("origin").AsString(int.MaxValue).NotNullable().WithDefaultValue("title")
            .WithColumn("raw_json").AsString(int.MaxValue).NotNullable()
            .WithColumn("created_at").AsInt64().NotNullable()
            .WithColumn("updated_at").AsInt64().NotNullable()
            .WithColumn("decided_at").AsInt64().NotNullable().WithDefaultValue(0)
            .WithColumn("decided_by").AsString(int.MaxValue).NotNullable().WithDefaultValue("")
            .WithColumn("note").AsString(int.MaxValue).NotNullable().WithDefaultValue("")
            .WithColumn("auto_approved").AsInt64().NotNullable().WithDefaultValue(0)
            .WithColumn("import_id").AsString(int.MaxValue).NotNullable().WithDefaultValue("")
            .WithColumn("import_position").AsInt64().NotNullable().WithDefaultValue(0)
            .WithColumn("entry_id").AsInt64().Nullable()
            .WithColumn("completed_at").AsInt64().NotNullable().WithDefaultValue(0)
            .WithColumn("detail").AsString(int.MaxValue).NotNullable().WithDefaultValue("");
        Create.Index("idx_guest_requests_key").OnTable("guest_requests").OnColumn("title_key").Ascending().OnColumn("status").Ascending();
        Create.Index("idx_guest_requests_status").OnTable("guest_requests").OnColumn("status").Ascending().OnColumn("id").Ascending();
        Create.Index("idx_guest_requests_import").OnTable("guest_requests").OnColumn("import_id").Ascending();

        Create.Table("guest_request_requesters")
            .WithColumn("request_id").AsInt64().NotNullable().PrimaryKey()
            .WithColumn("requester_key").AsString(int.MaxValue).NotNullable().PrimaryKey()
            .WithColumn("requester_name").AsString(int.MaxValue).NotNullable()
            .WithColumn("requested_at").AsInt64().NotNullable()
            // 1: this title counts toward the requester's limit (a title that was already in the library does not).
            .WithColumn("counted").AsInt64().NotNullable().WithDefaultValue(1);
        Create.Index("idx_guest_request_requesters_who").OnTable("guest_request_requesters").OnColumn("requester_key").Ascending().OnColumn("requested_at").Ascending();
    }
}

/// <summary>
/// 0.6.2 (review of f86ee4b): which guest supplied the row a request imports (<c>raw_json</c>). An automatic approval
/// takes a request only when its row came from the auto-approved guest itself; rows from before this column have no
/// supplier and wait for an admin.
/// </summary>
[Migration(2026122612, "catalog: who supplied the row of a guest request")]
[Tags(SchemaMigrator.CatalogTag)]
public sealed class CatalogGuestRequestPayloadOwner : ForwardOnlyMigration
{
    public override void Up() => Alter.Table("guest_requests").AddColumn("payload_by").AsString(int.MaxValue).NotNullable().WithDefaultValue("");
}

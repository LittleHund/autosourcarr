using AutoSourcarr.Core.Persistence;
using FluentMigrator;

namespace AutoSourcarr.Core.Guests.Reports;

/// <summary>
/// 0.6.2 (GST-5, GST-8): what guests marked as incorrect. One row in <c>guest_reports</c> per reported item (a whole
/// entry, or one chapter of it) and one row in <c>guest_report_reporters</c> per guest who reported it, so repeated
/// reports of one item are one item with several reporters.
/// <list type="bullet">
/// <item><c>open_key</c> is "kind:entry:chapter" while the item waits for an admin and NULL once it is finished. Its
/// unique index is what makes "one open item per target" true whatever two requests do at the same moment; finished
/// items of the same target can be many (they are the archive).</item>
/// <item><c>entry_title</c>, <c>chapter_label</c>, <c>chapter_key</c> and <c>records_json</c> are what the target was
/// when it was first reported: shown when the target is gone, and used to find it again after a reset rebuilt the
/// catalogue under new ids (the source records and the chapter key stay the same).</item>
/// <item>Times are Unix seconds. A reporter is the profile key of the request ("guest:&lt;invite id&gt;",
/// "account:&lt;id&gt;", "authelia:&lt;name&gt;") and the name shown at that time.</item>
/// </list>
/// Both tables stay through a database reset and a full reset (they are in neither table list of CatalogueMaintenance):
/// a report is something a person sent, not something the catalogue can rebuild.
/// </summary>
[Migration(2026122621, "catalog: guest reports and their reporters")]
[Tags(SchemaMigrator.CatalogTag)]
public sealed class CatalogGuestReports : ForwardOnlyMigration
{
    public override void Up()
    {
        Create.Table(GuestReports.Table)
            .WithColumn("id").AsInt64().PrimaryKey().Identity()
            .WithColumn("kind").AsString().NotNullable()
            .WithColumn("entry_id").AsInt64().NotNullable()
            .WithColumn("chapter_id").AsInt64().NotNullable().WithDefaultValue(0)
            .WithColumn("status").AsString().NotNullable().WithDefaultValue(GuestReports.Pending)
            .WithColumn("open_key").AsString().Nullable()
            .WithColumn("entry_title").AsString().NotNullable().WithDefaultValue("")
            .WithColumn("chapter_label").AsString().NotNullable().WithDefaultValue("")
            .WithColumn("chapter_key").AsString().NotNullable().WithDefaultValue("")
            .WithColumn("records_json").AsString().NotNullable().WithDefaultValue("[]")
            .WithColumn("created_at").AsInt64().NotNullable()
            .WithColumn("updated_at").AsInt64().NotNullable()
            .WithColumn("resolved_at").AsInt64().NotNullable().WithDefaultValue(0)
            .WithColumn("resolved_by").AsString().NotNullable().WithDefaultValue("")
            .WithColumn("resolution").AsString().NotNullable().WithDefaultValue("")
            .WithColumn("resolution_note").AsString().NotNullable().WithDefaultValue("");
        Create.Index("ux_guest_reports_open").OnTable(GuestReports.Table).OnColumn("open_key").Ascending().WithOptions().Unique();
        Create.Index("idx_guest_reports_status").OnTable(GuestReports.Table).OnColumn("status").Ascending().OnColumn("id").Ascending();

        Create.Table(GuestReports.ReporterTable)
            .WithColumn("id").AsInt64().PrimaryKey().Identity()
            .WithColumn("report_id").AsInt64().NotNullable()
            .WithColumn("reporter_key").AsString().NotNullable()
            .WithColumn("reporter_name").AsString().NotNullable().WithDefaultValue("")
            .WithColumn("note").AsString().NotNullable().WithDefaultValue("")
            .WithColumn("created_at").AsInt64().NotNullable();
        Create.Index("ux_guest_report_reporters").OnTable(GuestReports.ReporterTable)
            .OnColumn("report_id").Ascending().OnColumn("reporter_key").Ascending().WithOptions().Unique();
        Create.Index("idx_guest_report_reporters_key").OnTable(GuestReports.ReporterTable)
            .OnColumn("reporter_key").Ascending().OnColumn("created_at").Ascending();
    }
}

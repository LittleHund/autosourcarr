using System.Text.Json.Nodes;
using AutoSourcarr.Api.Endpoints;
using AutoSourcarr.Core.Guests.Reports;
using AutoSourcarr.Core.Notifications;
using AutoSourcarr.Core.Settings;

namespace AutoSourcarr.Api;

/// <summary>
/// 0.6.2 (GST-5, GST-8, GST-2): guest reports. Built once when the HTTP side is set up (<see cref="ReportServices"/>):
/// the report store over the catalogue database, the two existing operations a confirmation calls (reject a chapter
/// source, split an entry), the admins' notification for a new item and the live event of the admins' Reports page.
/// Not in safe mode: there is no catalogue to report about, and the routes answer 503.
/// </summary>
internal sealed partial class ApplicationRuntime
{
    // A reference, so a reader on another request sees one whole value or the other.
    private Tuple<long, int>? _reportLimit;

    /// <summary>For the tests: the report services of the running app.</summary>
    internal ReportsV1Services? ReportsForTests => _apiV1?.Reports;
    /// <summary>For the tests: the remembered GUEST_REPORTS_PER_DAY is read anew at the next report.</summary>
    internal void ForgetReportLimitForTests() => _reportLimit = null;

    private ReportsV1Services? ReportServices()
    {
        if (_upgrade?.SafeMode == true || _database is not { } database || _apiV1 is not { } api) return null;
        var store = new GuestReports(database, ReportDailyLimit);
        var services = new ReportsV1Services
        {
            Store = store, Review = api.Chapters?.Review, Duplicates = api.Duplicates,
            // One notification per new item (a repeated report of an open item raises none). The hub decides who gets it
            // (NotificationAccess: admins and the owner only, each by their own choices) and never throws.
            Created = (report, reporter) => _notifications?.Raise(NotificationKinds.GuestReport, ReportNotice(report, reporter)),
            // For the admins' page only: the event stream is not readable by guests, and the event names no guest.
            Changed = (id, change) => Events.Publish("reports", new JsonObject { ["id"] = id, ["change"] = change }),
        };
        services.Own.Add(store); // the reports half of "My requests and reports"
        OwnRequests(services); // the requests half, when the request store was built first (ApplicationRuntime.Requests.cs)
        return services;
    }

    /// <summary>The text of the notification: who reported what. The guest's note is never in it (free text from a guest
    /// does not go to Discord, a webhook or a mail); the names are the invite's label or the account's name and the titles
    /// the catalogue's.</summary>
    internal static string ReportNotice(GuestReportReceipt report, string reporter) =>
        (reporter.Length > 0 ? "\"" + reporter + "\"" : "A guest") + " marked " + (report.Kind == GuestReports.KindChapter ? "the chapter \"" + report.ChapterLabel + "\" of " : "the entry ")
        + "\"" + report.EntryTitle + "\" as incorrect. Nothing changes until an admin confirms or dismisses the report.";

    /// <summary>GUEST_REPORTS_PER_DAY as saved (a change applies without a restart), read at most every five seconds.
    /// Settings that cannot be read switch guest reports off until they can be read again (fail closed).</summary>
    private int ReportDailyLimit()
    {
        if (_reportLimit is { } cached && Environment.TickCount64 - cached.Item1 is >= 0 and < 5000) return cached.Item2;
        var limit = Math.Clamp(Settings.GuestReportsPerDay, 0, GuestReports.MaximumDailyLimit);
        try { if (_apiV1 is { } api) limit = GuestReports.DailyLimitOf(api.Editor.Effective(), limit); }
        catch (Exception error) when (error is ConfigurationException or IOException or UnauthorizedAccessException) { limit = 0; }
        _reportLimit = Tuple.Create(Environment.TickCount64, limit);
        return limit;
    }
}

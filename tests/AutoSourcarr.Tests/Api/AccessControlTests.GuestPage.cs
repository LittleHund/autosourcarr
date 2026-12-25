using System.Net;
using AutoSourcarr.Api.Security;

namespace AutoSourcarr.Tests.Api;

/// <summary>0.6.2 (GST-1): which page "/" answers with. A guest gets the guest pages (guest.html); everyone else the app.</summary>
public static partial class AccessControlTests
{
    private static void RegisterGuestPage(TestSuite suite) =>
        suite.Add("guest page: the start page is the guest page for a guest device, the app for an admin, and the app when no guest page is installed", () => GuestStartPage().GetAwaiter().GetResult());

    private static async Task GuestStartPage()
    {
        using var temp = new Sandbox();
        await using var app = await Start(temp.Path, Settings(temp.Path) with { GuestAccess = "invite" });
        var (token, _, _) = await Join(app, "Sam");
        using var guest = app.Client(Site(GuestCookie(token)));
        using var admin = app.Client(Site(("X-Admin-Token", "configured-admin-token")));
        // Without the file (an older static folder) a guest still gets a page.
        Check.Equal("app-page", await guest.GetStringAsync("/"));
        File.WriteAllText(Path.Combine(temp.Path, "assets", "guest.html"), "guest-page");
        var page = await guest.GetAsync("/");
        Check.Equal("guest-page", await page.Content.ReadAsStringAsync());
        Check.True(page.Headers.CacheControl?.NoStore == true, "the page is never kept by the browser: the next visit decides again");
        Check.Equal("app-page", await admin.GetStringAsync("/"));
        // The file itself is no secret and no way in: an admin may open it, a visitor is sent to the login page as for every page.
        using var visitor = app.Client(Site());
        Check.True((await visitor.GetAsync("/")).StatusCode is HttpStatusCode.Redirect or HttpStatusCode.Unauthorized, "a visitor gets no page");
    }
}

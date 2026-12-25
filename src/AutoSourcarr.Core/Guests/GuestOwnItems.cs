using System.Text.Json.Nodes;

namespace AutoSourcarr.Core.Guests;

/// <summary>
/// 0.6.2 (GST-8): one kind of thing a guest sent and follows on "My requests and reports". Reports implement it
/// (<c>Reports.GuestReports</c>); requests (GST-3) join by implementing it and being added to the list the route
/// GET /api/v1/guest/mine reads (<c>ReportsV1Services.Own</c>). The route asks every source with the identity of the
/// caller, so a source must answer that identity's own items only and nothing that names another guest.
/// </summary>
public interface IGuestOwnItems
{
    /// <summary>The name of the section in the answer and the value of <c>only</c>: "reports", "requests".</summary>
    string Name { get; }

    /// <summary>
    /// One page of the items <paramref name="identity"/> sent, newest first: open ones (still waiting), or with
    /// <paramref name="archived"/> the finished ones. The answer is <c>{items, next_cursor, has_more}</c>; every item
    /// has at least <c>type</c> (singular of <see cref="Name"/>), <c>id</c>, <c>status</c> (pending, approved, declined,
    /// fixed) and <c>sent</c> (Unix seconds). <paramref name="cursor"/> is empty for the first page, else the
    /// <c>next_cursor</c> of the page before; a cursor that is not one of this source's throws <see cref="ArgumentException"/>.
    /// </summary>
    JsonObject Mine(string identity, bool archived, int limit, string cursor);
}

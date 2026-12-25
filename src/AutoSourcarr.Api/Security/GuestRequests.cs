using System.Globalization;
using AutoSourcarr.Api.Http;
using AutoSourcarr.Core.Accounts;
using AutoSourcarr.Core.Guests;
using Microsoft.AspNetCore.Http;

namespace AutoSourcarr.Api.Security;

/// <summary>One guest read that is answered from a snapshot: the cache key, how old a snapshot may get without a change
/// event, and the read that builds it (it runs on the cache's builder and must use nothing of the request).</summary>
public sealed record GuestSnapshotRoute(string Key, TimeSpan MaximumAge, Func<CancellationToken, Task<GuestSnapshot>> Build);

/// <summary>What the guest request rules need from the running app.</summary>
public sealed class GuestRequestServices
{
    public required GuestSnapshotCache Snapshots { get; init; }
    /// <summary>The snapshot read of a GET or HEAD request, or null when the route is not served from snapshots. May throw
    /// <see cref="ApiProblem"/> for a bad query.</summary>
    public required Func<HttpRequest, string, GuestSnapshotRoute?> Route { get; init; }
    /// <summary>Requests of one guest identity (all its devices), and of one address (several guests can share one).</summary>
    public GuestRateLimiter PerGuest { get; set; } = new(600, TimeSpan.FromMinutes(1));
    public GuestRateLimiter PerAddress { get; set; } = new(1200, TimeSpan.FromMinutes(1));
    /// <summary>Invite-link exchanges of one address, counted whether the code was right or not.</summary>
    public GuestRateLimiter Exchange { get; init; } = new(10, TimeSpan.FromMinutes(15));
    /// <summary>How long a guest waits for a snapshot that is being built before the answer is "preparing, retry".</summary>
    public TimeSpan SnapshotWait { get; init; } = TimeSpan.FromSeconds(10);
    /// <summary>Guest requests that are not answered from a snapshot (covers, own lists, writes) running at the same time, all guests together.</summary>
    public int Concurrent { get; init; } = 8;
    /// <summary>0.6.2 (security read 58, finding 4): of those, one guest identity (all its devices) holds this many at most,
    /// so one guest with slow uploads or many cover requests cannot keep every other guest out.</summary>
    public int ConcurrentPerGuest { get; init; } = 3;
    /// <summary>Refusals of one guest that are written to the security log per minute (a guest must not be able to push
    /// the real events out of the log, which keeps the newest 5,000 lines).</summary>
    public GuestRateLimiter DeniedLog { get; init; } = new(5, TimeSpan.FromMinutes(1));
    /// <summary>0.6.2 (security read 58, finding 5): "guest-join-failed" lines written to the security log per minute, from
    /// all addresses together. Anybody can try an invite link without a credential; from many addresses the tries pushed
    /// the real events out of the log before.</summary>
    public GuestRateLimiter JoinFailedLog { get; init; } = new(5, TimeSpan.FromMinutes(1));

    /// <summary>The identity guest limits are counted on: the profile key of the request (<see cref="RequestProfile.Of"/>).</summary>
    internal static string Identity(HttpContext context, Caller caller) => RequestProfile.Of(context, null!)?.Key ?? "guest-name:" + caller.Name;

    /// <summary>
    /// Counts one request of a guest under /api/ (public routes and pages are not counted) on its identity and on its
    /// address. Null: inside both limits. Called by the access check for every guest request BEFORE it decides, so
    /// refused requests count too: a guest cannot use refusals to keep the app busy.
    /// </summary>
    internal TimeSpan? Limit(HttpContext context, Caller caller, string method, string path) =>
        caller.Role != Role.Guest || !path.StartsWith("/api/", StringComparison.Ordinal) || AccessPolicy.Required(method, path) == AccessLevel.Public ? null
            : PerGuest.Hit(Identity(context, caller)) ?? PerAddress.Hit(AccessControlMiddleware.Address(context));
}

/// <summary>
/// 0.6.2 (GST-2, PERF-11): what every guest request under /api/ passes after the access check has allowed it. One rule
/// for the guest role, however the guest signed in (device token, guest account, guest of the sign-in portal):
/// <list type="number">
/// <item>Rate limits per guest identity and per address (429 with Retry-After) were already applied by the access check
/// (<see cref="GuestRequestServices.Limit"/>), before it allowed or refused the request.</item>
/// <item>The catalogue reads a guest page needs are answered here from <see cref="GuestSnapshotCache"/>. The request
/// ends in this middleware: it never enters catalogue admission, the interactive lane, routing or a handler, so it
/// holds nothing an admin request or a background job waits for.</item>
/// <item>Every other allowed guest request (covers, the guest's own lists, its writes) goes on to its handler, at most
/// <see cref="GuestRequestServices.Concurrent"/> at a time for all guests together and
/// <see cref="GuestRequestServices.ConcurrentPerGuest"/> for one guest identity; one more waits two seconds and is
/// then answered "busy, retry" (503), or 429 when it is the guest's own requests that are in its way. These requests
/// do not take the interactive lane either (InteractiveRequestMiddleware).</item>
/// </list>
/// Requests of everyone else, and public routes, pass untouched.
/// </summary>
public sealed class GuestRequestMiddleware(RequestDelegate next, GuestRequestServices services)
{
    private readonly GuestSlots _slots = new(services.Concurrent, services.ConcurrentPerGuest);

    public async Task InvokeAsync(HttpContext context)
    {
        var caller = AccessControlMiddleware.CallerOf(context);
        var path = AccessPolicy.Canonical(context.Request.Path.Value ?? "");
        var method = context.Request.Method;
        if (caller.Role != Role.Guest || context.Items.ContainsKey(ApiAuthorization.ReaderRequestItem) || !path.StartsWith("/api/", StringComparison.Ordinal)
            || AccessPolicy.Required(method, path) == AccessLevel.Public)
        { await next(context).ConfigureAwait(false); return; }

        if (method is "GET" or "HEAD")
        {
            GuestSnapshotRoute? route;
            try { route = services.Route(context.Request, path); }
            catch (ApiProblem problem) { await ApiJson.ProblemAsync(context, problem.StatusCode, problem.Message).ConfigureAwait(false); return; }
            if (route is not null)
            {
                var snapshot = await services.Snapshots.GetAsync(route.Key, route.MaximumAge, route.Build, services.SnapshotWait, context.RequestAborted,
                    GuestRequestServices.Identity(context, caller)).ConfigureAwait(false);
                if (snapshot is null)
                {
                    await RetryAsync(context, 503, TimeSpan.FromSeconds(2), "AutoSourcarr is preparing this page. Retry shortly.").ConfigureAwait(false);
                    return;
                }
                context.Response.StatusCode = snapshot.Status;
                context.Response.ContentType = "application/json; charset=utf-8";
                context.Response.Headers.CacheControl = "no-store";
                context.Response.ContentLength = snapshot.Body.Length;
                if (method == "GET") await context.Response.Body.WriteAsync(snapshot.Body, context.RequestAborted).ConfigureAwait(false);
                return;
            }
            // 0.6.2 (security read 58, finding 1): fail closed. A guest read under the read prefixes that no snapshot
            // answers (safe mode, a part of the app that is not running) is never handed to the route's own handler,
            // which answers for admins and reader devices without the guest projection and may queue work.
            if (AccessPolicy.GuestSnapshotOnly(path))
            {
                await RetryAsync(context, 503, TimeSpan.FromSeconds(5), "This page is not available right now. Retry shortly.").ConfigureAwait(false);
                return;
            }
        }

        var (place, own) = await _slots.EnterAsync(GuestRequestServices.Identity(context, caller), TimeSpan.FromSeconds(2), context.RequestAborted).ConfigureAwait(false);
        if (place is null)
        {
            // The guest's own requests fill its share: that is the guest's to wait for (429), not a busy app (503).
            await (own ? RetryAsync(context, 429, TimeSpan.FromSeconds(2), "Too many requests from this guest at the same time; wait a moment.")
                : RetryAsync(context, 503, TimeSpan.FromSeconds(2), "AutoSourcarr is busy with other guest requests. Retry shortly.")).ConfigureAwait(false);
            return;
        }
        try { await next(context).ConfigureAwait(false); }
        finally { place.Dispose(); }
    }

    internal static Task RetryAsync(HttpContext context, int status, TimeSpan retry, string detail)
    {
        context.Response.Headers.RetryAfter = Math.Max(1, (int)Math.Ceiling(retry.TotalSeconds)).ToString(CultureInfo.InvariantCulture);
        context.Response.Headers.CacheControl = "no-store";
        return ApiJson.ProblemAsync(context, status, detail);
    }
}

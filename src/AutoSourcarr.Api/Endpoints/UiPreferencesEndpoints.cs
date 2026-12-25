using AutoSourcarr.Api.Http;
using AutoSourcarr.Api.Security;
using AutoSourcarr.Core.Settings;
using AutoSourcarr.Core.Concurrency;
using AutoSourcarr.Core.Persistence;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;

namespace AutoSourcarr.Api.Endpoints;

/// <summary>The 0.4.x path of the UI preferences. 0.6.1 (audit p11d): the same two methods as /api/v1/ui-preferences,
/// so the profile is <see cref="RequestProfile.Of"/> here too and never the 0.4.x header rule.</summary>
public static class UiPreferencesEndpoints
{
    public static RouteGroupBuilder MapUiPreferences(this IEndpointRouteBuilder endpoints, SettingsRepository preferences,
        BoundedWorkScheduler io, Func<AutoSourcarrSettings> settings)
    {
        var group = endpoints.MapGroup("/api/admin/ui-preferences").AddEndpointFilter(new AdminAuthorizationFilter(settings));
        group.MapGet("", (Func<HttpContext, Task<IResult>>)(async context =>
            Results.Json(await UiPreferencesV1Endpoints.ReadAsync(context, settings(), preferences, io).ConfigureAwait(false))));
        group.MapPut("", (Func<HttpContext, Task<IResult>>)(async context =>
            Results.Json(await UiPreferencesV1Endpoints.SaveAsync(context, settings(), preferences, io).ConfigureAwait(false))));
        return group;
    }
}

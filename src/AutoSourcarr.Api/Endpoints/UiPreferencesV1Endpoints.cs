using System.Text.Json.Nodes;
using AutoSourcarr.Api.Http;
using AutoSourcarr.Api.Security;
using AutoSourcarr.Core.Concurrency;
using AutoSourcarr.Core.Persistence;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;

namespace AutoSourcarr.Api.Endpoints;

/// <summary>What the UI preference routes need from the running app (null answers 503).</summary>
public sealed class UiPreferencesV1Services
{
    public required SettingsRepository Preferences { get; init; }
    public required BoundedWorkScheduler Io { get; init; }
}

/// <summary>
/// Phase 11 (port-map UiPreferencesEndpoints): the per-user UI preferences of 0.4.x <c>/api/admin/ui-preferences</c>
/// under /api/v1. 0.4.x keyed them by the proxy identity (Remote-User, else "local:default"); 0.5.0 keys them by the
/// signed-in account, so every account (guests too) keeps its own layout. Guests may read and change only their own
/// preferences; reader devices and scripts have no UI and are refused. Proxy headers never grant access here.
/// 0.6.1 (audit p11d): whose profile a request works in is <see cref="RequestProfile.Of"/> alone (the table is there);
/// the old /api/admin path runs the same two methods, so it cannot decide differently.
/// </summary>
internal static class UiPreferencesV1Endpoints
{
    internal const string NoProfile = "Reader and script keys have no UI preferences.";

    internal static void Map(RouteGroupBuilder group, ApiV1Services api, ApiJsonContext json, UiPreferencesV1Services? services)
    {
        IResult Problem(int status, string detail) => Results.Json(new ProblemResponse(detail), json.ProblemResponse, statusCode: status);
        IResult Unavailable() => Problem(503, "UI preferences are not available in this host.");

        group.MapGet("/ui-preferences", (Func<HttpContext, Task<IResult>>)(async context =>
            {
                context.Response.Headers.CacheControl = "no-store";
                if (services is null) return Unavailable();
                try { return Results.Json(await ReadAsync(context, api.Settings(), services.Preferences, services.Io).ConfigureAwait(false), json.JsonObject); }
                catch (ApiProblem error) { return Problem(error.StatusCode, error.Message); }
            }))
            .WithName("getUiPreferences")
            .WithSummary("Your UI preferences (layout, sorting, columns, theme) and whose profile they are: the signed-in account, else the proxy identity.")
            .Produces<JsonObject>(StatusCodes.Status200OK)
            .Produces<ProblemResponse>(StatusCodes.Status403Forbidden)
            .Produces<ProblemResponse>(StatusCodes.Status503ServiceUnavailable);

        group.MapPut("/ui-preferences", (Func<HttpContext, Task<IResult>>)(async context =>
            {
                if (services is null) return Unavailable();
                try { return Results.Json(await SaveAsync(context, api.Settings(), services.Preferences, services.Io).ConfigureAwait(false), json.JsonObject); }
                catch (ApiProblem error) { return Problem(error.StatusCode, error.Message); }
            }))
            .WithName("saveUiPreferences")
            .WithSummary("Merge changed UI preferences into your profile (body: values {name: value}); at most 64 KiB per profile.")
            .Accepts<JsonObject>("application/json")
            .Produces<JsonObject>(StatusCodes.Status200OK)
            .Produces<ProblemResponse>(StatusCodes.Status400BadRequest)
            .Produces<ProblemResponse>(StatusCodes.Status403Forbidden)
            .Produces<ProblemResponse>(StatusCodes.Status503ServiceUnavailable);
    }

    /// <summary>GET for both paths. Throws <see cref="ApiProblem"/> 403 for a caller without a profile.</summary>
    internal static async Task<JsonObject> ReadAsync(HttpContext context, Core.Settings.AutoSourcarrSettings settings, SettingsRepository preferences, BoundedWorkScheduler io)
    {
        var profile = RequestProfile.For(context, settings) ?? throw new ApiProblem(403, NoProfile);
        var values = await io.RunAsync(() =>
        {
            var own = preferences.UserPreferences(profile.Key);
            // The owner inherits the single 0.4.x profile until they save their own.
            return own.Count == 0 && profile.InheritsLegacy ? preferences.UserPreferences(RequestProfile.LocalKey) : own;
        }, context.RequestAborted).ConfigureAwait(false);
        return profile.Response(context, settings, values);
    }

    /// <summary>PUT for both paths. Throws <see cref="ApiProblem"/>: 403 without a profile, 422 and 400 for the body.</summary>
    internal static async Task<JsonObject> SaveAsync(HttpContext context, Core.Settings.AutoSourcarrSettings settings, SettingsRepository preferences, BoundedWorkScheduler io)
    {
        var profile = RequestProfile.For(context, settings) ?? throw new ApiProblem(403, NoProfile);
        var body = await ApiJson.ReadObjectAsync(context.Request, 512 * 1024).ConfigureAwait(false);
        if (body.ContainsKey("values") && body["values"] is not JsonObject) throw new ApiProblem(422, "values must be an object");
        var incoming = body["values"] as JsonObject ?? new JsonObject();
        JsonObject values;
        try
        {
            values = await io.RunAsync(() =>
            {
                // First save of an inheriting owner: keep the 0.4.x values that this save does not change.
                if (profile.InheritsLegacy && preferences.UserPreferences(profile.Key).Count == 0)
                {
                    var legacy = preferences.UserPreferences(RequestProfile.LocalKey);
                    if (legacy.Count > 0) preferences.SetUserPreferences(profile.Key, legacy, merge: false);
                }
                return preferences.SetUserPreferences(profile.Key, incoming);
            }, context.RequestAborted).ConfigureAwait(false);
        }
        catch (ArgumentException error) { throw new ApiProblem(400, error.Message); }
        return profile.Response(context, settings, values);
    }
}

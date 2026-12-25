using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.Json.Serialization;
using AutoSourcarr.Api.Http;
using AutoSourcarr.Api.Security;
using AutoSourcarr.Core.Catalogue;
using AutoSourcarr.Core.Diagnostics;
using AutoSourcarr.Core.Jobs;
using AutoSourcarr.Core.Persistence;
using AutoSourcarr.Core.Settings;
using Microsoft.Data.Sqlite;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using Microsoft.Extensions.DependencyInjection;

namespace AutoSourcarr.Api.Endpoints;

/// <summary>One setting on the Settings page. Secret values are never returned; <c>is_set</c> says whether one exists.</summary>
public sealed record SettingItem(
    string Key, string Label, string Description, string Group, string Type, string? Value, bool Secret, bool IsSet,
    string? Default, string ComposeVariable, bool ComposeRecommended, bool OverriddenByEnvironment, string? WizardStep,
    bool Advanced, double? Minimum, double? Maximum, IReadOnlyList<SettingChoice> Choices, bool Editable, bool SavedInApp, string? Problem);

public sealed record SettingsGroup(string Name, IReadOnlyList<SettingItem> Items);

public sealed record SettingsOverview(string Revision, bool ConfigFileExists, IReadOnlyList<SettingsGroup> Groups);

public sealed record SettingsSaveRequest(string Revision, Dictionary<string, JsonElement> Values);

public sealed record SettingChangeItem(string Section, string Key, string Kind, bool Secret);

public sealed record SettingsSaveResponse(string Revision, IReadOnlyList<SettingChangeItem> Changes, IReadOnlyList<string> ChangedKeys,
    bool RestartRequired, IReadOnlyList<string> OverriddenByEnvironment, string Message);

public sealed record SettingsSchemaResponse(IReadOnlyList<SettingSchemaEntry> Settings);

/// <summary>Result of the one-time autosourcarr.env → config.json conversion (key names only).</summary>
public sealed record ConversionSummary(
    bool Converted,
    string? ConvertedAt,
    string? BackupDirectory,
    IReadOnlyList<string> SettingKeys,
    IReadOnlyList<string> SourceHostKeys,
    IReadOnlyList<string> ExtraKeys,
    IReadOnlyList<string> EncryptedKeys,
    IReadOnlyList<string> InvalidKeys,
    IReadOnlyList<string> KeysWithoutValue);

public sealed record UpdateNoticeResponse(bool Present, UpdateNotice? Notice);

public sealed record SetupView(bool Completed, string Revision, IReadOnlyList<JsonObject> Fields, JsonObject? Cleanup,
    bool RestartRequired, bool Integrated, bool CanRestart, ReaderConfigResult ReaderBuild,
    // 0.6.0 first-boot setup. Revision above is the config.json revision; these describe the setup itself.
    int SetupRevision, int? CompletedRevision, IReadOnlyList<SetupRevisionNote> Changes, bool Fresh, bool Ask,
    // Forwarded: this request carried forwarding headers, so a reverse proxy is in front; only then is the address it
    // came from (RemoteAddress) given, as information. InstanceId: this run of the app, so progress the browser kept
    // for another instance on the same address is not resumed.
    bool Forwarded, string? RemoteAddress, string InstanceId);

public sealed record SetupDismissRequest(int Revision);

public sealed record SetupDismissResponse(bool Dismissed, int SetupRevision);

public sealed record SetupFinishRequest(string Revision, string Transaction, Dictionary<string, JsonElement>? Changes);

public sealed record SetupFinishResponse(bool Completed, IReadOnlyList<string> Changed, bool RestartRequired, string Transaction,
    ReaderConfigResult ReaderBuild, bool CanRestart, IReadOnlyList<SettingChangeItem> Changes);



public sealed record RestartResponse(bool Restarting);

public sealed record ConfigView(string SourceSuwayomiUrl, string AutosourcarrPublicUrl, string MainSuwayomiUrl, double AutoMatchThreshold,
    double FederatedSourceTimeout, double FederatedOverallTimeout, IReadOnlyList<string> SourceLanguages, bool MetadataIdentityEnabled,
    IReadOnlyList<string> MetadataIdentityProviders, bool MetadataIdentityIncludeAdult, bool AdminTokenRequired);

public sealed record DatabaseStorageView(string ActiveDir, string? ConfiguredDir, long CatalogBytes, long OriginsBytes, long Bytes,
    bool MoveAvailable, string MoveNote, JsonObject? PendingRelocation);

public sealed record ProblemResponse(string Detail);

public sealed record DatabaseMoveRequest(string Path);

public sealed record DatabaseMoveResponse(string FromDirectory, string TargetDirectory, long CatalogBytes, long OriginsBytes, string Message);

/// <summary>The move was accepted and runs as a job; follow it in the task list (or the event stream) by <c>task_id</c>.</summary>
public sealed record DatabaseMoveQueued(string TaskId, string TargetDirectory, string Message);

public sealed record ErrorsClearRequest(bool? ResolvedOnly);

public sealed record ErrorsClearResponse(int Cleared);

public sealed record TaskActionResponse(string TaskId, string State, string Message);

[JsonSourceGenerationOptions(PropertyNamingPolicy = JsonKnownNamingPolicy.SnakeCaseLower)]
[JsonSerializable(typeof(SettingsOverview))]
[JsonSerializable(typeof(SettingsSaveRequest))]
[JsonSerializable(typeof(SettingsSaveResponse))]
[JsonSerializable(typeof(SettingsSchemaResponse))]
[JsonSerializable(typeof(ConversionSummary))]
[JsonSerializable(typeof(UpdateNoticeResponse))]
[JsonSerializable(typeof(SetupView))]
[JsonSerializable(typeof(SetupFinishRequest))]
[JsonSerializable(typeof(SetupDismissRequest))]
[JsonSerializable(typeof(SetupDismissResponse))]
[JsonSerializable(typeof(SetupFinishResponse))]
[JsonSerializable(typeof(RestartResponse))]
[JsonSerializable(typeof(ConfigView))]
[JsonSerializable(typeof(DatabaseStorageView))]
[JsonSerializable(typeof(DatabaseMoveRequest))]
[JsonSerializable(typeof(DatabaseMoveResponse))]
[JsonSerializable(typeof(DatabaseMoveQueued))]
[JsonSerializable(typeof(ErrorsClearRequest))]
[JsonSerializable(typeof(ErrorsClearResponse))]
[JsonSerializable(typeof(TaskActionResponse))]
[JsonSerializable(typeof(RuntimeMetricsSnapshot))]
[JsonSerializable(typeof(JsonObject))]
[JsonSerializable(typeof(ProblemResponse))]
[JsonSerializable(typeof(string))]
public sealed partial class ApiJsonContext : JsonSerializerContext;

/// <summary>What the typed /api/v1 endpoints need; tests and the OpenAPI generator pass stand-ins.</summary>
public sealed class ApiV1Services
{
    public ApiV1Services(Func<AutoSourcarrSettings> settings, string configurationRoot, ConversionReport? conversion,
        IReadOnlyDictionary<string, string?>? environment = null, Action<IReadOnlyDictionary<string, string?>>? registerSecrets = null,
        CatalogueStatusStats? status = null, Action? stop = null, Func<bool>? bundledImage = null,
        Func<CancellationToken, Task<JsonObject>>? health = null, Func<DatabasePaths>? databasePaths = null,
        Func<string, DatabaseMoveResult>? moveDatabase = null)
    {
        Health = health;
        DatabasePaths = databasePaths;
        MoveDatabase = moveDatabase;
        Settings = settings;
        ConfigurationRoot = configurationRoot;
        Conversion = conversion;
        Environment = environment ?? new Dictionary<string, string?>(StringComparer.Ordinal);
        Editor = new SettingsEditor(configurationRoot, settings, Environment, registerSecrets);
        Status = status;
        Stop = stop;
        BundledImage = bundledImage ?? (() => File.Exists("/opt/autosourcarr-image-version"));
    }

    public Func<AutoSourcarrSettings> Settings { get; }
    public string ConfigurationRoot { get; }
    public ConversionReport? Conversion { get; }
    public IReadOnlyDictionary<string, string?> Environment { get; }
    public SettingsEditor Editor { get; }
    public CatalogueStatusStats? Status { get; }
    public Func<CancellationToken, Task<JsonObject>>? Health { get; }
    public Func<DatabasePaths>? DatabasePaths { get; }
    public Func<string, DatabaseMoveResult>? MoveDatabase { get; }
    /// <summary>Checks a move target before the move is queued (absolute, mounted, empty, writable, not linked).</summary>
    public Func<string, string>? CheckDatabaseTarget { get; init; }

    /// <summary>0.6.0: the id of this run (RuntimeIdentity.InstanceId, as in /api/v1/health); empty in hosts without one.</summary>
    public string InstanceId { get; init; } = "";
    /// <summary>Phase 3: the task list, job queue, single event stream, grouped errors and diagnostics download.</summary>
    public TaskRegistry? Tasks { get; init; }
    /// <summary>Source engine, browser, attention and compatibility routes (phase 4); null answers 503.</summary>
    public SourceRuntimeServices? SourceRuntime { get; init; }
    /// <summary>Accounts, keys, sign-in and security log (phase 5); null answers 503.</summary>
    public AutoSourcarr.Api.Security.AccessControlServices? Access { get; init; }
    /// <summary>Source list, groups, choices and preferences (phase 6); null answers 503.</summary>
    public SourceServices? Sources { get; init; }
    /// <summary>Orphan sources and the source-maintenance inventory routes (phase 6d); null answers 503.</summary>
    public SourceInventoryServices? SourceInventory { get; init; }
    /// <summary>Domain-migration repair and rollback (phase 6e); null answers 503.</summary>
    public SourceRepairServices? SourceRepair { get; init; }
    /// <summary>0.5.4: the update notice (newer published version and its changes); null answers 503.</summary>
    public AutoSourcarr.Core.Updates.ReleaseUpdates? Updates { get; init; }
    /// <summary>The /source-maintenance repair routes: raw-code storage, runner check, feedback folder (phase 6); null answers 503 where needed.</summary>
    public RepairV1Services? Repair { get; init; }
    /// <summary>The main-library (Subbed) route (phase 6); null answers 503.</summary>
    public LibraryV1Services? Library { get; init; }
    /// <summary>The Connections menu: external services, their tests and last results (phase 7); null answers 503.</summary>
    public ConnectionsV1Services? Connections { get; init; }
    /// <summary>Phase 8 matching: titles, manual search, presets and policies (8A); null answers 503.</summary>
    public MatchingTitlesV1Services? MatchingTitles { get; init; }
    /// <summary>Phase 8 manual decisions and the decision log (8B); null answers 503.</summary>
    public ManualDecisionsV1Services? ManualDecisions { get; init; }
    /// <summary>Phase 8 catalogue maintenance: resets, entry deletion, record detach/promote (8B); null answers 503.</summary>
    public MaintenanceV1Services? Maintenance { get; init; }
    /// <summary>Phase 8 duplicate review and automatic merging (8C); null answers 503.</summary>
    public AutoSourcarr.Core.Matching.Duplicates.DuplicateMatching? Duplicates { get; init; }
    /// <summary>Phase 8 mixed entries and editions (8D); null answers 503.</summary>
    public MixedEntriesV1Services? MixedEntries { get; init; }
    /// <summary>Phase 8 tag synonyms (8D); null answers 503.</summary>
    public TagSynonymsV1Services? TagSynonyms { get; init; }
    /// <summary>Phase 8 review workbench and policy simulator (8E); null answers 503.</summary>
    public ReviewV1Services? Review { get; init; }
    /// <summary>Phase 9 catalogue sharing, portable identities and the compatibility list (9B); null answers 503.</summary>
    public CatalogueSharingV1Services? CatalogueSharing { get; init; }
    /// <summary>Phase 9 per-field metadata with overrides (9C); null answers 503.</summary>
    public MetadataV1Services? Metadata { get; init; }
    /// <summary>Phase 9 catalogue-wide discovery jobs: feeds, sparse metadata, additional records, Subbed search (9C); null answers 503.</summary>
    public DiscoveryV1Services? Discovery { get; init; }
    /// <summary>Phase 9 backup imports and the Suwayomi library plan import (9A); null answers 503.</summary>
    public ImportsV1Services? Imports { get; init; }
    /// <summary>Phase 10 chapters: lists, details, candidate review, quality, refresh (10A); null answers 503.</summary>
    public ChaptersV1Services? Chapters { get; init; }
    /// <summary>Phase 10 serving: gallery policies and layout, quality upgrades, serving profiles (10A); null answers 503.</summary>
    public ServingV1Services? Serving { get; init; }
    /// <summary>Phase 10 CBZ library, download queue and activity history (10B); null answers 503.</summary>
    public LibraryDownloadsV1Services? LibraryDownloads { get; init; }
    /// <summary>Phase 10 catalogue views, cover hints, metadata refresh and identity (10C); null answers 503.</summary>
    public CatalogueV1Services? CatalogueViews { get; init; }
    /// <summary>Phase 10 tag catalogue and tag review (10C); null answers 503.</summary>
    public TagsV1Services? Tags { get; init; }
    /// <summary>Phase 10 reader extension repository, setup links and per-source downloads (10D); null answers 503.</summary>
    public ReaderExtensionServices? ReaderExtension { get; init; }
    /// <summary>Phase 11 per-account UI preferences (port-map UiPreferencesEndpoints); null answers 503.</summary>
    public UiPreferencesV1Services? UiPreferences { get; init; }
    /// <summary>Phase 11 Status page internal services (the app's own parts); null answers 503.</summary>
    public Func<JsonObject>? InternalServices { get; init; }
    /// <summary>Phase 12 backups, restore, update rollback (SET-8/9) and old-file removal (SET-3); null answers 503.</summary>
    public BackupV1Services? Backups { get; init; }
    /// <summary>0.6.1 notifications (SET-11); null answers 503. Settable: joined after either start path (normal or safe mode).</summary>
    public NotificationsV1Services? Notifications { get; set; }
    /// <summary>0.6.1 web push (SET-11 part 2, UI-15); null answers 503. Settable for the same reason.</summary>
    public PushV1Services? Push { get; set; }
    /// <summary>0.6.2 guest access by invite and the cached guest reads (GST-1, GST-2, PERF-11); null answers 503. Settable for the same reason.</summary>
    public GuestsV1Services? Guests { get; set; }
    /// <summary>0.6.2 guest reports and "my requests and reports" (GST-5, GST-8); null answers 503. Settable for the same reason.</summary>
    public ReportsV1Services? Reports { get; set; }
    /// <summary>0.6.2 guest requests and request limits (GST-3, GST-4); null answers 503. Settable for the same reason.</summary>
    public RequestsV1Services? Requests { get; set; }
    /// <summary>0.6.2 guest votes on duplicates and find-and-merge (GST-6, GST-7); null answers 503. Settable for the same reason.</summary>
    public VotesV1Services? Votes { get; set; }
    public JobQueue? Jobs { get; init; }
    public EventStream? Events { get; init; }
    public ErrorRegistry? Errors { get; init; }
    public DiagnosticExporter? Diagnostics { get; init; }
    /// <summary>Safe replays of interrupted tasks by task kind (0.4.x: read-only library observations only).</summary>
    public IReadOnlyDictionary<string, Func<TaskRecord, CancellationToken, Task<JsonObject>>> SafeRetries { get; init; } =
        new Dictionary<string, Func<TaskRecord, CancellationToken, Task<JsonObject>>>(StringComparer.Ordinal);
    /// <summary>Heartbeat interval of the event stream (comment line; keeps proxies from closing an idle stream).</summary>
    public TimeSpan EventHeartbeat { get; init; } = TimeSpan.FromSeconds(15);
    public Action? Stop { get; }
    public Func<bool> BundledImage { get; }
    internal int Restarting;

    public bool CanRestart => Stop is not null && BundledImage() && Settings().AppServicesMode == "integrated";

    public SettingsOverview Overview()
    {
        var revision = Editor.Revision();
        var saved = Editor.SavedSettings();
        var effective = Editor.Effective();
        var managed = Editor.ManagedKeys();
        var groups = SettingsSchema.Entries
            .GroupBy(entry => entry.Group)
            .OrderBy(group => group.Key, StringComparer.Ordinal)
            .Select(group => new SettingsGroup(group.Key, group.OrderBy(entry => entry.Key, StringComparer.Ordinal).Select(entry =>
            {
                var value = effective.GetValueOrDefault(entry.Key);
                var overridden = Environment.GetValueOrDefault(entry.Key) is not null && !managed.Contains(entry.Key);
                return new SettingItem(entry.Key, entry.Label, entry.Description, entry.Group, entry.Type,
                    entry.Secret ? null : value, entry.Secret, entry.Secret ? !string.IsNullOrEmpty(value) : saved.ContainsKey(entry.Key),
                    entry.Default, entry.ComposeVariable, entry.ComposeRecommended, overridden,
                    entry.WizardStep, entry.Advanced, entry.Minimum, entry.Maximum, entry.Choices, entry.Editable, managed.Contains(entry.Key),
                    entry.Secret ? null : Problem(entry, value));
            }).ToArray()))
            .ToArray();
        return new(revision, new ConfigStore(ConfigurationRoot).Exists, groups);
    }

    /// <summary>A value that the Settings page would refuse, e.g. a Compose variable outside the schema's limits.</summary>
    private static string? Problem(SettingSchemaEntry entry, string? value)
    {
        if (string.IsNullOrEmpty(value) || entry.Type is "url" or "translation" or "path")
            return null; // addresses and folders are checked where they are used; empty is allowed there
        try
        {
            using var document = JsonDocument.Parse(JsonSerializer.Serialize(value, ApiJsonContext.Default.String));
            SettingsEditor.Normalize(entry, document.RootElement);
            return null;
        }
        catch (SettingsValidationException error) { return error.Message; }
    }

    public ConversionSummary ConversionSummary() => (Conversion ?? EnvConversion.Saved(ConfigurationRoot)) is { } report
        ? new(true, report.ConvertedAt, report.BackupDirectory, report.SettingKeys, report.SourceHostKeys, report.ExtraKeys,
            report.EncryptedKeys, report.InvalidKeys, report.KeysWithoutValue)
        : new(false, null, null, [], [], [], [], [], []);

    /// <summary>
    /// 0.6.0: fresh = setup was never finished (the full-page setup opens); ask = it was finished at an older
    /// revision that the owner has not declined yet (a notice offers it, with the changes since then).
    /// </summary>
    public SetupView Setup(string? remoteAddress = null, bool forwarded = false)
    {
        var revision = Editor.Revision();
        var effective = Editor.Effective();
        var state = Editor.SetupState();
        var fields = new List<JsonObject>();
        foreach (var (key, definition) in SetupFields.ByKey.OrderBy(pair => SetupOrder(pair.Key)))
        {
            var field = JsonNode.Parse(definition.GetRawText())!.AsObject();
            if (key == SettingsEditor.ExtensionStores)
                field["value"] = new JsonArray(Editor.ExtensionRepositories().Select(url => (JsonNode?)JsonValue.Create(url)).ToArray());
            else
            {
                var text = effective.GetValueOrDefault(key) ?? "";
                var kind = field["kind"]?.GetValue<string>();
                if (kind == "secret")
                {
                    field["value"] = "";
                    field["configured"] = text.Length > 0;
                }
                else field["value"] = kind switch
                {
                    "boolean" => text is "true" or "1" or "yes" or "on",
                    "integer" => long.TryParse(text, System.Globalization.NumberStyles.Integer, System.Globalization.CultureInfo.InvariantCulture, out var whole) ? whole : 0,
                    "number" => double.TryParse(text, System.Globalization.NumberStyles.Float, System.Globalization.CultureInfo.InvariantCulture, out var number) ? number : 0,
                    _ => text
                };
            }
            fields.Add(field);
        }
        var completed = SetupRevisions.Completed(state);
        return new(state?.Completed == true, revision, fields, state?.Completed == true ? Backups?.Cleanup?.Last() : null, state?.RestartRequired == true,
            Settings().AppServicesMode == "integrated", CanRestart, Reader(effective),
            SetupRevisions.Current, completed, SetupRevisions.Since(completed ?? 0), completed is null,
            SetupRevisions.Seen(state) is { } seen && seen < SetupRevisions.Current, forwarded, forwarded ? remoteAddress : null, InstanceId);
    }

    public ReaderConfigResult Reader(IReadOnlyDictionary<string, string?> values) => ReaderConfigCheck.Evaluate(values,
        allowInsecure: Environment.GetValueOrDefault("AUTOSOURCARR_ALLOW_INSECURE_READER_API") == "1",
        readerKeys: Access?.Accounts.Keys().Any(key => key.Kind == "reader" && !key.Revoked) == true);

    /// <summary>0.6.0: the Status page's reader-access check (replaces the 0.4.x build pre-flight there).</summary>
    public ReaderAccessResult ReaderAccess() => ReaderConfigCheck.Access(Settings().AutosourcarrPublicUrl,
        Settings().AutosourcarrReaderApiToken, Access?.Accounts.Keys().Any(key => key.Kind == "reader" && !key.Revoked) == true);

    public ConfigView Config()
    {
        var settings = Settings();
        var providers = settings.MetadataIdentityProviders.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
            .Select(provider => provider.ToLowerInvariant()).Distinct(StringComparer.Ordinal).ToArray();
        return new(settings.EffectiveSourceUrl, settings.AutosourcarrPublicUrl, settings.MainSuwayomiUrl, settings.AutoMatchThreshold,
            settings.FederatedSourceTimeout, settings.FederatedOverallTimeout, settings.AllowedLanguages.Order(StringComparer.Ordinal).ToArray(),
            settings.MetadataIdentityEnabled, providers, settings.MetadataIdentityIncludeAdult, settings.AdminToken.Length > 0);
    }

    public DatabaseStorageView DatabaseStorage()
    {
        var settings = Settings();
        var paths = DatabasePaths?.Invoke() ?? Core.Persistence.DatabasePaths.Resolve(settings);
        static long Size(string path) => new[] { path, path + "-wal", path + "-shm" }.Where(File.Exists).Sum(file => new FileInfo(file).Length);
        var catalog = Size(paths.Catalog);
        var origins = Size(paths.Origins);
        var available = MoveDatabase is not null;
        return new(paths.Directory, settings.DatabaseDir, catalog, origins, catalog + origins, available,
            available
                ? "Enter an absolute folder mounted into this container. AutoSourcarr pauses database work, copies and checks both databases, then switches to them; the old files stay as a safety copy."
                : "Moving the databases is not available in this host.",
            null);
    }

    private static int SetupOrder(string key)
    {
        var index = 0;
        foreach (var name in SetupFields.ByKey.Keys)
        {
            if (name == key)
                return index;
            index++;
        }
        return index;
    }
}

/// <summary>Marks endpoints that belong to the typed /api/v1 contract described by openapi.json.</summary>
public sealed class ApiContractMetadata
{
    public static ApiContractMetadata Instance { get; } = new();
    private ApiContractMetadata() { }
}

public static class ApiV1Endpoints
{
    /// <summary>0.6.0: headers a reverse proxy adds; the setup only reports whether one of them was there.</summary>
    private static readonly string[] ForwardingHeaders = ["X-Forwarded-For", "X-Forwarded-Proto", "X-Forwarded-Host", "Forwarded", "X-Real-IP"];

    public static RouteGroupBuilder MapApiV1(this IEndpointRouteBuilder endpoints, ApiV1Services services)
    {
        var group = endpoints.MapGroup("/api/v1")
            .AddEndpointFilter(new AdminAuthorizationFilter(services.Settings))
            .WithMetadata(ApiContractMetadata.Instance);
        var json = ApiJsonContext.Default;

        group.MapGet("/settings", (Func<HttpContext, IResult>)(_ => Results.Json(services.Overview(), json.SettingsOverview)))
            .WithName("getSettings")
            .WithSummary("Effective settings grouped as on the Settings page; secret values are hidden.")
            .Produces<SettingsOverview>(StatusCodes.Status200OK);

        group.MapPut("/settings", (Func<HttpContext, Task<IResult>>)(async context =>
            {
                // 0.6.1 (audit s41): read before the body, which can be sent slowly; the gate below compares it under the account lock.
                var epoch = MaintenanceV1Endpoints.ArrivalEpoch(context, services.Access?.Accounts);
                var body = await Read(context, json.SettingsSaveRequest).ConfigureAwait(false);
                if (body?.Values is null || body.Revision is null) return Problem(400, "Send the revision and the changed values.");
                return GatedSave(context, services, epoch, body.Values, () => Guarded(() =>
                {
                    var result = services.Editor.Save(body.Values, body.Revision);
                    NotificationSwitchLog(context, services, result.ChangedKeys);
                    RequestsV1Endpoints.SettingsLog(context, services, result.ChangedKeys); // 0.6.2 (GST-3, GST-4)
                    var message = result.ChangedKeys.Count == 0 ? "Nothing changed."
                        : "Saved to config.json. Restart AutoSourcarr to apply the changes."
                          + (result.OverriddenByEnvironment.Count > 0 ? " Some of them are overridden by Compose variables and stay without effect until those are removed: " + string.Join(", ", result.OverriddenByEnvironment) + "." : "");
                    return Results.Json(new SettingsSaveResponse(result.Revision, Changes(result), result.ChangedKeys, result.RestartRequired,
                        result.OverriddenByEnvironment, message), json.SettingsSaveResponse);
                }));
            }))
            .WithName("saveSettings")
            .WithSummary("Save changed settings to config.json. Null resets a setting to its default; an empty secret removes it.")
            .Accepts<SettingsSaveRequest>("application/json")
            .Produces<SettingsSaveResponse>(StatusCodes.Status200OK)
            .Produces<ProblemResponse>(StatusCodes.Status400BadRequest)
            .Produces<ProblemResponse>(StatusCodes.Status409Conflict);

        group.MapGet("/settings/schema", (Func<HttpContext, IResult>)(_ =>
                Results.Json(new SettingsSchemaResponse(SettingsSchema.Entries), json.SettingsSchemaResponse)))
            .WithName("getSettingsSchema")
            .WithSummary("The settings schema: name, type, default, description, secret, Compose variable and wizard step.")
            .Produces<SettingsSchemaResponse>(StatusCodes.Status200OK);

        group.MapGet("/settings/conversion", (Func<HttpContext, IResult>)(_ =>
                Results.Json(services.ConversionSummary(), json.ConversionSummary)))
            .WithName("getSettingsConversion")
            .WithSummary("What this start converted from autosourcarr.env to config.json.")
            .Produces<ConversionSummary>(StatusCodes.Status200OK);

        group.MapGet("/settings/update-notice", (Func<HttpContext, IResult>)(_ =>
            {
                var notice = UpdateNotices.Current(services.ConfigurationRoot);
                return Results.Json(new UpdateNoticeResponse(notice is not null, notice), json.UpdateNoticeResponse);
            }))
            .WithName("getUpdateNotice")
            .WithSummary("What the last update changed in your settings, until dismissed.")
            .Produces<UpdateNoticeResponse>(StatusCodes.Status200OK);

        group.MapPost("/settings/update-notice/dismiss", (Func<HttpContext, IResult>)(_ =>
            {
                UpdateNotices.Dismiss(services.ConfigurationRoot);
                return Results.Json(new UpdateNoticeResponse(false, null), json.UpdateNoticeResponse);
            }))
            .WithName("dismissUpdateNotice")
            .WithSummary("Hide the update notice.")
            .Produces<UpdateNoticeResponse>(StatusCodes.Status200OK);

        group.MapGet("/system/update", (Func<HttpContext, IResult>)(context =>
            {
                context.Response.Headers.CacheControl = "no-store";
                if (services.Updates is not { } updates) return Results.Json(new JsonObject { ["detail"] = "The update check is not running." }, statusCode: 503);
                var settings = services.Settings();
                return Results.Json(updates.Json(settings.UpdateCheckEnabled, settings.UpdateImageTag));
            }))
            .WithName("getReleaseUpdate")
            .WithSummary("0.5.4: whether a newer AutoSourcarr version is published, what changed since this version and how to update.")
            .Produces<JsonObject>(StatusCodes.Status200OK);

        group.MapPost("/system/update/check", (Func<HttpContext, Task<IResult>>)(async context =>
            {
                if (services.Updates is not { } updates) return Results.Json(new JsonObject { ["detail"] = "The update check is not running." }, statusCode: 503);
                using var timeout = CancellationTokenSource.CreateLinkedTokenSource(context.RequestAborted);
                timeout.CancelAfter(TimeSpan.FromSeconds(45));
                try { await updates.CheckAsync(timeout.Token).ConfigureAwait(false); }
                catch (OperationCanceledException) when (!context.RequestAborted.IsCancellationRequested) { }
                var settings = services.Settings();
                return Results.Json(updates.Json(settings.UpdateCheckEnabled, settings.UpdateImageTag));
            }))
            .WithName("checkReleaseUpdate")
            .WithSummary("0.5.4: check for a newer version now.")
            .Produces<JsonObject>(StatusCodes.Status200OK);

        group.MapPost("/system/update/dismiss", (Func<HttpContext, IResult>)(_ =>
            {
                if (services.Updates is not { } updates) return Results.Json(new JsonObject { ["detail"] = "The update check is not running." }, statusCode: 503);
                var settings = services.Settings();
                var state = updates.Json(settings.UpdateCheckEnabled, settings.UpdateImageTag);
                if (state["latest"]?.GetValue<string>() is { Length: > 0 } latest) updates.Dismiss(latest);
                return Results.Json(updates.Json(settings.UpdateCheckEnabled, settings.UpdateImageTag));
            }))
            .WithName("dismissReleaseUpdate")
            .WithSummary("0.5.4: hide the update notice until a later version is published.")
            .Produces<JsonObject>(StatusCodes.Status200OK);

        group.MapGet("/setup", (Func<HttpContext, IResult>)(context =>
            {
                context.Response.Headers.CacheControl = "no-store";
                // The address this request came from, as the app sees it: the hint for AUTH_TRUSTED_PROXIES in the setup.
                var remote = context.Connection.RemoteIpAddress is { } address ? (address.IsIPv4MappedToIPv6 ? address.MapToIPv4() : address).ToString() : null;
                // Only the presence of forwarding headers is reported, never what they say.
                var forwarded = ForwardingHeaders.Any(context.Request.Headers.ContainsKey);
                return Guarded(() => Results.Json(services.Setup(remote, forwarded), json.SetupView));
            }))
            .WithName("getSetup")
            .WithSummary("Setup state: the setup revision, the one this instance completed, what changed since (changes), fresh and ask; plus the settings fields with their current values (secrets show only whether one is saved).")
            .Produces<SetupView>(StatusCodes.Status200OK);

        group.MapPost("/setup/dismiss", (Func<HttpContext, Task<IResult>>)(async context =>
            {
                context.Response.Headers.CacheControl = "no-store";
                var body = await Read(context, json.SetupDismissRequest).ConfigureAwait(false);
                if (body is null) return Problem(400, "Send the setup revision the notice was for.");
                return Guarded(() => services.Editor.DismissSetup(body.Revision)
                    ? Results.Json(new SetupDismissResponse(true, SetupRevisions.Current), json.SetupDismissResponse)
                    : Problem(409, "Setup was never finished on this instance, so there is no notice to hide."));
            }))
            .WithName("dismissSetupNotice")
            .WithSummary("0.6.0: remember \"Not now\" for the notice of a changed setup; it stays hidden until the setup changes again.")
            .Accepts<SetupDismissRequest>("application/json")
            .Produces<SetupDismissResponse>(StatusCodes.Status200OK)
            .Produces<ProblemResponse>(StatusCodes.Status400BadRequest)
            .Produces<ProblemResponse>(StatusCodes.Status409Conflict);

        group.MapPost("/setup/finish", (Func<HttpContext, Task<IResult>>)(async context =>
            {
                context.Response.Headers.CacheControl = "no-store";
                var epoch = MaintenanceV1Endpoints.ArrivalEpoch(context, services.Access?.Accounts);
                var body = await Read(context, json.SetupFinishRequest).ConfigureAwait(false);
                if (body?.Revision is null || body.Transaction is null) return Problem(400, "Send the revision, a request id and the changes.");
                var changes = body.Changes ?? new Dictionary<string, JsonElement>();
                if (changes.Keys.Any(key => !SetupFields.ByKey.ContainsKey(key))) return Problem(400, "Setup contains an unsupported setting.");
                return GatedSave(context, services, epoch, changes, () => Guarded(() =>
                {
                    var result = services.Editor.Save(changes, body.Revision, body.Transaction);
                    NotificationSwitchLog(context, services, result.ChangedKeys);
                    // SET-3: the 0.4.x cleanup_after_setup; the app's own old files move to the trash (never blocks setup).
                    if (services.Backups?.Cleanup is { } cleanup)
                    {
                        // The wizard polls the status: "pending" until this run finishes, never the previous run's result.
                        cleanup.MarkPending("setup");
                        _ = Task.Run(() => { try { cleanup.RunAutomatic("setup"); } catch (Exception error) when (error is not OutOfMemoryException) { _ = error; } });
                    }
                    return Results.Json(new SetupFinishResponse(true, result.ChangedKeys, result.RestartRequired, body.Transaction,
                        services.Reader(services.Editor.Effective()), services.CanRestart, Changes(result)), json.SetupFinishResponse);
                }));
            }))
            .WithName("finishSetup")
            .WithSummary("Save the wizard's changes to config.json in one step; a repeated request id returns the first result.")
            .Accepts<SetupFinishRequest>("application/json")
            .Produces<SetupFinishResponse>(StatusCodes.Status200OK)
            .Produces<ProblemResponse>(StatusCodes.Status400BadRequest)
            .Produces<ProblemResponse>(StatusCodes.Status409Conflict);

        group.MapPost("/setup/restart", (Func<HttpContext, IResult>)(context =>
            {
                context.Response.Headers.CacheControl = "no-store";
                if (!services.CanRestart)
                    return Problem(409, "Restart this AutoSourcarr service from your container manager to apply settings.");
                if (services.Editor.SetupState()?.Completed != true)
                    return Problem(409, "Finish setup before restarting.");
                if (Interlocked.Exchange(ref services.Restarting, 1) == 0)
                {
                    // A normal shutdown runs every cleanup step; Docker's restart policy starts the container again.
                    var stop = services.Stop!;
                    _ = Task.Delay(TimeSpan.FromSeconds(1.5)).ContinueWith(_ => stop(), TaskScheduler.Default);
                }
                return Results.Json(new RestartResponse(true), json.RestartResponse);
            }))
            .WithName("restartAfterSetup")
            .WithSummary("Restart the integrated image to apply saved settings.")
            .Produces<RestartResponse>(StatusCodes.Status200OK)
            .Produces<ProblemResponse>(StatusCodes.Status409Conflict);

        group.MapGet("/config", (Func<HttpContext, IResult>)(_ => Results.Json(services.Config(), json.ConfigView)))
            .WithName("getConfig")
            .WithSummary("The running values the UI needs to describe this instance.")
            .Produces<ConfigView>(StatusCodes.Status200OK);

        group.MapGet("/storage/database", (Func<HttpContext, IResult>)(_ => Guarded(() => Results.Json(services.DatabaseStorage(), json.DatabaseStorageView))))
            .WithName("getDatabaseStorage")
            .WithSummary("Where the databases are and how large they are.")
            .Produces<DatabaseStorageView>(StatusCodes.Status200OK);

        group.MapPost("/storage/database/move", (Func<HttpContext, Task<IResult>>)(async context =>
            {
                if (services.MoveDatabase is null) return Problem(409, "Moving the databases is not available in this host.");
                var body = await Read(context, json.DatabaseMoveRequest).ConfigureAwait(false);
                if (body?.Path is null) return Problem(400, "Send the absolute target folder as path.");
                if (services.Jobs is { } jobs && services.CheckDatabaseTarget is { } check)
                {
                    // The copy can take minutes: check the folder now, then run the move as an exclusive job so a
                    // proxy timeout cannot cut it off and the task list shows its progress and result.
                    string target;
                    try { target = check(body.Path); }
                    catch (ArgumentException error) { return Problem(400, error.Message); }
                    var move = services.MoveDatabase;
                    var handle = jobs.Enqueue(DatabaseMoveJob, target, async job =>
                    {
                        job.Report(message: "Pausing database work, copying and checking both databases");
                        // Not cancellable once started: the copy, check and switch run to the end or fail as a whole.
                        var result = await Task.Run(() => move(target), CancellationToken.None).ConfigureAwait(false);
                        job.Result(result.Message);
                    }, origin: "manual", title: "Move databases to " + target, context: target);
                    return Results.Json(new DatabaseMoveQueued(handle.Id, target, handle.Merged
                        ? "A move to this folder is already queued or running; follow it in the task list."
                        : "The move is queued. AutoSourcarr waits for running jobs, then copies, checks and switches both databases."), json.DatabaseMoveQueued, statusCode: 202);
                }
                try
                {
                    var result = await Task.Run(() => services.MoveDatabase(body.Path)).ConfigureAwait(false);
                    return Results.Json(new DatabaseMoveResponse(result.FromDirectory, result.TargetDirectory, result.CatalogBytes, result.OriginsBytes, result.Message), json.DatabaseMoveResponse);
                }
                catch (ArgumentException error) { return Problem(400, error.Message); }
                catch (Exception error) when (error is InvalidDataException or IOException or TimeoutException or SqliteException)
                { return Problem(409, error.Message + " The databases stay where they were."); }
            }))
            .WithName("moveDatabaseStorage")
            .WithSummary("Copy, check and switch both databases to another mounted folder (SET-5); the old files are kept.")
            .Accepts<DatabaseMoveRequest>("application/json")
            .Produces<DatabaseMoveResponse>(StatusCodes.Status200OK)
            .Produces<DatabaseMoveQueued>(StatusCodes.Status202Accepted)
            .Produces<ProblemResponse>(StatusCodes.Status400BadRequest)
            .Produces<ProblemResponse>(StatusCodes.Status409Conflict);

        group.MapGet("/status/stats", (Func<HttpContext, Task<IResult>>)(async context =>
            {
                if (services.Status is null) return Problem(503, "Status counts are not available in this host.");
                var value = await services.Status.SnapshotAsync(context.RequestAborted).ConfigureAwait(false);
                if (!AccessControlMiddleware.CallerOf(context).AdminReach) value = GuestStats(value);
                return Results.Json(value, json.JsonObject);
            }))
            .WithName("getStatusStats")
            .WithSummary("Catalogue, chapter, source, cache and storage counts; refreshed at most every 15 seconds.")
            .Produces<JsonObject>(StatusCodes.Status200OK);

        group.MapGet("/health", (Func<HttpContext, Task<IResult>>)(async context =>
            {
                context.Response.Headers.CacheControl = "no-store";
                if (services.Health is null) return Problem(503, "Health is not available in this host.");
                var health = await services.Health(context.RequestAborted).ConfigureAwait(false);
                // 0.6.0: guests and reader keys may read health, but how sign-in is set up (the proxy problem text, which
                // quotes configured entries, the resolved gateway, the fallback, whether a proxy secret exists) is for
                // admins only, as in /api/v1/auth/status. Everyone else reads the method and that there is a problem.
                if (!AccessControlMiddleware.CallerOf(context).AdminReach) health = GuestHealth(health);
                return Results.Json(health, json.JsonObject);
            }))
            .WithName("getHealth")
            .WithSummary("Status page: version, databases, catalogue counts, active errors and dependency checks.")
            .Produces<JsonObject>(StatusCodes.Status200OK);

        group.MapGet("/diagnostics/metrics", (Func<HttpContext, IResult>)(_ =>
                Results.Json(RuntimeMetrics.Shared.Snapshot(), json.RuntimeMetricsSnapshot)))
            .WithName("getRuntimeMetrics")
            .WithSummary("Timing samples per work phase (no URLs, titles or keys).")
            .Produces<RuntimeMetricsSnapshot>(StatusCodes.Status200OK);

        MapJobs(endpoints, group, services, json);
        SourceRuntimeV1Endpoints.Map(group, services, json);
        AccountsV1Endpoints.Map(endpoints, group, services, json);
        SourceV1Endpoints.Map(group, services, json);
        SourceInventoryV1Endpoints.Map(group, services, json);
        SourceRepairV1Endpoints.Map(group, services, json, services.SourceRepair);
        RepairV1Endpoints.Map(group, services, json);
        LibraryV1Endpoints.Map(group, services, json);
        LibraryDownloadsV1Endpoints.Map(group, services, json, services.LibraryDownloads);
        ConnectionsV1Endpoints.Map(group, services, json);
        // Phase 8 "Matching" (port-map MatchingEndpoints + MaintenanceEndpoints).
        MatchingTitlesV1Endpoints.Map(group, services.MatchingTitles, json);
        ManualDecisionsV1Endpoints.Map(group, services, json, services.ManualDecisions);
        MaintenanceV1Endpoints.Map(group, services, json, services.Maintenance);
        DuplicatesV1Endpoints.Map(group, services, json, services.Duplicates);
        MixedEntriesV1Endpoints.Map(group, services, json, services.MixedEntries);
        TagSynonymsV1Endpoints.Map(group, json, services.TagSynonyms);
        ReviewV1Endpoints.Map(group, json, services.Review);
        // Phase 9 "Imports, metadata, sharing".
        CatalogueSharingV1Endpoints.Map(group, json, services.CatalogueSharing);
        MetadataV1Endpoints.Map(group, json, services.Metadata);
        DiscoveryV1Endpoints.Map(group, services, json, services.Discovery);
        ImportsV1Endpoints.Map(group, json, services.Imports);
        // Phase 10 "Chapters and reader".
        ReaderExtensionV1Endpoints.Map(endpoints, group, services, json, services.ReaderExtension);
        ChaptersV1Endpoints.Map(group, services, json, services.Chapters);
        ServingV1Endpoints.Map(group, services, json, services.Serving);
        CatalogueV1Endpoints.Map(group, services, json, services.CatalogueViews);
        TagsV1Endpoints.Map(group, services, json, services.Tags);
        // Phase 11 "Web UI finish".
        UiPreferencesV1Endpoints.Map(group, services, json, services.UiPreferences);
        InternalServicesV1Endpoints.Map(group, json, services.InternalServices);
        // Phase 12 "Backup and rollback".
        BackupV1Endpoints.Map(group, services, json, services.Backups);
        // 0.6.1 "Notifications" (SET-11).
        NotificationsV1Endpoints.Map(group, services, json);
        RecoveryCodesV1Endpoints.Map(group, services, json, services.Backups); // 0.6.1 (SET-12)
        PushV1Endpoints.Map(group, services, json);
        GuestsV1Endpoints.Map(group, services, json); // 0.6.2 (GST-1, GST-2, PERF-11)
        ReportsV1Endpoints.Map(group, services, json); // 0.6.2 (GST-5, GST-8)
        RequestsV1Endpoints.Map(group, services, json); // 0.6.2 (GST-3, GST-4)
        VotesV1Endpoints.Map(group, services, json); // 0.6.2 (GST-6, GST-7)

        group.MapGet("/openapi.json", (Func<HttpContext, IResult>)(context =>
                Results.Text(OpenApiDocumentBuilder.Build(context.RequestServices.GetRequiredService<EndpointDataSource>()).ToJsonString(),
                    "application/json; charset=utf-8")))
            .ExcludeFromDescription();
        return group;
    }

    /// <summary>Exclusive and disk-heavy: nothing else runs while both databases are copied and switched.</summary>
    public static readonly JobType DatabaseMoveJob = new("database-move", "Move databases", JobPriority.High,
        JobFlags.Exclusive | JobFlags.NeedsDisk, StallTimeout: TimeSpan.FromHours(12), Cancellable: false);

    private static void MapJobs(IEndpointRouteBuilder endpoints, RouteGroupBuilder group, ApiV1Services services, ApiJsonContext json)
    {
        group.MapGet("/tasks", (Func<HttpContext, IResult>)(context =>
            {
                context.Response.Headers.CacheControl = "no-store";
                if (services.Tasks is null) return Problem(503, "The task list is not available in this host.");
                var snapshot = services.Tasks.Snapshot();
                return Results.Json(RepairV1Endpoints.ProjectTasks(services.Jobs?.Annotate(snapshot) ?? snapshot, services), json.JsonObject);
            }))
            .WithName("getTasks")
            .WithSummary("Ongoing, completed and failed tasks with progress, ETA and finish time; job type, priority and queue position for queued work; repair jobs are listed as kind source-repair with package and repair state.")
            .Produces<JsonObject>(StatusCodes.Status200OK);

        group.MapPost("/tasks/clear-history", (Func<HttpContext, IResult>)(_ =>
            {
                if (services.Tasks is null) return Problem(503, "The task list is not available in this host.");
                var result = services.Tasks.ClearHistory();
                services.Events?.Publish("tasks", new JsonObject { ["change"] = "history-cleared" });
                return Results.Json(result, json.JsonObject);
            }))
            .WithName("clearTaskHistory")
            .WithSummary("Remove completed and failed tasks from the list; running and queued work stays.")
            .Produces<JsonObject>(StatusCodes.Status200OK);

        group.MapPost("/tasks/{taskId}/cancel", (Func<HttpContext, Task<IResult>>)(async context =>
            {
                if (services.Tasks is null) return Problem(503, "The task list is not available in this host.");
                var id = context.Request.RouteValues["taskId"]?.ToString() ?? "";
                if (!await services.Tasks.RequestCancelAsync(id).ConfigureAwait(false))
                    return Problem(409, "This task is not running or cannot be cancelled safely.");
                return Results.Json(new TaskActionResponse(id, "failed", "Cancelled by user"), json.TaskActionResponse);
            }))
            .WithName("cancelTask")
            .WithSummary("Cancel a queued or running task. Work already done stays; the task is listed as failed with \"Cancelled by user\".")
            .Produces<TaskActionResponse>(StatusCodes.Status200OK)
            .Produces<ProblemResponse>(StatusCodes.Status409Conflict);

        group.MapPost("/tasks/{taskId}/retry-safe", (Func<HttpContext, Task<IResult>>)(async context =>
            {
                if (services.Tasks is null) return Problem(503, "The task list is not available in this host.");
                var id = context.Request.RouteValues["taskId"]?.ToString() ?? "";
                var row = services.Tasks.Find(id);
                if (row is null || row.CancelRequested || !row.Interrupted || !services.SafeRetries.TryGetValue(row.Kind, out var replay))
                    return Problem(409, "This task cannot be safely replayed. Review its original action.");
                var result = await replay(row, context.RequestAborted).ConfigureAwait(false);
                result["note"] ??= "Read-only observation retried; no previous change was replayed";
                return Results.Json(result, json.JsonObject);
            }))
            .WithName("retryTask")
            .WithSummary("Replay an interrupted task only when replaying it cannot change data twice (read-only observations).")
            .Produces<JsonObject>(StatusCodes.Status200OK)
            .Produces<ProblemResponse>(StatusCodes.Status409Conflict);

        group.MapGet("/jobs", (Func<HttpContext, IResult>)(context =>
            {
                context.Response.Headers.CacheControl = "no-store";
                if (services.Jobs is null) return Problem(503, "The job queue is not available in this host.");
                return Results.Json(services.Jobs.Snapshot(), json.JsonObject);
            }))
            .WithName("getJobs")
            .WithSummary("Job queue: workers, running and queued jobs with ETA, and per-type run limit, average time, failures and freezes.")
            .Produces<JsonObject>(StatusCodes.Status200OK);

        group.MapGet("/errors", (Func<HttpContext, IResult>)(context =>
            {
                context.Response.Headers.CacheControl = "no-store";
                if (services.Errors is null) return Problem(503, "The error list is not available in this host.");
                return Results.Json(services.Errors.Snapshot(100, includeResolved: true), json.JsonObject);
            }))
            .WithName("getErrors")
            .WithSummary("Recent errors grouped by cause with counts, newest first (resolved ones included).")
            .Produces<JsonObject>(StatusCodes.Status200OK);

        group.MapPost("/errors/clear", (Func<HttpContext, Task<IResult>>)(async context =>
            {
                if (services.Errors is null) return Problem(503, "The error list is not available in this host.");
                var body = await Read(context, json.ErrorsClearRequest).ConfigureAwait(false);
                var cleared = services.Errors.Clear(body?.ResolvedOnly ?? true);
                services.Events?.Publish("errors", new JsonObject { ["change"] = "cleared" });
                return Results.Json(new ErrorsClearResponse(cleared), json.ErrorsClearResponse);
            }))
            .WithName("clearErrors")
            .WithSummary("Remove resolved errors (or all errors with resolved_only=false).")
            .Accepts<ErrorsClearRequest>("application/json")
            .Produces<ErrorsClearResponse>(StatusCodes.Status200OK);

        group.MapGet("/diagnostics", (Func<HttpContext, Task<IResult>>)(async context =>
            {
                context.Response.Headers.CacheControl = "no-store";
                if (services.Diagnostics is null) return Problem(503, "Diagnostics are not available in this host.");
                return Results.Json(await services.Diagnostics.ExportAsync(context.RequestAborted).ConfigureAwait(false), json.JsonObject);
            }))
            .WithName("getDiagnostics")
            .WithSummary("PERF-9: all logs and diagnostics in one download, with secrets and private data removed.")
            .Produces<JsonObject>(StatusCodes.Status200OK);

        // Server-sent events are not JSON, so the stream sits next to the typed contract (still admin-only, and
        // refused through the reader alias). The browser reads it with fetch so it can send the admin token.
        // A Delegate handler (not a RequestDelegate), so the admin filter really runs.
        endpoints.MapGet("/api/v1/events", (Func<HttpContext, Task<IResult>>)(async context =>
            {
                await StreamEventsAsync(context, services).ConfigureAwait(false);
                return Results.Empty;
            }))
            .AddEndpointFilter(new AdminAuthorizationFilter(services.Settings))
            .ExcludeFromDescription();
    }

    /// <summary>
    /// UI-13 live updates: text/event-stream with ids. <c>Last-Event-ID</c> (or <c>?last_event_id=</c>) resumes after a
    /// reconnect; <c>?topics=tasks,jobs</c> filters. A comment line is sent as heartbeat, and <c>X-Accel-Buffering: no</c>
    /// tells nginx not to buffer, so events reach the browser at once through a reverse proxy.
    /// </summary>
    internal static async Task StreamEventsAsync(HttpContext context, ApiV1Services services)
    {
        if (services.Events is null)
        {
            await Problem(503, "Live updates are not available in this host.").ExecuteAsync(context).ConfigureAwait(false);
            return;
        }
        var request = context.Request;
        long? last = null;
        var header = request.Headers["Last-Event-ID"].ToString();
        if (header.Length == 0) header = request.Query["last_event_id"].ToString();
        if (long.TryParse(header, System.Globalization.NumberStyles.None, System.Globalization.CultureInfo.InvariantCulture, out var parsed)) last = parsed;
        var topicText = request.Query["topics"].ToString();
        IReadOnlySet<string>? topics = topicText.Length == 0 ? null
            : topicText.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries).ToHashSet(StringComparer.Ordinal);
        var response = context.Response;
        response.StatusCode = 200;
        response.ContentType = "text/event-stream; charset=utf-8";
        response.Headers.CacheControl = "no-cache, no-transform";
        response.Headers["X-Accel-Buffering"] = "no";
        context.Features.Get<Microsoft.AspNetCore.Http.Features.IHttpResponseBodyFeature>()?.DisableBuffering();
        using var subscription = services.Events.Subscribe(last, topics);
        var token = context.RequestAborted;
        try
        {
            await Write(response, $"retry: 3000\n: connected, last id {services.Events.LastId}\n\n", token).ConfigureAwait(false);
            while (!token.IsCancellationRequested)
            {
                AppEvent? item;
                try { item = await subscription.NextAsync(services.EventHeartbeat, token).ConfigureAwait(false); }
                catch (EventStreamOverflowException overflow)
                {
                    await Write(response, $"id: {overflow.Id}\nevent: resync\ndata: {{\"reason\":\"This connection fell behind; reload the page data.\"}}\n\n", token).ConfigureAwait(false);
                    return;
                }
                if (item is null) { await Write(response, ": heartbeat\n\n", token).ConfigureAwait(false); continue; }
                var data = new JsonObject { ["id"] = item.Id, ["topic"] = item.Topic, ["at"] = item.At, ["data"] = item.Data.DeepClone() };
                await Write(response, $"id: {item.Id}\nevent: {item.Topic}\ndata: {data.ToJsonString()}\n\n", token).ConfigureAwait(false);
            }
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested) { }
        catch (IOException) when (token.IsCancellationRequested) { }
    }

    private static async Task Write(HttpResponse response, string text, CancellationToken token)
    {
        await response.WriteAsync(text, token).ConfigureAwait(false);
        await response.Body.FlushAsync(token).ConfigureAwait(false);
    }

    private static IReadOnlyList<SettingChangeItem> Changes(SettingsSaveResult result) =>
        result.Changes.Select(change => new SettingChangeItem(change.Section, change.Key, change.Kind, change.Secret)).ToArray();

    private static IResult Problem(int status, string detail) =>
        Results.Json(new ProblemResponse(detail), ApiJsonContext.Default.ProblemResponse, statusCode: status);

    private static IResult Guarded(Func<IResult> action)
    {
        try { return action(); }
        catch (SettingsValidationException error) { return Problem(400, error.Message); }
        catch (SettingsConflictException error) { return Problem(409, error.Message); }
        catch (ConfigurationException error) { return Problem(409, error.Message + " No settings were changed."); }
        catch (IOException) { return Problem(409, "Could not read or write config.json. Check that the config folder is mounted and writable; no settings were changed."); }
        catch (UnauthorizedAccessException) { return Problem(409, "config.json is not writable. Check the config folder permissions; no settings were changed."); }
    }

    private static async Task<T?> Read<T>(HttpContext context, System.Text.Json.Serialization.Metadata.JsonTypeInfo<T> type) where T : class
    {
        if (context.Request.ContentLength is > 1024 * 1024)
            return null;
        try { return await JsonSerializer.DeserializeAsync(context.Request.Body, type, context.RequestAborted).ConfigureAwait(false); }
        catch (JsonException) { return null; }
    }

    /// <summary>
    /// The sign-in settings decide who is trusted and who becomes the owner (AUTH_*, AUTHELIA_USER_HEADER, AUTH_GROUPS_HEADER,
    /// ADMIN_TOKEN): an admin, a script key or an admin through external groups changing them could make itself the owner
    /// or lock the owner out. Answers the first such key a non-owner changes (a value equal to the current one is no
    /// change), else null.
    /// </summary>
    /// <summary>
    /// 0.6.1: the scheduled-backup settings decide which backups are removed, so they follow the backup routes: the
    /// owner or an admin account, never a script key with admin rights. An unchanged value passes.
    /// </summary>
    /// <remarks>
    /// 0.6.1 (audit s40): the notification switches follow the same rule. A script key with admin rights could set
    /// NOTIFICATIONS_ENABLED or PUSH_ENABLED to false, or stretch the quiet hours and the grouping time, and the urgent
    /// messages (failed sign-ins, a failed backup or update) stopped without a trace. Every setting added since 0.6.0 is
    /// in one of the two lists: the six BACKUP_SCHEDULE_* keys, NOTIFICATIONS_ENABLED, NOTIFICATION_GROUP_SECONDS,
    /// NOTIFICATION_QUIET_HOURS and PUSH_ENABLED.
    /// </remarks>
    internal static readonly string[] NotificationSettingKeys = ["NOTIFICATIONS_ENABLED", "NOTIFICATION_GROUP_SECONDS", "NOTIFICATION_QUIET_HOURS", "PUSH_ENABLED"];

    /// <summary>
    /// 0.6.1 (audit s41): the shared reader token is a credential like a reader key. Keys are no longer made or revoked
    /// with a script key (AccountsV1Endpoints.KeyChange); setting this token was the same effect through the settings
    /// and setup routes, so it follows the account gate too. ADMIN_TOKEN is owner-only already.
    /// </summary>
    internal const string ReaderTokenKey = "AUTOSOURCARR_READER_API_TOKEN";

    private static string AccountSettingRefusal(string key) => key + (key == ReaderTokenKey ? " is a credential every reader device can use"
        : AutoSourcarr.Core.Guests.Requests.GuestRequestOptions.Keys.Contains(key, StringComparer.Ordinal) ? " decides what guests may request and whose requests skip the admin queue"
        : AutoSourcarr.Core.Guests.Votes.GuestVoteOptions.Keys.Contains(key, StringComparer.Ordinal) ? " decides whether guests may vote on duplicates and start live source searches" // 0.6.2 (GST-6, GST-7)
        : key == AutoSourcarr.Core.Guests.Reports.GuestReports.DailyLimitKey ? " decides whether and how often guests may send reports to the admins" // 0.6.2 (GST-5)
        : NotificationSettingKeys.Contains(key, StringComparer.Ordinal)
        ? " decides whether and when the admins are told about failed sign-ins, failed backups and failed updates"
        : " decides which backups are made and removed") + ": only the owner or an admin account can change it, not a script key. Nothing was saved.";

    /// <summary>0.6.1 (audit s40): who changed a notification switch is written to the security log (switching them off silences the urgent messages).</summary>
    private static void NotificationSwitchLog(HttpContext context, ApiV1Services services, IReadOnlyCollection<string> changed)
    {
        if (services.Access is not { } access || !changed.Any(key => NotificationSettingKeys.Contains(key, StringComparer.Ordinal))) return;
        var now = services.Editor.Effective();
        access.Log.Record("notifications-changed", AccessControlMiddleware.CallerOf(context).Name, AccessControlMiddleware.Address(context),
            string.Join(", ", NotificationSettingKeys.Where(key => changed.Contains(key, StringComparer.Ordinal)).Select(key => key + " = " + (now.GetValueOrDefault(key) is { Length: > 0 } value ? value : "(default)"))));
    }

    /// <summary>
    /// 0.6.1 (audit s41): the two settings gates, decided together with the write. Before, the owner role and the
    /// "owner or admin account" rule were checked once, after the body and before <c>Editor.Save</c>: a handover, an owner
    /// recovery or a password change between the check and the save let a former owner change owner-only settings.
    /// Now a save that changes an owner-only setting runs inside <c>AccountStore.AsOwnerNow</c> (the lock a handover, owner
    /// recovery and AUTH_RESET_OWNER take, and the account lock), for the owner the request was authenticated as
    /// (<paramref name="epoch"/>, read before the body); one that changes a backup or notification setting runs inside
    /// <see cref="MaintenanceV1Endpoints.AsOwnerOrAdmin"/>. Which keys change is compared with the saved values first; the
    /// revision the save names keeps that comparison true (config.json changed in between: 409, nothing saved).
    /// </summary>
    private static IResult GatedSave(HttpContext context, ApiV1Services services, long? epoch, IReadOnlyDictionary<string, JsonElement> changes, Func<IResult> save) =>
        Guarded(() => GatedSaveCore(context, services, epoch, changes, save));

    private static IResult GatedSaveCore(HttpContext context, ApiV1Services services, long? epoch, IReadOnlyDictionary<string, JsonElement> changes, Func<IResult> save)
    {
        var accounts = services.Access?.Accounts;
        var caller = AccessControlMiddleware.CallerOf(context);
        IResult? saved = null;
        if (OwnerSettingChanged(services.Editor, changes) is { } ownerKey)
        {
            if (caller.Role != AutoSourcarr.Core.Accounts.Role.Owner)
                return Problem(403, ownerKey + " decides who signs in and who is the owner: only the owner can change it. Nothing was saved.");
            if (accounts is null) return save();
            // 0.6.2 (GST-2): the two guest settings are owner-only. What the save means for the invites and device tokens
            // (off ends them all; a shorter idle time ends the ones past it) happens inside the same locked step as the
            // save, so no guest request runs between "switched off" and "tokens gone".
            var guestsBefore = services.Guests?.Options();
            string? guestLine = null;
            if (!MaintenanceV1Endpoints.AsOwner(context, accounts, epoch, () => { saved = save(); if (guestsBefore is not null) guestLine = GuestsV1Endpoints.SettingsSaved(services, guestsBefore); }))
                return Problem(403, ownerKey + " decides who signs in and who is the owner. " + RecoveryCodesV1Endpoints.NoLongerOwner + " Nothing was saved.");
            if (guestLine is not null) services.Access?.Log.Record("guest-access-changed", caller.Name, AccessControlMiddleware.Address(context), guestLine);
            return saved!;
        }
        if (AccountSettingChanged(services.Editor, changes) is { } accountKey)
            return MaintenanceV1Endpoints.AsOwnerOrAdmin(context, accounts, epoch, () => saved = save()) ? saved!
                : Problem(MaintenanceV1Endpoints.RefusalStatus(context), MaintenanceV1Endpoints.RefusalText(context, AccountSettingRefusal(accountKey)));
        return save();
    }

    /// <summary>The first backup-schedule or notification setting the request changes (a value equal to the current one is no change), else null.</summary>
    private static string? AccountSettingChanged(SettingsEditor editor, IReadOnlyDictionary<string, JsonElement> changes)
    {
        var effective = editor.Effective();
        foreach (var (key, value) in changes)
        {
            if (!AutoSourcarr.Core.Backup.BackupScheduleOptions.Keys.Contains(key, StringComparer.Ordinal) && !NotificationSettingKeys.Contains(key, StringComparer.Ordinal) && key != ReaderTokenKey
                && !AutoSourcarr.Core.Guests.Requests.GuestRequestOptions.Keys.Contains(key, StringComparer.Ordinal) // 0.6.2 (GST-4): request rules are set by admins
                && !AutoSourcarr.Core.Guests.Votes.GuestVoteOptions.Keys.Contains(key, StringComparer.Ordinal) // 0.6.2 (GST-6, GST-7): as the request rules: they give guests a standing right
                && key != AutoSourcarr.Core.Guests.Reports.GuestReports.DailyLimitKey) continue; // 0.6.2 (GST-5): the sibling of the two above; one rule for every guest allowance
            if (!SettingsSchema.ByKey.TryGetValue(key, out var field)) return key;
            string? normalized;
            try { normalized = SettingsEditor.Normalize(field, value); }
            catch (Exception error) when (error is SettingsValidationException or FormatException or InvalidOperationException) { return key; }
            if (!string.Equals(normalized ?? "", (effective.TryGetValue(key, out var now) ? now : null) ?? "", StringComparison.Ordinal)) return key;
        }
        return null;
    }

    /// <summary>The first owner-only setting the request changes, whoever asks, else null.</summary>
    private static string? OwnerSettingChanged(SettingsEditor editor, IReadOnlyDictionary<string, JsonElement> changes)
    {
        var effective = editor.Effective();
        foreach (var (key, value) in changes)
        {
            if (!SettingsSchema.OwnerOnly.Contains(key)) continue;
            // 0.6.0: a secret (AUTH_PROXY_SECRET) cannot be compared with the current value here: any change is the owner's.
            if (key == "ADMIN_TOKEN" || !SettingsSchema.ByKey.TryGetValue(key, out var field) || field.Secret) return key;
            string? normalized;
            try { normalized = SettingsEditor.Normalize(field, value); }
            catch (Exception error) when (error is SettingsValidationException or FormatException or InvalidOperationException) { return key; }
            var current = effective.TryGetValue(key, out var now) ? now : null;
            if (!string.Equals(normalized ?? "", current ?? "", StringComparison.Ordinal)) return key;
        }
        return null;
    }

    /// <summary>
    /// 0.6.0: what a caller without admin reach (guest account, reader key) reads from /api/v1/health: an allow-list.
    /// How sign-in is set up, the error list (admin-only at /api/v1/errors), and every address or path of the host's
    /// own services stay with admins, as in /api/v1/auth/status.
    /// </summary>
    internal static JsonObject GuestHealth(JsonObject health)
    {
        var guest = new JsonObject();
        foreach (var key in new[] { "ok", "version", "captured_at", "instance_id" }) guest[key] = health[key]?.DeepClone();
        if (health["source_host"] is JsonObject host)
        {
            var engine = host["engine"] as JsonObject;
            guest["source_host"] = new JsonObject
            {
                ["ok"] = host["ok"]?.DeepClone(), ["checked"] = host["checked"]?.DeepClone(), ["configured"] = host["configured"]?.DeepClone(),
                ["engine"] = new JsonObject { ["mode"] = engine?["mode"]?.DeepClone(), ["state"] = engine?["state"]?.DeepClone(), ["ready"] = engine?["ready"]?.DeepClone() },
            };
        }
        if (health["sign_in"] is JsonObject signIn)
            guest["sign_in"] = new JsonObject
            {
                ["method"] = signIn["method"]?.DeepClone(),
                ["problem"] = signIn["problem"] is null ? null : AutoSourcarr.Core.Settings.TrustedProxies.PublicMessage,
            };
        if (health["errors"] is JsonObject errors)
            guest["errors"] = new JsonObject
            {
                ["active"] = errors["active"]?.DeepClone(), ["active_errors"] = errors["active_errors"]?.DeepClone(),
                ["active_warnings"] = errors["active_warnings"]?.DeepClone(), ["items"] = new JsonArray(), ["groups"] = new JsonArray(),
            };
        if (health["library"] is JsonObject library)
        {
            guest["library"] = CountsOnly(library);
        }
        if (health["stats"] is JsonObject stats) guest["stats"] = GuestStats(stats);
        return guest;
    }

    /// <summary>
    /// 0.6.0: the status counts for a caller without admin reach: numbers, yes/no values and times only. Every other
    /// text (folder paths, addresses, error messages such as a crawler's last_error) is left out wherever it sits, so a
    /// field added later is not shown by accident. Never changes the cached snapshot.
    /// </summary>
    internal static JsonObject GuestStats(JsonObject stats) => (JsonObject)CountsOnly(stats)!;

    private static JsonNode? CountsOnly(JsonNode? node, string key = "") => node switch
    {
        JsonObject found => new JsonObject(found.Select(pair => KeyValuePair.Create(pair.Key, CountsOnly(pair.Value, pair.Key)))
            .Where(pair => pair.Value is not null || found[pair.Key] is null)),
        JsonArray list => new JsonArray(list.Where(item => item is not JsonValue value || value.GetValueKind() != System.Text.Json.JsonValueKind.String)
            .Select(item => CountsOnly(item)).ToArray()),
        JsonValue value when value.GetValueKind() == System.Text.Json.JsonValueKind.String =>
            (key.EndsWith("_at", StringComparison.Ordinal) || key is "state" or "status") && value.GetValue<string>() is { Length: <= 40 } text
                && !text.Contains('/') && !text.Contains('\\') ? JsonValue.Create(text) : null,
        null => null,
        _ => node.DeepClone(),
    };
}

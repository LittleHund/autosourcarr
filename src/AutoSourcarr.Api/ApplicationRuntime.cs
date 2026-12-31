using System.Runtime.CompilerServices;
using System.Text.Json.Nodes;
using AutoSourcarr.Api.Endpoints;
using AutoSourcarr.Api.Http;
using AutoSourcarr.Core.Settings;
using AutoSourcarr.Core.Concurrency;
using AutoSourcarr.Core.Diagnostics;
using AutoSourcarr.Core.Privacy;
using AutoSourcarr.Core.Jobs;
using AutoSourcarr.Core.Persistence;
using AutoSourcarr.Core.Sources.Runtime;
using AutoSourcarr.Core.Sources;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.FileProviders;

[assembly: InternalsVisibleTo("AutoSourcarr.Tests")]

namespace AutoSourcarr.Api;

/// <summary>One app owner for the existing storage, source and HTTP components.
/// Additional domain routes remain migration work; this is not default-runtime promotion.</summary>
internal sealed partial class ApplicationRuntime : IAsyncDisposable
{
    /// <summary>The release version as it is shown, tagged and written into files: line and number
    /// (<see cref="AutoSourcarr.Core.Compatibility.ReleaseVersion"/>). The all-C# line used plain numbers (last: 0.6.2).</summary>
    internal const string Version = "blood-0.1.0";
    private readonly object _closeGate = new();
    private readonly object _catalogueWriteGate = new();
    private readonly OperationOwner _http = new();
    private readonly CancellationTokenSource _logStop = new(), _watchStop = new();
    private readonly BoundedWorkScheduler _healthIo = new(1, 4), _logIo = new(1, 16);
    private readonly SemaphoreSlim _admin = new(1, 1);
    private readonly TaskCompletionSource<Exception> _fatal = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private InstanceRoots? _roots;
    private readonly List<InstanceRoots> _movedRoots = [];

    private InstanceRoots KeepRoot(InstanceRoots root) { lock (_movedRoots) _movedRoots.Add(root); return root; }
    private SqliteDatabase? _database;
    private SettingsRepository? _preferences;
    private SupportLogStore? _logs;
    private SourceEngineController? _source;
    private SourceAttention? _attention;
    private AutoSourcarr.Api.Security.AccessControlServices? _access;
    private AutoSourcarr.Core.Sources.Repositories.SourceRepositoryStore? _repositories;
    private AutoSourcarr.Core.Sources.Repositories.SourceRepositoryPreview? _repositoryPreview;
    private AutoSourcarr.Core.Repair.PublicSourceFetcher? _publicFetcher;
    private SourceHealthCoordinator? _health;
    private AutoSourcarr.Core.Sources.Configuration.SourceConfigurationStore? _sourceConfiguration;
    private AutoSourcarr.Core.Sources.Controls.SourcePreferenceService? _sourcePreferences;
    private Task? _healthMonitor;
    private AutoSourcarr.Core.Updates.ReleaseUpdates? _updates;
    private AutoSourcarr.Core.Repair.Migration.AutoRepairWatcher? _autoRepair;
    private Task? _autoRepairLoop;
    private AutoSourcarr.Core.Sources.Library.SuwayomiLibrary? _library;
    private AutoSourcarr.Core.Connections.ConnectionStore? _connections;
    private System.Net.Http.SocketsHttpHandler? _integrationHttp;
    private AutoSourcarr.Core.Connections.Types.SuwayomiChangeFeed? _suwayomiFeed;
    private readonly SemaphoreSlim _feedGate = new(1, 1);
    private SourceHostProcess? _hostProcess;
    private int _hostRestartVersion, _suwayomiTesting;
    private AutoSourcarr.Core.Sources.WebView.SourceWebViewBroker? _webView;
    private SourceWebViewServices? _webViewServices;
    private AutoSourcarr.Core.Sources.Inventory.HostRawInstalledSources? _rawInstalled;
    private AutoSourcarr.Core.Repair.SourceRawService? _raws;
    private AutoSourcarr.Core.Repair.Runner.RepairIsolation? _repairIsolation;
    private AutoSourcarr.Core.Repair.RawRepositoryCache? _rawRepositories;
    private AutoSourcarr.Core.Sources.Inventory.SourceBaselineStore? _baselines;
    private readonly CancellationTokenSource _healthStop = new();
    internal AutoSourcarr.Api.Security.AccessControlServices? Access => _access;
    /// <summary>The /api/v1 composition (tests reach the owned services through it).</summary>
    internal ApiV1Services? ApiV1 => _apiV1;
    private CatalogueRuntime? _catalogue;
    /// <summary>Phase 8 duplicate review: kept for the status counts (read lazily) and the matching cache invalidations.</summary>
    private AutoSourcarr.Core.Matching.Duplicates.DuplicateMatching? _duplicates;
    /// <summary>Phase 9: the visible tasks of reviewed shared choices, the metadata identity lookups and the provider clients (disposed at shutdown).</summary>
    private AutoSourcarr.Core.Catalogue.Sharing.CatalogueReviewTasks? _catalogueReviews;
    private AutoSourcarr.Core.Catalogue.Metadata.MetadataIdentityResolver? _metadataIdentity;
    private AutoSourcarr.Core.Catalogue.Metadata.MetadataProviderSet? _metadataProviders;
    /// <summary>Phase 10: the CBZ library (download lanes, monitoring loop), metadata enrichment and the translation client (disposed at shutdown).</summary>
    private AutoSourcarr.Core.Library.LibraryManager? _libraryManager;
    private AutoSourcarr.Core.Catalogue.Metadata.Hydration.MetadataEnrichment? _metadataEnrichment;
    private AutoSourcarr.Core.Translation.TranslationClient? _translator;
    private AutoSourcarr.Core.Translation.TranslationHealthCheck? _translationHealth;
    private string? _dataDirectory;
    /// <summary>Phase 12: the backup store, the start-time update check (SET-9) and the app folder for SET-3 cleanup.</summary>
    private AutoSourcarr.Core.Backup.InstanceBackupStore? _backups;
    private AutoSourcarr.Core.Backup.UpgradeOutcome? _upgrade;
    private System.Text.Json.Nodes.JsonObject? _restoreResult;
    private readonly List<string> _upgradeLog = [];
    private string? _appRoot;
    internal AutoSourcarr.Core.Backup.UpgradeOutcome? Upgrade => _upgrade;
    private SuwayomiClient? _main;
    private SourceEngineCapabilityContract? _mainCapabilities;
    private PhysicalFileProvider? _static;
    private ApiV1Services? _apiV1;
    private TaskJournal? _journal;
    private Task? _writer, _sourceWatch, _sourceStateWatch, _close;
    private bool _configured;

    private ApplicationRuntime(AutoSourcarrSettings settings)
    {
        Settings = settings; Identity = RuntimeIdentity.Create(Version);
        // The matching core (Blood library, blood/README.md) is required: no runtime exists without it (Program.cs checks first).
        Core.BloodCore.MatchingCore.EnsureReady();
        Tasks = new(); Lanes = new(settings, Tasks); Errors = new(Identity, Privacy, recordLog: row =>
        {
            // 0.6.0: every recorded error also reaches the support log and docker logs with its type and chain. The log store
            // is created later (after the databases are checked), so it is read at call time; before that the line goes to stdout.
            var line = ErrorRegistry.LogLine(row);
            if (_logs is { } logs) logs.Record(line.Source, line.Message);
            else if (StdoutLogging()) Console.Out.WriteLine(DateTimeOffset.UtcNow.ToString("O", System.Globalization.CultureInfo.InvariantCulture) + " [" + line.Source + "] " + line.Message);
        });
        // PERF-8: one event stream; task and error changes are coalesced so a busy list does not flood the browser.
        Tasks.Changed += () => Events.Pulse("tasks", TimeSpan.FromMilliseconds(250));
        Errors.Changed += () => Events.Pulse("errors", TimeSpan.FromMilliseconds(500));
        Jobs = new(Tasks, Events, Errors);
        // A failure while the source engine is not ready (a host restart during discovery) never counts (hard rule 3).
        SourceResults = new(() => Settings, engineReady: () => _source is not { } engine || engine.Cached().Ready);
        SourceResults.Changed += id => Events.PulseKeys("source-health", LiveWindow, "source_ids", [JsonValue.Create(id)!], "results");
    }

    /// <summary>UI-13/PERF-8: changes inside this window reach the browser as one event per topic.</summary>
    internal static readonly TimeSpan LiveWindow = TimeSpan.FromMilliseconds(750);

    /// <summary>Live topic <c>catalogue</c>: the entry ids changed in the last window (metadata, titles, identity, tags).</summary>
    internal void CatalogueChanged(long entryId, string change) => Events.PulseEntries("catalogue", LiveWindow, [entryId], change);
    internal EventStream Events { get; } = new();
    /// <summary>What discovery learned about each source (0.4.5 _record_source_result; local timeouts/deferrals ignored).</summary>
    internal AutoSourcarr.Core.Sources.SourceResultTracker SourceResults { get; }
    internal JobQueue Jobs { get; }
    internal AutoSourcarrSettings Settings { get; }
    internal RuntimeIdentity Identity { get; }
    internal SupportPrivacy Privacy { get; } = new();
    internal ErrorRegistry Errors { get; }
    internal TaskRegistry Tasks { get; }
    internal WholeTaskCoordinator Lanes { get; }
    internal RequestAdmissionGate Admission { get; } = new();
    internal BoundedWorkScheduler Io { get; } = new(4, 64);
    internal SqliteDatabase Database => _database ?? throw new InvalidOperationException("Storage is not initialized.");
    internal SettingsRepository Preferences => _preferences ?? throw new InvalidOperationException("Preferences are not initialized.");
    internal SupportLogStore Logs => _logs ?? throw new InvalidOperationException("Diagnostics are not initialized.");
    internal SourceEngineController SourceRuntime => _source ?? throw new InvalidOperationException("Source runtime is not initialized.");
    internal CatalogueRuntime Catalogue => _catalogue ?? throw new InvalidOperationException("Catalogue is not initialized.");
    internal object CatalogueWriteGate => _catalogueWriteGate;
    internal Task<Exception> FatalFailure => _fatal.Task;
    internal bool Stopping => _http.IsStopping;
    /// <summary>Set by the host: asks the web host to stop normally (setup restart in the integrated image).</summary>
    internal Action? RequestStop { get; set; }

    /// <summary>
    /// Phase 13 (no native launcher): the exit code of a restart the app asked for itself (setup restart, armed restore).
    /// 75 (EX_TEMPFAIL) is non-zero on purpose, so a container restart policy of "on-failure" restarts it as well as
    /// "unless-stopped"/"always"; under tini (PID 1) the app's exit ends the container and the policy starts it again.
    /// </summary>
    internal const int RestartExitCode = 75;
    private int _restartRequested;
    private bool _pathsScrubbed;

    /// <summary>0.6.0: the start must be repeated in a new process (a restore at start replaced config.json); exit <see cref="RestartExitCode"/>.</summary>
    internal sealed class RestartRequiredException(string message) : Exception(message);
    internal bool RestartRequested => Volatile.Read(ref _restartRequested) == 1;

    /// <summary>Stops normally (every cleanup step runs) and makes the process exit with <see cref="RestartExitCode"/>.</summary>
    internal void RequestRestart()
    {
        Interlocked.Exchange(ref _restartRequested, 1);
        RequestStop?.Invoke();
    }

    /// <summary>Controlled external-only composition: no source host process and no repair-isolation proof.</summary>
    internal static Task<ApplicationRuntime> CreateExternalForTestsAsync(AutoSourcarrSettings settings,
        string configurationRoot, CancellationToken cancellationToken = default)
    {
        if (settings.SourceEngineMode != "external") throw new ArgumentException("The controlled host supports external mode only.");
        return OpenAsync(new(settings, Path.GetFullPath(configurationRoot)), new Dictionary<string, string?>(), hosted: false, cancellationToken);
    }

    /// <summary>
    /// The 0.5.0 image path (phase 13: the native PID 1 launcher is gone, the image runs <c>tini -- dotnet</c>). In
    /// integrated mode the app starts its own source host (<see cref="SourceHostProcess"/>); external mode is unchanged.
    /// </summary>
    internal static Task<ApplicationRuntime> CreateHostedAsync(StartupConfigurationSnapshot startup,
        IReadOnlyDictionary<string, string?> environment, CancellationToken cancellationToken = default)
        => OpenAsync(startup, environment, hosted: true, cancellationToken);

    /// <summary>
    /// The source host gets the same source settings Suwayomi got (source-host.env, EXTENSION_STORES, FlareSolverr with
    /// the solver timeout), minus the Suwayomi-only server keys and the user-agent java agent; the host sets its own
    /// user agent.
    /// </summary>
    internal static IReadOnlyDictionary<string, string> SourceHostEnvironment(AutoSourcarrSettings settings, SourceEngineEnvironment launch,
        IReadOnlyDictionary<string, string?> environment, IEnumerable<AutoSourcarr.Core.Connections.ConnectionConfig>? solvers = null)
    {
        var result = launch.BuildLaunch(environment, settings).Launch.ToDictionary(pair => pair.Key, pair => pair.Value, StringComparer.Ordinal);
        foreach (var key in new[] { "JAVA_TOOL_OPTIONS", "BIND_IP", "BIND_PORT", "AUTH_MODE", "BASIC_AUTH_ENABLED", "WEB_UI_ENABLED",
            "INITIAL_OPEN_IN_BROWSER_ENABLED", "AUTOSOURCARR_SOURCE_UA_REVISION", "AUTOSOURCARR_SOURCE_UA_STATUS" })
            result.Remove(key);
        // Phase 13: the native launcher's environment guard is gone with it; the same loader and injection keys never
        // reach the JVM (source-host.env is admin-edited, but a dynamic-loader or runtime hook there would run code in
        // the host outside the extension model). Malformed or oversized names are dropped too.
        foreach (var key in result.Keys.Where(LoaderKey).ToArray()) result.Remove(key);
        // 0.5.1: the setting can only turn the WebView off; WEBVIEW_ENABLED=false in source-host.env stays off as well.
        if (!settings.SourceWebViewEnabled) result["WEBVIEW_ENABLED"] = "false";
        result["SOURCE_MIN_INTERVAL_MS"] = Math.Clamp(settings.SourceMinIntervalMs, 0, 60_000).ToString(System.Globalization.CultureInfo.InvariantCulture);
        // CON-2: enabled FlareSolverr/Byparr connections are the fallback after the built-in WebView (cookies only).
        result["AUTOSOURCARR_SOLVERS"] = AutoSourcarr.Core.Connections.Types.SolverConnectionType.HostEnvironment(solvers ?? []);
        return result;
    }

    /// <summary>AUTOSOURCARR_LOG_STDOUT=true (the image sets it): log lines also go to stdout (docker logs).</summary>
    private static bool StdoutLogging() =>
        string.Equals(System.Environment.GetEnvironmentVariable("AUTOSOURCARR_LOG_STDOUT")?.Trim(), "true", StringComparison.OrdinalIgnoreCase);

    private int _librarySeeding;

    /// <summary>
    /// 0.5.1: a migrated instance's library starts empty while its works are subscribed in the main Suwayomi; once the
    /// subscribed set is known, a never-used library takes them over (LibraryManager.SeedFromSubscriptionsAsync). In the
    /// background; at most one run at a time.
    /// </summary>
    private void SeedLibraryFromSubscriptions()
    {
        if (_libraryManager is not { } manager || _library is not { } library) return;
        // Only a live list from the main Suwayomi (ok=true), never the restored display snapshot, which may be old.
        var payload = library.CachedSubbedPayload();
        if (payload["ok"] is not JsonValue live || !live.TryGetValue<bool>(out var ok) || !ok) return;
        if (payload["entry_ids"] is not JsonArray ids || ids.Count == 0) return;
        var entries = ids.Select(node => node is JsonValue value && value.TryGetValue<long>(out var id) ? id : 0).Where(id => id > 0).ToList();
        if (entries.Count == 0 || Interlocked.Exchange(ref _librarySeeding, 1) == 1) return;
        _ = Task.Run(async () =>
        {
            try
            {
                var added = await manager.SeedFromSubscriptionsAsync(entries, _healthStop.Token).ConfigureAwait(false);
                if (added > 0)
                {
                    Logs.Record("Library", added.ToString(System.Globalization.CultureInfo.InvariantCulture) + " of " + entries.Count.ToString(System.Globalization.CultureInfo.InvariantCulture)
                        + " works subscribed in the main Suwayomi were added to the library (monitoring off; the rest are no longer in the catalogue or are the same work).");
                    Events.Debounce("library", LiveWindow, "status");
                }
            }
            catch (OperationCanceledException) { }
            catch (Exception error)
            {
                var message = "Adding the works subscribed in the main Suwayomi to the library failed (" + error.GetType().Name + ": " + error.Message + "); it is tried again at the next library refresh.";
                Logs.Record("Library", message);
                Errors.Record("Library", message, key: "library-seed");
            }
            finally { Interlocked.Exchange(ref _librarySeeding, 0); }
        });
    }

    internal const string NoExternalOwnerMessage = "External sign-in has no owner: no account is bound to an external user, so nobody can "
        + "manage accounts, sign-in settings or the admin token. Set AUTH_OWNER_EXTERNAL_USER to your sign-in name at the provider and restart.";

    /// <summary>The external sign-in problem (no or unusable AUTH_TRUSTED_PROXIES, or 0.6.0: no bound owner), or null.</summary>
    // 0.6.1 (audit a8): also basic sign-in while the owner has two-factor sign-in (basic cannot ask for the code).
    internal string? SignInProblem => Settings.AuthMethod != "external"
        ? (_access is { } basic ? AutoSourcarr.Api.Endpoints.AccountsV1Endpoints.BasicOwnerTwoFactorProblem(basic.Accounts, Settings) : null)
        : AutoSourcarr.Core.Settings.TrustedProxies.Problems(Settings.AuthTrustedProxies, external: true).FirstOrDefault() ?? ExternalOwnerProblem
            // 0.6.0: a bad AUTH_LOCAL_NETWORKS entry (set in Compose or config.json; the settings page refuses it) matches nothing.
            ?? (Settings.AuthFallbackMethod == "forms" ? AutoSourcarr.Core.Settings.TrustedProxies.NetworkProblems(Settings.AuthLocalNetworks, "AUTH_LOCAL_NETWORKS").FirstOrDefault() : null);

    /// <summary>
    /// 0.6.0: what the Status page says about working external sign-in: the address the word gateway resolved to, and the
    /// forms fallback (AUTH_FALLBACK_METHOD) with who it is offered to and whether the owner can use it yet.
    /// </summary>
    internal string SignInDetail
    {
        get
        {
            var settings = Settings;
            var text = "External sign-in trusts identity headers only from AUTH_TRUSTED_PROXIES";
            if (AutoSourcarr.Core.Settings.TrustedProxies.GatewayNote(settings.AuthTrustedProxies) is { } gateway)
                text += " (" + gateway + "). " + AutoSourcarr.Core.Settings.TrustedProxies.GatewayHint;
            else text += ".";
            // 0.6.0 (AUTH_PROXY_SECRET): said either way, never the value.
            text += settings.AuthProxySecret.Trim().Length > 0
                ? " A proxy secret is set (AUTH_PROXY_SECRET): a request from a trusted address counts as the proxy only with the matching X-AutoSourcarr-Proxy-Secret header."
                : " No proxy secret is set (AUTH_PROXY_SECRET, optional): the address alone decides.";
            if (settings.AuthProxySecret.Trim().Length is > 0 and < 16)
                text += " The secret is shorter than 16 characters, which is easy to guess: use a longer one.";
            if (settings.AuthFallbackMethod != "forms") return text + " Requests from other addresses are refused (AUTH_FALLBACK_METHOD=none).";
            text += " Requests from " + (settings.AuthLocalNetworks.Trim().Length > 0 ? "AUTH_LOCAL_NETWORKS (" + settings.AuthLocalNetworks.Trim() + ") that are not a trusted proxy" : "every other address")
                + " get the login page (AUTH_FALLBACK_METHOD=forms); identity headers are ignored there.";
            if (_access is { } access && access.Accounts.Accounts().FirstOrDefault(account => account.Role == AutoSourcarr.Core.Accounts.Role.Owner) is { HasPassword: false })
                text += " The owner has no password yet and cannot sign in on the login page: set one under Settings > Security while signed in through the sign-in portal.";
            return text;
        }
    }

    /// <summary>0.6.0: external sign-in makes an owner only of the bound account; without one the owner-only pages are closed to everyone.</summary>
    internal string? ExternalOwnerProblem => Settings.AuthMethod == "external" && _access is { } access
        && !access.Accounts.Accounts().Any(account => account.Role == AutoSourcarr.Core.Accounts.Role.Owner && account.Source == "external")
            ? NoExternalOwnerMessage : null;

    /// <summary>Phase 13 audit: a persistent admin notice while external sign-in cannot trust any proxy.</summary>
    private void RecordSignInNotice()
    {
        // 0.6.1 (audit a8): basic sign-in with two-factor on for the owner: said at start, in the server log and as a notice.
        if (Settings.AuthMethod == "basic" && SignInProblem is { } basic)
        {
            Errors.Record("Sign-in", basic, key: "auth-basic-owner-two-factor", pinned: true, statusCode: 503, errorType: "AuthBasicOwnerTwoFactor");
            Console.WriteLine("AutoSourcarr: " + basic);
        }
        if (Settings.AuthMethod != "external") return;
        if (AutoSourcarr.Core.Settings.TrustedProxies.Problems(Settings.AuthTrustedProxies, external: true).FirstOrDefault() is { } problem)
            Errors.Record("Sign-in", problem, key: "auth-trusted-proxies", pinned: true, statusCode: 503, errorType: "AuthTrustedProxiesMissing");
        if (ExternalOwnerProblem is { } owner)
            Errors.Record("Sign-in", owner, key: "auth-external-owner", pinned: true, statusCode: 503, errorType: "AuthExternalOwnerMissing");
    }

    /// <summary>Environment keys that load or inject code (dynamic loader, .NET/CLR hooks, JVM option files) or are not plain names.</summary>
    internal static bool LoaderKey(string key) =>
        key.Length is 0 or > 128 || !key.All(c => char.IsAsciiLetterOrDigit(c) || c == '_') || char.IsAsciiDigit(key[0])
        || key is "GTK_MODULES" or "GTK_PATH" or "GIO_EXTRA_MODULES" or "GDK_PIXBUF_MODULE_FILE" or "GCONV_PATH" or "LOCPATH" || key.StartsWith("MALLOC_", StringComparison.Ordinal)
        || key is "_JAVA_OPTIONS" or "JDK_JAVA_OPTIONS" or "CLASSPATH" or "BASH_ENV" or "ENV" or "SHELLOPTS"
        || key.StartsWith("LD_", StringComparison.Ordinal) || key.StartsWith("DOTNET_", StringComparison.Ordinal)
        || key.StartsWith("CORECLR_", StringComparison.Ordinal) || key.StartsWith("COMPlus_", StringComparison.Ordinal)
        || key.StartsWith("PYTHON", StringComparison.Ordinal);

    private static async Task<ApplicationRuntime> OpenAsync(StartupConfigurationSnapshot startup,
        IReadOnlyDictionary<string, string?> environment, bool hosted, CancellationToken cancellationToken, bool offline = false)
    {
        ArgumentNullException.ThrowIfNull(startup); ArgumentNullException.ThrowIfNull(environment);
        var owner = new ApplicationRuntime(startup.Settings) { _offline = offline };
        try
        {
            // Phase 14 offline open (cutover tool): the job queue holds everything queued during composition, so no
            // background job (feeds, metadata lookups, imports) runs; the one-time startup steps run in RunOfflineStartupAsync.
            if (offline) await owner.Jobs.StopBackgroundAsync("offline migration run").ConfigureAwait(false);
            owner.Privacy.Register(environment);
            owner.Privacy.Register(SettingsLoader.ToEnvironment(startup.Settings, includeSecrets: true)
                .ToDictionary(pair => pair.Key, pair => (string?)pair.Value, StringComparer.Ordinal));
            // CON-5: every secret kept in config.json is redacted too, not only the ones the settings model reads
            // (source-host and kept extra values, e.g. old Authelia passwords copied by the conversion).
            foreach (var (_, section) in new ConfigStore(startup.ConfigurationRoot).Load().Sections())
                owner.Privacy.Register(section.Where(pair => SettingsSecrets.IsSecretKey(pair.Key))
                    .ToDictionary(pair => pair.Key, pair => pair.Value, StringComparer.Ordinal));
            cancellationToken.ThrowIfCancellationRequested();
            await owner.Io.RunAsync(() =>
            {
                // Reuse the existing ~ expansion and strict external DATABASE_DIR checks.
                // An absent configured database mount must never become an empty replacement.
                var data = DatabasePaths.Resolve(startup.Settings with { DatabaseDir = null }).Directory;
                owner._dataDirectory = data;
                // 0.6.0: the instance locks first, then an interrupted database swap is replayed, and only then the strict
                // check that a separate DATABASE_DIR holds both files (the swap has them set aside under other names; the
                // check used to end every start with "DATABASE_DIR is missing catalog.sqlite" before the journal was read).
                owner._roots = InstanceRoots.Acquire([data, startup.ConfigurationRoot, DatabasePaths.Locate(startup.Settings).Directory]);
                var (paths, recoveredSwap) = AutoSourcarr.Core.Backup.InstanceBackupStore.ResolvePaths(startup.Settings, data, startup.ConfigurationRoot);
                // PERF-9: diagnostics name the instance folders, never their absolute paths.
                owner.Privacy.RegisterPath("data", data); owner.Privacy.RegisterPath("config", startup.ConfigurationRoot);
                owner.Privacy.RegisterPath("database", paths.Directory); owner.Privacy.RegisterPath("library", startup.Settings.LibraryDir);
                owner._pathsScrubbed = true;
                owner._database = new(startup.Settings, paths);
                // Phase 12: before any database is opened, an interrupted swap is finished or undone and an armed restore
                // is applied (journalled); then SET-9 takes an automatic backup before every update or migration. A failed
                // migration swaps the databases back and the app starts in its minimal safe mode (no retry loop).
                owner._backups = new AutoSourcarr.Core.Backup.InstanceBackupStore(data, startup.ConfigurationRoot, owner.Database, Version);
                owner._backups.Scrub = owner.Privacy.Text;
                // 0.5.3: these lines are also written to stdout at once; the support log only records them after the
                // start finished, so a start that failed afterwards lost what the restore or update did.
                void Upgrade(string message)
                {
                    owner._upgradeLog.Add(message);
                    if (StdoutLogging()) Console.Out.WriteLine(DateTimeOffset.UtcNow.ToString("O", System.Globalization.CultureInfo.InvariantCulture) + " [Update] " + owner.Privacy.Text(message));
                }
                // 0.6.0: no failure of these steps may end the process: under a container restart policy that is a restart
                // loop without any UI to restore a backup with. Each one ends in the safe mode with its scrubbed message.
                AutoSourcarr.Core.Backup.UpgradeOutcome StartFailed(string step, Exception error)
                {
                    var message = owner.Privacy.Text(AutoSourcarr.Core.Diagnostics.ErrorText.Of(error));
                    Upgrade(step + " failed at start (" + message + "); starting in safe mode.");
                    return new(AutoSourcarr.Core.Backup.UpgradeGuard.StartFailed, null, Version, null, message);
                }
                // 0.6.1 (audit s40): with AUTH_RESET_OWNER set, a restore whose secrets were opened before is not applied.
                try { owner._restoreResult = owner._backups.ApplyAtStart(Upgrade, recoveredSwap, startup.Settings.AuthResetOwner); }
                catch (Exception error) when (error is not OutOfMemoryException) { owner._upgrade = StartFailed("The restore step", error); }
                // 0.6.0: the settings of this process were loaded before the restore replaced config.json. The image restarts
                // (exit 75, like the setup restart) so everything runs on the restored settings, not only the Settings page.
                if (hosted && owner._upgrade is null && owner._restoreResult?["status"]?.GetValue<string>() == "restored"
                    && owner._restoreResult["settings_changed"]?.GetValue<bool>() == true)
                    throw new RestartRequiredException("The restore replaced config.json; AutoSourcarr restarts to load the restored settings.");
                owner._upgrade ??= AutoSourcarr.Core.Backup.UpgradeGuard.Run(owner._backups, owner.Database,
                    () => new SchemaMigrator(owner.Database).Initialize(), Upgrade);
                if (!owner._upgrade.SafeMode)
                {
                    try { owner._preferences = new(owner.Database); }
                    catch (Exception error) when (error is not OutOfMemoryException) { owner._upgrade = StartFailed("Opening the catalogue", error); }
                }
                owner._logs = new(owner._logIo, owner.Identity, owner.Privacy, data)
                {
                    // 0.5.1: the image sets AUTOSOURCARR_LOG_STDOUT=true so docker logs shows the app's log; "false" in Compose turns it off.
                    Mirror = StdoutLogging() ? Console.Out : null,
                };
                var bloodLog = owner._logs;
                Core.BloodCore.MatchingCore.SetLog(line => bloodLog.Record("matching-core", line));
                return 0;
            }, cancellationToken).ConfigureAwait(false);
            // 0.6.1 (SET-11): notifications are built before the safe-mode branch, so a failed update is told there too.
            owner.OpenNotifications(startup);
            if (owner._upgrade?.SafeMode == true)
            {
                owner.OpenSafeMode(startup);
                return owner;
            }
            var useHost = hosted && startup.Settings.SourceEngineMode == "integrated";
            if (!useHost && startup.Settings.SourceEngineMode == "integrated")
                throw new InvalidDataException("Integrated source mode needs the app's own source host (the 0.5.0 image).");
            var launch = new SourceEngineEnvironment(startup.ConfigurationRoot, "/home/suwayomi/.local/share/Tachidesk", owner.Privacy);
            // CON-1/CON-5: the Connections menu (config.json "connections", secrets encrypted); solvers feed the host launch.
            owner._connections = new AutoSourcarr.Core.Connections.ConnectionStore(startup.ConfigurationRoot,
                new AutoSourcarr.Core.Connections.ConnectionTypes([.. AutoSourcarr.Core.Connections.Types.SolverConnectionType.All,
                    .. AutoSourcarr.Core.Connections.Types.IntegrationConnectionTypes.All]),
                owner._dataDirectory, registerSecrets: values => owner.Privacy.Register(values),
                settingValues: () => owner._apiV1 is { } api ? api.Editor.Effective() : new Dictionary<string, string?>(),
                warn: message => owner.Logs.Record("Connections", message));
            // Keyed calls (MalwareBazaar Auth-Key, Suwayomi Basic) never follow a redirect: the key must not reach another host.
            owner._integrationHttp = new System.Net.Http.SocketsHttpHandler { UseProxy = false, ConnectTimeout = TimeSpan.FromSeconds(10),
                PooledConnectionLifetime = TimeSpan.FromMinutes(5), AutomaticDecompression = System.Net.DecompressionMethods.All, AllowAutoRedirect = false };
            if (useHost)
            {
                var (java, jar) = SourceHostProcess.Locate(environment);
                // Built for every launch: a restarted host gets the saved browser identity and repositories.
                var process = new SourceHostProcess(java, jar, Path.Combine(owner._dataDirectory!, "source-host"), 4567,
                    () => SourceHostEnvironment(owner.Settings, launch, environment, owner.EnabledSolvers()),
                    line => owner.Logs.Record("Source host", line))
                {
                    // Phase 13 (SRC-5): Landlock sandbox launcher, optional low-rights user (AUTOSOURCARR_SOURCE_HOST_*).
                    Sandbox = SourceHostSandboxOptions.FromEnvironment(environment),
                    // 0.5.1: a pinned notice while the app runs the host without the WebView after it crashed it.
                    WebViewTurnedOff = reason => owner.Errors.Record("WebView", reason, key: "source-webview-crash", pinned: true, statusCode: 503,
                        errorType: "SourceWebViewCrashed"),
                };
                owner._hostProcess = process;
                owner._webView = new AutoSourcarr.Core.Sources.WebView.SourceWebViewBroker(() => process.Running
                    ? new AutoSourcarr.Core.Sources.WebView.SourceHostEndpoint(new Uri(process.BaseUrl), process.Token) : null);
                owner.Privacy.Register(new Dictionary<string, string?> { ["source_host_token"] = process.Token });
                try { await process.StartAsync(TimeSpan.FromMinutes(3), cancellationToken).ConfigureAwait(false); }
                catch (Exception error) when (error is TimeoutException or InvalidOperationException or System.ComponentModel.Win32Exception)
                {
                    // Like the native engine: the app starts on its cached data, the status shows the source engine
                    // error and the host keeps being started on the back-off ladder.
                    owner.Logs.Record("Source host", "The source host did not start: " + error.Message);
                    owner.Errors.Record("Source engine", "The source host did not start: " + error.Message, "source-host-start");
                }
                catch { await process.DisposeAsync().ConfigureAwait(false); throw; }
                owner._source = await SourceEngineController.CreateHostedAsync(startup.Settings, process, launch, environment, owner._admin,
                    owner.Io, owner.Preferences, owner.Privacy, owner.Errors).ConfigureAwait(false);
            }
            else owner._source = await SourceEngineController.CreateExternalAsync(startup.Settings, launch, environment, owner._admin, owner.Io,
                owner.Preferences, owner.Privacy, owner.Errors).ConfigureAwait(false);
            // Task history survives restarts (0.4.x task_journal): finished tasks are reloaded, interrupted ones are marked.
            owner._journal = new TaskJournal(owner.Database, owner.Tasks, owner.Io, owner.Privacy, log: line => owner._logs?.Record("Tasks", line));
            await owner._journal.StartAsync(cancellationToken).ConfigureAwait(false);
            owner.RecordUpgrade();
            // PERF-2: cgroups for job processes are named per instance, so two instances never share one.
            AutoSourcarr.Core.Jobs.ProcessResourceLimits.InstanceName = owner.Identity.InstanceId.Length > 12 ? owner.Identity.InstanceId[..12] : owner.Identity.InstanceId;
            owner._attention = new(owner.Database, owner.Io, privacy: owner.Privacy);
            owner._source.Client.Attention = owner._attention;
            owner._catalogue = await CatalogueRuntime.CreateAsync(owner.Database, owner._catalogueWriteGate,
                owner._dataDirectory!, () => owner.Settings, owner.Io, owner._source.Client, owner.Tasks, owner.Lanes, owner.Logs, cancellationToken).ConfigureAwait(false);
            owner._access = OpenAccounts(owner, startup);
            owner.RecordSignInNotice(); // 0.6.0: after the accounts are open, it also reports a missing external owner
            owner._sourceConfiguration = new AutoSourcarr.Core.Sources.Configuration.SourceConfigurationStore(owner.Database, owner._catalogueWriteGate,
                () => owner.Settings.SourceLanguages.Split(',', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries).ToHashSet(StringComparer.Ordinal),
                // Discovery and duplicate invalidations are acted on by the matching phase (8); recorded until then.
                effect => owner.Logs.Record("Sources", "Source choices changed (" + effect.Kind + ")."));
            owner._sourcePreferences = new AutoSourcarr.Core.Sources.Controls.SourcePreferenceService(owner._source.Client, owner._admin,
                () => (owner._source.Cached().Ready || owner.Settings.SourceEngineMode == "external", 0), owner.Privacy);
            owner._repositories = new(new CanonicalConfiguration(startup.ConfigurationRoot));
            owner._publicFetcher = new();
            owner._repositoryPreview = new(owner._publicFetcher);
            var maintenanceRoot = Path.Combine(owner._dataDirectory!, "source-maintenance");
            // Live topic source-health: one event per window with the checked source ids.
            var healthStore = new SourceHealthStore(owner.Database, owner.Privacy, record: row =>
                owner.Events.PulseKeys("source-health", LiveWindow, "source_ids", [JsonValue.Create(row["source_id"]?.ToString() ?? "")!], "check"));
            var orphans = new AutoSourcarr.Core.Sources.Inventory.SourceOrphans(maintenanceRoot, owner._source.Client, owner._publicFetcher!,
                SourceInventoryServices.BundledSeed, scrub: owner.Privacy.Text)
            { InventoryChanged = () => owner.Events.Debounce("orphans", LiveWindow, "inventory") };
            // SRC-8: before a repair, a newer version listed by a configured repository replaces it (same listing rule as the orphan labels).
            var domainRepair = new AutoSourcarr.Core.Repair.Migration.DomainRepair(maintenanceRoot, owner._source.Client, owner._admin, owner._publicFetcher,
                officialReplacement: async (package, token) =>
                {
                    using var deadline = CancellationTokenSource.CreateLinkedTokenSource(token);
                    deadline.CancelAfter(TimeSpan.FromSeconds(15));
                    var rows = await orphans.ReadInventoryAsync(deadline.Token).ConfigureAwait(false);
                    var configured = owner._apiV1 is { } api ? SourceInventoryV1Endpoints.ConfiguredRepositories(api) : null;
                    return AutoSourcarr.Core.Sources.Inventory.SourceOrphans.MaintainedVersion(rows, package, configured);
                });
            // 0.6.0 (audit 06 #6): repair reports say what the source host runs under (reporting only).
            domainRepair.SourceSandbox = () => owner._hostProcess?.SandboxState;
            domainRepair.ReportWritten = package => owner.Events.PulseKeys("repairs", LiveWindow, "packages", [JsonValue.Create(package)!], "report");
            owner._repairReport = domainRepair.LastReport; // 0.6.1: "a repair proposal is waiting" (ApplicationRuntime.Notifications.cs)
            // Hard rule 6: one store of the user's Fixed verdicts, shown in Tasks → Repairs and Sources → Health (audit A10).
            var repairConfirmations = new AutoSourcarr.Core.Repair.RepairConfirmations(maintenanceRoot);
            var maintenance = new AutoSourcarr.Core.Sources.Inventory.SourceMaintenanceState(maintenanceRoot, startup.ConfigurationRoot);
            owner._health = new SourceHealthCoordinator(healthStore, owner._source.Client, owner.Io, owner.Lanes,
                owner.Tasks, new RepairConfirmationObservations(repairConfirmations, domainRepair, message => owner.Errors.Record("Source repair", message, key: "repair-confirmations")), () => owner._source.Cached().Ready || owner.Settings.SourceEngineMode == "external", owner.Privacy,
                onWorking: package => domainRepair.QueueKeepLastWorking(package, error => owner.Errors.Record("Source repair",
                    "Keeping the last working jar of " + package + " failed: " + error.Message, "source-last-working|" + error.GetType().Name)))
            { Jobs = owner.Jobs };
            if (useHost)
            {
                // 0.6.0 (audit 06 #4, hard rule 5): a repair that was interrupted after its jar was installed recorded no
                // outcome; once the source host answers, the jar from before that repair is installed again.
                var stop = owner._healthStop.Token;
                _ = Task.Run(async () =>
                {
                    try
                    {
                        while (!owner._source.Cached().Ready) await Task.Delay(TimeSpan.FromSeconds(5), stop).ConfigureAwait(false);
                        foreach (var report in await domainRepair.RecoverInterruptedAsync(stop).ConfigureAwait(false))
                            owner.Logs.Record("Source repair", "Interrupted repair of " + (report["package"]?.GetValue<string>() ?? "") + ": " + (report["message"]?.GetValue<string>() ?? ""));
                    }
                    catch (OperationCanceledException) when (stop.IsCancellationRequested) { }
                    catch (Exception error) { owner.Errors.Record("Source repair", "Restoring after an interrupted repair failed: " + error.Message, "source-repair-recovery|" + error.GetType().Name); }
                }, CancellationToken.None);
                owner._autoRepair = AutoSourcarr.Core.Repair.Migration.AutoRepairWatcher.Create(maintenanceRoot, maintenance, healthStore, orphans, domainRepair,
                    owner._publicFetcher, ready: () => owner._source.Cached().Ready,
                    record: summary => owner.Logs.Record("Source repair", "Automatic repair pass: " + (summary["message"]?.GetValue<string>() ?? "")),
                    // REP-7: every automatic attempt is a source-auto-repair job (Tasks → Repairs).
                    runner: AutoSourcarr.Core.Repair.Migration.AutoRepairWatcher.JobRunner(owner.Jobs));
                var watcher = owner._autoRepair;
                owner._autoRepairLoop = Task.Run(() => watcher.RunAsync(error => owner.Errors.Record("Source repair", error.Message,
                    "source-auto-repair|" + error.GetType().Name), owner._healthStop.Token));
            }
            // REP-1: source code and the installed package of each source (raws routes, original-APK evidence) on the source host.
            SourceRawRoutes? rawRoutes = null;
            // Phase 13 (REP-5, hard rule 13): code-running repair steps go through the Landlock repair runner or are refused.
            owner._repairIsolation = useHost ? new AutoSourcarr.Core.Repair.Runner.RepairIsolation(owner._dataDirectory!, line => owner.Logs.Record("Source repair", line)) : null;
            if (useHost)
            {
                try
                {
                    var rawShared = new AutoSourcarr.Core.Repair.RawStore(Path.Combine(owner._dataDirectory!, "sources", "raw"), publicCode: true);
                    var rawPrivate = new AutoSourcarr.Core.Repair.RawStore(Path.Combine(maintenanceRoot, "raw-private"));
                    var rawRequests = new PrivateDocumentStore(Path.Combine(maintenanceRoot, "raw-requests"));
                    var repairHistory = new AutoSourcarr.Core.Repair.RepairHistory(new PrivateDocumentStore(Path.Combine(maintenanceRoot, "history")));
                    repairHistory.Load();
                    owner._rawRepositories = new AutoSourcarr.Core.Repair.RawRepositoryCache(Path.Combine(maintenanceRoot, "raw-downloads"), rawShared, owner._publicFetcher!);
                    owner._rawInstalled = new AutoSourcarr.Core.Sources.Inventory.HostRawInstalledSources(owner._source.Client, maintenanceRoot,
                        () => { var status = owner._source.Cached(); return (status.Ready, (long)status.Restarts); }, owner.Io);
                    IReadOnlyList<string> ConfiguredIndexes()
                    {
                        try
                        {
                            return (owner._repositories?.Snapshot()["repositories"] as JsonArray ?? []).OfType<JsonObject>()
                                .Select(row => row["url"] is JsonValue url && url.TryGetValue<string>(out var text) ? text : "")
                                .Where(url => url.Length > 0).ToList();
                        }
                        catch (Exception error) when (error is IOException or InvalidDataException or UnauthorizedAccessException or ArgumentException
                            or InvalidOperationException or System.Text.Json.JsonException) { return []; }
                    }
                    var repositories = owner._rawRepositories;
                    owner._raws = new AutoSourcarr.Core.Repair.SourceRawService(
                        () => new AutoSourcarr.Core.Repair.SourceRawCatalog(rawShared, rawPrivate, rawRequests, repositories, owner._publicFetcher!),
                        owner._rawInstalled, owner._admin, ConfiguredIndexes, () => new JsonArray(),
                        owner.Io, owner.Lanes, owner.Tasks, owner.Privacy, message => owner.Logs.Record("Source code", message), repairHistory) { Jobs = owner.Jobs };
                    owner._baselines = new AutoSourcarr.Core.Sources.Inventory.SourceBaselineStore(owner._rawInstalled, maintenanceRoot, owner.Io);
                    rawRoutes = new SourceRawRoutes
                    {
                        Service = owner._raws, Installed = owner._rawInstalled, AdminLock = owner._admin, Io = owner.Io, History = repairHistory,
                        Reconstruction = new IsolatedRawReconstruction(owner._repairIsolation!, NoRawReconstruction.Instance),
                    };
                }
                catch (Exception error) when (error is IOException or InvalidDataException or UnauthorizedAccessException or AutoSourcarr.Core.Repair.RepairHistoryConflictException)
                {
                    owner.Errors.Record("Source code", "Source-code storage could not be opened: " + error.Message, "source-raw-storage|" + error.GetType().Name);
                    rawRoutes = null;
                }
            }
            if (!offline) owner._healthMonitor = Task.Run(() => owner._health.RunMonitorAsync(error => owner.Errors.Record("Source health", error.Message, "source-health-monitor"),
                owner._healthStop.Token));
            // 0.5.4: the update notice (newer image on ghcr.io and its CHANGELOG), checked every UPDATE_CHECK_MINUTES.
            owner._updates = new AutoSourcarr.Core.Updates.ReleaseUpdates(Version, Path.Combine(owner._dataDirectory!, "update-check.json"));
            owner._updates.NewVersion = latest => owner.Logs.Record("Update", "AutoSourcarr " + latest + " is available (this is " + Version + "); the banner at the top of the app (What's new) shows the changes.");
            if (!offline)
            {
                var updates = owner._updates;
                _ = Task.Run(() => updates.RunAsync(() => (owner.Settings.UpdateCheckEnabled, owner.Settings.UpdateCheckMinutes),
                    error => owner.Logs.Record("Update", "The update check failed: " + error.Message), owner._healthStop.Token));
            }
            owner._library = new AutoSourcarr.Core.Sources.Library.SuwayomiLibrary(owner.Database, owner.Preferences, () => owner.Settings,
                () => owner._main, owner.Io, error => owner.Logs.Record("Main library", error.Message));
            owner._library.StatusRefreshed = () => { owner.Events.Debounce("library", LiveWindow, "status"); owner.SeedLibraryFromSubscriptions(); };
            var matching = OpenMatching(owner, owner._library);
            // Phase 9B: catalogue sharing and portable identities record on the same decision log as matching.
            var sharingGallery = new AutoSourcarr.Core.Catalogue.Gallery.GalleryEvidenceService(owner.Database, owner._catalogueWriteGate);
            var sharingExchange = new AutoSourcarr.Core.Catalogue.Sharing.CatalogueExchange(owner.Database, owner._catalogueWriteGate, owner.Privacy,
                galleryEvidence: sharingGallery.CatalogueAdapter, structure: owner.Catalogue.Structure, invalidate: () => owner._duplicates?.Invalidate())
            { Log = matching.Decisions };
            var identities = new AutoSourcarr.Core.Catalogue.Sharing.PortableIdentityResolver(owner.Database);
            var catalogueReviews = new AutoSourcarr.Core.Catalogue.Sharing.CatalogueReviewTasks(sharingExchange, owner.Tasks, owner.Lanes, owner.Io) { Jobs = owner.Jobs };
            owner._catalogueReviews = catalogueReviews;
            var readerExtension = OpenReaderExtension(owner, environment);
            var libraryManager = owner._libraryManager!;
            owner._apiV1 = new ApiV1Services(() => owner.Settings, startup.ConfigurationRoot, startup.Conversion, startup.Environment,
                values => owner.Privacy.Register(values), new Core.Catalogue.CatalogueStatusStats(owner.Database, () => owner.Settings,
                    duplicates: () => owner._duplicates?.SnapshotSummary() ?? new JsonObject { ["ready"] = false }, pausedSources: owner.SourceResults.PausedCount,
                    activeJobs: names => owner.Jobs.Active(names), translationEnabled: () => owner._translator?.Enabled ?? false),
                owner.RequestRestart, health: owner.HealthAsync, databasePaths: () => owner.Database.Paths,
                moveDatabase: path => DatabaseRelocation.Move(owner.Database, path, directory => owner._apiV1!.Editor.SaveDatabaseDirectory(directory),
                    claimTarget: target => owner.KeepRoot(InstanceRoots.Acquire([target]))))
            {
                CheckDatabaseTarget = path => DatabaseRelocation.CheckTarget(owner.Database, path),
                Tasks = owner.Tasks, Jobs = owner.Jobs, Events = owner.Events, Errors = owner.Errors, Access = owner._access,
                InstanceId = owner.Identity.InstanceId,
                Updates = owner._updates,
                SourceInventory = new SourceInventoryServices
                {
                    Orphans = orphans, Maintenance = maintenance, AutoRepair = owner._autoRepair,
                    Client = owner._source.Client, AdminLock = owner._admin, Baselines = owner._baselines,
                    RecordError = error => owner.Errors.Record("Source orphans", error.Message, "source-orphans|" + error.GetType().Name)
                },
                SourceRepair = new SourceRepairServices
                {
                    Domain = domainRepair,
                    RecordError = error => owner.Errors.Record("Source repair", error.Message, "source-repair|" + error.GetType().Name)
                },
                Library = new LibraryV1Services { Library = owner._library },
                MatchingTitles = matching.Titles, ManualDecisions = matching.Manual, Maintenance = matching.Maintenance,
                Duplicates = matching.Duplicates, MixedEntries = matching.Mixed, TagSynonyms = matching.TagSynonyms, Review = matching.Review,
                CatalogueSharing = new CatalogueSharingV1Services
                {
                    Exchange = sharingExchange, Identities = identities, Reviews = catalogueReviews,
                    IdentityReview = new AutoSourcarr.Core.Catalogue.Sharing.IdentityReview(owner.Database, owner._catalogueWriteGate, identities) { Log = matching.Decisions },
                    AdminLock = owner._admin, Io = owner.Io,
                },
                Metadata = matching.Metadata, Discovery = matching.Discovery, Imports = matching.Imports,
                Chapters = matching.Reading.Chapters, Serving = matching.Reading.Serving, LibraryDownloads = matching.Reading.LibraryDownloads,
                CatalogueViews = matching.Reading.CatalogueViews, Tags = matching.Reading.Tags, ReaderExtension = readerExtension,
                UiPreferences = new UiPreferencesV1Services { Preferences = owner.Preferences, Io = owner.Io },
                InternalServices = owner.InternalServices,
                Backups = owner.BackupServices(after => sharingExchange.Export(after, 5000)),
                // An interrupted library monitoring pass re-runs its read-only observation (0.4.x library-monitor safe replay).
                SafeRetries = new Dictionary<string, Func<TaskRecord, CancellationToken, Task<JsonObject>>>(StringComparer.Ordinal)
                {
                    ["library-monitor"] = libraryManager.SafeReplayAsync,
                },
                Connections = new ConnectionsV1Services
                {
                    Store = owner._connections,
                    // CON-3 one-time import: reads the main library (read-only) into a stored plan; entries follow with matching (phase 8).
                    StartImport = (connection, force) => AutoSourcarr.Core.Connections.Types.SuwayomiImport.Enqueue(owner.Jobs, owner._dataDirectory!, async token =>
                    {
                        using var graph = new AutoSourcarr.Core.Connections.Types.SuwayomiGraphQlHttp(
                            AutoSourcarr.Core.Connections.Types.SuwayomiEndpoint.FromConnection(connection), owner._integrationHttp!);
                        return await AutoSourcarr.Core.Connections.Types.SuwayomiImport.ReadAsync(graph, DateTimeOffset.UtcNow, token).ConfigureAwait(false);
                    }, force, origin: "manual").Id,
                    ImportPlan = () => AutoSourcarr.Core.Connections.Types.SuwayomiImport.Load(owner._dataDirectory!),
                },
                Repair = new RepairV1Services
                {
                    MaintenanceRoot = maintenanceRoot,
                    ReadInstalledJar = (package, token) => owner._source.Client.ReadExtensionJarAsync(package, token),
                    Raws = rawRoutes,
                    RunnerCheck = owner._repairIsolation is { } isolation ? isolation.SelfCheckAsync : null,
                    Isolation = owner._repairIsolation is { } probe ? probe.Status : null,
                    // Hard rule 6: the user-confirmed "Fixed" verdicts survive restarts (Tasks → Repairs).
                    Confirmations = repairConfirmations,
                },
                Sources = new SourceServices
                {
                    Configuration = owner._sourceConfiguration!, Client = owner._source.Client, Preferences = owner._sourcePreferences!, AdminLock = owner._admin,
                    UploadStagingRoot = Path.Combine(owner._dataDirectory!, "source-upload-previews"),
                    // SRC-2: optional MalwareBazaar hash lookup from an enabled connection.
                    HashLookup = () =>
                    {
                        try
                        {
                            if (owner._connections?.Enabled("malwarebazaar").FirstOrDefault() is not { } bazaar || owner._integrationHttp is null) return null;
                            return AutoSourcarr.Core.Connections.Types.MalwareBazaarConnectionType.CreateClient(bazaar, owner._integrationHttp, TimeSpan.FromSeconds(5));
                        }
                        catch (Exception error) when (error is ArgumentException or ConfigurationException or IOException)
                        {
                            // A damaged connection only skips the optional hash check; the upload preview goes on and says so.
                            owner.Logs.Record("Connections", "The MalwareBazaar hash check is skipped: " + error.Message);
                            return null;
                        }
                    },
                    HashLookupProblem = () =>
                    {
                        try { return owner._connections?.Unusable("malwarebazaar") is { Count: > 0 } problems ? "the MalwareBazaar connection cannot be used (" + problems[0] + ")" : null; }
                        catch (Exception error) when (error is ConfigurationException or IOException or UnauthorizedAccessException) { return "the MalwareBazaar connection cannot be read (" + error.Message + ")"; }
                    },
                },
                SourceRuntime = new SourceRuntimeServices
                {
                    Engine = owner.SourceEngineJson, Client = owner._source.Client, Attention = owner._attention,
                    SourceCapabilities = () => owner._source?.CapabilityService, MainCapabilities = () => owner._mainCapabilities, AdminLock = owner._admin,
                    RecordError = error => owner.Errors.Record("Source attention", error.Message, "attention-retry|" + error.GetType().Name)
                },
                Diagnostics = new DiagnosticExporter(owner.Io, owner.Identity, owner.Errors, owner.Logs, () => owner.Settings, new RuntimeDiagnosticSources(owner)),
            };
            if (!string.IsNullOrWhiteSpace(startup.Settings.MainSuwayomiUrl))
            {
                owner._main = new(startup.Settings, startup.Settings.MainSuwayomiUrl,
                    username: startup.Settings.MainSuwayomiUsername, password: startup.Settings.MainSuwayomiPassword, privacy: owner.Privacy);
                owner._mainCapabilities = new(owner.Preferences, owner._main,
                    SourceEngineCapabilityIdentity.ConfiguredExternal(startup.Settings.MainSuwayomiUrl,
                        startup.Settings.MainSuwayomiUsername, startup.Settings.MainSuwayomiPassword), owner.Privacy, "main");
            }
            // CON-3: Suwayomi change feed (subscriptions, library diff, polling fallback) keeps the main-library view current.
            // It reads the same server as the library (Settings' MAIN_SUWAYOMI_URL first); a damaged connection only skips it.
            if (!offline) owner.StartSuwayomiFeed();
            // CON-5: a solver change restarts the source host (its solver list is read at launch); a Suwayomi change
            // reconnects the change feed.
            owner._connections.Changed += owner.OnConnectionChanged;
            if (owner._webView is not null)
                owner._webViewServices = new SourceWebViewServices
                {
                    Broker = owner._webView,
                    SourceBaseUrl = async (id, token) =>
                        (await owner._source.Client.SourcesAsync(token).ConfigureAwait(false))
                            .FirstOrDefault(row => row["id"]?.ToString() == id)?["baseUrl"] is JsonValue value && value.TryGetValue<string>(out var text) ? text : null,
                };
            try { await owner._library.RestoreDisplaySnapshotAsync(cancellationToken).ConfigureAwait(false); }
            catch (Exception error) when (error is not OperationCanceledException)
            { owner.Logs.Record("Main library", "Saved library snapshot could not be read (" + error.GetType().Name + ")."); }
            owner.SeedLibraryFromSubscriptions();
            cancellationToken.ThrowIfCancellationRequested();
            owner._writer = owner.WriteLogsAsync();
            if (offline) return owner;
            owner._sourceWatch = owner.WatchSourceAsync();
            owner._sourceStateWatch = owner.WatchSourceStateAsync();
            await owner._source.StartAsync().ConfigureAwait(false);
            if (owner._raws is not null) await owner._raws.StartAsync(cancellationToken).ConfigureAwait(false);
            owner.ScheduleStartupWork();
            cancellationToken.ThrowIfCancellationRequested();
            return owner;
        }
        catch (Exception primary)
        {
            owner._logs?.Record("Startup", "Application composition failed: " + AutoSourcarr.Core.Diagnostics.ErrorText.Of(primary));
            // 0.6.0: before the log store exists the reason was lost (docker logs showed only the error type). Once the
            // secrets and the instance folders are registered, the scrubbed message goes to stdout.
            if (owner._logs is null && owner._pathsScrubbed && primary is not (OperationCanceledException or RestartRequiredException))
                Console.Out.WriteLine(DateTimeOffset.UtcNow.ToString("O", System.Globalization.CultureInfo.InvariantCulture) + " [Startup] "
                    + owner.Privacy.Text("Application composition failed: " + AutoSourcarr.Core.Diagnostics.ErrorText.Of(primary)));
            try { await owner.DisposeAsync().ConfigureAwait(false); }
            catch (Exception cleanup) { throw new AggregateException("Application startup and owned cleanup failed.", primary, cleanup); }
            throw;
        }
    }

    internal Task BeginHttpStopAsync() => _http.StopAsync();

    internal void ConfigureHttp(IApplicationBuilder app, string staticRoot)
    {
        if (_configured || Stopping) throw new InvalidOperationException("The application HTTP lifetime cannot be configured again.");
        _configured = true;
        _static = new(Path.GetFullPath(staticRoot));
        _appRoot = Path.GetDirectoryName(Path.TrimEndingDirectorySeparator(_static.Root));
        if (_apiV1 is { } v1) { v1.Notifications = NotificationServices(); v1.Push = PushServices(); } // 0.6.1 (SET-11)
        if (_apiV1 is { } reportsApi) reportsApi.Reports = ReportServices(); // 0.6.2 (GST-5, GST-8): guest reports
        if (_apiV1 is { } requestApi) requestApi.Requests = OpenRequests(); // 0.6.2 (GST-3, GST-4): ApplicationRuntime.Requests.cs
        if (_apiV1 is { } votesApi) votesApi.Votes = VoteServices(); // 0.6.2 (GST-6, GST-7): ApplicationRuntime.Votes.cs
        app.Use(next => context => OwnRequestAsync(context, next));
        app.Use(next => context => NotificationSeenAsync(context, next)); // 0.6.1 (audit p11b): who still has admin reach, for notifications
        // Phase 12: in safe mode, and while a restore is armed for the next start, changes are refused.
        app.Use(next => context => WriteGateAsync(context, next));
        app.UseAutoSourcarrHttp(Version, () => Settings, RecordUnexpected, Admission, Lanes, Tasks, Privacy,
            prefix => Errors.ResolvePrefix(prefix), _access, OpenGuests()); // 0.6.2: guest invites, limits and cached guest reads
        app.UseStaticFiles(new StaticFileOptions { RequestPath = "/static", FileProvider = _static });
        app.UseEndpoints(endpoints =>
        {
            // 0.6.0: the icon set chosen with APP_ICON, read from the saved settings so a change shows on the next reload.
            // 0.6.1: the pages carry the set in their icon addresses and the icon routes answer with an ETag that names
            // it (AppIcons.Result): the chosen icon had been answered "304, unchanged" to browsers holding the old one.
            string? IconSet() => _apiV1 is { } api ? api.Editor.Effective().GetValueOrDefault("APP_ICON") : Settings.AppIcon;
            IResult Page(HttpContext context, string name)
            {
                context.Response.Headers.CacheControl = "no-store";
                return Results.Content(AutoSourcarr.Api.Http.AppIcons.Links(File.ReadAllText(Path.Combine(_static.Root, name)), IconSet()), "text/html; charset=utf-8");
            }
            // 0.6.2 (GST-1): a guest (device by invite, guest account, guest of the portal) gets the guest pages, which only
            // call routes a guest may use; the admin pages would ask for settings, tasks and events and be refused each time.
            endpoints.MapGet("/", (HttpContext context) => Page(context, AutoSourcarr.Api.Security.AccessControlMiddleware.CallerOf(context).Role == AutoSourcarr.Core.Accounts.Role.Guest
                && File.Exists(Path.Combine(_static.Root, "guest.html")) ? "guest.html" : "index.html"));
            endpoints.MapMethods("/api/v1/live", ["GET", "HEAD"], (Func<HttpContext, Task<IResult>>)LivenessAsync);
            endpoints.MapGet("/login", (HttpContext context) => Page(context, "login.html"));
            // 0.6.0: the full-page first-boot setup. The page itself is public like /login (no owner exists yet on a
            // fresh install); every API call it makes keeps its own access check.
            endpoints.MapGet("/setup", (HttpContext context) => Page(context, "setup.html"));
            // 0.6.2 (GST-2): the page a guest invite link opens. Public like /login; the link's code stays in the address
            // fragment (never sent to the server in a URL) and is exchanged by the page with POST /api/v1/guests/exchange.
            endpoints.MapGet(AutoSourcarr.Api.Security.AccessPolicy.GuestJoinPage, (HttpContext context) => Page(context, "guest-join.html"));
            endpoints.MapMethods("/favicon.ico", ["GET", "HEAD"], (HttpContext context) => AutoSourcarr.Api.Http.AppIcons.Result(context, _static.Root, IconSet(), "favicon.ico"));
            endpoints.MapMethods("/app-icon/{file}", ["GET", "HEAD"], (HttpContext context, string file) => AutoSourcarr.Api.Http.AppIcons.Result(context, _static.Root, IconSet(), file));
            MapInstallRoutes(endpoints, IconSet); // 0.6.1 (UI-15): the web manifest and the service worker
            if (_upgrade?.SafeMode == true)
            {
                // Minimal safe mode: sign-in, status/health, diagnostics, settings reads and System → Backups only.
                endpoints.MapApiV1(_apiV1!);
                return;
            }
            endpoints.MapUiPreferences(Preferences, Io, () => Settings);
            endpoints.MapErrors(Errors, Io, () => Settings);
            endpoints.MapEngineCompatibility(_source!.CapabilityService, _mainCapabilities, () => Settings, _admin);
            Catalogue.MapEndpoints(endpoints, Io, () => Settings, _admin);
            endpoints.MapApiV1(_apiV1!);
            endpoints.MapSourceWebView(() => _webViewServices, () => Settings);
            // Phase 6: repositories and source health under /api/v1 (same handlers as the stage-26 /api/admin wires).
            endpoints.MapSourceRepositories(_repositories!, _repositoryPreview!, Io, () => Settings, "/api/v1/source-repositories");
            endpoints.MapSourceHealth(_health!, () => Settings, _admin, "/api/v1/source-health");
        });
    }

    private async Task OwnRequestAsync(HttpContext context, RequestDelegate next)
    {
        IDisposable lease;
        try { lease = _http.Enter(); }
        catch (OperationCanceledException)
        {
            context.Response.Headers.RetryAfter = "5";
            await Results.Json(new { detail = "The application is shutting down." }, statusCode: 503).ExecuteAsync(context).ConfigureAwait(false);
            return;
        }
        using (lease)
        {
            var original = context.RequestAborted;
            using var linked = CancellationTokenSource.CreateLinkedTokenSource(original, _http.CancellationToken);
            context.RequestAborted = linked.Token;
            try { await next(context).ConfigureAwait(false); }
            finally { context.RequestAborted = original; }
        }
    }

    /// <summary>Enabled solver connections for the source host launch; a damaged store gives none instead of failing the launch.</summary>
    private List<AutoSourcarr.Core.Connections.ConnectionConfig>? EnabledSolvers()
    {
        if (_connections is not { } store) return null;
        try { return AutoSourcarr.Core.Connections.Types.SolverConnectionType.All.SelectMany(type => store.Enabled(type.Type)).ToList(); }
        catch (Exception error) when (error is ConfigurationException or IOException or UnauthorizedAccessException)
        {
            Logs.Record("Connections", "The solver connections could not be read; the source host starts without them: " + error.Message);
            return null;
        }
    }

    private void StartSuwayomiFeed()
    {
        if (_connections is not { } store || _integrationHttp is not { } http) return;
        try
        {
            if (store.MainSuwayomi() is not { } main) return;
            var feed = new AutoSourcarr.Core.Connections.Types.SuwayomiChangeFeed(AutoSourcarr.Core.Connections.Types.SuwayomiEndpoint.FromConnection(main), http,
                OnSuwayomiChange, error => Logs.Record("Main library feed", error.Message));
            feed.Start();
            _suwayomiFeed = feed;
        }
        catch (Exception error) when (error is ArgumentException or ConfigurationException or IOException or UnauthorizedAccessException)
        { Logs.Record("Main library feed", "The Suwayomi change feed did not start: " + error.Message); }
    }

    private void OnConnectionChanged(AutoSourcarr.Core.Connections.ConnectionChangedEvent change)
    {
        if (AutoSourcarr.Core.Connections.Types.SolverConnectionType.IsSolver(change.Type)) ScheduleHostRestart();
        else if (change.Type == AutoSourcarr.Core.Connections.ConnectionStore.MainSuwayomiType) _ = Task.Run(RestartSuwayomiFeedAsync);
    }

    /// <summary>
    /// Restarts the source host so it reads the changed solver list: 5 s after the last change (several quick changes
    /// restart once), and only while no administrator action holds the source lock (otherwise it waits another 5 s).
    /// The host keeps its data folder and token; requests during the restart wait or fail like after a host crash.
    /// </summary>
    private void ScheduleHostRestart()
    {
        if (_hostProcess is not { } host) return;
        var version = Interlocked.Increment(ref _hostRestartVersion);
        _ = Task.Run(async () =>
        {
            try
            {
                while (true)
                {
                    await Task.Delay(TimeSpan.FromSeconds(5), _healthStop.Token).ConfigureAwait(false);
                    if (Volatile.Read(ref _hostRestartVersion) != version) return; // a later change restarts instead
                    if (!await _admin.WaitAsync(0, _healthStop.Token).ConfigureAwait(false)) continue;
                    try { host.Recycle("the solver connections changed."); }
                    finally { _admin.Release(); }
                    return;
                }
            }
            catch (Exception error) when (error is OperationCanceledException or ObjectDisposedException) { }
        });
    }

    private async Task RestartSuwayomiFeedAsync()
    {
        try
        {
            await _feedGate.WaitAsync(_healthStop.Token).ConfigureAwait(false);
            try
            {
                if (Interlocked.Exchange(ref _suwayomiFeed, null) is { } old) await old.DisposeAsync().ConfigureAwait(false);
                if (_healthStop.IsCancellationRequested) return;
                StartSuwayomiFeed();
                Logs.Record("Main library feed", _suwayomiFeed is null ? "The Suwayomi connection changed; no main Suwayomi is set, so the change feed stopped."
                    : "The Suwayomi connection changed; the change feed reconnected.");
            }
            finally { _feedGate.Release(); }
        }
        catch (Exception error) when (error is OperationCanceledException or ObjectDisposedException) { }
    }

    private void OnSuwayomiChange(AutoSourcarr.Core.Connections.Types.SuwayomiChange change)
    {
        switch (change)
        {
            case AutoSourcarr.Core.Connections.Types.SuwayomiLibraryChanged library:
                _library?.Invalidate(); _library?.ScheduleStatusRefresh(force: true);
                Events.Publish("library", new JsonObject
                {
                    ["change"] = "suwayomi-library",
                    ["added"] = new JsonArray(library.Added.Select(id => (JsonNode)id).ToArray()),
                    ["removed"] = new JsonArray(library.Removed.Select(id => (JsonNode)id).ToArray())
                });
                break;
            case AutoSourcarr.Core.Connections.Types.SuwayomiChaptersChanged or AutoSourcarr.Core.Connections.Types.SuwayomiDownloadChanged:
                _library?.Invalidate(); _library?.ScheduleStatusRefresh(force: true);
                Events.Pulse("library", TimeSpan.FromSeconds(1), new JsonObject { ["change"] = "suwayomi-chapters" });
                break;
            case AutoSourcarr.Core.Connections.Types.SuwayomiFeedModeChanged mode:
                Events.Publish("connections", new JsonObject
                    { ["type"] = "suwayomi", ["feed"] = mode.Mode.ToString().ToLowerInvariant(), ["reason"] = mode.Reason });
                break;
        }
    }

    /// <summary>0.4.5 library_status: cache only (health never waits on main Suwayomi or the disk walk); refreshed in the background.</summary>
    private JsonObject LibraryStatus()
    {
        if (_library is not { } library) return new JsonObject { ["ok"] = null, ["checked"] = false };
        var result = library.CachedLibraryStatus();
        library.ScheduleStatusRefresh();
        return result;
    }

    /// <summary>
    /// Main Suwayomi for the health page: the last Test of the main Suwayomi connection and the change feed mode. Never
    /// waits on Suwayomi: a missing or older-than-5-minutes result starts one background test for a later health read.
    /// </summary>
    private JsonObject MainSuwayomiHealth(AutoSourcarrSettings settings)
    {
        AutoSourcarr.Core.Connections.ConnectionConfig? main = null;
        try { main = _connections?.MainSuwayomi(); }
        catch (Exception error) when (error is ConfigurationException or IOException or UnauthorizedAccessException) { _ = error; }
        var feed = _suwayomiFeed is { Failing: true } ? "failing" : _suwayomiFeed?.Mode.ToString().ToLowerInvariant() ?? "off";
        var feedError = _suwayomiFeed is { Failing: true } current ? Privacy.Text(current.PollError) : null;
        if (main is null || _connections is not { } store)
        {
            // A Suwayomi connection that is set but cannot be read is not "no main Suwayomi".
            IReadOnlyList<string> unusable;
            try { unusable = _connections?.Unusable("suwayomi") ?? []; }
            catch (Exception error) when (error is ConfigurationException or IOException or UnauthorizedAccessException) { unusable = [error.Message]; }
            return new JsonObject
            {
                ["ok"] = unusable.Count == 0 ? null : false, ["checked"] = false, ["configured"] = !string.IsNullOrWhiteSpace(settings.MainSuwayomiUrl) || unusable.Count != 0, ["url"] = settings.MainSuwayomiUrl,
                ["feed"] = feed, ["feed_error"] = feedError, ["warning"] = unusable.Count == 0 ? "No main Suwayomi is set (Settings: MAIN_SUWAYOMI_URL, or a Suwayomi connection)."
                    : "The main Suwayomi connection cannot be used: " + Privacy.Text(unusable[0]) + ". Enter its secrets again in Connections.",
            };
        }
        var last = store.LastTest(main.Id);
        if ((last is null || DateTimeOffset.UtcNow - last.At > TimeSpan.FromMinutes(5)) && Interlocked.CompareExchange(ref _suwayomiTesting, 1, 0) == 0)
        {
            var id = main.Id;
            _ = Task.Run(async () =>
            {
                try { await store.TestAsync(id, _healthStop.Token).ConfigureAwait(false); }
                catch (Exception error) when (error is not OutOfMemoryException) { _ = error; } // the next health read tries again
                finally { Volatile.Write(ref _suwayomiTesting, 0); }
            });
        }
        return new JsonObject
        {
            ["ok"] = last?.Ok, ["checked"] = last is not null, ["configured"] = true, ["url"] = main.Value("url"),
            ["connection_id"] = main.Id, ["feed"] = feed, ["feed_error"] = feedError,
            ["tested_at"] = last?.At.UtcDateTime.ToString("O", System.Globalization.CultureInfo.InvariantCulture),
            ["message"] = last is null ? null : Privacy.Text(last.Message),
            ["warning"] = last is null ? "Not tested yet; a background test has started." : last.Ok ? null : Privacy.Text(last.Message),
        };
    }

    /// <summary>
    /// /api/v1/health for the Status page (port of main.py health). Databases, counts and errors are real; the
    /// source engine is checked (phase 4); main Suwayomi reports its last connection test and the change feed (phase 7);
    /// translation reports the translation client's last check (phase 10; refreshed in the background).
    /// </summary>
    internal async Task<JsonObject> HealthAsync(CancellationToken cancellationToken)
    {
        var settings = Settings;
        JsonObject stats;
        try { stats = await _apiV1!.Status!.SnapshotAsync(cancellationToken).ConfigureAwait(false); }
        catch (Exception error) when (error is not OperationCanceledException)
        { stats = new JsonObject { ["error"] = "Status counts are not available (" + error.GetType().Name + ")." }; }
        var errors = Errors.Snapshot(5, includeResolved: false);
        var source = await SourceHealthAsync(settings, cancellationToken).ConfigureAwait(false);
        // 0.6.0: the app's own library counts (stats.library, cached with the other counts), so the Status and Statistics
        // tiles have numbers without a main Suwayomi; null while the counts are not available.
        var library = LibraryStatus();
        library["own_entries"] = stats["library"]?["entries"]?.DeepClone();
        library["own_downloaded_chapters"] = stats["library"]?["downloaded_chapters"]?.DeepClone();
        library["own_downloaded_bytes"] = stats["library"]?["downloaded_bytes"]?.DeepClone();
        return new JsonObject
        {
            ["ok"] = true,
            ["version"] = Identity.Version,
            ["captured_at"] = DateTimeOffset.UtcNow.ToString("O", System.Globalization.CultureInfo.InvariantCulture),
            ["instance_id"] = Identity.InstanceId,
            ["source_host"] = source,
            // SRC-5 / phase 13: what the source host and its WebView run under (Landlock sandbox, user); never blocks sources.
            ["source_sandbox"] = _hostProcess?.SandboxState.Json(),
            // 0.6.0: gateway is what the keyword in AUTH_TRUSTED_PROXIES resolved to at start ("gateway = 172.18.0.1"), null without the keyword.
            ["sign_in"] = new JsonObject
            {
                ["method"] = settings.AuthMethod, ["problem"] = SignInProblem,
                ["fallback"] = settings.AuthMethod == "external" ? settings.AuthFallbackMethod : null,
                ["gateway"] = settings.AuthMethod == "external" ? AutoSourcarr.Core.Settings.TrustedProxies.GatewayNote(settings.AuthTrustedProxies) : null,
                // 0.6.0: whether AUTH_PROXY_SECRET is set (never the value); null without external sign-in.
                ["proxy_secret_configured"] = settings.AuthMethod == "external" ? settings.AuthProxySecret.Trim().Length > 0 : null,
            },
            ["repair_isolation"] = _repairIsolation?.Status(),
            ["main_suwayomi"] = MainSuwayomiHealth(settings),
            ["translation"] = _translationHealth?.Snapshot(_healthStop.Token)
                ?? AutoSourcarr.Core.Translation.TranslationClient.NotConfigured(), // 0.6.0: no translator is not a warning
            ["library"] = library,
            ["stats"] = stats,
            ["errors"] = new JsonObject
            {
                ["active"] = errors["grouped_active_count"]?.DeepClone() ?? errors["active_count"]?.DeepClone(),
                ["active_errors"] = errors["grouped_active_error_count"]?.DeepClone() ?? errors["active_error_count"]?.DeepClone(),
                ["active_warnings"] = errors["grouped_active_warning_count"]?.DeepClone() ?? errors["active_warning_count"]?.DeepClone(),
                ["items"] = errors["items"]?.DeepClone() ?? new JsonArray(),
                ["groups"] = errors["groups"]?.DeepClone() ?? new JsonArray()
            }
        };
    }

    /// <summary>
    /// Phase 5: accounts and keys (config/accounts), the security log (data folder), the one-time owner reset
    /// (AUTH_RESET_OWNER, AUTH-10) and the external owner binding (AUTH_OWNER_EXTERNAL_USER, AUTH-2).
    /// </summary>
    private static AutoSourcarr.Api.Security.AccessControlServices OpenAccounts(ApplicationRuntime owner, StartupConfigurationSnapshot startup)
    {
        var settings = startup.Settings;
        var accounts = new AutoSourcarr.Core.Accounts.AccountStore(startup.ConfigurationRoot);
        var log = new AutoSourcarr.Core.Accounts.SecurityLog(owner._dataDirectory!);
        owner.Privacy.Register(new Dictionary<string, string?> { ["automatic_admin_token"] = accounts.AutomaticAdminToken });
        // 0.6.1 (audit s42): an owner handover writes the backup recovery codes and then the accounts. One that stopped
        // between the two (the app was stopped, or a write failed) is finished or taken back here, before anything is served.
        try
        {
            if (new AutoSourcarr.Core.Backup.RecoveryCodes(startup.ConfigurationRoot).SettleHandover(accounts.LastHandover) == "undone")
            {
                log.Record("owner-transfer-cancelled", "server", "", "An owner handover did not finish before the app stopped: the owner is unchanged and the previous backup recovery codes are back.");
                Console.WriteLine("AutoSourcarr: an owner handover did not finish before the app stopped. The owner is unchanged and the previous backup recovery codes are valid again.");
            }
        }
        catch (Exception error) when (error is AutoSourcarr.Core.Backup.BackupRefusedException or IOException or UnauthorizedAccessException or InvalidDataException)
        {
            Console.WriteLine("AutoSourcarr: the backup recovery codes file could not be checked for an unfinished owner handover (" + error.GetType().Name + "); it is checked again at the next start.");
        }
        // Applied once per use of the variable (not on every restart while it stays set); the one-time setup code
        // goes to the server log only, so a visitor cannot claim the owner account while it has no password.
        if (!settings.AuthResetOwner) accounts.ClearResetMarker();
        else if (!accounts.ResetApplied && accounts.ResetOwnerLogin() is { } code)
        {
            log.Record("owner-reset", "server", "", "AUTH_RESET_OWNER: the owner's password, two-factor sign-in and recovery codes were cleared.");
            // 0.6.1 (audit s40): secrets somebody opened for a restore before the reset do not wait for the new owner sign-in.
            owner.CancelOwnerRestores("the owner sign-in was reset on the server (AUTH_RESET_OWNER)");
            Console.WriteLine("AutoSourcarr: owner sign-in reset by AUTH_RESET_OWNER. Open the login page and enter setup code " + code
                + " with a new password, then remove AUTH_RESET_OWNER.");
        }
        if (settings.AuthMethod == "external" && settings.AuthOwnerExternalUser.Trim().Length > 0)
        {
            if (accounts.SetupRequired)
            {
                var bound = accounts.BindExternalOwner(settings.AuthOwnerExternalUser);
                log.Record("owner-created", bound.Name, "", "bound to the external account");
            }
            else
            {
                // 0.6.0: the binding used to run only while no owner existed, so an owner made with forms sign-in, or a
                // corrected AUTH_OWNER_EXTERNAL_USER, left nobody as owner without a word. The name comes from Compose,
                // config.json or the owner's own settings change (admins cannot set it), so it is followed at every start.
                try
                {
                    if (accounts.RebindExternalOwner(settings.AuthOwnerExternalUser) is { } before)
                    {
                        var name = settings.AuthOwnerExternalUser.Trim();
                        log.Record("owner-rebound", name, "", "AUTH_OWNER_EXTERNAL_USER: the owner account (was " + before.Name + ", "
                            + (before.Source == "external" ? "external" : "password") + " sign-in) is now bound to this external account.");
                        Console.WriteLine("AutoSourcarr: the owner account is now bound to the external account named in AUTH_OWNER_EXTERNAL_USER.");
                    }
                }
                catch (AutoSourcarr.Core.Accounts.AccountException error)
                {
                    Console.WriteLine("AutoSourcarr: AUTH_OWNER_EXTERNAL_USER was not applied: " + error.Message);
                }
            }
        }
        // 0.6.1 (audit s40): an owner handover, an owner recovery and the owner reset cancel a restore whose secrets were
        // opened (it could put the previous accounts back at the next start); and what the admins must hear at once
        // (wrong two-factor codes with a right password) goes where the failed sign-in burst goes: an urgent notification.
        accounts.OwnerChanged = owner.CancelOwnerRestores;
        accounts.Alert = message => owner.Errors.Record("Security", message, "failed-login-burst", severity: "warning");
        return new AutoSourcarr.Api.Security.AccessControlServices
        {
            Accounts = accounts, Log = log, Settings = () => owner.Settings,
            RecoveryCodes = owner._backups?.Codes, // 0.6.1 (SET-12): owner recovery by code, new codes after an owner transfer
            RegisterSecret = secret => owner.Privacy.Register(new Dictionary<string, string?> { ["automatic_admin_token"] = secret }),
            Burst = message => owner.Errors.Record("Security", message, "failed-login-burst", severity: "warning"),
            ProfileCurrent = (user, stamp) => owner._notificationAccess?.Current(user, stamp) ?? true
        };
    }

    /// <summary>The Status page's source engine check: the source host's own health (or the external engine's).</summary>
    private async Task<JsonObject> SourceHealthAsync(AutoSourcarrSettings settings, CancellationToken cancellationToken)
    {
        var engine = SourceEngineJson();
        var url = SourceRuntime.Client.SourceHost ? "built-in source host" : settings.EffectiveSourceUrl;
        try
        {
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            timeout.CancelAfter(TimeSpan.FromSeconds(5));
            var detail = SourceRuntime.Client.SourceHost
                ? await SourceRuntime.Client.HostAsync(HttpMethod.Get, "/v1/health", null, timeout.Token).ConfigureAwait(false) as JsonObject ?? new JsonObject()
                : await SourceRuntime.Client.HealthAsync(timeout.Token).ConfigureAwait(false);
            return new JsonObject { ["ok"] = true, ["checked"] = true, ["configured"] = true, ["url"] = url, ["engine"] = engine, ["detail"] = detail.DeepClone() };
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        { return new JsonObject { ["ok"] = false, ["checked"] = true, ["configured"] = true, ["url"] = url, ["engine"] = engine, ["warning"] = "The source engine did not answer within 5 s." }; }
        catch (Exception error) when (error is SuwayomiException or SourceWorkDeferredException or HttpRequestException)
        { return new JsonObject { ["ok"] = false, ["checked"] = true, ["configured"] = true, ["url"] = url, ["engine"] = engine, ["warning"] = Privacy.Text(error.Message) }; }
    }

    /// <summary>Source engine status for /api/v1/source-engine and the health page.</summary>
    internal JsonObject SourceEngineJson()
    {
        var status = SourceRuntime.Cached();
        return new JsonObject
        {
            ["mode"] = status.Mode, ["state"] = status.State, ["ready"] = status.Ready, ["restarts"] = status.Restarts,
            ["error"] = status.Error, ["engine"] = SourceRuntime.Client.SourceHost ? "autosourcarr-source-host" : "suwayomi"
        };
    }

    private async Task<IResult> LivenessAsync(HttpContext context)
    {
        try
        {
            await _healthIo.RunAsync(() =>
            {
                _ = Database.Read(DatabaseFile.Catalog, connection => connection.Scalar("SELECT 1"));
                _ = Database.Read(DatabaseFile.Origins, connection => connection.Scalar("SELECT 1"));
                return 0;
            }, context.RequestAborted).ConfigureAwait(false);
            return Results.Json(new { ok = true, version = Version });
        }
        catch (OperationCanceledException) { throw; }
        catch (Exception error)
        {
            _ = RecordUnexpected(context, error);
            return Results.Json(new { detail = "Database health check incomplete: " + error.GetType().Name }, statusCode: 503);
        }
    }
    private string RecordUnexpected(HttpContext context, Exception error)
    {
        Logs.Record("AutoSourcarr", error.Message);
        return Errors.Record("AutoSourcarr", error.Message,
            $"unhandled|{context.Request.Method}|{context.Request.Path}|{error.GetType().Name}|{error.Message}",
            path: context.Request.Path.Value ?? "", method: context.Request.Method, errorType: error.GetType().Name, exception: error);
    }
    /// <summary>
    /// Live topic <c>sources</c>: the source engine's state (mode, state, ready, restarts) is published whenever it changes,
    /// checked every 2 seconds from the cached status (no request to the engine).
    /// </summary>
    private async Task WatchSourceStateAsync()
    {
        string? last = null;
        try
        {
            while (!_watchStop.IsCancellationRequested)
            {
                if (_source is not null)
                {
                    var engine = SourceEngineJson();
                    var key = engine.ToJsonString();
                    if (key != last)
                    {
                        if (last is not null) Events.Publish("sources", new JsonObject
                        {
                            ["change"] = "engine", ["mode"] = engine["mode"]?.DeepClone(), ["state"] = engine["state"]?.DeepClone(),
                            ["ready"] = engine["ready"]?.DeepClone(), ["restarts"] = engine["restarts"]?.DeepClone(),
                        });
                        last = key;
                    }
                }
                await Task.Delay(TimeSpan.FromSeconds(2), _watchStop.Token).ConfigureAwait(false);
            }
        }
        catch (OperationCanceledException) when (_watchStop.IsCancellationRequested) { }
        catch (InvalidOperationException) { } // the source runtime is gone (shutdown)
    }

    private async Task WatchSourceAsync()
    {
        try { _fatal.TrySetResult(await _source!.FatalFailure.WaitAsync(_watchStop.Token).ConfigureAwait(false)); }
        catch (OperationCanceledException) when (_watchStop.IsCancellationRequested) { }
    }
    private async Task WriteLogsAsync()
    {
        try
        {
            while (!_logStop.IsCancellationRequested)
            {
                try { await Logs.RunWriterAsync(_logStop.Token).ConfigureAwait(false); }
                catch (WorkDeferredException) when (!_logStop.IsCancellationRequested)
                { await Task.Delay(TimeSpan.FromSeconds(1), _logStop.Token).ConfigureAwait(false); }
            }
        }
        catch (OperationCanceledException) when (_logStop.IsCancellationRequested) { }
        catch (Exception error) { _fatal.TrySetResult(error); throw; }
    }

    public ValueTask DisposeAsync() { lock (_closeGate) return new(_close ??= CloseAsync()); }
    private async Task CloseAsync()
    {
        // Publish the cached close task before callbacks can re-enter this owner.
        await Task.Yield();
        List<Exception> errors = [];
        async Task Attempt(string stage, Func<Task> close)
        {
            try { await close().ConfigureAwait(false); }
            catch (Exception error)
            {
                errors.Add(error);
                _logs?.Record("Shutdown", stage + " failed: " + AutoSourcarr.Core.Diagnostics.ErrorText.Of(error));
            }
        }
        await Attempt("HTTP drain", BeginHttpStopAsync).ConfigureAwait(false);
        // The background loops stop first: they start work on the lanes and the job queue, which close next. A running
        // automatic repair job is cancelled with the job queue and restores the kept jar itself.
        await Attempt("Source health monitor stop", () => _healthStop.CancelAsync()).ConfigureAwait(false);
        if (_healthMonitor is not null)
            await Attempt("Source health monitor", async () => { try { await _healthMonitor.ConfigureAwait(false); } catch (OperationCanceledException) { } }).ConfigureAwait(false);
        if (_autoRepairLoop is not null)
            await Attempt("Automatic source repair", async () => { try { await _autoRepairLoop.ConfigureAwait(false); } catch (OperationCanceledException) { } }).ConfigureAwait(false);
        // The library manager stops its monitoring loop and download lanes before the job queue it enqueues on closes.
        if (_libraryManager is not null) await Attempt("Library downloads", () => _libraryManager.DisposeAsync().AsTask()).ConfigureAwait(false);
        await Attempt("Job queue", () => Jobs.DisposeAsync().AsTask()).ConfigureAwait(false);
        if (_metadataEnrichment is not null) await Attempt("Metadata enrichment", () => _metadataEnrichment.DisposeAsync().AsTask()).ConfigureAwait(false);
        if (_raws is not null) await Attempt("Source code archive", () => _raws.DisposeAsync().AsTask()).ConfigureAwait(false);
        if (_baselines is not null) await Attempt("Source baselines", () => _baselines.DisposeAsync().AsTask()).ConfigureAwait(false);
        if (_rawInstalled is not null) await Attempt("Installed source observations", () => _rawInstalled.DisposeAsync().AsTask()).ConfigureAwait(false);
        if (_rawRepositories is not null) await Attempt("Source code downloads", () => _rawRepositories.DisposeAsync().AsTask()).ConfigureAwait(false);
        if (_catalogueReviews is not null) await Attempt("Catalogue review tasks", () => _catalogueReviews.DisposeAsync().AsTask()).ConfigureAwait(false);
        // Background identity lookups finish (or stop) before the provider clients and the database close.
        if (_metadataIdentity is not null) await Attempt("Metadata identity", () => _metadataIdentity.DisposeAsync().AsTask()).ConfigureAwait(false);
        await Attempt("Task lanes", () => Lanes.DisposeAsync().AsTask()).ConfigureAwait(false);
        if (_guestSnapshots is { } guestSnapshots) await Attempt("Guest snapshots", () => { guestSnapshots.Dispose(); return Task.CompletedTask; }).ConfigureAwait(false);
        if (_catalogue is not null) await Attempt("Catalogue lifetime", () => _catalogue.DisposeAsync().AsTask()).ConfigureAwait(false);
        if (_attention is not null) await Attempt("Source attention", () => _attention.DisposeAsync().AsTask()).ConfigureAwait(false);
        if (_health is not null) await Attempt("Source health", () => _health.DisposeAsync().AsTask()).ConfigureAwait(false);
        if (_sourcePreferences is not null) await Attempt("Source preferences", () => _sourcePreferences.DisposeAsync().AsTask()).ConfigureAwait(false);
        if (_publicFetcher is not null) await Attempt("Public fetcher", () => _publicFetcher.DisposeAsync().AsTask()).ConfigureAwait(false);
        // The gate waits for a feed restart in progress, so none starts a new feed after this.
        await Attempt("Main library feed", async () =>
        {
            await _feedGate.WaitAsync().ConfigureAwait(false);
            if (Interlocked.Exchange(ref _suwayomiFeed, null) is { } feed) await feed.DisposeAsync().ConfigureAwait(false);
        }).ConfigureAwait(false);
        if (_library is not null) await Attempt("Main library", () => _library.DisposeAsync().AsTask()).ConfigureAwait(false);
        if (_mainCapabilities is not null) await Attempt("Main observations", () => _mainCapabilities.DisposeAsync().AsTask()).ConfigureAwait(false);
        if (_main is not null) await Attempt("Main transport", () => _main.DisposeAsync().AsTask()).ConfigureAwait(false);
        if (_webView is not null) await Attempt("Source WebView sessions", () => _webView.DisposeAsync().AsTask()).ConfigureAwait(false);
        if (_source is not null) await Attempt("Source lifetime", () => _source.DisposeAsync().AsTask()).ConfigureAwait(false);
        await Attempt("Source status watch cancellation", () => _watchStop.CancelAsync()).ConfigureAwait(false);
        if (_sourceWatch is not null) await Attempt("Source status watch", () => _sourceWatch).ConfigureAwait(false);
        if (_sourceStateWatch is not null) await Attempt("Source state events", () => _sourceStateWatch).ConfigureAwait(false);
        // Last task changes (stopped jobs, finished lifetimes) are flushed before the I/O lane and the database close.
        await Attempt("Notifications", CloseNotificationsAsync).ConfigureAwait(false);
        if (_journal is not null) await Attempt("Task history", () => _journal.DisposeAsync().AsTask()).ConfigureAwait(false);
        await Attempt("General physical I/O", () => Io.DisposeAsync().AsTask()).ConfigureAwait(false);
        if (_database is not null)
            await Attempt("Database close", async () =>
            { await _healthIo.RunAsync(() => { _database.Dispose(); return 0; }, CancellationToken.None).ConfigureAwait(false); }).ConfigureAwait(false);
        await Attempt("Health physical I/O", () => _healthIo.DisposeAsync().AsTask()).ConfigureAwait(false);
        _integrationHttp?.Dispose();
        try { _metadataProviders?.Dispose(); } catch (Exception error) { errors.Add(error); }
        try { _translator?.Dispose(); } catch (Exception error) { errors.Add(error); }
        await Attempt("Log writer cancellation", () => _logStop.CancelAsync()).ConfigureAwait(false);
        if (_writer is not null) await Attempt("Log writer", () => _writer).ConfigureAwait(false);
        Core.BloodCore.MatchingCore.SetLog(null);
        if (_logs is not null) await Attempt("Diagnostic store", () => _logs.DisposeAsync().AsTask()).ConfigureAwait(false);
        await Attempt("Diagnostic physical I/O", () => _logIo.DisposeAsync().AsTask()).ConfigureAwait(false);
        await Attempt("HTTP ownership", () => _http.DisposeAsync().AsTask()).ConfigureAwait(false);
        try { _static?.Dispose(); } catch (Exception error) { errors.Add(error); }
        lock (_movedRoots)
            foreach (var root in _movedRoots)
                try { root.Dispose(); } catch (Exception error) { errors.Add(error); }
        try { _roots?.Dispose(); } catch (Exception error) { errors.Add(error); }
        _admin.Dispose(); _watchStop.Dispose(); _logStop.Dispose(); _healthStop.Dispose(); _feedGate.Dispose(); _updates?.Dispose();
        if (errors.Count > 0) throw new AggregateException("Application shutdown retained cleanup failures.", errors);
    }

    /// <summary>What the diagnostics download reads from the running app (cached values only; no remote probes).</summary>
    private sealed class RuntimeDiagnosticSources(ApplicationRuntime owner) : IDiagnosticSources
    {
        public CachedDiagnosticSources CaptureCached()
        {
            var runtime = new JsonObject
            {
                ["app_version"] = owner.Identity.Version, ["instance_id"] = owner.Identity.InstanceId,
                ["source_engine_mode"] = owner.Settings.SourceEngineMode, ["app_services_mode"] = owner.Settings.AppServicesMode,
                ["database_dir"] = owner._database?.Paths.Directory, ["event_subscribers"] = owner.Events.SubscriberCount,
                ["last_event_id"] = owner.Events.LastId,
            };
            var jobs = owner.Jobs.Snapshot();
            // Job keys can hold paths or titles; the download keeps type, state and timing only.
            foreach (var list in new[] { jobs["running"]!.AsArray(), jobs["queued"]!.AsArray() })
                foreach (var row in list) row!.AsObject().Remove("key");
            JsonObject source, services;
            try { source = owner.SourceEngineJson(); }
            catch (InvalidOperationException) { source = new JsonObject { ["mode"] = owner.Settings.SourceEngineMode, ["state"] = "unknown" }; }
            // Phase 11: the Status page's internal services (cached state), next to the job queue.
            try { services = owner.InternalServices(); }
            catch (Exception error) when (error is InvalidOperationException or IOException or UnauthorizedAccessException)
            { services = new JsonObject { ["state"] = "unknown", ["error"] = error.GetType().Name }; }
            services["jobs"] = jobs;
            return new(runtime, null, source, services, owner.Jobs.Annotate(owner.Tasks.Snapshot()));
        }
        public JsonObject ImportContext(JsonArray errors) => new() { ["note"] = "Import diagnostics are kept per import row (Imports page); none are added here." };
    }

    /// <summary>Held regular-file locks, not deletion/recreation markers. Raw-source storage
    /// is deliberately excluded so independent instances may share only their raw archives.</summary>
    internal sealed class InstanceRoots : IDisposable
    {
        private readonly List<FileStream> _files = [];
        private int _closed;
        internal static InstanceRoots Acquire(IEnumerable<string> roots)
        {
            var held = new InstanceRoots();
            try
            {
                var comparer = OperatingSystem.IsWindows() ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal;
                foreach (var root in roots.Select(path => Path.TrimEndingDirectorySeparator(Path.GetFullPath(path))).Distinct(comparer).Order(comparer))
                {
                    PrivateDocumentStore.ValidateDirectory(root);
                    var file = PrivateDocumentStore.OpenRegular(Path.Combine(root, ".autosourcarr-instance.lock"), writable: true, create: true, maximum: 64);
                    var locked = false;
                    try
                    {
                        if (!PrivateDocumentStore.TryExclusiveLock(file)) throw new IOException("Another AutoSourcarr process already owns this instance storage.");
                        locked = true; held._files.Add(file);
                        if (file.Length == 0) { file.WriteByte((byte)'0'); file.Flush(flushToDisk: true); }
                    }
                    finally { if (!locked) file.Dispose(); }
                }
                return held;
            }
            catch (Exception primary)
            {
                try { held.Dispose(); }
                catch (Exception cleanup) { throw new AggregateException("Instance admission and lock cleanup failed.", primary, cleanup); }
                throw;
            }
        }
        public void Dispose()
        {
            if (Interlocked.Exchange(ref _closed, 1) != 0) return;
            List<Exception> errors = [];
            foreach (var file in _files.AsEnumerable().Reverse())
            {
                try { PrivateDocumentStore.ReleaseExclusiveLock(file); } catch (Exception error) { errors.Add(error); }
                try { file.Dispose(); } catch (Exception error) { errors.Add(error); }
            }
            if (errors.Count > 0) throw new AggregateException("Instance lock cleanup failed.", errors);
        }
    }
}

/// <summary>Repair observations for source health arrive with the repair workflow (phase 6e); until then none.</summary>
internal sealed class NoRepairObservations : IRepairHealthObservations
{
    public Task<(System.Text.Json.Nodes.JsonArray Jobs, System.Text.Json.Nodes.JsonObject Operation, System.Text.Json.Nodes.JsonObject Histories)> ReadAsync(CancellationToken cancellationToken) =>
        Task.FromResult((new System.Text.Json.Nodes.JsonArray(), new System.Text.Json.Nodes.JsonObject(), new System.Text.Json.Nodes.JsonObject()));
}

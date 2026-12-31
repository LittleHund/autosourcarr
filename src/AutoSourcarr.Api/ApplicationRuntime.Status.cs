using System.Globalization;
using System.Text.Json.Nodes;

namespace AutoSourcarr.Api;

internal sealed partial class ApplicationRuntime
{
    /// <summary>
    /// Phase 11: the Status page's "internal services" panel. 0.4.x listed the integrated image's helper services
    /// (/api/admin/services: repair worker, reader builder, translation, solver); 0.5.0 has no helper services, so this
    /// reports what runs inside the app itself, from state the app already holds. It never waits on the network: the
    /// source host, translation and main Suwayomi are reported from their last cached result.
    /// Each service: {label, state, message}; state is running, ready, idle, off, degraded or unavailable.
    /// </summary>
    internal JsonObject InternalServices()
    {
        var settings = Settings;
        var integrated = _hostProcess is not null;
        var services = new JsonObject
        {
            ["source_host"] = SourceHostService(),
            ["source_sandbox"] = SourceSandboxService(),
            ["sign_in"] = settings.AuthMethod != "external" && SignInProblem is null ? Service("Sign-in", "ready", "Sign-in method: " + settings.AuthMethod + ".")
                : SignInProblem is { } problem ? Service("Sign-in", "degraded", problem)
                : Service("Sign-in", "ready", SignInDetail),
            ["webview"] = WebViewService(),
            ["solver"] = SolverService(),
            ["repair"] = RepairService(integrated),
            ["egress_proxy"] = EgressService(integrated),
            ["translation"] = TranslationService(),
            ["metadata"] = MetadataService(),
            ["suwayomi"] = SuwayomiService(settings),
            ["builder"] = ReaderExtensionService(),
            ["app_install"] = InstallService(), // 0.6.1 (UI-15)
            ["blood_core"] = BloodCoreService(),
        };
        return new JsonObject
        {
            ["mode"] = integrated ? "integrated" : "external",
            ["captured_at"] = DateTimeOffset.UtcNow.ToString("O", CultureInfo.InvariantCulture),
            // No service is started from this panel in 0.5.0: everything starts with the app or on demand.
            ["actions"] = new JsonArray(),
            ["services"] = services,
            // 0.6.0: was reader_build, the 0.4.x build pre-flight, which called every HTTP or LAN install a problem.
            ["reader_access"] = _apiV1 is { } api ? ReaderAccessJson(api.ReaderAccess()) : null,
        };
    }

    internal static JsonObject ReaderAccessJson(Core.Settings.ReaderAccessResult access) => new()
    {
        ["ready"] = access.Ready, ["has_key"] = access.HasKey, ["address"] = access.Address, ["address_usable"] = access.AddressUsable,
        ["problems"] = new JsonArray([.. access.Problems.Select(item => (JsonNode)new JsonObject { ["key"] = item.Key, ["code"] = item.Code, ["message"] = item.Message })]),
        ["notes"] = new JsonArray([.. access.Notes.Select(note => (JsonNode)JsonValue.Create(note))]),
    };

    private static JsonObject Service(string label, string state, string message) =>
        new() { ["label"] = label, ["state"] = state, ["message"] = message };

    /// <summary>
    /// The matching core (Blood library, blood/README.md): its version, boundary version and tables, and since the start
    /// how many calls it answered, how many texts it refused as invalid Unicode (those are reported to the caller as
    /// before), how many calls it refused and how many trapped. Refused calls and traps matched nothing; they make the
    /// card "degraded" so that they are looked at (the log has one line each, source "matching-core").
    /// </summary>
    internal static JsonObject BloodCoreService()
    {
        var status = Core.BloodCore.MatchingCore.Status();
        static string Number(long value) => value.ToString(CultureInfo.InvariantCulture);
        var counts = " Since the start: " + Number(status.Calls) + " calls answered, " + Number(status.Refused) + " refused, " + Number(status.Traps) + " trapped, "
            + Number(status.InvalidText) + " texts with invalid Unicode.";
        var trouble = status.Refused > 0 || status.Traps > 0 ? " A refused or trapped call matched nothing; see the log (matching-core)." : "";
        return Service("Matching core", !status.Ready ? "unavailable" : status.Refused > 0 || status.Traps > 0 ? "degraded" : "running", status.Message + counts + trouble);
    }

    private JsonObject SourceHostService()
    {
        if (_source is null) return Service("Source host", "unavailable", "The source engine is not initialized.");
        var status = _source.Cached();
        var restarts = status.Restarts > 0 ? " Restarted " + status.Restarts.ToString(CultureInfo.InvariantCulture) + " time(s)." : "";
        if (_hostProcess is null)
            return Service("Source engine", status.Ready ? "running" : "degraded",
                (status.Ready ? "External source engine answers." : "External source engine is not ready" + Error(status.Error) + ".") + restarts);
        // 0.6.0: alive but hung is not "running" (the watch loop restarts it after several failed health probes).
        if (status.Ready && !_hostProcess.Answering)
            return Service("Source host", "degraded", "The source host does not answer; it is restarted automatically when that lasts." + restarts);
        return status.Ready
            ? Service("Source host", "running", "The built-in source host (extension sources) is running." + restarts)
            : Service("Source host", _hostProcess.Running ? "starting" : "degraded",
                (_hostProcess.Running ? "The source host is starting" : "The source host is not running; it is restarted automatically") + Error(status.Error) + "." + restarts);
    }

    /// <summary>SRC-5: the source host (and its WebView) in the Landlock sandbox, or "degraded" when it runs without one.</summary>
    private JsonObject SourceSandboxService()
    {
        if (_hostProcess is not { } host) return Service("Source host sandbox", "unavailable", "The sandbox applies to the built-in source host (integrated mode only).");
        var state = host.SandboxState;
        return Service("Source host sandbox", state.State switch { "sandboxed" => "ready", "unsandboxed" => "degraded", _ => "idle" }, state.Message());
    }

    private string Error(string? error) => string.IsNullOrWhiteSpace(error) ? "" : " (" + Privacy.Text(error) + ")";

    private JsonObject WebViewService()
    {
        if (_hostProcess is not { } host) return Service("WebView", "unavailable", "The built-in WebView runs in the source host (integrated mode only).");
        if (host.WebViewOff is { } off)
            return off == "setting"
                ? Service("WebView", "disabled", "Turned off (SOURCE_WEBVIEW_ENABLED=false or WEBVIEW_ENABLED=false in source-host.env): sources that need a WebView use an external solver from Connections, if any.")
                : Service("WebView", "unavailable", off);
        if (!host.Running) return Service("WebView", "idle", "Starts with the source host.");
        return host.Display is { } display
            ? Service("WebView", "ready", "WebView (Chromium) has a display (" + display + "); verification pages open in Sources → WebView.")
            : Service("WebView", "unavailable", "No X display: Xvfb is not installed or did not start, so sources that need a WebView cannot load.");
    }

    private JsonObject SolverService()
    {
        var solvers = EnabledSolvers();
        var count = solvers?.Count ?? 0;
        var webview = _hostProcess is { } host && host.Display is not null && host.WebViewOff is null;
        var external = count == 0 ? "no external solver connection" : count.ToString(CultureInfo.InvariantCulture) + " external solver connection(s) as fallback";
        if (solvers is null) return Service("Challenge handling", "degraded", "The solver connections could not be read; " + (webview ? "the built-in WebView still solves challenges." : "no solver is available."));
        if (webview) return Service("Challenge handling", "ready", "Built-in WebView solves challenges first; " + external + ".");
        return count > 0 ? Service("Challenge handling", "ready", "No built-in WebView; " + external + ".")
            : Service("Challenge handling", "off", "No built-in WebView and no external solver connection (Connections → FlareSolverr/Byparr).");
    }

    private JsonObject RepairService(bool integrated)
    {
        if (!integrated) return Service("Source repair", "unavailable", "Repairs run against the built-in source host (integrated mode only).");
        // 0.6.0 (audit 06 #2): the last runner self-check, not only the cheap probe.
        var isolation = _repairIsolation?.Status();
        var message = isolation?["message"]?.GetValue<string>();
        return Service("Source repair", "ready", "Domain-move repairs are available (Activity → Source repairs). "
            + (isolation?["available"]?.GetValue<bool>() == true ? message : "Isolation unavailable: " + (message ?? "repairs that run code are unavailable.")));
    }

    private JsonObject EgressService(bool integrated) =>
        integrated && _repairIsolation?.Status()["available"]?.GetValue<bool>() == true
            ? Service("Repair egress proxy", "idle", "Started for each isolated repair run; it is that run's only network path and allows listed domains only.")
            : Service("Repair egress proxy", "unavailable", "Only used by the isolated repair runner, which is not available here.");

    private JsonObject TranslationService()
    {
        // 0.6.0: no translator is not a fault. Search names come from the metadata providers' titles; "off" only says that no machine translation is added.
        if (_translationHealth is not { } health) return Service("Title translation", "off", Core.Translation.TranslationClient.ProviderTitlesNote);
        var snapshot = health.Snapshot(_healthStop.Token);
        var configured = snapshot["configured"] is JsonValue value && value.TryGetValue<bool>(out var set) && set;
        if (!configured) return Service("Title translation", "off", _translator?.OffReason ?? Core.Translation.TranslationClient.ProviderTitlesNote);
        var ok = snapshot["ok"] is JsonValue okValue && okValue.TryGetValue<bool>(out var fine) ? fine : (bool?)null;
        return ok switch
        {
            true => Service("Title translation", "ready", "The LibreTranslate connection answered its last check; machine translations are added to the metadata providers' titles."),
            false => Service("Title translation", "degraded", "The LibreTranslate connection failed its last check: " + Privacy.Text(snapshot["warning"]?.ToString() ?? "no answer") + ". Searches go on with the metadata providers' titles."),
            _ => Service("Title translation", "idle", "Not checked yet; a background check has started."),
        };
    }

    private JsonObject MetadataService()
    {
        if (_metadataProviders is not { } providers) return Service("Metadata providers", "unavailable", "Metadata providers are not initialized.");
        IReadOnlyList<AutoSourcarr.Core.Connections.Types.IMetadataProviderClient> current;
        try { current = providers.Current(); }
        catch (Exception error) when (error is Core.Settings.ConfigurationException or IOException or UnauthorizedAccessException or ArgumentException)
        { return Service("Metadata providers", "degraded", "The metadata provider connections could not be read."); }
        // An enabled connection whose secrets cannot be read is "degraded", not "off" or "ready" (the matcher runs without it).
        var unusable = Core.Catalogue.Metadata.MetadataProviderSet.KnownTypes.Select(type => type.Type).SelectMany(type =>
        {
            try { return _connections?.Unusable(type) ?? []; }
            catch (Exception error) when (error is Core.Settings.ConfigurationException or IOException or UnauthorizedAccessException) { return (IReadOnlyList<string>)[error.Message]; }
        }).ToArray();
        if (unusable.Length != 0) return Service("Metadata providers", "degraded", "A metadata provider connection cannot be used: " + Privacy.Text(unusable[0]) + ". Enter its secrets again in Connections.");
        if (current.Count == 0) return Service("Metadata providers", "off", "No metadata provider is switched on (Settings → Connections).");
        return Service("Metadata providers", "ready", string.Join(", ", current.Select(client => client.Provider).Distinct(StringComparer.Ordinal)) + ".");
    }

    private JsonObject SuwayomiService(Core.Settings.AutoSourcarrSettings settings)
    {
        var health = MainSuwayomiHealth(settings);
        var configured = health["configured"] is JsonValue value && value.TryGetValue<bool>(out var set) && set;
        if (!configured) return Service("Main Suwayomi", "off", "Optional: no main Suwayomi is connected (Settings → Connections).");
        var ok = health["ok"] is JsonValue okValue && okValue.TryGetValue<bool>(out var fine) ? fine : (bool?)null;
        var feed = " Change feed: " + (health["feed"]?.ToString() ?? "off") + ".";
        return ok switch
        {
            true => Service("Main Suwayomi", "running", "Connected." + feed),
            false => Service("Main Suwayomi", "degraded", "The last connection test failed" + (health["warning"] is { } warning ? ": " + warning : "") + "." + feed),
            _ => Service("Main Suwayomi", "idle", "Not tested yet; a background test has started." + feed),
        };
    }

    private JsonObject ReaderExtensionService()
    {
        if (_apiV1?.ReaderExtension?.Repository is not { } repository) return Service("Reader extension", "unavailable", "The reader extension repository is not available.");
        var extension = repository.Extension();
        if (extension is null)
            return Service("Reader extension", "unavailable", "No prebuilt reader extension is installed in this image (release images include it).");
        var version = extension["version"]?.ToString() ?? "";
        return Service("Reader extension", "ready", "Prebuilt reader extension " + version + " is served from this instance's repository (/api/reader/repo/).");
    }
}

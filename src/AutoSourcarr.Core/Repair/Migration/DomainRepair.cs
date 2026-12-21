using System.Collections.Concurrent;
using System.Globalization;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using AutoSourcarr.Core.Settings;
using AutoSourcarr.Core.Sources;

namespace AutoSourcarr.Core.Repair.Migration;

/// <summary>What a domain repair needs from the source host (the SuwayomiClient source-host API in production).</summary>
public interface IDomainRepairHost
{
    /// <summary>The host's extension row (pkgName, versionName, isInstalled, loadError, source.nodes with id/name/lang/baseUrl), or null.</summary>
    Task<JsonObject?> ExtensionAsync(string packageName, CancellationToken cancellationToken);
    Task<byte[]> ReadJarAsync(string packageName, CancellationToken cancellationToken);
    /// <summary>Installs a jar for the installed package and answers the new extension row.</summary>
    Task<JsonObject> InstallJarAsync(string packageName, byte[] jar, CancellationToken cancellationToken);
    IContentCheckSource Content { get; }
}

public sealed class SuwayomiDomainRepairHost(SuwayomiClient client) : IDomainRepairHost
{
    public IContentCheckSource Content { get; } = new SuwayomiContentCheckSource(client);
    public Task<JsonObject?> ExtensionAsync(string packageName, CancellationToken cancellationToken) => client.HostExtensionAsync(packageName, cancellationToken);
    public Task<byte[]> ReadJarAsync(string packageName, CancellationToken cancellationToken) => client.ReadExtensionJarAsync(packageName, cancellationToken);
    public Task<JsonObject> InstallJarAsync(string packageName, byte[] jar, CancellationToken cancellationToken) => client.InstallExtensionJarAsync(packageName, jar, cancellationToken);
}

/// <summary>A request the repair cannot run at all (bad package name, no kept jar); <see cref="Status"/> is the HTTP status.</summary>
public sealed class DomainRepairException(int status, string code, string message) : Exception(message)
{
    public int Status { get; } = status;
    public string Code { get; } = code;
}

/// <summary>Domain repair inputs: an explicit new host (else the old site's redirect is observed), the old host when the
/// package's sources use several, a search text for the content check, an http-to-https upgrade, and the content check's
/// overall deadline (default <see cref="ContentCheck.DefaultDeadline"/>, kept shorter than the repair job's stall timeout).
/// 0.6.0 (audit 06 #5): <paramref name="RequireSharedNameLabel"/> (unattended runs) refuses an observed redirect to a site
/// whose name differs from the old one (reason name_label_differs, the address in proposed_new_host): nothing is installed
/// until a person starts the repair with that address.
/// 0.6.0 (audit 06 #6): <paramref name="AcceptUnsandboxed"/> is a person's explicit acknowledgement that the repaired code
/// may run in a source host without its sandbox; without it such a run is refused (reason source_host_not_sandboxed).
/// Unattended runs never set it.</summary>
public sealed record DomainRepairOptions(string? NewHost = null, string? OldHost = null, string? Query = null, bool UpgradeToHttps = false,
    TimeSpan? ContentDeadline = null, bool RequireSharedNameLabel = false, bool AcceptUnsandboxed = false);

/// <summary>
/// Phase 6e domain repair of one installed extension:
/// (0) SRC-8: when a configured repository now offers a maintained (newer) version of the package, the repair is
///     refused (reason official_replacement) and the person is told to update from the repository instead;
/// (a) read the installed jar from the host (last working code) and keep it under
///     source-maintenance/last-working/&lt;pkg&gt;/&lt;sha256&gt;.jar with a JSON record;
/// (b) find the new address (explicit, or the old base URL's observed cross-site redirect; parked-domain targets are
///     refused, see <see cref="ParkingHost"/>);
/// (c) rewrite the old host in the compiled string constants and run the structure check (<see cref="DomainMigration"/>);
/// (d) install the repaired jar through the host; (e) run the content check on one of the package's sources (bounded
///     by <see cref="DomainRepairOptions.ContentDeadline"/>, progress reported);
/// (f) when the check fails, install the kept jar again (rollback).
/// Every run ends in a report (state repaired, refused, failed, rolled_back or rollback_failed) that is saved as the
/// package's last report under source-maintenance/domain-repairs/&lt;pkg&gt;.json. Only host changes and host reads (jar
/// read, install, restore) hold the shared source admin lock; the redirect lookup and the content check do not. One
/// repair or rollback per package runs at a time (a second one is refused, reason busy). A cancellation after the
/// repaired jar was installed (cancel route or job watchdog) restores the kept jar without a token, saves the report
/// as rolled_back (reason cancelled; rollback_failed when the restore failed) and then rethrows the cancellation.
/// </summary>
public sealed class DomainRepair
{
    /// <summary>Raised with the package after a repair report was written (live UI topic <c>repairs</c>).</summary>
    public Action<string>? ReportWritten { get; set; }
    /// <summary>0.6.0 (audit 06 #6): what the source host runs under now. Every repair and rollback report carries it as
    /// source_host_sandbox (sandboxed or not, and why), so the owner sees what the repaired code ran under.
    /// Owner decision 2026-12-21 (hard rule 13): where this is wired, a repair is refused (reason
    /// <see cref="NotSandboxedReason"/>, nothing installed) unless the host is sandboxed or the request carries
    /// <see cref="DomainRepairOptions.AcceptUnsandboxed"/>; unknown (no proof yet) counts as not sandboxed.</summary>
    public Func<Sources.Runtime.SourceHostSandboxState?>? SourceSandbox { get; set; }
    public const string NotSandboxedReason = "source_host_not_sandboxed";

    /// <summary>0.6.0 (audit 06 #6): null when the source host is sandboxed (or this host has no sandbox reporting wired);
    /// otherwise its state for a message, for example "unsandboxed: sandbox-missing" or "unknown: no-proof".</summary>
    public string? UnsandboxedSourceHost()
    {
        if (SourceSandbox is not { } read) return null;
        Sources.Runtime.SourceHostSandboxState? state = null;
        try { state = read(); }
        catch (Exception) { }
        if (state is { Sandboxed: true }) return null;
        return state is null ? "unknown: not-reported" : state.Reason.Length == 0 ? state.State : state.State + ": " + state.Reason;
    }

    /// <summary>What a person is told when a repair they start is refused for it (API 409).</summary>
    public static string UnsandboxedRefusal(string state) =>
        "Nothing was started: the source host is not sandboxed (" + state + "), so the repaired extension code would run without the sandbox and could reach "
        + "everything AutoSourcarr itself can. To repair anyway, confirm it: send \"accept_unsandboxed\": true (the repair form asks for this confirmation).";

    public const int KeptPerPackage = 5;
    private static readonly Regex Package = new(@"\A[A-Za-z_][A-Za-z0-9_]*(?:\.[A-Za-z_][A-Za-z0-9_]*){1,20}\z", RegexOptions.CultureInvariant);
    private static readonly JsonSerializerOptions Indented = new() { WriteIndented = true };
    private static readonly Regex Digest = new(@"\A[0-9a-f]{64}\z", RegexOptions.CultureInvariant);
    /// <summary>
    /// Well-known domain parking and for-sale landing services. A moved site never redirects there; an expired domain
    /// does. Matched on the final host and every redirect hop (the host or any subdomain of it).
    /// </summary>
    private static readonly string[] ParkingServices =
    [
        "sedoparking.com", "sedo.com", "bodis.com", "parkingcrew.net", "parkingcrew.com", "above.com", "dan.com", "afternic.com",
        "hugedomains.com", "undeveloped.com", "domainmarket.com", "parklogic.com", "voodoo.com", "fabulous.com", "skenzo.com",
        "dsparking.com", "parkingpage.namecheap.com", "domainnamesales.com", "buydomains.com", "sav.com", "porkbun.com",
        "godaddy.com", "domaincontrol.com", "uniregistry.com", "epik.com", "squadhelp.com", "atom.com", "brandbucket.com",
        "domainlore.com", "namebright.com", "smartname.com", "trafficz.com", "domainsponsor.com", "searchvity.com",
    ];
    private readonly string _root;
    private readonly IDomainRepairHost _host;
    private readonly SemaphoreSlim _adminLock;
    private readonly Func<string, CancellationToken, Task<JsonObject>>? _observe;
    private readonly Func<string, CancellationToken, Task<string?>>? _officialReplacement;
    private readonly TimeProvider _time;
    // REP-1: package -> "versionName|versionCode" whose installed jar is already kept as last working; a repair or
    // rollback of the package forgets it, because those keep the version but change the jar.
    private readonly ConcurrentDictionary<string, string> _keptVersions = new(StringComparer.Ordinal);
    private readonly ConcurrentDictionary<string, byte> _keeping = new(StringComparer.Ordinal);
    // The per-package gate: a repair or rollback of a package runs alone, and no last-working keep reads the package
    // while a repaired jar that has not passed its content check yet is installed.
    private readonly ConcurrentDictionary<string, byte> _changing = new(StringComparer.Ordinal);

    /// <param name="maintenanceRoot">The app's &lt;data&gt;/source-maintenance folder.</param>
    /// <param name="observe">Observes one public URL and answers WebsiteProbe.OneAsync's JSON (state, final_url, redirects); null disables discovery.</param>
    /// <param name="officialReplacement">SRC-8: answers why a configured repository now offers a maintained version of the
    /// package (the repair is then refused), or null when it does not; null skips the check.</param>
    public DomainRepair(string maintenanceRoot, IDomainRepairHost host, SemaphoreSlim adminLock,
        Func<string, CancellationToken, Task<JsonObject>>? observe = null, TimeProvider? time = null,
        Func<string, CancellationToken, Task<string?>>? officialReplacement = null)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(maintenanceRoot);
        _root = Path.GetFullPath(maintenanceRoot);
        _host = host ?? throw new ArgumentNullException(nameof(host));
        _adminLock = adminLock ?? throw new ArgumentNullException(nameof(adminLock));
        _observe = observe;
        _officialReplacement = officialReplacement;
        _time = time ?? TimeProvider.System;
    }

    /// <summary>Production wiring: the source host client and redirect observation through the public fetcher.</summary>
    public DomainRepair(string maintenanceRoot, SuwayomiClient client, SemaphoreSlim adminLock, IPublicSourceFetcher? fetcher,
        Func<string, CancellationToken, Task<string?>>? officialReplacement = null)
        : this(maintenanceRoot, new SuwayomiDomainRepairHost(client), adminLock,
            fetcher is null ? null : new Func<string, CancellationToken, Task<JsonObject>>((url, token) => ObserveAsync(fetcher, url, token)),
            officialReplacement: officialReplacement)
    {
    }

    /// <summary>One bounded observation of a public address through <see cref="WebsiteProbe"/> on <see cref="FetcherObservationTransport"/>.</summary>
    public static async Task<JsonObject> ObserveAsync(IPublicSourceFetcher fetcher, string url, CancellationToken cancellationToken)
    {
        using var probe = new WebsiteProbe(new FetcherObservationTransport(fetcher), pace: TimeSpan.FromMilliseconds(500), deadline: TimeSpan.FromSeconds(60));
        var result = await probe.OneAsync(url, cancellationToken: cancellationToken).ConfigureAwait(false);
        result.Remove("_api_targets");
        return result;
    }

    /// <summary>
    /// Look-alike guard for observed redirects: the parking or for-sale service the observation ended on or passed
    /// through, or null. Explicit new hosts given by the admin are not checked.
    /// </summary>
    public static string? ParkingHost(JsonObject observation)
    {
        ArgumentNullException.ThrowIfNull(observation);
        var hosts = new List<string> { SourceResponseContract.Text(observation["final_url"]) };
        if (observation["redirects"] is JsonArray redirects) hosts.AddRange(redirects.Select(item => SourceResponseContract.Text(item)));
        foreach (var url in hosts)
        {
            var host = HostOf(url);
            if (host.Length == 0) continue;
            var parked = ParkingServices.FirstOrDefault(service => host == service || host.EndsWith("." + service, StringComparison.Ordinal));
            if (parked is not null) return host;
        }
        return null;
    }

    /// <summary>True when both hosts share their name label (the label before the public suffix, e.g. "mangasite" in
    /// mangasite.com and www.mangasite.net). Informational for a repair a person started (the content check decides);
    /// required for an unattended one (<see cref="DomainRepairOptions.RequireSharedNameLabel"/>).</summary>
    public static bool SharesNameLabel(string first, string second)
    {
        static string Label(string host)
        {
            var labels = host.Split('.');
            if (labels.Length < 2) return host;
            // Two-label public suffixes such as co.uk or com.br: the name is the label before them.
            var index = labels.Length >= 3 && labels[^2].Length <= 3 && labels[^1].Length == 2 ? labels.Length - 3 : labels.Length - 2;
            return labels[index];
        }
        return first.Length > 0 && second.Length > 0 && Label(first) == Label(second);
    }

    public string LastWorkingDirectory(string packageName) => Path.Combine(_root, "last-working", RequirePackage(packageName));
    public string ReportPath(string packageName) => Path.Combine(_root, "domain-repairs", RequirePackage(packageName) + ".json");

    public static bool IsPackageName(string? value) => value is not null && value.Length <= 200 && Package.IsMatch(value);

    private static string RequirePackage(string packageName) =>
        IsPackageName(packageName) ? packageName : throw new DomainRepairException(400, "invalid_package", "A plain extension package name is required.");

    /// <summary>True while a repair or rollback of the package runs.</summary>
    public bool IsChanging(string packageName) => _changing.ContainsKey(packageName);

    /// <summary>The sha256 of the jar the source host has installed for the package now (hard rule 6: a verdict holds only
    /// for those bytes). Throws when the host cannot answer.</summary>
    public async Task<string> InstalledShaAsync(string packageName, CancellationToken cancellationToken = default)
    {
        RequirePackage(packageName);
        return DomainMigration.Sha(await _host.ReadJarAsync(packageName, cancellationToken).ConfigureAwait(false));
    }

    /// <summary>The last saved report of a package, or null.</summary>
    public JsonObject? LastReport(string packageName)
    {
        var path = ReportPath(packageName);
        var bytes = ReadBounded(path, 4 * 1024 * 1024);
        if (bytes is null) return null;
        try { return JsonNode.Parse(bytes) as JsonObject; }
        catch (JsonException) { return null; }
    }

    /// <summary>0.6.0: the report of the repair whose jar is still the installed one: the last report when it is a passed
    /// repair, else the one a later run that changed nothing carries as <c>installed_repair</c> (a refused second run must not
    /// lose the report, and with it the kept jar, that a rollback of the first needs: hard rule 5). Null when there is none.</summary>
    public JsonObject? InstalledRepair(string packageName)
    {
        var last = LastReport(packageName);
        if (last is null) return null;
        if (SourceResponseContract.Text(last["kind"]) == "domain-repair" && SourceResponseContract.Text(last["state"]) == "repaired") return last;
        return last["installed_repair"] as JsonObject;
    }

    private JsonObject? SafeInstalledRepair(string packageName)
    {
        try { return InstalledRepair(packageName); }
        catch (Exception error) when (error is IOException or InvalidDataException or UnauthorizedAccessException) { return null; }
    }

    private static string KeptShaOf(JsonObject? report) => SourceResponseContract.Text((report?["kept"] as JsonObject)?["sha256"]);
    private static bool SameSha(string first, string second) => first.Length > 0 && string.Equals(first, second, StringComparison.OrdinalIgnoreCase);

    // ------------------------------------------------------------------ pending marker (0.6.0, audit 06 #4)
    // Written before the repaired jar is sent to the host and removed when the run recorded its outcome. A marker without
    // a recorded outcome means the app stopped while an unchecked jar may be installed: nothing is kept as working and no
    // new repair runs until the jar from before the repair is installed again (at start-up, by Discard or by rollback).

    private string PendingPath(string packageName, string extension = ".json") =>
        Path.Combine(_root, "domain-repairs-pending", RequirePackage(packageName) + extension);

    private void ClearPending(string packageName)
    {
        TryDelete(PendingPath(packageName));
        TryDelete(PendingPath(packageName, ".jar"));
    }

    /// <summary>The marker of a repair that did not record its outcome, or null. A marker whose run did record a final
    /// outcome (the app stopped between the report and the marker's removal) is removed here.</summary>
    private JsonObject? Unresolved(string packageName)
    {
        JsonObject? marker;
        try
        {
            if (ReadBounded(PendingPath(packageName), 1024 * 1024) is not { } bytes) return null;
            marker = JsonNode.Parse(bytes) as JsonObject ?? new JsonObject();
        }
        catch (Exception error) when (error is JsonException or IOException or InvalidDataException or UnauthorizedAccessException) { marker = new JsonObject(); }
        JsonObject? last;
        try { last = LastReport(packageName); }
        catch (Exception error) when (error is IOException or InvalidDataException or UnauthorizedAccessException) { last = null; }
        var started = SourceResponseContract.Text(marker["started_at"]);
        if (last is not null && started.Length > 0 && SourceResponseContract.Text(last["kind"]) == "domain-repair"
            && SourceResponseContract.Text(last["started_at"]) == started && SourceResponseContract.Text(last["state"]) is "repaired" or "rolled_back")
        {
            ClearPending(packageName);
            return null;
        }
        return marker;
    }

    /// <summary>True when an interrupted repair of the package may have left its unchecked jar installed (no repair or
    /// rollback of it is running and its marker has no recorded outcome).</summary>
    public bool HasPending(string packageName) => IsPackageName(packageName) && !_changing.ContainsKey(packageName) && Unresolved(packageName) is not null;

    /// <summary>The exact jar that was installed before the interrupted repair (the kept copy, or the copy saved beside the marker).</summary>
    private (string Sha, JsonObject Record, byte[] Jar) PendingTarget(string packageName, JsonObject marker)
    {
        var sha = SourceResponseContract.Text(marker["restore_sha256"]);
        if (Digest.IsMatch(sha))
            foreach (var path in new[] { Path.Combine(LastWorkingDirectory(packageName), sha + ".jar"), PendingPath(packageName, ".jar") })
                if (ReadBounded(path, SuwayomiClient.MaximumExtensionJar) is { } jar && DomainMigration.Sha(jar) == sha)
                    return (sha, marker["kept"] is JsonObject kept && KeptShaOf(marker) == sha ? (JsonObject)kept.DeepClone() : new JsonObject { ["package"] = packageName, ["sha256"] = sha }, jar);
        throw new DomainRepairException(409, "kept_damaged", "The jar that was installed before the interrupted repair of " + packageName
            + " is missing or damaged; nothing was installed. Install a working version by hand.");
    }

    /// <summary>0.6.0 (audit 06 #4): start-up recovery. For every package whose repair did not record its outcome, the jar
    /// from before the repair is installed again when the repaired jar is the installed one. Answers the rollback reports.</summary>
    public async Task<IReadOnlyList<JsonObject>> RecoverInterruptedAsync(CancellationToken cancellationToken = default)
    {
        var reports = new List<JsonObject>();
        var directory = Path.Combine(_root, "domain-repairs-pending");
        if (!Directory.Exists(directory)) return reports;
        foreach (var package in Directory.EnumerateFiles(directory, "*.json").Select(path => Path.GetFileNameWithoutExtension(path)).Where(IsPackageName).ToList())
        {
            if (!HasPending(package)) continue;
            try { reports.Add(await RollbackAsync(package, cancellationToken).ConfigureAwait(false)); }
            catch (DomainRepairException error)
            { reports.Add(new JsonObject { ["kind"] = "domain-repair-rollback", ["package"] = package, ["state"] = "rollback_failed", ["message"] = error.Message }); }
        }
        return reports;
    }

    private async Task<T> UnderAdminLockAsync<T>(Func<Task<T>> work, CancellationToken cancellationToken)
    {
        await _adminLock.WaitAsync(cancellationToken).ConfigureAwait(false);
        try { return await work().ConfigureAwait(false); }
        finally { _adminLock.Release(); }
    }

    /// <summary>Runs the whole repair (a–f). Expected failures end in the report; only a bad package name or cancellation throw.</summary>
    public async Task<JsonObject> RunAsync(string packageName, DomainRepairOptions? options = null, Action<string>? progress = null,
        CancellationToken cancellationToken = default)
    {
        RequirePackage(packageName);
        options ??= new();
        var report = new JsonObject
        {
            ["kind"] = "domain-repair", ["package"] = packageName, ["started_at"] = Now(), ["state"] = "running",
            ["requested_new_host"] = options.NewHost, ["requested_old_host"] = options.OldHost,
        };
        NoteSandbox(report);
        if (!_changing.TryAdd(packageName, 0))
        {
            // Not saved: the running repair owns the package's last report.
            report["state"] = "refused"; report["reason"] = "busy"; report["finished_at"] = Now();
            report["message"] = "A repair or rollback of " + packageName + " is already running.";
            return report;
        }
        // 0.6.0 (audit 06 #4): never build on an unchecked jar. Not saved either: the marker names what to restore.
        if (Unresolved(packageName) is not null)
        {
            _changing.TryRemove(packageName, out _);
            report["state"] = "refused"; report["reason"] = "interrupted_repair"; report["finished_at"] = Now();
            report["message"] = "An earlier repair of " + packageName + " was interrupted and may have left an unchecked jar installed. Discard that repair (or use rollback) first.";
            return report;
        }
        // 0.6.0 (audit 06 #1): the repair whose jar is installed now; a run that leaves that jar installed carries its report.
        var previous = SafeInstalledRepair(packageName);
        var jarSha = ""; var marked = false; var sent = false;
        void Say(string text)
        {
            report["message"] = text;
            try { progress?.Invoke(text); }
            catch (Exception) { }
        }
        JsonObject Finish(string state, string message)
        {
            // 0.6.0 (audit 06 #6): once the repaired jar went to the host its code ran there; say so when that host has no sandbox.
            if (marked && NoteSandbox(report)["source_host_sandbox"] is JsonObject { } sandbox && SourceResponseContract.Text(sandbox["state"]) == "unsandboxed")
                message += " Note: the source host runs without a sandbox (" + SourceResponseContract.Text(sandbox["reason"]) + "), so the repaired source code ran unsandboxed.";
            report["state"] = state; report["message"] = message; report["finished_at"] = Now();
            if (state is "refused" or "failed" or "rolled_back" && previous is not null
                && (jarSha.Length == 0 || SameSha(SourceResponseContract.Text(previous["installed_sha256"]), jarSha)))
                report["installed_repair"] = previous.DeepClone();
            SaveReport(packageName, report);
            // A failed restore keeps the marker: start-up, Discard or rollback install the exact earlier jar.
            if (marked && state != "rollback_failed") ClearPending(packageName);
            return report;
        }

        _keptVersions.TryRemove(packageName, out _);
        // Set once the repaired jar is installed: from then on a cancellation restores the kept jar first.
        byte[]? keptJar = null; var keptSha = ""; var installed = false;
        Task<JsonObject> Restore(byte[] kept, string reason)
        {
            installed = false;
            return RestoreAsync(packageName, kept, jarSha, report, reason, Finish);
        }
        try
        {
            // (0) SRC-8: a maintained version in a configured repository replaces the repair.
            if (_officialReplacement is not null)
            {
                Say("Checking the configured repositories for a maintained version");
                string? official;
                try { official = await _officialReplacement(packageName, cancellationToken).ConfigureAwait(false); }
                catch (Exception error) when (error is not OperationCanceledException || !cancellationToken.IsCancellationRequested)
                {
                    official = null;
                    report["official_replacement_check"] = "unavailable: " + error.Message;
                }
                if (official is not null)
                {
                    report["reason"] = "official_replacement"; report["official_replacement"] = official;
                    return Finish("refused", "A maintained version is available from a configured repository (" + official
                        + "). Update or install it from the repository in Sources instead of repairing.");
                }
            }

            // (a) the last working code (host reads under the admin lock)
            Say("Reading the installed extension");
            var (extension, jar) = await UnderAdminLockAsync<(JsonObject? Row, byte[]? Jar)>(async () =>
            {
                var row = await _host.ExtensionAsync(packageName, cancellationToken).ConfigureAwait(false);
                if (row is null || !(SourceResponseContract.Boolean(row["isInstalled"], out var present) && present)
                    || SourceResponseContract.Text(row["loadError"]).Length > 0)
                    return (row, (byte[]?)null);
                return (row, await _host.ReadJarAsync(packageName, cancellationToken).ConfigureAwait(false));
            }, cancellationToken).ConfigureAwait(false);
            if (extension is null || !(SourceResponseContract.Boolean(extension["isInstalled"], out var isInstalled) && isInstalled))
                return Finish("refused", packageName + " is not installed on the source host.");
            var loadError = SourceResponseContract.Text(extension["loadError"]);
            if (loadError.Length > 0) return Finish("refused", "The installed extension does not load (" + loadError + "); a domain migration cannot repair that.");
            if (jar is null) return Finish("failed", "The installed jar could not be read.");
            var sources = (extension["source"] as JsonObject)?["nodes"] is JsonArray nodes ? nodes.OfType<JsonObject>().ToList() : [];
            report["version"] = SourceResponseContract.Text(extension["versionName"]);
            report["sources_before"] = Sources(sources);
            jarSha = DomainMigration.Sha(jar);
            // 0.6.0 (audit 06 #1, hard rules 5 and 6): the jar of the last repair is not stamped as a new "last working"
            // copy by a later run. A copy the user confirmed as fixed is used as it is; otherwise this run's kept jar is
            // the one that repair kept, so rollback still reaches the jar from before the first repair.
            JsonObject? kept = null;
            if (previous is not null && SameSha(SourceResponseContract.Text(previous["installed_sha256"]), jarSha))
                kept = KeptRecord(packageName, jarSha) ?? KeptRecord(packageName, KeptShaOf(previous));
            kept ??= Keep(packageName, jar, extension, "before-domain-repair");
            report["kept"] = kept;
            keptSha = SourceResponseContract.Text(kept["sha256"]);

            // (b) old and new address (no lock: public requests)
            string oldHost;
            try { oldHost = OldHost(sources, options.OldHost); }
            catch (DomainMigrationException error) { report["reason"] = error.Code; return Finish("refused", error.Message); }
            report["old_host"] = oldHost;
            var oldBase = sources.Select(row => SourceResponseContract.Text(row["baseUrl"]))
                .FirstOrDefault(url => HostOf(url) == oldHost) ?? "https://" + oldHost;
            string newHost; var upgrade = options.UpgradeToHttps;
            if (!string.IsNullOrWhiteSpace(options.NewHost))
            {
                try { newHost = DomainMigration.NormalizeHost(options.NewHost); }
                catch (DomainMigrationException error) { report["reason"] = error.Code; return Finish("refused", error.Message); }
                if (options.NewHost.StartsWith("https://", StringComparison.OrdinalIgnoreCase) && oldBase.StartsWith("http://", StringComparison.OrdinalIgnoreCase)) upgrade = true;
                report["address_basis"] = "explicit";
            }
            else if (_observe is null) return Finish("refused", "No new address was given and website observation is not available here.");
            else
            {
                Say("Looking for the new address of " + oldHost);
                var observation = await _observe(oldBase, cancellationToken).ConfigureAwait(false);
                report["observation"] = observation.DeepClone();
                var final = SourceResponseContract.Text(observation["final_url"]);
                var finalHost = HostOf(final);
                if (SourceResponseContract.Text(observation["state"]) != "working" || finalHost.Length == 0)
                { report["reason"] = "new_host_unknown"; return Finish("refused", "The old address does not lead to a working site; give the new address."); }
                if (DomainMigration.SameSite(finalHost, oldHost))
                { report["reason"] = "new_host_unknown"; return Finish("refused", "The old address still answers on the same site (" + finalHost + "); give the new address if it moved."); }
                if (ParkingHost(observation) is { } parked)
                {
                    report["reason"] = "parked_domain";
                    return Finish("refused", "The old address redirects to a domain parking or for-sale page (" + parked + "), not to a moved site; give the new address if you know it.");
                }
                newHost = finalHost;
                if (final.StartsWith("https://", StringComparison.Ordinal) && oldBase.StartsWith("http://", StringComparison.OrdinalIgnoreCase)) upgrade = true;
                report["address_basis"] = "observed-redirect";
                // A different name is allowed (sites rename when they move) but only the content check can accept it.
                var sharesName = SharesNameLabel(oldHost, newHost);
                report["shares_name_label"] = sharesName;
                // 0.6.0 (audit 06 #5): an expired domain can redirect to a look-alike that serves manga and passes the content
                // check. Unattended, that is too little evidence to install: the address becomes a proposal for the owner.
                if (options.RequireSharedNameLabel && !sharesName)
                {
                    report["reason"] = "name_label_differs"; report["proposed_new_host"] = newHost; report["needs_confirmation"] = true;
                    return Finish("refused", "Nothing was installed: " + oldHost + " now redirects to " + newHost + ", a site with a different name, and an automatic repair does not follow that on its own. "
                        + "If the source really moved there, start a repair of " + packageName + " under Tasks \u2192 Repairs with the new address " + newHost + ".");
                }
            }
            // 0.6.0 (audit 06 #6, hard rule 13): the repaired jar is third-party code that would run in the source host. Without
            // that host's sandbox nothing is installed unless a person accepted it; the address found is kept as a proposal.
            if (!options.AcceptUnsandboxed && UnsandboxedSourceHost() is { } unsandboxed)
            {
                NoteSandbox(report);
                report["reason"] = NotSandboxedReason; report["proposed_new_host"] = newHost; report["needs_confirmation"] = true;
                return Finish("refused", "Nothing was installed: the source host is not sandboxed (" + unsandboxed + "), so the repaired extension code would run without the sandbox. "
                    + "An automatic repair never does that. To repair anyway, start a repair of " + packageName + " under Tasks \u2192 Repairs with the new address " + newHost
                    + " and confirm running without the sandbox (API: \"accept_unsandboxed\": true).");
            }
            report["new_host"] = newHost;

            // (c) rewrite and structure check
            Say("Rewriting " + oldHost + " to " + newHost);
            DomainMigrationResult migration;
            try { migration = DomainMigration.Migrate(jar, oldHost, newHost, upgrade ? "https" : null); }
            catch (DomainMigrationException error)
            {
                report["reason"] = error.Code;
                return Finish(error.Code == "structure_check" ? "failed" : "refused", error.Message);
            }
            report["migration"] = migration.Report;

            // (d) install (admin lock)
            Say("Installing the repaired extension");
            keptJar = jar;
            // 0.6.0 (audit 06 #4): what to restore is on disk before the host gets the repaired jar.
            if (jarSha != keptSha) ConfigFiles.WriteAtomic(PendingPath(packageName, ".jar"), jar);
            ConfigFiles.WriteAtomic(PendingPath(packageName), Encoding.UTF8.GetBytes(new JsonObject
            {
                ["package"] = packageName, ["started_at"] = report["started_at"]!.DeepClone(), ["kept"] = kept.DeepClone(),
                ["restore_sha256"] = jarSha, ["repaired_sha256"] = migration.Report["output_sha256"]?.DeepClone(),
            }.ToJsonString(Indented)));
            marked = true;
            JsonObject repaired;
            try
            {
                repaired = await UnderAdminLockAsync(async () =>
                {
                    // From the first byte sent the host may have the repaired jar: a cancellation restores.
                    installed = true; sent = true;
                    return await _host.InstallJarAsync(packageName, migration.Jar, cancellationToken).ConfigureAwait(false);
                }, cancellationToken).ConfigureAwait(false);
            }
            catch (Exception error) when (error is not OperationCanceledException)
            {
                report["install_error"] = error.Message;
                return await Restore(jar, "The repaired extension could not be installed: " + error.Message).ConfigureAwait(false);
            }
            var after = (repaired["source"] as JsonObject)?["nodes"] is JsonArray afterNodes ? afterNodes.OfType<JsonObject>().ToList() : [];
            report["sources_after"] = Sources(after);
            var repairedError = SourceResponseContract.Text(repaired["loadError"]);
            if (repairedError.Length > 0)
                return await Restore(jar, "The repaired extension does not load: " + repairedError).ConfigureAwait(false);

            // (e) content check on a source that used the old host (no lock: source traffic, bounded)
            var checkedIds = sources.Where(row => HostOf(SourceResponseContract.Text(row["baseUrl"])) == oldHost)
                .Select(row => SourceResponseContract.Identity(row["id"])).Where(id => !string.IsNullOrEmpty(id)).ToHashSet(StringComparer.Ordinal);
            var target = after.FirstOrDefault(row => checkedIds.Contains(SourceResponseContract.Identity(row["id"]) ?? "")
                    && SourceResponseContract.Text(row["lang"]) == "en")
                ?? after.FirstOrDefault(row => checkedIds.Contains(SourceResponseContract.Identity(row["id"]) ?? ""))
                ?? after.FirstOrDefault();
            if (target is null)
                return await Restore(jar, "The repaired extension has no sources to check.").ConfigureAwait(false);
            var sourceId = SourceResponseContract.Identity(target["id"]) ?? "";
            Say("Checking content of " + SourceResponseContract.Text(target["name"]));
            var check = await ContentCheck.RunAsync(_host.Content, sourceId, SourceResponseContract.Text(target["name"]), options.Query,
                cancellationToken: cancellationToken, deadline: options.ContentDeadline, progress: Say).ConfigureAwait(false);
            cancellationToken.ThrowIfCancellationRequested();
            report["content_check"] = check.ToJson();
            if (check.Ok)
            {
                report["installed_sha256"] = migration.Report["output_sha256"]?.DeepClone();
                installed = false;
                return Finish("repaired", "Repaired: " + oldHost + " now reads " + newHost + "; the content check passed ("
                    + check.Pages.ToString(CultureInfo.InvariantCulture) + " pages, first image " + check.ImageBytes.ToString(CultureInfo.InvariantCulture) + " bytes).");
            }

            // (f) rollback: an unchecked jar never stays installed. A check that got no answer (local timeout or capacity)
            // is reported as not checked, not as a repair that does not work (hard rule 3).
            if (check.Deferred)
            {
                report["content_check_deferred"] = true;
                return await Restore(jar, "The content check could not finish at " + check.Step + " (" + check.Error + "); this says nothing about the repaired code. Try the repair again later.").ConfigureAwait(false);
            }
            return await Restore(jar, "The content check failed at " + check.Step + ": " + check.Error).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (installed && keptJar is not null)
        {
            // Never leave an unverified repaired jar installed: restore without a token, save, then report the cancel.
            report["reason"] = "cancelled";
            await Restore(keptJar!, "The repair was cancelled after the repaired extension was installed.").ConfigureAwait(false);
            throw;
        }
        catch (Exception error) when (error is not OperationCanceledException && error is not DomainRepairException)
        {
            report["error"] = error.GetType().Name;
            if (installed && keptJar is not null)
                return await Restore(keptJar!, "The repair failed after the repaired extension was installed: " + error.Message).ConfigureAwait(false);
            return Finish("failed", error.Message);
        }
        finally
        {
            // Nothing was sent to the host (a cancel while waiting for the lock): no unchecked jar can be installed.
            if (marked && !sent) ClearPending(packageName);
            _keptVersions.TryRemove(packageName, out _);
            _changing.TryRemove(packageName, out _);
        }
    }

    /// <summary>Installs a kept jar of a package again. 0.6.0 (audit 06 #1, hard rule 5): never just "the newest kept
    /// jar". In this order: the jar from before an interrupted repair (pending marker); the jar named by
    /// <paramref name="keptSha"/> (a job's own <c>kept.sha256</c>); the jar kept by the repair whose jar is installed now;
    /// else the newest kept working jar (after a bad update). A missing or damaged copy refuses instead of falling back to
    /// another version. When that jar is the installed one already, nothing is installed or saved and the answer's state
    /// is "unchanged".</summary>
    public async Task<JsonObject> RollbackAsync(string packageName, CancellationToken cancellationToken = default, string? keptSha = null)
    {
        RequirePackage(packageName);
        if (keptSha is not null && !Digest.IsMatch(keptSha)) throw new DomainRepairException(400, "invalid_sha", "A kept jar is named by its sha256.");
        if (!_changing.TryAdd(packageName, 0))
            throw new DomainRepairException(409, "busy", "A repair or rollback of " + packageName + " is already running.");
        var report = NoteSandbox(new JsonObject { ["kind"] = "domain-repair-rollback", ["package"] = packageName, ["started_at"] = Now() });
        var locked = false;
        try
        {
            var marker = Unresolved(packageName);
            await _adminLock.WaitAsync(cancellationToken).ConfigureAwait(false);
            locked = true;
            _keptVersions.TryRemove(packageName, out _);
            // The installed jar, when the host can read it (a jar that does not load is rolled back all the same).
            var installed = "";
            try { installed = DomainMigration.Sha(await _host.ReadJarAsync(packageName, cancellationToken).ConfigureAwait(false)); }
            catch (Exception error) when (error is not OperationCanceledException) { _ = error; }
            var current = marker is null && keptSha is null && installed.Length > 0 ? SafeInstalledRepair(packageName) : null;
            var (sha, record, jar) = marker is not null ? PendingTarget(packageName, marker)
                : keptSha is not null ? KeptBySha(packageName, keptSha)
                : current is not null && SameSha(SourceResponseContract.Text(current["installed_sha256"]), installed) && Digest.IsMatch(KeptShaOf(current))
                    ? KeptBySha(packageName, KeptShaOf(current))
                : LatestKept(packageName) ?? throw new DomainRepairException(404, "nothing_kept", "No working jar of " + packageName + " has been kept.");
            report["kept"] = record.DeepClone();
            // An interrupted repair whose jar never reached the host (another jar is installed) left nothing to undo.
            var repairedSha = SourceResponseContract.Text(marker?["repaired_sha256"]);
            var untouched = marker is not null && installed.Length > 0 && repairedSha.Length > 0 && !SameSha(repairedSha, installed);
            if (installed == sha || untouched)
            {
                if (marker is not null) ClearPending(packageName);
                report["state"] = "unchanged"; report["reason"] = untouched && installed != sha ? "not_installed" : "already_installed"; report["finished_at"] = Now();
                report["message"] = untouched && installed != sha ? "The interrupted repair of " + packageName + " did not leave its jar installed; nothing was changed."
                    : "The kept jar " + sha[..12] + " is already the installed jar of " + packageName + "; nothing was changed.";
                return report;
            }
            if (marker is not null) report["reason"] = "interrupted";
            try
            {
                var answer = await _host.InstallJarAsync(packageName, jar, cancellationToken).ConfigureAwait(false);
                report["sources_after"] = Sources((answer["source"] as JsonObject)?["nodes"] is JsonArray nodes ? nodes.OfType<JsonObject>().ToList() : []);
                var loadError = SourceResponseContract.Text(answer["loadError"]);
                report["state"] = loadError.Length == 0 ? "rolled_back" : "rollback_failed";
                report["message"] = loadError.Length == 0 ? "The kept jar " + sha[..12] + " is installed again." : "The kept jar does not load: " + loadError;
                if (loadError.Length == 0) ClearPending(packageName);
            }
            catch (Exception error) when (error is not OperationCanceledException)
            {
                report["state"] = "rollback_failed"; report["message"] = "The kept jar could not be installed: " + error.Message;
            }
        }
        finally
        {
            if (locked) _adminLock.Release();
            _changing.TryRemove(packageName, out _);
        }
        report["finished_at"] = Now();
        SaveReport(packageName, report);
        return report;
    }

    /// <summary>0.6.0 (audit 06 #3, hard rule 6): "Fixed" is the user's confirmation that the installed jar works, so that
    /// jar is kept as the newest last working one and a later bad update can be rolled back to it. Refuses (409) when
    /// another jar is installed now or a repair of the package is running or was interrupted.</summary>
    public async Task<JsonObject> KeepConfirmedAsync(string packageName, string sha, CancellationToken cancellationToken = default)
    {
        RequirePackage(packageName);
        if (_changing.ContainsKey(packageName) || Unresolved(packageName) is not null)
            throw new DomainRepairException(409, "busy", "A repair or rollback of " + packageName + " is running or was interrupted; nothing was kept.");
        await _adminLock.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            var extension = await _host.ExtensionAsync(packageName, cancellationToken).ConfigureAwait(false);
            var jar = extension is null ? null : await _host.ReadJarAsync(packageName, cancellationToken).ConfigureAwait(false);
            if (extension is null || jar is null || !SameSha(DomainMigration.Sha(jar), sha))
                throw new DomainRepairException(409, "jar_changed", "Another jar of " + packageName + " is installed now; nothing was kept.");
            return Keep(packageName, jar, extension, "confirmed-fixed");
        }
        finally { _adminLock.Release(); }
    }

    /// <summary>
    /// REP-1: keeps the installed jar of a package as its latest confirmed working version, after the package passed a
    /// source health check (SRC-7). At most once per jar digest: a jar already kept is not written again, and while the
    /// installed version is unchanged since the last keep the jar is not even read. Answers the kept record, or null when
    /// nothing was kept (not installed, does not load, or already kept for this version).
    /// </summary>
    public async Task<JsonObject?> KeepLastWorkingAsync(string packageName, CancellationToken cancellationToken = default)
    {
        RequirePackage(packageName);
        // A repair in progress may have an unverified jar installed; that is never kept as working.
        if (_changing.ContainsKey(packageName)) return null;
        await _adminLock.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            if (_changing.ContainsKey(packageName)) return null;
            // 0.6.0 (audit 06 #4): neither is the jar an interrupted repair may have left installed.
            if (Unresolved(packageName) is not null) return null;
            var extension = await _host.ExtensionAsync(packageName, cancellationToken).ConfigureAwait(false);
            if (extension is null || !(SourceResponseContract.Boolean(extension["isInstalled"], out var installed) && installed)) return null;
            if (SourceResponseContract.Text(extension["loadError"]).Length > 0) return null;
            var version = SourceResponseContract.Text(extension["versionName"]) + "|" + SourceResponseContract.Text(extension["versionCodeLong"]);
            if (_keptVersions.TryGetValue(packageName, out var known) && known == version) return null;
            var jar = await _host.ReadJarAsync(packageName, cancellationToken).ConfigureAwait(false);
            var sha = DomainMigration.Sha(jar);
            // The jar of the last repair is not "last working" code before a repair: keeping it would make Revert reinstall
            // the repaired jar instead of the pre-repair one (hard rule 5). Only the user's verdict confirms a repair.
            if (InstalledRepair(packageName) is { } last
                && string.Equals(SourceResponseContract.Text(last["installed_sha256"]), sha, StringComparison.OrdinalIgnoreCase))
            {
                _keptVersions[packageName] = version;
                return null;
            }
            var directory = LastWorkingDirectory(packageName);
            JsonObject? record = null;
            // A kept copy is reused only when its bytes still match (a damaged copy is written again through Keep).
            if (ReadBounded(Path.Combine(directory, sha + ".jar"), SuwayomiClient.MaximumExtensionJar) is { } existing && DomainMigration.Sha(existing) == sha)
                record = Records(directory).Where(item => item.Sha == sha).Select(item => item.Record).FirstOrDefault();
            var kept = record is null;
            record ??= Keep(packageName, jar, extension, "passed-health-check");
            _keptVersions[packageName] = version;
            return kept ? record : null;
        }
        finally { _adminLock.Release(); }
    }

    /// <summary>
    /// Fire-and-forget form of <see cref="KeepLastWorkingAsync"/> for the health check's completion: one keep per package
    /// at a time, three minutes at most, never throws. Errors other than "no source host here" go to
    /// <paramref name="recordError"/>.
    /// </summary>
    public void QueueKeepLastWorking(string packageName, Action<Exception>? recordError = null)
    {
        if (!IsPackageName(packageName) || !_keeping.TryAdd(packageName, 0)) return;
        _ = Task.Run(async () =>
        {
            using var deadline = new CancellationTokenSource(TimeSpan.FromMinutes(3));
            try { await KeepLastWorkingAsync(packageName, deadline.Token).ConfigureAwait(false); }
            catch (SourceEngineUnavailableException) { }
            catch (Exception error)
            {
                try { recordError?.Invoke(error); }
                catch (Exception) { }
            }
            finally { _keeping.TryRemove(packageName, out _); }
        });
    }

    /// <summary>Installs the kept jar again under the admin lock. Never cancelled: it runs after a cancel too.</summary>
    private async Task<JsonObject> RestoreAsync(string packageName, byte[] kept, string keptSha, JsonObject report, string reason,
        Func<string, string, JsonObject> finish)
    {
        report["failure"] = reason;
        try
        {
            // The host's own failure path already reloads the previous jar; installing the kept bytes again makes the
            // outcome explicit and also covers a repaired jar that loaded but does not work.
            var answer = await UnderAdminLockAsync(() => _host.InstallJarAsync(packageName, kept, CancellationToken.None), CancellationToken.None).ConfigureAwait(false);
            var loadError = SourceResponseContract.Text(answer["loadError"]);
            report["rollback"] = new JsonObject { ["sha256"] = keptSha, ["load_error"] = loadError.Length == 0 ? null : loadError };
            if (loadError.Length > 0) return finish("rollback_failed", reason + " The kept jar was installed again but does not load: " + loadError);
            return finish("rolled_back", reason + " The last working jar is installed again.");
        }
        catch (Exception error)
        {
            report["rollback"] = new JsonObject { ["sha256"] = keptSha, ["error"] = error.Message };
            return finish("rollback_failed", reason + " Reinstalling the kept jar failed: " + error.Message + ". Use rollback again.");
        }
    }

    // ------------------------------------------------------------------ kept jars

    private JsonObject Keep(string packageName, byte[] jar, JsonObject extension, string reason)
    {
        var directory = LastWorkingDirectory(packageName);
        var sha = DomainMigration.Sha(jar);
        var jarPath = Path.Combine(directory, sha + ".jar");
        // An existing copy is trusted only when its bytes still match its name (a damaged copy is written again).
        if (!File.Exists(jarPath) || ReadBounded(jarPath, SuwayomiClient.MaximumExtensionJar) is not { } existing || DomainMigration.Sha(existing) != sha)
            ConfigFiles.WriteAtomic(jarPath, jar);
        var record = new JsonObject
        {
            ["package"] = packageName, ["sha256"] = sha, ["bytes"] = jar.Length, ["version_name"] = SourceResponseContract.Text(extension["versionName"]),
            ["kept_at"] = Now(), ["reason"] = reason,
            ["base_urls"] = new JsonArray(((extension["source"] as JsonObject)?["nodes"] as JsonArray ?? []).OfType<JsonObject>()
                .Select(row => SourceResponseContract.Text(row["baseUrl"])).Where(url => url.Length > 0).Distinct(StringComparer.Ordinal)
                .Select(url => (JsonNode?)JsonValue.Create(url)).ToArray()),
        };
        ConfigFiles.WriteAtomic(Path.Combine(directory, sha + ".json"), Encoding.UTF8.GetBytes(record.ToJsonString(Indented)));
        Prune(directory, sha);
        return record;
    }

    private static void Prune(string directory, string current)
    {
        var records = Records(directory).OrderByDescending(item => item.KeptAt).ToList();
        foreach (var (sha, _, _) in records.Skip(KeptPerPackage))
        {
            if (sha == current) continue;
            TryDelete(Path.Combine(directory, sha + ".jar"));
            TryDelete(Path.Combine(directory, sha + ".json"));
        }
    }

    /// <summary>The record of a kept jar whose bytes still match its digest, or null. Nothing is written (no new kept_at).</summary>
    private JsonObject? KeptRecord(string packageName, string sha)
    {
        if (!Digest.IsMatch(sha)) return null;
        var directory = LastWorkingDirectory(packageName);
        if (ReadBounded(Path.Combine(directory, sha + ".jar"), SuwayomiClient.MaximumExtensionJar) is not { } jar || DomainMigration.Sha(jar) != sha) return null;
        return Records(directory).Where(item => item.Sha == sha).Select(item => item.Record).FirstOrDefault();
    }

    /// <summary>The kept jar with this digest; throws when it is no longer kept or damaged (never another version).</summary>
    private (string Sha, JsonObject Record, byte[] Jar) KeptBySha(string packageName, string sha)
    {
        var directory = LastWorkingDirectory(packageName);
        var jar = ReadBounded(Path.Combine(directory, sha + ".jar"), SuwayomiClient.MaximumExtensionJar);
        if (jar is null || DomainMigration.Sha(jar) != sha)
            throw new DomainRepairException(409, "kept_damaged", "The jar " + sha[..12] + " that was kept before this repair of " + packageName
                + " is missing or damaged; nothing was installed. Install a working version by hand.");
        return (sha, Records(directory).Where(item => item.Sha == sha).Select(item => item.Record).FirstOrDefault() ?? new JsonObject { ["package"] = packageName, ["sha256"] = sha }, jar);
    }

    /// <summary>The newest kept jar; throws when that copy is damaged (its bytes do not match its digest) rather than
    /// silently answering an older version.</summary>
    private (string Sha, JsonObject Record, byte[] Jar)? LatestKept(string packageName)
    {
        var directory = LastWorkingDirectory(packageName);
        foreach (var (sha, _, record) in Records(directory).OrderByDescending(item => item.KeptAt))
        {
            var jar = ReadBounded(Path.Combine(directory, sha + ".jar"), SuwayomiClient.MaximumExtensionJar);
            if (jar is null || DomainMigration.Sha(jar) != sha)
                throw new DomainRepairException(409, "kept_damaged", "The newest kept working jar of " + packageName + " (" + sha[..12] + ") is missing or damaged; nothing was installed. "
                    + "Install a working version by hand, or let a health check keep the current one again.");
            return (sha, record, jar);
        }
        return null;
    }

    private static IEnumerable<(string Sha, DateTimeOffset KeptAt, JsonObject Record)> Records(string directory)
    {
        if (!Directory.Exists(directory)) yield break;
        foreach (var path in Directory.EnumerateFiles(directory, "*.json"))
        {
            var sha = Path.GetFileNameWithoutExtension(path);
            if (!Digest.IsMatch(sha)) continue;
            var bytes = ReadBounded(path, 1024 * 1024);
            if (bytes is null) continue;
            JsonObject? record;
            try { record = JsonNode.Parse(bytes) as JsonObject; }
            catch (JsonException) { continue; }
            if (record is null || !DateTimeOffset.TryParse(SourceResponseContract.Text(record["kept_at"]), CultureInfo.InvariantCulture, DateTimeStyles.RoundtripKind, out var keptAt)) continue;
            yield return (sha, keptAt, record);
        }
    }

    // ------------------------------------------------------------------ helpers

    /// <summary>Writes source_host_sandbox into the report (the state at this moment).</summary>
    private JsonObject NoteSandbox(JsonObject report)
    {
        Sources.Runtime.SourceHostSandboxState? state = null;
        try { state = SourceSandbox?.Invoke(); }
        catch (Exception) { }
        var note = state?.Json() ?? new JsonObject
        {
            ["state"] = "unknown", ["reason"] = "not-reported",
            ["message"] = "This host did not report what the source host runs under.",
        };
        note["sandboxed"] = state?.Sandboxed ?? false;
        report["source_host_sandbox"] = note;
        return report;
    }

    private void SaveReport(string packageName, JsonObject report)
    {
        NoteSandbox(report);
        ConfigFiles.WriteAtomic(ReportPath(packageName), Encoding.UTF8.GetBytes(report.ToJsonString(Indented)));
        ReportWritten?.Invoke(packageName);
    }

    private string Now() => _time.GetUtcNow().ToString("O", CultureInfo.InvariantCulture);

    private static string OldHost(List<JsonObject> sources, string? requested)
    {
        var hosts = sources.Select(row => HostOf(SourceResponseContract.Text(row["baseUrl"]))).Where(host => host.Length > 0).Distinct(StringComparer.Ordinal).ToList();
        if (!string.IsNullOrWhiteSpace(requested))
        {
            var host = DomainMigration.NormalizeHost(requested);
            if (hosts.Count > 0 && !hosts.Contains(host)) throw new DomainMigrationException("old_host_unused", "No source of this package uses " + host + ".");
            return host;
        }
        return hosts.Count switch
        {
            1 => hosts[0],
            0 => throw new DomainMigrationException("old_host_unknown", "The package's sources report no website address; give the old host."),
            _ => throw new DomainMigrationException("old_host_ambiguous", "The package's sources use several hosts (" + string.Join(", ", hosts) + "); give the old host."),
        };
    }

    private static string HostOf(string url)
    {
        if (!Uri.TryCreate(url, UriKind.Absolute, out var uri) || uri.Scheme is not ("http" or "https")) return "";
        try { return DomainMigration.NormalizeHost(uri.IdnHost); }
        catch (DomainMigrationException) { return ""; }
    }

    private static JsonArray Sources(List<JsonObject> rows) => new(rows.Select(row => (JsonNode?)new JsonObject
    {
        ["id"] = SourceResponseContract.Identity(row["id"]), ["name"] = SourceResponseContract.Text(row["name"]),
        ["lang"] = SourceResponseContract.Text(row["lang"]), ["base_url"] = SourceResponseContract.Text(row["baseUrl"]),
    }).ToArray());

    private static byte[]? ReadBounded(string path, int maximum)
    {
        var info = new FileInfo(path);
        if (!info.Exists || info.LinkTarget is not null) return null;
        if (info.Length > maximum) throw new InvalidDataException(Path.GetFileName(path) + " is larger than expected.");
        return File.ReadAllBytes(path);
    }

    private static void TryDelete(string path)
    {
        try { File.Delete(path); }
        catch (IOException) { }
        catch (UnauthorizedAccessException) { }
    }
}

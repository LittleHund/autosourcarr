using AutoSourcarr.Api.Endpoints;
using AutoSourcarr.Core.Guests.Requests;
using AutoSourcarr.Core.Settings;

namespace AutoSourcarr.Api;

/// <summary>
/// 0.6.2 (GST-3, GST-4): guest requests. Built once before the HTTP pipeline (<see cref="OpenRequests"/>), after the
/// import pipeline and the notifications exist: the request store over the catalogue database, its link to the import
/// runs (an approval goes in through <c>ImportRuns.AcceptUpload</c>; what the run does comes back through
/// <c>ImportRuns.Changed</c>), the live topic <c>requests</c> and the two notification kinds.
/// </summary>
internal sealed partial class ApplicationRuntime
{
    private GuestRequests? _requests;
    private (long At, GuestRequestOptions Options)? _requestOptions;
    private readonly object _requestOptionsGate = new();
    private long _requestOptionsVersion;

    /// <summary>For the tests: the running request store.</summary>
    internal GuestRequests? RequestStoreForTests => _requests;

    /// <summary>The six request settings as saved (a change applies without a restart), read at most every five seconds; a
    /// save through the app drops the remembered value in the same step (RequestsV1Endpoints.SettingsLog), and a value
    /// read before a save is never remembered after it (as for the guest settings, <see cref="GuestOptionsNow"/>).</summary>
    internal GuestRequestOptions RequestOptionsNow()
    {
        long version;
        lock (_requestOptionsGate)
        {
            if (_requestOptions is { } cached && Environment.TickCount64 - cached.At is >= 0 and < 5000) return cached.Options;
            version = _requestOptionsVersion;
        }
        GuestRequestOptions options;
        try { options = GuestRequestOptions.From(_apiV1 is { } api ? api.Editor.Effective() : new Dictionary<string, string?>()); }
        // Settings that cannot be read give nobody a request (fail closed) until they can be read again.
        catch (Exception error) when (error is ConfigurationException or IOException or UnauthorizedAccessException) { options = GuestRequestOptions.Default with { Enabled = false }; }
        lock (_requestOptionsGate)
            if (version == _requestOptionsVersion) _requestOptions = (Environment.TickCount64, options);
        return options;
    }

    private void RequestOptionsChanged()
    {
        lock (_requestOptionsGate) { _requestOptionsVersion++; _requestOptions = null; }
    }

    /// <summary>
    /// 0.6.2 (GST-8): makes the request store the "requests" section of GET /api/v1/guest/mine. Called from both places
    /// that build one of the two services, with the report services as they are then, so the order in which they are
    /// built does not matter; the store is added once.
    /// </summary>
    private void OwnRequests(ReportsV1Services? reports)
    {
        if (reports is null || _requests is not { } requests || reports.Own.Contains(requests)) return;
        reports.Own.Add(requests);
    }

    /// <summary>Called once, before the HTTP pipeline is built. Null in safe mode and in a host without the catalogue
    /// database (the routes answer 503). Without the import pipeline requests are still taken; approving answers 503.</summary>
    private RequestsV1Services? OpenRequests()
    {
        if (_requests is not null || _apiV1 is not { } api || _database is not { } database || _upgrade?.SafeMode == true) return null;
        var imports = api.Imports?.Runs;
        var requests = new GuestRequests(database, imports)
        {
            Options = RequestOptionsNow,
            Changed = () => Events.Debounce("requests", LiveWindow),
            Notify = (kind, text) => _notifications?.Raise(kind, text),
            Log = line => _logs?.Record("Requests", line),
        };
        if (imports is not null)
        {
            // Every change of an import run is offered to the requests; runs that are not from an approval cost one look-up.
            var before = imports.Changed;
            imports.Changed = id => { before?.Invoke(id); requests.ImportChanged(id); };
            // Runs that finished while the app was down are looked at once.
            try { requests.Resume(); }
            catch (Exception error) when (error is not OutOfMemoryException) { _logs?.Record("Requests", "Approved requests could not be checked at start: " + Privacy.Text(error.Message)); }
        }
        _requests = requests;
        OwnRequests(api.Reports); // "My requests and reports", when the report services were built first
        return new RequestsV1Services { Requests = requests, Refresh = RequestOptionsChanged };
    }
}

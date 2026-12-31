using System.Collections;
using System.Runtime.InteropServices;
using AutoSourcarr.Core.Settings;
using AutoSourcarr.Core.Sources.Runtime;
using Microsoft.AspNetCore.Hosting;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

namespace AutoSourcarr.Api;

internal static class Program
{
    private static async Task<int> Main(string[] args)
    {
        // Phase 14 cutover tool: migrates a 0.4.x snapshot on the owner's PC (no Linux image, no source engine, no network).
        if (args.Length > 0 && args[0] == "--migrate-0.4")
        {
            // The tool normalizes titles through the matching core; without the library it stops before it reads or
            // writes anything (exit 3, "any other failure"), with the same message the app gives.
            try { AutoSourcarr.Core.BloodCore.MatchingCore.EnsureReady(); }
            catch (AutoSourcarr.Core.BloodCore.MatchingCoreUnavailableException error)
            {
                Console.Error.WriteLine("The migration cannot start: " + error.Message + " Nothing was migrated.");
                return 3;
            }
            return await AutoSourcarr.Api.Cutover.LegacyMigrationTool.RunAsync(args[1..], Console.Out).ConfigureAwait(false);
        }
        StopSignals? signals = null;
        try
        {
            // Ordinary exec resets dumpability. Do this before environment, canonical configuration, host defaults or
            // diagnostic construction. Phase 13: the only path is the 0.5.0 image (tini -- dotnet; the native PID 1
            // launcher is gone): the app starts its own source host in integrated mode.
            // Outside Linux only an explicit development setup (AUTOSOURCARR_SOURCE_HOST_JAR) may start; nothing private is read first.
            if (!OperatingSystem.IsLinux() && string.IsNullOrWhiteSpace(Environment.GetEnvironmentVariable("AUTOSOURCARR_SOURCE_HOST_JAR")))
                throw new PlatformNotSupportedException("AutoSourcarr runs in its Linux image; for development elsewhere set AUTOSOURCARR_SOURCE_HOST_JAR.");
            SourceHostProcess.ProtectParentProcess();
            await using var processSignals = signals = new StopSignals();
            if (args.Length != 0) throw new InvalidOperationException("Unexpected application arguments.");
            // The matching core (Blood library, blood/README.md) is required. It is checked before any configuration is
            // read or converted, so that a broken installation changes nothing on disk and stops with one clear message.
            AutoSourcarr.Core.BloodCore.MatchingCore.EnsureReady();
            var environment = new Dictionary<string, string?>(StringComparer.Ordinal);
            foreach (DictionaryEntry pair in Environment.GetEnvironmentVariables())
                environment[(string)pair.Key] = pair.Value?.ToString();
            // Cancellation still joins the finite configuration worker before
            // leaving startup. It never abandons filesystem recovery work.
            AutoSourcarr.Core.Settings.StartupConfigurationSnapshot startup;
            await using (var startupIo = new AutoSourcarr.Core.Concurrency.BoundedWorkScheduler(1, 0))
                startup = await startupIo.RunAsync(() => StartupConfigurationLoader.Load(Environment.CurrentDirectory, environment,
                    bundledImage: true, convertLegacyEnvironment: true), processSignals.Token).ConfigureAwait(false);
            if (startup.Conversion is { } converted)
                Console.WriteLine($"Converted autosourcarr.env to config.json: {converted.SettingKeys.Count} settings, "
                    + $"{converted.SourceHostKeys.Count} source-host values, {converted.ExtraKeys.Count} other values, "
                    + $"{converted.EncryptedKeys.Count} encrypted. Originals kept in {converted.BackupDirectory}.");
            var notice = UpdateNotices.Check(startup.ConfigurationRoot, ApplicationRuntime.Version);
            if (notice is not null)
                Console.WriteLine($"Updated from {notice.FromVersion} to {notice.ToVersion}: {notice.Items.Count} setting notice(s); see Settings.");
            ApplyTimeZone(startup.Settings, environment);
            await using var runtime = await ApplicationRuntime.CreateHostedAsync(startup, environment, processSignals.Token).ConfigureAwait(false);
            var host = new HostBuilder().UseConsoleLifetime()
                .ConfigureLogging(logging => logging.ClearProviders())
                .ConfigureServices(services => services.AddRouting())
                .ConfigureWebHost(web => web.UseKestrel(options => { options.AddServerHeader = false; options.ListenAnyIP(8282); })
                    .Configure(app => runtime.ConfigureHttp(app, "/app/static"))).Build();
            var lifetime = host.Services.GetRequiredService<IHostApplicationLifetime>();
            runtime.RequestStop = lifetime.StopApplication;
            // The cached task remains owned and is joined by runtime disposal even
            // if the framework's server shutdown deadline expires first.
            using var stopping = lifetime.ApplicationStopping.Register(() => _ = runtime.BeginHttpStopAsync());
            using var watchStop = new CancellationTokenSource();
            var fatal = StopOnFatalAsync(runtime, lifetime, watchStop.Token);
            try { await host.RunAsync(processSignals.Token).ConfigureAwait(false); }
            catch (OperationCanceledException) when (processSignals.Token.IsCancellationRequested) { }
            finally
            {
                await watchStop.CancelAsync().ConfigureAwait(false);
                await fatal.ConfigureAwait(false);
            }
            return runtime.FatalFailure.IsCompleted ? 78 : runtime.RestartRequested ? ApplicationRuntime.RestartExitCode : 0;
        }
        catch (OperationCanceledException) when (signals?.Token.IsCancellationRequested == true) { return 0; }
        catch (ApplicationRuntime.RestartRequiredException restart)
        {
            // 0.6.0: a fixed text (no value, no path); the restart policy starts the container again on the restored settings.
            Console.Out.WriteLine(restart.Message);
            return ApplicationRuntime.RestartExitCode;
        }
        catch (AutoSourcarr.Core.BloodCore.MatchingCoreUnavailableException error)
        {
            // The message names the library file, the problem and the expected path; no setting value, no user data.
            // Safe mode cannot help here (the file belongs to the image, not to the data), so the app stops as it does
            // for a configuration it cannot read: exit 78, nothing started, nothing written.
            Console.Error.WriteLine("AutoSourcarr cannot start: " + error.Message);
            return 78;
        }
        catch (ConfigurationException error)
        {
            // These messages name the setting and file, never a value (SettingsLoader, ConfigStore), so they can
            // be shown: without them a bad saved value would only report "ConfigurationException".
            Console.Error.WriteLine("AutoSourcarr cannot start: " + error.Message
                + " Fix it in Compose or in config.json (the Settings page is not available until the app starts).");
            return 78;
        }
        catch (Exception error)
        {
            // Before the shared privacy registry exists, raw messages/stacks and
            // configuration paths must not enter console logs.
            Console.Error.WriteLine("AutoSourcarr startup or shutdown failed (" + AutoSourcarr.Core.Diagnostics.ErrorText.Types(error) + "); the app log (System, Diagnostics, or docker logs) has the details.");
            return 78;
        }
    }
    internal static void ApplyTimeZone(AutoSourcarrSettings settings, IDictionary<string, string?> environment)
    {
        // The released initializer overwrites inherited TZ with the effective
        // setting. Keep both CLR local-time caching and the source launch copy current.
        Environment.SetEnvironmentVariable("TZ", settings.Tz);
        TimeZoneInfo.ClearCachedData();
        environment["TZ"] = settings.Tz;
    }
    /// <summary>Own early startup signals too, before Generic Host is constructed.</summary>
    private sealed class StopSignals : IAsyncDisposable
    {
        private readonly object _gate = new();
        private readonly CancellationTokenSource _stop = new();
        private readonly List<PosixSignalRegistration> _signals = [];
        private Task? _cancel;
        private bool _closed;
        internal CancellationToken Token { get; }
        internal StopSignals()
        {
            Token = _stop.Token;
            try
            {
                foreach (var signal in new[] { PosixSignal.SIGTERM, PosixSignal.SIGINT, PosixSignal.SIGQUIT })
                    _signals.Add(PosixSignalRegistration.Create(signal, context =>
                    { context.Cancel = true; lock (_gate) if (!_closed) _cancel ??= _stop.CancelAsync(); }));
            }
            catch
            {
                lock (_gate) _closed = true;
                foreach (var registration in _signals) registration.Dispose();
                _stop.Dispose(); throw;
            }
        }
        public async ValueTask DisposeAsync()
        {
            Task? cancel; lock (_gate) { _closed = true; cancel = _cancel; }
            foreach (var registration in _signals) registration.Dispose();
            try { if (cancel is not null) await cancel.ConfigureAwait(false); }
            finally { _stop.Dispose(); }
        }
    }
    private static async Task StopOnFatalAsync(ApplicationRuntime runtime, IHostApplicationLifetime lifetime, CancellationToken token)
    {
        try
        {
            var failure = await runtime.FatalFailure.WaitAsync(token).ConfigureAwait(false);
            runtime.Logs.Record("Application", "Owned runtime lifetime failed (" + failure.GetType().Name + ").");
            lifetime.StopApplication();
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested) { }
    }
}

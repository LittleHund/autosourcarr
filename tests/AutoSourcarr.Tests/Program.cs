using AutoSourcarr.Tests;

if (args.Length == 3 && args[0] == "--private-document-probe") return PrivateDocumentTests.Probe(args[1], args[2]);
if (args.Length == 2 && args[0] == "--instance-lock-probe") return ApplicationRuntimeTests.LockProbe(args[1]);
if (args.Length == 2 && args[0] == "--raster-scratch-probe") return RasterScratchTests.Probe(args[1]);
// Phase 11 browser tests: serve the Web UI from the controlled runtime (tests/e2e).
if (args.Length >= 4 && args[0] == "--serve-ui") return AutoSourcarr.Tests.Api.UiTestHost.Run(args[1..]);
if (args.Length == 2 && args[0] == "--write-openapi") return ApiV1Tests.WriteOpenApi(args[1]);
if (args.Length == 2 && args[0] == "--write-settings-docs") return ApiV1Tests.WriteSettingsDocs(args[1]);
if (args.Length == 2 && args[0] == "--raster-scratch-reject-probe") return RasterScratchTests.RejectProbe(args[1]);
// Phase 8 matching tools: score labelled title pairs (8A) and run a duplicate test set through the automatic gate (8C).
if (args is ["--score-pairs", var pairFile]) return AutoSourcarr.Tests.Matching.PairScoringTool.Run(pairFile, Console.Out);
if (args.Length == 2 && args[0] == "--duplicate-test-set") return AutoSourcarr.Tests.Matching.DuplicateTestSet.Run(args[1], Console.Out);
// Phase 13 PIPE-8 / PERF-2: large-library page load and job queue under load (--gate fails over budget).
if (args.Length >= 1 && args[0] == "--benchmark") return AutoSourcarr.Tests.Benchmarks.PerformanceBenchmark.Run(args[1..], Console.Out);

var filters = new List<string>();
for (var index = 0; index < args.Length; index += 2)
{
    if (args[index] != "--filter" || index + 1 >= args.Length || string.IsNullOrWhiteSpace(args[index + 1]))
    {
        Console.Error.WriteLine("Usage: AutoSourcarr.Tests [--filter name-fragment] ...");
        return 2;
    }
    filters.Add(args[index + 1]);
}

var suite = new TestSuite();
ConfigurationTests.Register(suite);
ConfigurationRecoveryTests.Register(suite);
StorageTests.Register(suite);
AutoSourcarr.Tests.Jobs.JobQueueTests.Register(suite);
AutoSourcarr.Tests.Jobs.EventStreamTests.Register(suite);
AutoSourcarr.Tests.Jobs.DueSchedulerTests.Register(suite);
AutoSourcarr.Tests.Jobs.JobResourceTests.Register(suite);
AutoSourcarr.Tests.Jobs.LiveEventsHttpTests.Register(suite);
AutoSourcarr.Tests.Sources.SourceHostIntegrationTests.Register(suite);
AutoSourcarr.Tests.Sources.SourceBrowserPreferencesTests.Register(suite);
AutoSourcarr.Tests.Sources.SourceHostSandboxTests.Register(suite);
AutoSourcarr.Tests.Updates.ReleaseUpdatesTests.Register(suite);
SourceEngineControllerTests.Register(suite);
AutoSourcarr.Tests.Api.SourceRuntimeApiTests.Register(suite);
AutoSourcarr.Tests.Api.AccessControlTests.Register(suite);
AutoSourcarr.Tests.Repair.ApkInspectionTests.Register(suite);
AutoSourcarr.Tests.Repair.DomainMigrationTests.Register(suite);
AutoSourcarr.Tests.EgressProxyTests.Register(suite);
AutoSourcarr.Tests.Repair.AutoRepairWatcherTests.Register(suite);
AutoSourcarr.Tests.Api.RepairV1EndpointsTests.Register(suite);
AutoSourcarr.Tests.ExtensionIndexTests.Register(suite);
AutoSourcarr.Tests.SourceOrphanTests.Register(suite);
AutoSourcarr.Tests.Sources.HostRawInstalledSourcesTests.Register(suite);
AutoSourcarr.Tests.Sources.SuwayomiLibraryTests.Register(suite);
AutoSourcarr.Tests.Connections.ConnectionStoreTests.Register(suite);
AutoSourcarr.Tests.Connections.ConnectionsV1EndpointsTests.Register(suite);
AutoSourcarr.Tests.Connections.IntegrationConnectionTests.Register(suite);
AutoSourcarr.Tests.Connections.MetadataProviderTests.Register(suite);
AutoSourcarr.Tests.Connections.ProviderSearchNamesTests.Register(suite);
AutoSourcarr.Tests.Connections.SuwayomiChangeFeedTests.Register(suite);
AutoSourcarr.Tests.Connections.SolverConnectionTests.Register(suite);
AutoSourcarr.Tests.Notifications.NotificationHubTests.Register(suite);
AutoSourcarr.Tests.Notifications.NotificationChannelTests.Register(suite);
AutoSourcarr.Tests.Notifications.WebPushTests.Register(suite);
AutoSourcarr.Tests.Notifications.PushAccessTests.Register(suite);
AutoSourcarr.Tests.Notifications.PushIdentityTests.Register(suite);
AutoSourcarr.Tests.Notifications.ProfileTableTests.Register(suite);
AutoSourcarr.Tests.Sources.SourceHostWebViewIntegrationTests.Register(suite);
SchemaStampTests.Register(suite);
DatabaseBlobTests.Register(suite);
RepairIsolationTests.Register(suite);
AutoSourcarr.Tests.Repair.RepairIsolationRuntimeTests.Register(suite);
OwnershipTests.Register(suite);
MatchingTests.Register(suite);
PrivacyTests.Register(suite);
SourceClientTests.Register(suite);
UpstreamResponseTests.Register(suite);
SourceOperationTests.Register(suite);
SourceAttentionTests.Register(suite);
SettingsRepositoryTests.Register(suite);
TaskRegistryTests.Register(suite);
ImageHealthTests.Register(suite);
TaskCoordinationTests.Register(suite);
HealthCoordinationTests.Register(suite);
HttpApiTests.Register(suite);
CrossSiteWriteTests.Register(suite);
ApplicationRuntimeTests.Register(suite);
CatalogueHostTests.Register(suite);
NativeMediaLifecycleTests.Register(suite);
NativeMetadataHydrationTests.Register(suite);
DiagnosticTests.Register(suite);
SupportLogTests.Register(suite);
RepairTaskTests.Register(suite);
CanonicalJsonTests.Register(suite);
PrivateDocumentTests.Register(suite);
RepairHistoryTests.Register(suite);
RawArchiveTests.Register(suite);
RawStoreTests.Register(suite);
SourceOriginTests.Register(suite);
RawAcquisitionTests.Register(suite);
RawServiceTests.Register(suite);
RawApiTests.Register(suite);
SourceManifestTests.Register(suite);
ReaderServingTests.Register(suite);
CatalogueSharingTests.Register(suite);
CatalogueNativeFactTests.Register(suite);
LauncherProofTests.Register(suite);
WebsiteResearchTests.Register(suite);
RasterScratchTests.Register(suite);
GalleryPolicyTests.Register(suite);
SourceInventoryTests.Register(suite);
HardwareVmTests.Register(suite);
CatalogueQueryTests.Register(suite);
DisplayMetadataTests.Register(suite);
CatalogueMetadataTests.Register(suite);
SourceConfigurationTests.Register(suite);
SourceControlTests.Register(suite);
CatalogueStructureTests.Register(suite);
CatalogueChapterTests.Register(suite);
GuestArtifactTransferTests.Register(suite);
GuestServerTests.Register(suite);
CoverCacheTests.Register(suite);
CoverEndpointTests.Register(suite);
SourceRepositoryTests.Register(suite);
SourceRuntimeContractTests.Register(suite);
EngineCompatibilityApiTests.Register(suite);
RepairArtifactFileTests.Register(suite);
StartupIdentityTests.Register(suite);
ConfigStoreTests.Register(suite);
SettingsSchemaTests.Register(suite);
DataLayerTests.Register(suite);
ApiV1Tests.Register(suite);
StartupConfigurationTests.Register(suite);
StartupIdentityOracleTests.Register(suite);
SourceRepositoryApiTests.Register(suite);
SourceTransportEpochTests.Register(suite);
NativeTagStoreTests.Register(suite);
NativeRecordStoreTests.Register(suite);
ReaderCatalogueReadTests.Register(suite);
// Phase 8 "Matching".
AutoSourcarr.Tests.Matching.MatchScorerTests.Register(suite);
AutoSourcarr.Tests.Matching.CatalogueTitlesTests.Register(suite);
AutoSourcarr.Tests.Matching.EntryIngestTests.Register(suite);
AutoSourcarr.Tests.Matching.DecisionLogTests.Register(suite);
AutoSourcarr.Tests.Matching.ManualDecisionsTests.Register(suite);
AutoSourcarr.Tests.Matching.ManualDecisionsMigrationTests.Register(suite);
AutoSourcarr.Tests.Matching.CatalogueMaintenanceTests.Register(suite);
AutoSourcarr.Tests.Matching.CatalogueResetTests.Register(suite);
AutoSourcarr.Tests.Matching.DuplicateTests.Register(suite);
AutoSourcarr.Tests.Matching.MixedEntriesTests.Register(suite);
TagSynonymsTests.Register(suite);
AutoSourcarr.Tests.Matching.ReviewWorkbenchTests.Register(suite);
AutoSourcarr.Tests.Matching.MatchingWiringTests.Register(suite);
AutoSourcarr.Tests.Matching.MatchProfileFileTests.Register(suite); // 0.6.1 (MAT-7)
// Phase 9 "Imports, metadata, sharing" (sharing registers through CatalogueSharingTests).
AutoSourcarr.Tests.Imports.ImportsTests.Register(suite);
AutoSourcarr.Tests.Catalogue.Metadata.MetadataChooserTests.Register(suite);
AutoSourcarr.Tests.Catalogue.Metadata.MetadataIdentityTests.Register(suite);
AutoSourcarr.Tests.Sources.Discovery.CatalogueDiscoveryTests.Register(suite);
AutoSourcarr.Tests.Sources.Discovery.ContinuousCatalogueCrawlerTests.Register(suite);
AutoSourcarr.Tests.Matching.Phase9WiringTests.Register(suite);
// Phase 10 "Chapters and reader".
AutoSourcarr.Tests.Catalogue.Chapters.ChapterNumberingTests.Register(suite);
AutoSourcarr.Tests.Catalogue.Serving.ServingTests.Register(suite);
AutoSourcarr.Tests.Catalogue.Browse.ReaderBrowseTests.Register(suite);
AutoSourcarr.Tests.Catalogue.Chapters.ChapterAccessTests.Register(suite);
AutoSourcarr.Tests.Library.LibraryDownloadsTests.Register(suite);
AutoSourcarr.Tests.Imaging.ThumbnailFingerprintTests.Register(suite);
AutoSourcarr.Tests.Translation.TranslationTests.Register(suite);
AutoSourcarr.Tests.Catalogue.Tags.TagCatalogueTests.Register(suite);
AutoSourcarr.Tests.Catalogue.Hydration.HydrationTests.Register(suite);
AutoSourcarr.Tests.ReaderExtension.ReaderExtensionTests.Register(suite);
AutoSourcarr.Tests.ReaderExtension.ReaderConnectPagesTests.Register(suite);
AutoSourcarr.Tests.ReaderExtension.ReaderExtensionSourceHostTests.Register(suite);
AutoSourcarr.Tests.Matching.Phase10WiringTests.Register(suite);
Phase11WiringTests.Register(suite);
// Phase 12 "Backup and rollback" (SET-3, SET-4, SET-6, SET-8, SET-9).
AutoSourcarr.Tests.Backup.BackupTests.Register(suite);
// 0.6.1 scheduled backups and retention (SET-10).
AutoSourcarr.Tests.Backup.BackupScheduleTests.Register(suite);
AutoSourcarr.Tests.Backup.RecoveryCodeTests.Register(suite); // 0.6.1 (SET-12)
SourceResultTrackerTests.Register(suite);
PageFirstTests.Register(suite);
LiveTopicTests.Register(suite);
AutoSourcarr.Tests.Cutover.CutoverTests.Register(suite);
return suite.Run(filters);

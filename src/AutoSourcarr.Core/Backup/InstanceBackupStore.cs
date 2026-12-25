using System.Globalization;
using System.IO.Compression;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using AutoSourcarr.Core.Compatibility;
using AutoSourcarr.Core.Persistence;
using AutoSourcarr.Core.Settings;
using Microsoft.Data.Sqlite;

namespace AutoSourcarr.Core.Backup;

/// <summary>One saved backup as the list shows it (no paths, no secrets).</summary>
public sealed record BackupSummary(string Id, string CreatedAt, string AppVersion, string Kind, string? Reason, long Bytes, bool Protected,
    int Files, long Entries, long Chapters, bool ShareExport, int FormatVersion, long CatalogMigration = 0, long OriginsMigration = 0, string? SecretsSet = null)
{
    /// <summary>0.6.1 (SET-12): the file carries a secrets part; <see cref="SecretsSet"/> names the set of recovery codes that opens it.</summary>
    public bool Secrets => SecretsSet is { Length: > 0 };

    /// <summary>The databases are at this build's schema: restoring needs no migration.</summary>
    public bool SchemaMatchesBuild => CatalogMigration == SchemaMigrator.LatestMigration(DatabaseFile.Catalog)
        && OriginsMigration == SchemaMigrator.LatestMigration(DatabaseFile.Origins);

    public JsonObject ToJson() => new()
    {
        ["id"] = Id, ["created_at"] = CreatedAt, ["app_version"] = AppVersion, ["kind"] = Kind, ["reason"] = Reason, ["bytes"] = Bytes,
        ["protected"] = Protected, ["files"] = Files, ["entries"] = Entries, ["chapters"] = Chapters, ["share_export"] = ShareExport,
        ["format_version"] = FormatVersion, ["catalog_migration"] = CatalogMigration, ["origins_migration"] = OriginsMigration,
        ["schema_matches_build"] = SchemaMatchesBuild, ["secrets"] = Secrets, ["secrets_set"] = SecretsSet,
    };

    public static BackupSummary? FromJson(JsonObject? row)
    {
        if (row is null) return null;
        try
        {
            return new(row["id"]!.GetValue<string>(), row["created_at"]!.GetValue<string>(), row["app_version"]?.GetValue<string>() ?? "",
                row["kind"]?.GetValue<string>() ?? "manual", row["reason"]?.GetValue<string>(), row["bytes"]?.GetValue<long>() ?? 0,
                row["protected"]?.GetValue<bool>() ?? false, row["files"]?.GetValue<int>() ?? 0, row["entries"]?.GetValue<long>() ?? 0,
                row["chapters"]?.GetValue<long>() ?? 0, row["share_export"]?.GetValue<bool>() ?? false, row["format_version"]?.GetValue<int>() ?? 0,
                row["catalog_migration"]?.GetValue<long>() ?? 0, row["origins_migration"]?.GetValue<long>() ?? 0, row["secrets_set"]?.GetValue<string>());
        }
        catch (Exception error) when (error is InvalidOperationException or FormatException or NullReferenceException) { return null; }
    }
}

/// <summary>
/// SET-8 instance backup and restore (port of 0.4.x instance_backup.py, format 3). One file, a zip:
/// <code>
/// manifest.json                    format, app and schema versions, PIPE-4 compatibility list, created_at, contents with sha256
/// settings/config.json             config.json without any secret (each left-out field is listed under not_included)
/// profiles/profiles.json           matching presets/policies, serving profiles/policies, gallery policies, source choices
/// databases/catalog.sqlite         consistent online snapshot (both files taken in one drained storage lease)
/// databases/chapter-origins.sqlite
/// catalogue/share-0001.json …      the phase 9 portable catalogue share export (for sharing; restore uses the databases)
/// </code>
/// Optionally password protected (<see cref="BackupCrypto"/>, container ASCBK4). Files stream through disk; nothing holds
/// a whole backup in memory. config.key, cookies, signing keys, source-host data, downloads, covers and logs are never
/// included. Accounts, keys and the secret fields of config.json are left out too, unless this instance has recovery
/// codes (0.6.1, SET-12): then they follow the file as an encrypted secrets part (<see cref="BackupSecrets"/>, format 4)
/// that any one of the eight codes opens. Without codes a backup is exactly the format 3 file of 0.5.0.
/// <para>A restore is previewed (what changes, version check, preview token over the staged manifest, config.json and
/// the saved manual decisions), then armed. It is applied at the next start, before any database is opened (the 0.4.5
/// design): a pre-restore backup, then <see cref="DatabaseSwap"/> replaces both databases and config.json with a journal,
/// so a crash mid-swap is undone on the following start. Older schemas are migrated afterwards by the update check.</para>
/// </summary>
public sealed partial class InstanceBackupStore
{
    public const string FormatName = "autosourcarr-instance-backup";
    /// <summary>The newest format this build reads; a backup with a secrets part is written as this one.</summary>
    public const int FormatVersion = 4;
    /// <summary>What a backup without a secrets part is written as (unchanged since 0.5.0, so 0.5.x and 0.6.0 read it).</summary>
    public const int PlainFormatVersion = 3;
    public const int MinReaderVersion = 3;
    /// <summary>Wrong recovery codes one restore preview takes before it has to be opened again.</summary>
    public const int SecretAttempts = 5;
    /// <summary>Largest total a staged backup may declare (its decoded files); free space is checked as well.</summary>
    public const long MaxDeclaredBytes = 64L << 30;
    /// <summary>Largest upload the restore preview accepts.</summary>
    public const long MaxUploadBytes = 64L << 30;
    public const int ManualLimit = 10;
    public const int AutomaticKeep = 3;
    public const string Extension = ".ascbackup";
    public const string PendingFile = "restore-pending.json";
    public const string ResultFile = "restore-result.json";
    private const long FreeSpaceMargin = 256L << 20;
    private const int MaxSharePages = 400;

    /// <summary>Profile tables exported to profiles/profiles.json (SET-8 "profiles"; they are inside catalog.sqlite too).</summary>
    public static readonly string[] ProfileTables =
        ["matching_presets", "matching_policies", "serving_profiles", "serving_upgrade_policies", "gallery_policies", "source_config", "source_groups"];

    /// <summary>What a backup never contains, besides the secret fields it names one by one.</summary>
    public static readonly string[] AlwaysExcluded =
    [
        "config.key (the key that encrypts secrets in config.json)", "accounts and password hashes", "admin token, reader API keys and script keys",
        "cookies and source-host data", "signing keys", "downloaded chapters (library folder)", "cover cache", "logs and diagnostics",
    ];

    /// <summary>0.6.1 (SET-12): the two items of <see cref="AlwaysExcluded"/> that a backup with a secrets part carries, encrypted.</summary>
    private static readonly string[] InSecretsPart = ["accounts and password hashes", "admin token, reader API keys and script keys"];

    /// <summary>What a backup made now leaves out: everything in <see cref="AlwaysExcluded"/>, less what the secrets part carries when codes exist.</summary>
    public IReadOnlyList<string> Excluded(bool withSecrets) => withSecrets ? AlwaysExcluded.Except(InSecretsPart).ToArray() : AlwaysExcluded;

    private static readonly string[] KeyTables =
        ["entries", "source_matches", "manual_match_groups", "manual_match_bindings", "manual_separate_records", "preferred_title_overrides",
         "duplicate_reviews", "import_runs", "matching_presets", "serving_profiles", "virtual_chapters", "chapter_candidates", "origin_history"];

    /// <summary>The saved decisions a preview token covers (hard rule 1): a change after the preview invalidates it.</summary>
    private static readonly (string Table, string Filter)[] DecisionTables =
    [
        ("manual_match_groups", ""), ("manual_match_bindings", ""), ("manual_separate_records", ""), ("preferred_title_overrides", ""),
        ("manual_title_scopes", ""), ("duplicate_reviews", ""), ("import_match_rejections", ""), ("mixed_entry_reviews", ""),
        ("source_matches", " WHERE match_type='manual' OR locked=1"), ("import_manual_autoresolve", ""), ("catalogue_decisions", ""),
    ];

    /// <summary>Chapter provenance decisions in chapter-origins.sqlite that a preview token covers too.</summary>
    private static readonly (string Table, string Filter)[] OriginDecisionTables =
        [("chapter_candidate_rejections", ""), ("served_origin", ""), ("origin_history", "")];

    private readonly object _gate = new();
    private readonly SqliteDatabase _database;
    private readonly TimeProvider _clock;

    public InstanceBackupStore(string dataDirectory, string configurationRoot, SqliteDatabase database, string appVersion, TimeProvider? clock = null)
    {
        Root = Path.Combine(Path.GetFullPath(dataDirectory), "instance-backups");
        ConfigurationRoot = Path.GetFullPath(configurationRoot);
        _database = database; AppVersion = appVersion; _clock = clock ?? TimeProvider.System;
        Directory.CreateDirectory(Root);
        Codes = new RecoveryCodes(ConfigurationRoot, _clock);
        // 0.6.1 (SET-12): new codes wrap the kept backups again; a pass that was interrupted (or found the store busy) is
        // taken up at the next start and after the next backup.
        Codes.Replaced += () => RewrapKept();
        if (!OperatingSystem.IsWindows()) File.SetUnixFileMode(Root, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
        // 0.5.3: a backup interrupted by a kill leaves its work folder; nothing runs yet at construction, so every one is stale.
        foreach (var stale in Directory.EnumerateDirectories(Root, ".work-*")) TryDeleteDirectory(stale);
        // 0.6.0: up to 0.5.x an encrypted backup wrote its partial file here, and a kill or a full disk left it (never listed).
        foreach (var orphan in Directory.EnumerateFiles(Root, "*" + Extension + ".pending")) TryDelete(orphan);
        RewrapKept();
    }

    /// <summary>
    /// 0.6.0: the database paths for this start. An interrupted database swap has the live files set aside under other
    /// names, so with a separate DATABASE_DIR the strict "is missing catalog.sqlite" check would end every start before
    /// the journal is replayed. The swap is recovered first (the caller holds the instance locks); while one is still
    /// unfinished the strict check is skipped and the update check starts the safe mode. Nothing is created here.
    /// </summary>
    public static (DatabasePaths Paths, string? Recovered) ResolvePaths(AutoSourcarrSettings settings, string dataDirectory, string configurationRoot)
    {
        var located = DatabasePaths.Locate(settings);
        var root = Path.Combine(Path.GetFullPath(dataDirectory), "instance-backups");
        configurationRoot = Path.GetFullPath(configurationRoot);
        string? recovered = null;
        // A journal that cannot be replayed is reported by ApplyAtStart, which tries it again.
        try { recovered = DatabaseSwap.Recover(root, located, configurationRoot); }
        catch (Exception error) when (CrashPoints.Handled(error)) { _ = error; }
        return (DatabaseSwap.Pending(root, located, configurationRoot) ? located : DatabasePaths.Resolve(settings), recovered);
    }

    public string Root { get; }
    public string ConfigurationRoot { get; }
    public string AppVersion { get; }
    /// <summary>0.6.1 (SET-12): this instance's backup recovery codes.</summary>
    public RecoveryCodes Codes { get; }
    public SqliteDatabase Database => _database;
    /// <summary>Removes secrets and absolute paths from error texts kept in markers and notices (the runtime sets SupportPrivacy.Text).</summary>
    public Func<string?, string> Scrub { get; set; } = text => text ?? "";
    public string Staged => Path.Combine(Root, "staged");
    private string Now() => _clock.GetUtcNow().UtcDateTime.ToString("O", CultureInfo.InvariantCulture);

    [GeneratedRegex("^[0-9a-f]{32}$", RegexOptions.CultureInvariant)]
    private static partial Regex IdPattern();

    [GeneratedRegex(@"^(?:manifest\.json|settings/config\.json|profiles/profiles\.json|databases/(?:catalog|chapter-origins)\.sqlite|catalogue/share-[0-9]{4}\.json)$", RegexOptions.CultureInvariant)]
    private static partial Regex EntryPattern();

    public static bool ValidId(string? id) => id is not null && IdPattern().IsMatch(id);

    // ---- list / file / delete ---------------------------------------------------------------------------------

    public IReadOnlyList<BackupSummary> List()
    {
        var rows = new List<BackupSummary>();
        foreach (var file in Directory.EnumerateFiles(Root, "*.json"))
        {
            var id = Path.GetFileNameWithoutExtension(file);
            if (!ValidId(id) || !File.Exists(Path.Combine(Root, id + Extension))) continue;
            try { if (BackupSummary.FromJson(JsonNode.Parse(File.ReadAllText(file)) as JsonObject) is { } row && row.Id == id) rows.Add(row); }
            catch (Exception error) when (error is JsonException or IOException) { _ = error; }
        }
        return rows.OrderByDescending(row => row.CreatedAt, StringComparer.Ordinal).ToList();
    }

    public BackupSummary? Find(string id) => ValidId(id) ? List().FirstOrDefault(row => row.Id == id) : null;

    /// <summary>The backup file for a download; <see cref="KeyNotFoundException"/> when there is none.</summary>
    public string FilePath(string id)
    {
        if (!ValidId(id)) throw new KeyNotFoundException("No backup with this id.");
        var path = Path.Combine(Root, id + Extension);
        var info = new FileInfo(path);
        if (!info.Exists || info.LinkTarget is not null) throw new KeyNotFoundException("No backup with this id.");
        return path;
    }

    public void Delete(string id)
    {
        lock (_gate)
        {
            var path = FilePath(id);
            if (PendingRestore()?["backup_id"]?.GetValue<string>() == id)
                throw new BackupRefusedException("This backup is armed for a restore; cancel the restore first.", 409);
            File.Delete(path);
            File.Delete(Path.Combine(Root, id + ".json"));
            TryDelete(Path.Combine(Root, id + RewrapExtension));
        }
    }

    // ---- create ---------------------------------------------------------------------------------------------

    /// <summary>
    /// Takes a backup. <paramref name="kind"/> is manual, automatic (before an update/migration, SET-9), pre-restore or
    /// scheduled (0.6.1, SET-10: taken by <see cref="BackupSchedule"/>, which alone prunes that kind).
    /// The share export runs first (it records portable ids); then both databases are snapshotted in one drained lease.
    /// Everything streams through files in a work folder; a full disk answers 507 and leaves nothing behind.
    /// </summary>
    /// <param name="cancellationToken">0.5.3: a manual backup can be cancelled (and is, when the app stops); it is checked
    /// between export pages and before the databases are copied, so nothing half-written is kept.</param>
    public BackupSummary Create(string kind, string? reason = null, string? passphrase = null, Func<long, JsonObject>? sharePage = null,
        TimeSpan? drain = null, Action<string>? report = null, CancellationToken cancellationToken = default)
    {
        if (!Kinds.Contains(kind, StringComparer.Ordinal)) throw new ArgumentException("Unknown backup kind.", nameof(kind));
        if (passphrase is not null) BackupCrypto.CheckPassphrase(passphrase);
        lock (_gate)
        {
            if (kind == "manual" && List().Count(row => row.Kind == "manual") >= ManualLimit)
                throw new BackupRefusedException($"{ManualLimit} manual backups are kept. Download and delete an old one before creating another.", 409);
            var id = Convert.ToHexStringLower(RandomNumberGenerator.GetBytes(16));
            var work = Path.Combine(Root, ".work-" + id);
            Directory.CreateDirectory(work);
            Volatile.Write(ref _creating, 1);
            try { return CreateIn(work, id, kind, reason, passphrase, sharePage, drain, report, cancellationToken); }
            catch (IOException error) when (error is not FileNotFoundException and not DirectoryNotFoundException)
            { throw new BackupRefusedException("The backup could not be written (" + error.Message + "). Check the free space of the data folder.", 507, error); }
            finally { TryDeleteDirectory(work); Volatile.Write(ref _creating, 0); }
        }
    }

    /// <summary>0.6.1: every kind a backup can have, in the order the UI lists them.</summary>
    public static readonly string[] Kinds = ["manual", ScheduledKind, "automatic", "pre-restore"];
    public const string ScheduledKind = "scheduled";

    private int _creating;

    /// <summary>0.5.3: a backup is being written; the store is busy until it ends (cancel it in Tasks to free it).</summary>
    public bool Creating => Volatile.Read(ref _creating) == 1;

    private BackupSummary CreateIn(string work, string id, string kind, string? reason, string? passphrase, Func<long, JsonObject>? sharePage,
        TimeSpan? drain, Action<string>? report, CancellationToken cancellationToken)
    {
        var contents = new List<(string Entry, string File)>();
        var notes = new List<string>();
        var share = 0;
        if (sharePage is not null)
        {
            report?.Invoke("Exporting the portable catalogue");
            long after = 0; var complete = false;
            while (share < MaxSharePages)
            {
                cancellationToken.ThrowIfCancellationRequested();
                var page = sharePage(after);
                share++;
                report?.Invoke("Exporting the portable catalogue: page " + share.ToString(CultureInfo.InvariantCulture));
                var name = "share-" + share.ToString("D4", CultureInfo.InvariantCulture) + ".json";
                var file = Path.Combine(work, name);
                // A page without its catalogue is not an empty catalogue: the export is incomplete and says so.
                if (page["catalogue"] is not JsonObject catalogue) throw new InvalidDataException("The portable catalogue export page " + share.ToString(CultureInfo.InvariantCulture) + " has no catalogue; the backup was not made.");
                File.WriteAllText(file, catalogue.ToJsonString(), Encoding.UTF8);
                contents.Add(("catalogue/" + name, file));
                if (page["next_cursor"] is JsonValue next && next.TryGetValue<long>(out var cursor) && cursor > after) after = cursor;
                else { complete = true; break; }
            }
            if (!complete)
                notes.Add("The portable catalogue share export stopped after " + MaxSharePages.ToString(CultureInfo.InvariantCulture)
                    + " pages and is incomplete in this " + kind + " backup; the databases are complete.");
        }
        else notes.Add("The portable catalogue share export is not included in this " + kind + " backup; the databases are.");

        cancellationToken.ThrowIfCancellationRequested();
        report?.Invoke("Copying both databases");
        var facts = new Dictionary<string, DatabaseFacts>(StringComparer.Ordinal);
        _database.Quiescent(paths =>
        {
            foreach (var item in BackupDatabases.Files)
            {
                var source = BackupDatabases.PathOf(paths, item.File);
                if (!File.Exists(source)) continue; // backed up with what exists (a fresh instance has no chapter origins yet)
                BackupDatabases.Snapshot(source, Path.Combine(work, item.Name));
            }
            return 0;
        }, drain ?? TimeSpan.FromSeconds(120));
        if (!File.Exists(Path.Combine(work, "catalog.sqlite")))
            throw new BackupRefusedException("catalog.sqlite does not exist; there is nothing to back up.", 409);
        foreach (var item in BackupDatabases.Files)
        {
            var copy = Path.Combine(work, item.Name);
            if (!File.Exists(copy)) { notes.Add(item.Name + " did not exist yet; it is not in this backup (a restore removes it)."); continue; }
            if (item.File == DatabaseFile.Catalog) BackupDatabases.ScrubSecrets(copy);
            var fact = BackupDatabases.Facts(copy);
            if (!fact.Intact) throw new BackupRefusedException(item.Name + " failed SQLite's integrity check; no backup was written.", 409);
            facts[item.Name] = fact;
            contents.Add((item.Entry, copy));
        }

        var profiles = Path.Combine(work, "profiles.json");
        File.WriteAllText(profiles, new JsonObject
        {
            ["format"] = "autosourcarr-profiles", ["profile_format"] = CompatibilityList.Current.ProfileFormat,
            ["tables"] = BackupDatabases.TableRows(Path.Combine(work, "catalog.sqlite"), ProfileTables),
        }.ToJsonString(), Encoding.UTF8);
        contents.Add(("profiles/profiles.json", profiles));

        var notIncluded = new List<string>();
        ConfigDocument? config;
        lock (SettingsEditor.Gate(ConfigurationRoot)) config = new ConfigStore(ConfigurationRoot).ReadDocument();
        if (config is not null)
        {
            var clean = BackupSettings.Sanitize(config);
            notIncluded.AddRange(clean.NotIncluded);
            var file = Path.Combine(work, "config.json");
            File.WriteAllBytes(file, BackupSettings.Serialize(clean.Document));
            contents.Add(("settings/config.json", file));
        }
        else notes.Add("This instance has no config.json yet; no settings are included.");

        // 0.6.1 (SET-12): with recovery codes every backup (manual, scheduled, automatic, pre-restore) carries the secrets
        // part. It is built before the manifest names it and appended after the file is complete; the document only
        // ever exists in memory.
        var codeSet = Codes.Current();
        byte[]? secretDocument = null;
        if (codeSet is not null) secretDocument = BackupSecrets.Collect(ConfigurationRoot, Codes, notes);
        else notes.Add(Codes.Available ? "The recovery codes of this instance cannot be read with its config.key: accounts, keys and secret settings are not in this backup."
            : "This instance has no recovery codes: accounts, keys and secret settings are not in this backup (Settings > Backup & restore > Recovery codes).");
        var formatVersion = codeSet is null ? PlainFormatVersion : FormatVersion;

        var manifest = new JsonObject
        {
            ["format"] = FormatName, ["format_version"] = formatVersion, ["min_reader_version"] = MinReaderVersion,
            ["app_version"] = AppVersion, ["created_at"] = Now(), ["kind"] = kind, ["reason"] = reason,
            ["compatibility"] = CompatibilityList.Current.ToJson(),
            ["schema"] = new JsonObject { ["catalog"] = facts["catalog.sqlite"].ToJson(), ["origins"] = facts.GetValueOrDefault("chapter-origins.sqlite")?.ToJson() },
            ["contents"] = new JsonArray(contents.OrderBy(item => item.Entry, StringComparer.Ordinal).Select(item => (JsonNode?)new JsonObject
            {
                ["path"] = item.Entry, ["sha256"] = Sha256File(item.File), ["bytes"] = new FileInfo(item.File).Length,
            }).ToArray()),
            ["not_included"] = Names(notIncluded),
            ["always_excluded"] = Names(codeSet is null ? AlwaysExcluded : AlwaysExcluded.Except(InSecretsPart)),
            ["notes"] = Names(notes),
        };
        // Names what the encrypted part holds and which set of codes opens it; no code, no key and no value.
        if (codeSet is not null)
            manifest["secrets"] = new JsonObject
            {
                ["format"] = BackupSecrets.FormatName, ["version"] = BackupSecrets.Version, ["codes"] = codeSet.Id, ["contains"] = Names(BackupSecrets.Contains),
                ["note"] = "Encrypted and stored after this archive; any one of this instance's eight recovery codes opens it. Without a code a restore leaves these out.",
            };
        var manifestBytes = Encoding.UTF8.GetBytes(manifest.ToJsonString(new JsonSerializerOptions { WriteIndented = true }));

        report?.Invoke("Writing the backup file");
        var archive = Path.Combine(work, "backup.zip");
        using (var stream = new FileStream(archive, FileMode.CreateNew, FileAccess.Write, FileShare.None))
        using (var zip = new ZipArchive(stream, ZipArchiveMode.Create))
        {
            using (var output = zip.CreateEntry("manifest.json", CompressionLevel.Optimal).Open())
                output.Write(manifestBytes);
            foreach (var (name, file) in contents.OrderBy(item => item.Entry, StringComparer.Ordinal))
                zip.CreateEntryFromFile(file, name, CompressionLevel.Fastest);
        }
        var target = Path.Combine(Root, id + Extension);
        // 0.6.0: the partial file is written inside the work folder (removed after a failure and at the next start), not
        // next to the backups where a kill or a full disk left it for good.
        var pending = Path.Combine(work, "backup.pending");
        if (passphrase is not null)
        {
            using (var input = File.OpenRead(archive))
            using (var output = new FileStream(pending, FileMode.Create, FileAccess.Write, FileShare.None))
            {
                BackupCrypto.Encrypt(input, output, passphrase);
                output.Flush(flushToDisk: true);
            }
        }
        else
        {
            using (var stream = new FileStream(archive, FileMode.Open, FileAccess.ReadWrite, FileShare.None)) stream.Flush(flushToDisk: true);
            File.Move(archive, pending);
        }
        if (codeSet is not null)
        {
            BackupSecrets.Write(pending, new FileInfo(pending).Length, BackupSecrets.Seal(secretDocument!, codeSet,
                Convert.ToHexStringLower(SHA256.HashData(manifestBytes)), manifest["created_at"]!.GetValue<string>()));
            System.Security.Cryptography.CryptographicOperations.ZeroMemory(secretDocument);
        }
        File.Move(pending, target, overwrite: true);
        Private(target);
        var summary = new BackupSummary(id, manifest["created_at"]!.GetValue<string>(), AppVersion, kind, reason, new FileInfo(target).Length, passphrase is not null,
            contents.Count, facts["catalog.sqlite"].Rows.GetValueOrDefault("entries"), facts.GetValueOrDefault("chapter-origins.sqlite")?.Rows.GetValueOrDefault("virtual_chapters") ?? 0,
            share > 0, formatVersion, facts["catalog.sqlite"].Migration, facts.GetValueOrDefault("chapter-origins.sqlite")?.Migration ?? SchemaMigrator.LatestMigration(DatabaseFile.Origins),
            codeSet?.Id);
        WriteAtomic(Path.Combine(Root, id + ".json"), Encoding.UTF8.GetBytes(summary.ToJson().ToJsonString()));
        Prune(kind);
        // Codes replaced while this backup was being written (it was sealed for the set read above): wrap it now.
        RewrapKept();
        return summary;
    }

    /// <summary>Automatic and pre-restore backups keep the newest <see cref="AutomaticKeep"/> of their kind.</summary>
    private void Prune(string kind)
    {
        // 0.6.1: scheduled backups have their own retention (BackupSchedule, SET-10); the keep-3 rule never touches them.
        if (kind is "manual" or ScheduledKind) return;
        var marker = UpgradeGuard.Marker(this);
        var named = new HashSet<string?>(StringComparer.Ordinal)
        {
            UpgradeGuard.Text(PendingRestore(), "backup_id"), UpgradeGuard.Text(marker, "backup_id"), UpgradeGuard.Text(marker, "retry_backup_id"),
            UpgradeGuard.Text(UpgradeGuard.ReadState(this)["update"] as JsonObject, "backup_id"),
        };
        // The newest AutomaticKeep stay, plus every backup a marker (the clean state before a failed update), the update
        // notice or an armed restore names.
        foreach (var old in List().Where(row => row.Kind == kind).Skip(AutomaticKeep).Where(row => !named.Contains(row.Id)))
        {
            TryDelete(Path.Combine(Root, old.Id + Extension));
            TryDelete(Path.Combine(Root, old.Id + ".json"));
            TryDelete(Path.Combine(Root, old.Id + RewrapExtension));
        }
    }

    // ---- read / stage / preview -------------------------------------------------------------------------------

    private static string CatalogueFormatMessage(string version) => Catalogue.Sharing.CatalogueFormat.MismatchMessage(version) + ".";

    /// <summary>A fresh file name under staged/ for an upload the route streams to disk.</summary>
    public string UploadPath()
    {
        Directory.CreateDirectory(Staged);
        return Path.Combine(Staged, ".upload-" + Convert.ToHexStringLower(RandomNumberGenerator.GetBytes(16)));
    }

    /// <summary>
    /// Reads a backup file into a fresh staging folder, checks every content hash, the format and schema versions,
    /// and answers what a restore would change with its preview token. Only the newest staged backup is kept.
    /// With <paramref name="consume"/> the file (an upload) is moved or deleted; otherwise it is only read.
    /// </summary>
    public JsonObject Stage(string file, string? passphrase, string source, bool consume)
    {
        lock (_gate)
        {
            var id = Convert.ToHexStringLower(RandomNumberGenerator.GetBytes(16));
            var target = Path.Combine(Staged, id);
            Directory.CreateDirectory(target);
            try
            {
                var container = BackupCrypto.Detect(file);
                var zipPath = file;
                // 0.6.1 (SET-12): a secrets part follows the backup itself; everything below reads only the backup.
                var (length, secretsPart) = container is BackupContainer.Legacy2 or BackupContainer.Unknown ? (new FileInfo(file).Length, null) : BackupSecrets.Read(file);
                switch (container)
                {
                    case BackupContainer.Legacy2:
                        throw new BackupRefusedException("This is an AutoSourcarr 0.4.x instance backup (format 2). Restore it with the 0.4.x version that made it, then update; "
                            + CatalogueFormatMessage("0.4.5"));
                    case BackupContainer.Unknown:
                        throw new BackupRefusedException("This file is not an AutoSourcarr backup.");
                    case BackupContainer.Protected3 or BackupContainer.Protected4:
                        zipPath = Path.Combine(target, "backup.zip");
                        RequireSpace(target, length);
                        BackupCrypto.Decrypt(file, zipPath, passphrase, length);
                        if (consume) TryDelete(file);
                        length = new FileInfo(zipPath).Length;
                        break;
                    default:
                        if (consume) { zipPath = Path.Combine(target, "backup.zip"); File.Move(file, zipPath); }
                        break;
                }
                var manifest = Extract(zipPath, target, length);
                if (!string.Equals(zipPath, file, StringComparison.Ordinal)) TryDelete(zipPath);
                var facts = CheckDatabases(target, manifest);
                var preview = Preview(id, target, manifest, facts, source);
                preview["secrets"] = StageSecrets(target, manifest, secretsPart);
                WriteAtomic(Path.Combine(target, "stage.json"), Encoding.UTF8.GetBytes(new JsonObject
                {
                    ["id"] = id, ["token"] = preview["preview_token"]!.GetValue<string>(), ["source"] = source, ["created_at"] = Now(),
                    ["backup_id"] = source.StartsWith("backup:", StringComparison.Ordinal) ? source["backup:".Length..] : null,
                }.ToJsonString()));
                var armed = PendingRestore()?["stage_id"]?.GetValue<string>();
                foreach (var old in Directory.EnumerateDirectories(Staged).Where(path => Path.GetFileName(path) is var name && name != id && name != armed))
                    TryDeleteDirectory(old);
                return preview;
            }
            catch
            {
                TryDeleteDirectory(target);
                if (consume) TryDelete(file);
                throw;
            }
        }
    }

    /// <summary>Stages one of the saved backups (read in place, never copied whole into memory).</summary>
    public JsonObject StageSaved(string backupId, string? passphrase) => Stage(FilePath(backupId), passphrase, "backup:" + backupId, consume: false);

    /// <summary>Test and tool helper: stages bytes through a temporary upload file.</summary>
    public JsonObject Stage(byte[] data, string? passphrase, string source)
    {
        var upload = UploadPath();
        File.WriteAllBytes(upload, data);
        return Stage(upload, passphrase, source, consume: true);
    }

    private static void RequireSpace(string folder, long bytes)
    {
        long free;
        try { free = new DriveInfo(Path.GetPathRoot(Path.GetFullPath(folder))!).AvailableFreeSpace; }
        catch (Exception error) when (error is ArgumentException or IOException or UnauthorizedAccessException) { return; }
        if (free < bytes + FreeSpaceMargin)
            throw new BackupRefusedException($"Not enough free space to stage this backup ({bytes / 1048576} MiB needed, {free / 1048576} MiB free).", 507);
    }

    private static JsonObject Extract(string zipPath, string target, long length)
    {
        ZipArchive zip;
        var file = new LeadingStream(new FileStream(zipPath, FileMode.Open, FileAccess.Read, FileShare.Read), length);
        try { zip = new ZipArchive(file, ZipArchiveMode.Read); }
        catch (InvalidDataException error) { file.Dispose(); throw new BackupRefusedException("The backup file is damaged (not a readable zip).", 400, error); }
        using (zip)
        {
            var names = zip.Entries.Select(entry => entry.FullName).ToList();
            if (names.Count != names.Distinct(StringComparer.Ordinal).Count()) throw new BackupRefusedException("The backup lists a file twice.");
            if (names.Any(name => !EntryPattern().IsMatch(name))) throw new BackupRefusedException("The backup contains a file that does not belong in a backup.");
            var manifestEntry = zip.GetEntry("manifest.json") ?? throw new BackupRefusedException("The backup has no manifest.");
            if (manifestEntry.Length > 8 * 1024 * 1024) throw new BackupRefusedException("The backup manifest is too large.");
            JsonObject manifest;
            using (var stream = manifestEntry.Open())
            using (var buffer = new MemoryStream())
            {
                stream.CopyTo(buffer);
                if (buffer.Length > 8 * 1024 * 1024) throw new BackupRefusedException("The backup manifest is too large.");
                File.WriteAllBytes(Path.Combine(target, "manifest.json"), buffer.ToArray());
                try { manifest = JsonNode.Parse(buffer.ToArray()) as JsonObject ?? throw new BackupRefusedException("The backup manifest is not an object."); }
                catch (JsonException error) { throw new BackupRefusedException("The backup manifest is not valid JSON.", 400, error); }
            }
            CheckManifest(manifest);
            var listed = new Dictionary<string, (string Sha, long Bytes)>(StringComparer.Ordinal);
            foreach (var row in manifest["contents"]!.AsArray().OfType<JsonObject>())
            {
                var path = row["path"]?.GetValue<string>() ?? "";
                var bytes = row["bytes"]?.GetValue<long>() ?? -1;
                if (!EntryPattern().IsMatch(path) || path == "manifest.json" || bytes < 0 || !listed.TryAdd(path, (row["sha256"]?.GetValue<string>() ?? "", bytes)))
                    throw new BackupRefusedException("The backup manifest lists an invalid file.");
            }
            if (!listed.Keys.Order(StringComparer.Ordinal).SequenceEqual(names.Where(name => name != "manifest.json").Order(StringComparer.Ordinal), StringComparer.Ordinal))
                throw new BackupRefusedException("The backup does not contain exactly the files its manifest lists (tampered or incomplete).");
            // Declared sizes are capped and must match the zip's own sizes before anything is written (no disk fill).
            var declared = listed.Values.Sum(item => item.Bytes);
            if (declared > MaxDeclaredBytes) throw new BackupRefusedException("The backup declares more than 64 GiB of content.", 413);
            foreach (var entry in zip.Entries.Where(entry => entry.FullName != "manifest.json"))
                if (entry.Length != listed[entry.FullName].Bytes) throw new BackupRefusedException("A file in the backup does not have the size its manifest says (tampered).");
            RequireSpace(target, declared);
            foreach (var entry in zip.Entries.Where(entry => entry.FullName != "manifest.json"))
            {
                var (sha, bytes) = listed[entry.FullName];
                var destination = Path.Combine(target, entry.FullName.Replace('/', Path.DirectorySeparatorChar));
                Directory.CreateDirectory(Path.GetDirectoryName(destination)!);
                using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
                long copied = 0;
                using (var input = entry.Open())
                using (var output = new FileStream(destination, FileMode.CreateNew, FileAccess.Write, FileShare.None))
                {
                    var buffer = new byte[81920];
                    int read;
                    while ((read = input.Read(buffer)) > 0)
                    {
                        copied += read;
                        if (copied > bytes) throw new BackupRefusedException("A file in the backup is larger than its manifest says (tampered).");
                        hash.AppendData(buffer, 0, read);
                        output.Write(buffer, 0, read);
                    }
                }
                if (copied != bytes || !string.Equals(Convert.ToHexStringLower(hash.GetHashAndReset()), sha, StringComparison.Ordinal))
                    throw new BackupRefusedException("A file in the backup does not match its manifest checksum (" + entry.FullName + "); the backup was changed or damaged.");
            }
            foreach (var item in BackupDatabases.Files)
                if (!listed.ContainsKey(item.Entry) && (item.File == DatabaseFile.Catalog || manifest["schema"]?["origins"] is not null))
                    throw new BackupRefusedException("The backup is missing " + item.Name + ".");
            return manifest;
        }
    }

    /// <summary>
    /// SET-8 version check (PIPE-4): a newer format is refused with "Version mismatch: version X required"; older
    /// databases of this format are upgraded by the update check after the restore.
    /// </summary>
    public static void CheckManifest(JsonObject manifest)
    {
        if (manifest["format"] is not JsonValue format || format.GetValueKind() != JsonValueKind.String || format.GetValue<string>() != FormatName)
            throw new BackupRefusedException("This file is not an AutoSourcarr instance backup.");
        static int Number(JsonNode? node) => node is JsonValue value && value.TryGetValue<int>(out var number) ? number : -1;
        var version = Number(manifest["format_version"]); var reader = Number(manifest["min_reader_version"]);
        var writer = manifest["app_version"] is JsonValue app && app.TryGetValue<string>(out var text) && text.Length is > 0 and <= 64 ? text : "newer";
        if (version < 1 || reader < 1) throw new BackupRefusedException("The backup manifest has no valid format version.");
        if (version > FormatVersion || reader > FormatVersion)
            throw new BackupRefusedException(CatalogueFormatMessage(writer) + $" This backup uses format {version}; this AutoSourcarr reads up to format {FormatVersion}.");
        if (version < 3)
            throw new BackupRefusedException($"Backup format {version} is from AutoSourcarr 0.4.x; restore it with that version, then update.");
        if (manifest["contents"] is not JsonArray || manifest["schema"] is not JsonObject)
            throw new BackupRefusedException("The backup manifest is incomplete.");
    }

    private static Dictionary<string, DatabaseFacts> CheckDatabases(string target, JsonObject manifest)
    {
        var writer = manifest["app_version"]?.GetValue<string>() ?? "newer";
        var result = new Dictionary<string, DatabaseFacts>(StringComparer.Ordinal);
        foreach (var item in BackupDatabases.Files)
        {
            var path = Path.Combine(target, "databases", item.Name);
            if (item.File == DatabaseFile.Origins && !File.Exists(path) && manifest["schema"]?["origins"] is null) continue; // not in this backup
            var facts = BackupDatabases.Check(path, item, writer);
            var listed = manifest["schema"]?[item.File == DatabaseFile.Catalog ? "catalog" : "origins"]?["rows"] as JsonObject;
            if (listed is null || listed.Count != facts.Rows.Count || facts.Rows.Any(pair => listed[pair.Key]?.GetValue<long>() != pair.Value))
                throw new BackupRefusedException($"{item.Name} in the backup does not match the row counts of its manifest.");
            result[item.Name] = facts;
        }
        return result;
    }

    private string CurrentConfigDigest()
    {
        var path = Path.Combine(ConfigurationRoot, ConfigStore.FileName);
        return File.Exists(path) ? Sha256File(path) : "none";
    }

    private static SqliteConnection ReadOnly(string path) => new(new SqliteConnectionStringBuilder { DataSource = path, Mode = SqliteOpenMode.ReadOnly, Pooling = false }.ToString());

    private static bool HasTable(SqliteConnection connection, string table)
    {
        using var command = connection.CreateCommand();
        command.CommandText = "SELECT 1 FROM sqlite_master WHERE type='table' AND name=$name";
        command.Parameters.AddWithValue("$name", table);
        return command.ExecuteScalar() is not null;
    }

    /// <summary>A digest of the saved manual decisions and the decision log of the live catalogue (preview token part).</summary>
    public string DecisionDigest()
    {
        using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        // 0.6.0: only decisions a person made; an automatic match logged between preview and apply must not refuse the restore.
        // 0.6.1 (SET-12): nor the log line of the recovery code that opened this very backup's secrets.
        Digest(hash, _database.Paths.Catalog, [.. DecisionTables, ("decision_log", " WHERE actor_kind<>'automatic' AND kind NOT LIKE 'recovery-codes.%'")]);
        Digest(hash, _database.Paths.Origins, OriginDecisionTables);
        return Convert.ToHexStringLower(hash.GetHashAndReset());
    }

    private static void Digest(IncrementalHash hash, string path, IEnumerable<(string Table, string Filter)> tables)
    {
        hash.AppendData(Encoding.UTF8.GetBytes(Path.GetFileName(path) + "\n"));
        if (!File.Exists(path)) return;
        try
        {
            using var connection = ReadOnly(path);
            connection.Open();
            foreach (var (table, filter) in tables)
            {
                if (!HasTable(connection, table)) continue;
                using var command = connection.CreateCommand();
                command.CommandText = table == "decision_log" ? "SELECT COUNT(*), MAX(id) FROM decision_log" + filter : "SELECT * FROM \"" + table + "\"" + filter + " ORDER BY 1,2";
                using var reader = command.ExecuteReader();
                hash.AppendData(Encoding.UTF8.GetBytes(table + "\n"));
                while (reader.Read())
                {
                    for (var index = 0; index < reader.FieldCount; index++)
                        hash.AppendData(Encoding.UTF8.GetBytes((reader.IsDBNull(index) ? "\u0000" : Convert.ToString(reader.GetValue(index), CultureInfo.InvariantCulture)) + "\u001f"));
                    hash.AppendData("\n"u8);
                }
            }
        }
        // 0.6.0: a damaged live database must not block the restore that replaces it; the token then covers "unreadable".
        catch (SqliteException error) { _ = error; hash.AppendData("unreadable\n"u8); }
    }

    /// <summary>0.6.0: a read of the live databases for the preview; a damaged file answers <paramref name="unreadable"/>.</summary>
    private static T Live<T>(Func<T> read, T unreadable)
    {
        try { return read(); }
        catch (SqliteException error) { _ = error; return unreadable; }
    }

    /// <summary>Row counts of the live chapter provenance (what a catalogue-only restore replaces by an empty database).</summary>
    private JsonObject? LiveProvenance()
    {
        var path = _database.Paths.Origins;
        if (!File.Exists(path)) return null;
        using var connection = ReadOnly(path);
        connection.Open();
        var result = new JsonObject();
        foreach (var table in new[] { "served_origin", "chapter_candidate_rejections", "origin_history", "virtual_chapters" })
        {
            long count = 0;
            if (HasTable(connection, table))
            {
                using var command = connection.CreateCommand();
                command.CommandText = "SELECT COUNT(*) FROM \"" + table + "\"";
                count = Convert.ToInt64(command.ExecuteScalar(), CultureInfo.InvariantCulture);
            }
            result[table] = count;
        }
        return result;
    }

    /// <summary>Decisions made by a person (not automatic) after <paramref name="since"/>: a restore loses them.</summary>
    private long DecisionsSince(string? since)
    {
        var path = _database.Paths.Catalog;
        if (since is null || !File.Exists(path)) return 0;
        using var connection = ReadOnly(path);
        connection.Open();
        if (!HasTable(connection, "decision_log")) return 0;
        using var command = connection.CreateCommand();
        command.CommandText = "SELECT COUNT(*) FROM decision_log WHERE actor_kind<>'automatic' AND kind NOT LIKE 'recovery-codes.%' AND at>$at";
        command.Parameters.AddWithValue("$at", since);
        return Convert.ToInt64(command.ExecuteScalar(), CultureInfo.InvariantCulture);
    }

    private string Token(string id, string target) => Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(
        id + "|" + Sha256File(Path.Combine(target, "manifest.json")) + "|" + CurrentConfigDigest() + "|" + DecisionDigest())));

    private JsonObject Preview(string id, string target, JsonObject manifest, Dictionary<string, DatabaseFacts> facts, string source)
    {
        var databases = new JsonArray();
        var paths = _database.Paths;
        var upgrade = false;
        foreach (var item in BackupDatabases.Files.Where(item => facts.ContainsKey(item.Name)))
        {
            var backup = facts[item.Name];
            var live = File.Exists(BackupDatabases.PathOf(paths, item.File)) ? Live(() => BackupDatabases.Facts(BackupDatabases.PathOf(paths, item.File), integrity: false), null) : null;
            upgrade |= backup.Migration < SchemaMigrator.LatestMigration(item.File);
            databases.Add(new JsonObject
            {
                ["name"] = item.Name, ["backup_migration"] = backup.Migration, ["current_migration"] = live?.Migration,
                ["tables"] = new JsonArray(KeyTables.Where(table => backup.Rows.ContainsKey(table) || live?.Rows.ContainsKey(table) == true)
                    .Select(table => (JsonNode?)new JsonObject
                    {
                        ["table"] = table, ["current"] = live?.Rows.TryGetValue(table, out var now) == true ? now : null,
                        ["backup"] = backup.Rows.TryGetValue(table, out var then) ? then : null,
                    }).ToArray()),
            });
        }
        var notIncluded = (manifest["not_included"] as JsonArray ?? []).Select(node => node?.GetValue<string>() ?? "").Where(name => name.Length > 0).ToList();
        JsonObject settings;
        var configFile = Path.Combine(target, "settings", "config.json");
        if (File.Exists(configFile))
        {
            var backupConfig = BackupSettings.Parse(File.ReadAllBytes(configFile));
            ConfigDocument? current;
            lock (SettingsEditor.Gate(ConfigurationRoot)) current = new ConfigStore(ConfigurationRoot).ReadDocument();
            var merged = BackupSettings.Merge(backupConfig, current);
            settings = new JsonObject
            {
                ["included"] = true, ["changed"] = Names(merged.ChangedKeys), ["connections_added"] = Names(merged.AddedConnections),
                ["connections_kept"] = Names(merged.KeptConnections), ["secrets_kept_from_this_instance"] = Names(merged.KeptSecrets),
                ["secrets_to_enter_again"] = Names(BackupSettings.Missing(notIncluded, merged)),
            };
        }
        else settings = new JsonObject { ["included"] = false, ["changed"] = new JsonArray() };
        var writer = manifest["app_version"]?.GetValue<string>() ?? "";
        var created = manifest["created_at"]?.GetValue<string>();
        var newer = Live(() => DecisionsSince(created), 0);
        var provenance = facts.ContainsKey("chapter-origins.sqlite") ? null : Live(LiveProvenance, null);
        return new JsonObject
        {
            ["stage_id"] = id, ["preview_token"] = Token(id, target), ["source"] = source,
            ["backup"] = new JsonObject
            {
                ["created_at"] = created, ["app_version"] = writer, ["kind"] = manifest["kind"]?.DeepClone(),
                ["reason"] = manifest["reason"]?.DeepClone(), ["format_version"] = manifest["format_version"]?.DeepClone(),
                ["compatibility"] = manifest["compatibility"]?.DeepClone(),
            },
            ["version_check"] = new JsonObject
            {
                ["ok"] = true, ["upgrade"] = upgrade,
                ["message"] = upgrade ? "This backup has an older database schema; after the restore, the next start takes an automatic backup and upgrades it."
                    : "This backup matches this version's database schema.",
            },
            ["integrity"] = "ok",
            ["databases"] = databases, ["settings"] = settings,
            ["decisions_newer_than_backup"] = newer,
            ["decisions_warning"] = newer > 0 ? $"{newer} manual decisions newer than the backup will be lost." : null,
            // Hard rule 1 (chapter provenance): a catalogue-only backup replaces the live origins database by an empty one.
            // The pre-restore backup keeps the live file, and the preview token covers its decision tables.
            ["chapter_provenance"] = provenance,
            ["chapter_provenance_warning"] = provenance is { } held && held.Any(pair => pair.Value?.GetValue<long>() > 0)
                ? $"Chapter provenance: {held["served_origin"]} served origins / {held["chapter_candidate_rejections"]} rejections / {held["origin_history"]} history rows "
                  + $"({held["virtual_chapters"]} chapters) on this instance will be replaced by an empty database — the backup has no chapter origins. "
                  + "The pre-restore backup keeps them."
                : null,
            ["share_export"] = (manifest["contents"] as JsonArray ?? []).Any(row => row?["path"]?.GetValue<string>().StartsWith("catalogue/", StringComparison.Ordinal) == true),
            ["not_included"] = Names(notIncluded),
            ["always_excluded"] = manifest["always_excluded"]?.DeepClone() ?? new JsonArray(),
            ["effect"] = "The restore is applied at the next start, before anything opens the databases: a pre-restore backup is taken, then both databases "
                + "(catalogue, manual decisions, chapter provenance, profiles) and the settings are replaced; a crash or a failed check undoes it. "
                + "Until the restart, changes are refused. Secrets of this instance are kept.",
            ["restart_required"] = true,
        };
    }

    // ---- 0.6.1 (SET-12): the secrets part in a restore -----------------------------------------------------------

    private const string SecretsPartFile = "secrets.part", SecretsOpenFile = "secrets.open";
    internal const string RewrapExtension = ".rewrap";
    private static string OpenName(string stageId) => "restore." + stageId + ".secrets";

    /// <summary>
    /// Keeps the secrets part of a staged backup next to it (still encrypted) and answers what the preview says about
    /// it. A part that is damaged, or that belongs to another backup, is not kept: the restore then goes on as one
    /// without secrets, and the preview says why.
    /// </summary>
    private JsonObject StageSecrets(string target, JsonObject manifest, byte[]? part)
    {
        var declared = manifest["secrets"] is JsonObject;
        const string without = " A restore leaves the accounts, keys and secret settings of this instance as they are.";
        if (part is null)
            return new JsonObject
            {
                ["present"] = false,
                ["message"] = declared ? "This backup was made with a secrets part, but the part is missing from the file (the file was cut or changed)." + without
                    : "This backup carries no secrets (it was made without recovery codes)." + without,
            };
        try
        {
            var parsed = BackupSecrets.Parse(part);
            if (!string.Equals(parsed.ManifestSha256, Sha256File(Path.Combine(target, "manifest.json")), StringComparison.Ordinal))
                throw new BackupRefusedException("The secrets part in this file belongs to another backup.");
            File.WriteAllBytes(Path.Combine(target, SecretsPartFile), part);
            Private(Path.Combine(target, SecretsPartFile));
            return new JsonObject
            {
                ["present"] = true, ["unlocked"] = false, ["codes"] = parsed.Set, ["this_instance"] = Codes.Current()?.Id == parsed.Set,
                ["contains"] = Names(BackupSecrets.Contains), ["attempts_left"] = SecretAttempts,
                ["message"] = "This backup carries accounts, keys and secret settings, encrypted. The owner can open them with one of the recovery codes that were valid when the backup was made; without a code they are left out and the restore goes on as before.",
            };
        }
        catch (BackupRefusedException error)
        {
            return new JsonObject { ["present"] = false, ["message"] = error.Message + " It is ignored." + without };
        }
    }

    private JsonObject ReadStage(string stageId, string token, out string target)
    {
        if (!ValidId(stageId)) throw new BackupRefusedException("Unknown staged backup; preview it again.", 409);
        target = Path.Combine(Staged, stageId);
        var stagePath = Path.Combine(target, "stage.json");
        if (!File.Exists(stagePath)) throw new BackupRefusedException("This staged backup is gone; preview it again.", 409);
        // 0.6.1 (audit p5b): a stage that cannot be read is refused in plain words, never taken as "nothing opened, no wrong codes".
        JsonObject stage;
        try { stage = JsonNode.Parse(File.ReadAllText(stagePath)) as JsonObject ?? throw new JsonException("stage.json is not an object."); }
        catch (Exception error) when (error is JsonException or IOException or UnauthorizedAccessException)
        { throw new BackupRefusedException("This staged backup cannot be read; preview it again.", 409, error); }
        if (stage["secrets"] is not (null or JsonObject)) throw new BackupRefusedException("This staged backup cannot be read; preview it again.", 409);
        if (!string.Equals(UpgradeGuard.Text(stage, "token"), token, StringComparison.Ordinal) || !string.Equals(Token(stageId, target), token, StringComparison.Ordinal))
            throw new BackupRefusedException("The settings, the saved decisions or the staged backup changed since the preview; open the preview again.", 409);
        return stage;
    }

    /// <summary>A true/false field of the stage; anything else that stands there is not a "no".</summary>
    private static bool? Flag(JsonNode? node) => node switch { null => false, JsonValue value when value.TryGetValue<bool>(out var flag) => flag, _ => null };

    /// <summary>
    /// The secrets of this staged backup were opened with a recovery code: the opened document is there, or the stage
    /// says so. A stage that does not plainly say "no" counts as opened (the owner-only rule fails closed).
    /// </summary>
    private static bool SecretsOpened(string target, JsonObject stage) =>
        File.Exists(Path.Combine(target, SecretsOpenFile)) || stage["secrets"] is not (null or JsonObject) || Flag(stage["secrets"]?["unlocked"]) != false;

    /// <summary>
    /// The staged backup's secrets were opened with a recovery code (so only the owner may arm this restore). Takes no
    /// lock: the route uses it to refuse early, before it stops any job; <see cref="Arm"/> decides, under the lock.
    /// 0.6.1 (audit p5b): a stage that cannot be read counts as opened.
    /// </summary>
    public bool StagedSecretsOpen(string stageId)
    {
        if (!ValidId(stageId) || !Directory.Exists(Path.Combine(Staged, stageId))) return false;
        try
        {
            return SecretsOpened(Path.Combine(Staged, stageId), JsonNode.Parse(File.ReadAllText(Path.Combine(Staged, stageId, "stage.json"))) as JsonObject
                ?? throw new JsonException("stage.json is not an object."));
        }
        catch (Exception error) when (error is JsonException or IOException or UnauthorizedAccessException) { _ = error; return true; }
    }

    /// <summary>
    /// Opens the secrets part of a staged backup with one recovery code, for the restore the owner is about to arm.
    /// A wrong code changes nothing and counts: after <see cref="SecretAttempts"/> the preview has to be opened again.
    /// With the right code the document is kept for the restart encrypted with this instance's config.key (never in
    /// plain form on disk). <paramref name="takeAccounts"/>: the accounts and keys of the backup replace this
    /// instance's; otherwise only the secret settings and connection secrets are restored.
    /// </summary>
    /// <returns>What will be restored, by name and count (no value).</returns>
    public JsonObject UnlockSecrets(string stageId, string token, string? code, bool takeAccounts) => UnlockSecrets(stageId, token, code, takeAccounts, null);

    /// <param name="stillOwner">0.6.1 (audit s40): asked under the store's lock, after the slow code check and immediately
    /// before the opened secrets are kept: the caller is still the owner, with the sign-in the request came with. The
    /// stage also records who the owner was at that moment (<see cref="OwnerMark"/>); arming and the start compare it.</param>
    public JsonObject UnlockSecrets(string stageId, string token, string? code, bool takeAccounts, Func<bool>? stillOwner)
    {
        lock (_gate)
        {
            var stage = ReadStage(stageId, token, out var target);
            if (PendingRestore() is not null) throw new BackupRefusedException("A restore is armed already; cancel it first.", 409);
            var partFile = Path.Combine(target, SecretsPartFile);
            if (!File.Exists(partFile)) throw new BackupRefusedException("This backup carries no secrets part; there is nothing a recovery code could open.", 409);
            var state = stage["secrets"] as JsonObject ?? new JsonObject();
            // Read and written under the store's lock, with the slow check in between: codes sent at once are checked one
            // after the other and each sees the count the one before left. A count that is not a number is "no tries left".
            var wrong = state["wrong"] switch { null => 0, JsonValue value when value.TryGetValue<int>(out var count) && count >= 0 => count, _ => SecretAttempts };
            if (wrong >= SecretAttempts)
                throw new BackupRefusedException("Too many wrong recovery codes for this preview. Open the restore preview again to try once more.", 429);
            void SaveStage() { if (state.Parent is null) stage["secrets"] = state; WriteAtomic(Path.Combine(target, "stage.json"), Encoding.UTF8.GetBytes(stage.ToJsonString())); }
            var part = BackupSecrets.Parse(File.ReadAllBytes(partFile));
            var plain = BackupSecrets.Open(part, code);
            if (plain is null)
            {
                state["wrong"] = wrong + 1;
                SaveStage();
                var left = SecretAttempts - wrong - 1;
                throw new BackupRefusedException("That recovery code does not open this backup. Nothing was changed. Use a code that was valid when the backup was made"
                    + (left > 0 ? $" ({left} more {(left == 1 ? "try" : "tries")} for this preview)." : "; open the restore preview again to try once more."), 400);
            }
            try
            {
                var payload = JsonNode.Parse(plain) as JsonObject ?? throw new BackupRefusedException("The secrets part of this backup is damaged.");
                if (takeAccounts && BackupSecrets.AccountsProblem(payload) is { } problem) throw new BackupRefusedException(problem + " Restore without taking the accounts.", 409);
                // A kept backup is re-wrapped for new codes without opening it, so it can still hold the set it was made
                // with. Codes the owner replaced must not come back: an embedded set other than the one wrapping this
                // part is dropped before anything is kept; the owner generates new codes after such a restore.
                if (payload["recovery_codes"] is JsonObject embedded && !string.Equals(embedded["set"]?.GetValue<string>() ?? "", part.Set, StringComparison.Ordinal))
                {
                    payload.Remove("recovery_codes");
                    plain = Encoding.UTF8.GetBytes(payload.ToJsonString());
                }
                SettingsSecrets secrets;
                try { secrets = SettingsSecrets.Open(ConfigurationRoot, create: true); }
                catch (ConfigurationException error) { throw new BackupRefusedException("The secrets cannot be restored: " + error.Message, 409, error); }
                if (stillOwner is not null && !stillOwner())
                    throw new BackupRefusedException("You are no longer the owner, or your sign-in changed while this request was waiting. Nothing was opened.", 403);
                WriteAtomic(Path.Combine(target, SecretsOpenFile), Encoding.UTF8.GetBytes(secrets.Protect(OpenName(stageId), Convert.ToBase64String(plain))));
                state["unlocked"] = true; state["take_accounts"] = takeAccounts;
                // 0.6.1 (audit s40): who the owner is now, and when. A restore that can replace the accounts or bring secrets
                // back is the choice of this owner with this sign-in; it is not applied for anybody else, and not days later.
                state["owner"] = OwnerMark(LiveAccounts()); state["opened_at"] = Now();
                state.Remove("restore_settings"); state.Remove("cancelled");
                SaveStage();
                var described = BackupSecrets.Describe(payload);
                described["unlocked"] = true; described["take_accounts"] = takeAccounts;
                // 0.6.1 (audit s40): a credential that was replaced after the backup must not come back silently. The secrets
                // that differ from the current ones are listed by name (never a value); the restore leaves them as they are
                // unless the owner names them when applying (restore_settings).
                var differs = new List<string>();
                var stagedConfig = Path.Combine(target, "settings", "config.json");
                if (File.Exists(stagedConfig))
                {
                    ConfigDocument? live;
                    lock (SettingsEditor.Gate(ConfigurationRoot)) live = new ConfigStore(ConfigurationRoot).ReadDocument();
                    var staged = BackupSettings.Parse(File.ReadAllBytes(stagedConfig));
                    BackupSecrets.ApplySettings(payload, BackupSettings.Merge(staged, live).Document, staged, secrets, takeAccounts, [], differs);
                }
                described["differs_from_current"] = Names(differs);
                var made = (JsonNode.Parse(File.ReadAllBytes(Path.Combine(target, "manifest.json"))) as JsonObject)?["created_at"]?.GetValue<string>() ?? "the backup's date";
                if (takeAccounts) described["accounts_changes"] = BackupSecrets.AccountChanges(payload, LiveAccounts());
                described["expires_in_minutes"] = (int)OpenedLifetime.TotalMinutes;
                // Codes come with the accounts only: that choice asked for the owner's password (and code) again.
                described["recovery_codes_taken"] = takeAccounts && described["recovery_codes"]?.GetValue<bool>() == true && !Codes.Available;
                described["message"] = (takeAccounts
                    ? "The recovery code opened the secrets. The restore replaces this instance's accounts and keys by the backup's: this brings back the passwords and the two-factor state from " + made
                      + " (a password changed since then is the old one again, two-factor sign-in switched on since then is off again, an account removed since then is back). After the restart sign in with the account of the backup."
                    : "The recovery code opened the secrets. The restore brings back the secret settings and connection secrets; the accounts and keys of this instance stay.")
                    + (differs.Count > 0 ? " " + differs.Count.ToString(CultureInfo.InvariantCulture) + " secret settings of the backup differ from the current ones (" + string.Join(", ", differs.Take(12)) + (differs.Count > 12 ? ", ..." : "")
                        + "): they stay as they are now unless you tick them before you apply the restore." : "")
                    // 0.6.1 (audit s41): never a secret on an address it was not entered for.
                    + (differs.Any(name => name.StartsWith("connections.", StringComparison.Ordinal)) ? " A connection whose address differs keeps its own address and all its own secrets unless you tick the address: "
                        + "then the backup's address comes back together with the backup's other secrets of that connection, and this instance's are dropped." : "")
                    + " Apply the restore within " + ((int)OpenedLifetime.TotalMinutes).ToString(CultureInfo.InvariantCulture) + " minutes; a change of the owner or of your sign-in cancels it.";
                return described;
            }
            catch (JsonException error) { throw new BackupRefusedException("The secrets part of this backup is damaged.", 400, error); }
            finally { CryptographicOperations.ZeroMemory(plain); }
        }
    }

    // ---- 0.6.1 (audit s40): an opened restore belongs to the owner who opened it ------------------------------------

    /// <summary>How long opened secrets wait for the restore to be applied (armed); afterwards the preview is opened again.</summary>
    public static readonly TimeSpan OpenedLifetime = TimeSpan.FromMinutes(30);

    /// <summary>accounts.json as it is on disk now (the account store writes every change at once), or null when there is none or it cannot be read.</summary>
    private JsonObject? LiveAccounts()
    {
        try
        {
            if (!File.Exists(Path.Combine(ConfigurationRoot, "accounts", "accounts.json"))) return null;
            return new PrivateDocumentStore(Path.Combine(ConfigurationRoot, "accounts")).Locked("accounts.json", document => document.Read(4 * 1024 * 1024)) is { Length: > 0 } raw
                ? JsonNode.Parse(raw) as JsonObject : null;
        }
        catch (Exception error) when (error is JsonException or IOException or UnauthorizedAccessException or InvalidDataException) { _ = error; return null; }
    }

    /// <summary>The owner account's id and session epoch; "none" when the instance has no owner (nothing to compare then).</summary>
    private static JsonObject OwnerMark(JsonObject? accounts)
    {
        var owner = (accounts?["users"] as JsonArray ?? []).OfType<JsonObject>().FirstOrDefault(user => user["role"] is JsonValue role && role.TryGetValue<string>(out var name) && name == "owner");
        if (owner is null) return new JsonObject { ["id"] = "", ["epoch"] = 0L };
        return new JsonObject
        {
            ["id"] = owner["id"] is JsonValue id && id.TryGetValue<string>(out var text) ? text : "",
            ["epoch"] = owner["session_epoch"] is JsonValue value && value.TryGetValue<long>(out var epoch) ? epoch : 0L,
        };
    }

    /// <summary>
    /// Why the opened secrets of a stage must not be used now, or null. The stage has to name the owner who opened it,
    /// and that has to be the owner on disk now, with the same session epoch: an owner handover, owner recovery by
    /// backup code, AUTH_RESET_OWNER (<paramref name="ownerReset"/>: it is about to be applied at this start), a new
    /// password or a sign-out of the owner all change it. A stage without the record (opened by an older build) is
    /// refused too.
    /// </summary>
    private string? OwnerProblem(JsonObject? state, bool ownerReset = false)
    {
        const string again = " Open the restore preview again and apply it as the owner.";
        if (state?["cancelled"] is JsonValue cancelled && cancelled.TryGetValue<string>(out var why)) return "The opened secrets of this restore were cancelled: " + why + "." + again;
        if (state?["owner"] is not JsonObject mark) return "This restore's secrets were opened without a record of the owner who opened them." + again;
        var accounts = LiveAccounts();
        if (ownerReset && accounts?["reset_applied"]?.GetValue<bool>() != true)
            return "The owner sign-in is being reset at this start (AUTH_RESET_OWNER); a restore whose secrets were opened before that is not applied." + again;
        var now = OwnerMark(accounts);
        return JsonNode.DeepEquals(mark, now) ? null
            : "The owner, or the owner's sign-in (password, two-factor sign-in, a sign-out, a handover or a recovery), changed after this restore's secrets were opened." + again;
    }

    /// <summary>
    /// An owner handover, owner recovery by backup code or the owner reset happened: every staged restore whose secrets
    /// were opened loses them, and an armed one among them is disarmed (the staged backup itself stays and can be
    /// previewed again by the new owner). Never waits long for a running backup, which holds the store: null when the
    /// store stayed busy for <paramref name="wait"/>; the caller then calls again later. The start-time check
    /// (<see cref="OwnerProblem"/>) does not depend on this having run.
    /// </summary>
    /// <returns>How many opened stages were closed and whether an armed restore was cancelled.</returns>
    public (int Stages, bool Disarmed)? CancelOwnerBound(string reason, TimeSpan wait)
    {
        if (!Monitor.TryEnter(_gate, wait)) return null;
        try
        {
            var stages = 0; var disarmed = false;
            var armed = UpgradeGuard.Text(PendingRestore(), "stage_id");
            var applying = UpgradeGuard.Text(PendingRestore(), "state") == "applying";
            if (!Directory.Exists(Staged)) return (0, false);
            foreach (var target in Directory.EnumerateDirectories(Staged))
            {
                var stagePath = Path.Combine(target, "stage.json");
                JsonObject? stage = null;
                try { stage = File.Exists(stagePath) ? JsonNode.Parse(File.ReadAllText(stagePath)) as JsonObject : null; }
                catch (Exception error) when (error is JsonException or IOException or UnauthorizedAccessException) { _ = error; }
                var opened = File.Exists(Path.Combine(target, SecretsOpenFile)) || stage is not null && Flag((stage["secrets"] as JsonObject)?["unlocked"]) != false;
                if (!opened) continue;
                var isArmed = string.Equals(Path.GetFileName(target), armed, StringComparison.Ordinal);
                if (isArmed && applying) continue; // a start is applying it right now; that start decided
                stages++;
                TryDelete(Path.Combine(target, SecretsOpenFile));
                if (stage is not null)
                {
                    stage["secrets"] = new JsonObject { ["unlocked"] = false, ["cancelled"] = reason, ["wrong"] = (stage["secrets"] as JsonObject)?["wrong"]?.DeepClone() };
                    WriteAtomic(stagePath, Encoding.UTF8.GetBytes(stage.ToJsonString()));
                }
                if (isArmed) { TryDelete(Path.Combine(Root, PendingFile)); disarmed = true; }
            }
            return (stages, disarmed);
        }
        finally { Monitor.Exit(_gate); }
    }

    /// <summary>The opened secrets document of a staged backup (decrypted with config.key), or null when none was opened.</summary>
    private (JsonObject Payload, bool TakeAccounts, SettingsSecrets Secrets, IReadOnlyCollection<string> Chosen, JsonObject State)? OpenedSecrets(string target)
    {
        var file = Path.Combine(target, SecretsOpenFile);
        if (!File.Exists(file) || !File.Exists(Path.Combine(target, "stage.json"))) return null;
        try
        {
            // 0.6.1 (audit p5b): an opened document next to a stage that cannot be read stops the restore (it is not applied
            // as one without secrets, which is not what the owner armed); "take the accounts" counts only as a plain true.
            if ((JsonNode.Parse(File.ReadAllText(Path.Combine(target, "stage.json"))) as JsonObject)?["secrets"] is not JsonObject state || Flag(state["unlocked"]) is not { } unlocked)
                throw new JsonException("stage.json does not say whether the secrets were opened.");
            if (!unlocked) return null;
            var secrets = SettingsSecrets.Open(ConfigurationRoot, create: false);
            var payload = JsonNode.Parse(Convert.FromBase64String(secrets.Unprotect(OpenName(Path.GetFileName(target)), File.ReadAllText(file)))) as JsonObject
                ?? throw new BackupRefusedException("The opened secrets of the staged backup are damaged; preview the restore again.", 409);
            var chosen = (state["restore_settings"] as JsonArray ?? []).Select(node => node is JsonValue item && item.TryGetValue<string>(out var name) ? name : "").Where(name => name.Length > 0).ToHashSet(StringComparer.Ordinal);
            return (payload, Flag(state["take_accounts"]) == true, secrets, chosen, state);
        }
        catch (Exception error) when (error is ConfigurationException or JsonException or FormatException)
        { throw new BackupRefusedException("The opened secrets of the staged backup cannot be read; preview the restore again.", 409, error); }
    }

    /// <summary>The config.json a restore of the staged backup writes: <see cref="BackupSettings.Merge"/>, plus the opened secrets.</summary>
    private (ConfigDocument Document, IReadOnlyList<string> Restored, IReadOnlyList<string> Left) MergedConfig(string target, string configFile)
    {
        ConfigDocument? current;
        lock (SettingsEditor.Gate(ConfigurationRoot)) current = new ConfigStore(ConfigurationRoot).ReadDocument();
        var backup = BackupSettings.Parse(File.ReadAllBytes(configFile));
        var merged = BackupSettings.Merge(backup, current);
        IReadOnlyList<string> restored = []; var differs = new List<string>();
        if (OpenedSecrets(target) is { } opened) restored = BackupSecrets.ApplySettings(opened.Payload, merged.Document, backup, opened.Secrets, opened.TakeAccounts, opened.Chosen, differs);
        new ConfigStore(ConfigurationRoot).Load(merged.Document);
        return (merged.Document, restored, differs.Except(restored, StringComparer.Ordinal).ToArray());
    }

    /// <summary>
    /// After the databases and config.json were swapped: the accounts of the backup (when the owner chose them) and,
    /// on an instance without codes, the backup's recovery codes. Both writes give the same result when repeated.
    /// </summary>
    private JsonObject? ApplyOpenedSecrets(string target, IReadOnlyList<string> restoredSettings)
    {
        if (OpenedSecrets(target) is not { } opened) return null;
        var accounts = false;
        if (opened.TakeAccounts) { BackupSecrets.ApplyAccounts(opened.Payload, ConfigurationRoot, opened.Secrets); accounts = true; }
        // Installing recovery codes installs a way to reset the owner: only together with the accounts, which the owner
        // confirmed with a fresh password (and two-factor code).
        var codes = opened.TakeAccounts && Codes.Adopt(opened.Payload["recovery_codes"] as JsonObject);
        return new JsonObject { ["accounts"] = accounts, ["secret_settings"] = restoredSettings.Count, ["recovery_codes_taken"] = codes };
    }

    /// <summary>
    /// After new recovery codes: every kept backup whose secrets part was wrapped for a replaced set gets its data key
    /// wrapped for the current codes. Only the key slots at the end of the file are written again, never the backup
    /// itself. Each file's new part is first saved next to it (<c>id.rewrap</c>), then written, then the note is
    /// removed, so a pass that was interrupted is finished by the next one. Never waits for a running backup: it is
    /// taken up after that backup, and at the next start. Answers how many backups were wrapped and how many are left.
    /// </summary>
    public (int Done, int Left) RewrapKept()
    {
        if (!Monitor.TryEnter(_gate)) return (0, -1);
        try
        {
            // A write that was interrupted: the note holds the complete new part and where the backup itself ends.
            foreach (var note in Directory.EnumerateFiles(Root, "*" + RewrapExtension))
            {
                var id = Path.GetFileNameWithoutExtension(note);
                try
                {
                    var saved = JsonNode.Parse(File.ReadAllText(note)) as JsonObject;
                    if (ValidId(id) && File.Exists(Path.Combine(Root, id + Extension)) && saved is not null)
                        FinishRewrap(id, saved["length"]!.GetValue<long>(), Convert.FromBase64String(saved["part"]!.GetValue<string>()), saved["set"]!.GetValue<string>());
                    else TryDelete(note);
                }
                catch (Exception error) when (error is JsonException or FormatException or InvalidOperationException or NullReferenceException) { _ = error; TryDelete(note); }
                catch (Exception error) when (error is IOException or UnauthorizedAccessException) { _ = error; }
            }
            var done = 0;
            // 0.6.1 (audit p5b): the owner can replace the codes again while a pass runs (that call finds the store busy and
            // leaves the work to this one). The pass then wrapped for a set that is itself replaced: nothing is forgotten,
            // and it runs again for the newest set before the store is released. Bounded; the next backup or start goes on.
            for (var round = 0; ; round++)
            {
                var previous = Codes.Previous();
                if (previous.Count == 0) return (done, 0);
                if (Codes.Current() is not { } current) return (done, -1);
                var left = 0;
                foreach (var row in List().Where(row => row.Secrets && row.SecretsSet != current.Id))
                {
                    try
                    {
                        var path = Path.Combine(Root, row.Id + Extension);
                        var (length, raw) = BackupSecrets.Read(path);
                        if (raw is null) continue;
                        var part = BackupSecrets.Parse(raw);
                        if (part.Set == current.Id) { NoteSet(row, current.Id); continue; }
                        // Wrapped for a set this instance no longer has keys of (a backup brought from elsewhere): left as it is.
                        if (BackupSecrets.DataKey(part, previous.SelectMany(set => set.Keys)) is not { } dataKey) continue;
                        var wrapped = BackupSecrets.Rewrap(part, dataKey, current);
                        CryptographicOperations.ZeroMemory(dataKey);
                        WriteAtomic(Path.Combine(Root, row.Id + RewrapExtension), Encoding.UTF8.GetBytes(new JsonObject
                        {
                            ["length"] = length, ["set"] = current.Id, ["part"] = Convert.ToBase64String(wrapped),
                        }.ToJsonString()));
                        CrashPoints.Reach("rewrap:noted");
                        FinishRewrap(row.Id, length, wrapped, current.Id);
                        done++;
                    }
                    catch (Exception error) when (error is IOException or UnauthorizedAccessException or BackupRefusedException) { _ = error; left++; }
                }
                if (left > 0) return (done, left);
                if (Codes.ForgetPrevious(previous.Select(set => set.Id).ToArray(), current.Id)) return (done, 0);
                if (round >= 4) return (done, -1);
            }
        }
        finally { Monitor.Exit(_gate); }
    }

    private void FinishRewrap(string id, long length, byte[] part, string set)
    {
        BackupSecrets.Write(Path.Combine(Root, id + Extension), length, part);
        if (Find(id) is { } row) NoteSet(row, set);
        File.Delete(Path.Combine(Root, id + RewrapExtension));
    }

    private void NoteSet(BackupSummary row, string set) => WriteAtomic(Path.Combine(Root, row.Id + ".json"),
        Encoding.UTF8.GetBytes((row with { SecretsSet = set, Bytes = new FileInfo(Path.Combine(Root, row.Id + Extension)).Length }).ToJson().ToJsonString()));

    private static JsonArray Names(IEnumerable<string> names) => new(names.Select(name => (JsonNode?)name).ToArray());

    // ---- arm / apply at the next start --------------------------------------------------------------------------

    public JsonObject? PendingRestore()
    {
        var path = Path.Combine(Root, PendingFile);
        try { return File.Exists(path) ? JsonNode.Parse(File.ReadAllText(path)) as JsonObject : null; }
        catch (Exception error) when (error is JsonException or IOException) { _ = error; return null; }
    }

    /// <summary>
    /// Arms a staged backup for the next start (hard rule 1: only with its preview token, and the token still matches
    /// the staged manifest, config.json and the saved decisions). Nothing is replaced now.
    /// 0.6.1 (audit p5b): a restore whose secrets were opened with a recovery code can replace the accounts, so only the
    /// owner arms it. Decided here, under the lock that opening the secrets takes too: a check made by the route before
    /// this call can be overtaken by the owner opening them in between. <paramref name="callerIsOwner"/> is false
    /// unless the caller says otherwise.
    /// </summary>
    public JsonObject Arm(string stageId, string token, bool callerIsOwner = false) => Arm(stageId, token, () => callerIsOwner);

    /// <param name="callerIsOwner">0.6.1 (audit s40): asked under the lock, at the moment of arming (the route waits for
    /// background jobs to stop before it gets here; an owner handover in that time must count).</param>
    /// <param name="restoreSettings">0.6.1 (audit s40): the secrets of the backup that differ from the current ones and that
    /// the owner chose to bring back, by the names the unlock answer listed. All others stay as they are now.</param>
    /// <param name="stillAllowed">0.6.1 (audit s41): the route's own rule (the owner or an admin account, with the sign-in the
    /// request arrived with), asked under the lock at the moment of arming for every restore, not only one with opened secrets.</param>
    public JsonObject Arm(string stageId, string token, Func<bool> callerIsOwner, IReadOnlyCollection<string>? restoreSettings = null, Func<bool>? stillAllowed = null)
    {
        lock (_gate)
        {
            if (stillAllowed is not null && !stillAllowed())
                throw new BackupRefusedException("Your account is no longer an admin, or your sign-in changed while this request was waiting. Nothing was armed. Sign in again.", 403);
            var stage = ReadStage(stageId, token, out var target);
            var secretsOpen = SecretsOpened(target, stage);
            if (secretsOpen && !callerIsOwner())
                throw new BackupRefusedException("The owner opened this backup's secrets with a recovery code; only the owner can apply this restore.", 403);
            if (secretsOpen)
            {
                var state = stage["secrets"] as JsonObject;
                var problem = OwnerProblem(state);
                if (problem is null && !(DateTimeOffset.TryParse(UpgradeGuard.Text(state, "opened_at"), CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal, out var openedAt)
                    && _clock.GetUtcNow() - openedAt < OpenedLifetime && _clock.GetUtcNow() >= openedAt.AddMinutes(-1)))
                    problem = "This backup's secrets were opened more than " + ((int)OpenedLifetime.TotalMinutes).ToString(CultureInfo.InvariantCulture) + " minutes ago. Open the restore preview again and apply it then.";
                if (problem is not null)
                {
                    TryDelete(Path.Combine(target, SecretsOpenFile));
                    throw new BackupRefusedException(problem, 409);
                }
                state!["restore_settings"] = Names((restoreSettings ?? []).Where(name => name.Length is > 0 and <= 200).Distinct(StringComparer.Ordinal).Take(500));
                WriteAtomic(Path.Combine(target, "stage.json"), Encoding.UTF8.GetBytes(stage.ToJsonString()));
            }
            var manifest = Verify(target);
            if (File.Exists(Path.Combine(target, "settings", "config.json"))) MergedConfig(target, Path.Combine(target, "settings", "config.json"));
            var opened = OpenedSecrets(target);
            var pending = new JsonObject
            {
                ["stage_id"] = stageId, ["armed_at"] = Now(), ["backup_created_at"] = manifest["created_at"]?.DeepClone(),
                ["backup_app_version"] = manifest["app_version"]?.DeepClone(), ["source"] = stage["source"]?.DeepClone(), ["backup_id"] = stage["backup_id"]?.DeepClone(),
                // 0.6.1 (SET-12): what the owner chose with a recovery code (shown while the restore waits for the restart).
                ["secrets"] = opened is null ? null : new JsonObject { ["take_accounts"] = opened.Value.TakeAccounts, ["restore_settings"] = Names(opened.Value.Chosen.Order(StringComparer.Ordinal)) },
            };
            WriteAtomic(Path.Combine(Root, PendingFile), Encoding.UTF8.GetBytes(pending.ToJsonString()));
            return pending;
        }
    }

    /// <summary>
    /// 0.6.0: the staged backup's stored preview token equals <paramref name="token"/>. Takes no lock (a running backup
    /// holds the store), so the route can refuse a stale preview before it stops any background job; <see cref="Arm"/>
    /// still makes the full check.
    /// </summary>
    public bool StagedTokenIs(string stageId, string token)
    {
        if (!ValidId(stageId)) return false;
        try
        {
            return JsonNode.Parse(File.ReadAllText(Path.Combine(Staged, stageId, "stage.json"))) is JsonObject stage
                && string.Equals(UpgradeGuard.Text(stage, "token"), token, StringComparison.Ordinal);
        }
        catch (Exception error) when (error is JsonException or IOException or UnauthorizedAccessException) { _ = error; return false; }
    }

    /// <summary>Cancels an armed restore before the restart.</summary>
    public bool Disarm()
    {
        lock (_gate)
        {
            var path = Path.Combine(Root, PendingFile);
            if (!File.Exists(path)) return false;
            // 0.6.1 (SET-12): secrets the owner opened for this restore do not wait around after it is cancelled.
            if (UpgradeGuard.Text(PendingRestore(), "stage_id") is { } stage && ValidId(stage)) TryDelete(Path.Combine(Staged, stage, SecretsOpenFile));
            File.Delete(path);
            return true;
        }
    }

    private static JsonObject Verify(string target)
    {
        var manifest = JsonNode.Parse(File.ReadAllBytes(Path.Combine(target, "manifest.json")))!.AsObject();
        foreach (var row in manifest["contents"]!.AsArray().OfType<JsonObject>())
        {
            var file = Path.Combine(target, row["path"]!.GetValue<string>().Replace('/', Path.DirectorySeparatorChar));
            if (!File.Exists(file) || Sha256File(file) != row["sha256"]!.GetValue<string>())
                throw new BackupRefusedException("A staged backup file changed since the preview; open the preview again.", 409);
        }
        CheckDatabases(target, manifest);
        return manifest;
    }

    /// <summary>
    /// Start-time step (before any database is opened and before the update check): finishes or undoes an interrupted
    /// swap, then applies an armed restore. Answers what happened (null when nothing was pending). An armed restore is
    /// marked "applying" before anything changes; a start that finds it so never applies it again: the journal decides
    /// (completed → restored; undone → restore-failed, safe mode). When the swap cannot be finished or undone, every file
    /// stays and the update check starts the safe mode ("swap-pending").
    /// </summary>
    /// <param name="recoveredBefore">0.6.0: what <see cref="ResolvePaths"/> already recovered at this start, if anything.</param>
    /// <param name="ownerReset">0.6.1 (audit s40): AUTH_RESET_OWNER is set for this start. A restore whose secrets were opened
    /// is not applied when that reset is still to come (it runs after this step and would hit the backup's accounts).</param>
    public JsonObject? ApplyAtStart(Action<string>? log = null, string? recoveredBefore = null, bool ownerReset = false)
    {
        lock (_gate)
        {
            string? recovered;
            try { recovered = DatabaseSwap.Recover(Root, _database.Paths, ConfigurationRoot) ?? recoveredBefore; }
            catch (Exception error) when (CrashPoints.Handled(error))
            {
                log?.Invoke("An interrupted database swap could not be finished (" + error.GetType().Name + "); its files are kept.");
                return Result(new JsonObject { ["status"] = "swap-pending", ["error"] = Scrub(error.GetType().Name + ": " + error.Message),
                    ["message"] = "An interrupted database swap could not be finished; AutoSourcarr starts in safe mode." });
            }
            if (recovered is not null) log?.Invoke(recovered);
            var pending = PendingRestore();
            if (pending is null)
                return recovered is null ? null : Result(new JsonObject { ["status"] = "recovered", ["message"] = recovered });
            var stageId = UpgradeGuard.Text(pending, "stage_id") ?? "";
            var target = Path.Combine(Staged, stageId);
            var created = UpgradeGuard.Text(pending, "backup_created_at");
            JsonObject result;
            if (UpgradeGuard.Text(pending, "state") == "applying")
            {
                // The previous start was stopped while applying it: decide from what the journal did, never re-apply.
                var applied = recovered?.Contains("completed", StringComparison.Ordinal) == true
                    || recovered is null && (UpgradeGuard.Text(pending, "swap") == "done" || LiveMatches(target));
                if (applied)
                {
                    // 0.6.1 (SET-12): the accounts follow the swap; a start stopped between the two repeats that write.
                    try { ApplyOpenedSecrets(target, []); }
                    catch (Exception error) when (CrashPoints.Handled(error)) { log?.Invoke("The accounts of the restored backup could not be written (" + Scrub(error.Message) + "); this instance's accounts stay."); }
                    UpgradeGuard.NoteRestored(this);
                    result = new JsonObject { ["status"] = "restored", ["backup_created_at"] = created, ["pre_restore_backup"] = pending["pre_restore_backup"]?.DeepClone(),
                        ["kept_live_files"] = pending["kept_live_files"]?.DeepClone(),
                        ["message"] = "The backup from " + created + " was restored (the start that applied it was interrupted afterwards)." };
                }
                else if (recovered is null && UpgradeGuard.Text(pending, "pre_restore_backup") is null && UpgradeGuard.Text(pending, "kept_live_files") is null
                    && !DatabaseSwap.Pending(Root, _database.Paths, ConfigurationRoot))
                {
                    // 0.6.0: stopped while the pre-restore backup was being taken (minutes on a large instance): no journal,
                    // nothing set aside, nothing replaced. The restore failed, but the data is untouched, so the app starts
                    // normally instead of in safe mode (whose only way out took another full backup).
                    log?.Invoke("The armed restore of the backup from " + created + " was interrupted before anything was replaced; it was not applied.");
                    result = new JsonObject { ["status"] = "failed", ["backup_created_at"] = created,
                        ["message"] = "The restore of the backup from " + created + " was interrupted before anything was replaced; the databases and settings are as they were. Preview and apply it again to restore." };
                }
                else
                {
                    UpgradeGuard.WriteMarker(this, new JsonObject
                    {
                        ["status"] = "restore-failed", ["to_version"] = AppVersion, ["backup_id"] = pending["backup_id"]?.DeepClone(), ["at"] = Now(),
                        ["error"] = "The start that applied the restore of the backup from " + created + " was interrupted; the restore was undone.",
                    });
                    result = new JsonObject { ["status"] = "failed", ["backup_created_at"] = created,
                        ["message"] = "The restore of the backup from " + created + " was interrupted and undone; AutoSourcarr starts in safe mode." };
                }
                TryDelete(Path.Combine(Root, PendingFile));
                TryDeleteDirectory(target);
                return Result(result);
            }
            string? before = null, keptAs = null;
            try
            {
                if (!ValidId(stageId) || !Directory.Exists(target)) throw new BackupRefusedException("The armed backup is no longer staged.", 409);
                // 0.6.1 (audit s40): "this restore replaces the accounts" (or brings secrets back) was the choice of the owner
                // who opened the secrets. An armed restore waits for a restart, whenever that is; when the owner or the
                // owner's sign-in changed in between (a handover, a recovery, AUTH_RESET_OWNER), nothing of it is applied.
                if (OpenedSecrets(target) is { } armedSecrets && OwnerProblem(armedSecrets.State, ownerReset) is { } notOwner)
                {
                    TryDelete(Path.Combine(target, SecretsOpenFile));
                    throw new BackupRefusedException(notOwner, 409);
                }
                var manifest = Verify(target);
                var facts = CheckDatabases(target, manifest);
                byte[]? config = null;
                var configFile = Path.Combine(target, "settings", "config.json");
                IReadOnlyList<string> restoredSecrets = [], leftSecrets = [];
                if (File.Exists(configFile))
                {
                    var merged = MergedConfig(target, configFile);
                    restoredSecrets = merged.Restored; leftSecrets = merged.Left;
                    config = ConfigStore.Serialize(merged.Document);
                }
                // 0.6.0: the start loaded its settings before this step; the caller restarts when the restore changed them.
                var liveConfig = Path.Combine(ConfigurationRoot, ConfigStore.FileName);
                var settingsChanged = config is not null && !(File.Exists(liveConfig) && File.ReadAllBytes(liveConfig).AsSpan().SequenceEqual(config));
                pending["state"] = "applying";
                WriteAtomic(Path.Combine(Root, PendingFile), Encoding.UTF8.GetBytes(pending.ToJsonString()));
                CrashPoints.Reach("restore:applying");
                log?.Invoke("Applying the armed restore of the backup from " + created + ": taking a pre-restore backup.");
                string? unbacked = null;
                try { before = Create("pre-restore", "Before restoring the backup from " + created).Id; }
                catch (Exception error) when (CrashPoints.Handled(error) && LiveUnusable())
                {
                    // 0.6.0: a damaged or missing live database cannot be backed up, and it is exactly the case a restore is
                    // for. The live files are then not deleted after the swap but kept under this suffix as the fallback.
                    keptAs = DatabaseSwap.KeptPrefix + _clock.GetUtcNow().UtcDateTime.ToString("yyyyMMdd'T'HHmmss'Z'", CultureInfo.InvariantCulture);
                    unbacked = Scrub(error.GetType().Name + ": " + error.Message);
                    log?.Invoke("The pre-restore backup could not be taken because the live databases are damaged or missing (" + unbacked
                        + "); the restore continues and keeps the replaced files with the suffix " + keptAs + ".");
                }
                pending["pre_restore_backup"] = before;
                pending["kept_live_files"] = keptAs;
                WriteAtomic(Path.Combine(Root, PendingFile), Encoding.UTF8.GetBytes(pending.ToJsonString()));
                CrashPoints.Reach("restore:pre-restore");
                var incoming = BackupDatabases.Files.ToDictionary(item => item.Name,
                    item => facts.ContainsKey(item.Name) ? Path.Combine(target, "databases", item.Name) : null, StringComparer.Ordinal);
                DatabaseSwap.Swap(Root, _database.Paths, ConfigurationRoot, incoming, config, "restore", () =>
                {
                    foreach (var item in BackupDatabases.Files.Where(item => facts.ContainsKey(item.Name)))
                    {
                        var placed = BackupDatabases.Facts(BackupDatabases.PathOf(_database.Paths, item.File));
                        if (!placed.Intact || !placed.SameData(facts[item.Name]))
                            throw new BackupRefusedException(item.Name + " did not verify after it was put in place.", 409);
                        BackupDatabases.UseWal(BackupDatabases.PathOf(_database.Paths, item.File));
                    }
                }, keepOldAs: keptAs);
                pending["swap"] = "done";
                WriteAtomic(Path.Combine(Root, PendingFile), Encoding.UTF8.GetBytes(pending.ToJsonString()));
                CrashPoints.Reach("restore:swapped");
                // 0.6.1 (SET-12): the databases and config.json (with the secret settings) are in place; now the accounts.
                // A failure here does not undo the restore: this instance's accounts stay and the message says so.
                JsonObject? secrets = null; string? secretsError = null;
                try { secrets = ApplyOpenedSecrets(target, restoredSecrets); }
                catch (Exception error) when (CrashPoints.Handled(error)) { secretsError = Scrub(error.Message); log?.Invoke("The accounts of the restored backup could not be written (" + secretsError + "); this instance's accounts stay."); }
                UpgradeGuard.NoteRestored(this);
                var secretsText = secretsError is not null ? " The accounts of the backup could not be written (" + secretsError + "); this instance's accounts stay."
                    : secrets is null ? " Accounts, keys and secret settings of this instance were kept (the backup's were not opened with a recovery code)."
                    : (secrets["accounts"]!.GetValue<bool>() ? " The accounts, keys and " + restoredSecrets.Count.ToString(CultureInfo.InvariantCulture) + " secret settings of the backup were restored with a recovery code."
                    : " " + restoredSecrets.Count.ToString(CultureInfo.InvariantCulture) + " secret settings of the backup were restored with a recovery code; the accounts and keys of this instance were kept.")
                    + (leftSecrets.Count > 0 ? " " + leftSecrets.Count.ToString(CultureInfo.InvariantCulture) + " secrets that differ from the backup's were left as they are (not chosen): " + string.Join(", ", leftSecrets.Take(12)) + (leftSecrets.Count > 12 ? ", ..." : "") + "." : "");
                if (secrets is not null) secrets["left_as_they_are"] = Names(leftSecrets);
                result = new JsonObject
                {
                    ["status"] = "restored", ["backup_created_at"] = created, ["pre_restore_backup"] = before, ["settings_restored"] = config is not null,
                    ["settings_changed"] = settingsChanged, ["kept_live_files"] = keptAs, ["pre_restore_error"] = unbacked, ["secrets"] = secrets,
                    ["message"] = (keptAs is null ? "The backup from " + created + " was restored at this start. A backup of the state before it was kept."
                        : "The backup from " + created + " was restored at this start. No backup of the state before it could be taken, because the databases were damaged or missing; "
                          + "the replaced files are kept next to the databases (and config.json) with the suffix " + keptAs + ".") + secretsText,
                };
            }
            catch (Exception error) when (CrashPoints.Handled(error))
            {
                // An undo that failed too (DatabaseSwap keeps its journal) leaves files half-swapped: never claim "as they were".
                var halfSwapped = error is AggregateException || DatabaseSwap.Pending(Root, _database.Paths, ConfigurationRoot);
                result = new JsonObject
                {
                    ["status"] = halfSwapped ? "swap-pending" : "failed", ["backup_created_at"] = created, ["pre_restore_backup"] = before, ["error"] = Scrub(error.GetType().Name + ": " + error.Message),
                    ["message"] = halfSwapped
                        ? "The armed restore of the backup from " + created + " failed and could not be undone completely; the databases are kept as they are and AutoSourcarr starts in safe mode. Restore the backup taken before it, or ask for help."
                        : "The armed restore of the backup from " + created + " was not applied; the databases and settings are as they were.",
                };
                log?.Invoke((halfSwapped ? "The armed restore failed and its undo did not finish: " : "The armed restore failed and was undone: ") + Diagnostics.ErrorText.Of(error));
            }
            TryDelete(Path.Combine(Root, PendingFile));
            TryDeleteDirectory(target);
            return Result(result);
        }
    }

    /// <summary>0.6.0: the live catalogue is missing or empty, or a live database is damaged: no backup of it can be taken.</summary>
    private bool LiveUnusable()
    {
        foreach (var item in BackupDatabases.Files)
        {
            var path = BackupDatabases.PathOf(_database.Paths, item.File);
            if (!File.Exists(path) || new FileInfo(path).Length == 0) { if (item.File == DatabaseFile.Catalog) return true; continue; }
            try { if (!BackupDatabases.Facts(path).Intact) return true; }
            catch (SqliteException error) when (error.SqliteErrorCode is 11 or 26) { return true; } // SQLITE_CORRUPT, SQLITE_NOTADB
        }
        return false;
    }

    /// <summary>The live databases hold exactly the staged backup (a swap that finished just before a kill).</summary>
    private bool LiveMatches(string target)
    {
        try
        {
            if (!Directory.Exists(target)) return false;
            var manifest = JsonNode.Parse(File.ReadAllBytes(Path.Combine(target, "manifest.json")))!.AsObject();
            var facts = CheckDatabases(target, manifest);
            return facts.Count > 0 && facts.All(pair => BackupDatabases.Files.First(item => item.Name == pair.Key) is var item
                && File.Exists(BackupDatabases.PathOf(_database.Paths, item.File)) && BackupDatabases.Facts(BackupDatabases.PathOf(_database.Paths, item.File)).SameData(pair.Value));
        }
        catch (Exception error) when (CrashPoints.Handled(error)) { _ = error; return false; }
    }

    private JsonObject Result(JsonObject result)
    {
        result["at"] = Now(); result["dismissed"] = false;
        WriteAtomic(Path.Combine(Root, ResultFile), Encoding.UTF8.GetBytes(result.ToJsonString()));
        return result;
    }

    /// <summary>The result of the last restore at start, until dismissed.</summary>
    public JsonObject? RestoreNotice()
    {
        var path = Path.Combine(Root, ResultFile);
        try { return File.Exists(path) && JsonNode.Parse(File.ReadAllText(path)) is JsonObject row && row["dismissed"]?.GetValue<bool>() != true ? row : null; }
        catch (Exception error) when (error is JsonException or IOException) { _ = error; return null; }
    }

    public bool DismissRestoreNotice()
    {
        var row = RestoreNotice();
        if (row is null) return false;
        row["dismissed"] = true;
        WriteAtomic(Path.Combine(Root, ResultFile), Encoding.UTF8.GetBytes(row.ToJsonString()));
        return true;
    }

    // ---- helpers ----------------------------------------------------------------------------------------------

    internal static string Sha256File(string path)
    {
        using var stream = File.OpenRead(path);
        return Convert.ToHexStringLower(SHA256.HashData(stream));
    }

    internal static void WriteAtomic(string path, byte[] data)
    {
        var temporary = path + ".pending";
        using (var stream = new FileStream(temporary, FileMode.Create, FileAccess.Write, FileShare.None))
        {
            stream.Write(data);
            stream.Flush(flushToDisk: true);
        }
        File.Move(temporary, path, overwrite: true);
        Private(path);
    }

    private static void Private(string path)
    {
        if (!OperatingSystem.IsWindows()) File.SetUnixFileMode(path, UnixFileMode.UserRead | UnixFileMode.UserWrite);
    }

    private static void TryDelete(string path)
    {
        try { File.Delete(path); }
        catch (IOException) { }
        catch (UnauthorizedAccessException) { }
    }

    internal static void TryDeleteDirectory(string path)
    {
        try { if (Directory.Exists(path)) Directory.Delete(path, recursive: true); }
        catch (IOException) { }
        catch (UnauthorizedAccessException) { }
    }
}

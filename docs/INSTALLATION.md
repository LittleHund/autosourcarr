# Installation

[Back to the overview](../README.md) · [User guide](USER_GUIDE.md)

**Previous version (rollback).** These instructions describe the Python **0.4.x** app
(0.4.5), which builds a local Docker image from `autosourcarr/`. For the current release
**0.5.0** see [Install 0.5.0](../README.md#install-050), [TrueNAS 0.5.0](../TRUENAS.md#050-current-release)
and [Upgrade from 0.4.x](upgrade-from-0.4.md).

## Docker Compose

You need Docker Compose and persistent storage. The standard stack contains
AutoSourcarr plus the main Suwayomi server used for your library. AutoSourcarr's
source engine, reader builder and repair tools run inside its own container.

1. Extract the complete project and open its directory containing `VERSION` and
   [docker-compose.yml](../docker-compose.yml).
2. Copy [.env.example](../.env.example) to `.env`. Set `DATA_ROOT` and
   `AUTOSOURCARR_CONFIG_ROOT` to your persistent host directories.
3. For a **new installation**, copy
   [config/autosourcarr.env.example](../config/autosourcarr.env.example) and
   [config/source-host.env.example](../config/source-host.env.example) into that
   config directory, removing `.example` from their names. Make the retained
   config/data/source directories writable by UID/GID **568**. For an existing
   installation, retain its active files and mounts.
4. Set the reader and main-server URLs in `autosourcarr.env`. The shared-network
   defaults are `AUTOSOURCARR_INTERNAL_URL=http://autosourcarr:8282` and
   `MAIN_SUWAYOMI_URL=http://suwayomi:30058`. For Android, also configure the public
   URL and reader token described below.
5. Start the stack:

   ```bash
   docker compose up -d
   ```

Open `http://YOUR-SERVER:8282` using the port you configured. Complete the setup
wizard. **Settings** edits the retained configuration; see the
[configuration reference](../config/README.md) for precedence and storage details.

Current AI source execution requires a passing isolation check. Read
[repair host permissions](../security/repair-host-setup.md) before enabling a
custom AppArmor policy. The current release can require scoped host permissions;
successful app startup or AI sign-in does not prove repair readiness.

## TrueNAS

Use [docker-compose.truenas.yml](../docker-compose.truenas.yml) with
**Apps → Install via YAML**. Change its source, config and data paths to your
actual retained datasets. It builds `autosourcarr:local` on Save/Redeploy.

For dataset layout, existing-stack integration, port mappings and troubleshooting,
see [TrueNAS deployment](../TRUENAS.md#recommended-dataset-layout). That document
also retains older upgrade notes; use this guide and the current changelog for
the current release. Do not copy an old helper-service deployment over a current
integrated installation.

If you already have a main Suwayomi server, connect AutoSourcarr to it rather than
creating a second library. Each separate AutoSourcarr instance needs its own
config, data, installed sources and source-engine profile.

## Sources and readers

1. Open **Sources → Repositories** to manage Keiyoushi or other repositories.
   Use the UI's apply/restart action when prompted.
2. Install extensions through **Sources → Discover**, then choose languages,
   source priority and the separate Search/Chapters switches under Installed.
3. Use **Sources → Open WebView** for a source that needs browser interaction.
4. Open **Status → Build extensions** and download the resulting reader files.

| Reader | File | Address used |
| --- | --- | --- |
| Main Suwayomi | JAR, installed through Suwayomi's external-extension facility | `AUTOSOURCARR_INTERNAL_URL`, reachable from the main server |
| Mihon/Tachiyomi-compatible Android client | APK | `AUTOSOURCARR_PUBLIC_URL`, reachable from the device, with its reader API token |

Browse **AutoSourcarr** in your main reader after installing its extension. The
integrated source engine does not need its own manga library.

Changing a URL or reader token requires rebuilding and reinstalling the reader
artifact. Keep the persistent `/config/.extension-signing/` directory: Android
updates need the same signing identity. A different old signing certificate can
cause `INSTALL_FAILED_UPDATE_INCOMPATIBLE`; back up the old identity before
considering an uninstall/reinstall.

The legacy external build commands remain `bash extension/build.sh` on
Linux/macOS, or `.\extension\build.ps1` in Windows PowerShell with Docker Desktop.
The integrated Web UI is the normal build path.

## Android and remote access

Docker's `http://autosourcarr:8282` service name is not an address an Android device
can resolve. Configure a LAN URL or your authenticated HTTPS hostname:

```dotenv
AUTOSOURCARR_INTERNAL_URL=http://autosourcarr:8282
AUTOSOURCARR_PUBLIC_URL=https://autosourcarr.example.com
AUTOSOURCARR_READER_API_TOKEN=<random-secret>
```

Generate a reader token with `openssl rand -hex 32`, save it in your retained
configuration, restart the instance and rebuild the Android APK. The token is
sent as `X-AutoSourcarr-API-Key` on reader requests.

With Authelia, place this narrow reader rule before your normal authenticated UI
rule. The reader API still requires AutoSourcarr's token:

```yaml
access_control:
  rules:
    - domain: autosourcarr.example.com
      resources:
        - '^/api/reader/v1([/?].*)?$'
      policy: bypass
    - domain: autosourcarr.example.com
      policy: two_factor
```

Do not bypass `/api/v1/`, `/api/admin/`, `/` or the entire hostname. Reader access
allows only authenticated GET/HEAD requests. Do not expose the raw app or source
engine port directly to the Internet. An optional `ADMIN_TOKEN` also protects the
admin API; it does not replace network access control.

## Upgrading and backups

Take a consistent stopped-instance backup before replacing source files or
rebuilding. Preserve:

- Active env/config files and `/config/.extension-signing/`.
- Both `catalog.sqlite` and `chapter-origins.sqlite`, including their consistent
  SQLite state. Keep the separately mounted database directory if configured.
- The whole persistent `/data`, source-engine profile and reader/library storage,
  including downloads, retained code and repair rollback workspaces.

Replace the project source with the complete new release while retaining those
mounts and files, rebuild/redeploy the existing image, and refresh the browser.
Rebuild the reader extension when the release requires it. Restarting an older
image alone does not load changed source files.

AutoSourcarr keeps its own backups under **Settings → Backup & tools → Backup & restore**, in
`instance-backups/` of the data folder. A backup is of one of four kinds:

- **Manual**: created there by you, optionally with a passphrase; up to 10, kept
  until you delete them.
- **Scheduled** (0.6.1): one a day at a set time when switched on (off by
  default). After each one, older scheduled backups are deleted so that the newest
  7 daily and 4 weekly ones remain (the weekly one is Sunday's; a number of
  monthly ones can be kept too). The numbers, the time and the weekday are set in
  the same place or with the `BACKUP_SCHEDULE_*` variables in
  [settings](settings.md). The time follows `TZ`. A run missed while the app was
  off is made once after the start; it waits while a restore, a reset or another
  backup runs, and is skipped with a message when the data folder is nearly full.
  Scheduled backups have no passphrase.
- **Automatic (before update)** and **Before a restore**: made by the app itself;
  the newest 3 of each are kept.

Only scheduled backups are removed by the schedule. No backup contains
downloaded chapters, cookies or `config.key`, and they are stored next to the
data they protect: keep a copy elsewhere as well.

Accounts, keys and secret settings (passwords and API keys of connections) are
left out of a backup unless the instance has **recovery codes** (0.6.1). The
owner makes them under **Settings → Backup & tools → Backup & restore → Recovery codes**: 8 codes,
shown to the owner only. From then on every backup, of every kind, carries those
secrets in encrypted form, and any one code opens them at a restore; without a
code the restore leaves them out, exactly as before.

- **Moving to a new machine:** install AutoSourcarr there, create the first
  owner, open Backup & restore, check the backup file and enter one recovery
  code. Tick "replace the accounts and keys" to bring the accounts, reader keys,
  script keys and the admin token along; you then sign in with an account from
  the backup. The sign-in settings (`AUTH_METHOD` and the proxy settings) always
  stay as they are on the new machine. A new machine without codes takes over
  the codes of the backup.
- **Keep the codes outside the server** (a password manager, or on paper). A
  backup file together with one code gives its secrets to whoever has both.
- **Regenerate** makes new codes. The backups kept by AutoSourcarr are updated to
  open with the new codes; a copy you downloaded earlier still needs the old
  ones. **Lock** hides the codes (no view, download or regenerate) until the
  owner unlocks them with their password; backups are still made.
- A recovery code also sets a new owner password on the login page ("Owner
  recovery"), which switches the owner's two-factor sign-in off. Every use of the
  codes is written to the security log and the decision log with the account.
- Backups with a secrets part are format 4; AutoSourcarr 0.6.0 and older refuse
  them. Backups made without codes stay format 3.

Encrypted instance backups are replacement restores for their original application
version and paths. Restore an older backup using that version first, then upgrade.
Do not bypass restore checks or open upgraded data with an older application.
**Database sharing** is a separate, additive catalogue exchange, not a backup
restore. See the [user guide](USER_GUIDE.md#sharing-catalogues).

The default app DB files are `/data/catalog.sqlite` and
`/data/chapter-origins.sqlite`. To relocate them, first mount persistent storage,
then use **Settings → Configuration → Database storage → Move databases**.
AutoSourcarr stages and validates SQLite backups before switching. Keep its old
files until the new location survives a redeploy. Copying only live main SQLite
files can omit committed WAL data.

See [CHANGELOG](../CHANGELOG.md) for release-specific steps and validation limits.

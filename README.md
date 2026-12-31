<p align="center">
  <img src="autosourcarr/app/static/icons/app-icon-192.png" width="96" height="96" alt="AutoSourcarr logo">
</p>

# AutoSourcarr

AutoSourcarr brings manga and similar media from multiple sources together in one
catalogue. Browse, match titles and choose chapter sources through the Web UI to
create one big, complete library.

Use AutoSourcarr as its own source for Tachiyomi/Mihon, or use it as a downloader
for your own Komga/Suwayomi servers.

**This is the Blood line: blood-0.1.0** (not released yet; see the [changelog](CHANGELOG.md)) · **Last all-C# release:
0.6.2** (C#/.NET 10) · [Install](#install-050) (the steps written for 0.5.0 apply to every later version of both lines) ·
[Upgrade from 0.4.x](docs/upgrade-from-0.4.md) · [User guide](docs/USER_GUIDE.md) · [Changelog](CHANGELOG.md)

AutoSourcarr has two version series. The published image is `ghcr.io/littlehund/autosourcarr` for both; the tag
chooses the line:

| Line | What it is | Versions | Image tags | Code |
| --- | --- | --- | --- | --- |
| Blood | The app being moved from C# to [Blood](https://blood-lang.org) piece by piece ([what is in Blood](blood/README.md)) | `blood-0.1.0`, counted from 0.1.0 again | `blood-0.1.0` (fixed), `blood-latest` (moving) | this branch |
| All-C# | The app as it was up to 0.6.2 | plain numbers, last `0.6.2` | `0.6.2` (fixed), `latest` (moving) | branch `csharp-backup` |

**`latest` still means the all-C# line** and never becomes a Blood image: to run the Blood line, name `blood-latest`
or a fixed `blood-X.Y.Z` in your Compose file. Both lines use the same folders, settings and databases; a backup made
by 0.5.x–0.6.2 restores into the Blood line. The update notice only announces releases of the line you run.

## Features

- Search multiple Mihon/Keiyoushi-compatible sources from one place.
- Combine matching titles and chapters, with manual control over matches and editions.
- Manage your Suwayomi library, imports, missing chapters and download queue.
- Keep galleries separate or combine them as chapters, with rules for each source.
- Check source health and manage AI-assisted repairs with retained code and rollback.
- Share catalogue entries and saved decisions between instances without a central server.
- Export and import matching rules as a small versioned profile file, with a preview before anything changes.
- Back up your instance and download redacted diagnostic logs from the Web UI.
- Get told by Discord, webhook, email or push to your own phone when a task, update, restore or source needs you.
- Install it on a phone or tablet as an app (home screen, full-screen, own icon); needs your https address, no app store.

## Install 0.5.0

0.5.0 is one image (`docker/Dockerfile`, built from the project folder) with the source host, WebView, repair
runner, reader extension repository and Web UI inside. A main Suwayomi is optional. Coming from 0.4.x? Follow
[Upgrade from 0.4.x](docs/upgrade-from-0.4.md) first.

1. Copy [docker-compose.0.5.0.yml](docker-compose.0.5.0.yml) and change its paths to your datasets (coming from
   0.4.x: the new datasets filled by the migration tool, never the 0.4.x ones). Mounts:
   `/data` (databases, source host, covers), `/config` (`config.json`, `config.key`, accounts) and, optionally,
   your library or old downloads (read-only). Delete the `private-*` services for a single instance.
2. Give UID/GID **568:568** the data and config folders. The image runs as 568:568 without a Docker socket or
   helper services. Keep `restart: unless-stopped`: the app exits with code 75 when it restarts itself.
3. Start it (`docker compose -f docker-compose.0.5.0.yml up -d`; on TrueNAS: **Apps → Install via YAML**) and open
   `http://YOUR-SERVER:8282`. The first-boot setup opens by itself and saves to `config.json`; an old `/config/autosourcarr.env` is converted
   on first start and kept as a backup.
4. Install your sources under **Sources**. Connect your own Suwayomi under **Settings → Connections** if you use one.
5. Readers: create a reader key per phone (**Settings → Security**, or the reader step of the first-boot setup).
   Two cards appear, each with a QR code to scan and a link to tap when you are on the phone itself:
   "Add AutoSourcarr to Mihon" opens a page that adds the extension repository
   `https://<your address>/api/reader/repo/index.min.json` (with a button for older Mihon and forks); install
   AutoSourcarr from Browse → Extensions; then "Address and key" opens the "Connect Mihon" page. Its button hands the
   server address and the key to the extension: Mihon shows which server it would connect to and saves only after
   you open that entry and tap "Confirm", so nothing has to be typed. For a key you already have, paste it under
   **System → Status → Reader setup** to get the same cards.
   Readers that used the 0.4.x extension install it again from this repository.

Behind a reverse proxy ([Authelia](docs/reverse-proxy/authelia.md), [Nginx Proxy Manager](docs/reverse-proxy/nginx-proxy-manager.md)):

- keep the reader rule `^/api/reader/v1([/?].*)?$` (bypass; AutoSourcarr checks the reader key);
- add a GET/HEAD-only bypass for the public repository files under `/api/reader/repo/`; since 0.6.1 it also
  serves the two pages for phones (`add`, `connect`): add them to a rule written before 0.6.1;
- with external sign-in (Authelia `Remote-User`), set `AUTH_TRUSTED_PROXIES` to the proxy's address or Docker
  network, otherwise sign-in through the proxy is refused. The word `gateway` stands for this container's default
  gateway (Status shows the address found); it fits a proxy on the Docker host and is wrong when people you do not
  trust can reach the published port;
- optional `AUTH_PROXY_SECRET`: the proxy must also send the header `X-AutoSourcarr-Proxy-Secret` with this value,
  so another container or an installed extension on a trusted address is not believed;
- optional `AUTH_FALLBACK_METHOD=forms`: requests that do not come from the proxy (the LAN address and port) get the
  login page and a local account instead of being refused; `AUTH_LOCAL_NETWORKS` limits which addresses get it.
  All four are explained in [Authelia](docs/reverse-proxy/authelia.md) and the [settings reference](docs/settings.md).
- installing the app on a phone and push notifications (0.6.1) need no new proxy rule: the signed-in browser fetches
  `/manifest.webmanifest`, `/app-icon/...` and `/service-worker.js` through your normal rule. They need the https
  address in `AUTOSOURCARR_PUBLIC_URL` and, for push, outbound HTTPS from the container to the browser makers' push
  services. `PUSH_ENABLED=false` switches push off.
- guests (0.6.2) need no new proxy rule and no bypass: with external sign-in the guests are the members of
  `AUTH_GUEST_GROUPS`, signed in at the portal like everyone else. Never bypass `/guest/join` or
  `/api/v1/guests/`: invite links are for the address that shows AutoSourcarr's own login page.

Two-factor sign-in (0.6.1, optional, per account): **Settings → Security → Two-factor sign-in**. Scan the code with an
authenticator app, enter the first 6-digit code, and keep the 8 recovery codes that are shown once. From then on the
login page asks for the password and then for a code (or a recovery code, each once). It belongs to the login page
(`AUTH_METHOD=forms`, and the login page of `AUTH_FALLBACK_METHOD=forms`); with `basic` an account that has it on is
refused, and with external sign-in the sign-in portal's own two-factor applies. Keys for scripts and reader devices are
not affected. Lost phone and codes: the owner switches it off for another account under **Accounts**; for the owner's
own account use one of the instance's backup recovery codes on the login page ("Owner recovery", see below), or start
once with `AUTH_RESET_OWNER=true` (clears the owner's password and two-factor, keeps all data).

Guests (0.6.2, optional, off by default): people who may look at the catalogue and ask for titles. The owner sets
`GUEST_ACCESS=invite` (Settings → Application settings → Security); then an admin makes an invite per person or
device under **Settings → Security → Guests** and gives out its link or QR code. The link works once, for 7 days;
opening it makes that device a guest (a cookie on the device, no account, no password). There is no open "guest"
button. A guest device that is not used for `GUEST_TOKEN_IDLE_DAYS` (default 30) is removed; an admin can revoke a
device or a whole invite at any time, and `GUEST_ACCESS=off` ends all of them at once, for good. Guests read the
catalogue list, entries, chapter lists and covers from cached copies, so many guests do not slow the app down; they
cannot start a refresh, change the queue or matches, or read settings. A guest never gets a reader key for Mihon by
themselves: an admin makes one under **Keys**. A guest can mark a chapter or an entry as incorrect (at most
`GUEST_REPORTS_PER_DAY` new reports in 24 hours, default 20, 0 = off; admins change it, not a script key); a report changes nothing until an admin
confirms or dismisses it ([User guide: Reports from guests](docs/USER_GUIDE.md#reports-from-guests-062)). Invite links belong to the login page (`AUTH_METHOD=forms`, and the
login page of `AUTH_FALLBACK_METHOD=forms`); with external sign-in the portal's guests are the members of
`AUTH_GUEST_GROUPS`, and with `basic` there are no invites. Guest invites and devices are never in a backup: after a
restore with the accounts, make new invites.
Guest pages (0.6.2): a guest never sees the admin pages. A guest gets a Catalogue (list, search, entry page with
chapters and sources), **Request a title**, **Mark as incorrect** on entries and chapters, **My requests and reports**
and **This device** (sign out, or sign in with an account). Admins decide under **Activity → Requests** and
**Activity → Reports**, each with a count in the sidebar ([User guide: What a guest sees](docs/USER_GUIDE.md#what-a-guest-sees-062)).

Guest votes on duplicates (0.6.2, server side only: the voting, quick-review and find-and-merge pages come in a
later version, until then this works through the API): a guest sees the duplicates list and votes +1 (the same work) or -1 (different
works) per pair, one vote per guest that they can change, and can suggest a pair on the find-and-merge page
(`GUEST_VOTES`, default on). A vote never merges anything: an admin decides under **Duplicates**, which closes voting
for that pair and writes the votes into the decision log. Admins are told once when a pair reaches
`GUEST_VOTE_NOTIFY_SCORE` (default 5); a pair at minus `GUEST_VOTE_DIFFERENT_SCORE` (default 3) or lower is marked
"probably different". With `GUEST_LIVE_SEARCH` (default on) a guest can search one title on one source; that runs as
a background job of the lowest priority, its answer is shared for six hours, and each search counts as one title
against `GUEST_REQUEST_LIMIT`. Votes are in the catalogue database: they are part of a backup and stay through a
database reset ([User guide: Votes on duplicates](docs/USER_GUIDE.md#votes-on-duplicates-and-find-and-merge-062)).

Guest requests (0.6.2, like Overseerr for Sonarr): a guest can ask for titles, by typing them or by sending a Mihon
or Tachiyomi backup. That only stores requests; nothing is searched or imported until an admin approves a request
(it then runs as a normal backup import with that admin as its actor) or declines it. Several guests asking for the
same title share one request, and a declined title is not queued again for the same guest. `GUEST_REQUEST_LIMIT`
(default 20) titles per `GUEST_REQUEST_LIMIT_DAYS` (default 7) per guest; `GUEST_REQUEST_LIMITS` sets other limits
per guest identity or group (`authelia:sam=50, group:family=10`, 0 = no limit; identities are shown in the Guests
and Requests lists, plain names are refused); `GUEST_REQUEST_AUTO_APPROVE` names guests whose requests
skip the queue (the import still accepts a title only by its own automatic rules, never below the 0.94 title floor;
the rest waits for an admin under Imports); `GUEST_REQUEST_AUTO_APPROVE_UNLIMITED` (default on) frees them from the
limit; `GUEST_REQUESTS=false` switches requests off. Admins change these (not a script key), in Settings or as
Compose variables. Requests are part of a backup (they are in the catalogue database) and are kept over a reset.
A guest's request carries the title, people, description and genres only (never a source or an address from the
guest's file); guests follow their requests under "My requests and reports" (`/api/v1/guest/mine`); finished requests
are kept like finished reports, the newest 2,000 of the last 180 days, and open ones are never removed.
The owner can also hand ownership to an admin on the same page (**Hand over ownership**): that admin confirms with
their own password within 15 minutes, then they are the owner and the old owner is an admin. With external sign-in
the owner is the account named in `AUTH_OWNER_EXTERNAL_USER` instead.

Backup recovery codes (0.6.1, optional, owner only): **Settings → Backup & tools → Backup & restore → Recovery codes**. The owner
generates 8 codes; from then on every backup also carries the accounts, keys and secret settings in encrypted form, and
any one code opens them at a restore, so a move to a new machine keeps them (install, create the first owner, restore
the backup, enter a code). Without codes, and without entering one, a backup and a restore leave the secrets out as
before. The owner can view and download the codes again, regenerate them (the backups kept by AutoSourcarr follow;
copies downloaded earlier still need the old codes) or lock them. One code also sets a new owner password on the
login page (**Owner recovery**) and switches the owner's two-factor sign-in off. Keep the codes outside the server.

### Previous version (rollback): 0.4.5

The Python 0.4.5 app (`autosourcarr/`, its own `autosourcarr/VERSION`) stays in the project unchanged until the
0.5.0 deploy is confirmed. It builds its image from source with `docker-compose.yml` / `docker-compose.truenas.yml`;
see the [0.4.x installation guide](docs/INSTALLATION.md). Rollback: 0.5.0 runs on **new** datasets filled by the migration tool; the 0.4.x datasets stay untouched. To go back, stop 0.5.0 and start 0.4.5 with its old Compose file on the original 0.4.x datasets. Never point 0.4.x at the 0.5.0 folders: the 0.5.0 database migrations are forward-only, and 0.4.5 never reads `config.json` (it reads only `autosourcarr.env` and `source-host.env`), so everything changed in 0.5.0 would silently be missing. Decisions made in 0.5.0 after the switch are not in the 0.4.x data.

1. Follow the [Docker Compose / TrueNAS installation guide](docs/INSTALLATION.md).
2. Open the Web UI, complete setup and install your sources under **Sources**.
3. Build the reader extension under **Status → Build extensions** and install the
   JAR in Suwayomi or the APK in a compatible Android reader.

## Documentation

| Topic | Guide |
| --- | --- |
| Install 0.5.0 | [Install 0.5.0](#install-050), [docker-compose.0.5.0.yml](docker-compose.0.5.0.yml) |
| Upgrade from 0.4.x | [Upgrade from 0.4.x](docs/upgrade-from-0.4.md) |
| Reverse proxy (Authelia, Nginx Proxy Manager) | [Authelia](docs/reverse-proxy/authelia.md), [NPM](docs/reverse-proxy/nginx-proxy-manager.md) |
| 0.5.0 settings reference | [Settings](docs/settings.md) |
| Install 0.4.5 (rollback) | [Installation (0.4.x)](docs/INSTALLATION.md) |
| Matching, galleries, health, repairs and sharing | [User guide](docs/USER_GUIDE.md) |
| Notifications (Discord, webhook, email; webhook body) | [User guide: Notifications](docs/USER_GUIDE.md#notifications) |
| Install as an app on a phone or tablet, push notifications | [User guide: Install as an app, and push](docs/USER_GUIDE.md#install-as-an-app-and-push-061-new) |
| Persistent settings and storage | [Configuration](config/README.md) |
| Repair isolation requirements | [Host permissions](security/repair-host-setup.md) |
| TrueNAS deployment details | [TrueNAS](TRUENAS.md#recommended-dataset-layout) |
| Changes and known verification limits | [Changelog](CHANGELOG.md) |

## Development

Run from the project directory (.NET 10 SDK, Node, Python with the pinned test dependencies, and for the matching
core Blood 0.0.26 with Clang, see [blood/README.md](blood/README.md)):

```bash
sh blood/build.sh   # the matching core library; the tests do not build without it
dotnet restore --locked-mode && dotnet build -c Release
dotnet run -c Release --project tests/AutoSourcarr.Tests
node scripts/bundle-ui.mjs --check
python scripts/print-compatibility.py --check
bash scripts/check-project.sh
```

The 0.5.0 backend is C#/.NET 10 with SQLite (`src/`), the source host and reader extension use Kotlin, and the Web UI
uses JavaScript. The Python 0.4.5 backend (`autosourcarr/app`, tests in `autosourcarr/tests`) stays until the
0.5.0 deploy is confirmed. Full runtime checks require Linux and the image's JVM/build tools. See the changelog for
checks that remain unverified.

## Support and security

For a problem report, include your version, reproduction steps and the redacted file
from **System → Status → Download diagnostic logs**. Review the file before sharing it in
[GitHub Issues](https://github.com/LittleHund/autosourcarr/issues).

Keep remote access behind an authenticated reverse proxy or VPN. Readers use a device key
(0.5.0 and later: **Settings → Security**; 0.4.5: `AUTOSOURCARR_READER_API_TOKEN`); with Authelia, use `policy: bypass` only for
`^/api/reader/v1([/?].*)?$` and, in 0.5.0, the GET/HEAD repository files under `/api/reader/repo/`.
Do not bypass `/api/v1/` or the whole application. See [Authelia](docs/reverse-proxy/authelia.md) for the full example.

## License

[MIT](LICENSE). Third-party components retain their own licenses.

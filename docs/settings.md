# AutoSourcarr settings

Generated from the settings schema (`src/AutoSourcarr.Core/Settings`); do not edit by hand. CI regenerates this file and fails when it differs.

Settings are stored in `config.json` in the config folder and edited on the Settings page or in the setup. Secrets are stored encrypted with `config.key`; keep both files together in backups.

## Compose overrides

Any setting can be set by an environment variable with the same name in Compose. A Compose variable wins over the built-in default and over values in `config.json` that you never changed in the app; a value you saved on the Settings page or in the setup wins over Compose (as wizard values did in 0.4.x), and the Settings page shows which settings Compose currently decides. Use the page's *Use default* to hand a setting back to Compose. Settings marked *Compose only* can only be set in Compose, because they name container folders or identities. Keep Compose small: set only the variables marked *Compose* or *Compose only*, and remove the old `env_file:` line once `autosourcarr.env` has been converted.

Precedence, lowest first: built-in default, `config.json`, Compose environment variable, value saved in the app.

## Runtime

| Variable | Type | Default | Description | Compose | Wizard step |
| --- | --- | --- | --- | --- | --- |
| `APP_ICON` | choice (classic, gold, gear10) | `classic` | The icon AutoSourcarr shows in the browser tab, on a phone's home screen and on its own pages: classic (book and star, the default), gold (gold gear) or gear10 (blue gear). In the app you choose it from the pictures on the Customization tab of Settings, and the change shows at once. |  |  |
| `APP_SERVICES_MODE` | choice (integrated, external) | `external` | integrated runs the bundled helper services inside this container; external keeps separately deployed helpers (0.4.x layouts). | Compose only |  |
| `DATABASE_DIR` | path | empty | Folder for the SQLite databases. Empty uses the data folder. Set it in Compose only, pointing at a mounted folder that already holds the databases; moving them from the app arrives with the new data layer (conversion phase 2). | Compose only |  |
| `DATA_DIR` | path | `/data` | Folder inside the container for covers, caches and runtime data. Mount it as a persistent volume. | Compose only |  |
| `LIBRARY_DIR` | path | empty | Folder for AutoSourcarr's own CBZ library when it runs without a main Suwayomi (Series/Chapter.cbz with cover.jpg, details.json and ComicInfo.xml, readable by Mihon local source, Kavita and Komga). Empty uses library inside the data folder. Mount it as a volume to share it with a reader server. | Compose only |  |
| `NOTIFICATIONS_ENABLED` | boolean | `true` | Send notifications for the events each admin chose on the Notifications tab of Settings, through the Discord, webhook and email connections under Connections. Off stops every message; nothing is queued while it is off. |  |  |
| `NOTIFICATION_GROUP_SECONDS` | integer | `300` | Equal events inside this many seconds become one notification with a count (10 to 86400; the default is 300, five minutes). A non-urgent notification is sent when this time has passed; an urgent one is sent at once. |  |  |
| `NOTIFICATION_QUIET_HOURS` | text | empty | Quiet hours for users who set none of their own, as two times in the server's time zone, for example 22:00-07:00. Non-urgent notifications wait and are sent together when the quiet hours end; urgent ones (many failed sign-ins, a failed update, a failed restore) are sent at once. Empty means no quiet hours. |  |  |
| `PUSH_ENABLED` | boolean | `true` | Push notifications to your own phone, tablet or browser (new in 0.6.1), switched on per device under Settings, Notifications, "This device". They need the https address of AutoSourcarr and outbound HTTPS from the server to the browser makers' push services (Google, Mozilla, Apple, Microsoft). Off sends no push message, lists no devices and removes the small service worker from browsers at their next visit; installing the app to a home screen keeps working. |  |  |
| `SETTINGS_CONFIG_DIR` | path | `/config` | Folder inside the container that holds config.json, config.key and setup state. Mount it as a persistent volume. | Compose only |  |
| `SOURCE_ENGINE_GID` | integer | `0` | Group ID the source engine runs as. 0 picks the group of the existing source folder. | Compose only |  |
| `SOURCE_ENGINE_MODE` | choice (integrated, external) | `integrated` | integrated runs sources inside this image; external uses a separate source host (rollback and development only). | Compose only |  |
| `SOURCE_ENGINE_UID` | integer | `0` | User ID the source engine runs as. 0 picks the owner of the existing source folder (TrueNAS often uses 568). | Compose only |  |
| `TZ` | text | `Europe/Amsterdam` | Used for readable times and scheduled work. Example: Europe/Amsterdam. | Compose | library |
| `UPDATE_CHECK_ENABLED` | boolean | `true` | Look for a newer published AutoSourcarr version and show what changed. The check asks ghcr.io for the version list (and GitHub for the changes when a new version appears); nothing about your instance is sent. |  |  |
| `UPDATE_CHECK_MINUTES` | integer | `5` | Minutes between two update checks (1 to 10080). A check is two small requests. |  |  |
| `UPDATE_IMAGE_TAG` | choice (auto, latest, pinned) | `auto` | How your Compose file names the image, so the update notice says what to do: latest (restart to update), pinned (a fixed version such as 0.5.4: change the tag) or auto (shows both). |  |  |

## Security

| Variable | Type | Default | Description | Compose | Wizard step |
| --- | --- | --- | --- | --- | --- |
| `ADMIN_TOKEN` | secret | — | Optional protection for administrative actions. After a restart, the app asks for the new token. Keep a copy before saving; this is separate from the reader key. |  | access |
| `AUTHELIA_BROWSER_URL` | url | empty | Optional link to your Authelia or other authentication portal. Sign in there; AutoSourcarr does not store that account password. |  | access |
| `AUTH_ADMIN_GROUPS` | text | `admins` | External sign-in: comma-separated provider groups whose members get the admin role (for example admins). Groups never make someone the owner. |  |  |
| `AUTH_FALLBACK_METHOD` | choice (none, forms) | `none` | External sign-in only: what a request gets that did not come from a trusted proxy, for example when you open the app at its LAN address and port. none (the default): it is refused. forms: it gets the login page and signs in with a local account and password, exactly as with forms sign-in; requests from the trusted proxy keep external sign-in and never use a login-page session. Identity headers are ignored on every request that is not from a trusted proxy, with or without this. The owner sets their password under Settings > Security while signed in through the sign-in portal; other people use accounts the owner adds there. Everyone who can reach the port can then try passwords on the login page (attempts are slowed and logged); AUTH_LOCAL_NETWORKS limits who gets it. |  | access |
| `AUTH_GROUPS_HEADER` | text | empty | External sign-in: the header your sign-in proxy sends the user's groups in (Authelia: Remote-Groups, the default). Set it whenever you change the user header (AUTHELIA_USER_HEADER) for another proxy; that proxy must set or remove this header, otherwise a user could send it and name their own groups. |  |  |
| `AUTH_GUEST_GROUPS` | text | empty | External sign-in: comma-separated provider groups whose members get the read-only guest role. Leave empty to refuse users who are in no admin group. |  |  |
| `AUTH_LOCAL_NETWORKS` | text | empty | With AUTH_FALLBACK_METHOD=forms: the addresses that get the login page, as comma-separated IPs or CIDR ranges, for example 192.168.1.0/24. Other addresses are refused as without the fallback. Empty (the default): every address that is not a trusted proxy. |  | access |
| `AUTH_METHOD` | choice (forms, basic, external) | `forms` | How people sign in: forms (login page, the default), basic (the browser's sign-in pop-up) or external (a sign-in proxy such as Authelia sends the user name and groups in headers). API keys and the admin token work with every method. Two-factor sign-in (Settings > Security, 0.6.1) belongs to the login page: basic cannot ask for a code and refuses an account that has it on, and external keeps the two-factor of the sign-in proxy. |  |  |
| `AUTH_OWNER_EXTERNAL_USER` | text | empty | External sign-in: the provider user name that is the owner. It is bound at start, also when an owner account exists already or the name changed (the security log records it). Only this account can become owner; group mappings never can. |  |  |
| `AUTH_PROXY_SECRET` | secret | — | External sign-in, optional: a secret only your reverse proxy knows. Empty (the default): a request counts as coming from the proxy by its address alone (AUTH_TRUSTED_PROXIES). Set: it counts only when it also carries the header X-AutoSourcarr-Proxy-Secret with exactly this value; a request from a trusted address without it is treated like one from any other address (identity headers ignored; refused, or the login page with AUTH_FALLBACK_METHOD=forms). Make the proxy send it, for example in Nginx Proxy Manager's Advanced tab: proxy_set_header X-AutoSourcarr-Proxy-Secret "your-secret"; This closes the weakness of the word gateway and of a whole trusted network: an installed extension or another container can reach the app from a trusted address, but does not know the secret. Use 16 to 256 printable ASCII characters without spaces at the ends or double quotes, for example from openssl rand -hex 32. The value is never shown again. |  | access |
| `AUTH_RESET_OWNER` | boolean | `false` | Last-resort owner reset: set to true in Compose and restart once when the owner has lost the password, or the phone for two-factor sign-in together with its recovery codes (with a backup recovery code of this instance, use Owner recovery on the login page instead). That start clears the owner's password, two-factor sign-in and recovery codes (the account and all data are kept) and writes a one-time setup code to the server log; the login page asks for it and a new password. It applies once per use of the variable; remove it afterwards. | Compose only |  |
| `AUTH_TRUSTED_PROXIES` | text | empty | Required for external sign-in (AUTH_METHOD=external): the address of the reverse proxy that sends Remote-User, for example the Authelia or Nginx Proxy Manager container IP (172.18.0.3). Comma-separated IPs or CIDR ranges; a whole Docker network (172.18.0.0/16) trusts every container on it to say who is signed in. The word gateway stands for this container's default gateway, read once at start (Linux only; the Status page shows the address it found, and when it cannot be read the word matches nothing). With Docker's default bridge network the gateway is the address every request from outside the Docker network appears to come from (published ports, the Docker host itself). So gateway is right when your reverse proxy runs on the Docker host or reaches the app through its published port, and wrong when anyone you do not trust can reach the published port directly: they could send the identity header themselves and sign in as anyone. With host networking the gateway is your router: do not use the keyword there. Loopback and this container's own address are refused. |  | access |
| `GUEST_ACCESS` | choice (off, invite) | `off` | Guest access by invite (new in 0.6.2). off (the default): nobody is a guest through an invite. invite: an admin makes an invite under Settings, Security, Guests, one per person or device, and gives it out as a link or QR code; opening it on the login page's address makes that device a guest. Guests read the catalogue, entries and chapter lists and can send requests for titles (GUEST_REQUESTS; an admin approves or declines them); they change nothing else and never get a reader key by themselves. There is no open guest button. Only the owner changes this. Switching it off ends every invite and every guest device at once, and they do not come back when it is switched on again. With sign-in through a portal (AUTH_METHOD=external) the portal's guests are the members of AUTH_GUEST_GROUPS, with or without this; invite links then only work at the address that shows the AutoSourcarr login page (AUTH_FALLBACK_METHOD=forms). With AUTH_METHOD=basic there are no guest invites. Applies without a restart. |  |  |
| `GUEST_LIVE_SEARCH` | boolean | `true` | Live source search for guests on the find-and-merge page (new in 0.6.2). On (the default): a guest can search one title on one chosen source, also a title that is not in the catalogue. The search runs as a background job of the lowest priority, one at a time, so it never runs ahead of admin work; its answer is kept for six hours and shared with everyone who asks for the same title on the same source. Each search a guest starts counts as one title against GUEST_REQUEST_LIMIT; an answer that was kept costs nothing, and a search that timed out is given back and is never kept as "nothing found". Off: guests search the local catalogue only. Applies without a restart. |  |  |
| `GUEST_REPORTS_PER_DAY` | integer | `20` | Guest reports (new in 0.6.2): how many new reports one guest may send in 24 hours (0 to 500, default 20). A guest marks a chapter or a whole entry as incorrect; a report changes nothing until an admin confirms or dismisses it on the Reports page. Reporting something the same guest reported already does not count. 0 switches guest reports off. Besides this, one guest can try at most 5 reports a minute. Admins change this (an admin account or the admin token, not a script key). Applies without a restart. |  |  |
| `GUEST_REQUESTS` | boolean | `true` | Guest requests (new in 0.6.2), like Overseerr for Sonarr. On (the default): a guest can ask for titles, by typing them or by sending a Mihon or Tachiyomi backup. That only stores requests: nothing is searched or imported until an admin approves a request under Requests (it then runs as a normal backup import with that admin as its actor) or declines it. Several guests asking for the same title share one request. Off: guests only read. Admins change this (not a script key). Applies without a restart. |  |  |
| `GUEST_REQUEST_AUTO_APPROVE` | text | empty | Guests whose requests skip the admin queue, as a comma-separated list, for example authelia:sam, group:family. A guest is named by its identity, as the Guests and Requests lists show it to copy: guest:<invite id> for an invite, account:<id> for a guest account, authelia:<user name> for a user of the sign-in portal; or, for guests of a sign-in portal, by a group written as group:name. A plain name is refused: an invite's label, an account and a portal user can share a name, and the entry would then mean all of them. Their requests go straight to the backup import, which accepts a title only by its own automatic rules: never below the title floor (AUTO_MATCH_THRESHOLD, at least 0.94), always with the edition and identity checks. Whatever those rules do not accept waits for an admin in the Imports review, as with an admin's own import. This lets the named guests start source searches and add to the main library, so name only people you trust. Empty (the default): every request waits for an admin. Admins change this. Applies without a restart. |  |  |
| `GUEST_REQUEST_AUTO_APPROVE_UNLIMITED` | boolean | `true` | On (the default): guests named in GUEST_REQUEST_AUTO_APPROVE have no request limit. Off: they keep the limit of GUEST_REQUEST_LIMIT or GUEST_REQUEST_LIMITS. Admins change this. Applies without a restart. |  |  |
| `GUEST_REQUEST_LIMIT` | integer | `20` | How many titles one guest may request within GUEST_REQUEST_LIMIT_DAYS (default 20; 0 = no limit; at most 100000). Titles over the limit are refused, the rest of a backup is still taken. A title that is already in the library does not count. A live source search a guest starts on the find-and-merge page (GUEST_LIVE_SEARCH) counts as one title, and the allowance a guest sees includes these searches. Other limits for single users or groups: GUEST_REQUEST_LIMITS. Admins change this. Applies without a restart. |  |  |
| `GUEST_REQUEST_LIMITS` | text | empty | Request limits for single users or groups, as a comma-separated list of identity=number, for example authelia:sam=50, group:family=10, guest:4f2a9c=0 (0 = no limit). A guest is named by its identity, as the Guests and Requests lists show it to copy: guest:<invite id> for an invite, account:<id> for a guest account, authelia:<user name> for a user of the sign-in portal; or, for guests of a sign-in portal, by a group written as group:name. A plain name is refused: an invite's label, an account and a portal user can share a name, and the entry would then mean all of them. An entry for the user wins over entries for groups; of several groups the most generous counts; everyone else has GUEST_REQUEST_LIMIT. Empty (the default): one limit for all. Admins change this. Applies without a restart. |  |  |
| `GUEST_REQUEST_LIMIT_DAYS` | integer | `7` | The number of days the request limit is counted over (1 to 365, default 7: a week). It is a moving window: a title stops counting that many days after it was requested. Admins change this. Applies without a restart. |  |  |
| `GUEST_TOKEN_IDLE_DAYS` | integer | `30` | How many days a guest device stays valid without being used (1 to 365, default 30). Every use starts the time again. After it the device is removed and needs a new link from its invite. A shorter value applies at once to devices that are already past it. Only the owner changes this. Applies without a restart. |  |  |
| `GUEST_VOTES` | boolean | `true` | Guest votes on duplicates (new in 0.6.2). On (the default): a guest sees the duplicates list and votes +1 (the same work) or -1 (different works) on a pair, one vote per guest and pair that they can change or take back, and can suggest a pair on the find-and-merge page (it joins the list with their +1). A vote never merges or separates anything: an admin decides under Duplicates, that decision closes voting for the pair and is written to the decision log with the votes. A pair an admin called different works shows as rejected and cannot be voted on. Off: guests neither vote nor suggest; votes that exist are kept. Applies without a restart. |  |  |
| `GUEST_VOTE_DIFFERENT_SCORE` | integer | `3` | How far below zero the vote score of a duplicate pair has to be for the pair to be marked "probably different" in the admins' vote list, for quick rejection (0 to 1000, default 3: a score of -3 or lower; 0 = never). The mark changes nothing by itself. Applies without a restart. |  |  |
| `GUEST_VOTE_NOTIFY_SCORE` | integer | `5` | The vote score (votes for minus votes against) at which admins are told about a duplicate pair, once per pair, by the notification "Guests voted a duplicate pair up" (0 to 1000, default 5; 0 = never). The pair is also marked as passed in the admins' vote list. Nothing is merged by reaching it. Applies without a restart. |  |  |
| `KOMGA_BROWSER_URL` | url | empty | Optional shortcut to your Komga library. Sign in on Komga itself; this does not configure a metadata integration. |  | links |
| `MAIN_SUWAYOMI_PASSWORD` | secret | — | Used only for requests to the configured main Suwayomi origin. Never sent to source websites. |  | library |
| `MAIN_SUWAYOMI_USERNAME` | text | empty | Optional HTTP Basic authentication for the main Suwayomi connection. Leave empty when authentication is disabled; browser form login is separate. |  | library |
| `REPAIR_AI_API_KEY` | secret | — | Optional for a local server without authentication. The key stays with the connection service and is not given to repair code. |  | repair |
| `REPAIR_AI_BASE_URL` | url | empty | The selected provider API base address, usually ending in /v1. Use an address reachable from AutoSourcarr; localhost means this container. |  | repair |
| `REPAIR_AI_MODEL` | text | empty | The exact model ID available to your account or local server. Choose a coding model with tool calling. Provider presets fill the address, not a model you may not have access to. |  | repair |
| `REPAIR_AI_PROTOCOL` | choice (responses, chat_completions, anthropic) | `responses` | Choose the format your custom server actually supports. The model must support tool calling. |  | repair |
| `REPAIR_AI_PROVIDER` | choice (chatgpt, openai, claude, gemini, openrouter, ollama, custom) | `chatgpt` | ChatGPT uses official account sign-in. Other providers use their API connection; consumer subscriptions do not supply API credit. No extra repair container is needed. |  | repair |
| `REPAIR_AI_WORKSPACE_ID` | text | empty | Optional for a workspace-scoped Claude key; required for a multi-workspace key. Copy the ID from Claude Console → Settings → Workspaces. This selects the API billing workspace, not your chat account. |  | repair |
| `SUWAYOMI_BROWSER_URL` | url | empty | Optional address you open on your computer, such as http://server:30058. This is separate from the Docker service address. |  | library |
| `TRANSLATION_BROWSER_URL` | url | empty | Optional link to the web page of your own LibreTranslate server. |  | tools |
| `TRANSLATION_MODE` | choice (auto, builtin, external, off) | `auto` | Provider titles are always used as alternative search names, in every mode. This setting is only about machine translation on top: automatic and LibreTranslate server use a LibreTranslate connection (Connections) or the address below; there is no built-in translator, so Built-in and Off add nothing. |  | tools |

## Connections & languages

| Variable | Type | Default | Description | Compose | Wizard step |
| --- | --- | --- | --- | --- | --- |
| `AUTOSOURCARR_INTERNAL_URL` | url | `http://autosourcarr:8282` | Baked into this instance’s JAR. Normally http://autosourcarr:8282; for the private instance use http://private-autosourcarr:8282. | Compose | readers |
| `AUTOSOURCARR_PUBLIC_URL` | url | `http://127.0.0.1:8282` | URL reachable from Mihon/Tachiyomi. Use HTTPS for remote access. It must point to this same AutoSourcarr instance. | Compose | readers |
| `AUTOSOURCARR_READER_API_TOKEN` | secret | — | Keep the saved key or enter a replacement of 32–256 letters, digits, dots, tildes, dashes or underscores. Changing it requires rebuilding and reinstalling the APK. |  | readers |
| `MAIN_SUWAYOMI_DOWNLOADS_PATH` | path | empty | Optional existing container path used to report downloaded sizes. This does not move files or create a Docker mount. |  | library |
| `MAIN_SUWAYOMI_URL` | url | empty | The reader server that owns this instance’s library. Use its Docker service name and internal port, for example http://suwayomi:30058. |  | library |
| `SOURCE_LANGUAGES` | languages | `en,all` | Comma-separated codes: en for English, all for multilingual. Existing source selections stay unchanged; manage them in Sources. |  | sources |
| `SOURCE_SUWAYOMI_URL` | text | `http://autosourcarr-source-host:4567` | Address of the external source host when the source engine runs in external mode. |  |  |
| `TRANSLATION_API_KEY` | secret | — | Only needed if your LibreTranslate server requires a key. Provider titles need no key. |  | tools |
| `TRANSLATION_API_URL` | translation | empty | Address of your own LibreTranslate server; leave it empty for none (a connection under Connections does the same and wins). Alternative search names always come from the titles the metadata providers publish (native, romanised, English, synonyms); a LibreTranslate server adds machine translation on top. Translated names only widen a search and never prove two works identical. |  | tools |

## Additional source records

| Variable | Type | Default | Description | Compose | Wizard step |
| --- | --- | --- | --- | --- | --- |
| `AUTO_VARIANT_DISCOVERY` | boolean | `true` | Look for the same work on other sources in the background. |  |  |
| `AUTO_VARIANT_ENTRIES_PER_FEED` | integer | `20` | Most entries per feed checked for records on other sources. |  |  |
| `AUTO_VARIANT_MIN_SCORE` | number | `0.96` | Lowest title score (0–1) for attaching another source's record automatically. |  |  |
| `AUTO_VARIANT_OVERALL_TIMEOUT` | number | `14` | Total time limit per entry when looking for other records, in seconds. |  |  |
| `AUTO_VARIANT_QUERY_LIMIT` | integer | `6` | Most title variants searched per entry when looking for other sources. |  |  |
| `AUTO_VARIANT_SOURCE_TIMEOUT` | number | `6` | Time limit per source when looking for other records, in seconds. |  |  |
| `AUTO_VARIANT_STARTUP_DELAY_SECONDS` | number | `70` | Wait after start before that check, in seconds. |  |  |
| `AUTO_VARIANT_STARTUP_ENTRIES` | integer | `0` | Entries checked for other records shortly after start (0 = none). |  |  |

## Background refresh

| Variable | Type | Default | Description | Compose | Wizard step |
| --- | --- | --- | --- | --- | --- |
| `AUTHELIA_USER_HEADER` | text | empty | Optional header supplied by your trusted authentication proxy to identify users. Your proxy handles its own login; do not put your Authelia password here. |  | access |
| `AUTOMATIC_DUPLICATE_MATCHING` | boolean | `true` | Merge only when the existing identity and evidence checks agree. Uncertain pairs remain available for manual review. |  | matching |
| `AUTOMATIC_DUPLICATE_MATCHING_DELAY_SECONDS` | number | `8` | Wait before automatic duplicate matching runs after a change, in seconds. |  |  |
| `BACKGROUND_DEDUP_ON_STARTUP` | boolean | `true` | Check for duplicate entries shortly after start. |  |  |
| `BACKGROUND_REFRESH_ON_STARTUP` | boolean | `false` | Refresh source feeds shortly after start. |  |  |
| `CONTINUOUS_CATALOG_BACKLOG_LIMIT` | integer | `80` | Most feed pages waiting in the background catalogue queue. |  |  |
| `CONTINUOUS_CATALOG_DISCOVERY` | boolean | `true` | Collect source feeds at low priority so later browsing can use saved entries. Existing source pacing still applies. |  | matching |
| `CONTINUOUS_CATALOG_INTERVAL_SECONDS` | number | `8` | Pause between background catalogue feed requests, in seconds. |  |  |
| `CONTINUOUS_CATALOG_MODES` | text | `LATEST,POPULAR` | Feeds the background catalogue reads: LATEST, POPULAR or both, comma-separated. |  |  |
| `EXACT_THUMBNAIL_MATCHING` | boolean | `true` | Use identical cover images as matching evidence. |  |  |
| `STARTUP_REFRESH_DELAY_SECONDS` | number | `20` | Wait after start before the first background refresh, in seconds. |  |  |
| `THUMBNAIL_FINGERPRINT_ENTRIES_PER_PASS` | integer | `500` | Most entries fingerprinted per background pass. |  |  |
| `THUMBNAIL_FINGERPRINT_TIMEOUT` | number | `8` | Time limit for downloading a cover to fingerprint it, in seconds. |  |  |
| `THUMBNAIL_FINGERPRINT_TTL_SECONDS` | integer | `2592000` | How long a cover fingerprint is kept, in seconds. |  |  |

## Backup & restore

| Variable | Type | Default | Description | Compose | Wizard step |
| --- | --- | --- | --- | --- | --- |
| `BACKUP_SCHEDULE_ENABLED` | boolean | `false` | Take one backup every day at the set time and remove older scheduled backups by the rules below. Scheduled backups are not password protected (a passphrase is never saved). Like every backup they leave accounts, keys and secret settings out, unless the owner made recovery codes (Settings, Backup & restore): then they carry them encrypted. Manual backups, backups before an update and backups before a restore are never removed by the schedule. Also in Settings, Backup & restore. The schedule settings apply without a restart. |  |  |
| `BACKUP_SCHEDULE_KEEP_DAILY` | integer | `7` | How many of the newest scheduled backups are kept (1 to 365). |  |  |
| `BACKUP_SCHEDULE_KEEP_MONTHLY` | integer | `0` | How many monthly backups are kept in addition (0 to 120; 0 keeps none). The monthly backup is the first scheduled backup of a calendar month. |  |  |
| `BACKUP_SCHEDULE_KEEP_WEEKLY` | integer | `4` | How many weekly backups are kept in addition (0 to 104; 0 keeps none). The weekly backup is the scheduled backup taken on BACKUP_SCHEDULE_WEEKDAY. |  |  |
| `BACKUP_SCHEDULE_TIME` | text | `03:00` | Time of day of the scheduled backup, 24-hour HH:MM (for example 03:00), in the server's time zone (TZ). A backup missed because AutoSourcarr was off is taken once shortly after the start. |  |  |
| `BACKUP_SCHEDULE_WEEKDAY` | choice (sunday, monday, tuesday, wednesday, thursday, friday, saturday) | `sunday` | The weekday whose scheduled backup counts as the weekly backup. After a change, weekly backups of the old weekday are removed at the next scheduled backup. |  |  |

## Browse & cache

| Variable | Type | Default | Description | Compose | Wizard step |
| --- | --- | --- | --- | --- | --- |
| `BROWSE_CACHE_REFRESH_SECONDS` | integer | `600` | Age after which a saved browse page is refreshed in the background, in seconds. |  |  |
| `BROWSE_PAGE_SIZE` | integer | `50` | Smaller pages render sooner; larger pages show more entries at once. |  | performance |
| `BROWSE_PREFETCH_PAGES` | integer | `2` | How many following browse pages are loaded ahead. |  |  |
| `FEDERATED_ITEMS_PER_SOURCE` | integer | `30` | Most results taken from each source in a combined browse or search. |  |  |
| `FEDERATED_OVERALL_TIMEOUT` | number | `14` | Bound live multi-source work; previously cached entries remain available. |  | performance |
| `FEDERATED_SOURCE_TIMEOUT` | number | `8` | Time limit per source when browsing or searching several sources, in seconds. |  |  |
| `INTERACTIVE_OVERALL_TIMEOUT` | number | `6` | Total time limit for an interactive multi-source request, in seconds. |  |  |
| `INTERACTIVE_SOURCE_TIMEOUT` | number | `4` | Time limit per source for requests you are waiting on in the UI, in seconds. |  |  |
| `SEARCH_CACHE_MAX_ENTRIES` | integer | `128` | Most search results kept in memory. |  |  |
| `SEARCH_CACHE_TTL_SECONDS` | integer | `20` | How long search results are reused, in seconds. |  |  |
| `SUBBED_CACHE_TTL_SECONDS` | integer | `10` | How long the subscribed-library view is reused, in seconds. |  |  |

## Duplicate detection

| Variable | Type | Default | Description | Compose | Wizard step |
| --- | --- | --- | --- | --- | --- |
| `DUPLICATE_AUTO_MERGE_MIN_EXACT_TITLES` | integer | `2` | Exact title matches needed before two entries can merge automatically. |  |  |
| `DUPLICATE_AUTO_MERGE_MIN_SUMMARY_CHARS` | integer | `80` | Shortest summary, in characters, that counts as merge evidence. |  |  |
| `DUPLICATE_AUTO_MERGE_SUMMARY_THRESHOLD` | number | `0.7` | Lowest summary similarity (0–1) for an automatic merge. |  |  |
| `DUPLICATE_SIGNATURE_MAX_BUCKET` | integer | `24` | Largest group of similar titles compared in one duplicate check. |  |  |
| `DUPLICATE_SNAPSHOT_TTL_SECONDS` | integer | `60` | How long the duplicate list is reused before it is rebuilt, in seconds. |  |  |

## Manual matching

| Variable | Type | Default | Description | Compose | Wizard step |
| --- | --- | --- | --- | --- | --- |
| `AUTO_MISSING_SOURCE_DISCOVERY` | boolean | `true` | Search for sources missing from an entry while retaining the strict matching rules. |  | matching |
| `AUTO_MISSING_SOURCE_ENTRIES_PER_FEED` | integer | `10` | Most entries per feed checked for sources they are still missing. |  |  |
| `AUTO_MISSING_SOURCE_SOURCE_LIMIT` | integer | `8` | Most sources searched per entry for a missing source. |  |  |
| `MANUAL_SEARCH_ALIAS_LIMIT` | integer | `30` | Most alternative titles tried in a manual search. |  |  |
| `MANUAL_SEARCH_LIVE_QUERY_LIMIT` | integer | `4` | Most live source queries per manual search. |  |  |
| `MANUAL_SEARCH_OVERALL_TIMEOUT` | number | `24` | Total time limit for a manual match search, in seconds. |  |  |
| `MANUAL_SEARCH_TIMEOUT` | number | `12` | Time limit per source for a manual match search, in seconds. |  |  |
| `MANUAL_TRANSLATE_CANDIDATE_LIMIT` | integer | `12` | Most search results translated for comparison in a manual search. |  |  |
| `MANUAL_TRANSLATION_QUERY_LIMIT` | integer | `6` | Most translated titles searched in a manual search. |  |  |
| `SOURCE_RECOVERY_TIMEOUT_SECONDS` | number | `45` | Time budget for recovering one slow source or item; finished work is kept and the rest stays retryable. |  |  |
| `SUBBED_SEARCH_ENTRY_TIMEOUT_SECONDS` | number | `120` | Time limit for searching sources for one subscribed entry, in seconds. |  |  |

## Matching

| Variable | Type | Default | Description | Compose | Wizard step |
| --- | --- | --- | --- | --- | --- |
| `AUTO_MATCH_THRESHOLD` | number | `0.94` | Higher values are stricter. The application never allows the automatic threshold below 0.94. |  | matching |
| `BACKGROUND_SOURCE_CONCURRENCY` | integer | `1` | Keep this below total capacity so interactive browsing and manual actions have room. |  | performance |
| `BACKGROUND_TASK_CONCURRENCY` | integer | `2` | How many background tasks run at the same time. |  |  |
| `FUZZY_REVIEW_THRESHOLD` | number | `0.78` | Lower-scoring suggestions may appear for review; they are not automatically accepted. |  | matching |
| `IMPORT_RESOLVE_CONCURRENCY` | integer | `2` | Bound concurrent import matching work; manual actions stay separate from automatic queues. |  | performance |
| `MAX_SOURCE_CONCURRENCY` | integer | `6` | Maximum independent source requests. More is not always faster; keep conservative limits to avoid upstream timeouts. |  | performance |
| `SOURCE_HOST_WORK_CONCURRENCY` | integer | `4` | Shared source-engine work limit. Background work retains its own smaller allowance. |  | performance |

## Metadata & covers

| Variable | Type | Default | Description | Compose | Wizard step |
| --- | --- | --- | --- | --- | --- |
| `COVER_CACHE_MAX_MB` | integer | `2048` | Largest size of the cover cache, in MB (PERF-4). When it is full, the least recently used covers are removed first. 0 means no limit. |  |  |
| `COVER_CACHE_TTL_SECONDS` | integer | `604800` | How long a downloaded cover is kept before it is checked again, in seconds. |  |  |
| `COVER_FETCH_CONCURRENCY` | integer | `4` | How many covers are downloaded at the same time. |  |  |
| `COVER_FETCH_TIMEOUT` | number | `5` | Time limit for downloading a cover, in seconds. |  |  |
| `COVER_HINT_CACHE_MAX_ENTRIES` | integer | `10000` | Most cover addresses remembered in memory. |  |  |
| `COVER_INLINE_WAIT` | number | `0.35` | How long a page waits for a cover before showing a placeholder, in seconds. |  |  |
| `METADATA_ENRICHMENT_CONCURRENCY` | integer | `4` | How many metadata lookups run at the same time. |  |  |
| `METADATA_ENRICHMENT_ENTRIES_PER_FEED` | integer | `30` | Most entries per feed that get extra metadata in the background. |  |  |
| `METADATA_ENRICHMENT_ON_STARTUP` | boolean | `false` | Fill in missing metadata shortly after start. |  |  |
| `METADATA_ENRICHMENT_SOURCE_LIMIT` | integer | `3` | Most sources asked for details of one entry. |  |  |
| `METADATA_ENRICHMENT_STARTUP_DELAY_SECONDS` | number | `8` | Wait after start before the metadata pass, in seconds. |  |  |
| `METADATA_ENRICHMENT_STARTUP_LIMIT` | integer | `500` | Most entries handled by the start-up metadata pass. |  |  |
| `METADATA_ENRICHMENT_TIMEOUT` | number | `10` | Time limit for one metadata lookup, in seconds. |  |  |
| `METADATA_TTL_SECONDS` | integer | `21600` | How long fetched metadata is kept before it is refreshed, in seconds. |  |  |

## Metadata identity

| Variable | Type | Default | Description | Compose | Wizard step |
| --- | --- | --- | --- | --- | --- |
| `COMICVINE_API_KEY` | secret | — | Optional. Other built-in metadata lookups use public APIs and need no login. Comic Vine needs a key from its API account page. |  | matching |
| `METADATA_IDENTITY_CACHE_TTL_SECONDS` | integer | `604800` | How long identity lookup results are cached, in seconds. |  |  |
| `METADATA_IDENTITY_CONCURRENCY` | integer | `3` | How many identity lookups run at the same time. |  |  |
| `METADATA_IDENTITY_DESCRIPTION_THRESHOLD` | number | `0.82` | Lowest summary similarity (0–1) used as supporting identity evidence. |  |  |
| `METADATA_IDENTITY_ENABLED` | boolean | `true` | Consult supported identity databases to improve names, aliases and metadata. They do not supply chapter pages. |  | matching |
| `METADATA_IDENTITY_ENTRIES_PER_FEED` | integer | `24` | Most new entries per source feed that get an identity lookup. |  |  |
| `METADATA_IDENTITY_INCLUDE_ADULT` | boolean | `true` | Allow identity providers to return adult entries when applicable; this does not install or enable sources. |  | matching |
| `METADATA_IDENTITY_MIN_SCORE` | number | `0.94` | Lowest title score (0–1) for a provider result to count as the same work. |  |  |
| `METADATA_IDENTITY_ON_INGEST` | boolean | `true` | Look up the identity of new entries when they are first added. |  |  |
| `METADATA_IDENTITY_OVERALL_TIMEOUT` | number | `12` | Time limit for one identity lookup across all providers, in seconds. |  |  |
| `METADATA_IDENTITY_PROVIDERS` | providers | `mangadex,anilist,mangaupdates,kitsu,myanimelist,comicvine` | Kept from older versions; it switches no provider on or off. Providers are switched in Settings → Connections: AniList, MangaUpdates and MangaDex are on until you switch them off; MyAnimeList, Kitsu, MangaBaka and Bangumi are off until you add them. Allowed names: mangadex, anilist, mangaupdates, kitsu, myanimelist, comicvine, mangabaka, bangumi. |  | matching |
| `METADATA_IDENTITY_QUERY_LIMIT` | integer | `3` | Most title variants searched per identity lookup. |  |  |
| `METADATA_IDENTITY_RESULTS_PER_PROVIDER` | integer | `6` | Most results read from each provider per search. |  |  |
| `METADATA_IDENTITY_TIMEOUT` | number | `8` | Time limit for one metadata provider request, in seconds. |  |  |

## Performance & resilience

| Variable | Type | Default | Description | Compose | Wizard step |
| --- | --- | --- | --- | --- | --- |
| `BACKGROUND_IDLE_SECONDS` | number | `2` | Quiet time after your last action before background work resumes, in seconds. |  |  |
| `BLOOD_CORE` | choice (csharp, blood, compare) | `csharp` | Which implementation runs title normalization and match scoring. csharp (the default) is the built-in C# code. blood uses the Blood library that ships beside the app; anything it cannot answer is answered by C#. compare lets C# answer, also runs the Blood library and writes every difference to the log (for checking, slower). If the library is missing or does not load, C# is used and System, Status says so. Applies after a restart. |  |  |
| `HTTP_KEEPALIVE_EXPIRY_SECONDS` | number | `30` | How long an idle outgoing connection is kept open, in seconds. |  |  |
| `HTTP_MAX_CONNECTIONS` | integer | `64` | Most open outgoing HTTP connections in total. |  |  |
| `HTTP_MAX_KEEPALIVE_CONNECTIONS` | integer | `32` | Most idle outgoing HTTP connections kept open for reuse. |  |  |
| `HTTP_TRANSPORT_RETRIES` | integer | `1` | How often a request is retried after a connection error (not after an HTTP error). |  |  |
| `SOURCE_COOLDOWN_SECONDS` | number | `120` | How long a failing source pauses, in seconds. |  |  |
| `SOURCE_FAILURE_THRESHOLD` | integer | `3` | Failures in a row after which a source pauses. |  |  |
| `SOURCE_MIN_INTERVAL_MS` | integer | `250` | Least time between two requests the source host sends to the same website, in milliseconds. Keeps traffic paced so sites do not rate-limit or block you; 0 turns pacing off. Applies after the source host restarts. |  |  |
| `SOURCE_REQUEST_TIMEOUT` | number | `45` | Maximum upstream request time. Raising this cannot repair an unavailable website. |  | performance |
| `SOURCE_WEBVIEW_ENABLED` | boolean | `true` | Run the built-in WebView (Chromium) in the source host for Cloudflare checks and source login pages. Turn it off if it crashes on your machine; AutoSourcarr also turns it off by itself after it stops the source host twice, until the next restart. Without it, add an external solver under Connections. Applies after the source host restarts. |  |  |
| `SQLITE_BUSY_TIMEOUT_MS` | integer | `15000` | How long a database write waits for a lock before failing, in milliseconds. |  |  |
| `SQLITE_CACHE_MB` | integer | `64` | Memory SQLite may use as page cache, in MB. |  |  |

## Quality analysis

| Variable | Type | Default | Description | Compose | Wizard step |
| --- | --- | --- | --- | --- | --- |
| `COLOR_DETECTION_COLORED_PIXEL_FRACTION` | number | `0.06` | Share of coloured pixels (0–1) above which a page counts as colour. |  |  |
| `COLOR_DETECTION_ENABLED` | boolean | `true` | Use page evidence when available to keep colored and monochrome editions separate. |  | matching |
| `COLOR_DETECTION_MIN_CONFIDENCE` | number | `0.78` | Lowest confidence (0–1) needed to label a source colour or black-and-white. |  |  |
| `COLOR_DETECTION_SAMPLE_PAGES` | integer | `4` | Pages sampled to decide whether a chapter is in colour. |  |  |
| `COLOR_DETECTION_TIMEOUT` | number | `8` | Time limit for the colour check of one chapter, in seconds. |  |  |
| `QUALITY_ANALYSIS_CONCURRENCY` | integer | `2` | On-demand page sampling uses this bounded capacity. It is not run on every browse entry. |  | tools |
| `QUALITY_OVERALL_TIMEOUT` | number | `60` | Total time limit for scoring one chapter, in seconds. |  |  |
| `QUALITY_SAMPLE_TIMEOUT` | number | `20` | Time limit for downloading one sample page for the quality score, in seconds. |  |  |

## Refresh & chapters

| Variable | Type | Default | Description | Compose | Wizard step |
| --- | --- | --- | --- | --- | --- |
| `CHAPTER_PAGE_CACHE_TTL_SECONDS` | integer | `1800` | How long a chapter's page list is reused, in seconds. |  |  |
| `PAGE_INFO_CACHE_MAX_ENTRIES` | integer | `4096` | Most page lists kept in memory. |  |  |
| `REFRESH_OVERALL_TIMEOUT` | number | `25` | Total time limit for refreshing one entry, in seconds. |  |  |
| `REFRESH_SOURCE_TIMEOUT` | number | `12` | Time limit per source when refreshing an entry, in seconds. |  |  |

## Repair

| Variable | Type | Default | Description | Compose | Wizard step |
| --- | --- | --- | --- | --- | --- |
| `REPAIR_WORKER_TOKEN` | secret | — | Shared secret for the external repair worker. Not needed with the integrated image. |  |  |
| `REPAIR_WORKER_URL` | text | empty | Address of an external repair worker. Leave empty with the integrated image. |  |  |

## Sources

| Variable | Type | Default | Description | Compose | Wizard step |
| --- | --- | --- | --- | --- | --- |
| `SOURCE_AUTO_CHALLENGES` | boolean | `true` | Use supported extension handlers and the bundled solver. Unresolved CAPTCHA/WAF pauses the website and asks for help, with at most one automatic retry an hour. |  | sources |

## Translation

| Variable | Type | Default | Description | Compose | Wizard step |
| --- | --- | --- | --- | --- | --- |
| `BACKGROUND_TRANSLATION_ENTRIES_PER_FEED` | integer | `12` | Most new entries per feed translated in the background. |  |  |
| `BACKGROUND_TRANSLATION_ENTRIES_PER_STARTUP` | integer | `0` | Entries translated shortly after start (0 = none). |  |  |
| `BACKGROUND_TRANSLATION_ON_DISCOVERY` | boolean | `true` | Translate titles of newly found entries in the background. |  |  |
| `TRANSLATION_CONCURRENCY` | integer | `4` | How many translation requests run at the same time. |  |  |
| `TRANSLATION_OVERALL_TIMEOUT` | number | `7` | Total time limit for translating one entry's titles, in seconds. |  |  |
| `TRANSLATION_STARTUP_DELAY_SECONDS` | number | `45` | Wait after start before the translation pass, in seconds. |  |  |
| `TRANSLATION_TARGET_LANGUAGES` | translation_languages | `ja,ko,zh` | Comma-separated ja, ko and/or zh. Provider titles in these languages and in English are searched first; with a LibreTranslate connection, titles are also machine-translated into these languages. No translator is needed for the provider titles. |  | tools |
| `TRANSLATION_TIMEOUT` | number | `5` | Time limit for one translation request, in seconds. |  |  |


# User guide

> **This guide describes AutoSourcarr 0.4.x.** The menus were rearranged in 0.6.0 (Library, Catalogue, Activity, Sources,
> Settings, System), so several names below no longer exist: for example "Subbed/Library" is now **Library → Manga**,
> "Manual actions" is **Catalogue → Saved decisions** and repairs are under **Activity → Source repairs**. Since 0.6.2
> each of these menu names is a page itself (Library opens the Manga list, Catalogue the Match matrix, Activity the
> Tasks, Settings the Customization page, System the Status page) and shows the pages under it while you are on it or on
> one of them; Settings lists its sections there (Application settings, Services, Source browser, Connections,
> Notifications, Security, Backup & tools). For the
> current version use the [README](../README.md) (install, readers, reverse proxy) and the in-app setup
> (**Settings → Backup & tools → Run setup again**).

[Back to the overview](../README.md) · [Installation](INSTALLATION.md)

## Browse and manage your library

AutoSourcarr searches enabled sources and keeps a local catalogue. Browsing does
not subscribe entries in your main Suwayomi library. Add a title through your
reader when you want it in the library. **Subbed/Library** shows subscribed entries;
**Wanted**, the download queue and **Tasks** expose outstanding work and progress.

Use **Manage** for entry details, serving choices, metadata and IDs. **Match
matrix**, **Duplicates** and **Mixed entries** help review source bindings. Manual
title and match choices remain saved; automatic matching cannot replace a locked
manual match. Review or reset specific decisions through **Manual actions**.

Automatic title matching has a **0.94 minimum**, plus edition, creator and original
source-member checks. Similar names alone do not join different editions, colored
and monochrome releases, adaptations or animated and still galleries. Translated
titles help searching; they are not independent proof that two works are identical.

Chapter rows show the candidate that would serve next and its alternatives.
Source priority, completeness, official preference and optional quality samples
inform selection. Rejected candidates remain rejected until restored. Served
origin history remains recorded when a later read uses a different candidate.
AutoSourcarr does not automatically replace chapters already downloaded in your
main Suwayomi library. Quality analysis is on demand.

Some sources keep chapters locked (payment, waiting or sign-in needed) or release
them at a set time, and their extensions report that. Such a chapter is listed with
a lock mark and the text **Locked at the source** or **Unlocks <date>**; in Mihon
its name starts with a lock. When another source has the same chapter readable,
that copy is served whatever the priority. A locked chapter is not queued for
download, is not a missing download and is not a source failure; after a refresh
finds it open or unlocked, monitoring downloads it like a new chapter.

## Import a reading-library backup

Open **Imports** and upload a Mihon/Tachiyomi backup. The import adds to the main
Suwayomi library and separates Added, Existing, Unresolved, Failed and Skipped
results. Existing-library and saved manual mappings are checked before discovery.

Review unresolved entries using the original title, source, summary and cover.
Choose **Match**, search again, retry or skip. A high suggestion score alone is not
an accepted match. Reject an incorrect accepted result to reopen review; that
rejection and saved manual import choices survive normal catalogue rebuilds.

## Gallery matching

Open **Sources → Installed → Gallery matching** for a source. Each source language
has its own settings; an explicit gallery profile supports providers that are not
detected automatically. Shared records also expose **Gallery rules**.

- **Combining on:** compatible numbered uploads become corresponding chapters or
  parts. Unnumbered uploads retain independent chapter slots.
- **Combining off:** distinct galleries stay separate. Existing cached/shared
  groups are adjusted through a visible Task.
- **Criteria:** select artist/author, circle/group, parody/franchise, language,
  category and informative tag overlap. Set the title minimum from 94–100% and,
  when used, shared-tag count/Jaccard requirements. All selected automatic checks
  need evidence on both records.

Edition, animation, original-member and saved **Separate** checks remain enforced.
Rule changes preserve chapter pages, served history and reader aliases through
the existing split/merge recovery process. Failed layout Tasks retain the saved
rule for explicit retry; restoring an old manual group cannot bypass an off rule.

## Source health

**Sources → Health** lists installed sources, including disabled installed
languages. Use **Check now** or **Check enabled sources**, and switch daily checks
on/off there. Daily checks sample enabled installed sources, wait for browser idle
and reserve interactive capacity. Progress and cancellation appear in Tasks.

Results show the last check, last successful sample, checked package version and
last installed repair. Samples cover catalogue/search, one title's metadata and
chapters, a cover and a page of a chapter that is not locked. They do not prove every title works.
Timeouts, local capacity waits, verification, empty results and rate limits remain
separate outcomes. Installation, a passing sample and your **Fixed** confirmation
have different dates. Recheck after source updates or repairs.

## Source code and repairs

**Sources → Repair AI** contains provider/account setup, login status and details.
**Tasks → Repairs** owns code inputs, readiness, jobs, evidence and repair actions.
Health checks do not enable AI repairs or use a provider's allowance.

### Retained original code

Normal installs and updates attempt to retain the original ecosystem code and
build files at an immutable revision. Keiyoushi's declared source project is
[keiyoushi/extensions-source](https://github.com/keiyoushi/extensions-source).
Other repositories can expose an unambiguous original-publisher code declaration;
unsupported hosts or missing/ambiguous code require input.

Public snapshots live in `/data/sources/raw`. Two instances may share that
**raw-only** directory. Keep their full `/data`, `/config`, installed binaries,
profiles, accounts and repair histories separate. Uploaded, reconstructed and
repaired code is private by default under `/data/source-maintenance/raw-private`.

Use **Tasks → Repairs → Source code archive → Find upstream code** to retry lookup
or select the original ecosystem for a local installation. A matching package name
or current repository HEAD is not proof of the installed version's original code.
Historical acquisition is bounded and retains candidate provenance.

When code is missing, choose **Provide code / Unavailable**. Supply the original
project ZIP or original GitHub/GitLab repository, with its commit/module if known.
Remove private settings, accounts and signing material first. Other hosts can
provide a ZIP. Choosing **Unavailable — reconstruct installed source** explicitly
requests reconstruction from the saved binary; generated Java may need correction
or fail to compile. The exact original binary remains separate for rollback.

### Repair workflow

1. Run **Tasks → Repairs → Check repair tools**. Isolation must pass before code
   execution; see [host permissions](../security/repair-host-setup.md) for the
   current release's host requirements.
2. Select the installed source, describe the failure and choose **Back up and
   check source**. Missing-code requests wait for your input without occupying an
   AI/build slot.
3. The worker uses retained code, checks website/API locations and reviews
   original-maintainer and first-party evidence for moves. Search hits or a valid
   HTTPS certificate alone do not establish a trustworthy replacement.
4. Candidate code is built and checked in isolation, separately from the live
   source, app configuration, library, accounts and other repair jobs. A compile
   does not establish a working source; native samples also check catalogue/search,
   metadata, chapters, covers and page images.
5. Eligible new repairs install after validation and final identity/hash checks.
   Ambiguous address moves wait for exact-candidate approval through **Install
   validated repair**. Installation retains rollback bytes and recovery history.

| Action | Result |
| --- | --- |
| **Fixed** | Confirms the currently installed repair and code as the last functioning version. |
| **Doesn't work / Retry** | Records feedback and starts one explicit attempt from retained code; unconfirmed code is not promoted. |
| **Revert** | Restores the preceding/last working binary and code reference. Reverting after Fixed, before another fix starts, also undoes that promotion. |

Old jobs are history, not automatically replayed attempts. A later repair uses the
confirmed version as its new working anchor. Source updates invalidate stale
hash/revision actions. Unknown initial working status stays unknown; waiting or
compiled candidates are not marked fixed.

Optional **Check missing sources daily** is separate from Health's daily samples.
It allows at most one new repair per day and one attempt per source each week.
Public code, problem descriptions and feedback use your selected AI provider's
allowance. Repairs do not run an unlimited automatic retry loop.

## Sharing catalogues

No central catalogue, account or server is required. Use **Database sharing** to
combine entries and saved manual decisions from two or more independent instances:

1. **Export** on each instance. Select manual decisions if wanted. Large exports
   use consecutive `.ascatalog` files; download all parts.
2. On the receiver, select each file, preview it, then choose **Add the previewed
   data**. Repeat for the other files/instances.
3. Review **Retained choices** and **Incoming versions**. Conflicting metadata and
   decisions stay reviewable. Structural source/group changes require local
   review through Tasks.

| Identity | Meaning across instances |
| --- | --- |
| Local entry `42` | Belongs only to that instance. Another instance's `42` cannot replace it. |
| `asc1:entry:autosourcarr:<UUID>` | An entry identity retained through export/import; independently created entries can have different UUIDs. |
| `asc1:record:tachiyomi:…` | An exact stable source ID and public source path. The same anchor maps records across instances. |
| Gallery/provider references | Public work, edition or gallery references. Work-only references never merge editions by themselves. |

Titles, discovery order and foreign Suwayomi numeric IDs are not identity proof.
Exact source overlap maps existing entries; ambiguous associations stay separate
until locally reviewed. Reimport is idempotent, including A → B → C → A exchanges.
Corrections retain history instead of silently relabelling an existing identity.
IDs remain opaque strings; they are not JavaScript numbers.

Manual titles, match/group choices, Separate decisions, import mappings/rejections
and identity review choices can travel with their decision identities. Existing
local metadata and decisions remain authoritative. Incoming positive identity
confirmations need fresh local review. Imported source facts remain unverified
and do not install a source, create a subscription or download chapters.

Exports exclude accounts, credentials, configuration, reading progress, downloads,
source profiles, extension binaries and raw code. Public titles, references,
metadata and selected decisions are intentionally included. Recognised secrets in
free text are redacted; review files before sharing. Import/export does not contact
other instances automatically. Files use bounded typed UTF-8 JSON, not SQL; each
file is limited to 64 MiB.

**Manage → IDs**, header Search and **Identity review** expose portable identities.
Lookup can return several editions and never merges them. Ordinary catalogue
rebuild retains dormant IDs/choices; explicit full data reset clears catalogue
data. Encrypted instance backups include exchange history and local reviews, but
are replacement restores rather than additive sharing.

## Sharing matching rules

Matching rules can travel as a small **profile file**, the way TRaSH Guides profiles
travel for Sonarr. Open **Sources → Installed → Automatic matching rules → Share
matching rules as a file**.

- **Export** downloads your saved presets and the rules per source and group as
  readable JSON (`"format": "autosourcarr-match-profile"`). Sources are named by
  the extension's own id and groups by name, together with the preset and group
  names you typed. The file holds no titles, matches, accounts, keys or addresses.
  A rule for a local source without a shareable id stays out and is listed.
- **Import** first shows a preview: every value now and in the file, which values
  would change, and which rules name a source or group this instance does not have
  (skipped and listed). Nothing changes until you choose **Import these changes**.
  If the file or your rules change after the preview, preview again.
- A file can only say what the rule editor lets you set. A title check below the
  **0.94 minimum**, a check this version does not know, or a value outside the
  allowed range refuses the whole file; nothing is applied. Edition and identity
  checks are not part of a file and always apply.
- Importing changes only the rules used from now on. Existing matches, manual
  decisions, rejected matches and separate entries stay as they are. The import is
  recorded in the decision log with who did it, the file name and its sha256.
- After an import, **Download “Profile before import”** gives the rules as they
  were. Import that file to undo the import.

Files are limited to 256 KiB. A file from a newer AutoSourcarr answers
`Version mismatch: version X required`; a file in an older profile format is read
and upgraded while importing. The current profile format is in the compatibility
list of each release (`profile_format`).

## Notifications

AutoSourcarr can tell you when something needs you, without you opening the app (0.6.1).

1. Add a channel under **Settings → Connections → Add connection → Notifications**:

   | Channel | What you enter | What **Test** does |
   | --- | --- | --- |
   | Discord | The webhook URL of a channel (Discord: channel settings → Integrations → Webhooks). It is stored as a secret. | Reads the webhook. Nothing is posted. |
   | Webhook | An address that receives a JSON POST (ntfy, Gotify, Home Assistant, your own script; an address on your own network is fine). Optional: one secret header, and a signing secret. | Sends one message marked `"test": true`. |
   | Email | Your mail account: server, port, security (`starttls`, `tls` or `none`), user name, password, From and To. | Connects and signs in. No mail is sent. |

   Push to your own phone, tablet or browser needs no connection: see [Install as an app, and push](#install-as-an-app-and-push-061-new).
2. Open **Settings → Notifications**. Tick per event which channel gets it. These are your own choices; every admin has
   their own. Urgent events are ticked from the start; the others are off until you tick them.
3. Press **Send a test notification** to get a real message on every channel. **Last messages** shows what was sent
   and what failed, without secrets.

| Event | Id | Urgent |
| --- | --- | --- |
| Many failed sign-ins | `login-burst` | yes |
| An update failed | `update-failed` | yes |
| A restore failed | `restore-failed` | yes |
| A restore finished | `restore-finished` | no |
| AutoSourcarr was updated | `update-finished` | no |
| A new version is available | `update-available` | no |
| A backup failed | `backup-failed` | no |
| A task failed (not one you cancelled) | `task-failed` | no |
| A source needs attention (paused after real failures; a local timeout or a locked chapter never counts) | `source-attention` | no |
| An extension needs a newer AutoSourcarr | `extension-incompatible` | no |
| A repair proposal is waiting | `repair-proposal` | no |
| A guest reported something as incorrect (once per reported chapter or entry, not per guest) | `guest-report` | no |
| A guest request is waiting (0.6.2; not for auto-approved guests) | `request-new` | no |
| A guest request is finished (0.6.2; the title is in the library, with everyone who asked) | `request-done` | no |
| Guests voted a duplicate pair up (0.6.2; once per pair, at `GUEST_VOTE_NOTIFY_SCORE`) | `duplicate-votes` | no |

How messages are sent:

- **Grouping.** Equal events within five minutes (`NOTIFICATION_GROUP_SECONDS`) become one message with a count and
  the first and last time. A normal message is sent when that time has passed; an urgent one is sent at once and its
  repeats follow as one message.
- **Quiet hours.** Set your own under Settings → Notifications, or one default for everyone with `NOTIFICATION_QUIET_HOURS`
  (for example `22:00-07:00`, in the server's time zone). During quiet hours only urgent messages are sent; the others
  arrive together as one message when the quiet hours end.
- **Failures.** A channel that fails is tried again after 30 seconds, 2, 10 and 30 minutes (Discord's own waiting time
  is respected), then given up. A failing channel never holds up another channel or the app. At most 500 messages
  wait; beyond that the oldest are dropped and the channel is told how many.
- **Privacy.** Texts are scrubbed of secrets, keys, addresses with credentials and IP addresses before they are sent.
  Manga titles are kept. Redirects are never followed.
- `NOTIFICATIONS_ENABLED=false` switches all of it off. `PUSH_ENABLED=false` switches only push off.

### Install as an app, and push (0.6.1, new)

**Install.** AutoSourcarr can be added to the home screen of a phone or tablet and then opens full-screen with its own
icon (the one chosen with `APP_ICON`). No app store and no extra service. It needs the **https** address of your
AutoSourcarr; a plain `http://` address (your LAN address and port) cannot be installed. **Settings → Customization →
Install as an app** shows what applies to the device you hold:

| Device | How |
| --- | --- |
| Android (Chrome, Edge, Samsung Internet), and Chrome or Edge on a computer | Press **Install AutoSourcarr**. If the button is not shown, use the browser menu: "Install app" or "Add to Home screen". |
| iPhone and iPad | There is no button. In Safari tap **Share**, then **Add to Home Screen**. |

The same panel, the setup step "How you reach the app" and **System → Status** ("Install as an app and push") say
whether the page is open over HTTPS and whether the public address (`AUTOSOURCARR_PUBLIC_URL`) is set and uses https,
and what is missing. The installed app is the same online app: nothing is stored on the device, and without a
connection it shows a short "not reachable" notice.

**Push.** Under **Settings → Notifications → This device**:

1. Press **Enable notifications on this device** and allow them when the browser asks. On iPhone and iPad this only
   works in the installed app (iOS 16.4 or newer): install it first, open it from the home screen, then enable.
2. The table "What you get, and where" now has a column **Push**: tick the events you want. Urgent events are ticked
   from the start. Grouping and quiet hours apply as for every channel.
3. **Send a test to my devices** shows a real notification. The list shows your devices; **Remove** stops one.

- Push is per user and per device: each person enables their own devices and only they see and remove them.
- **Hide details on the lock screen** (on until you switch it off): a notification then says only what kind of event
  it is ("A task failed") and "Open AutoSourcarr for details."; switched off, it also shows the message text.
- The server sends each message, encrypted for your device, to the push service of your browser's maker (Google for
  Chrome and most Android browsers, Mozilla for Firefox, Apple for iPhone, iPad and Safari, Microsoft for Edge). It
  therefore needs outbound HTTPS to the internet. The push service sees that a message was sent and when, your
  server's public address (as the sender's contact, when it is an https address) and nothing of the message. A device
  whose subscription ended is removed by itself.
- The keys for this are made on first use and stored in `push-keys.json` next to `config.json`, the private key
  encrypted with `config.key`. Restoring an instance without them means every device enables notifications again.
- This part is new and could only be tested against the standards' own examples, not yet on many phones: please
  report what does not work.

Webhook body (format 1; fields are only ever added):

```json
{
  "app": "AutoSourcarr", "format": 1, "id": "5f0c…", "test": false,
  "kind": "task-failed", "title": "A task failed (3 times)", "text": "Library scan: the disk is full\nHappened 3 times between …",
  "urgent": false, "sent_at": "2026-12-24T12:05:00.0000000+00:00",
  "items": [
    { "kind": "task-failed", "title": "A task failed", "text": "Library scan: the disk is full", "urgent": false,
      "count": 3, "first_at": "2026-12-24T12:00:00.0000000+00:00", "last_at": "2026-12-24T12:04:00.0000000+00:00" }
  ]
}
```

`kind` is the event id from the table, `test` for a test message, or `digest` when several items waited together
(then `items` has one entry each; an item of kind `dropped` says how many messages were dropped). The header
`X-AutoSourcarr-Event` repeats `kind`. With a signing secret, `X-AutoSourcarr-Signature` is `sha256=` followed by the
lower-case hex HMAC-SHA256 of the exact body bytes, keyed with the secret: compute the same on your side and compare.

Not in this version: messages to guests.

## Guests (0.6.2)

Guests may look at the catalogue and ask for titles (see "Guest requests" below); they change nothing else. Guest
access is off until the owner switches it on, and nobody becomes a guest by themselves: there is no guest button on
the login page.

1. The owner sets **Guest access** to `invite` (Settings → Application settings → Security, `GUEST_ACCESS`).
2. An admin opens **Settings → Security → Guests**, enters who the invite is for (for example "Sam's tablet") and
   chooses **Make invite**. The link and its QR code are shown once. "Address guests open" is the address in front of
   the link: it must be the address that shows AutoSourcarr's own login page.
3. The guest opens the link on the device that should become a guest, gives the device a name and chooses **Join**.
   The link works once and for 7 days. The device then holds a cookie; there is no account and no password.

| You want to | Do this |
| --- | --- |
| Give the same person a second device | **New link** next to their invite (at most 5 devices per invite). An older unused link of that invite stops working. |
| Cut off one device (lost phone) | **Revoke** in the "Guest devices" list. The invite and its other devices stay. |
| Cut off a person | **Revoke** next to the invite: its link and all its devices stop working at once. |
| End all guest access | The owner sets Guest access to `off`. Every invite and device is removed and does not come back when it is switched on again. |
| Let a guest device expire by itself | It is removed when it was not used for `GUEST_TOKEN_IDLE_DAYS` days (default 30, 1 to 365). Every use starts the time again. |

What a guest can do: read the catalogue list, search it, open an entry and its chapter list, see covers and the
status counts. These reads come from cached copies that are renewed after a change, so any number of guests does not
slow down your own pages or background tasks. A guest can also send requests. What a guest cannot do: change anything else, start a refresh, see settings,
keys, the security log, how something was matched, or the addresses of your sources' servers. A guest never gets a
reader key for Mihon by themselves; make one for them under **Keys** if you want that.

What a guest reaches, exactly (the same for a device by invite, a guest account and a guest of your sign-in portal):
the guest pages and their own routes under `/api/v1/guest/`, the source list, Popular, Latest and search, one entry
and its chapter list, an entry's cover, and the status counts. Everything else is refused. In particular a guest
cannot open chapters or pages through the app (`/api/v1/chapters/...`, `/api/v1/pages/...`): reading goes through
Mihon with a reader key, which only an admin makes. Tags, the metadata table, source covers and source icons are
not served to guests either. An entry address in any other spelling than its plain number answers "not found".
At most three requests of one guest that need more than the cached copies (covers, sending requests or reports)
run at the same time; one guest sends one backup at a time, and the app reads two guest backups at a time.

- Requests of one guest are limited (600 a minute), and so are tries of invite links from one address (10 in 15
  minutes). Invites, devices joining, failed links and revocations are in the security log.
- With sign-in through a portal (Authelia) the portal's guests are the members of `AUTH_GUEST_GROUPS`: they need no
  invite and are named by the portal. Invite links then work only at the direct address with
  `AUTH_FALLBACK_METHOD=forms`. With `AUTH_METHOD=basic` there are no invites.
- Guest invites and guest devices are never part of a backup. After a restore that takes the accounts from the
  backup, make new invites.
- Not in this version: votes, quick review and "find and merge" for guests.

### What a guest sees (0.6.2)

A guest never sees the admin pages. Opening AutoSourcarr as a guest (a guest device, a guest account, or a guest of
the sign-in portal) shows the guest pages, with the same header and sidebar:

| Page | What it is for |
| --- | --- |
| **Catalogue** | The list of titles in pages, with a search box. A title opens its page: cover, description, other names, the sources that have it (with a link to its page at the source) and the chapter list. |
| **Mark as incorrect** | A button on an entry and on every chapter. The guest can add a note of at most 500 characters. See "Reports from guests" below. |
| **Request a title** | Type titles (one per line, at most 50 at a time) or send a Mihon `.tachibk` or Tachiyomi `.proto.gz` backup. The page shows how many titles the guest may still ask for, and for every title what became of it: requested, asked before, already in the library, declined before, or over the limit. |
| **My requests and reports** | What this guest sent, with its status (waiting, approved, in the library, fixed, declined) and the admin's note or reply. **Open** and **Archive** separate waiting from finished items. A new status shows after **Refresh** or when the page is opened again; there is no live update for guests. |
| **This device** | Who the guest is. A guest device can be forgotten here ("Forget this device") and has a link to the login page to sign in with an account instead. |

- When a page is being prepared (right after a change in the catalogue) the guest reads "AutoSourcarr is preparing
  this page" and it is tried again by itself; that is not an error.
- A guest cannot make a reader key for Mihon. The guest pages say so; an admin makes the key under **Keys**.
- An admin who wants to see the guest pages can open `/static/guest.html`: it only says that the pages are for
  guests. To try them, make an invite and open its link in a private browser window.

### Guest requests (0.6.2)

Like Overseerr for Sonarr: a guest asks, an admin decides.

1. A guest asks for titles: typed, or by sending a Mihon `.tachibk` or Tachiyomi `.proto.gz` backup (at most 16 MiB
   and 5,000 titles; every library title of it becomes a request and the file is not kept).
2. That only stores requests. Nothing is searched, no source is asked and nothing is imported.
3. An admin approves or declines. Approving hands the titles to the normal backup import, as one run under
   **Imports** with that admin as its actor: titles the import's own automatic rules accept are added to the main
   library; the others wait in the Imports review like any import. Approving needs `MAIN_SUWAYOMI_URL`.
4. Each request follows its import row: **completed** when the title is in the library, **declined** when you skip
   the row, and still **approved** while it waits for your match. A source that did not answer never declines a request.

| What | How it works |
| --- | --- |
| Several guests ask for one title | One request that lists everyone who asked. The guests see only that others asked too, not who. |
| A request is finished | The notification "A guest request is finished" names everyone who asked. Guests have no notification channel: each guest sees the status in its own list. |
| A declined request | Stays declined for the guests who asked: the same title is not queued for them again, and they read your note. Another guest may ask. **Reopen** takes a decline back. |
| A title that is already in the library through an earlier request | Answered "available" at once; no request, not counted. |
| Limits (`GUEST_REQUEST_LIMIT`, `GUEST_REQUEST_LIMIT_DAYS`) | 20 titles in 7 days per guest by default; 0 = no limit. Titles over the limit are refused, the rest of a backup is taken. A live source search a guest starts on find and merge counts as one title, and "used" in the guest's allowance includes it. |
| Other limits per user or group (`GUEST_REQUEST_LIMITS`) | `authelia:sam=50, group:family=10, guest:4f2a9c=0`. A guest's own entry wins over groups; of several groups the most generous counts. |
| No queue for trusted guests (`GUEST_REQUEST_AUTO_APPROVE`) | `authelia:sam, group:family`: their requests go straight to the import. The import still accepts a title only by its own rules (never below the 0.94 title floor, always with the edition and identity checks); the rest waits for you under Imports. These guests can start source searches, so name only people you trust. `GUEST_REQUEST_AUTO_APPROVE_UNLIMITED` (default on) also frees them from the limit. |
| Switch requests off | `GUEST_REQUESTS=false`: guests only read. |

- A guest is named in these lists by its identity, as the Guests list and the Requests list show it to copy:
  `guest:<invite id>` for an invite, `account:<id>` for a guest account, `authelia:<user name>` for a user of the
  sign-in portal; or by a portal group (`group:name`). A plain name is refused when you save: an invite's label, an
  account and a portal user can share a name. Admins change these settings (not a script key); they apply without a restart, and each change is
  in the security log, as is who sent requests and who decided them.
- Requests are part of a backup (they are in the catalogue database) and are kept over a catalogue reset and a full
  reset. Guest invites are not in a backup: after a restore with the accounts a new invite is a new guest, and the
  requests of the old invite stay in the list under its name.
- Where: admins decide under **Activity → Requests** (Waiting, Approved, Finished, Declined; the sidebar shows how
  many wait). When no main library is connected the page says so and Approve is switched off. Guests ask under
  **Request a title** on their own pages.
- What a guest's request carries: the title, author, artist, description, genres and status. The source and the
  source's address of a title in a guest's backup are not kept, and neither is the cover address: the import finds
  the entry by the title and its checks, never by an address a guest named. The Requests list shows all of it.
- An auto-approved guest joining somebody's waiting request replaces its stored details with their own before it is
  approved; a request whose details came from another guest is never approved automatically.
- A guest's backup is cut down before it is read: at most 16 MiB, 24 MiB unpacked and 5,000 titles; chapters, reading
  history and tracking in it are skipped.
- "My requests and reports": a guest's requests are a section of that list (`/api/v1/guest/mine`, section
  `requests`, next to `reports`): open ones are pending or approved, finished ones (completed or declined) are in the
  archive. `/api/v1/guest/requests` stays as the detailed view, which also says how many others asked for a title.
- Finished requests are kept like finished reports: the newest 2,000 of the last 180 days (the admin list has them
  under "archived"). Open requests are never removed, and a finished one is kept for as long as it still counts
  toward a guest's limit. Once a declined request has left the archive, its title can be asked for again and you
  decide again; once a completed one has left, the title is a new request that the import answers "existing".

### Votes on duplicates and find and merge (0.6.2)

Guests can say what they think of a duplicate pair. A vote changes nothing by itself: only an admin merges or
rejects a pair.

| Step | What happens |
| --- | --- |
| A guest votes | +1 means "the same work", -1 means "different works". Each guest has one vote per pair and can change it or take it back. |
| A guest suggests a pair | On the find-and-merge page a guest picks two to six entries (or source copies that are in the catalogue). Every pair among them joins the duplicates list with that guest's +1. |
| Admins are told | Once per pair, when its score (votes for minus votes against) first reaches `GUEST_VOTE_NOTIFY_SCORE` (default 5), by the notification "Guests voted a duplicate pair up" (`duplicate-votes`). No guest is named in it. |
| An admin decides | Under **Duplicates**, as before: merge, or "different works". The decision is made in the admin's name. It closes voting for that pair, and its entry in the decision log names the votes ("guest votes: 4 for, 1 against, score +3"). |
| After the decision | A rejected pair shows as rejected to guests and takes no more votes. Each guest sees whether their own vote matched. |

- Guests see the score and the number of votes of a pair and their own vote. A guest never sees who voted, who
  suggested a pair or which admin decided.
- Admins see who voted what, can sort the pairs by score from high to low or low to high, and see a mark "probably
  different" on a pair whose score is at or below minus `GUEST_VOTE_DIFFERENT_SCORE` (default 3).
- Accuracy: for each guest, the share of their votes that matched the decision. Only decided pairs count; a vote on
  an open pair never does. A pair that was merged automatically or on another page counts as decided "the same work".
- Live search: with `GUEST_LIVE_SEARCH` on (the default) a guest can search one title on one chosen source, also a
  title that is not in the catalogue. The search is a background job of the lowest priority and runs one at a time,
  so it never runs ahead of admin work. The answer is kept for six hours and shared with everyone who asks for the
  same title on the same source. Each search a guest starts counts as one title against `GUEST_REQUEST_LIMIT`; a kept
  answer costs nothing. A search that timed out is shown as "unavailable, try again", is given back to the guest's
  count and is never kept as "nothing found".
- A source copy that is not in the catalogue cannot be suggested for a merge. The guest asks for the title as a
  request instead.
- Limits: 60 votes, 6 suggestions and 6 live searches a minute per guest; 30 new suggested pairs per guest in 24
  hours; at most 5,000 open pairs. The newest 5,000 decided pairs are kept, so accuracy is over recent decisions.
- Settings (Settings → Application settings → Security, or the Compose variables of the same names; a change applies
  within a few seconds; an admin account or the admin token changes them, not a script key): `GUEST_VOTES` (on or
  off), `GUEST_VOTE_NOTIFY_SCORE` (0 to 1000, 0 = never), `GUEST_VOTE_DIFFERENT_SCORE` (0 to 1000, 0 = never),
  `GUEST_LIVE_SEARCH` (on or off).
- Votes are stored in the catalogue database, so they are part of a backup and come back with a restore. A database
  reset and a full reset keep them: a pair is attached again to the entries that hold its source records; when
  that is not clear the pair is kept and shown to admins as gone. The kept answers of live searches are in memory
  only and are not in a backup.
- Not in this version: the voting page, quick review and the find-and-merge page themselves (the routes are
  `/api/v1/guest/duplicates` and `/api/v1/guest/find-merge/search` for guests and `/api/v1/duplicates/votes` for
  admins).

### Reports from guests (0.6.2)

A guest can mark one chapter, or a whole entry, as incorrect and add a short note. A report changes nothing by
itself. It waits until an admin looks at it.

| Step | What happens |
| --- | --- |
| A guest reports a chapter or an entry | One item is made. When more guests report the same chapter or entry, it stays one item and lists everyone who reported it. The same guest reporting it again is counted once. |
| Admins are told | Once per item, by the notification "A guest reported something as incorrect" (`guest-report`), for the admins who ticked it under **Settings → Notifications**. The note is never part of the message. |
| An admin confirms | The admin chooses the fix: reject one source copy of the chapter, or split the chosen source records off the entry. This is the same action as on the entry page, made in the admin's name, with one entry in the decision log that names the report. |
| An admin dismisses | Nothing in the library changes. The admin can say "declined" or "fixed another way" and add a reply for the guests. |
| Where | **Activity → Reports**: **Open** and **Archive**, with a count in the sidebar. **Review** on a report shows everyone who sent it with their notes, the fix to choose and the reply field; **Open entry** opens the entry. |
| The guest follows it | Each guest sees their own reports under **My requests and reports** with the status: pending, fixed or declined, and the admin's reply. A guest never sees who else reported something. |

- A note is plain text of at most 500 characters. It comes from a guest: it is shown as text only.
- Limits: one guest can send `GUEST_REPORTS_PER_DAY` new reports in 24 hours (default 20, 0 to 500; 0 switches guest
  reports off) and can try at most 5 reports a minute. Every guest has their own count: an invite with all its
  devices, a guest account, or a guest of the sign-in portal by the portal's name. The setting is under Settings →
  Application settings → Security, or the Compose variable of the same name; a change applies within a few seconds.
  Like the request and vote settings it is changed by an admin account or the admin token, not by a script key.
- Finished reports move to an archive, so the open list stays short. The archive keeps the newest 2,000 finished
  reports of the last 180 days. At most 2,000 reports wait at a time.
- When the reported chapter or entry no longer exists, the report says so and can only be dismissed.
- Reports are stored in the catalogue database, so they are part of a backup and come back with a restore. Who sent
  them comes back as the name shown then; the invites themselves are not in a backup, so after a restore on another
  instance those guests no longer see their old reports.
- A database reset and a full reset keep the reports. After a reset an open report is shown again at the entry that
  holds its source records; when that is not clear it is shown as gone, and an admin decides.

## Versions and updates

AutoSourcarr has two version series, both published as `ghcr.io/littlehund/autosourcarr`:

| Line | Versions | Image tags |
| --- | --- | --- |
| Blood (the app being moved to the Blood language piece by piece) | `blood-0.1.0`, `blood-0.1.1`, ... | `blood-0.1.0` (fixed), `blood-latest` (moving) |
| All-C# (the app up to 0.6.2) | `0.5.0` ... `0.6.2` | `0.6.2` (fixed), `latest` (moving) |

- The version at the bottom of the left bar and under **System → Status** names the line: `blood-0.1.0`, or
  `v0.6.2` on the all-C# line.
- `latest` still means the all-C# line. A Blood image is only pulled when the Compose file names `blood-latest` or a
  fixed `blood-X.Y.Z`.
- The update notice (**What's new** at the top of the app) only announces releases of the line you run: a Blood
  image never offers 0.6.2 or another plain-number release as an update, and a 0.6.x image never offers `blood-*`.
  Numbers are only compared inside one line, so 0.6.2 is not "newer" than blood-0.1.0.
- Moving from 0.6.2 to the Blood line is an ordinary update: change the image tag and redeploy. The app copies the
  databases first, as before every update. A backup made by 0.5.x–0.6.2 restores into the Blood line. Whether a
  backup, catalogue file or matching profile can be read depends on its format and database schema number, not on
  the version that wrote it.
- The reader extension of the Blood line has a higher version code than every all-C# extension (blood-0.1.0 is
  1.4.101000, 0.6.2 is 1.4.6002), so Mihon and Suwayomi offer it as an update.

## Diagnostics and recovery

Open **Status → Download diagnostic logs** for one redacted file with bounded app,
integrated engine and tool logs. It excludes configuration, accounts, signing keys,
cookies, private repair conversations/patches and raw source packages. Review any
free text before sharing. Host, reverse proxy and other-container logs may still
need collecting separately.

**Evidence & session** on a repair gives its retained state and checks. **Download
source inputs** deliberately exports selected original JAR/APK files and hashes;
these are unredacted source packages and should be shared privately.

**Settings → Backup & tools → Backup & restore** creates, downloads and restores backups of both
databases and the settings. Secrets (accounts, keys, passwords of connections)
are left out unless the owner made **recovery codes** in the same place: then
each backup carries them encrypted, the list shows "with secrets", and a restore
asks for one of the 8 codes (leave it empty to restore without the secrets).
Keep the codes outside the server. With AutoSourcarr's own login page, viewing
or replacing the codes asks for the owner's password again; with sign-in through
a portal (Authelia) there is no password to ask for, so the portal session is the
only protection there: use the portal's second factor (see
[Authelia](reverse-proxy/authelia.md#what-protects-the-owners-most-sensitive-actions-with-portal-sign-in-061)).
The list names each backup's kind
(manual, scheduled, automatic before an update, before a restore) and can be
filtered by it. Scheduled backups are off by default: switch them on there, choose
the time of day and how many daily, weekly and monthly ones to keep. Only
scheduled backups are deleted by those rules; the page shows when the next one is
due and how the last one ended.

Keep a consistent backup of config, both application databases and persistent
data. See [installation and backup guidance](INSTALLATION.md#upgrading-and-backups)
before upgrades, relocations, replacement restores or resets. Release-specific
changes and known validation limits are in [CHANGELOG](../CHANGELOG.md).

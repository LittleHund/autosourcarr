# Authelia in front of AutoSourcarr

Everything stays behind Authelia except two paths that phones use without a browser
sign-in:

| Path | Who calls it | Protection |
|---|---|---|
| `/api/reader/v1/...` | the AutoSourcarr reader extension (Mihon, Tachiyomi forks, Suwayomi) | AutoSourcarr's reader key (`X-AutoSourcarr-API-Key`), read-only GET/HEAD |
| `/api/reader/repo/...` | the reader app adding and updating the AutoSourcarr extension repository; since 0.6.1 also the phone's browser opening the two pages "Add to Mihon" (`/api/reader/repo/add`) and "Connect Mihon" (`/api/reader/repo/connect`) | none needed: the prebuilt extension, its icon and index, and two fixed pages (no address, key or catalogue data; GET/HEAD only) |

Put these rules **before** your normal rule for the AutoSourcarr host. The first rule
is the exact reader rule; do not widen it.

`/api/reader/repo/` stays the only other bypass. Since 0.6.1 it also serves the two pages
behind the QR codes and links of **Status → Reader setup**: `add` and `connect` in rule 2
below. If you set this up before 0.6.1, add those two words to your rule 2; without them a
phone that scans a code lands on the Authelia sign-in page first (it still works after
signing in). The "Connect Mihon" page gets the address and the reader key only in the part
of the link after `#`, which a browser never sends: they reach neither the proxy, its log
nor AutoSourcarr.

```yaml
access_control:
  default_policy: deny
  rules:
    # 1. Reader API: AutoSourcarr checks the reader key itself.
    - domain: autosourcarr.example.com
      resources:
        - '^/api/reader/v1([/?].*)?$'
      policy: bypass
    # 2. Reader extension repository and its two pages for phones (public, GET/HEAD only).
    - domain: autosourcarr.example.com
      resources:
        - '^/api/reader/repo/(index\.min\.json|repo\.json|add|connect|apk/[A-Za-z0-9._-]+\.apk|icon/[A-Za-z0-9._-]+\.png|jar/[A-Za-z0-9._-]+\.jar)$'
      methods:
        - GET
        - HEAD
      policy: bypass
    # 3. Everything else (the web UI, /api/v1, /api/admin): signed in.
    - domain: autosourcarr.example.com
      policy: two_factor
```

Never bypass `/api/v1/`, `/api/admin/`, `/`, `/api/reader/` as a whole or the whole
hostname. The reader API accepts only GET and HEAD and answers 401 without a valid key.

## Installed app and push (0.6.1): no new rule

Installing AutoSourcarr on a phone and push notifications (see the
[user guide](../USER_GUIDE.md#install-as-an-app-and-push-061-new)) need **no bypass rule**. The browser fetches three
things from AutoSourcarr for it, all as the signed-in user, through the normal rule:

| Path | What | Notes |
|---|---|---|
| `/manifest.webmanifest` | name, colours and icon list of the installed app | the page asks for it with the sign-in cookie (`crossorigin="use-credentials"`) |
| `/app-icon/...` | the icons | already used by every page |
| `/service-worker.js` | the small script that shows a push message | fetched by the browser with the sign-in cookie; it stores nothing |

What to check on your proxy:

- All three must reach AutoSourcarr unchanged (a normal "forward everything" proxy host does that; no caching rule
  for them: AutoSourcarr sends `Cache-Control: no-cache`).
- The Authelia session cookie must be valid for the AutoSourcarr host (it is, when the cookie domain covers it, the
  usual setup). If "Install" is not offered or the installed app has no icon, open
  `https://autosourcarr.example.com/manifest.webmanifest` in the same browser: it must show JSON, not the sign-in page.
- If your Android phone installs only a plain shortcut, or an iPhone shows a blank icon, the phone fetched the icons
  without your sign-in. Then, and only if you want it, add `^/app-icon/.*$` and `^/manifest\.webmanifest$` to the
  GET/HEAD bypass: they hold the app's name and pictures and nothing of your library. Do not bypass
  `/service-worker.js` together with anything under `/api/v1/`.
- An installed app on iPhone or iPad keeps its own sign-in, separate from Safari: you sign in to Authelia once more
  inside it.
- Push messages are sent **by the server**, not through the proxy: the AutoSourcarr container needs outbound HTTPS
  (port 443) to the browser makers' push services (`fcm.googleapis.com`, `updates.push.services.mozilla.com`,
  `web.push.apple.com`, `*.notify.windows.com`). Nothing new comes in from outside.

## Guests (0.6.2): no new rule, and nothing to bypass

Guests are people who may look at the catalogue and ask for titles (guest requests); they change nothing else.
Behind Authelia there are two kinds, and neither needs a bypass:

| Guest | How they get in | What you set |
|---|---|---|
| A user of your portal | They sign in at Authelia like everyone else. AutoSourcarr makes them a guest when the proxy's group header names one of the groups in `AUTH_GUEST_GROUPS`; the portal's user name is who they are. No invite, no device token. | `AUTH_GUEST_GROUPS` (for example `family`) in AutoSourcarr, and an Authelia rule that lets that group reach the host (below). |
| Somebody without a portal account | An invite link from **Settings → Security → Guests**, opened at the address that shows AutoSourcarr's own login page. | `GUEST_ACCESS=invite` and `AUTH_FALLBACK_METHOD=forms`; the link must use the direct address (for example `http://nas:8282/guest/join#...`), not the Authelia address. |

The rule for the guest group is your normal rule 3: the group must be allowed to sign in for the AutoSourcarr host.
If rule 3 names subjects, add the guest group to it, with the same or a stronger policy:

```yaml
    - domain: autosourcarr.example.com
      subject:
        - 'group:admins'
        - 'group:family'      # the group named in AUTH_GUEST_GROUPS
      policy: two_factor
```

- Authelia decides who may reach the host; AutoSourcarr decides what they are. A portal user in neither
  `AUTH_ADMIN_GROUPS` nor `AUTH_GUEST_GROUPS` is refused by AutoSourcarr.
- Taking a user out of the group at the portal ends their guest access with their next request: nothing is stored
  for them in AutoSourcarr.
- **Do not bypass** `/guest/join`, `/api/v1/guests/` or `/api/v1/guest/`. Through the proxy AutoSourcarr never reads a
  guest device cookie and refuses the invite exchange (409), exactly as it never reads a login-page session there:
  a bypass would only put an unauthenticated path on the internet and still not work.
- A guest never gets a reader key by themselves. For Mihon an admin makes a reader key per guest under
  **Settings → Security → Keys**; the reader rule above stays the only path a phone uses without the portal.
- Guest requests (0.6.2) use the same groups: `GUEST_REQUEST_LIMITS` and `GUEST_REQUEST_AUTO_APPROVE` take
  `group:name` entries, compared with the groups the proxy names for each request (for example
  `GUEST_REQUEST_LIMITS=group:family=10`). One portal user is named `authelia:<user name>`, for example
  `GUEST_REQUEST_AUTO_APPROVE=authelia:sam`; a plain name is refused. A portal guest's requests are listed under the
  portal's user name.

## Sign-in settings in AutoSourcarr 0.5.0

To keep Authelia as the only sign-in, set both in AutoSourcarr (Settings, `config.json` or the Compose
`environment:`):

- `AUTH_METHOD=external`: AutoSourcarr takes the signed-in user from Authelia's `Remote-User` header.
  Without it, 0.5.0 uses its own forms sign-in (an owner account is created at the first visit).
- `AUTH_TRUSTED_PROXIES`: the address of the proxy that adds those headers (the proxy container's own IP, for
  example `172.18.0.3`; a whole Docker network such as `172.18.0.0/16` also works, but then every container on
  it is trusted to say who is signed in). Identity headers from any other address are ignored, and loopback is never trusted. With
  an empty list, external sign-in refuses every request and says so on the login page.

### The word `gateway` (0.6.0)

`AUTH_TRUSTED_PROXIES=gateway` saves looking up an address: the word stands for the AutoSourcarr container's
default gateway, read once at start from `/proc/net/route` (Linux only). The Status page shows what it found
("gateway = 172.18.0.1"); when it cannot be read the word matches nothing and Status says so. It can stand next to
addresses and ranges (`gateway, 172.18.0.3`).

What trusting the gateway means: with Docker's default bridge network the gateway is the address every request from
outside the Docker network appears to come from (published ports, the Docker host itself).

- Right: the reverse proxy runs on the Docker host, or reaches AutoSourcarr through its published port.
- Wrong: anyone you do not trust can reach the published port directly. They could send `Remote-User` themselves
  and sign in as anyone. Then do not publish the port (or bind it to `127.0.0.1` on the host), or list the proxy
  container's own address instead.
- An installed extension runs inside the container and can reach the published port through the gateway, so it could
  send the identity header too. Trust the gateway only with extensions you trust, or set a proxy secret (next
  section), which closes this weakness; listing the proxy container's own address does not have it either.
- Wrong with host networking (`network_mode: host`): the gateway is your router.

A proxy in a container on the same Docker network as AutoSourcarr (the usual Nginx Proxy Manager setup with
`forward host autosourcarr`) arrives from its own container address, not from the gateway: list that address.

To see what to trust, open `/api/v1/auth/status` as an administrator (or with the admin token) through the proxy:
`request.address` is the address the request came from as AutoSourcarr sees it, `request.trusted_proxy` whether it
is trusted and `request.identity_header_sent` whether the user header arrived. Visitors never get these fields, and
the header's value is never shown.

### Optional proxy secret (0.6.0)

By default a request counts as "from the proxy" by its address alone. `AUTH_PROXY_SECRET` adds a second proof: a
value only your reverse proxy knows, sent in the header `X-AutoSourcarr-Proxy-Secret`.

| `AUTH_PROXY_SECRET` | A request from a trusted address |
|---|---|
| empty (default) | is the proxy; nothing changes |
| set, header matches | is the proxy: `Remote-User`, `Remote-Groups` and `X-Forwarded-For` are read |
| set, header missing or wrong | is treated exactly like a request from any other address: identity headers are ignored; it is refused, or gets the login page with `AUTH_FALLBACK_METHOD=forms` |

This closes the weakness of `gateway` and of a whole trusted network: an installed extension or another container
can reach AutoSourcarr from a trusted address, but does not know the secret.

1. Make a long random value, for example `openssl rand -hex 32` (16 to 256 printable ASCII characters, no double
   quotes).
2. In the proxy, add it to every `location` that passes requests to AutoSourcarr (at least `location /`, the one
   that sets `Remote-User`). In Nginx Proxy Manager that is the proxy host's Advanced tab:

   ```nginx
   proxy_set_header X-AutoSourcarr-Proxy-Secret "the-value";
   ```

   `proxy_set_header` replaces whatever a browser sent under that name. Do not add it to the Authelia
   verification location: Authelia does not need it.
3. Set `AUTH_PROXY_SECRET` to the same value in AutoSourcarr (Compose environment, or Settings > Application settings, group
   Security, as the owner). Do step 2 first: once the secret is set, the proxy is not believed without the header.

Only the owner can change it, and no page or API shows it again. `/api/v1/auth/status` tells an administrator
whether it is working: `request.proxy_secret_configured` and `request.proxy_secret_matched` (never the value);
Status says whether a secret is set. A location without the header still works for the reader API and the
extension repository (they do not use the proxy's identity), but AutoSourcarr then sees the proxy's address
instead of the client's for those requests.

### Opening the app at its LAN address as well (0.6.0)

With external sign-in a request that does not come from a trusted proxy has no user and is refused, so
`http://<host>:8282` does not work. `AUTH_FALLBACK_METHOD=forms` changes that:

| Request comes from | Sign-in |
|---|---|
| a trusted proxy | external only: the proxy's header names the user; a login-page session cookie is not read |
| any other address | forms only: the login page, a local account and its password; identity headers are not read |

- The owner sets the password once: open AutoSourcarr through the sign-in portal, Settings > Security, "Password
  for the login page". Until then the owner cannot sign in at the LAN address. Other people use accounts the owner
  adds on the same page. Users who exist only at the sign-in portal (group admins and guests) have no local account.
  0.6.2: guest invites (`GUEST_ACCESS=invite`) are used on this login page's address too; see "Guests" above.
- Everyone who can reach the port can then try passwords on the login page; attempts are slowed, refused after too
  many, and written to the security log. `AUTH_LOCAL_NETWORKS` (for example `192.168.1.0/24`) limits the login
  page to those addresses; others are refused as before.
- Without `AUTH_PROXY_SECRET` a request counts as "from the proxy" by its address alone. If the LAN reaches AutoSourcarr from the same address
  as the proxy (for example `gateway` with Docker Desktop or rootless Docker, where every published-port request
  comes from the gateway), it is treated as the proxy: no login page, and the warning above applies. With the
  secret set, only the proxy's own requests carry the header, so the LAN gets the login page there too.
- Two-factor sign-in (0.6.1): an account that signs in on this login page can switch it on under Settings >
  Security while signed in there (not through the portal). The login page then asks for the password and a code from
  an authenticator app. Through the sign-in portal nothing is asked by AutoSourcarr: the portal's own two-factor
  applies. Handing ownership to another account is not offered with external sign-in: the owner is the account
  named in `AUTH_OWNER_EXTERNAL_USER`; change that setting to the new owner's portal name and restart.
- The default is `none`: nothing changes until you set it.

### What protects the owner's most sensitive actions with portal sign-in (0.6.1)

With AutoSourcarr's own login page, three actions ask for the owner's password again (and a code, with two-factor
sign-in): viewing, generating, replacing, locking and unlocking the **backup recovery codes**; opening a backup's
secrets for a **restore that takes the backup's accounts**; and **handing ownership over**.

Through the sign-in portal AutoSourcarr has no password to ask for, and it cannot ask the portal to ask again:

| Action | Through the portal (`AUTH_METHOD=external`) |
|---|---|
| Backup recovery codes: view, generate, replace, lock, unlock | No second question. Protected by the portal session alone (the request must come from the trusted proxy, with `AUTH_PROXY_SECRET` when set, and name the owner). |
| Restore with the accounts of a backup | No password question. One of the 8 backup recovery codes is still needed to open the backup's secrets, and only the owner can do it. |
| Handing ownership over | Not offered. The owner is the account named in `AUTH_OWNER_EXTERNAL_USER`. |

Why nothing more can be demanded: Authelia tells the application who is signed in with four headers (`Remote-User`,
`Remote-Groups`, `Remote-Name`, `Remote-Email`). None of them says how or when the user signed in, and there is no
request an application behind the proxy can make to have the user sign in again. So whoever holds the owner's portal
session (an unlocked computer, a stolen session cookie) can read the recovery codes.

What you can do, all in Authelia:

- Keep `policy: two_factor` on the AutoSourcarr host (rule 3 above), so a password alone never opens it. A rule
  for `'^/api/v1/recovery-codes([/?].*)?$'` and `'^/api/v1/backups/restore/.*$'` with `policy: two_factor` does the same
  for these actions alone when the rest of the host is `one_factor`.
- Keep the portal session short (`session.inactivity` and `session.expiration`); it applies to every application
  under the same cookie domain.
- After generating the recovery codes, **lock** them (Settings > Backup & tools > Backup & restore): a locked set cannot be viewed
  or replaced until it is unlocked. Through the portal the lock is a switch, not a password (there is none), so it
  stops an accident, not somebody who holds your session.
- To have a password asked for these actions, set `AUTH_FALLBACK_METHOD=forms`, give the owner a login-page password
  and do them at the LAN address: there AutoSourcarr asks for the password (and a two-factor code when set up).

## Checking it

```sh
# Reader API without a key: AutoSourcarr's own 401 (JSON), not an Authelia sign-in page.
curl -si https://autosourcarr.example.com/api/reader/v1/sources | head -n 1
# Reader API with a reader key from Settings -> Security: 200.
curl -s -H 'X-AutoSourcarr-API-Key: <device key>' https://autosourcarr.example.com/api/reader/v1/sources | head -c 200
# Repository: 200 JSON array.
curl -s https://autosourcarr.example.com/api/reader/repo/index.min.json | head -c 200
# The "Add to Mihon" page (0.6.1): 200, not an Authelia sign-in page.
curl -si https://autosourcarr.example.com/api/reader/repo/add | head -n 1
# Anything else: redirected to Authelia.
curl -si https://autosourcarr.example.com/api/v1/settings | head -n 1
# Installed app (0.6.1): without a sign-in these are redirected to Authelia too (no bypass is needed).
curl -si https://autosourcarr.example.com/manifest.webmanifest | head -n 1
curl -si https://autosourcarr.example.com/service-worker.js | head -n 1
```

If the reader shows "intercepted by Authelia", rule 1 is missing or comes after the
two_factor rule.

## Several AutoSourcarr servers

Each server has its own hostname, its own two bypass rules and its own device keys.
In the reader, server 1 goes into "AutoSourcarr" settings, server 2 into
"AutoSourcarr (2)" and so on (System -> Status -> Reader setup shows a QR code and a link per slot;
the "Connect Mihon" page hands the chosen slot's address and key to the extension, which saves
them after you confirm in Mihon).

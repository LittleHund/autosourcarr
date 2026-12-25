# Nginx Proxy Manager (with Authelia) in front of AutoSourcarr

Nginx Proxy Manager (NPM) forwards to AutoSourcarr; Authelia protects everything
except the reader API and the reader extension repository:

- `^/api/reader/v1([/?].*)?$`: the reader extension's API. AutoSourcarr requires its
  reader key (`X-AutoSourcarr-API-Key`) and allows only GET/HEAD.
- `^/api/reader/repo/...`: the public extension repository (index, APK, JAR, icon) and, since
  0.6.1, the two pages a phone opens from the QR codes and links of Status → Reader setup
  (`add`: "Add to Mihon", `connect`: "Connect Mihon"). It stays the only other bypass, GET/HEAD
  only. If you set this up before 0.6.1, add `add|connect` to the location below.

Use the matching Authelia rules from [authelia.md](authelia.md) as well.

## Proxy host

1. **Details**: domain `autosourcarr.example.com`, scheme `http`, forward host
   `autosourcarr` (the container name) and port `8282`. Turn on *Websockets support*
   (live updates and the source WebView use them) and *Block common exploits*.
2. **SSL**: a certificate for the domain, *Force SSL* and *HTTP/2* on.
3. **Advanced**: paste the block below (replace `authelia:9091` and the portal
   address with yours).

```nginx
# Authelia's verification endpoint (internal only).
location = /internal/authelia/authz {
    internal;
    proxy_pass http://authelia:9091/api/authz/auth-request;
    proxy_set_header X-Original-Method $request_method;
    proxy_set_header X-Original-URL $scheme://$http_host$request_uri;
    proxy_set_header X-Forwarded-For $remote_addr;
    proxy_set_header Content-Length "";
    proxy_set_header Connection "";
    proxy_pass_request_body off;
}

# 1. Reader API: no Authelia; AutoSourcarr checks the reader key.
location ~ ^/api/reader/v1([/?].*)?$ {
    limit_except GET HEAD { deny all; }
    proxy_pass http://autosourcarr:8282;
    proxy_set_header Host $host;
    proxy_set_header X-Forwarded-For $proxy_add_x_forwarded_for;
    proxy_set_header X-Forwarded-Proto $scheme;
    proxy_buffering off;
}

# 2. Reader extension repository and its two pages for phones: public, GET/HEAD only.
location ~ ^/api/reader/repo/(index\.min\.json|repo\.json|add|connect|apk/[A-Za-z0-9._-]+\.apk|icon/[A-Za-z0-9._-]+\.png|jar/[A-Za-z0-9._-]+\.jar)$ {
    limit_except GET HEAD { deny all; }
    proxy_pass http://autosourcarr:8282;
    proxy_set_header Host $host;
    proxy_set_header X-Forwarded-For $proxy_add_x_forwarded_for;
    proxy_set_header X-Forwarded-Proto $scheme;
}

# 3. Everything else: signed in through Authelia.
location / {
    auth_request /internal/authelia/authz;
    auth_request_set $redirection_url $upstream_http_location;
    error_page 401 =302 $redirection_url;
    auth_request_set $user $upstream_http_remote_user;
    auth_request_set $groups $upstream_http_remote_groups;
    proxy_set_header Remote-User $user;
    proxy_set_header Remote-Groups $groups;

    proxy_pass http://autosourcarr:8282;
    proxy_set_header Host $host;
    proxy_set_header X-Forwarded-Host $http_host;   # recommended: the address the browser used, with its port
    proxy_set_header X-Forwarded-For $proxy_add_x_forwarded_for;
    proxy_set_header X-Forwarded-Proto $scheme;
    proxy_http_version 1.1;
    proxy_set_header Upgrade $http_upgrade;
    proxy_set_header Connection $http_connection;
    proxy_buffering off;   # live updates (server-sent events)
}
```

`X-Forwarded-Host $http_host` is recommended, not required. AutoSourcarr refuses writes that a
browser sends from another site; `Host $host` drops the port, so on a non-default port (for example
`https://name:8443`) the header lets it compare the full address. Without it only the host name is
compared, and current browsers are recognised by their own `Sec-Fetch-Site` header either way.

With *external* sign-in in AutoSourcarr (AUTH_METHOD=external), AutoSourcarr reads
`Remote-User`/`Remote-Groups` only from the trusted proxy. Set AUTH_TRUSTED_PROXIES to the
NPM container's own IP address (`docker network inspect` shows it; give the container a fixed
address so it does not change). A whole Docker network (for example `172.18.0.0/16`) also works,
but then every container on that network is trusted to say who is signed in. It is required: with
an empty list nobody can sign in through the proxy. Loopback and the AutoSourcarr container's own
address are never trusted.

0.6.0: the word `gateway` in AUTH_TRUSTED_PROXIES stands for the AutoSourcarr container's default
gateway. It fits when NPM runs on the Docker host (not in a container on AutoSourcarr's network) or
forwards to AutoSourcarr's published port (`forward host` = the host's address, port `8282`), because
such requests arrive from the gateway. It is wrong when anyone you do not trust can reach that
published port directly: they could send `Remote-User` themselves. With the setup above (`forward
host autosourcarr` on a shared Docker network) NPM arrives from its own container address: list that.
To use AutoSourcarr at its LAN address next to the proxy, set AUTH_FALLBACK_METHOD=forms. Both are
explained in [authelia.md](authelia.md#the-word-gateway-060).

Guests (0.6.2) need no extra location and no bypass: portal users in a group named in AUTH_GUEST_GROUPS
are guests, and invite links (`/guest/join`) are for the LAN address with AUTH_FALLBACK_METHOD=forms. See
[authelia.md](authelia.md#guests-062-no-new-rule-and-nothing-to-bypass).

0.6.0, optional: a proxy secret. Add this line to the Advanced tab, inside `location /` above (and, if
you like, the two reader locations), and set AUTH_PROXY_SECRET in AutoSourcarr to the same value:

```nginx
proxy_set_header X-AutoSourcarr-Proxy-Secret "a-long-random-value";
```

AutoSourcarr then believes `Remote-User` only on requests that carry it, so an installed extension or
another container on a trusted address (the weakness of `gateway` and of a whole trusted network)
cannot sign in as you. Add the line in NPM first, then set the setting. Details:
[authelia.md](authelia.md#optional-proxy-secret-060).

## Installed app and push (0.6.1)

Nothing to add. `/manifest.webmanifest`, `/app-icon/...` and `/service-worker.js` are fetched by the signed-in
browser and go through location 3 like every page; do not give them a location of their own and do not switch on
"Cache Assets" for them (AutoSourcarr sends `Cache-Control: no-cache`, and a cached service worker delays updates).
Installing and push need the proxy host to have a certificate (**SSL** tab, "Force SSL") and
`AUTOSOURCARR_PUBLIC_URL` set to that `https://` address. Push messages leave the AutoSourcarr container directly
(outbound HTTPS to the browser makers' push services), not through NPM. What to check, and the optional icon
bypass: [authelia.md](authelia.md#installed-app-and-push-061-no-new-rule).

Do not add a custom location for `/api/v1`, `/api/admin` or `/api/reader/` as a whole
without Authelia. Check the result with the `curl` lines in [authelia.md](authelia.md).

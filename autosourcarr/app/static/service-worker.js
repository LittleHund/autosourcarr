/* AutoSourcarr service worker (0.6.1: UI-15 installed app, SET-11 web push). Served at the top of the site with
   "Cache-Control: no-cache", so the browser checks for a new one on every visit.

   What it does: shows a push message, opens the app when the message is tapped, and shows a short notice when a
   page is opened while the server cannot be reached.

   What it never does: keep a copy of anything. AutoSourcarr is an online app; every page, script, picture and data
   request goes to the server exactly as it would without this worker, so there is no stale page after an update and
   nothing of one user can be shown to another. There is no stored copy to clear and no list of files to keep in
   step with a release. Only page loads pass through the handler below, and only to catch "no connection". */
'use strict';

// A new worker takes over at once: an update of the app never waits for every tab to close.
self.addEventListener('install', () => self.skipWaiting());
self.addEventListener('activate', event => event.waitUntil(self.clients.claim()));

const OFFLINE_PAGE = '<!doctype html><html lang="en"><head><meta charset="utf-8"><meta name="viewport" content="width=device-width,initial-scale=1">' +
  '<title>AutoSourcarr is not reachable</title><style>body{margin:0;min-height:100vh;display:grid;place-items:center;background:#1B1F26;color:#E5E8ED;' +
  'font:16px/1.5 system-ui,sans-serif}main{max-width:28rem;padding:1.5rem;text-align:center}a{color:#7DB0FF}</style></head><body><main>' +
  '<h1>AutoSourcarr is not reachable</h1><p>This device has no connection to the server right now. Nothing is stored on this device, so the app only works online.</p>' +
  '<p><a href="">Try again</a></p></main></body></html>';

self.addEventListener('fetch', event => {
  const request = event.request;
  // Scripts, styles, pictures and every data request: not handled here, the browser does what it always did.
  if (request.mode !== 'navigate' || request.method !== 'GET') return;
  // A page load: the server's answer as it is (redirects to a sign-in portal included). Only a failed connection gets the notice.
  event.respondWith(fetch(request).catch(() => new Response(OFFLINE_PAGE, {
    status: 503, statusText: 'Offline', headers: {'Content-Type': 'text/html; charset=utf-8', 'Cache-Control': 'no-store'},
  })));
});

/* Only a path of this app is ever opened: "/..." and never "//host" or a full address. Control characters and
   spaces are refused too (a browser drops tabs and line breaks from an address, so "/<tab>/host" would become
   "//host"), and the result must still be on the app's own origin after the browser's own parsing. */
function appPath(value) {
  const path = typeof value === 'string' ? value : '';
  if (!path.startsWith('/') || path.startsWith('//') || path.includes('\\') || path.length > 512 || /[\u0000-\u0020\u007f]/.test(path)) return '/';
  try { const base = 'https://app.invalid', url = new URL(path, base); return url.origin === base ? url.pathname + url.search + url.hash : '/'; } catch (_) { return '/'; }
}
function shortText(value, fallback, length) {
  const text = typeof value === 'string' ? value.trim() : '';
  return text ? text.slice(0, length) : fallback;
}

/* The message is encrypted for this device by the server: {title, body, url, tag, urgent}. A browser requires that
   every push shows something, so a message that cannot be read still shows a plain line. */
self.addEventListener('push', event => {
  let data = {};
  try { data = event.data ? event.data.json() || {} : {}; } catch (_) { data = {}; }
  const tag = shortText(data.tag, '', 64);
  const options = {
    body: shortText(data.body, 'Open AutoSourcarr for details.', 400),
    icon: '/app-icon/app-icon-192.png',
    data: {url: appPath(data.url)},
    requireInteraction: data.urgent === true,
  };
  // Equal kinds replace each other on the device instead of piling up, and still make a sound.
  if (tag) { options.tag = tag; options.renotify = true; }
  event.waitUntil(self.registration.showNotification(shortText(data.title, 'AutoSourcarr', 120), options));
});

/* A tap: bring an open AutoSourcarr window to the front and tell it which page to show, else open a new one. */
self.addEventListener('notificationclick', event => {
  event.notification.close();
  const url = appPath(event.notification.data && event.notification.data.url);
  event.waitUntil((async () => {
    const windows = await self.clients.matchAll({type: 'window', includeUncontrolled: true});
    for (const client of windows) {
      let own = false;
      try { own = new URL(client.url).origin === self.location.origin; } catch (_) { own = false; }
      if (!own) continue;
      try { await client.focus(); } catch (_) { /* the browser may refuse focus; the page still gets the message */ }
      client.postMessage({type: 'autosourcarr-open', url});
      return;
    }
    await self.clients.openWindow(url);
  })());
});

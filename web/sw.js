// Squirrel service worker (module worker: register with { type: 'module' }).
//
// 1. POST /share-target: save the share to IndexedDB first (D11), then 303 to the note page (from=share: it closes after the save).
// 2. App shell (D44): one cache per app version. Navigations and static files come from the versioned cache, so a page
//    and its scripts are always of one version (BUG-6). With an unknown version (no hash), everything goes to the
//    network first, with the cached copy as the offline fallback. API calls never touch the cache.
//    The art (/art/<number>/) has its own cache, which stays through app updates (see lib/art-cache.js).
// 3. Updates (D44): a new version waits. The page decides when it activates (SKIP_WAITING, see lib/update.js).
// 4. Sync: post records in state pending-sync to /api/captures (see lib/sync.js).
//    A synced record is deleted locally. The list page shows it from the server from then on.
import { ART_NUMBER, artCacheName, artResponse, isStaleCache, keepArt } from './lib/art-cache.js';
import { buildCapture, STATE } from './lib/capture.js';
import { idbStore, putRecord } from './lib/db.js';
import { cacheNameFor, isVersioned, routeFor } from './lib/sw-rules.js';
import { SYNC_TAG, syncPending } from './lib/sync.js';
import { refreshTagCache } from './lib/tag-cache.js';

// The web host replaces the placeholder with a content hash of web/ (D44). Unreplaced = unknown version (see lib/sw-rules.js).
const VERSION = '__SQUIRREL_VERSION__';
const VERSIONED = isVersioned(VERSION);
const SHELL_CACHE = cacheNameFor(VERSION);
const SHELL_FILES = [
  '/',
  '/index.html',
  '/note.html',
  '/topics.html',
  '/ask.html',
  '/queue.html',
  '/settings.html',
  '/link.html',
  '/learning.html',
  '/learned.html',
  '/read.html',
  '/app.css',
  '/fonts/fraunces-600.woff2',
  '/fonts/fraunces-400-italic.woff2',
  '/squirrel.css',
  '/scene.css',
  '/research.css',
  '/learnings.css',
  '/read.css',
  '/list.js',
  '/note.js',
  '/topics.js',
  '/research.js',
  '/research-chat.js',
  '/ask.js',
  '/queue.js',
  '/settings.js',
  '/link.js',
  '/learning.js',
  '/learned.js',
  '/read.js',
  '/read-aloud.js',
  '/lib/access-request.js',
  '/lib/add-dialog.js',
  '/lib/after-save.js',
  '/lib/art-cache.js',
  '/lib/ask.js',
  '/lib/capture.js',
  '/lib/db.js',
  '/lib/draft.js',
  '/lib/found.js',
  '/lib/learning-row.js',
  '/lib/learnings.js',
  '/lib/list-api.js',
  '/lib/live.js',
  '/lib/logins.js', '/lib/signin.js', '/lib/app-panel.js',
  '/lib/motion.js',
  '/lib/onedrive.js',
  '/lib/overview.js',
  '/lib/overview-row.js',
  '/lib/page.js',
  '/lib/progress.js',
  '/lib/remove-item.js',
  '/lib/restart-dialog.js',
  '/lib/research.js',
  '/lib/row-rules.js',
  '/lib/scene.js',
  '/lib/settings.js',
  '/lib/speed-read.js',
  '/lib/read-aloud.js',
  '/lib/suggestions.js',
  '/lib/squirrel.js',
  '/lib/sw-rules.js',
  '/lib/sync.js',
  '/lib/tag-cache.js',
  '/lib/tag-editor.js',
  '/lib/tag-filter.js',
  '/lib/token-dialog.js',
  '/lib/tokens.js',
  '/lib/topics.js',
  '/lib/tags.js',
  '/lib/things.js',
  '/lib/things-view.js',
  '/lib/update.js',
  '/lib/update-steps.js',
  '/lib/users.js',
  '/lib/watch.js',
  '/manifest.webmanifest',
  '/icons/icon.svg',
  '/icons/icon-192.png',
  '/icons/icon-512.png',
  '/icons/icon-maskable-192.png',
  '/icons/icon-maskable-512.png',
  '/icons/icon-mono-192.png',
  '/icons/apple-touch-icon.png',
];
// A slow network must not hold up the app shell (for example the note page after a share). After this delay, the cached page.
const NAVIGATION_TIMEOUT_MS = 3000;

// Requests this worker never answers go straight to the network (Static Routing API, Chromium; other browsers skip it).
// So they never start an old worker while a new version takes over. Chromium stops the old worker before it activates
// the new one; a request in that moment starts the old worker again, and the activation then waits until it stops
// again (about 30 s). Page requests during the switch made path A late by that much (D44, update.host.mjs).
// /icons/ holds only the favicon, the home screen icon and the manifest icons.
const NETWORK_ROUTES = ['/api/*', '/.auth/*', '/health', '/icons/*'];

// The requests this worker answers from a cache must not reach it either (D53), also while it runs: a request that
// arrives while Chromium stops it starts it again (#842). The browser takes them from that cache itself; on a miss,
// from the network. Not the pages: a navigation starts the worker, so the rules of the fetch handler apply to them.
const CACHE_ROUTES = [
  // Only with a known version: with an unknown one the network comes first. search '': the cache has bare paths.
  ...(VERSIONED ? SHELL_FILES.filter((path) => path !== '/' && !path.endsWith('.html'))
    .map((pathname) => ({ urlPattern: { pathname, search: '' }, cacheName: SHELL_CACHE })) : []),
  { urlPattern: { pathname: `/art/${ART_NUMBER}/*`, search: '' }, cacheName: artCacheName(ART_NUMBER) },
];

function addStaticRoutes(event) {
  if (typeof event.addRoutes !== 'function' || typeof URLPattern !== 'function') return Promise.resolve();
  // Two calls: a browser that refuses one kind of route still gets the other.
  const add = (rules) => event.addRoutes(rules).catch((err) => console.warn('service worker: static routes not added', err));
  return Promise.all([
    add(NETWORK_ROUTES.map((pathname) => ({ condition: { urlPattern: new URLPattern({ pathname }) }, source: 'network' }))),
    add(CACHE_ROUTES.map(({ urlPattern, cacheName }) => ({
      condition: { urlPattern: new URLPattern(urlPattern) }, source: { cacheName },
    }))),
  ]);
}

// No skipWaiting here: pages loaded with the old version must not end up controlled by this one (D44).
// cache: 'reload' skips the HTTP cache, so the new cache never gets a stale copy of a file.
self.addEventListener('install', (event) => {
  event.waitUntil(Promise.all([
    addStaticRoutes(event),
    caches.open(SHELL_CACHE).then((cache) => cache.addAll(SHELL_FILES.map((path) => new Request(path, { cache: 'reload' })))),
  ]));
});

self.addEventListener('activate', (event) => {
  event.waitUntil((async () => {
    // The tag cache is in IndexedDB, not in Cache Storage, so only shell and art caches are here.
    for (const key of await caches.keys()) {
      if (isStaleCache(key, SHELL_CACHE)) await caches.delete(key);
    }
    // On an update, the pages of the old worker already moved to this one. Only the first install has
    // uncontrolled pages: take them, so the first page works offline at once.
    if ((await self.clients.matchAll({ type: 'window' })).length === 0) await self.clients.claim();
  })());
});

self.addEventListener('fetch', (event) => {
  const { request } = event;
  const url = new URL(request.url);
  const route = routeFor({
    method: request.method, pathname: url.pathname, sameOrigin: url.origin === self.location.origin, versioned: VERSIONED,
  });
  if (route === 'share') event.respondWith(handleShare(request));
  else if (route === 'art') {
    event.respondWith(artResponse({ path: url.pathname, request, cacheStorage: caches, fetchFn: fetch, keep: (write) => event.waitUntil(write) }));
  }
  else if (route === 'network-first') event.respondWith(networkFirst(request, url.pathname));
  else if (route === 'cache-first') event.respondWith(cacheFirst(request, url.pathname));
});

async function handleShare(request) {
  try {
    const form = await request.formData();
    const capture = buildCapture({ url: form.get('url'), title: form.get('title'), text: form.get('text') });
    const now = new Date().toISOString();
    await putRecord({ ...capture, state: STATE.pendingNote, updatedAt: now });
    return Response.redirect(new URL(`/note.html?id=${encodeURIComponent(capture.id)}&from=share`, self.location.origin).href, 303);
  } catch (err) {
    console.error('share-target: could not save the share', err);
    return Response.redirect(new URL('/index.html?share=lost', self.location.origin).href, 303);
  }
}

// Cache keys are paths: the query string is ignored, so /note.html?id=... uses the /note.html entry.
async function cacheFirst(request, key) {
  const cached = await caches.match(key, { cacheName: SHELL_CACHE });
  return cached ?? fetch(request).catch(() => offline());
}

// Only with an unknown version. The cached copy is the fallback when the network fails or is slow. Every fresh
// response also goes into the cache, so the offline fallback stays current.
async function networkFirst(request, key) {
  const network = fetch(request).then(async (res) => {
    if (res.ok && res.type === 'basic') await (await caches.open(SHELL_CACHE)).put(key, res.clone());
    return res;
  }).catch(() => null);
  const timeout = new Promise((resolve) => { setTimeout(resolve, NAVIGATION_TIMEOUT_MS, null); });
  return (await Promise.race([network, timeout]))
    ?? (await caches.match(key, { cacheName: SHELL_CACHE }))
    ?? (await network)
    ?? offline();
}

function offline() {
  return new Response('Offline', { status: 503, headers: { 'content-type': 'text/plain' } });
}

// One sync at a time. Pages, focus events and Background Sync can all ask at once.
let running = null;

// askRetry: register Background Sync when the run fails on the network. Not used inside the
// sync event itself, because there a rejected promise already makes the browser retry.
function syncAll({ askRetry }) {
  running ??= (async () => {
    try {
      const result = await syncPending({ store: idbStore, fetchFn: fetch });
      if (result.synced > 0) await refreshTagCache(fetch); // new tags become suggestions
      if (askRetry && result.retry && self.registration.sync) {
        await self.registration.sync.register(SYNC_TAG).catch(() => {});
      }
      await notifyPages({ type: 'sync-result', ...result });
      return result;
    } finally {
      running = null;
    }
  })();
  return running;
}

async function notifyPages(message) {
  const pages = await self.clients.matchAll({ type: 'window', includeUncontrolled: true });
  for (const page of pages) page.postMessage(message);
}

self.addEventListener('message', (event) => {
  if (event.data?.type === 'sync') event.waitUntil(syncAll({ askRetry: true }));
  if (event.data?.type === 'keep-art') event.waitUntil(keepArt(event.data.path, caches));
  // The page sends this when it is safe to switch to the new version (lib/update.js).
  if (event.data?.type === 'SKIP_WAITING') self.skipWaiting();
});

self.addEventListener('sync', (event) => {
  if (event.tag !== SYNC_TAG) return;
  event.waitUntil(syncAll({ askRetry: false }).then((result) => {
    // A rejected promise tells the browser to retry this sync later.
    if (result.retry) throw new Error('sync: network error or 5xx, retry later');
  }));
});

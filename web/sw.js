// Squirrel service worker (module worker: register with { type: 'module' }).
//
// 1. POST /share-target: save the share to IndexedDB first (D11), then 303 to the note page.
// 2. App shell: served from the cache, refreshed from the network in the background.
// 3. Sync: post records in state pending-sync to /api/captures (see lib/sync.js).
//    A synced record is deleted locally. The list page shows it from the server from then on.
import { buildCapture, STATE } from './lib/capture.js';
import { idbStore, putRecord } from './lib/db.js';
import { SYNC_TAG, syncPending } from './lib/sync.js';
import { refreshTagCache } from './lib/tag-cache.js';

const SHELL_CACHE = 'squirrel-shell-v2';
const SHELL_FILES = [
  '/',
  '/index.html',
  '/note.html',
  '/app.css',
  '/list.js',
  '/note.js',
  '/lib/capture.js',
  '/lib/db.js',
  '/lib/list-api.js',
  '/lib/page.js',
  '/lib/sync.js',
  '/lib/tag-cache.js',
  '/lib/tag-editor.js',
  '/lib/tags.js',
  '/manifest.webmanifest',
  '/icons/icon.svg',
  '/icons/icon-192.png',
  '/icons/icon-512.png',
  '/icons/icon-maskable-512.png',
];

self.addEventListener('install', (event) => {
  event.waitUntil(caches.open(SHELL_CACHE).then((cache) => cache.addAll(SHELL_FILES)).then(() => self.skipWaiting()));
});

self.addEventListener('activate', (event) => {
  event.waitUntil((async () => {
    for (const key of await caches.keys()) {
      if (key !== SHELL_CACHE) await caches.delete(key);
    }
    await self.clients.claim();
  })());
});

self.addEventListener('fetch', (event) => {
  const { request } = event;
  const url = new URL(request.url);
  if (url.origin !== self.location.origin) return;

  if (request.method === 'POST' && url.pathname === '/share-target') {
    event.respondWith(handleShare(request));
    return;
  }
  // API and login traffic always go to the network, never to the cache.
  if (request.method !== 'GET' || url.pathname.startsWith('/api/') || url.pathname.startsWith('/.auth/')) return;

  event.respondWith(fromShell(event, request, url));
});

async function handleShare(request) {
  try {
    const form = await request.formData();
    const capture = buildCapture({ url: form.get('url'), title: form.get('title'), text: form.get('text') });
    const now = new Date().toISOString();
    await putRecord({ ...capture, state: STATE.pendingNote, updatedAt: now });
    return Response.redirect(new URL(`/note.html?id=${encodeURIComponent(capture.id)}`, self.location.origin).href, 303);
  } catch (err) {
    console.error('share-target: could not save the share', err);
    return Response.redirect(new URL('/index.html?share=lost', self.location.origin).href, 303);
  }
}

// Stale-while-revalidate. The query string is ignored, so /note.html?id=... uses the /note.html entry.
async function fromShell(event, request, url) {
  const cache = await caches.open(SHELL_CACHE);
  const key = url.pathname;
  const cached = await cache.match(key);
  const network = fetch(request)
    .then((res) => {
      if (res.ok && res.type === 'basic') return cache.put(key, res.clone()).then(() => res);
      return res;
    })
    .catch(() => null);

  if (cached) {
    event.waitUntil(network);
    return cached;
  }
  return (await network) ?? new Response('Offline', { status: 503, headers: { 'content-type': 'text/plain' } });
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
});

self.addEventListener('sync', (event) => {
  if (event.tag !== SYNC_TAG) return;
  event.waitUntil(syncAll({ askRetry: false }).then((result) => {
    // A rejected promise tells the browser to retry this sync later.
    if (result.retry) throw new Error('sync: network error or 5xx, retry later');
  }));
});


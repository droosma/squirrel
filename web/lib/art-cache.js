// The art of the app: /art/<number>/... has a cache of its own, squirrel-art-<number>, so the pictures load once and
// stay through app updates. Cache first, filled on first use. The cache never looks for a newer file: a change of a
// picture needs a new folder number here and in web/art/.

export const ART_NUMBER = 1;

/** The folder number of an art path, else null. */
export function artNumberOf(pathname) {
  return /^\/art\/(\d+)\//.exec(pathname)?.[1] ?? null;
}

export function artCacheName(number) {
  return `squirrel-art-${number}`;
}

function isCurrentArtPath(path) {
  return artNumberOf(path) === String(ART_NUMBER) && !path.includes('?');
}

/**
 * For the page: asks the worker to cache a loaded picture that is missing. The page does not download it itself: that
 * would be a resource entry of the page, which would be reported again. Not during an update: the message would start
 * the old worker again (sw.js).
 */
export async function reportArt(url, { cacheStorage, serviceWorker }) {
  const { pathname, search } = new URL(url);
  const path = pathname + search;
  if (!isCurrentArtPath(path)) return;
  if (await cacheStorage.match(path, { cacheName: artCacheName(ART_NUMBER) }).catch(() => true)) return;
  const registration = await serviceWorker.getRegistration().catch(() => null);
  if (!registration || registration.installing || registration.waiting) return;
  registration.active?.postMessage({ type: 'keep-art', path });
}

export function keepLoadedArt({
  cacheStorage = globalThis.caches, serviceWorker = globalThis.navigator?.serviceWorker, Observer = globalThis.PerformanceObserver,
} = {}) {
  if (!cacheStorage || !serviceWorker || !Observer) return;
  new Observer((list) => {
    for (const entry of list.getEntries()) reportArt(entry.name, { cacheStorage, serviceWorker });
  }).observe({ type: 'resource', buffered: true });
}

/** For the worker: puts one reported picture into the art cache. Never rejects. */
export async function keepArt(path, cacheStorage) {
  if (typeof path !== 'string' || !isCurrentArtPath(path)) return;
  const cache = await cacheStorage.open(artCacheName(ART_NUMBER)).catch(() => null);
  if (!cache || await cache.match(path).catch(() => null)) return;
  await cache.add(path).catch(() => {});
}

/** The caches that activate deletes: all but the shell cache of this version and the art cache of this number. */
export function isStaleCache(key, shellCache) {
  return key !== shellCache && key !== artCacheName(ART_NUMBER);
}

/**
 * The response for one art path. Never rejects, so a failed picture never breaks a page.
 * keep: receives the promise of the cache write (event.waitUntil), so the response does not wait for it.
 */
export async function artResponse({ path, request, cacheStorage, fetchFn, keep }) {
  // A broken Cache Storage must not hide a picture that the network has.
  const cache = await cacheStorage.open(artCacheName(artNumberOf(path))).catch(() => null);
  const cached = await cache?.match(path).catch(() => undefined);
  if (cached) return cached;
  try {
    const response = await fetchFn(request);
    // Only a whole file: an error or a part (206) would stay in the cache for ever.
    if (cache && response.status === 200) keep(cache.put(path, response.clone()).catch(() => {}));
    return response;
  } catch {
    return new Response('Offline', { status: 503, headers: { 'content-type': 'text/plain' } });
  }
}

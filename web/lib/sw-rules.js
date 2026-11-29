// Pure rules for the service worker: cache name per app version and the fetch route per request (D44).
// sw.js holds `const VERSION = '__SQUIRREL_VERSION__'`. The web host replaces the placeholder with a
// content hash of the files it serves. A host that serves sw.js as a plain file (the SWA target, the E2E mock)
// leaves the placeholder: the version is then "dev" (unknown).

const VERSION_PATTERN = /^[0-9a-f]{12}$/;

/** True when the host put a content hash into sw.js. */
export function isVersioned(version) {
  return VERSION_PATTERN.test(version);
}

/** One cache per version: squirrel-<hash>, or squirrel-dev when the version is unknown. */
export function cacheNameFor(version) {
  return `squirrel-${isVersioned(version) ? version : 'dev'}`;
}

/**
 * The route for one request:
 * - 'share': POST /share-target (save to IndexedDB first, D11).
 * - 'pass': not handled by the worker (other origins, API, login, every other method).
 * - 'network-first': navigations. With an unknown version, also every static file, so an unversioned host never serves stale code.
 * - 'cache-first': static files from the versioned cache, network when not cached.
 */
export function routeFor({ method, pathname, mode, sameOrigin, versioned }) {
  if (!sameOrigin) return 'pass';
  if (method === 'POST' && pathname === '/share-target') return 'share';
  if (method !== 'GET' || pathname.startsWith('/api/') || pathname.startsWith('/.auth/')) return 'pass';
  if (mode === 'navigate' || !versioned) return 'network-first';
  return 'cache-first';
}

// Pure rules for the service worker: cache name per app version and the fetch route per request (D44).
// sw.js holds `const VERSION = '__SQUIRREL_VERSION__'`. The web host replaces the placeholder with a
// content hash of the files it serves. A host that serves sw.js as a plain file (the SWA target, the E2E mock)
// leaves the placeholder: the version is then "dev" (unknown).
import { artNumberOf } from './art-cache.js';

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
 * - 'pass': not handled by the worker (other origins, API, login, /health, /setup, every other method).
 * - 'art': GET /art/<number>/..., from the art cache of that number (lib/art-cache.js), in both version modes.
 * - 'network-first': with an unknown version, navigations and static files, so an unversioned host never serves stale code.
 * - 'cache-first': with a known version, navigations and static files from the versioned cache, network when not cached.
 *   The page and its scripts then always come from one version (BUG-6). A new version takes over only through the
 *   update flow (lib/update.js). Before the first install there is no worker, so the first load goes to the network.
 */
export function routeFor({ method, pathname, sameOrigin, versioned }) {
  if (!sameOrigin) return 'pass';
  if (method === 'POST' && pathname === '/share-target') return 'share';
  if (method !== 'GET' || pathname.startsWith('/api/') || pathname.startsWith('/.auth/') || pathname === '/health') return 'pass';
  if (pathname === '/setup' || pathname.startsWith('/setup/')) return 'pass'; // capture contract v16: never from a cache
  if (artNumberOf(pathname) !== null) return 'art';
  return versioned ? 'cache-first' : 'network-first';
}

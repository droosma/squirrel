// The GET /api/tags response, cached in IndexedDB so tag suggestions work offline (contract "Client notes").
import { getValue, putValue } from './db.js';
import { parseTagList } from './tags.js';

export const TAGS_ENDPOINT = '/api/tags';
const KEY = 'tags';

/** The last cached tag list (parsed). Empty when nothing is cached yet. */
export async function cachedTags() {
  try {
    return parseTagList((await getValue(KEY))?.body);
  } catch {
    return [];
  }
}

/**
 * Fetches GET /api/tags and stores the body. Returns the parsed list, or null when the
 * request fails (offline, 401, 403, 5xx). The old cache stays in that case.
 */
export async function refreshTagCache(fetchFn = fetch) {
  try {
    const res = await fetchFn(TAGS_ENDPOINT, { credentials: 'same-origin', redirect: 'manual' });
    if (!res.ok) return null;
    const body = await res.json();
    await putValue(KEY, { body, fetchedAt: new Date().toISOString() });
    return parseTagList(body);
  } catch {
    return null;
  }
}

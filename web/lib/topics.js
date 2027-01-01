// Topics (docs/capture-contract.md v7, v44 and v45): GET /api/topics, GET /api/topics/{id}, GET /api/topics/{id}/entities and .../{entityId}/items,
// POST /api/topics/digest.
// The PWA keeps no topic state of its own: everything comes from these routes.

/** The entity types shown as lists on a topic page, in this order. */
export const LIST_GROUPS = [['book', 'Books'], ['skill', 'Skills'], ['project', 'Repos and projects']];

const countOf = (entry) => entry.itemCount ?? entry.itemIds.length;

/** The entries of a list with the most links first, then by name. */
export const byLinks = (entries) => [...entries].sort((a, b) => countOf(b) - countOf(a) || a.name.localeCompare(b.name));

export const linkCount = countOf;

/** The site and the date of a link, in one line. A link without a web address says its `fallback` type. */
export function siteLine({ url, capturedAt }, fallback) {
  let site = fallback;
  if (/^https?:/i.test(url ?? '')) site = new URL(url).hostname.replace(/^www\./, '') || fallback;
  return [site, capturedAt && new Date(capturedAt).toLocaleDateString()].filter(Boolean).join(' · ');
}

/** True while a digest run is queued or running (the busy state of the button). */
export const isBusy = (run) => run?.status === 'requested' || run?.status === 'running';

/** False only when the server lists topics without `researchId`: it is older than research. An empty list says nothing. */
export const hasResearch = (topics) => topics.length === 0 || topics.some((topic) => 'researchId' in topic);

const rank = (topic) => (topic.researchId ? 0 : { active: 1, proposed: 2 }[topic.state] ?? 3);

/** Research first, then active topics, then suggestions, then the rest. The server order stays within each group. */
export const orderTopics = (topics) => [...topics].sort((a, b) => rank(a) - rank(b));

async function get(path, fetchFn) {
  try {
    const res = await fetchFn(path, { credentials: 'same-origin', redirect: 'manual' });
    return res.ok ? await res.json() : null;
  } catch {
    return null;
  }
}

/** { topics, digestRun }, or null on any error (also on a host without the route). */
export async function listTopics(fetchFn = fetch) {
  const body = await get('/api/topics', fetchFn);
  return Array.isArray(body?.topics) ? body : null;
}

/** The topic with its newest 50 items (contract v44). A server of an earlier release gives the whole topic. */
export function getTopicPart(id, { token = null } = {}, fetchFn = fetch) {
  const query = new URLSearchParams({ limit: '50', ...(token ? { continuationToken: token } : {}) });
  return get(`/api/topics/${encodeURIComponent(id)}?${query}`, fetchFn);
}

/** { entities, entityCount, continuationToken } of one type of a topic, or null (contract v44). */
export function getTopicEntities(id, type, token = null, fetchFn = fetch) {
  const query = new URLSearchParams({ type, limit: '200', ...(token ? { continuationToken: token } : {}) });
  return get(`/api/topics/${encodeURIComponent(id)}/entities?${query}`, fetchFn);
}

/**
 * { items, itemCount, continuationToken }: the links of one entry in a topic (contract v45). `{ unserved: true }` on a server without the
 * route, null on any other error.
 */
export async function getEntityItems(id, entityId, token = null, fetchFn = fetch) {
  const query = token ? `?${new URLSearchParams({ continuationToken: token })}` : '';
  try {
    const res = await fetchFn(`/api/topics/${encodeURIComponent(id)}/entities/${encodeURIComponent(entityId)}/items${query}`, { credentials: 'same-origin', redirect: 'manual' });
    if (res.status === 404) return { unserved: true };
    const body = res.ok ? await res.json() : null;
    return Array.isArray(body?.items) ? body : null;
  } catch {
    return null;
  }
}

/** POST /api/topics/digest. Returns { runId, status }, or null on any error. */
export async function requestDigest(fetchFn = fetch) {
  try {
    const res = await fetchFn('/api/topics/digest', { method: 'POST', credentials: 'same-origin', redirect: 'manual' });
    return res.status === 202 ? await res.json() : null;
  } catch {
    return null;
  }
}

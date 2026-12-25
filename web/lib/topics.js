// Topics (docs/capture-contract.md v7): GET /api/topics, GET /api/topics/{id}, POST /api/topics/digest.
// The PWA keeps no topic state of its own: everything comes from these routes.

/** The entity types shown as lists on a topic page, in this order. */
export const LIST_GROUPS = [['book', 'Books'], ['skill', 'Skills'], ['project', 'Repos and projects']];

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

/** The topic detail, or null. */
export const getTopic = (id, fetchFn = fetch) => get(`/api/topics/${encodeURIComponent(id)}`, fetchFn);

/** POST /api/topics/digest. Returns { runId, status }, or null on any error. */
export async function requestDigest(fetchFn = fetch) {
  try {
    const res = await fetchFn('/api/topics/digest', { method: 'POST', credentials: 'same-origin', redirect: 'manual' });
    return res.status === 202 ? await res.json() : null;
  } catch {
    return null;
  }
}

/** Item id -> [{ id, name }] of the topics that hold it, from topic details. */
export function topicsByItem(details) {
  const map = new Map();
  for (const topic of details.filter(Boolean)) {
    for (const item of topic.items ?? []) map.set(item.id, [...(map.get(item.id) ?? []), { id: topic.id, name: topic.name }]);
  }
  return map;
}

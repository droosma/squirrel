// Ask view (docs/capture-contract.md v9 "GET /api/recall"): the request and the DOM of the ranked evidence.
// Every value from the API is a text node or textContent (D21): an excerpt with markup shows as text.

/** The page that shows one item (list.js). */
export const itemHref = (id) => `/index.html?item=${encodeURIComponent(id)}`;

/** GET /api/recall. Returns { result }, or { error: { status, message } } with status 0 when the network fails. */
export async function recall(q, { limit = 20, fetchImpl = fetch } = {}) {
  let res;
  try {
    res = await fetchImpl(`/api/recall?${new URLSearchParams({ q, limit })}`, { credentials: 'same-origin', redirect: 'manual' });
  } catch {
    return { error: { status: 0, message: 'You are offline. Search needs the network.' } };
  }
  const status = res.type === 'opaqueredirect' ? 401 : res.status;
  const body = await res.json?.().catch(() => null);
  if (res.ok && Array.isArray(body?.items)) return { result: body };
  const message = status === 400 && body?.message ? body.message
    : status === 401 || status === 403 ? 'Log in with an allowed account first.'
      : status === 404 ? 'This server has no search.'
        : `The search failed (HTTP ${status}). Try again later.`;
  return { error: { status, message } };
}

/** Splits an excerpt at its highlight marks (<b>…</b>) into [{ text, hit }]. Any other markup stays in the text. */
export function splitHighlight(excerpt) {
  // split() with a capture group puts the marked parts at the odd indexes.
  return String(excerpt ?? '').split(/<b>([\s\S]*?)<\/b>/)
    .map((text, i) => ({ text, hit: i % 2 === 1 }))
    .filter((part) => part.text !== '');
}

const el = (tag, className, value) => {
  const node = document.createElement(tag);
  if (className) node.className = className;
  if (value !== undefined) node.textContent = value;
  return node;
};

const anchor = (label, href) => {
  const a = el('a', '', label);
  a.href = href;
  return a;
};

function row(heading, ...rest) {
  const li = el('li', 'item');
  const h3 = el('h3');
  h3.append(heading);
  li.append(h3, ...rest);
  return li;
}

function itemRow(item) {
  const meta = el('p', 'meta');
  meta.append(el('span', 'badge', item.sourceType));
  const when = Date.parse(item.capturedAt);
  if (!Number.isNaN(when)) meta.append(el('time', '', new Date(when).toLocaleDateString()));
  if (item.archived) meta.append(el('span', 'badge archived', 'archived'));
  const excerpt = el('p', 'excerpt');
  excerpt.append(...splitHighlight(item.excerpt).map(({ text, hit }) => (hit ? el('mark', '', text) : document.createTextNode(text))));
  return row(anchor(item.title || 'Untitled', itemHref(item.id)), meta, excerpt);
}

// A claim has no name of its own: the whole text is the link to its source item.
const claimRow = (claim) => row(anchor(claim.text, itemHref(claim.itemId)));

function entityRow(entity, titles) {
  const items = el('p', 'meta', 'Items: ');
  entity.itemIds.forEach((id, i) => items.append(anchor(titles.get(id) || `item ${i + 1}`, itemHref(id))));
  return row(entity.name, el('p', 'meta', entity.type), items);
}

const topicRow = (topic) => row(
  anchor(topic.name, `/topics.html?id=${encodeURIComponent(topic.id)}`),
  el('p', 'meta', `${topic.itemCount} ${topic.itemCount === 1 ? 'item' : 'items'}`),
);

/** Replaces the content of `root` with the four groups, or with one "Nothing found" when all are empty. */
export function renderEvidence(root, result) {
  const titles = new Map((result.items ?? []).map((item) => [item.id, item.title]));
  const groups = [
    ['Items', result.items ?? [], itemRow],
    ['Claims', result.claims ?? [], claimRow],
    ['People and things', result.entities ?? [], (entity) => entityRow(entity, titles)],
    ['Topics', result.topics ?? [], topicRow],
  ];
  if (groups.every(([, hits]) => hits.length === 0)) {
    root.replaceChildren(el('p', 'status', 'Nothing found'));
    return;
  }
  root.replaceChildren(...groups.map(([label, hits, toRow]) => {
    const section = el('section', 'group');
    const list = el('ul', 'items');
    list.append(...hits.map(toRow));
    section.append(el('h2', '', label), hits.length === 0 ? el('p', 'status', 'No matches.') : list);
    return section;
  }));
}

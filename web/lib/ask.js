// Ask view (docs/capture-contract.md v9 "GET /api/recall", v11 asks): the requests and the DOM of the evidence, the answer
// and the recent asks. Every value from the API is a text node or textContent (D21): markup shows as text.

import { squirrelArt } from './squirrel.js';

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

/** The stop words of the ask job (docs/pipeline-contract.md "Recall query"). */
export const STOP_WORDS = new Set((
  'a about am an and any are as at be been but by can could did do does for from had has have how i if in into is it its '
  + 'know me my no not of on or our s saved should so some t tell than that the their them then there these they this '
  + 'those to was we were what when where which who why will with would you your aan al als bij dan dat de deze die dit '
  + 'doen door een en er had hadden heb hebben hebt heeft het hij hoe ik in is je jij kan kun kunnen maar me meer met mij '
  + 'mijn na naar niet nog nu of om omdat ons onze ook op over te tot uit van veel voor waar waarom wanneer was wat we '
  + 'welke wel werd wie wij wil worden wordt zal ze zich zij zijn zo zou '
).split(' ').filter(Boolean));

const MAX_QUERY = 200;

/**
 * The recall query of a question, by the rule of the ask job: its words (letters and digits), lowercase, without
 * duplicates and stop words, joined with " or ", whole words in question order while the query fits the recall limit.
 * Recall needs every term, so a plain question as `q` often finds nothing.
 */
export function searchText(question) {
  let query = '';
  const words = new Set((question.match(/[\p{L}\p{Nd}]+/gu) ?? []).map((word) => word.toLowerCase()));
  for (const word of words) {
    if (STOP_WORDS.has(word)) continue;
    const next = query ? `${query} or ${word}` : word;
    if (next.length > MAX_QUERY) break;
    query = next;
  }
  return query;
}

/** The evidence for a question: { result } or { error } as recall(). A question without a search word finds nothing. */
export async function recallQuestion(question, options) {
  const query = searchText(question);
  return query ? recall(query, options) : { result: { items: [], claims: [], entities: [], topics: [] } };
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
  return row(anchor(item.title || 'Untitled', itemHref(item.id)), meta, excerptLine(item));
}

// The excerpt with its highlights (contract v12) as <mark>: only text nodes, never HTML. A range that does not fit is left out.
function excerptLine({ excerpt, highlights }) {
  const text = excerpt ?? '';
  const p = el('p', 'excerpt');
  let done = 0;
  for (const { start, end } of highlights ?? []) {
    if (!(start >= done && end > start && end <= text.length)) continue;
    p.append(text.slice(done, start), el('mark', '', text.slice(start, end)));
    done = end;
  }
  p.append(text.slice(done));
  return p;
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

export const POLL_MS = 3000;

export const isFinalAsk = (ask) => ask.status === 'answered' || ask.status === 'failed';

// One ask request. Throws an Error with the HTTP `status` (0 when the network fails).
async function askRequest(url, fetchImpl, init) {
  const fail = (status, message) => Object.assign(new Error(message), { status });
  let res;
  try {
    res = await fetchImpl(url, { credentials: 'same-origin', redirect: 'manual', ...init });
  } catch {
    throw fail(0, 'You are offline. Asking needs the network.');
  }
  const status = res.type === 'opaqueredirect' ? 401 : res.status;
  const body = await res.json?.().catch(() => null);
  if (res.ok && body) return body;
  throw fail(status, status === 401 || status === 403 ? 'Log in with an allowed account first.'
    : body?.message || `The request failed (HTTP ${status}). Try again later.`);
}

const askUrl = (id) => `/api/asks/${encodeURIComponent(id)}`;

/** POST /api/asks: returns the new pending ask. */
export async function startAsk(question, { fetchImpl = fetch } = {}) {
  return askRequest('/api/asks', fetchImpl, { method: 'POST', headers: { 'content-type': 'application/json' }, body: JSON.stringify({ question }) });
}

/** GET /api/asks/{id}. */
export const getAsk = async (id, { fetchImpl = fetch } = {}) => askRequest(askUrl(id), fetchImpl);

/** GET /api/asks: the newest page of the caller's asks. */
export const listAsks = async ({ fetchImpl = fetch } = {}) => (await askRequest('/api/asks', fetchImpl)).items ?? [];

/** POST /api/asks/{id}/rerun: returns a new pending ask with the same question. */
export const rerunAsk = async (id, { fetchImpl = fetch } = {}) => askRequest(`${askUrl(id)}/rerun`, fetchImpl, { method: 'POST' });

/** Splits an answer at its markers: [n] cites citations[n - 1]. A marker without a citation stays text. */
export function linkCitations(answer, citations) {
  const parts = [];
  // The capture group puts the marker numbers at the odd places.
  String(answer ?? '').split(/\[(\d+)\]/).forEach((piece, i) => {
    const itemId = i % 2 ? citations?.[Number(piece) - 1] : undefined;
    const value = i % 2 ? `[${piece}]` : piece;
    if (itemId) parts.push({ text: value, itemId });
    else if (parts.length && !parts.at(-1).itemId) parts.at(-1).text += value;
    else if (value) parts.push({ text: value });
  });
  return parts;
}

const STATUS_TEXT = { pending: 'Writing an answer…', answering: 'Writing an answer…', 'waiting-quota': 'Waiting for quota' };

const statusText = (ask) => (ask.status === 'failed' ? `Could not answer: ${ask.error ?? 'unknown error'}` : STATUS_TEXT[ask.status] ?? ask.status);

const WAITING = 'run-art'; // the class of the digging squirrel and its words

/** Replaces the content of `root` with the status of the ask, or with its answer and citation links. */
export function renderAnswer(root, ask) {
  if (ask.status === 'pending' || ask.status === 'answering') {
    // Each new version of a waiting ask comes here. A new picture would start the animation again.
    if (root.children[0]?.className === WAITING) return;
    const row = el('div', WAITING);
    row.append(squirrelArt(document, 'burying', 88), el('p', 'status', statusText(ask)));
    root.replaceChildren(row);
    return;
  }
  if (ask.status !== 'answered') {
    root.replaceChildren(el('p', 'status', statusText(ask)));
    return;
  }
  const answer = el('p', 'answer-text');
  answer.append(...linkCitations(ask.answer, ask.citations).map((part) => (part.itemId ? anchor(part.text, itemHref(part.itemId)) : part.text)));
  root.replaceChildren(answer);
}

/** Fills `list` with one row per ask: a link that reopens it, its status and its date. */
export function renderRecentAsks(list, asks) {
  list.replaceChildren(...asks.map((ask) => {
    const meta = el('p', 'meta');
    meta.append(el('span', 'badge', ask.status));
    const when = Date.parse(ask.createdAt);
    if (!Number.isNaN(when)) meta.append(el('time', '', new Date(when).toLocaleString()));
    return row(anchor(ask.question, `/ask.html?ask=${encodeURIComponent(ask.id)}`), meta);
  }));
}

/**
 * Follows the ask on screen until it is final. The live `ask` message triggers a read; while the socket is down,
 * it reads every POLL_MS. A status change before follow() had no listener, so follow() reads once. `onAsk` gets every new version, `onError` an error that ends the following (401, 403, 404).
 */
export function followAsks({ onAsk, onError, read = getAsk, hidden = () => false }) {
  let ask = null;
  let live = false;
  let timer = null;

  const schedule = (retry = false) => {
    clearTimeout(timer);
    if (ask && !isFinalAsk(ask) && (retry || !live)) timer = setTimeout(poll, POLL_MS);
  };

  async function refresh() {
    if (!ask || isFinalAsk(ask)) return;
    const { id } = ask;
    try {
      const next = await read(id);
      // A late answer of an older read must not replace the final ask or another ask.
      if (ask?.id !== id || isFinalAsk(ask)) return;
      ask = next;
      onAsk(next);
      schedule();
    } catch (error) {
      if (ask?.id !== id) return;
      if ([401, 403, 404].includes(error.status)) {
        ask = null;
        clearTimeout(timer);
        onError(error);
      } else schedule(true);
    }
  }

  function poll() {
    if (hidden()) schedule(true);
    else refresh();
  }

  return {
    follow(next) {
      ask = next;
      schedule();
      if (live) refresh();
    },
    stop() { ask = null; clearTimeout(timer); },
    notify({ id }) { if (ask?.id === id) refresh(); },
    /** A socket that (re)opens may have missed messages, so it reads the ask once. */
    setLive(open) {
      live = open;
      schedule();
      if (open) refresh();
    },
  };
}

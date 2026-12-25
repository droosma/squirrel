// Research (docs/capture-contract.md v18): the requests, the words and the rules of the research page. No DOM access.
import { linkCitations } from './ask.js';

export const MAX_QUESTION = 500;

const STATE_WORDS = {
  pending: 'Working on it',
  running: 'Working on it',
  'waiting-quota': 'Waiting for your Claude limit',
  failed: 'Stopped with an error',
  ready: 'Answer ready',
};

/** The words for the status of a research. An unknown value shows as it is. */
export const stateWords = (status) => STATE_WORDS[status] ?? status;

/** The text that says why the server would refuse this question, else null. The rules are those of the server. */
export function questionProblem(value) {
  const question = value.replaceAll('\0', '').trim();
  if (!question) return 'Write your question first.';
  return question.length > MAX_QUESTION ? `Keep the question to ${MAX_QUESTION} characters.` : null;
}

const REASONS = {
  'invalid-question': `Write a question of 1 to ${MAX_QUESTION} characters.`,
  'research-exists': 'This topic already has research.',
  'too-many-research': 'You have 10 research topics that are running. Stop one first.',
};
const FAILED = 'Could not start the research. Try again.';

async function reason(res, notFound) {
  if (res.status === 401 || res.status === 403) return 'You are not signed in. Sign in and try again.';
  if (res.status === 404) return notFound;
  const body = await res.json().catch(() => null);
  return REASONS[body?.error] ?? null;
}

/** POST /api/research. Returns { research }, or { error } with a text for the user. */
export async function startResearch({ question, topicId }, fetchFn = fetch) {
  try {
    const res = await fetchFn('/api/research', {
      method: 'POST', credentials: 'same-origin', redirect: 'manual',
      headers: { 'content-type': 'application/json' },
      body: JSON.stringify(topicId ? { question, topicId } : { question }),
    });
    return res.status === 202 ? { research: await res.json() } : { error: (await reason(res, topicId ? 'That topic is not there any more.' : 'This server cannot do research yet.')) ?? FAILED };
  } catch {
    return { error: FAILED };
  }
}

/** The research, or null on any error. */
export async function getResearch(id, fetchFn = fetch) {
  try {
    const res = await fetchFn(`/api/research/${encodeURIComponent(id)}`, { credentials: 'same-origin', redirect: 'manual' });
    return res.ok ? await res.json() : null;
  } catch {
    return null;
  }
}

const CHANGE_FAILED = 'Could not change the research. Try again.';

/** PATCH /api/research/{id}. Returns { research }, or { error } with a text for the user. */
export async function changeResearch(id, change, fetchFn = fetch) {
  try {
    const res = await fetchFn(`/api/research/${encodeURIComponent(id)}`, {
      method: 'PATCH', credentials: 'same-origin', redirect: 'manual',
      headers: { 'content-type': 'application/json' },
      body: JSON.stringify(change),
    });
    return res.status === 200 ? { research: await res.json() } : { error: (await reason(res, 'This research is not there any more.')) ?? CHANGE_FAILED };
  } catch {
    return { error: CHANGE_FAILED };
  }
}

/** GET /api/research/{id}. Throws an Error with the HTTP `status` (0 when the network fails). */
export async function readResearch(id, fetchFn = fetch) {
  const fail = (status) => Object.assign(new Error('Could not load the research.'), { status });
  let res;
  try {
    res = await fetchFn(`/api/research/${encodeURIComponent(id)}`, { credentials: 'same-origin', redirect: 'manual' });
  } catch {
    throw fail(0);
  }
  const status = res.type === 'opaqueredirect' ? 401 : res.status;
  const body = res.ok ? await res.json().catch(() => null) : null;
  if (!body) throw fail(status);
  return body;
}

export const isBusyResearch = (research) => !research.stopped && ['pending', 'running', 'waiting-quota'].includes(research.status);

/** The state line. While a run is busy, and after a failed run, it says that the answer is the old one. */
export function stateLine(research) {
  if (research.stopped) return 'Stopped. The answer is not renewed.';
  let line = stateWords(research.status);
  if (research.status === 'failed' && research.error) line += `: ${research.error}`;
  if (!research.answer && research.status === 'ready') return 'Up to date';
  if (research.answer && research.status !== 'ready') line += `${/[.!?…]$/.test(line) ? '' : '.'} This is the last answer.`;
  return line;
}

export const NO_SOURCES = 'Nothing saved about this yet. Links that you save from now on are used.';

const NO_SOURCES_STOPPED = 'Nothing saved about this yet.';
const NO_ANSWER = 'No answer yet.';

/** The text in the place of the answer when there is none. */
export function missingAnswer(research) {
  if (isBusyResearch(research)) return research.status === 'waiting-quota' ? NO_ANSWER : 'No answer yet. Squirrel is reading your links.';
  if (research.sources.length === 0) return research.stopped ? NO_SOURCES_STOPPED : NO_SOURCES;
  return research.status === 'ready' ? 'Your saved links do not hold an answer yet.' : NO_ANSWER;
}

const KINDS = { agree: 'Two sources agree', 'one-source': 'One source', disagree: 'Your sources disagree' };

/** The kind of a finding in words. A finding from the chat says so, whatever its sources say. */
export const kindWords = ({ kind, origin }) => (origin === 'chat' ? 'Kept from the chat' : KINDS[kind] ?? kind);

/** The cited ids that `sources` does not hold, in the order in which the page cites them. */
export function unlistedCitations(research) {
  const listed = new Set(research.sources.map((source) => source.id));
  const cited = [research, ...research.findings].flatMap((part) => part.citations);
  return [...new Set(cited)].filter((id) => !listed.has(id));
}

/**
 * One number per source of the page: the listed sources first, then each other cited item. `extras` maps an unlisted id
 * to its source, or to null for a deleted item. An unlisted id without an entry could not be read: it has no title.
 */
export function numberSources(research, extras = new Map()) {
  const numbers = new Map(research.sources.map((source, i) => [source.id, { n: i + 1, source }]));
  for (const id of unlistedCitations(research)) {
    numbers.set(id, { n: numbers.size + 1, source: extras.has(id) ? extras.get(id) : { id } });
  }
  return numbers;
}

/**
 * A text with its markers as parts: { text } or { id }. The marker [n] cites citations[n - 1]. A citation without a marker
 * comes at the end, so that each source of a statement can be opened.
 */
export function citedParts(text, citations) {
  const parts = linkCitations(text, citations).map((part) => (part.itemId ? { id: part.itemId } : { text: part.text }));
  for (const id of citations) if (!parts.some((part) => part.id === id)) parts.push({ text: ' ' }, { id });
  return parts;
}

/** The source of an item that `sources` does not list: null when the item is deleted, undefined when it cannot be read. */
export async function readSource(id, fetchFn = fetch) {
  try {
    const res = await fetchFn(`/api/captures/${encodeURIComponent(id)}`, { credentials: 'same-origin', redirect: 'manual' });
    if (res.status === 404) return null;
    if (!res.ok) return undefined;
    const item = await res.json();
    return { id, title: item.displayTitle || item.title || item.url, url: item.url, sourceType: item.sourceType, capturedAt: item.capturedAt, summary: item.summary };
  } catch {
    return undefined;
  }
}

export const POLL_MS = 3000;
export const IDLE_POLL_MS = 30000;

/**
 * Follows the research on screen. The live `research` message triggers a read; while the socket is down, it reads every
 * POLL_MS during a run and every IDLE_POLL_MS else (a new link starts a new run). `onResearch` gets every new version,
 * `onError` an error that ends the following (401, 403, 404), `onRetry` a failed read while there is no research yet.
 */
export function followResearch({ id, onResearch, onError, onRetry = () => {}, read = readResearch, hidden = () => false }) {
  let research = null;
  let live = false;
  let done = false;
  let timer = null;
  let reads = 0; // only the newest read counts

  const schedule = (retry = false) => {
    clearTimeout(timer);
    if (done || research?.stopped || (live && !retry)) return;
    timer = setTimeout(poll, !research || isBusyResearch(research) ? POLL_MS : IDLE_POLL_MS);
  };

  async function refresh() {
    const current = ++reads;
    try {
      const next = await read(id);
      if (current !== reads || done) return;
      set(next);
    } catch (error) {
      if (current !== reads || done) return;
      if ([401, 403, 404].includes(error.status)) {
        stop();
        onError(error);
      } else {
        if (!research) onRetry(error);
        schedule(true);
      }
    }
  }

  function poll() {
    if (hidden()) schedule(true);
    else refresh();
  }

  function set(next) {
    reads++;
    research = next;
    onResearch(next);
    schedule();
  }

  function stop() {
    done = true;
    clearTimeout(timer);
  }

  return {
    refresh,
    set,
    stop,
    notify(message) { if (message.id === id) refresh(); },
    /** A socket that (re)opens may have missed messages, so it reads once. Each failed retry reports closed again, which keeps the running timer. */
    setLive(open) {
      const changed = live !== open;
      live = open;
      if (changed) schedule();
      if (open) refresh();
    },
  };
}

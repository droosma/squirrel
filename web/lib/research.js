// Research (docs/capture-contract.md v18): the requests, the words and the rules of the research page. No DOM access.
import { isFinalAsk, linkCitations } from './ask.js';

export const MAX_QUESTION = 500;
/** A chat turn reads at most this many items of the topic (pipeline contract "Evidence"). */
export const MAX_TOPIC_SOURCES = 30;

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
  'research-stopped': 'This research is stopped. It takes no new questions.',
  'too-many-questions': 'The open list is full.',
  'nothing-to-keep': 'There is nothing to keep in this answer.',
  'web-off': 'The search on the web is off.',
  'too-many-looks': () => lookAgainWords(),
  'week-full': (body) => weekFullWords(body.lookAgainAt),
  'already-decided': 'This source was already kept or skipped.',
};
const FAILED = 'Could not start the research. Try again.';

async function reason(res, notFound) {
  if (res.status === 401 || res.status === 403) return 'You are not signed in. Sign in and try again.';
  if (res.status === 404) return notFound;
  const body = await res.json().catch(() => null);
  const words = REASONS[body?.error];
  return (typeof words === 'function' ? words(body) : words) ?? null;
}

/** The limit of "Look" counts per day in UTC, so the text names the local time of the next UTC midnight. */
export function lookAgainWords(now = new Date()) {
  const again = new Date(Date.UTC(now.getUTCFullYear(), now.getUTCMonth(), now.getUTCDate() + 1));
  const day = again.toDateString() === now.toDateString() ? 'today' : 'tomorrow';
  return `You used “Look” 10 times today. It works again ${day} at ${again.toLocaleTimeString('en', { hour: '2-digit', minute: '2-digit' })}.`;
}

/** A research gets 5 new sources in 7 days, so the text names the local day and time at which one of them is old enough. */
export function weekFullWords(lookAgainAt) {
  const again = new Date(lookAgainAt);
  const day = again.toLocaleDateString('en', { weekday: 'long', day: 'numeric', month: 'long' });
  return `This research got 5 new sources in the last 7 days. “Look” works again on ${day} at ${again.toLocaleTimeString('en', { hour: '2-digit', minute: '2-digit' })}.`;
}

/** POST /api/research. Returns { research }, or { error } with a text for the user. */
export async function startResearch({ question, topicId, web }, fetchFn = fetch) {
  try {
    const res = await fetchFn('/api/research', {
      method: 'POST', credentials: 'same-origin', redirect: 'manual',
      headers: { 'content-type': 'application/json' },
      body: JSON.stringify({ question, ...(topicId ? { topicId } : {}), ...(typeof web === 'boolean' ? { web } : {}) }),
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

/** False only when the server sends research without `web`: it is older than the search for new sources. No research says nothing. */
export const hasWeb = (researches) => {
  const known = researches.filter(Boolean);
  return known.length === 0 || known.some((research) => 'web' in research);
};

/** The day of the next weekly look. A time in the past runs at the next check of the worker, so it says "today". */
export function lookDay(nextLookAt, now = new Date()) {
  const day = new Date(nextLookAt);
  return day <= now || day.toDateString() === now.toDateString() ? 'today' : `on ${day.toLocaleDateString('en', { weekday: 'long' })}`;
}

const RENEWABLE = ['ready', 'pending', 'running'];

/**
 * The state line. While a run is busy, and after a failed run, it says that the answer is the old one. `renewing` is
 * true after "Keep" until a run has renewed the answer.
 */
export function stateLine(research, { renewing = false, now = new Date() } = {}) {
  if (research.stopped) return 'Stopped. The answer is not renewed.';
  if (renewing && RENEWABLE.includes(research.status)) return `Renewing the answer with the new link${research.answer ? '. This is the last answer.' : ''}`;
  const next = research.status === 'ready' && research.web && research.nextLookAt ? ` · Looks for more ${lookDay(research.nextLookAt, now)}` : '';
  let line = stateWords(research.status);
  if (research.status === 'failed' && research.error) line += `: ${research.error}`;
  if (!research.answer && research.status === 'ready') return `Up to date${next}`;
  if (research.answer && research.status !== 'ready') line += `${/[.!?…]$/.test(line) ? '' : '.'} This is the last answer.`;
  return `${line}${next}`;
}

const PLACES = { hackernews: 'Hacker News', github: 'GitHub', arxiv: 'arXiv' };

/** The name of the place of a suggestion. An unknown value shows as it is. */
export const placeName = (place) => PLACES[place] ?? place;

export const WEB_NOTE = 'Search words go to Hacker News, GitHub and arXiv. You decide what counts.';

const declineKey = (id) => `squirrel.web-declined.${id}`;

/** The API does not tell "never asked" from "switched off", so this device remembers a no and does not ask again. */
export function webDeclined(id, storage = globalThis.localStorage) {
  return storage.getItem(declineKey(id)) !== null;
}

export function declineWeb(id, declined, storage = globalThis.localStorage) {
  if (declined) storage.setItem(declineKey(id), '1');
  else storage.removeItem(declineKey(id));
}

const READ_STATUS = { captured: 'Waiting to be read', processing: 'Being read', summarised: 'Read', processed: 'Read', failed: 'Could not be read', blocked: 'Could not be read', 'blocked-auth': 'Could not be read', 'needs-extractor': 'Could not be read' };

export const itemStatusWords = (status) => READ_STATUS[status] ?? status;
/** No run follows for an item that cannot be read. */
export const unreadable = (status) => READ_STATUS[status] === 'Could not be read';
export const isRead = (status) => READ_STATUS[status] === 'Read';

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

/** The colour of the marker of a finding, next to its words: green, or the second colour for sources that disagree. */
export const kindTone = ({ kind, origin }) => (origin !== 'chat' && kind === 'disagree' ? 'tone-info' : 'tone-ok');

/** The line under the answer. It names the day of the last change: today, yesterday or the date. */
export function updatedWords(updatedAt, sourceCount, now = new Date()) {
  const day = new Date(updatedAt);
  const yesterday = new Date(now);
  yesterday.setDate(yesterday.getDate() - 1);
  const same = (other) => day.toDateString() === other.toDateString();
  const words = same(now) ? 'today' : same(yesterday) ? 'yesterday' : day.toLocaleDateString();
  return `Updated ${words}, from ${sourceCount} ${sourceCount === 1 ? 'source' : 'sources'}`;
}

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
    return { id, title: item.displayTitle || item.title || item.url, url: item.url, sourceType: item.sourceType, capturedAt: item.capturedAt, summary: item.summary, status: item.status };
  } catch {
    return undefined;
  }
}

export const POLL_MS = 3000;
export const IDLE_POLL_MS = 30000;

/**
 * Follows the research on screen. The live `research` message triggers a read; while the socket is down, it reads every
 * POLL_MS during a run and every IDLE_POLL_MS else (a new link starts a new run). While `pending` is true, it reads every
 * POLL_MS also with a socket: no `research` message follows a link that cannot be read. `onResearch` gets every new version,
 * `onError` an error that ends the following (401, 403, 404), `onRetry` a failed read while there is no research yet.
 */
export function followResearch({ id, onResearch, onError, onRetry = () => {}, read = readResearch, hidden = () => false, pending = () => false }) {
  let research = null;
  let live = false;
  let done = false;
  let timer = null;
  let reads = 0; // only the newest read counts

  const schedule = (retry = false) => {
    clearTimeout(timer);
    const awaited = pending();
    if (done || (!awaited && (research?.stopped || (live && !retry)))) return;
    const waits = awaited || !research || isBusyResearch(research) || research.questions?.some((open) => open.state === 'looking');
    timer = setTimeout(poll, waits ? POLL_MS : IDLE_POLL_MS);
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

const GONE = 'This research is not there any more.';
export const SEND_FAILED = 'Could not send your question. Try again.';

/** A POST below /api/research/{id}. Returns { body }, or { error } with a text for the user. */
async function postResearch(path, body, expected, failed, fetchFn, notFound = GONE) {
  try {
    const res = await fetchFn(`/api/research/${path}`, {
      method: 'POST', credentials: 'same-origin', redirect: 'manual',
      ...(body ? { headers: { 'content-type': 'application/json' }, body: JSON.stringify(body) } : {}),
    });
    if (res.status === expected) return { body: expected === 204 ? null : await res.json() };
    return { error: (await reason(res, notFound)) ?? failed };
  } catch {
    return { error: failed };
  }
}

/** POST /api/research/{id}/messages: { body: the pending message } or { error }. */
export const sendMessage = (id, question, fetchFn = fetch) =>
  postResearch(`${encodeURIComponent(id)}/messages`, { question }, 202, SEND_FAILED, fetchFn);

/** POST .../messages/{mid}/keep: { body: the finding } or { error }. */
export const keepAnswer = (id, messageId, fetchFn = fetch) =>
  postResearch(`${encodeURIComponent(id)}/messages/${encodeURIComponent(messageId)}/keep`, null, 200, 'Could not keep the answer. Try again.', fetchFn);

/** POST /api/research/{id}/questions: { body: the open question } or { error }. */
export const addOpenQuestion = (id, text, fetchFn = fetch) =>
  postResearch(`${encodeURIComponent(id)}/questions`, { text }, 201, 'Could not add the question to the open list. Try again.', fetchFn);

/** POST .../suggestions/{sid}/keep: { body: { itemId } } or { error }. */
export const keepSource = (id, suggestionId, fetchFn = fetch) =>
  postResearch(`${encodeURIComponent(id)}/suggestions/${encodeURIComponent(suggestionId)}/keep`, null, 200, 'Could not keep it. Try again.', fetchFn, 'It is not there any more.');

/** POST .../suggestions/{sid}/skip: { body: null } or { error }. */
export const skipSource = (id, suggestionId, fetchFn = fetch) =>
  postResearch(`${encodeURIComponent(id)}/suggestions/${encodeURIComponent(suggestionId)}/skip`, null, 204, 'Could not skip it. Try again.', fetchFn, 'It is not there any more.');

/** POST .../questions/{qid}/look: { body: the open question } or { error }. */
export const lookForSources = (id, questionId, fetchFn = fetch) =>
  postResearch(`${encodeURIComponent(id)}/questions/${encodeURIComponent(questionId)}/look`, null, 202, 'Could not look. Try again.', fetchFn, 'That question is not there any more.');

/** GET /api/research/{id}/messages. Throws an Error with the HTTP `status` (0 when the network fails). */
export async function readMessages(id, fetchFn = fetch) {
  const fail = (status) => Object.assign(new Error('Could not load the conversation.'), { status });
  let res;
  try {
    res = await fetchFn(`/api/research/${encodeURIComponent(id)}/messages`, { credentials: 'same-origin', redirect: 'manual' });
  } catch {
    throw fail(0);
  }
  const status = res.type === 'opaqueredirect' ? 401 : res.status;
  const body = res.ok ? await res.json().catch(() => null) : null;
  if (!body) throw fail(status);
  return body.messages;
}

export const MAX_STARTERS = 3;

/** The open questions that a new conversation can start with. */
export const startingQuestions = (research) => research.questions.slice(0, MAX_STARTERS).map((open) => open.text);

/**
 * Follows the conversation on screen. The live `research-message` message triggers a read; while the socket is down, it
 * reads every POLL_MS as long as an answer is not final. `onMessages` gets every new version, `onError` an error that
 * ends the following (401, 403, 404), `onRetry` every other failed read, after which it reads again.
 */
export function followMessages({ id, onMessages, onError, onRetry = () => {}, read = readMessages, hidden = () => false }) {
  let messages = null; // null until the first read
  let live = false;
  let done = false;
  let timer = null;
  let reads = 0; // only the newest read counts

  const schedule = (retry = false) => {
    clearTimeout(timer);
    if (done || (!retry && (live || !messages?.some((message) => !isFinalAsk(message))))) return;
    timer = setTimeout(poll, POLL_MS);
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
        onRetry(error);
        schedule(true);
      }
    }
  }

  function poll() {
    if (hidden()) schedule(true);
    else refresh();
  }

  function set(next) {
    messages = next;
    onMessages(next);
    schedule();
  }

  function stop() {
    done = true;
    clearTimeout(timer);
  }

  return {
    refresh,
    stop,
    /** A message that this page sent. It is read again, so that no older read can drop it. */
    add(message) {
      set([...(messages ?? []).filter((m) => m.id !== message.id), message]);
      return refresh();
    },
    change(messageId, patch) {
      set((messages ?? []).map((m) => (m.id === messageId ? { ...m, ...patch } : m)));
      return refresh();
    },
    notify(message) { if (message.researchId === id) refresh(); },
    /** A socket that (re)opens may have missed messages, so it reads once. */
    setLive(open) {
      const changed = live !== open;
      live = open;
      if (changed) schedule();
      if (open) refresh();
    },
  };
}

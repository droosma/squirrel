// The page of one link (capture contract v23): the words and the choices. Data only; link.js and list.js draw it with textContent.
import { isHttpUrl } from './capture.js';
import { displayUrl } from './row-rules.js';

const DAY_MS = 24 * 60 * 60 * 1000;
const ARTICLES = new Map([['web', 'an article'], ['arxiv', 'a paper']]);
const KINDS = { web: 'article', arxiv: 'paper', youtube: 'video', podcast: 'episode', github: 'repository', reddit: 'post' };

const textOr = (value, fallback) => (typeof value === 'string' && value ? value : fallback);
const list = (value) => (Array.isArray(value) ? value.filter((v) => v !== null && typeof v === 'object') : []);

export const linkHref = (id) => `/link.html?id=${encodeURIComponent(id)}`;

export function kindOf(sourceType, url) {
  if (sourceType === 'instagram') return /\/reels?\//.test(url ?? '') ? 'reel' : 'post';
  return Object.hasOwn(KINDS, sourceType) ? KINDS[sourceType] : 'link';
}

const hostOf = (url) => (isHttpUrl(url) ? new URL(url).hostname.replace(/^www\./, '') : null);

const titleOf = (title, url) => textOr(title, url ? displayUrl(url) : '(no title)');

const things = (n) => `${n} ${n === 1 ? 'thing' : 'things'} to learn`;

/** Who the link is from: its creator, else its site. Instagram says nothing about who, so its name is left out. */
export const byOf = (item) => textOr(item?.creator?.name, item?.sourceType === 'instagram' ? null : hostOf(item?.url));

/** The line of a row of the list. It reads a list item (`learningCount`) and a full item (`learnings`). */
export function rowWords(item) {
  const count = Array.isArray(item?.learnings) ? item.learnings.length : item?.learningCount;
  if (!Number.isInteger(count)) return 'See what it teaches';
  if (count === 0) return 'Nothing to learn';
  const fresh = count - (item.knownLearnings ?? count);
  return fresh > 0 ? `${things(count)}, ${fresh} new` : things(count);
}

export const headingWords = (count) => `${things(count)} from it`;

/** The learnings of a full item, or null while the worker has not read it. */
export const learningsOf = (item) => (Array.isArray(item?.learnings) ? list(item.learnings) : null);

/** The kinds of a full item that have entries, under their labels (contract v27). The page knows no kind by name. */
export const extractsOf = (item) => list(item?.extracts)
  .map((group) => ({ label: textOr(group.label, null), entries: list(group.entries).filter((e) => textOr(e.text, null)) }))
  .filter((group) => group.label && group.entries.length);

/** A learning is marked as new only beside one that was known: on a first link everything is new. */
export const showsNew = (learning, item) => learning.isNew === true && item.knownLearnings > 0;

/** "You already knew 3 of these 4", on the first opening or within a day of the save; else null. */
export function scoreOf(item, { firstOpen, now }) {
  const learnings = learningsOf(item);
  const known = item?.knownLearnings;
  if (!learnings?.length || !(known > 0)) return null;
  if (!firstOpen && !(now - Date.parse(item.capturedAt) < DAY_MS)) return null;
  const fresh = learnings.length - known;
  const rest = fresh === 0 ? 'All of them were already in your links.'
    : `Green is new. The other ${known === 1 ? 'one was' : `${known} were`} already in your links.`;
  const title = learnings.length === 1 ? 'You already knew this one' : `You already knew ${known} of these ${learnings.length}`;
  return { title, rest, fresh, known };
}

/** The line under the heading of the learnings. */
export function hintWords(item) {
  const heard = (learningsOf(item) ?? []).filter((l) => l.links > 1).length;
  return ARTICLES.has(item.sourceType) && heard > 0
    ? `${heard} of them you also heard somewhere else.`
    : 'The acorns show how many of your links say it.';
}

/** "16 Dec", or null for no time. */
export function dayOf(time) {
  const when = Date.parse(time);
  return Number.isNaN(when) ? null : new Date(when).toLocaleDateString(undefined, { day: 'numeric', month: 'short' });
}

const card = ({ id, title, url, sourceType, creator, capturedAt }, reason = null) => ({
  href: linkHref(id),
  title: titleOf(title, url),
  about: [sourceType && kindOf(sourceType, url), textOr(creator, hostOf(url)), dayOf(capturedAt)].filter(Boolean).join(' · '),
  reason,
});

/** The card of an article or paper of this link: who it is from, and why Squirrel says that the link is about it. */
function subjectCard(subject) {
  const facts = subject.confirmedFacts;
  if (!(Number.isInteger(facts) && facts > 0)) return card(subject);
  const why = `found by Squirrel, confirmed on ${facts} ${facts === 1 ? 'fact' : 'facts'}`;
  return { ...card(subject), about: [textOr(subject.creator, hostOf(subject.url)), why].filter(Boolean).join(' · ') };
}

/** "an article", "another paper", "2 articles and a paper": the number and the kinds of the subjects. */
function subjectWords(subjects, own) {
  return [...ARTICLES].map(([type, one]) => {
    const count = subjects.filter((r) => r.sourceType === type).length;
    const kind = KINDS[type];
    if (!count) return null;
    if (count === 1) return kind === own ? `another ${kind}` : one;
    return `${count} ${kind === own ? 'other ' : ''}${kind}s`;
  }).filter(Boolean).join(' and ');
}

/** The articles and papers that this link presents. */
export function subjectsOf(item) {
  const things = new Set(list(item?.things).map((t) => t.itemId));
  const subjects = list(item?.related).filter((r) => r.id && r.relation === 'mentions' && ARTICLES.has(r.sourceType) && !things.has(r.id));
  if (!subjects.length) return null;
  const own = kindOf(item.sourceType, item.url);
  return { heading: `This ${own} is about ${subjectWords(subjects, own)}`, cards: subjects.map(subjectCard) };
}

export function sightingsOf(item) {
  return list(item?.related).filter((r) => r.id && r.relation === 'mentioned-by')
    .map((r) => ({ ...card(r), said: textOr(r.said, null), rating: textOr(r.rating, null) }));
}

/** The links that talk about this one, and the link that Squirrel found it in. */
export function foundThroughOf(item) {
  const cards = list(item?.related).filter((r) => r.id && r.relation === 'mentioned-by')
    .map((r) => card(r, `This ${kindOf(r.sourceType, r.url)} talks about it`));
  const via = item?.foundVia;
  if (via?.id && !cards.some((c) => c.href === linkHref(via.id))) cards.push(card(via, 'Squirrel found it here'));
  return cards;
}

/**
 * "Says the same": the other links behind the learnings of this one, most shared first. `details` are learnings with
 * their sources. A link that this one mentions, or that mentions it, is not a second voice.
 */
export function sharedOf(item, details) {
  const connected = new Set([item.id, item.foundVia?.id, ...list(item.related).map((r) => r.id)]);
  const shared = new Map();
  for (const learning of details.filter(Boolean)) {
    const sources = list(learning.sources);
    const own = sources.find((s) => s.itemId === item.id);
    for (const source of sources) {
      if (connected.has(source.itemId) || source.about === item.id || own?.about === source.itemId) continue;
      const entry = shared.get(source.itemId) ?? { source, texts: [] };
      entry.texts.push(learning.text);
      shared.set(source.itemId, entry);
    }
  }
  return [...shared.values()].sort((a, b) => b.texts.length - a.texts.length)
    .map(({ source, texts }) => card({ ...source, id: source.itemId }, texts.length === 1 ? `Also says: ${texts[0]}` : `${texts.length} of the same learnings`));
}

/** The other links of the creator of this one, or null. */
export function creatorOf(item) {
  const name = textOr(item?.creator?.name, null);
  const cards = list(item?.creator?.items).filter((i) => i.id).map((i) => card({ ...i, creator: name }));
  return name && cards.length ? { heading: `More from ${name}`, cards } : null;
}

export const headingOf = (item) => titleOf(item.displayTitle || item.title, item.url);

export const FILTERS = [
  { key: 'heard', label: 'Most heard', query: {} },
  { key: 'newest', label: 'Newest', query: { sort: 'newest' } },
  { key: 'todo', label: 'Not doing yet', query: { todo: 'true' } },
];

export const filterOf = (search) => FILTERS.find((f) => f.key === new URLSearchParams(search).get('filter')) ?? FILTERS[0];

export function learnedAddress(filter, topicId) {
  const query = new URLSearchParams();
  if (filter.key !== FILTERS[0].key) query.set('filter', filter.key);
  if (topicId) query.set('topicId', topicId);
  return query.size ? `/learned.html?${query}` : '/learned.html';
}

export function learnedPath(filter, topicId, token) {
  const query = new URLSearchParams(filter.query);
  if (topicId) query.set('topicId', topicId);
  if (token) query.set('continuationToken', token);
  return query.size ? `/api/learnings?${query}` : '/api/learnings';
}

export function countWords(total, done, topic, links) {
  const where = topic === null ? '' : ` in ${topic ? `“${topic}”` : 'this topic'}`;
  const ticked = done > 0 ? ` You do ${done} of them.` : '';
  const from = links > 0 ? ` from ${links} ${links === 1 ? 'link' : 'links'}` : '';
  return `${total} ${total === 1 ? 'learning' : 'learnings'}${where}${from}.${ticked}`;
}

export function emptyWords(total) {
  return total === 0
    ? 'No learnings yet. They come with the next link that you save. Older links follow by themselves.'
    : 'You do all of them.';
}

const SEEN = 'squirrel.seenLinks';
const SEEN_MAX = 500;

/** "2 of your links say it": the heading above the sentences of a learning. */
export const sayingWords = (count) => {
  if (count === 0) return 'No link says this any more';
  return count === 1 ? 'One link says it' : `${count} of your links say it`;
};

/** "The original", "About the original" or "Says it too" (capture contract: `original`, `about`). */
export function roleWords(source, sources) {
  if (source.original) return 'The original';
  const original = list(sources).find((s) => s.original);
  return original && source.about === original.itemId ? 'About the original' : 'Says it too';
}

/** The line about real sources, or null when each link is one. A link that mentions another one only repeats it. */
export function realSourceWords(sources) {
  const all = list(sources);
  const repeats = all.filter((s) => all.some((other) => other !== s && other.itemId === s.about));
  const real = Math.max(1, all.length - repeats.length);
  if (real >= all.length) return null;
  const targets = new Set(repeats.map((s) => s.about));
  const target = targets.size === 1 ? all.find((s) => s.itemId === repeats[0].about) : null;
  const what = target ? `the ${kindOf(target.sourceType, target.url)}` : 'the others';
  const one = repeats.length === 1;
  const who = one ? `the ${kindOf(repeats[0].sourceType, repeats[0].url)}` : `${repeats.length} links`;
  if (real === 1) return `One real source: ${who} ${one ? 'talks' : 'talk'} about ${what}.`;
  return `${real} real sources: ${one ? who.replace('the ', 'one ') : who} only ${one ? 'repeats' : 'repeat'} ${what}.`;
}

/** "reel · Ada" under the sentence of a link. */
export const bylineOf = ({ sourceType, url, creator }) => [kindOf(sourceType, url), textOr(creator, hostOf(url))].filter(Boolean).join(' · ');

/** True the first time this browser opens the link. It notes the opening, when the browser lets it. */
export function firstOpening(id, storage) {
  let seen;
  try { seen = JSON.parse(storage.getItem(SEEN)); } catch { seen = null; }
  if (!Array.isArray(seen)) seen = [];
  if (seen.includes(id)) return false;
  try {
    storage.setItem(SEEN, JSON.stringify([...seen, id].slice(-SEEN_MAX)));
  } catch {
    return true;
  }
  return true;
}

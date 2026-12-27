// link.html?id=<item>: the page of one link with what it teaches (capture contract v23).
// Every value from the API is set with textContent (D21).
import { isHttpUrl, summaryOf } from './lib/capture.js';
import { creatorOf, firstOpening, foundThroughOf, headingOf, headingWords, hintWords, kindOf, learningsOf, scoreOf, sharedOf, showsNew, subjectsOf } from './lib/learnings.js';
import { renderAuthLink, showAuthProblem, startServiceWorker } from './lib/page.js';
import { isProblem, toneFor } from './lib/row-rules.js';
import { mountAir } from './lib/scene.js';

const $ = (id) => document.getElementById(id);
const id = new URLSearchParams(location.search).get('id');
const ACORNS_SHOWN = 4;

startServiceWorker();
mountAir(document.querySelector('header'));
renderAuthLink($('auth-link'));
setUpBack();
load();

const el = (tag, className, ...children) => {
  const node = document.createElement(tag);
  if (className) node.className = className;
  node.append(...children.filter((child) => child !== null));
  return node;
};

function anchor(href, className, ...children) {
  const a = el('a', className, ...children);
  a.href = href;
  return a;
}

/** Back goes where the user came from: the same place in the history, so a list keeps its filters and its scroll. */
function setUpBack() {
  const back = $('back');
  if (!document.referrer.startsWith(`${location.origin}/`)) return;
  back.href = document.referrer;
  back.addEventListener('click', (event) => {
    if (history.length < 2 || event.button !== 0 || event.ctrlKey || event.metaKey || event.shiftKey || event.altKey) return;
    event.preventDefault();
    history.back();
  });
}

function get(path) {
  return fetch(path, { credentials: 'same-origin', redirect: 'manual' });
}

async function load() {
  const status = $('link-status');
  const gone = 'This item does not exist anymore.';
  if (!id) {
    status.textContent = gone;
    return;
  }
  status.textContent = 'Loading...';
  let res;
  try {
    res = await get(`/api/captures/${encodeURIComponent(id)}`);
  } catch {
    status.textContent = 'Offline. The item cannot be loaded.';
    return;
  }
  if (res.status === 401 || res.status === 403 || res.type === 'opaqueredirect') {
    status.textContent = '';
    await showAuthProblem($('banner'));
    return;
  }
  const item = res.ok ? await res.json().catch(() => null) : null;
  if (!item) {
    status.textContent = res.status === 404 ? gone : `Could not load the item (HTTP ${res.status}).`;
    return;
  }
  status.textContent = '';
  await show(item);
}

async function show(item) {
  const heading = el('h1', '', headingOf(item));
  heading.tabIndex = -1;
  document.title = `Squirrel: ${heading.textContent}`;
  const shared = el('div', 'link-part');
  const creator = creatorOf(item);
  const subjects = subjectsOf(item);
  const found = foundThroughOf(item);
  const score = scoreSheet(item);
  $('link').replaceChildren(...[
    heading,
    metaLine(item),
    score,
    subjects && el('section', 'item', el('p', 'eyebrow', subjects.heading), cardList(subjects.cards, false)),
    summarySheet(item),
    ...learningParts(item, score !== null),
    found.length ? part('Found through', found) : null,
    shared,
    creator && part(creator.heading, creator.cards),
  ].filter(Boolean));
  heading.focus();

  const several = (learningsOf(item) ?? []).filter((l) => l.links > 1);
  const cards = sharedOf(item, await Promise.all(several.map((l) => getLearning(l.id))));
  if (cards.length) shared.replaceChildren(...part('Says the same', cards).children);
}

/** A learning with its sources, or null: the page then says less, it does not fail. */
async function getLearning(learningId) {
  try {
    const res = await get(`/api/learnings/${encodeURIComponent(learningId)}`);
    return res.ok ? await res.json() : null;
  } catch {
    return null;
  }
}

function metaLine(item) {
  const tone = toneFor(item.status);
  const stone = el('i', '');
  stone.setAttribute('aria-hidden', 'true');
  const gem = el('span', tone ? `gem tone-${tone}` : 'gem', stone, el('span', 'gem-word', String(item.status)));
  const meta = el('p', 'meta', gem, el('span', '', kindOf(item.sourceType, item.url)), item.creator?.name ? el('span', '', String(item.creator.name)) : null);
  const when = Date.parse(item.capturedAt);
  if (!Number.isNaN(when)) {
    const time = el('time', '', new Date(when).toLocaleDateString(undefined, { day: 'numeric', month: 'short' }));
    time.dateTime = item.capturedAt;
    meta.append(time);
  }
  return meta;
}

function scoreSheet(item) {
  if (learningsOf(item) === null) return null;
  const score = scoreOf(item, { firstOpen: firstOpening(item.id, localStorage), now: Date.now() });
  if (!score) return null;
  const pips = el('div', 'pips', ...Array.from({ length: score.fresh + score.known }, (_, i) => el('i', i < score.fresh ? 'fresh-pip' : 'known-pip')));
  pips.setAttribute('aria-hidden', 'true');
  return el('section', 'item score', el('p', 'big', score.title), pips, el('p', 'quiet-text', score.rest));
}

/** The summary, the page itself and the menu of the item (on the page of one item in the list). */
function summarySheet(item) {
  const summary = summaryOf(item);
  const actions = el('div', 'pair');
  if (isHttpUrl(item.url)) {
    const open = anchor(item.url, 'key', 'Open it');
    open.target = '_blank';
    open.rel = 'noopener noreferrer';
    actions.append(open);
  }
  actions.append(anchor(`/index.html?item=${encodeURIComponent(item.id)}&menu=1`, 'key quiet', 'More'));
  return el('section', 'item', summary ? el('p', 'summary', summary) : null, actions);
}

function learningParts(item, scored) {
  const learnings = learningsOf(item);
  if (learnings === null) return [el('p', 'status', isProblem(item.status) ? 'Squirrel could not read this link.' : 'Squirrel is still reading.')];
  if (learnings.length === 0) return [el('p', 'status', 'Nothing to learn from this one.')];
  return [
    el('h2', '', headingWords(learnings.length)),
    scored ? null : el('p', 'quiet-text', hintWords(item)),
    el('section', 'item', el('ol', 'learn', ...learnings.map((learning, i) => learningRow(learning, i + 1, showsNew(learning, item))))),
  ];
}

function learningRow(learning, number, fresh) {
  const count = Number(learning.links) || 1;
  const mark = el('span', 'n', learning.done ? '✓' : String(number));
  if (learning.done) mark.append(el('span', 'visually-hidden', 'You do this.'));
  const badges = el('span', 'badges');
  if (fresh) badges.append(el('span', 'new', 'New'));
  if (!fresh || count > 1) badges.append(acorns(count));
  const row = anchor(`/learning.html?id=${encodeURIComponent(learning.id)}`, 'learn-row',
    mark, el('b', '', String(learning.text)), badges, el('span', 'why', String(learning.why ?? '')));
  return el('li', learning.done ? 'done' : '', row);
}

function acorns(count) {
  const icons = Array.from({ length: Math.min(count, ACORNS_SHOWN) }, () => {
    const acorn = el('i', '');
    acorn.setAttribute('aria-hidden', 'true');
    return acorn;
  });
  return el('span', 'acorns', ...icons, el('span', 'count', String(count)), el('span', 'visually-hidden', count === 1 ? ' link' : ' links'));
}

function cardList(cards, sheets = true) {
  return el('ul', 'link-cards', ...cards.map((c) => el('li', sheets ? 'item' : '', anchor(c.href, 'link-card',
    el('b', '', c.title), el('small', '', c.about), c.reason ? el('span', 'reason', c.reason) : null))));
}

const part = (heading, cards) => el('div', 'link-part', el('h2', '', heading), cardList(cards));

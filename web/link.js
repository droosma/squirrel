// link.html?id=<item>: the page of one link with what it teaches (capture contract v43).
// Every value from the API is set with textContent (D21).
import { isHttpUrl, summaryOf } from './lib/capture.js';
import { byOf, creatorOf, dayOf, extractsOf, firstOpening, foundThroughOf, headingOf, headingWords, hintWords, kindOf, learningsOf, scoreOf, sharedOf, showsNew, sightingsOf, subjectsOf } from './lib/learnings.js';
import { learningRow } from './lib/learning-row.js';
import { anchor, el, renderAuthLink, setUpBack, showAuthProblem, startServiceWorker } from './lib/page.js';
import { failureMessage, patchCapture, reprocessBody, statusHelp } from './lib/list-api.js';
import { displayUrl, isProblem, problemLine, showsRetry, suggestionPatch, toneFor } from './lib/row-rules.js';
import { forgetTagsToCheck, suggestionsFor } from './lib/suggestions.js';
import { mountAir } from './lib/scene.js';
import { readHref, readLabel } from './lib/speed-read.js';
import { factsOf, isMaking, siteOf, thingsOf } from './lib/things.js';
import { focusRow, linksList, thingsSection } from './lib/things-view.js';

const ITEM_DELAY_MS = 2000;
const ITEM_TRIES = 15;
const $ = (id) => document.getElementById(id);
const id = new URLSearchParams(location.search).get('id');
let leaving = new AbortController();
let reading = 0; // the reads under way
let cut = false; // the user left while a read was under way

startServiceWorker();
mountAir(document.querySelector('header'));
renderAuthLink($('auth-link'));
setUpBack($('back'));
load();
// A read of a page that the user leaves ends, so it holds no connection that the next page needs.
addEventListener('pagehide', () => {
  cut = reading > 0;
  leaving.abort();
});
// Back from the reader can restore this page from the back/forward cache with the old words on the button.
addEventListener('pageshow', (event) => {
  if (event.persisted) {
    leaving = new AbortController();
    if (cut) location.reload();
  }
  const button = document.querySelector('.speed-read');
  if (button) button.textContent = readLabel(localStorage, id);
});

/** GET with its body. The body is null when the answer is not OK or not JSON. Throws when there is no answer. */
async function get(path) {
  reading++;
  try {
    const res = await fetch(path, { credentials: 'same-origin', redirect: 'manual', signal: leaving.signal });
    return { res, body: res.ok ? await res.json().catch(() => null) : null };
  } finally {
    reading--;
  }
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
  let item;
  try {
    ({ res, body: item } = await get(`/api/captures/${encodeURIComponent(id)}`));
  } catch {
    status.textContent = 'Offline. The item cannot be loaded.';
    return;
  }
  if (res.status === 401 || res.status === 403 || res.type === 'opaqueredirect') {
    status.textContent = '';
    await showAuthProblem($('banner'));
    return;
  }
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
  const found = item.thing ? [] : foundThroughOf(item);
  const score = scoreSheet(item);
  $('link').replaceChildren(...[
    heading,
    metaLine(item),
    problemPart(item),
    score,
    subjects && el('section', 'item', el('p', 'eyebrow', subjects.heading), cardList(subjects.cards, false)),
    thingFacts(item),
    summarySheet(item),
    thingsSection(thingsOf(item), thingActions(item)),
    sawSection(item),
    ...learningParts(item, score !== null),
    extractSection(item),
    detailsPart(item),
    found.length ? part('Found through', found) : null,
    shared,
    creator && part(creator.heading, creator.cards),
  ].filter(Boolean));
  const summary = $('link').querySelector('.summary');
  if (summary && learningsOf(item)?.length) foldSummary(summary);
  heading.focus();
  drawnThings = thingsOf(item);
  watchPending(item.id);

  const several = (learningsOf(item) ?? []).filter((l) => l.links > 1);
  const cards = sharedOf(item, await Promise.all(several.map((l) => getLearning(l.id))));
  if (cards.length) shared.replaceChildren(...part('Says the same', cards).children);
}

/** The address, the note and the tags of the link, and the tags that Squirrel suggests. */
function detailsPart(item, status) {
  const box = el('div', 'link-details');
  if (isHttpUrl(item.url)) {
    const address = anchor(item.url, 'url', displayUrl(item.url));
    address.target = '_blank';
    address.rel = 'noopener noreferrer';
    box.append(address);
  }
  if (item.note) box.append(el('p', 'note', item.note));
  const links = linksList(item);
  if (links) box.append(links);
  if (item.tags?.length) box.append(el('div', 'chips item-tags', ...item.tags.map((tag) => anchor(`/index.html?tag=${encodeURIComponent(tag)}`, 'chip tag', tag))));
  const suggestions = suggestionsFor(item);
  if (suggestions.length) {
    const problem = status ?? el('p', 'status');
    problem.setAttribute('role', 'status');
    const chips = el('div', 'chips item-suggestions', ...suggestions.map(({ tag, kind }) => {
      const b = el('button', `chip suggestion ${kind}`, kind === 'new' ? `+ ${tag} (new)` : `+ ${tag}`);
      b.type = 'button';
      b.setAttribute('aria-label', `Add ${kind} tag ${tag}`);
      b.addEventListener('click', () => addTag(item, tag, box, problem));
      return b;
    }));
    chips.setAttribute('aria-label', 'Suggested tags');
    box.append(chips, problem);
  } else if (status) {
    box.append(status);
  }
  // An older server sends no topics.
  if (item.topics?.length) {
    const topics = el('div', 'chips item-topics', ...item.topics.map((t) => anchor(`/topics.html?id=${encodeURIComponent(t.id)}`, 'chip topic', t.name)));
    topics.setAttribute('aria-label', 'Topics');
    box.append(topics);
  }
  return box;
}

async function addTag(item, tag, box, problem) {
  const chips = box.querySelectorAll('.suggestion');
  chips.forEach((chip) => { chip.disabled = true; });
  problem.textContent = '';
  const result = await patchCapture(item.id, suggestionPatch(item, tag));
  if (!result.ok) {
    chips.forEach((chip) => { chip.disabled = false; });
    problem.textContent = failureMessage(result);
    if (result.status === 401 || result.status === 403) await showAuthProblem($('banner'));
    return;
  }
  const fresh = redraw(box, { ...item, ...result.body }, problem);
  const undo = el('button', 'secondary small', 'Undo');
  undo.type = 'button';
  undo.addEventListener('click', () => undoTag(item, tag, fresh, problem, undo));
  problem.replaceChildren(`Added ${tag} · `, undo);
  (fresh.querySelector('.suggestion') ?? [...fresh.querySelectorAll('.item-tags a')].find((a) => a.textContent === tag))?.focus();
}

async function undoTag(before, tag, box, status, undo) {
  const controls = [undo, ...box.querySelectorAll('.suggestion')];
  controls.forEach((control) => { control.disabled = true; });
  const result = await patchCapture(before.id, { tags: before.tags ?? [] });
  if (!result.ok) {
    controls.forEach((control) => { control.disabled = false; });
    status.replaceChildren(failureMessage(result), ' · ', undo);
    if (result.status === 401 || result.status === 403) await showAuthProblem($('banner'));
    return;
  }
  const fresh = redraw(box, { ...before, ...result.body }, status);
  status.textContent = `Removed ${tag}.`;
  fresh.querySelector(`.suggestion[aria-label$=" tag ${CSS.escape(tag)}"]`)?.focus();
}

// The status element moves along, so a screen reader hears what changed in it.
function redraw(box, item, status) {
  forgetTagsToCheck();
  const fresh = detailsPart(item, status);
  box.replaceWith(fresh);
  status.textContent = '';
  return fresh;
}

/** Why Squirrel stopped, and Retry. */
function problemPart(item) {
  if (!isProblem(item.status)) return null;
  const lines = [problemLine(item), statusHelp(item.status)].filter(Boolean).map((text) => el('p', 'status-help', text));
  const message = el('p', 'status');
  message.setAttribute('role', 'status');
  const box = el('div', 'link-problem', ...lines);
  if (showsRetry(item.status)) {
    const retry = el('button', 'secondary', 'Retry');
    retry.type = 'button';
    retry.addEventListener('click', () => retryItem(item.id, retry, message));
    box.append(retry);
  }
  box.append(message);
  return box;
}

async function retryItem(itemId, retry, message) {
  retry.disabled = true;
  let res;
  try {
    res = await fetch(`/api/captures/${encodeURIComponent(itemId)}/reprocess`, {
      method: 'POST', credentials: 'same-origin', redirect: 'manual', headers: { 'content-type': 'application/json' }, body: JSON.stringify(reprocessBody('fetch')),
    });
  } catch {
    res = null;
  }
  if (res?.ok) {
    message.textContent = 'Queued. Squirrel reads it again.';
    return;
  }
  retry.disabled = false;
  const status = res?.type === 'opaqueredirect' ? 401 : res?.status;
  message.textContent = failureMessage(res ? { status } : { offline: true }, 'Not queued');
  if (status === 401 || status === 403) await showAuthProblem($('banner'));
}

/** A learning with its sources, or null: the page then says less, it does not fail. */
async function getLearning(learningId) {
  try {
    return (await get(`/api/learnings/${encodeURIComponent(learningId)}`)).body;
  } catch {
    return null;
  }
}

function metaLine(item) {
  const tone = toneFor(item.status);
  const stone = el('i', '');
  stone.setAttribute('aria-hidden', 'true');
  const gem = el('span', tone ? `gem tone-${tone}` : 'gem', stone, el('span', 'gem-word', String(item.status)));
  const by = byOf(item);
  const meta = el('p', 'meta', gem, item.thing ? '' : el('span', '', kindOf(item.sourceType, item.url)), by && el('span', '', by), item.archivedAt ? el('span', 'badge', 'archived') : '');
  const day = dayOf(item.capturedAt);
  if (day) {
    const time = el('time', '', day);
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
    const open = anchor(item.url, 'key', item.thing ? `Open at ${siteOf(item.url)}` : 'Open it');
    open.target = '_blank';
    open.rel = 'noopener noreferrer';
    actions.append(open);
  }
  if (item.hasText) actions.append(anchor(readHref(item.id), 'key quiet speed-read', readLabel(localStorage, item.id)));
  actions.append(anchor(`/index.html?item=${encodeURIComponent(item.id)}&menu=1`, 'key quiet', 'More'));
  return el('section', 'item', summary ? el('p', 'summary', summary) : null, actions);
}

function thingFacts(item) {
  const facts = factsOf(item.thing);
  return facts.length ? el('div', 'thing-facts', ...facts.map((fact) => el('p', 'quiet-text', fact))) : null;
}

function sawSection(item) {
  if (!item.thing) return null;
  const posts = sightingsOf(item);
  if (!posts.length) return null;
  return el('section', 'link-part saw-in', el('h2', '', 'You saw this in'), el('ul', 'link-cards', ...posts.map((post) => el('li', 'item', anchor(post.href, 'link-card',
    el('b', '', post.title), el('small', '', post.about),
    post.said ? el('q', 'said', post.said) : null,
    post.rating ? el('span', 'reason', `Their rating: ${post.rating}`) : null)))));
}

const openKinds = new Set();
let drawnThings = [];
let triesLeft = 0;

function thingActions(item) {
  return { open: openKinds, onAnswer: (thing, answer, li) => sendAnswer(item, thing, answer, li) };
}

function drawThings(item, focusIndex = null) {
  const shown = $('link').querySelector('.in-post');
  const things = thingsOf(item);
  const fresh = thingsSection(things, thingActions(item));
  if (!shown || !fresh) return;
  drawnThings = things;
  const focused = shown.contains(document.activeElement) ? document.activeElement.closest('li')?.dataset.index : null;
  shown.replaceWith(fresh);
  const index = focusIndex ?? focused;
  if (index != null) focusRow(fresh.querySelector(`li[data-index="${index}"]`));
}

async function sendAnswer(item, thing, answer, li) {
  const keys = li.querySelectorAll('button');
  const problem = li.querySelector('.thing-problem');
  const index = li.dataset.index;
  keys.forEach((key) => { key.disabled = true; });
  problem.textContent = '';
  let res;
  try {
    res = await fetch(`/api/captures/${encodeURIComponent(item.id)}/things/answer`, {
      method: 'POST', credentials: 'same-origin', redirect: 'manual', headers: { 'content-type': 'application/json' }, body: JSON.stringify({ ...thing.answer, answer }),
    });
  } catch {
    res = null;
  }
  if (res && (res.status === 401 || res.status === 403 || res.type === 'opaqueredirect')) {
    await showAuthProblem($('banner'));
  }
  let fresh = res?.ok ? await res.json().catch(() => null) : null;
  if (res?.status === 409) fresh = await getItem(item.id);
  if (!fresh) {
    const row = $('link').querySelector(`.in-post li[data-index="${index}"]`);
    row.querySelectorAll('button').forEach((key) => { key.disabled = false; });
    row.querySelector('.thing-problem').textContent = res ? `Your answer was not saved (HTTP ${res.status}).` : 'Offline. Your answer was not saved.';
    return;
  }
  drawThings(fresh, index);
  if (res.status === 409) return;
  $('link-status').textContent = answer === 'yes' ? `Saved. Squirrel makes a link of ${thing.name}.` : `Saved. Squirrel keeps that address of ${thing.name} away.`;
  if (answer === 'yes') await watchPending(item.id);
}

/** Reads the item again while a link of a thing is being made, and draws the things anew when they changed. */
async function watchPending(itemId) {
  const running = triesLeft > 0;
  triesLeft = ITEM_TRIES;
  if (running) return;
  while (triesLeft > 0 && isMaking(drawnThings)) {
    const item = await getItem(itemId);
    if (item && JSON.stringify(thingsOf(item)) !== JSON.stringify(drawnThings)) drawThings(item);
    triesLeft--;
    if (isMaking(drawnThings)) await new Promise((resolve) => setTimeout(resolve, ITEM_DELAY_MS));
  }
  triesLeft = 0;
}

async function getItem(itemId) {
  try {
    return (await get(`/api/captures/${encodeURIComponent(itemId)}`)).body;
  } catch {
    return null;
  }
}

/** A summary of more than 5 lines is folded to 4 (learnings.css), so the learnings come sooner. The whole text stays in the page. */
function foldSummary(summary) {
  const more = el('button', 'link read-more');
  more.type = 'button';
  let open = false;
  const measure = () => {
    summary.classList.remove('folded');
    const long = Math.round(summary.getBoundingClientRect().height / parseFloat(getComputedStyle(summary).lineHeight)) > 5;
    summary.classList.toggle('folded', long && !open);
    more.textContent = open ? 'Read less' : 'Read more';
    more.setAttribute('aria-expanded', String(open));
    if (!long) more.remove();
    else if (!more.isConnected) summary.after(more);
  };
  more.addEventListener('click', () => {
    open = !open;
    measure();
  });
  addEventListener('resize', measure);
  measure();
  document.fonts.ready.then(measure);
}

function learningParts(item, scored) {
  const learnings = learningsOf(item);
  if (learnings === null) return [el('p', 'status', isProblem(item.status) ? 'Squirrel could not read this link.' : 'Squirrel is still reading.')];
  if (learnings.length === 0) return [el('p', 'status', 'Nothing to learn from this one.')];
  return [
    el('h2', '', headingWords(learnings.length)),
    scored ? null : el('p', 'quiet-text', hintWords(item)),
    el('section', 'item', el('ol', 'learn', ...learnings.map((learning, i) => learningRow(learning, { number: i + 1, fresh: showsNew(learning, item) })))),
  ];
}

/** One part for each kind of information that the link has, in the order of the answer. */
function extractSection(item) {
  const groups = extractsOf(item);
  if (!groups.length) return null;
  return el('section', 'link-part', ...groups.map((group) => el('div', 'link-part', el('h2', '', group.label),
    el('ul', 'item extract', ...group.entries.map((entry) => el('li', '', el('p', 'fact', entry.text),
      entry.detail ? el('p', 'quiet-text', entry.detail) : null,
      entry.quote ? el('blockquote', 'quiet-text', entry.quote) : null))))));
}

function cardList(cards, sheets = true) {
  return el('ul', 'link-cards', ...cards.map((c) => el('li', sheets ? 'item' : '', anchor(c.href, 'link-card',
    el('b', '', c.title), el('small', '', c.about), c.reason ? el('span', 'reason', c.reason) : null))));
}

const part = (heading, cards) => el('div', 'link-part', el('h2', '', heading), cardList(cards));

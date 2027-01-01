// One row of the overview (capture contract v39): the link, its state line and its finds. The page of a topic uses the same row, box
// and unfolding. Every value is set with textContent (D21).
import { firstSentence, kindWord, madeWords, problemWords } from './overview.js';
import { itemHref } from './found.js';
import { linkHref } from './learnings.js';
import { el } from './page.js';
import { displayUrl } from './row-rules.js';
import { squirrelArt } from './squirrel.js';

const ICONS = {
  Reel: '<rect x="4" y="3" width="16" height="18" rx="4"/><path d="m10 9 5 3-5 3z"/>',
  Video: '<rect x="3" y="5" width="18" height="14" rx="3"/><path d="m10 9 5 3-5 3z"/>',
  Article: '<path d="M6 3h9l4 4v14H6z"/><path d="M9 12h7M9 16h7M9 8h3"/>',
  Paper: '<path d="M6 3h12v18H6z"/><path d="M9 7h6M9 11h6M9 15h3"/>',
  Repository: '<path d="m8 8-5 4 5 4M16 8l5 4-5 4M14 5l-4 14"/>',
  Podcast: '<rect x="9" y="3" width="6" height="11" rx="3"/><path d="M5 11a7 7 0 0 0 14 0M12 18v3"/>',
  Book: '<path d="M4 5c3-1 6-1 8 1 2-2 5-2 8-1v14c-3-1-6-1-8 1-2-2-5-2-8-1zM12 6v14"/>',
  Post: '<path d="M4 5h16v11H9l-5 4z"/>',
  Link: '<path d="M10 14a4 4 0 0 0 6 0l3-3a4 4 0 0 0-6-6l-1 1M14 10a4 4 0 0 0-6 0l-3 3a4 4 0 0 0 6 6l1-1"/>',
};

const titleOf = (entry) => entry.title || (entry.url ? displayUrl(entry.url) : '(no title)');

function icon(word) {
  const span = el('span', 'row-icon');
  span.setAttribute('aria-hidden', 'true');
  span.title = word;
  span.innerHTML = `<svg viewBox="0 0 24 24" width="24" height="24" fill="none" stroke="currentColor" stroke-width="1.8" stroke-linecap="round" stroke-linejoin="round">${ICONS[word]}</svg>`; // static markup, no data
  return span;
}

function wordsLine(entry, word) {
  const parts = [el('span', '', word)];
  if (entry.minutes) parts.push(' · ', el('span', '', `${entry.minutes} min`));
  if (entry.newLearnings > 0) parts.push(' · ', el('span', 'row-fresh', `${entry.newLearnings} new to learn`));
  return el('span', 'row-line', ...parts);
}

function rowLink(entry) {
  const word = kindWord(entry.sourceType, entry.url);
  const summary = firstSentence(entry.summary);
  return cardLink(linkHref(entry.id), icon(word), titleOf(entry), wordsLine(entry, word), summary ? el('span', 'row-summary', summary) : null);
}

/** The link of a row: what stands before the title, the title and the lines below it. */
export function cardLink(href, lead, title, ...lines) {
  const a = el('a', 'row-link', lead, el('span', 'row-text', el('h3', '', title), ...lines));
  a.href = href;
  return a;
}

/** A short row inside a box. */
export function findRow(href, lead, title, line) {
  const a = el('a', 'find-link', lead, el('span', 'row-text', el('b', '', title), line));
  a.href = href;
  return el('li', '', a);
}

/** Makes `toggle` fold and unfold what `panel` names. `show(open)` runs now and after each press. The button keeps the focus. */
export function unfolding(toggle, panel, open, show) {
  toggle.type = 'button';
  toggle.setAttribute('aria-controls', panel.id);
  const set = (on) => {
    toggle.setAttribute('aria-expanded', String(on));
    return show(on);
  };
  toggle.addEventListener('click', () => set(toggle.getAttribute('aria-expanded') !== 'true'));
  set(open);
}

/** Adds or removes `key` of what the reader unfolded. */
export function remember(unfolded, key, on) {
  if (on) unfolded.add(key);
  else unfolded.delete(key);
}

/**
 * Shows the first `limit` rows of `list`, and `toggle` ("Show all 25") shows the rest. Returns the function that draws it
 * again after the rows changed; `after` runs each time. `allWords` gives the words of the button for a list that has
 * only some of its rows. A press that folds the list keeps the button in view.
 */
export function foldRows(toggle, list, limit, unfolded, key, after, allWords = (count) => `Show all ${count}`) {
  let draw;
  unfolding(toggle, list, unfolded.has(key), (open) => {
    remember(unfolded, key, open);
    draw = () => {
      const rows = [...list.children];
      rows.forEach((row, i) => { row.hidden = !unfolded.has(key) && i >= limit; });
      toggle.hidden = rows.length <= limit;
      toggle.textContent = unfolded.has(key) ? 'Show fewer' : allWords(rows.length);
      toggle.setAttribute('aria-expanded', String(unfolded.has(key)));
      after?.();
    };
    draw();
  });
  toggle.addEventListener('click', () => {
    if (!unfolded.has(key)) toggle.scrollIntoView({ block: 'nearest' });
  });
  return draw;
}

function foundLine(entry, showVia) {
  if (!showVia || !entry.via?.id) return null;
  const a = el('a', 'found-via', `found via ${entry.via.title || 'another item'}`);
  a.href = itemHref(entry.via.id);
  return el('p', 'row-found', a);
}

/** The state of a row: nothing when all is well. */
export function drawState(card, state, status) {
  const old = card.querySelector(':scope > .row-state');
  if (!state) return old?.remove();
  const art = status === 'processing' ? 'burying' : 'holding';
  const key = state === 'working' ? `working-${art}` : state;
  if (old?.dataset.key === key) return;
  const line = state === 'working'
    ? el('p', 'row-state', squirrelArt(document, art, 44), el('span', '', 'Reading it…'))
    : el('p', 'row-state row-problem', problemWords(state));
  line.dataset.state = state;
  line.dataset.key = key;
  if (old) old.replaceWith(line);
  else card.querySelector(':scope > .row-menu').before(line);
}

async function findsOf(id) {
  const items = [];
  let token = null;
  do {
    const query = new URLSearchParams({ via: id, view: 'overview' });
    if (token) query.set('continuationToken', token);
    const res = await fetch(`/api/captures?${query}`, { credentials: 'same-origin', redirect: 'manual' });
    if (!res.ok) throw new Error(`HTTP ${res.status}`);
    const body = await res.json();
    items.push(...body.items);
    token = body.continuationToken;
  } while (token);
  return items;
}

function madeRow(entry) {
  const word = kindWord(entry.sourceType, entry.url);
  return findRow(linkHref(entry.id), icon(word), titleOf(entry), wordsLine(entry, word));
}

function findsBox(entry, words) {
  const list = el('ul', 'finds');
  list.id = `finds-${entry.id}`;
  const toggle = el('button', 'secondary finds-box', el('b', '', words.count), ` ${words.names}`);
  unfolding(toggle, list, false, async (open) => {
    list.hidden = !open;
    if (!open) return;
    try {
      list.replaceChildren(...(await findsOf(entry.id)).map(madeRow));
    } catch {
      list.replaceChildren(el('li', 'status', 'Could not load them. Tap again to fold, then once more.'));
    }
  });
  const box = el('div', 'row-finds', toggle, list);
  box.dataset.key = JSON.stringify(entry.made);
  return box;
}

/** Draws the content of the card again. The menu and the tail stay, and so do unfolded finds that did not change. */
export function drawRow(card, entry, { showVia }) {
  const menu = card.querySelector(':scope > .row-menu');
  const focused = card.contains(document.activeElement) && document.activeElement.classList.contains('row-link');
  card.querySelector(':scope > .row-link')?.remove();
  card.querySelector(':scope > .row-found')?.remove();
  const link = rowLink(entry);
  card.prepend(...[link, foundLine(entry, showVia)].filter(Boolean));
  if (focused) link.focus();
  drawState(card, entry.state, entry.status);
  const old = card.querySelector(':scope > .row-finds');
  const words = madeWords(entry.made);
  if (!words) old?.remove();
  else if (old?.dataset.key !== JSON.stringify(entry.made)) {
    const fresh = findsBox(entry, words);
    if (old) old.replaceWith(fresh);
    else menu.before(fresh);
  }
}

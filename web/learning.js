// learning.html?id=<learning>: one learning with every link that says it (capture contract v23).
// Every value from the API is set with textContent (D21).
import { bylineOf, linkHref, realSourceWords, roleWords, sayingWords } from './lib/learnings.js';
import { anchor, el, renderAuthLink, setUpBack, showAuthProblem, startServiceWorker } from './lib/page.js';
import { mountAir } from './lib/scene.js';

const $ = (id) => document.getElementById(id);
const LONG_HOW = 120;
const GONE = 'This learning does not exist anymore.';

let id = new URLSearchParams(location.search).get('id');
let busy = false;
let undo = null;

startServiceWorker();
mountAir(document.querySelector('header'));
renderAuthLink($('auth-link'));
setUpBack($('back'));
$('undo').addEventListener('click', () => once(() => undo()));
load().then(() => $('learning').querySelector('h1')?.focus());

/** One action at a time: a second tap while the first one runs does nothing. */
async function once(action) {
  if (busy) return;
  busy = true;
  try {
    await action();
  } finally {
    busy = false;
  }
}

/** What just happened, and the way back when there is one. */
function say(words, back = null) {
  undo = back;
  $('note-text').textContent = words;
  $('undo').hidden = back === null;
}

/** The answer of the API, or null when there is none. */
async function call(path, method = 'GET', body = undefined) {
  try {
    const res = await fetch(`/api/learnings/${path}`, {
      method,
      credentials: 'same-origin',
      redirect: 'manual',
      headers: body && { 'content-type': 'application/json' },
      body: body && JSON.stringify(body),
    });
    const signedOut = res.status === 401 || res.status === 403 || res.type === 'opaqueredirect';
    return { status: res.status, signedOut, data: res.ok ? await res.json().catch(() => null) : null };
  } catch {
    return null;
  }
}

function gone() {
  $('learning').replaceChildren();
  $('learning-status').textContent = GONE;
  $('to-list').hidden = false;
}

async function load() {
  const status = $('learning-status');
  if (!id) return gone();
  if (!$('learning').hasChildNodes()) status.textContent = 'Loading...';
  const res = await call(encodeURIComponent(id));
  if (!res) {
    status.textContent = 'Offline. The learning cannot be loaded.';
  } else if (res.signedOut) {
    status.textContent = '';
    await showAuthProblem($('banner'));
  } else if (res.status === 404) {
    gone();
  } else if (!res.data) {
    status.textContent = `Could not load the learning (HTTP ${res.status}).`;
  } else {
    status.textContent = '';
    show(res.data);
  }
}

/** Sends one change. Gives the data of the answer, or null after it said what went wrong. */
async function change(path, method, body) {
  const res = await call(path, method, body);
  const back = undo;
  if (!res) {
    say('Offline. Nothing changed.', back);
  } else if (res.signedOut) {
    await showAuthProblem($('banner'));
  } else if (res.status === 404 || res.status === 409) {
    await load();
    say('This changed in the meantime.');
    focus('h1');
  } else if (!res.data) {
    say(`Could not save that (HTTP ${res.status}).`, back);
  } else {
    return res.data;
  }
  return null;
}

function focus(...selectors) {
  selectors.map((s) => $('learning').querySelector(s)).find(Boolean)?.focus();
}

function show(learning) {
  const open = $('learning').querySelector('details')?.open === true;
  const sources = Array.isArray(learning.sources) ? learning.sources : [];
  const ask = learning.asks?.[0];
  const heading = el('h1', '', String(learning.text));
  heading.tabIndex = -1;
  document.title = `Squirrel: ${learning.text}`;
  const saying = el('h2', '', sayingWords(sources.length));
  saying.tabIndex = -1;
  const real = realSourceWords(sources);
  $('learning').replaceChildren(...[
    heading,
    el('section', 'item', el('p', '', String(learning.why ?? '')), learning.how ? howPart(String(learning.how), open) : null, tick(learning)),
    saying,
    real && el('p', 'quiet-text', real),
    el('ul', 'says', ...sources.map((source) => sourceCard(learning, source, sources))),
    ask ? el('h2', '', 'Is this the same?') : null,
    ask ? question(learning, ask) : null,
  ].filter(Boolean));
}

function howPart(how, open) {
  if (how.length <= LONG_HOW) return el('p', 'how', how);
  const details = el('details', '', el('summary', '', 'How to do it'), el('p', 'how', how));
  details.open = open;
  return details;
}

function key(className, words, action) {
  const button = el('button', className, words);
  button.type = 'button';
  button.addEventListener('click', () => once(action));
  return button;
}

/** The button stays, so the focus stays; `aria-pressed` says the state. */
function tick(learning) {
  let done = learning.done === true;
  const mark = el('span', '', '✓ ');
  mark.setAttribute('aria-hidden', 'true');
  const button = key('tick', 'I do this now', async () => {
    const stored = await change(encodeURIComponent(id), 'PATCH', { done: !done });
    if (!stored) return;
    done = stored.done === true;
    draw();
    say(done ? 'Ticked off.' : 'Not ticked off anymore.');
  });
  const draw = () => {
    button.classList.toggle('secondary', !done);
    button.setAttribute('aria-pressed', String(done));
    if (done) button.prepend(mark);
    else mark.remove();
  };
  draw();
  return button;
}

function sourceCard(learning, source, sources) {
  const card = anchor(linkHref(source.itemId), 'link-card',
    el('span', 'role', roleWords(source, sources)),
    el('span', 'sentence', String(source.text)),
    el('span', 'byline', bylineOf(source)));
  const item = el('li', 'item', card);
  if (sources.length > 1 && !source.original) {
    const out = key('secondary not-same', 'Not the same', () => split(learning, source.itemId));
    out.dataset.item = source.itemId;
    item.append(out);
  }
  return item;
}

async function split(learning, itemId) {
  const kept = id;
  const done = $('learning').querySelector('.tick').getAttribute('aria-pressed') === 'true';
  const made = await change(`${encodeURIComponent(kept)}/split`, 'POST', { itemId });
  if (!made) return;
  await load();
  say('Taken out. Squirrel remembers that these two are different.', () => join(kept, made.id, itemId, done));
  $('undo').focus();
}

/** After a join the page is that of the learning that is left. */
function moveTo(left) {
  id = left;
  history.replaceState(history.state, '', `/learning.html?id=${encodeURIComponent(id)}`);
}

/** Undo of a split: joins the two again. A join keeps the tick only when both have it, so it is set again. */
async function join(kept, made, itemId, done) {
  const joined = await change(`${encodeURIComponent(kept)}/answer`, 'POST', { otherId: made, same: true });
  if (!joined) return;
  moveTo(joined.id);
  const ticked = !done || await change(encodeURIComponent(id), 'PATCH', { done: true });
  await load();
  say(ticked ? 'Put back.' : 'Put back, but not ticked off again.');
  focus(`.not-same[data-item="${CSS.escape(itemId)}"]`, 'h1');
}

function question(learning, ask) {
  const answer = (same) => async () => {
    const stored = await change(`${encodeURIComponent(id)}/answer`, 'POST', { otherId: ask.id, same });
    if (!stored) return;
    if (same) moveTo(stored.id);
    await load();
    say(same ? 'The two are one learning now.' : 'Kept apart. Squirrel will not ask this again.');
    focus('.maybe button', 'h2');
  };
  return el('section', 'item maybe',
    el('b', '', String(ask.text)),
    el('p', 'quiet-text', String(ask.why ?? '')),
    el('p', 'quiet-text', ask.differs ? `Squirrel is not sure. ${ask.differs}` : 'Squirrel is not sure.'),
    el('div', 'pair', key('secondary same', 'Same', answer(true)), key('different', 'Different', answer(false))));
}

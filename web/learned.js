import { learningRow } from './lib/learning-row.js';
import { countWords, emptyWords, FILTERS, filterOf, learnedAddress, learnedPath } from './lib/learnings.js';
import { el, renderAuthLink, showAuthProblem, startServiceWorker } from './lib/page.js';
import { mountAir } from './lib/scene.js';
import { listTopics } from './lib/topics.js';

const $ = (id) => document.getElementById(id);
const topicId = new URLSearchParams(location.search).get('topicId');

let filter = filterOf(location.search);
let topic = topicId ? '' : null;
let rows = [];
let totals = null;
let token = null;
let pages = 0;
let run = 0;

startServiceWorker();
mountAir(document.querySelector('header'));
renderAuthLink($('auth-link'));

$('learned-filters').replaceChildren(...FILTERS.map((each) => {
  const button = el('button', 'secondary', each.label);
  button.type = 'button';
  button.dataset.filter = each.key;
  button.addEventListener('click', () => choose(each));
  return button;
}));
press();

if (topicId) {
  $('learned-of').hidden = false;
  $('to-topic').href = `/topics.html?id=${encodeURIComponent(topicId)}`;
  listTopics().then((found) => {
    topic = found?.topics.find((t) => t.id === topicId)?.name ?? '';
    count();
  });
}

$('more').addEventListener('click', more);
document.addEventListener('click', (event) => {
  if (!event.target.closest('a')) return;
  history.scrollRestoration = 'manual';
  history.replaceState({ pages, y: scrollY }, '');
}, { capture: true });
window.addEventListener('pageshow', (event) => {
  if (event.persisted) load(pages);
});

const place = history.state;
load(place?.pages).then(() => {
  if (place?.y === undefined) return;
  scrollTo(0, place.y);
  history.replaceState(null, '');
  history.scrollRestoration = 'auto';
});

function press() {
  for (const button of $('learned-filters').children) button.setAttribute('aria-pressed', String(button.dataset.filter === filter.key));
}

function choose(next) {
  filter = next;
  press();
  history.replaceState(null, '', learnedAddress(filter, topicId));
  rows = [];
  token = null;
  pages = 0;
  $('list').replaceChildren();
  $('sheet').hidden = true;
  load();
}

async function get() {
  try {
    const res = await fetch(learnedPath(filter, topicId, token), { credentials: 'same-origin', redirect: 'manual' });
    const signedOut = res.status === 401 || res.status === 403 || res.type === 'opaqueredirect';
    return { status: res.status, signedOut, data: res.ok ? await res.json().catch(() => null) : null };
  } catch {
    return null;
  }
}

async function explain(res) {
  const status = $('learned-status');
  if (!res) status.textContent = 'Offline. The learnings cannot be loaded.';
  else if (res.signedOut) {
    status.textContent = '';
    await showAuthProblem($('banner'));
  } else status.textContent = `Could not load the learnings (HTTP ${res.status}).`;
}

function count() {
  if (totals) $('count').textContent = countWords(totals.total, totals.done, topic, totals.links);
}

function take(data) {
  rows.push(...data.learnings);
  totals = data;
  token = data.continuationToken;
  pages++;
  count();
}

function draw() {
  $('list').replaceChildren(...rows.map((learning) => learningRow(learning)));
  $('sheet').hidden = rows.length === 0;
  $('more').hidden = !token;
  $('learned-status').textContent = rows.length === 0 && !token ? emptyWords(totals.total) : '';
}

async function load(wanted = 1) {
  const mine = ++run;
  const before = { rows, token, pages };
  $('more').hidden = true;
  $('more').disabled = false;
  if (pages === 0) $('learned-status').textContent = 'Loading...';
  rows = [];
  token = null;
  pages = 0;
  let res;
  do {
    res = await get();
    if (mine !== run) return;
    if (!res?.data) break;
    take(res.data);
  } while (pages < wanted && token);
  if (pages === 0) {
    ({ rows, token, pages } = before);
    $('more').hidden = !token;
  } else draw();
  if (!res?.data) await explain(res);
}

async function more() {
  const mine = run;
  const shown = rows.length;
  $('more').disabled = true;
  $('learned-status').textContent = '';
  const res = await get();
  if (mine !== run) return;
  $('more').disabled = false;
  if (!res?.data) return explain(res);
  take(res.data);
  draw();
  $('list').children[shown]?.querySelector('a').focus({ preventScroll: true });
}

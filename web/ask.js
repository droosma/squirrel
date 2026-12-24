// Ask page. A submit searches and asks at once. The URL holds the search (?q=) or the ask (?ask=), so Back returns to
// the results, and a reload of a submitted question opens the stored ask instead of asking again.
import { followAsks, getAsk, listAsks, recallQuestion, renderAnswer, renderEvidence, renderRecentAsks, rerunAsk, startAsk } from './lib/ask.js';
import { connectLive } from './lib/live.js';
import { renderAuthLink, showAuthProblem, startServiceWorker } from './lib/page.js';
import { mountAir } from './lib/scene.js';

const $ = (id) => document.getElementById(id);
const input = $('ask-form').elements.q;
let view = 0; // counts submits, reruns and page loads: a late response of an older one is dropped
let shown = null; // the ask on screen

let listRead = 0; // only the newest read of the recent asks is shown

// A new version of the ask on screen can come from a poll, so the list is read again also without a live message.
const follower = followAsks({
  onAsk: (ask) => {
    const changed = ask.status !== shown?.status;
    show(ask);
    if (changed) refreshRecent();
  },
  onError: fail,
  hidden: () => document.hidden,
});

startServiceWorker();
mountAir(document.querySelector('header'));
renderAuthLink($('auth-link'));
$('ask-form').addEventListener('submit', submit);
$('ask-again').addEventListener('click', again);
window.addEventListener('popstate', load);
connectLive({
  onState: (open) => {
    follower.setLive(open);
    if (open) refreshRecent(); // a socket that reconnects may have missed messages
  },
  onAsk: (message) => { follower.notify(message); refreshRecent(); },
});
load();
refreshRecent();

function reset(question) {
  view++;
  shown = null;
  follower.stop();
  input.value = question;
  $('ask-status').textContent = '';
  $('answer').hidden = true;
  $('evidence').replaceChildren();
  return view;
}

/** Shows what the URL names. */
async function load() {
  const params = new URLSearchParams(location.search);
  const id = params.get('ask');
  const q = params.get('q') ?? '';
  const current = reset(q);
  if (id) {
    try {
      const ask = await getAsk(id);
      if (current !== view) return;
      input.value = ask.question;
      follow(ask);
      if (!ask.evidence) await search(ask.question, current);
    } catch (error) {
      if (current === view) await fail(error);
    }
  } else if (q.trim()) await search(q, current);
  else if (q) $('ask-status').textContent = 'Type a word to search for.';
}

function follow(ask) {
  show(ask);
  follower.follow(ask);
}

function show(ask) {
  shown = ask;
  renderAnswer($('answer-body'), ask);
  $('answer').hidden = false;
  $('ask-again').hidden = false;
  // The answer cites the stored evidence, so it replaces the search result.
  if (ask.evidence) {
    $('ask-status').textContent = '';
    renderEvidence($('evidence'), ask.evidence);
  }
}

async function search(q, current) {
  $('ask-status').textContent = 'Searching...';
  const { result, error } = await recallQuestion(q);
  if (current !== view || shown?.evidence) return;
  $('ask-status').textContent = error?.message ?? '';
  if (result) renderEvidence($('evidence'), result);
  if (error?.status === 401 || error?.status === 403) await showAuthProblem($('banner'));
}

async function submit(event) {
  event.preventDefault();
  const question = input.value;
  history.pushState(null, '', `/ask.html?${new URLSearchParams({ q: question })}`);
  if (!question.trim()) return load();
  const current = reset(question);
  search(question, current);
  await ask(() => startAsk(question), current, { optional: true });
}

async function again() {
  const { id, question } = shown;
  history.pushState(null, '', `/ask.html?${new URLSearchParams({ q: question })}`);
  const current = reset(question);
  search(question, current); // the collection as it is now
  await ask(() => rerunAsk(id), current);
}

/**
 * Starts an ask and shows it. Its URL replaces the ?q= entry of the history. With `optional`, a 404 means a host
 * without asks (D47) and the search stays; without it, the 404 is about the ask on screen.
 */
async function ask(start, current, { optional = false } = {}) {
  try {
    const next = await start();
    if (current === view) {
      history.replaceState(null, '', `/ask.html?ask=${encodeURIComponent(next.id)}`);
      follow(next);
    }
    await refreshRecent();
  } catch (error) {
    if (current !== view) return;
    if (error.status === 404 && optional) return;
    renderAnswer($('answer-body'), { status: 'failed', error: error.status === 404 ? 'This ask does not exist.' : error.message });
    $('answer').hidden = false;
    $('ask-again').hidden = true;
    if (error.status === 401 || error.status === 403) await showAuthProblem($('banner'));
  }
}

/** A stored ask cannot be read. */
async function fail(error) {
  $('ask-status').textContent = error.status === 404 ? 'This ask does not exist.' : error.message;
  if (error.status === 401 || error.status === 403) await showAuthProblem($('banner'));
}

async function refreshRecent() {
  const read = ++listRead;
  try {
    const asks = await listAsks();
    if (read !== listRead) return;
    renderRecentAsks($('recent-asks'), asks);
    $('recent').hidden = asks.length === 0;
  } catch {
    // No list (offline, signed out or a host without asks): the rest of the page works without it.
  }
}

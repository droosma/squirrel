// read.html?id=<item>: a saved article, one word at a time (capture contract v42, lib/speed-read.js), or read aloud (read-aloud.js).
// Every value from the API is set with textContent (D21). The text stays in memory while the page is open.
import { isHttpUrl } from './lib/capture.js';
import { headingOf } from './lib/learnings.js';
import { failureMessage, markDone } from './lib/list-api.js';
import { el, setUpBack, showAuthProblem, startServiceWorker } from './lib/page.js';
import {
  MAX_SPEED, SPEED_STEP, addSeen, clampSpeed, createPlayer, hashOf, lettersOf, minuteWords, nextSentence, previousSentence, readPlace, readSentence, readSettings, readingOf,
  secondsLeft, secondsOf, sentenceStart, speedFor, splitWord, wordsSeen, writePlace, writeSettings,
} from './lib/speed-read.js';
import { setUpAloud } from './read-aloud.js';

const REQUEST = { credentials: 'same-origin', redirect: 'manual' };
const SAVE_EVERY = 20;
const $ = (id) => document.getElementById(id);
const id = new URLSearchParams(location.search).get('id');
const settings = readSettings(localStorage);

let item = null;
let reading = null;
let language = null;
let hash = '';
let player = null;
let at = 0;
let seen = [];
let spent = 0;
let playingSince = null;
let queued = false;
let wakeLock = null;
let words = [];
let marked = null;
let following = true;
let autoTop = 0;
let boxSize = '';

const aloud = setUpAloud({
  place: () => at,
  moved: (index) => {
    at = index;
    save();
  },
  entering: () => {
    pause();
    $('start').hidden = true;
  },
  started: () => {
    if (playingSince === null) playingSince = Date.now();
    keepAwake();
  },
  paused: () => {
    stopClock();
    releaseAwake();
    save();
  },
  spoken: (from, to) => {
    for (let index = from; index < to; index++) seen = addSeen(seen, index);
  },
  ended: () => finish(),
  wordByWord: () => play(at),
});

startServiceWorker();
if (id) $('back').href = `/link.html?id=${encodeURIComponent(id)}`;
setUpBack($('back'));
load();

async function load() {
  const status = $('read-status');
  const gone = 'This item does not exist anymore.';
  if (!id) {
    status.textContent = gone;
    return;
  }
  status.textContent = 'Loading...';
  let responses;
  try {
    const path = `/api/captures/${encodeURIComponent(id)}`;
    responses = await Promise.all([fetch(path, REQUEST), fetch(`${path}/text`, REQUEST)]);
  } catch {
    offline();
    return;
  }
  if (responses.some((res) => res.status === 401 || res.status === 403 || res.type === 'opaqueredirect')) {
    status.textContent = '';
    await showAuthProblem($('banner'));
    return;
  }
  const [itemResponse, textResponse] = responses;
  item = itemResponse.ok ? await itemResponse.json().catch(() => null) : null;
  if (!item) {
    status.textContent = itemResponse.status === 404 ? gone : `Could not load the item (HTTP ${itemResponse.status}).`;
    return;
  }
  const text = textResponse.ok ? await textResponse.json().catch(() => null) : null;
  reading = readingOf(text?.blocks);
  language = text?.language ?? null;
  if (!reading.tokens.length) {
    status.textContent = textResponse.ok || textResponse.status === 404 ? 'This link has no text to read here.' : `Could not load the text (HTTP ${textResponse.status}).`;
    return;
  }
  status.textContent = '';
  hash = hashOf(reading.blocks);
  begin();
  queued = await isQueued();
  if (!$('end').hidden) $('mark-read').hidden = !queued;
}

function offline() {
  const retry = el('button', 'secondary', 'Try again');
  retry.type = 'button';
  retry.addEventListener('click', load);
  $('read-status').replaceChildren('Offline. The text cannot be loaded. ', retry);
}

/** Whether the link is unread in the queue. The item does not say it, so the queue is read; false when that fails. */
async function isQueued() {
  let token = null;
  try {
    do {
      const query = new URLSearchParams({ pageSize: '100' });
      if (token) query.set('continuationToken', token);
      const res = await fetch(`/api/queue?${query}`, REQUEST);
      const body = res.ok ? await res.json() : null;
      if (!body) return false;
      if (body.items.some((entry) => entry.id === id)) return true;
      token = body.continuationToken;
    } while (token);
  } catch { /* offline: no button */ }
  return false;
}

function begin() {
  const title = headingOf(item);
  document.title = `Squirrel: ${title}`;
  $('title').textContent = title;
  $('site').textContent = isHttpUrl(item.url) ? new URL(item.url).hostname.replace(/^www\./, '') : '';
  $('original').hidden = !isHttpUrl(item.url);
  if (isHttpUrl(item.url)) $('original').href = item.url;
  $('read-text').replaceChildren(el('h1', '', title), ...reading.blocks.map(normalBlock));
  $('progress').max = String(reading.tokens.length - 1);
  renderContext();

  const place = readPlace(localStorage, id);
  const same = place?.hash === hash && place.at < reading.tokens.length;
  if (place && !same) writePlace(localStorage, id, null);
  at = same ? sentenceStart(reading.tokens, place.at) : 0;
  seen = same && Array.isArray(place.seen) ? place.seen : [];
  spent = same && Number.isFinite(place.spent) ? place.spent : 0;

  player = createPlayer({
    count: reading.tokens.length,
    secondsFor: (index, shown) => secondsOf(reading.tokens, index, { ...settings, shown }),
    show: (index) => {
      at = index;
      seen = addSeen(seen, index);
      draw();
      if (index % SAVE_EVERY === 0) save();
    },
    end: finish,
  });
  $('settings-open').hidden = false;
  aloud.load({ reading, language, title });
  showStart();
}

function normalBlock({ kind, text }) {
  const tags = { heading: 'h2', item: 'p', quote: 'blockquote', code: 'pre', table: 'pre' };
  return el(tags[kind] ?? 'p', '', text);
}

function showStart() {
  $('start').hidden = false;
  $('begin').textContent = at > 0 ? `Go on reading, ${minuteWords(secondsLeft(reading.tokens, at, settings))} left` : 'Start';
  $('again').hidden = at === 0;
  $('time').textContent = `${minuteWords(secondsLeft(reading.tokens, at, settings))} at ${settings.speed.toLocaleString('en-US')} words a minute`;
}

function play(from = at) {
  aloud.close();
  $('start').hidden = true;
  $('end').hidden = true;
  $('stage').hidden = false;
  followAgain();
  $('read-text').hidden = true;
  if (playingSince === null) playingSince = Date.now();
  document.body.classList.add('playing');
  player.play(from);
  setPlayLabel(true);
  $('word').focus({ preventScroll: true });
  aloud.offer();
  keepAwake();
}

function stopClock() {
  if (playingSince !== null) spent += Date.now() - playingSince;
  playingSince = null;
}

function pause() {
  if (!player?.playing) return;
  player.pause();
  stopClock();
  document.body.classList.remove('playing');
  setPlayLabel(false);
  releaseAwake();
  save();
}

function toggle() {
  if (player.playing) pause();
  else play(reading.tokens[at].notice && at + 1 < reading.tokens.length ? at + 1 : at);
}

function setPlayLabel(playing) {
  $('play').textContent = playing ? 'Pause' : 'Play';
  $('word').setAttribute('aria-label', playing ? 'Pause' : 'Play');
}

function finish() {
  stopClock();
  document.body.classList.remove('playing');
  releaseAwake();
  writePlace(localStorage, id, null);
  const words = wordsSeen(reading.tokens, seen);
  $('stage').hidden = true;
  $('end').hidden = false;
  aloud.offer();
  $('end-words').textContent = readSentence(words, spent / 1000);
  $('mark-read').hidden = !queued;
  $('end-status').textContent = '';
  $('end-words').focus();
  at = 0;
  seen = [];
  spent = 0;
}

function save() {
  if (!$('end').hidden || $('stage').hidden && !aloud.open) return;
  const running = playingSince === null ? 0 : Date.now() - playingSince;
  writePlace(localStorage, id, { hash, at, seconds: secondsLeft(reading.tokens, at, settings), spent: spent + running, seen });
}

function seek(index) {
  followAgain();
  if (player.playing) {
    player.play(index);
    return;
  }
  at = index;
  draw();
  save();
}

function draw() {
  const { tokens } = reading;
  const token = tokens[at];
  const [before, letter, after] = token.notice ? ['', '', ''] : splitWord(token.text);
  const beside = (index) => (settings.around && !token.notice && tokens[index]?.block === token.block ? tokens[index].text : '');
  $('notice').textContent = token.notice ? token.text : '';
  $('before-text').textContent = before;
  $('letter').textContent = letter;
  $('after-text').textContent = after;
  $('previous').textContent = beside(at - 1);
  $('next').textContent = beside(at + 1);
  $('line').classList.toggle('long', !token.notice && lettersOf(token.text) > 16);
  $('line').classList.toggle('head', reading.blocks[token.block].kind === 'heading');
  $('word').dataset.size = settings.size;
  fit();
  $('progress').value = String(at);
  $('speed').textContent = `${settings.speed.toLocaleString('en-US')} words a minute`;
  $('left').textContent = `${minuteWords(secondsLeft(tokens, at, settings))} left`;
  markContext();
}

/** Makes a word that is wider than the screen smaller. The marked letter stays where it is. */
function fit() {
  const line = $('line');
  line.style.fontSize = '';
  const box = $('word').getBoundingClientRect();
  const pivot = $('pivot').getBoundingClientRect();
  const center = pivot.left + pivot.width / 2;
  const margin = box.width * 0.07;
  const half = $('letter').getBoundingClientRect().width / 2;
  const need = (part) => $(part).getBoundingClientRect().width + half;
  const scale = Math.min(1, (center - box.left - margin) / need('before-text'), (box.right - margin - center) / need('after-text'));
  if (scale < 1) line.style.fontSize = `${parseFloat(getComputedStyle(line).fontSize) * scale * 0.98}px`;
}

/** The whole text under the controls. Each word is a span; a block that is not read word by word is one element. */
function renderContext() {
  words = [];
  marked = null;
  $('context').replaceChildren(...reading.blocks.map((block) => {
    const tokens = reading.tokens.slice(block.from, block.to);
    if (tokens[0].notice) return (words[block.from] = el('pre', '', block.text));
    const spans = tokens.map((token, i) => (words[block.from + i] = el('span', 'context-word', token.text)));
    return el(block.kind === 'heading' ? 'h2' : 'p', '', ...spans.flatMap((span) => [span, ' ']));
  }));
}

/** The text stands still until the word leaves the box, then it turns like a page. A scroll of the reader stops that until the word is in view again. */
function markContext() {
  const box = $('context');
  marked?.removeAttribute('aria-current');
  marked = words[at];
  marked.setAttribute('aria-current', 'true');
  noticeScroll();
  boxSize = sizeOf(box);
  const top = marked.offsetTop;
  const line = Math.min(marked.offsetHeight, box.clientHeight - 8);
  if (top >= box.scrollTop && top + line <= box.scrollTop + box.clientHeight) following = true;
  else if (following) box.scrollTop = top - 8;
  if (following) autoTop = box.scrollTop;
}

const sizeOf = (box) => `${box.clientWidth}x${box.clientHeight}`;

/** A place that the page did not set is a scroll of the reader, unless the box changed its size: that can move it too. */
function noticeScroll() {
  const box = $('context');
  if (sizeOf(box) === boxSize && Math.abs(box.scrollTop - autoTop) > 2) following = false;
}

/** A control or a tap on a word: the text goes with the word again. */
function followAgain() {
  following = true;
  autoTop = $('context').scrollTop;
}

async function keepAwake() {
  try {
    const lock = await navigator.wakeLock?.request('screen');
    if (!lock) return;
    if (!player.playing && !aloud.playing || wakeLock) await lock.release();
    else wakeLock = lock;
    lock.addEventListener?.('release', () => { if (wakeLock === lock) wakeLock = null; });
  } catch { /* no wake lock on this device or in this state */ }
}

function releaseAwake() {
  wakeLock?.release().catch(() => {});
  wakeLock = null;
}

function changed() {
  writeSettings(localStorage, settings);
  if (!reading?.tokens.length) return;
  if (!$('start').hidden) showStart();
  else if (!$('stage').hidden) {
    draw();
    save();
  }
}

function setSpeed(speed) {
  settings.speed = clampSpeed(speed);
  followAgain();
  changed();
}

function openSettings() {
  pause();
  for (const radio of document.querySelectorAll('input[name="size"]')) radio.checked = radio.value === settings.size;
  $('around').checked = settings.around;
  $('pauses').checked = settings.pauses;
  $('finish-status').textContent = '';
  $('settings').showModal();
}

function finishIn() {
  const minutes = Number($('minutes').value);
  const status = $('finish-status');
  if (!(minutes > 0)) {
    status.textContent = 'Give a number of minutes.';
    return;
  }
  const from = $('end').hidden ? at : 0;
  const speed = speedFor(reading.tokens, from, minutes, settings);
  if (speed === null) {
    status.textContent = `That needs more than ${MAX_SPEED.toLocaleString('en-US')} words a minute. The speed stays as it was.`;
    return;
  }
  setSpeed(speed);
  status.textContent = `${speed.toLocaleString('en-US')} words a minute: ${minuteWords(secondsLeft(reading.tokens, from, settings))}.`;
}

$('begin').addEventListener('click', () => play());
$('again').addEventListener('click', () => {
  writePlace(localStorage, id, null);
  at = 0;
  seen = [];
  spent = 0;
  play();
});
$('play').addEventListener('click', toggle);
$('word').addEventListener('click', toggle);
$('slower').addEventListener('click', () => setSpeed(settings.speed - SPEED_STEP));
$('faster').addEventListener('click', () => setSpeed(settings.speed + SPEED_STEP));
$('sentence-back').addEventListener('click', () => seek(previousSentence(reading.tokens, at)));
$('sentence-next').addEventListener('click', () => seek(nextSentence(reading.tokens, at)));
$('progress').addEventListener('input', () => seek(Number($('progress').value)));
$('context').addEventListener('click', (event) => {
  const index = words.indexOf(event.target);
  if (index >= 0) play(index);
});
$('context').addEventListener('scroll', noticeScroll);
new ResizeObserver(() => {
  if (marked && !$('stage').hidden) markContext();
}).observe($('context'));
$('settings-open').addEventListener('click', openSettings);
$('finish').addEventListener('click', finishIn);
$('minutes').addEventListener('keydown', (event) => {
  if (event.key !== 'Enter') return;
  event.preventDefault();
  finishIn();
});
$('around').addEventListener('change', () => { settings.around = $('around').checked; changed(); });
$('pauses').addEventListener('change', () => { settings.pauses = $('pauses').checked; changed(); });
for (const radio of document.querySelectorAll('input[name="size"]')) {
  radio.addEventListener('change', () => { settings.size = radio.value; changed(); });
}

$('as-text').addEventListener('click', (event) => {
  event.preventDefault();
  $('read-text').hidden = false;
  $('read-text').focus();
});

$('mark-read').addEventListener('click', async () => {
  $('mark-read').disabled = true;
  $('end-status').textContent = '';
  const result = await markDone(id);
  $('mark-read').disabled = false;
  if (result.ok) {
    queued = false;
    $('mark-read').hidden = true;
    $('end-status').textContent = 'Marked as read.';
    return;
  }
  $('end-status').textContent = failureMessage(result, 'Not marked');
  if (result.status === 401 || result.status === 403) await showAuthProblem($('banner'));
});

document.addEventListener('keydown', (event) => {
  if (!player || $('stage').hidden && $('start').hidden || $('settings').open || event.ctrlKey || event.metaKey || event.altKey) return;
  if (event.key === ' ') {
    if (event.target.closest('button, a') || !$('read-text').hidden) return;
    event.preventDefault();
    if ($('start').hidden) toggle();
    else play();
  } else if (!$('stage').hidden && (event.key === 'ArrowLeft' || event.key === 'ArrowRight')) {
    event.preventDefault();
    seek((event.key === 'ArrowLeft' ? previousSentence : nextSentence)(reading.tokens, at));
  }
});

document.addEventListener('visibilitychange', () => {
  if (document.visibilityState === 'hidden') pause();
});
addEventListener('pagehide', () => {
  pause();
  if (player) save();
});
addEventListener('resize', () => {
  if (player && !$('stage').hidden) fit();
});

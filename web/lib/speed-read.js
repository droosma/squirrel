// The speed reader (read.html): the words of a reading version, the time of each word, the marked letter and the place.
// Everything here is pure; the page gives the storage, the clock and the timers.

export const MIN_SPEED = 100;
export const MAX_SPEED = 1000;
export const SPEED_STEP = 25;
export const SIZES = ['small', 'normal', 'large'];
export const DEFAULTS = { speed: 300, size: 'normal', around: true, pauses: true };

const NOTICES = { code: 'Example code, tap to see it', table: 'A table, tap to see it', caption: 'A caption, tap to see it' };
const NOTICE_SECONDS = 1;
const HEADING_BEATS = 2;
const RAMP_WORDS = 10;

const CONTENT = /[\p{L}\p{N}\p{Extended_Pictographic}]/u;
const ADDRESS = /^([("'“‘]*)((?:https?:\/\/|www\.)\S+?)([.,;:!?)"'”’]*)$/i;
const CLOSERS = '["\'”’»)\\]]*';
const SENTENCE_END = new RegExp(`[.!?…]${CLOSERS}$`, 'u');
const CLAUSE_END = new RegExp(`[,;:]${CLOSERS}$`, 'u');
const ABBREVIATIONS = new Set(['e.g', 'i.e', 'etc', 'vs', 'mr', 'mrs', 'ms', 'dr', 'prof', 'st', 'cf', 'approx', 'incl', 'jr', 'sr', 'inc', 'ltd', 'bijv', 'bv', 'o.a', 'd.w.z', 'm.a.w', 'nr', 'ca', 'dhr', 'mevr', 'ir', 'ing']);

const segmenter = new Intl.Segmenter(undefined, { granularity: 'grapheme' });
const graphemes = (text) => Array.from(segmenter.segment(text), (part) => part.segment);

// Where the content of a word begins and ends, without the punctuation around it.
function coreOf(chars) {
  const first = chars.findIndex((c) => CONTENT.test(c));
  if (first < 0) return [0, chars.length];
  let end = chars.length;
  while (!CONTENT.test(chars[end - 1])) end--;
  return [first, end];
}

export function lettersOf(word) {
  const [first, end] = coreOf(graphemes(word));
  return end - first;
}

const pivotIndex = (letters) => (letters <= 1 ? 0 : letters <= 5 ? 1 : letters <= 9 ? 2 : letters <= 13 ? 3 : 4);

/** The word in three parts: before the marked letter, the marked letter, and the rest. */
export function splitWord(word) {
  const chars = graphemes(word);
  const [first, end] = coreOf(chars);
  const at = first + pivotIndex(end - first);
  return [chars.slice(0, at).join(''), chars[at] ?? '', chars.slice(at + 1).join('')];
}

function siteName(word) {
  const [, open, address, close] = ADDRESS.exec(word) ?? [];
  if (!address) return word;
  try {
    return `${open}${new URL(/^www\./i.test(address) ? `https://${address}` : address).hostname.replace(/^www\./, '')}${close}`;
  } catch {
    return word;
  }
}

const isAmount = (word) => /\p{N}/u.test(word ?? '');

function wordsIn(text) {
  const words = [];
  let lead = '';
  const raws = String(text ?? '').split(/\s+/u).flatMap((w) => w.split(/(?<=[—–])(?=[\p{L}\p{N}])/u)).filter(Boolean);
  const closesAmount = (sign, at) => isAmount(words.at(-1)) && (/[.!?…,;:]/u.test(sign) || !isAmount(raws.slice(at + 1).find((w) => CONTENT.test(w))));
  raws.forEach((raw, at) => {
    if (CONTENT.test(raw)) {
      words.push(lead + siteName(raw));
      lead = '';
    } else if (words.length && (!/\p{Sc}/u.test(raw) || closesAmount(raw, at))) words[words.length - 1] += ` ${raw}`;
    else lead += `${raw} `;
  });
  if (lead && words.length) words[words.length - 1] += ` ${lead.trimEnd()}`;
  return words;
}

function endsSentence(word, next) {
  if (!SENTENCE_END.test(word)) return false;
  const bare = word.replace(new RegExp(`${CLOSERS}$`, 'u'), '');
  if (!bare.endsWith('.')) return true;
  const stem = bare.slice(0, -1).replace(/^[^\p{L}\p{N}]+/u, '');
  if (/^\p{L}$/u.test(stem) || ABBREVIATIONS.has(stem.toLowerCase()) && stem.toLowerCase() !== 'etc') return false;
  return !/^\p{Ll}/u.test(next ?? '');
}

/**
 * The reading of the blocks of a reading version: one token for each word, and one for each block that is not read
 * word by word. `blocks` keeps the source blocks, with the range of their tokens.
 */
export function readingOf(source) {
  const tokens = [];
  const blocks = [];
  for (const block of source ?? []) {
    const text = String(block?.text ?? '');
    const notice = Object.hasOwn(NOTICES, block?.kind);
    const words = notice ? [NOTICES[block.kind]] : wordsIn(text);
    if (!text.trim() || !words.length) continue;
    const heading = block.kind === 'heading';
    const from = tokens.length;
    let sentenceStart = true;
    words.forEach((word, i) => {
      const last = i === words.length - 1;
      const sentence = !notice && (last || endsSentence(word, words[i + 1]));
      tokens.push({
        text: word, block: blocks.length, notice, sentenceStart, blockEnd: last, headingStart: heading && i === 0, headingEnd: heading && last,
        stop: notice ? null : endsSentence(word, words[i + 1]) ? 'sentence' : CLAUSE_END.test(word) ? 'clause' : null,
      });
      sentenceStart = sentence || notice;
    });
    blocks.push({ kind: block.kind, text, from, to: tokens.length });
  }
  return { tokens, blocks, words: tokens.filter((t) => !t.notice).length };
}

/** The time of a word in units of 60 / speed seconds. */
export function beatsOf(tokens, at, { pauses = true } = {}) {
  const token = tokens[at];
  let beats = lettersOf(token.text) > 8 ? 1.3 : 1;
  if (token.blockEnd) beats *= 3;
  else if (pauses && token.stop === 'sentence') beats *= 2.2;
  else if (pauses && token.stop === 'clause') beats *= 1.6;
  if (token.headingEnd) beats += HEADING_BEATS;
  if (tokens[at + 1]?.headingStart) beats += HEADING_BEATS;
  return beats;
}

const ramp = (shown) => (shown < RAMP_WORDS ? 2 - shown / RAMP_WORDS : 1);

/** The seconds of one word; `shown` counts the words since the start or the last pause. */
export function secondsOf(tokens, at, { speed, pauses, shown = RAMP_WORDS }) {
  if (tokens[at].notice) return NOTICE_SECONDS;
  return (beatsOf(tokens, at, { pauses }) * ramp(shown) * 60) / speed;
}

const totals = new WeakMap();

function totalsOf(tokens, pauses) {
  if (!totals.has(tokens)) totals.set(tokens, new Map());
  const kept = totals.get(tokens);
  if (!kept.has(pauses)) {
    const beats = new Float64Array(tokens.length + 1);
    const fixed = new Float64Array(tokens.length + 1);
    for (let at = tokens.length - 1; at >= 0; at--) {
      const { notice } = tokens[at];
      beats[at] = beats[at + 1] + (notice ? 0 : beatsOf(tokens, at, { pauses }));
      fixed[at] = fixed[at + 1] + (notice ? NOTICE_SECONDS : 0);
    }
    kept.set(pauses, { beats, fixed });
  }
  return kept.get(pauses);
}

// The time from a word to the end: a part that the speed changes, and a part that it does not.
function timeFrom(tokens, from, pauses = true) {
  const sums = totalsOf(tokens, pauses);
  const ramped = Math.min(tokens.length, from + RAMP_WORDS);
  let beats = sums.beats[ramped];
  for (let at = from; at < ramped; at++) {
    if (!tokens[at].notice) beats += beatsOf(tokens, at, { pauses }) * ramp(at - from);
  }
  return { beats, fixed: sums.fixed[from] };
}

export function secondsLeft(tokens, from, { speed, pauses }) {
  const { beats, fixed } = timeFrom(tokens, from, pauses);
  return (beats * 60) / speed + fixed;
}

/** The speed that ends the text in `minutes`, or null when that needs more than the highest speed. */
export function speedFor(tokens, from, minutes, { pauses }) {
  const { beats, fixed } = timeFrom(tokens, from, pauses);
  const free = minutes * 60 - fixed;
  if (!(free > 0)) return beats === 0 && free === 0 ? MIN_SPEED : null;
  const speed = Math.ceil((beats * 60) / free - 1e-9);
  return speed > MAX_SPEED ? null : Math.max(MIN_SPEED, speed);
}

export const clampSpeed = (speed) => Math.min(MAX_SPEED, Math.max(MIN_SPEED, speed));

export function sentenceStart(tokens, at) {
  let i = at;
  while (i > 0 && !tokens[i].sentenceStart) i--;
  return i;
}

/** Arrow left: the start of this sentence, or of the one before when the reader is at the start already. */
export function previousSentence(tokens, at) {
  const start = sentenceStart(tokens, at);
  return at - start <= 1 && start > 0 ? sentenceStart(tokens, start - 1) : start;
}

export function nextSentence(tokens, at) {
  let i = at + 1;
  while (i < tokens.length && !tokens[i].sentenceStart) i++;
  return Math.min(i, tokens.length - 1);
}

/** A number that changes when the text changes. */
export function hashOf(blocks) {
  let hash = 0x811c9dc5;
  for (const { kind, text } of blocks) {
    for (const char of `${kind}\u0000${text}\u0000`) hash = Math.imul(hash ^ char.codePointAt(0), 0x01000193) >>> 0;
  }
  return hash.toString(16);
}

const SETTINGS_KEY = 'squirrel.read.settings';
const placeKey = (id) => `squirrel.read.place.${id}`;

function stored(storage, key) {
  try {
    const value = JSON.parse(storage.getItem(key));
    return value && typeof value === 'object' ? value : null;
  } catch {
    return null;
  }
}

export function readSettings(storage) {
  const value = stored(storage, SETTINGS_KEY) ?? {};
  return {
    speed: Number.isFinite(value.speed) ? clampSpeed(Math.round(value.speed)) : DEFAULTS.speed,
    size: SIZES.includes(value.size) ? value.size : DEFAULTS.size,
    around: typeof value.around === 'boolean' ? value.around : DEFAULTS.around,
    pauses: typeof value.pauses === 'boolean' ? value.pauses : DEFAULTS.pauses,
  };
}

export function writeSettings(storage, settings) {
  try {
    storage.setItem(SETTINGS_KEY, JSON.stringify(settings));
  } catch { /* a full or closed storage: the settings last as long as the page */ }
}

/** The place in a link: { hash, at, seconds (left), spent (ms), seen (ranges of tokens) }, or null. */
export function readPlace(storage, id) {
  const place = stored(storage, placeKey(id));
  return place && Number.isInteger(place.at) && place.at > 0 ? place : null;
}

export function writePlace(storage, id, place) {
  try {
    if (place && place.at > 0) storage.setItem(placeKey(id), JSON.stringify(place));
    else storage.removeItem(placeKey(id));
  } catch { /* the place is then not kept */ }
}

export const minutesOf = (seconds) => Math.max(1, Math.round(seconds / 60));
export const minuteWords = (seconds) => `${minutesOf(seconds).toLocaleString('en-US')} ${minutesOf(seconds) === 1 ? 'minute' : 'minutes'}`;

/** The sentence at the end: the words that were seen, and the time from one minute on. */
export function readSentence(words, seconds) {
  const count = `${words.toLocaleString('en-US')} ${words === 1 ? 'word' : 'words'}`;
  return seconds < 60 ? `You read ${count}` : `You read ${count} in ${minuteWords(seconds)}`;
}

/** The text of the button on the page of a link and in the queue. */
export function readLabel(storage, id) {
  const place = readPlace(storage, id);
  return place ? `Go on reading, ${minuteWords(place.seconds ?? 0)} left` : 'Speed read';
}

export const readHref = (id) => `/read.html?id=${encodeURIComponent(id)}`;

/** Adds a token to the ranges [from, to) of the tokens that were shown. */
export function addSeen(ranges, at) {
  const all = [...ranges, [at, at + 1]].sort((a, b) => a[0] - b[0]);
  const merged = [];
  for (const [from, to] of all) {
    const last = merged.at(-1);
    if (last && from <= last[1]) last[1] = Math.max(last[1], to);
    else merged.push([from, to]);
  }
  return merged;
}

export function wordsSeen(tokens, ranges) {
  return ranges.reduce((sum, [from, to]) => sum + tokens.slice(from, to).filter((t) => !t.notice).length, 0);
}

/**
 * Shows one token after the other. Each one has its own due time, so a late timer does not slow the reading down.
 * `secondsFor(at, shown)` is the time of a token; `show(at)` draws it; `end()` runs after the last one.
 */
export function createPlayer({ count, secondsFor, show, end, now = () => Date.now(), later = (run, ms) => setTimeout(run, ms), cancel = (timer) => clearTimeout(timer) }) {
  let at = 0;
  let shown = 0;
  let due = 0;
  let timer = null;
  const step = () => {
    show(at);
    due += secondsFor(at, shown++) * 1000;
    if (now() - due > 1000) due = now();
    timer = later(next, Math.max(0, due - now()));
  };
  const next = () => {
    if (at + 1 >= count) {
      timer = null;
      end();
      return;
    }
    at++;
    step();
  };
  return {
    play(from) {
      cancel(timer);
      at = from;
      shown = 0;
      due = now();
      step();
    },
    pause() {
      cancel(timer);
      timer = null;
    },
    get playing() {
      return timer !== null;
    },
  };
}

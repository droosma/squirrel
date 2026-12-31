import { test } from 'node:test';
import assert from 'node:assert/strict';
import {
  addSeen, beatsOf, createPlayer, hashOf, nextSentence, previousSentence, readLabel, readPlace, readSentence, readSettings, readingOf, secondsLeft, secondsOf, sentenceStart,
  speedFor, splitWord, wordsSeen, writePlace, writeSettings,
} from '../lib/speed-read.js';

const paragraph = (text) => ({ kind: 'paragraph', text });
const words = (reading) => reading.tokens.map((t) => t.text);
const storage = () => {
  const map = new Map();
  return { getItem: (k) => map.get(k) ?? null, setItem: (k, v) => map.set(k, String(v)), removeItem: (k) => map.delete(k) };
};
const plain = (count) => readingOf([paragraph(Array.from({ length: count }, () => 'word').join(' '))]).tokens;

test('an English text: the words of each block, and where its sentences and pauses are', () => {
  const reading = readingOf([{ kind: 'heading', text: 'Why hooks' }, paragraph('First, a hook runs. It costs 0.27 euro; e.g. Mr. J. Doe pays.'), { kind: 'quote', text: 'Done!"' }]);
  assert.deepEqual(words(reading), ['Why', 'hooks', 'First,', 'a', 'hook', 'runs.', 'It', 'costs', '0.27', 'euro;', 'e.g.', 'Mr.', 'J.', 'Doe', 'pays.', 'Done!"']);
  assert.equal(reading.words, 16);
  assert.deepEqual(reading.tokens.filter((t) => t.sentenceStart).map((t) => t.text), ['Why', 'First,', 'It', 'Done!"']);
  assert.deepEqual(reading.tokens.filter((t) => t.stop).map((t) => [t.text, t.stop]), [['First,', 'clause'], ['runs.', 'sentence'], ['euro;', 'clause'], ['pays.', 'sentence'], ['Done!"', 'sentence']]);
});

test('a Dutch text: abbreviations do not end a sentence, "enz." before a small letter neither', () => {
  const reading = readingOf([paragraph('Dat kost bijv. € 5, d.w.z. weinig, o.a. appels enz. en peren. Klaar?')]);
  assert.deepEqual(words(reading), ['Dat', 'kost', 'bijv.', '€ 5,', 'd.w.z.', 'weinig,', 'o.a.', 'appels', 'enz.', 'en', 'peren.', 'Klaar?']);
  assert.deepEqual(reading.tokens.filter((t) => t.sentenceStart).map((t) => t.text), ['Dat', 'Klaar?']);
});

test('a currency sign after the amount stays with the amount, also at the end of a sentence or a block', () => {
  const read = (text) => words(readingOf([paragraph(text)]));
  assert.deepEqual(read('It costs 5 €.'), ['It', 'costs', '5 €.']);
  assert.deepEqual(read('It costs 5 €. Then'), ['It', 'costs', '5 €.', 'Then']);
  assert.deepEqual(read('Pay 5 € now'), ['Pay', '5 €', 'now']);
  assert.deepEqual(read('5 €. 10 came'), ['5 €.', '10', 'came']);
  assert.deepEqual(read('From 5 € 10'), ['From', '5', '€ 10']);
  assert.deepEqual(read('in the currency €'), ['in', 'the', 'currency €']);
  assert.deepEqual(read('€'), []);
  assert.equal(readingOf([paragraph('It costs 5 €. Then')]).tokens[2].stop, 'sentence');
});

test('the time left is the sum of the times of the words that are left', () => {
  const { tokens } = readingOf([paragraph('One, two. '.repeat(12)), { kind: 'code', text: 'x' }, paragraph('more words here')]);
  for (const pauses of [true, false]) {
    for (let from = 0; from <= tokens.length; from++) {
      const sum = tokens.slice(from).reduce((total, _, i) => total + secondsOf(tokens, from + i, { speed: 300, pauses, shown: i }), 0);
      assert.ok(Math.abs(secondsLeft(tokens, from, { speed: 300, pauses }) - sum) < 1e-9, `${from} ${pauses}`);
    }
  }
});

test('a full stop after a number ends the sentence', () => {
  assert.equal(readingOf([paragraph('It is 0.27. Then')]).tokens[2].stop, 'sentence');
});

test('the time of a word: long words, commas, sentence ends and paragraph ends; headings get a pause around them', () => {
  const { tokens } = readingOf([paragraph('a extraordinary b, c! end'), { kind: 'heading', text: 'Title' }, paragraph('after')]);
  const beats = (pauses) => tokens.map((_, i) => Math.round(beatsOf(tokens, i, { pauses }) * 100) / 100);
  assert.deepEqual(beats(true), [1, 1.3, 1.6, 2.2, 5, 5, 3]);
  assert.deepEqual(beats(false), [1, 1.3, 1, 1, 5, 5, 3]);
});

test('the first ten words after a start are slower', () => {
  const tokens = plain(30);
  const at = (shown) => secondsOf(tokens, 0, { speed: 300, shown });
  assert.ok(Math.abs(at(0) - 0.4) < 1e-9);
  assert.ok(Math.abs(at(5) - 0.3) < 1e-9);
  assert.ok(Math.abs(at(10) - 0.2) < 1e-9);
});

test('code, tables and captions are one notice of one second, at each speed', () => {
  const reading = readingOf([paragraph('see'), { kind: 'code', text: 'a = 1\nb = 2' }, { kind: 'table', text: 'x | y' }, { kind: 'caption', text: 'A cat' }, { kind: 'odd', text: 'kept' }]);
  assert.deepEqual(words(reading), ['see', 'Example code, tap to see it', 'A table, tap to see it', 'A caption, tap to see it', 'kept']);
  assert.equal(reading.words, 2);
  assert.equal(secondsOf(reading.tokens, 1, { speed: 100 }), 1);
  assert.equal(secondsOf(reading.tokens, 1, { speed: 1000, shown: 0 }), 1);
});

test('the marked letter by the length of the word, without the punctuation around it', () => {
  const marked = (word) => splitWord(word)[1];
  for (const [length, index] of [[1, 0], [2, 1], [5, 1], [6, 2], [9, 2], [10, 3], [13, 3], [14, 4], [30, 4]]) {
    const word = 'abcdefghijklmnopqrstuvwxyzABCD'.slice(0, length);
    assert.deepEqual(splitWord(word), [word.slice(0, index), word[index], word.slice(index + 1)], `${length} letters`);
  }
  assert.equal(marked('(hello),'), 'e');
  assert.deepEqual(splitWord('👩‍👩‍👧ab'), ['👩‍👩‍👧', 'a', 'b']);
  assert.deepEqual(splitWord('—'), ['', '—', '']);
});

test('a web address shows as its site name, and loose punctuation stays with its word', () => {
  assert.deepEqual(words(readingOf([paragraph('— see (https://www.example.com/a/b?c=1), or www.test.org. Yes – no—maybe 🎉')])),
    ['— see', '(example.com),', 'or', 'test.org.', 'Yes –', 'no—', 'maybe', '🎉']);
  assert.deepEqual(words(readingOf([paragraph('http://[bad')])), ['http://[bad']);
});

test('no paragraphs, one word, empty blocks and no blocks', () => {
  assert.equal(readingOf(undefined).tokens.length, 0);
  assert.equal(readingOf([paragraph('  '), paragraph('...')]).tokens.length, 0);
  assert.equal(readingOf([{ kind: 'heading', text: 'Only a heading' }]).words, 3);
  const one = readingOf([paragraph('Hi')]).tokens;
  assert.equal(one.length, 1);
  assert.equal(nextSentence(one, 0), 0);
  assert.equal(previousSentence(one, 0), 0);
});

test('50,000 words are read in one go', () => {
  const reading = readingOf(Array.from({ length: 500 }, () => paragraph('Some words make a sentence here, and then some more. '.repeat(10))));
  assert.equal(reading.words, 50000);
  assert.ok(secondsLeft(reading.tokens, 0, { speed: 300 }) > 10000);
  assert.ok(speedFor(reading.tokens, 0, 150, {}) > 300);
});

test('back to the start of a sentence, or to the one before; next sentence', () => {
  const { tokens } = readingOf([paragraph('One two three. Four five six.')]);
  assert.equal(sentenceStart(tokens, 5), 3);
  assert.equal(previousSentence(tokens, 5), 3);
  assert.equal(previousSentence(tokens, 4), 0);
  assert.equal(previousSentence(tokens, 3), 0);
  assert.equal(nextSentence(tokens, 1), 3);
  assert.equal(nextSentence(tokens, 4), 5);
});

test('"finish in" gives a speed that ends the text in that time, pauses included, or none', () => {
  const tokens = readingOf(Array.from({ length: 100 }, () => paragraph(`${'word, and more words. '.repeat(10)}`))).tokens;
  const speed = speedFor(tokens, 0, 20, { pauses: true });
  const seconds = secondsLeft(tokens, 0, { speed, pauses: true });
  assert.ok(seconds <= 1200 && seconds > 1190, `${speed}: ${seconds}`);
  assert.equal(speedFor(tokens, 0, 1, { pauses: true }), null);
  assert.equal(speedFor(tokens, 0, 10_000, { pauses: true }), 100);
  const code = readingOf([{ kind: 'code', text: 'x' }]).tokens;
  assert.equal(speedFor(code, 0, 1 / 60, {}), 100);
  assert.equal(speedFor(code, 0, 1 / 120, {}), null);
});

test('with a test clock, 300 words a minute gives 300 words in a minute, apart from the pauses', () => {
  const tokens = plain(1000);
  let clock = 0;
  let waiting = null;
  const shown = [];
  let ended = 0;
  const player = createPlayer({
    count: tokens.length,
    secondsFor: (at, n) => secondsOf(tokens, at, { speed: 300, shown: n }),
    show: (at) => shown.push({ at, time: clock }),
    end: () => { ended += 1; },
    now: () => clock,
    later: (run, ms) => { waiting = { run, due: clock + ms }; return waiting; },
    cancel: () => { waiting = null; },
  });
  const runTo = (limit) => {
    while (waiting && waiting.due <= limit) {
      const { run, due } = waiting;
      waiting = null;
      clock = due + 7; // each timer is late, as in a browser
      run();
    }
  };
  player.play(0);
  runTo(10_000);
  const from = shown.at(-1);
  runTo(from.time + 60_000);
  assert.equal(shown.at(-1).at - from.at, 300);
  player.pause();
  assert.equal(player.playing, false);
  player.play(998);
  assert.equal(player.playing, true);
  clock += 30_000; // a throttled tab: no burst of words afterwards
  runTo(clock + 2000);
  assert.equal(ended, 1);
  assert.equal(player.playing, false);
});

test('the place and the settings are kept, and bad stored values give the defaults', () => {
  const store = storage();
  assert.equal(readLabel(store, 'a'), 'Speed read');
  writePlace(store, 'a', { hash: 'h', at: 5, seconds: 720 });
  assert.equal(readLabel(store, 'a'), 'Go on reading, 12 minutes left');
  writePlace(store, 'a', { at: 5, seconds: 20 });
  assert.equal(readLabel(store, 'a'), 'Go on reading, 1 minute left');
  writePlace(store, 'a', { at: 0 });
  assert.equal(readPlace(store, 'a'), null);
  store.setItem('squirrel.read.place.a', '{bad');
  assert.equal(readPlace(store, 'a'), null);
  assert.deepEqual(readSettings(store), { speed: 300, size: 'normal', around: true, pauses: true });
  writeSettings(store, { speed: 5000, size: 'large', around: false, pauses: false });
  assert.deepEqual(readSettings(store), { speed: 1000, size: 'large', around: false, pauses: false });
  const full = { getItem: () => null, setItem: () => { throw new Error('full'); }, removeItem: () => {} };
  writeSettings(full, {});
  writePlace(full, 'a', { at: 2 });
});

test('the hash changes with the text, and only the words that were shown are counted', () => {
  assert.notEqual(hashOf([paragraph('a b')]), hashOf([paragraph('a c')]));
  assert.equal(hashOf([paragraph('a b')]), hashOf([paragraph('a b')]));
  let seen = [];
  for (const at of [0, 1, 2, 1, 5]) seen = addSeen(seen, at);
  assert.deepEqual(seen, [[0, 3], [5, 6]]);
  assert.equal(wordsSeen(plain(10), seen), 4);
});

test('the sentence at the end has a time only from one minute on, in whole minutes', () => {
  assert.equal(readSentence(1, 0), 'You read 1 word');
  assert.equal(readSentence(6, 4), 'You read 6 words');
  assert.equal(readSentence(200, 59), 'You read 200 words');
  assert.equal(readSentence(200, 60), 'You read 200 words in 1 minute');
  assert.equal(readSentence(400, 89), 'You read 400 words in 1 minute');
  assert.equal(readSentence(400, 91), 'You read 400 words in 2 minutes');
  assert.equal(readSentence(12000, 2400), 'You read 12,000 words in 40 minutes');
});

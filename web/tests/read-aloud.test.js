import { test } from 'node:test';
import assert from 'node:assert/strict';
import {
  clampRate, createSpeaker, hasDeviceVoice, nextSpoken, pickVoice, previousSpoken, readAloudSettings, tokenAt, utteranceOf,
  voiceChoices, writeAloudSettings,
} from '../lib/read-aloud.js';
import { readingOf } from '../lib/speed-read.js';

const voice = (voiceURI, lang, localService = true, isDefault = false) => ({ voiceURI, name: voiceURI, lang, localService, default: isDefault });
const VOICES = [voice('en-a', 'en-US'), voice('en-b', 'en-GB', true, true), voice('en-cloud', 'en-US', false), voice('nl-cloud', 'nl-NL', false)];

const { tokens } = readingOf([
  { kind: 'heading', text: 'A title' },
  { kind: 'paragraph', text: 'One two. Three four.' },
  { kind: 'code', text: 'rm -rf /' },
  { kind: 'paragraph', text: 'Five.' },
]);

test('the voices of the language, the ones on the device first; a remote one is never chosen by itself', () => {
  assert.deepEqual(voiceChoices(VOICES, 'en').local.map((v) => v.voiceURI), ['en-a', 'en-b']);
  assert.deepEqual(voiceChoices(VOICES, 'en').remote.map((v) => v.voiceURI), ['en-cloud']);
  assert.deepEqual(voiceChoices(VOICES, 'en').other, []);
  assert.equal(pickVoice(VOICES, 'en-US').voiceURI, 'en-b');
  assert.equal(pickVoice(VOICES, null).voiceURI, 'en-b');
  assert.equal(pickVoice(VOICES, 'en', 'en-cloud').voiceURI, 'en-cloud');
  assert.equal(pickVoice(VOICES, 'nl'), null);
  assert.deepEqual(voiceChoices(VOICES, 'nl').other.map((v) => v.voiceURI), ['en-a', 'en-b']);
  assert.equal(pickVoice(VOICES, 'nl', 'en-a').voiceURI, 'en-a');
  assert.equal(hasDeviceVoice(VOICES), true);
  assert.equal(hasDeviceVoice([voice('x', 'en', false)]), false);
});

test('the speed stays between 0.75 and 2.5 in steps of 0.05, and is kept', () => {
  assert.deepEqual([0.1, 1.12, 9, NaN].map(clampRate), [0.75, 1.1, 2.5, 1]);
  const kept = new Map();
  const storage = { getItem: (k) => kept.get(k) ?? null, setItem: (k, v) => kept.set(k, v) };
  writeAloudSettings(storage, { rate: 1.45, voices: { en: 'en-a' } });
  assert.deepEqual(readAloudSettings(storage), { rate: 1.45, voices: { en: 'en-a' } });
  storage.setItem('squirrel.read.aloud', '{');
  assert.deepEqual(readAloudSettings(storage), { rate: 1, voices: {} });
});

test('a place in the spoken text is a token; the sentences pass over code', () => {
  const { text, starts } = utteranceOf(tokens, 2, 4);
  assert.equal(text, 'One two.');
  assert.deepEqual([0, 3, 4, 7].map((at) => tokenAt(starts, 2, at)), [2, 2, 3, 3]);
  assert.equal(nextSpoken(tokens, 4), 7);
  assert.equal(previousSpoken(tokens, 7), 4);
  assert.equal(nextSpoken(tokens, 7), 7);
});

function setup({ voice: chosen = () => VOICES[0] } = {}) {
  const said = [];
  const events = [];
  const timers = [];
  const synth = { speaking: false, pending: false, speak: (u) => { said.push(u); synth.speaking = true; }, cancel: () => { synth.speaking = false; } };
  const speaker = createSpeaker({
    tokens,
    synth,
    Utterance: class { constructor(text) { this.text = text; } },
    voice: chosen,
    rate: () => 2,
    sentence: (from) => events.push(['sentence', from]),
    word: (at) => events.push(['word', at]),
    spoken: (from, to) => events.push(['spoken', from, to]),
    end: () => events.push(['end']),
    fail: () => events.push(['fail']),
    later: (run, ms) => { const timer = { run, ms }; timers.push(timer); return timer; },
    cancel: (timer) => { if (timer) timer.run = () => {}; },
  });
  const tick = (ms) => { const at = timers.findIndex((t) => t.ms === ms); timers.splice(at, 1)[0].run(); };
  return { said, events, timers, synth, speaker, tick };
}

test('sentence by sentence, with a pause around a heading, without the code, to the end', () => {
  const { said, events, speaker, tick } = setup();
  speaker.play(0);
  assert.equal(said[0].text, 'A title');
  assert.deepEqual([said[0].rate, said[0].lang], [2, 'en-US']);
  said[0].onboundary({ name: 'sentence', charIndex: 0 });
  said[0].onboundary({ name: 'word', charIndex: 2 });
  said[0].onend();
  assert.equal(said.length, 1);
  tick(350);
  said[1].onend();
  said[2].onend();
  said[3].onend();
  assert.deepEqual(said.map((u) => u.text), ['A title', 'One two.', 'Three four.', 'Five.']);
  assert.deepEqual(events.filter(([name]) => name === 'word'), [['word', 1]]);
  assert.deepEqual(events.at(-1), ['end']);
  assert.equal(speaker.playing, false);
});

test('a voice that errs or goes silent stops with a message; an old utterance changes nothing', () => {
  const { said, events, synth, speaker, tick } = setup();
  speaker.play(2);
  speaker.pause();
  said[0].onend();
  said[0].onerror();
  said[0].onboundary({ name: 'word', charIndex: 0 });
  assert.deepEqual(events, [['sentence', 2]]);
  speaker.play(2);
  said[1].onerror();
  assert.equal(speaker.playing, false);
  speaker.play(2);
  synth.speaking = false;
  tick(500);
  tick(500);
  tick(500);
  tick(500);
  assert.equal(events.filter(([name]) => name === 'fail').length, 2);
});

test('a word event reports the words of the utterance before it, so an interrupted sentence keeps them', () => {
  const { said, events, speaker } = setup();
  speaker.play(2);
  said[0].onboundary({ name: 'word', charIndex: 4 });
  speaker.pause();
  assert.deepEqual(events, [['sentence', 2], ['spoken', 2, 3], ['word', 3]]);
});

test('no fitting voice for the next sentence stops with a message', () => {
  let chosen = VOICES[0];
  const { said, events, speaker } = setup({ voice: () => chosen });
  speaker.play(2);
  chosen = null;
  said[0].onend();
  assert.equal(said.length, 1);
  assert.equal(speaker.playing, false);
  assert.deepEqual(events.at(-1), ['fail']);
});

test('nothing left to say is the end', () => {
  const { events, speaker } = setup();
  speaker.play(tokens.length);
  assert.deepEqual(events, [['end']]);
});

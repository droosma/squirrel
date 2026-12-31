import { after, before, beforeEach, test } from 'node:test';
import assert from 'node:assert/strict';
import { writeFile } from 'node:fs/promises';
import { launch } from './browser.mjs';
import { createMockApi } from './mock-api.mjs';

let mock;
let base;
let browser;
let p;

const BLOCKS = [
  { kind: 'heading', level: 2, text: 'Why hooks beat prompts' },
  { kind: 'paragraph', text: 'An instruction can be forgotten. A hook runs every time, so the rule holds even when the model is tired. Write the rule once and let the computer check it.' },
  { kind: 'code', text: 'deny: rm -rf /' },
  { kind: 'item', text: 'Block what you cannot undo.' },
  { kind: 'table', text: 'rule | hook' },
  { kind: 'quote', text: 'Make the tests the judge, not your memory.' },
  { kind: 'caption', text: 'A hook at work' },
  { kind: 'paragraph', text: '<img src=x onerror="window.pwned=1"> is shown as text.' },
];
const LONG = [...BLOCKS, ...Array.from({ length: 30 }, (_, i) => ({ kind: 'paragraph', text: `Paragraph ${i + 1} says one more thing about hooks, so that the text is longer than the screen.` }))];
const article = (blocks = BLOCKS, language = 'en') => ({ version: 1, title: 'Hooks', language, words: 50, blocks });
const ITEM = { id: 'r-web', url: 'https://www.claude.dev/hooks', title: 'Turn hard rules into hooks', sourceType: 'web', status: 'summarised', summary: 'Rules belong in hooks.', tags: [] };
const voice = (voiceURI, lang, localService = true) => ({ voiceURI, name: voiceURI, lang, localService, default: false });
const VOICES = [voice('Daniel', 'en-GB'), voice('Samantha', 'en-US'), voice('Cloud English', 'en-US', false)];

const FAKE = `(() => {
  const voices = () => JSON.parse(localStorage.getItem('fake-voices') ?? '[]');
  const listeners = [];
  const fake = {
    spoken: [],
    current: null,
    speaking: false,
    pending: false,
    getVoices: voices,
    addEventListener: (type, run) => listeners.push(run),
    speak(utterance) { fake.current = utterance; fake.speaking = true; fake.spoken.push({ text: utterance.text, rate: utterance.rate, voice: utterance.voice.voiceURI, lang: utterance.lang }); },
    cancel() { fake.current = null; fake.speaking = false; },
    word(word) { const at = fake.current.text.indexOf(word); fake.current.onboundary({ name: 'word', charIndex: at }); },
    finish() { const u = fake.current; fake.speaking = false; fake.current = null; u.onend(); },
    die() { fake.speaking = false; },
    change() { listeners.forEach((run) => run()); },
  };
  Object.defineProperty(window, 'speechSynthesis', { configurable: true, value: fake });
  window.SpeechSynthesisUtterance = class { constructor(text) { this.text = text; } };
})()`;

const text = (selector) => p.evaluate(`document.querySelector(${JSON.stringify(selector)})?.textContent ?? null`);
const visible = (selector) => p.evaluate(`document.querySelector(${JSON.stringify(selector)})?.checkVisibility() ?? false`);
const click = (selector) => p.evaluate(`document.querySelector(${JSON.stringify(selector)}).click()`);
const waitVisible = (selector) => p.waitFor(`document.querySelector(${JSON.stringify(selector)})?.checkVisibility()`, { what: `visible ${selector}` });
const set = (selector, value, ...events) => p.evaluate(`(() => { const node = document.querySelector('${selector}'); node.value = '${value}'; for (const type of ${JSON.stringify(events)}) node.dispatchEvent(new Event(type, { bubbles: true })); })()`);
const view = (width, height = 844) => browser.send('Emulation.setDeviceMetricsOverride', { width, height, deviceScaleFactor: 1, mobile: width < 700 }, p.sessionId);
const emulate = (scheme) => browser.send('Emulation.setEmulatedMedia', { features: [{ name: 'prefers-color-scheme', value: scheme }, { name: 'prefers-reduced-motion', value: 'reduce' }] }, p.sessionId);
const key = async (name, code) => {
  for (const type of ['keyDown', 'keyUp']) {
    await browser.send('Input.dispatchKeyEvent', { type, key: name, code: name === ' ' ? 'Space' : name, windowsVirtualKeyCode: code, text: type === 'keyDown' && name === ' ' ? ' ' : undefined }, p.sessionId);
  }
};

const spoken = () => p.evaluate(`speechSynthesis.spoken.map((u) => u.text)`);
const last = () => p.evaluate(`speechSynthesis.spoken.at(-1)`);
const saying = () => p.evaluate(`speechSynthesis.current?.text ?? null`);
const say = (word) => p.evaluate(`speechSynthesis.word(${JSON.stringify(word)})`);
const finish = () => p.evaluate(`speechSynthesis.finish()`);
const marked = () => text('#aloud-text [aria-current]');
const bright = () => p.evaluate(`[...document.querySelectorAll('#aloud-text span.spoken')].map((s) => s.textContent).join(' ')`);
const speedWord = () => p.evaluate(`['#before-text', '#letter', '#after-text'].map((s) => document.querySelector(s).textContent).join('')`);
const sentenceAt = () => p.evaluate(`(() => { const box = document.querySelector('#aloud-text'); return (document.querySelector('#aloud-text .spoken').getBoundingClientRect().top - box.getBoundingClientRect().top) / box.clientHeight; })()`);

async function open({ voices = VOICES, blocks = BLOCKS, language = 'en' } = {}) {
  mock.state.items.get('r-web').article = article(blocks, language);
  await p.evaluate(`localStorage.setItem('fake-voices', ${JSON.stringify(JSON.stringify(voices))})`);
  await p.goto(`${base}/read.html?id=r-web`);
  await waitVisible('#start');
}

async function pauseScreen() {
  await click('#begin');
  await click('#word');
  await p.evaluate(`(() => { const range = document.querySelector('#progress'); range.value = 0; range.dispatchEvent(new Event('input', { bubbles: true })); })()`);
}

async function aloud(options) {
  await open(options);
  await pauseScreen();
  await click('#read-aloud');
  await waitVisible('#aloud');
}

before(async () => {
  mock = createMockApi();
  base = await mock.listen();
  browser = await launch({ extraArgs: process.env.CI ? ['--no-sandbox'] : [] });
  p = await browser.newPage();
  await browser.send('Page.enable', {}, p.sessionId);
  await browser.send('Page.addScriptToEvaluateOnNewDocument', { source: FAKE }, p.sessionId);
});

beforeEach(async () => {
  await p.goto(`${base}/__mock/blank`);
  await p.evaluate(`localStorage.clear()`);
  Object.assign(mock.state, { offline: false, auth: true, requests: [], textFailures: 0 });
  mock.state.items.clear();
  mock.state.queue.clear();
  mock.seed([{ ...ITEM, article: article() }]);
  mock.seedQueue([{ id: 'r-web' }]);
  await view(390);
  await emulate('light');
});

after(async () => {
  await browser?.close();
  await mock?.close();
});

test('no voice on the device: no button; a voice that arrives later brings it', async () => {
  await open({ voices: [voice('Cloud English', 'en-US', false)] });
  await pauseScreen();
  assert.equal(await visible('#read-aloud'), false);
  await p.evaluate(`localStorage.setItem('fake-voices', ${JSON.stringify(JSON.stringify(VOICES))}); speechSynthesis.change()`);
  assert.equal(await visible('#read-aloud'), true);
});

const offered = () => p.evaluate(`document.querySelector('#listen').checkVisibility({ visibilityProperty: true })`);
const places = () => p.evaluate(`['#title', '#time', '#begin', '#as-text'].map((s) => { const box = document.querySelector(s).getBoundingClientRect(); return [box.x, box.y]; })`);
const playingSpeed = () => p.evaluate(`document.body.classList.contains('playing') || document.querySelector('#stage').checkVisibility()`);

test('the start screen reads aloud from the first word with one tap, and does not start the speed reader', async () => {
  await open();
  assert.equal(await offered(), true);
  await click('#listen');
  assert.equal(await saying(), 'Why hooks beat prompts');
  assert.deepEqual([await visible('#aloud'), await visible('#start'), await playingSpeed()], [true, false, false]);
});

test('with a kept place Read aloud on the start screen goes on there, and Word by word at the same word', async () => {
  await open();
  await pauseScreen();
  await set('#progress', '6', 'input');
  await open();
  assert.match(await text('#begin'), /^Go on reading/);
  await click('#listen');
  assert.equal(await saying(), 'An instruction can be forgotten.');
  await say('forgotten.');
  await click('#word-by-word');
  assert.equal(await speedWord(), 'forgotten.');
});

test('Space and Enter on Read aloud on the start screen start the voice only', async () => {
  for (const [name, code] of [[' ', 32], ['Enter', 13]]) {
    await open();
    await p.evaluate(`localStorage.removeItem('squirrel.read.r-web'); document.querySelector('#listen').focus()`);
    for (const type of ['keyDown', 'keyUp']) {
      await browser.send('Input.dispatchKeyEvent', { type, key: name, code: name === ' ' ? 'Space' : name, windowsVirtualKeyCode: code, text: type === 'keyDown' ? (name === ' ' ? ' ' : '\r') : undefined }, p.sessionId);
    }
    assert.equal(await saying(), 'Why hooks beat prompts', name);
    assert.equal(await playingSpeed(), false, name);
    assert.equal((await spoken()).length, 1, name);
  }
});

test('the start screen without a voice has no Read aloud; voices that come late show it and move nothing', async () => {
  for (const width of [320, 1280]) {
    await view(width);
    await open({ voices: [voice('Cloud English', 'en-US', false)] });
    assert.equal(await offered(), false);
    await p.evaluate(`document.fonts.ready.then(() => true)`);
    const still = await places();
    await p.evaluate(`localStorage.setItem('fake-voices', ${JSON.stringify(JSON.stringify(VOICES))}); speechSynthesis.change()`);
    assert.equal(await offered(), true);
    assert.deepEqual(await places(), still, `${width}`);
  }
});

test('at 320 px both buttons of the start screen are in view and nothing is cut', async () => {
  await view(320, 640);
  await open();
  await pauseScreen();
  await set('#progress', '6', 'input');
  await open();
  assert.equal(await p.evaluate(`document.documentElement.scrollWidth <= innerWidth`), true);
  for (const id of ['begin', 'listen', 'again']) {
    assert.equal(await p.evaluate(`(() => { const node = document.getElementById('${id}'); const box = node.getBoundingClientRect(); return box.left >= 0 && box.right <= innerWidth && box.top >= 0 && box.bottom <= innerHeight && node.scrollWidth <= node.clientWidth; })()`), true, id);
  }
});

test('a voice with word events: the sentence is bright, the spoken word is marked, sentence by sentence', async () => {
  await aloud();
  assert.equal(await saying(), 'Why hooks beat prompts');
  assert.equal(await bright(), 'Why hooks beat prompts');
  assert.equal(await marked(), null, 'no word before the voice tells it');
  await say('beat');
  assert.equal(await marked(), 'beat');
  assert.notEqual(await p.evaluate(`getComputedStyle(document.querySelector('[aria-current]')).color`), await p.evaluate(`getComputedStyle(document.querySelector('#aloud-text .spoken')).color`));
  await finish();
  await p.waitFor(`speechSynthesis.current?.text === 'An instruction can be forgotten.'`);
  assert.equal(await bright(), 'An instruction can be forgotten.');
  assert.equal(await marked(), null);
  assert.deepEqual([(await last()).voice, (await last()).lang, (await last()).rate], ['Daniel', 'en-GB', 1]);
});

test('a voice without word events marks the sentence only; switching keeps the place of the speed reader', async () => {
  await open();
  await pauseScreen();
  await p.evaluate(`(() => { const range = document.querySelector('#progress'); range.value = 6; range.dispatchEvent(new Event('input', { bubbles: true })); })()`);
  assert.equal(await speedWord(), 'can');
  await click('#read-aloud');
  assert.equal(await saying(), 'can be forgotten.', 'from the same word');
  assert.equal(await bright(), 'An instruction can be forgotten.');
  assert.equal(await marked(), null);
  await click('#word-by-word');
  assert.equal(await speedWord(), 'can');
  assert.equal(await saying(), null);
});

test('switching to word by word and back stays at the same word', async () => {
  await aloud();
  await finish();
  await p.waitFor(`speechSynthesis.current`);
  await say('forgotten.');
  await click('#word-by-word');
  assert.equal(await visible('#aloud'), false);
  assert.equal(await speedWord(), 'forgotten.');
  assert.equal(await p.evaluate(`document.body.classList.contains('playing')`), true);
  await click('#word');
  const word = await speedWord();
  await click('#read-aloud');
  assert.ok((await saying()).startsWith(word), `${await saying()} from ${word}`);
});

test('code, a table and a caption are shown and skipped, a heading has a pause, and the end', async () => {
  await aloud();
  const before = await p.evaluate(`Date.now()`);
  await finish();
  await p.waitFor(`speechSynthesis.current`);
  assert.ok(await p.evaluate(`Date.now()`) - before >= 600, 'a pause after the heading');
  assert.deepEqual(await p.evaluate(`[...document.querySelectorAll('.skipped p')].map((n) => n.textContent)`), ['Example code, skipped', 'A table, skipped', 'A caption, skipped']);
  assert.equal(await text('.skipped pre'), 'deny: rm -rf /');
  while (await visible('#aloud')) {
    await p.waitFor(`speechSynthesis.current || !document.querySelector('#aloud').checkVisibility()`);
    if (await visible('#aloud')) await finish();
  }
  const all = (await spoken()).join(' ');
  for (const skipped of ['rm -rf', 'rule | hook', 'A hook at work', 'skipped']) assert.ok(!all.includes(skipped), skipped);
  assert.ok(all.endsWith('is shown as text.'));
  assert.equal(await visible('#end'), true);
  assert.match(await text('#end-words'), /^You read \d+ words in 1 minute$/);
  assert.equal(await visible('#mark-read'), true);
  assert.equal(await p.evaluate(`window.pwned`), undefined);
});

test('a pause in the middle of a sentence loses no word of the end count', async () => {
  await aloud({ blocks: [{ kind: 'paragraph', text: 'One two three four five.' }] });
  await say('four');
  await click('#aloud-play');
  await click('#aloud-play');
  assert.equal(await saying(), 'four five.');
  await finish();
  await waitVisible('#end');
  assert.match(await text('#end-words'), /^You read 5 words /);
});

test('a long sentence in a low frame: the text follows the spoken word', async () => {
  await view(320, 480);
  await aloud({ blocks: [{ kind: 'paragraph', text: `${'and then one more thing, '.repeat(30)}last.` }] });
  const inside = () => p.evaluate(`(() => { const box = document.querySelector('#aloud-text').getBoundingClientRect(); const word = document.querySelector('#aloud-text [aria-current]').getBoundingClientRect(); return word.top >= box.top && word.bottom <= box.bottom; })()`);
  await say('last.');
  assert.equal(await inside(), true);
  assert.equal(await visible('#to-voice'), false);
});

test('speed and voice change while it reads, from the same word, and are kept', async () => {
  await aloud();
  await say('beat');
  await set('#aloud-rate', '1.45', 'input', 'change');
  assert.deepEqual([await saying(), (await last()).rate, await text('#aloud-rate-value')], ['beat prompts', 1.45, '1.45×']);
  assert.deepEqual(await p.evaluate(`[...document.querySelectorAll('#aloud-voice optgroup')].map((g) => [g.label, [...g.children].map((o) => o.value)])`), [
    ['On this device', ['Daniel', 'Samantha']],
    ['Sends the text to the maker of your browser', ['Cloud English']],
  ]);
  await set('#aloud-voice', 'Cloud English', 'change');
  assert.equal((await last()).voice, 'Cloud English');
  assert.equal(await visible('#aloud-sends'), true);
  await set('#aloud-voice', 'Samantha', 'change');
  assert.equal(await visible('#aloud-sends'), false);
  await aloud();
  assert.deepEqual([(await last()).voice, (await last()).rate], ['Samantha', 1.45]);
});

test('a Dutch text without a Dutch voice says so and does not read with another one by itself', async () => {
  await aloud({ language: 'nl', blocks: [{ kind: 'paragraph', text: 'Een regel kan vergeten worden.' }] });
  assert.match(await text('#aloud-status'), /^This device has no Dutch voice\./);
  assert.deepEqual(await spoken(), []);
  await click('#aloud-play');
  assert.deepEqual(await spoken(), []);
  await p.evaluate(`localStorage.setItem('fake-voices', ${JSON.stringify(JSON.stringify([...VOICES, voice('Xander', 'nl-NL')]))}); speechSynthesis.change()`);
  assert.deepEqual([await p.evaluate(`document.querySelector('#aloud-voice').value`), await text('#aloud-status')], ['Xander', '']);
  await p.evaluate(`localStorage.setItem('fake-voices', ${JSON.stringify(JSON.stringify(VOICES))}); speechSynthesis.change()`);
  await set('#aloud-voice', 'Daniel', 'change');
  await click('#aloud-play');
  assert.equal((await last()).voice, 'Daniel');
  assert.equal(await p.evaluate(`document.querySelector('#aloud-text').lang`), 'nl');
});

test('a voice that stops half way says so, and Play goes on', async () => {
  await aloud();
  await say('beat');
  await p.evaluate(`speechSynthesis.die()`);
  await p.waitFor(`document.querySelector('#aloud-status').textContent === 'The voice stopped. Press Play to go on.'`);
  assert.equal(await text('#aloud-play'), 'Play');
  await click('#aloud-play');
  assert.equal(await saying(), 'beat prompts');
  assert.equal(await text('#aloud-status'), '');
});

test('the sentence stays at one third; a scroll of the user stops that until Back to the voice', async () => {
  await aloud({ blocks: LONG });
  await set('#aloud-progress', '80', 'input');
  assert.ok(Math.abs((await sentenceAt()) - 1 / 3) < 0.02, `${await sentenceAt()}`);
  await click('#aloud-play');
  assert.equal(await visible('#to-voice'), false);
  await p.evaluate(`document.querySelector('#aloud-text').scrollTop = 0`);
  await waitVisible('#to-voice');
  await finish();
  await p.waitFor(`speechSynthesis.current`);
  assert.equal(await p.evaluate(`document.querySelector('#aloud-text').scrollTop`), 0);
  await click('#to-voice');
  assert.equal(await visible('#to-voice'), false);
  assert.ok(Math.abs((await sentenceAt()) - 1 / 3) < 0.02);
  await view(1280, 800);
  await p.waitFor(`(() => { const box = document.querySelector('#aloud-text'); return Math.abs((document.querySelector('#aloud-text .spoken').getBoundingClientRect().top - box.getBoundingClientRect().top) / box.clientHeight - 1 / 3) < 0.02; })()`);
  assert.equal(await visible('#to-voice'), false, 'a new size is not a scroll of the user');
});

test('controls that grow take room from the text, and the sentence stays at one third', async () => {
  await aloud({ blocks: LONG });
  await set('#aloud-progress', '80', 'input');
  const height = () => p.evaluate(`document.querySelector('#aloud-text').clientHeight`);
  const before = await height();
  await set('#aloud-voice', 'Cloud English', 'change');
  await p.waitFor(`document.querySelector('#aloud-text').clientHeight < ${before}`);
  await p.waitFor(`(() => { const box = document.querySelector('#aloud-text'); return Math.abs((document.querySelector('#aloud-text .spoken').getBoundingClientRect().top - box.getBoundingClientRect().top) / box.clientHeight - 1 / 3) < 0.02; })()`);
  assert.ok(await p.evaluate(`document.querySelector('#aloud-text').getBoundingClientRect().bottom <= document.querySelector('#aloud-progress').getBoundingClientRect().top`));
  assert.equal(await visible('#to-voice'), false);
});

test('another tab, a device change and leaving the page pause; the screen stays on only while it reads', async () => {
  await open();
  await p.evaluate(`(() => { window.locks = []; Object.defineProperty(navigator, 'wakeLock', { configurable: true, value: { request: async () => { const lock = { released: false, release: async () => { lock.released = true; } }; window.locks.push(lock); return lock; } } }); })()`);
  await pauseScreen();
  await click('#read-aloud');
  await p.waitFor(`window.locks.some((lock) => !lock.released)`);
  await p.evaluate(`navigator.mediaDevices.dispatchEvent(new Event('devicechange'))`);
  assert.deepEqual([await saying(), await text('#aloud-play')], [null, 'Play']);
  await p.waitFor(`window.locks.every((lock) => lock.released)`);
  await click('#aloud-play');
  await p.evaluate(`Object.defineProperty(document, 'visibilityState', { configurable: true, value: 'hidden' }); document.dispatchEvent(new Event('visibilitychange'))`);
  assert.equal(await saying(), null);
  await click('#aloud-play');
  await p.evaluate(`dispatchEvent(new Event('pagehide'))`);
  assert.equal(await saying(), null);
});

test('leaving while it reads keeps the place', async () => {
  await aloud();
  await finish();
  await p.waitFor(`speechSynthesis.current`);
  await say('forgotten.');
  await open();
  assert.equal(await text('#begin'), 'Go on reading, 1 minute left');
});

test('keyboard and screen reader: names, focus, space and the arrows', async () => {
  await aloud();
  assert.equal(await p.evaluate(`document.activeElement.id`), 'aloud-play');
  await key(' ', 32);
  assert.equal(await saying(), null, 'space on the button presses it once');
  await p.evaluate(`document.activeElement.blur()`);
  await key(' ', 32);
  assert.equal(await saying(), 'Why hooks beat prompts');
  await key('ArrowRight', 39);
  assert.equal(await saying(), 'An instruction can be forgotten.');
  await key('ArrowLeft', 37);
  assert.equal(await saying(), 'Why hooks beat prompts');
  await click('#aloud-next');
  await click('#aloud-back');
  assert.equal(await saying(), 'Why hooks beat prompts');
  assert.deepEqual(await p.evaluate(`['aloud-back', 'aloud-next', 'aloud-progress'].map((id) => document.getElementById(id).getAttribute('aria-label'))`), ['Back to the start of the sentence', 'Next sentence', 'Place in the text']);
  assert.deepEqual(await p.evaluate(`['aloud-rate', 'aloud-voice'].map((id) => document.getElementById(id).labels[0].textContent)`), ['Speed', 'Voice']);
  assert.equal(await p.evaluate(`document.querySelector('#aloud-text').textContent.includes('An instruction can be forgotten.')`), true);
});

test('320 px and a phone on its side', async () => {
  for (const [width, height] of [[320, 640], [740, 360]]) {
    await view(width, height);
    await aloud({ blocks: LONG });
    assert.equal(await p.evaluate(`document.documentElement.scrollWidth <= innerWidth`), true, `${width}`);
    assert.ok(await p.evaluate(`document.querySelector('.aloud-choices').getBoundingClientRect().bottom <= innerHeight + 1`), `controls on the screen at ${width}x${height}`);
    assert.ok(await p.evaluate(`document.querySelector('#aloud-text').clientHeight >= 60`), `text at ${width}x${height}`);
  }
});

test('screens of the start screen for the proof', { skip: !process.env.SHOT }, async () => {
  for (const [width, height] of [[320, 640], [390, 844], [1280, 800]]) {
    for (const scheme of ['light', 'dark']) {
      await p.goto(`${base}/__mock/blank`);
      await p.evaluate(`localStorage.clear()`);
      await view(width, height);
      await emulate(scheme);
      for (const name of ['start', 'kept']) {
        await open({ blocks: LONG });
        await p.evaluate(`document.fonts.ready.then(() => true)`);
        const { data } = await browser.send('Page.captureScreenshot', { format: 'png' }, p.sessionId);
        await writeFile(`${process.env.SHOT}${name}-${width}-${scheme}.png`, Buffer.from(data, 'base64'));
        await pauseScreen();
        await set('#progress', '26', 'input');
      }
    }
  }
});

test('screens for the proof', { skip: !process.env.SHOT }, async () => {
  const shot = async (name) => {
    const { data } = await browser.send('Page.captureScreenshot', { format: 'png' }, p.sessionId);
    await writeFile(`${process.env.SHOT}${name}.png`, Buffer.from(data, 'base64'));
  };
  for (const [width, height] of [[390, 844], [1280, 800]]) {
    for (const scheme of ['light', 'dark']) {
      await p.goto(`${base}/__mock/blank`);
      await p.evaluate(`localStorage.clear()`);
      await view(width, height);
      await emulate(scheme);
      await aloud({ blocks: LONG });
      await set('#aloud-progress', '26', 'input');
      await click('#aloud-play');
      await say('rule');
      await shot(`reading-${width}-${scheme}`);
      await p.evaluate(`document.querySelector('#aloud-text').scrollTop += 500`);
      await waitVisible('#to-voice');
      await shot(`away-${width}-${scheme}`);
      await click('#to-voice');
      await set('#aloud-voice', 'Cloud English', 'change');
      await p.evaluate(`(() => { const select = document.querySelector('#aloud-voice'); select.size = 6; select.style.height = 'auto'; })()`);
      await shot(`voice-${width}-${scheme}`);
    }
  }
});

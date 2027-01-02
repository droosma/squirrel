// The speed reader (#1155, read.html) in headless Chromium against the mock API. Run: cd web && npm run e2e.
// SHOT=<path prefix> also writes the screens at 390 and 1280 px by day and by night, and the frames of 5 seconds of reading.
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
  { kind: 'quote', text: 'Make the tests the judge, not your memory.' },
  { kind: 'paragraph', text: '<img src=x onerror="window.pwned=1"> is shown as text.' },
];
const article = (blocks = BLOCKS) => ({ version: 1, title: 'Hooks', language: 'en', words: 50, blocks });
const ITEM = { id: 'r-web', url: 'https://www.claude.dev/hooks', title: 'Turn hard rules into hooks', sourceType: 'web', status: 'summarised', summary: 'Rules belong in hooks.', tags: [] };

const text = (selector) => p.evaluate(`document.querySelector(${JSON.stringify(selector)})?.textContent ?? null`);
const visible = (selector) => p.evaluate(`document.querySelector(${JSON.stringify(selector)})?.checkVisibility() ?? false`);
const click = (selector) => p.evaluate(`document.querySelector(${JSON.stringify(selector)}).click()`);
const waitVisible = (selector) => p.waitFor(`document.querySelector(${JSON.stringify(selector)})?.checkVisibility()`, { what: `visible ${selector}` });
const noSideways = () => p.evaluate(`document.documentElement.scrollWidth <= innerWidth`);
const word = () => p.evaluate(`document.querySelector('#notice').textContent || ['#before-text', '#letter', '#after-text'].map((s) => document.querySelector(s).textContent).join('')`);
const playing = () => p.evaluate(`document.body.classList.contains('playing')`);
const view = (width, height = 844) => browser.send('Emulation.setDeviceMetricsOverride', { width, height, deviceScaleFactor: 1, mobile: width < 700 }, p.sessionId);
const emulate = (scheme, motion = 'reduce') => browser.send('Emulation.setEmulatedMedia', { features: [{ name: 'prefers-color-scheme', value: scheme }, { name: 'prefers-reduced-motion', value: motion }] }, p.sessionId);
const key = async (name, code) => {
  for (const type of ['keyDown', 'keyUp']) {
    await browser.send('Input.dispatchKeyEvent', { type, key: name, code: name === ' ' ? 'Space' : name, windowsVirtualKeyCode: code, text: type === 'keyDown' && name === ' ' ? ' ' : undefined }, p.sessionId);
  }
};
const space = () => key(' ', 32);

async function open(id = 'r-web') {
  await p.goto(`${base}/read.html?id=${id}`);
  await p.waitFor(`document.querySelector('#start').checkVisibility() || !['', 'Loading...'].includes(document.querySelector('#read-status').textContent) || document.querySelector('#banner').checkVisibility()`, { what: `the reader of ${id}` });
}

/** Sets the progress line as a drag does. */
const drag = (at) => p.evaluate(`(() => { const range = document.querySelector('#progress'); range.value = ${at}; range.dispatchEvent(new Event('input', { bubbles: true })); })()`);

before(async () => {
  mock = createMockApi();
  base = await mock.listen();
  browser = await launch({ extraArgs: process.env.CI ? ['--no-sandbox'] : [] });
  p = await browser.newPage();
  await browser.send('Page.enable', {}, p.sessionId);
});

beforeEach(async () => {
  await p.goto(`${base}/__mock/blank`);
  await p.evaluate(`localStorage.clear()`);
  Object.assign(mock.state, { offline: false, auth: true, requests: [], textFailures: 0 });
  mock.state.items.clear();
  mock.state.queue.clear();
  mock.seed([{ ...ITEM, article: article() }, { ...ITEM, id: 'r-none', url: 'https://example.com/none' }, { ...ITEM, id: 'r-video', sourceType: 'youtube', article: article() }]);
  mock.seedQueue([{ id: 'r-web' }, { id: 'r-none' }, { id: 'r-video' }]);
  await view(390);
  await emulate('light');
});

after(async () => {
  await browser?.close();
  await mock?.close();
});

test('the queue and the page of a link offer Speed read only for a link with a text', async () => {
  await p.goto(`${base}/queue.html`);
  await p.waitFor(`document.querySelectorAll('#queue-list li').length === 3`);
  assert.deepEqual(await p.evaluate(`[...document.querySelectorAll('.speed-read')].map((a) => [a.closest('li').dataset.id, a.textContent, a.getAttribute('href')])`), [['r-web', 'Speed read', '/read.html?id=r-web']]);
  await p.goto(`${base}/link.html?id=r-none`);
  await p.waitFor(`document.querySelector('#link h1')`);
  assert.equal(await p.evaluate(`document.querySelector('.speed-read')`), null);
  await p.goto(`${base}/link.html?id=r-web`);
  await p.waitFor(`document.querySelector('.speed-read')`);
  await click('.speed-read');
  await waitVisible('#start');
  assert.equal(await text('#title'), ITEM.title);
  assert.equal(await text('#site'), 'claude.dev');
  assert.match(await text('#time'), /^1 minute at 300 words a minute$/);
  assert.equal(await visible('#stage'), false, 'it never starts by itself');
});

test('start, pause with the text, a tap on a word goes on there, and faster', async () => {
  await open();
  await click('#begin');
  assert.equal(await playing(), true);
  await p.waitFor(`document.querySelector('#progress').value > 1`);
  await space();
  assert.equal(await playing(), false);
  assert.equal(await visible('#context'), true);
  assert.equal(await p.evaluate(`document.querySelectorAll('#context [aria-current]').length`), 1);
  assert.equal(await p.evaluate(`document.querySelector('#context [aria-current]').textContent`), await word());
  await click('#faster');
  await click('#faster');
  await click('#slower');
  assert.equal(await text('#speed'), '325 words a minute');
  await drag(6);
  assert.equal(await word(), 'can');
  await p.evaluate(`[...document.querySelectorAll('#context .context-word')].find((w) => w.textContent === 'forgotten.').click()`);
  assert.equal(await playing(), true);
  assert.equal(await word(), 'forgotten.');
  await click('#word');
  assert.equal(await playing(), false);
  await p.goto(`${base}/read.html?id=r-web`);
  await waitVisible('#start');
  assert.equal(await p.evaluate(`JSON.parse(localStorage.getItem('squirrel.read.settings')).speed`), 325);
});

test('the words around it: faint, none before at a new paragraph, and they can be off; the marked letter stays', async () => {
  await open();
  await click('#begin');
  await space();
  await drag(4);
  assert.deepEqual([await text('#previous'), await word(), await text('#next')], ['', 'An', 'instruction']);
  await drag(5);
  assert.deepEqual([await text('#previous'), await word(), await text('#next')], ['An', 'instruction', 'can']);
  assert.ok(Number(await p.evaluate(`getComputedStyle(document.querySelector('#next')).opacity`)) < 0.4);
  const where = () => p.evaluate(`(() => { const r = document.querySelector('#letter').getBoundingClientRect(); return r.left + r.width / 2; })()`);
  const tick = await p.evaluate(`(() => { const r = document.querySelector('.mark.above').getBoundingClientRect(); return r.left + r.width / 2; })()`);
  for (const width of [320, 390, 1280]) {
    await view(width);
    const mark = await p.evaluate(`(() => { const r = document.querySelector('.mark.above').getBoundingClientRect(); return r.left + r.width / 2; })()`);
    for (let at = 0; at < 30; at++) {
      await drag(at);
      if (await p.evaluate(`document.querySelector('#notice').textContent`)) continue;
      assert.ok(Math.abs((await where()) - mark) < 1.5, `word ${at} at ${width}`);
      assert.ok(await p.evaluate(`(() => { const box = document.querySelector('#word').getBoundingClientRect(), r = document.querySelector('#letter').getBoundingClientRect(); return Math.abs((r.top + r.bottom) / 2 - (box.top + box.bottom) / 2) < 6; })()`), `word ${at} is in the middle at ${width}`);
      assert.ok(await p.evaluate(`['#before-text', '#after-text', '#letter'].every((s) => { const r = document.querySelector(s).getBoundingClientRect(); return r.width === 0 || r.left >= 0 && r.right <= innerWidth; })`), `word ${at} is complete at ${width}`);
    }
    assert.equal(await noSideways(), true, `${width}`);
  }
  assert.ok(tick > 0);
  await click('#settings-open');
  await click('#around');
  assert.deepEqual([await text('#previous'), await text('#next')], ['', '']);
});

test('the marked letter is on the same x for words of 1 to 16 letters and longer ones stay on one line', async () => {
  const many = Array.from({ length: 16 }, (_, i) => 'abcdefghijklmnop'.slice(0, i + 1)).concat('Donaudampfschifffahrtsgesellschaft', 'WWWWWWWWWWWWWWWW').join(' ');
  mock.state.items.get('r-web').article = article([{ kind: 'paragraph', text: many }]);
  await view(320);
  await open();
  await click('#begin');
  await space();
  const centers = [];
  for (let at = 0; at < 18; at++) {
    await drag(at);
    centers.push(await p.evaluate(`(() => { const r = document.querySelector('#letter').getBoundingClientRect(); return r.left + r.width / 2; })()`));
    assert.ok(await p.evaluate(`document.querySelector('#before-text').getBoundingClientRect().left >= 0 && document.querySelector('#after-text').getBoundingClientRect().right <= 320`), `word ${at}`);
    assert.ok(await p.evaluate(`document.querySelector('#after-text').getBoundingClientRect().height < 90`), `one line ${at}`);
  }
  assert.ok(Math.max(...centers) - Math.min(...centers) < 1.5, centers.join());
});

test('code is a notice; a tap shows it, and reading goes on after it', async () => {
  await open();
  await click('#begin');
  await space();
  const code = await p.evaluate(`Number(document.querySelector('#progress').max)`);
  let at = 0;
  for (; at <= code; at++) {
    await drag(at);
    if (await p.evaluate(`document.querySelector('#notice').textContent !== ''`)) break;
  }
  assert.equal(await word(), 'Example code, tap to see it');
  assert.equal(await text('#context pre'), 'deny: rm -rf /');
  await click('#play');
  assert.equal(await word(), 'Block');
});

test('keyboard: space plays, the arrows move by sentence; the next sentence and back to its start', async () => {
  await open();
  await space();
  assert.equal(await playing(), true);
  await space();
  assert.equal(await playing(), false);
  await drag(8);
  await key('ArrowLeft', 37);
  assert.equal(await word(), 'An');
  await key('ArrowRight', 39);
  assert.equal(await word(), 'A');
  await click('#sentence-next');
  assert.equal(await word(), 'Write');
  await click('#sentence-back');
  assert.equal(await word(), 'A');
});

test('leaving and coming back goes on at the same sentence; the buttons say the time left; a new text starts over', async () => {
  await open();
  await click('#begin');
  await space();
  await drag(11);
  assert.equal(await word(), 'runs');
  await p.goto(`${base}/link.html?id=r-web`);
  await p.waitFor(`document.querySelector('.speed-read')`);
  assert.equal(await text('.speed-read'), 'Go on reading, 1 minute left');
  await p.goto(`${base}/queue.html`);
  await p.waitFor(`document.querySelector('.speed-read')`);
  assert.equal(await text('.speed-read'), 'Go on reading, 1 minute left');
  await open();
  assert.equal(await text('#begin'), 'Go on reading, 1 minute left');
  await click('#begin');
  assert.equal(await word(), 'A', 'the start of the sentence of "runs"');
  await click('#word');
  mock.state.items.get('r-web').article = article([{ kind: 'paragraph', text: 'A new text.' }]);
  await open();
  assert.equal(await text('#begin'), 'Start');
  assert.equal(await p.evaluate(`localStorage.getItem('squirrel.read.place.r-web')`), null);
});

test('leaving the page pauses, and the screen stays on only while it plays', async () => {
  await open();
  await p.evaluate(`(() => { window.locks = []; Object.defineProperty(navigator, 'wakeLock', { configurable: true, value: { request: async () => { const lock = { released: false, release: async () => { lock.released = true; } }; window.locks.push(lock); return lock; } } }); })()`);
  await click('#begin');
  await p.waitFor(`window.locks.length === 1`);
  await p.evaluate(`Object.defineProperty(document, 'visibilityState', { configurable: true, value: 'hidden' }); document.dispatchEvent(new Event('visibilitychange'))`);
  assert.equal(await playing(), false);
  await p.waitFor(`window.locks[0].released`);
});

const readToTheEnd = async () => {
  await p.speedUp(20);
  await click('#begin');
  await waitVisible('#end');
};

test('the end of a link in the queue: words and time, Mark as read, Open the original', async () => {
  await open();
  await readToTheEnd();
  assert.match(await text('#end-words'), /^You read \d+ words$/);
  assert.equal(await p.evaluate(`document.querySelector('#original').href`), ITEM.url);
  await waitVisible('#mark-read');
  mock.state.offline = true;
  await click('#mark-read');
  await p.waitFor(`document.querySelector('#end-status').textContent.includes('offline')`);
  mock.state.offline = false;
  await click('#mark-read');
  await p.waitFor(`document.querySelector('#end-status').textContent === 'Marked as read.'`);
  assert.equal(mock.state.queue.get('r-web').done, true);
  assert.equal(await p.evaluate(`localStorage.getItem('squirrel.read.place.r-web')`), null);
});

test('the end of a link that is not in the queue has no Mark as read', async () => {
  mock.state.queue.delete('r-web');
  await open();
  await readToTheEnd();
  assert.equal(await visible('#mark-read'), false);
});

test('a lost connection after the load does not stop the reading', async () => {
  await open();
  mock.state.offline = true;
  await readToTheEnd();
  assert.equal(await p.evaluate(`window.pwned`), undefined);
});

test('the text is there as normal paragraphs for a screen reader, as text', async () => {
  await open();
  assert.equal(await visible('#read-text'), false);
  await click('#as-text');
  assert.equal(await visible('#read-text'), true);
  assert.equal(await text('#read-text h2'), 'Why hooks beat prompts');
  assert.equal(await p.evaluate(`document.querySelectorAll('#read-text img').length`), 0);
  assert.equal(await p.evaluate(`document.querySelector('#line').getAttribute('aria-hidden')`), 'true');
  await space();
  assert.equal(await playing(), false, 'space scrolls the normal text');
  assert.equal(await visible('#stage'), false);
  await click('#begin');
  assert.equal(await visible('#read-text'), false, 'the text is not under the word');
});

test('"Start again" forgets the place, the words that were seen and the time', async () => {
  await open();
  await click('#begin');
  await space();
  await drag(11);
  await p.evaluate(`(() => { const key = 'squirrel.read.place.r-web'; localStorage.setItem(key, JSON.stringify({ ...JSON.parse(localStorage.getItem(key)), seen: [[0, 20]], spent: 600000 })); })()`);
  await open();
  assert.equal(await visible('#again'), true);
  await click('#again');
  assert.equal(await word(), 'Why');
  assert.equal(await p.evaluate(`localStorage.getItem('squirrel.read.place.r-web')`), null);
  await space();
  await drag(Number(await p.evaluate(`document.querySelector('#progress').max`)) - 1);
  await p.speedUp(20);
  await click('#play');
  await waitVisible('#end');
  assert.equal(await text('#end-words'), 'You read 3 words');
});

test('the size of the word and the pauses apply and are kept', async () => {
  mock.state.items.get('r-web').article = article([{ kind: 'paragraph', text: 'word, '.repeat(3000) }]);
  const size = () => p.evaluate(`parseFloat(getComputedStyle(document.querySelector('#line')).fontSize)`);
  await open();
  assert.equal(await text('#time'), '16 minutes at 300 words a minute');
  await click('#settings-open');
  await click('#pauses');
  await click('input[name="size"][value="large"]');
  assert.equal(await text('#time'), '10 minutes at 300 words a minute');
  await open();
  assert.equal(await text('#time'), '10 minutes at 300 words a minute');
  await click('#settings-open');
  assert.equal(await p.evaluate(`document.querySelector('#pauses').checked`), false);
  assert.equal(await p.evaluate(`document.querySelector('input[name="size"]:checked').value`), 'large');
  await click('#settings button:not([type])');
  await click('#begin');
  await space();
  const large = await size();
  await click('#settings-open');
  await click('input[name="size"][value="small"]');
  assert.ok((await size()) < large);
});

test('a heading word has a line under its letters', async () => {
  await open();
  await click('#begin');
  await space();
  const lines = () => p.evaluate(`['#before-text', '#letter', '#after-text'].map((s) => getComputedStyle(document.querySelector(s)).textDecorationLine)`);
  assert.deepEqual(await lines(), ['underline', 'underline', 'underline']);
  await drag(5);
  assert.deepEqual(await lines(), ['none', 'none', 'none']);
});

test('"Finish in" sets the speed, or says that it needs more than 1,000 words a minute', async () => {
  mock.state.items.get('r-web').article = article([{ kind: 'paragraph', text: 'word '.repeat(3000) }]);
  await open();
  const finish = async (minutes) => {
    await click('#settings-open');
    await p.evaluate(`document.querySelector('#minutes').value = ${minutes}`);
    await click('#finish');
    return text('#finish-status');
  };
  assert.equal(await finish(20), '151 words a minute: 20 minutes.');
  assert.match(await text('#time'), /^20 minutes at 151 words a minute$/);
  assert.equal(await finish(1), 'That needs more than 1,000 words a minute. The speed stays as it was.');
  assert.equal(await finish(0), 'Give a number of minutes.');
  await click('#settings button:not([type])');
  assert.equal(await p.evaluate(`document.querySelector('#settings').open`), false, 'Done closes with any number');
});

test('a link without text, an unknown link, offline, a server error and a session that ran out', async () => {
  const status = () => text('#read-status');
  await open('r-none');
  assert.equal(await status(), 'This link has no text to read here.');
  await open('nope');
  assert.equal(await status(), 'This item does not exist anymore.');
  mock.state.textFailures = 1;
  await open();
  assert.equal(await status(), 'Could not load the text (HTTP 500).');
  mock.state.offline = true;
  await open();
  assert.match(await status(), /^Offline\. The text cannot be loaded\./);
  mock.state.offline = false;
  await click('#read-status button');
  await waitVisible('#start');
  mock.state.auth = false;
  await open();
  await waitVisible('#banner');
  assert.equal(await visible('#start'), false);
});

test('landscape on a phone, 320 px and reduced motion', async () => {
  await view(740, 360);
  await open();
  await click('#begin');
  await space();
  assert.ok(await p.evaluate(`document.querySelector('.read-controls').getBoundingClientRect().bottom <= innerHeight`), 'controls on the screen');
  await view(320, 640);
  assert.equal(await noSideways(), true);
});

const SIZES = [[390, 844], [320, 568], [844, 390], [1280, 800]];
const CONTROLS = ['#back', '#read-aloud', '#settings-open', '#sentence-back', '#slower', '#play', '#faster', '#sentence-next', '#progress'];
const LONG = [{ kind: 'paragraph', text: 'A hook runs every time, so the rule holds even when the model is tired. '.repeat(40) }];

const mouse = async (x, y) => {
  for (const type of ['mousePressed', 'mouseReleased']) await browser.send('Input.dispatchMouseEvent', { type, x, y, button: 'left', clickCount: 1 }, p.sessionId);
};

const centre = (selector) => p.evaluate(`(() => { const r = document.querySelector('${selector}').getBoundingClientRect(); return { x: r.left + r.width / 2, y: r.top + r.height / 2 }; })()`);
const tap = async (selector) => {
  const { x, y } = await centre(selector);
  await mouse(x, y);
};

for (const motion of ['reduce', 'no-preference']) {
  test(`while it plays, every control is visible, on the screen and clickable (motion: ${motion})`, async () => {
    await emulate('light', motion);
    for (const [width, height] of SIZES) {
      await p.goto(`${base}/__mock/blank`);
      await p.evaluate(`localStorage.clear()`);
      await view(width, height);
      await open();
      await click('#begin');
      await new Promise((resolve) => { setTimeout(resolve, 400); });
      assert.equal(await playing(), true);
      const bad = await p.evaluate(`${JSON.stringify(CONTROLS)}.concat('.read-facts', '.read-bar').filter((s) => {
        const e = document.querySelector(s);
        if (s === '#read-aloud' && e.hidden) return false;
        let opacity = 1;
        for (let n = e; n; n = n.parentElement) opacity *= Number(getComputedStyle(n).opacity);
        const r = e.getBoundingClientRect();
        const hit = s === '.read-facts' || s === '.read-bar' || e.contains(document.elementFromPoint(r.left + r.width / 2, r.top + r.height / 2));
        return !(opacity === 1 && e.checkVisibility({ visibilityProperty: true }) && hit && r.width > 0 && r.top >= 0 && r.left >= 0 && r.right <= innerWidth && r.bottom <= innerHeight);
      })`);
      assert.deepEqual(bad, [], `${width}x${height}`);
    }
  });
}

test('faster, slower and the sentence buttons work while it plays, and the reading goes on', async () => {
  mock.state.items.get('r-web').article = article(LONG);
  await open();
  await click('#begin');
  const at = () => p.evaluate(`Number(document.querySelector('#progress').value)`);
  await tap('#faster');
  assert.equal(await text('#speed'), '325 words a minute');
  await tap('#slower');
  assert.equal(await text('#speed'), '300 words a minute');
  await tap('#sentence-next');
  assert.ok((await at()) >= 15, 'the next sentence');
  assert.equal(await playing(), true);
  await tap('#sentence-next');
  await tap('#sentence-back');
  assert.ok((await at()) < 45, 'back again');
  assert.equal(await playing(), true);
});

test('the progress line moved while it plays goes on from there; while paused it stays paused', async () => {
  mock.state.items.get('r-web').article = article(LONG);
  await open();
  await click('#begin');
  await drag(100);
  assert.equal(await playing(), true);
  await p.waitFor(`Number(document.querySelector('#progress').value) > 100`);
  await click('#play');
  await drag(20);
  assert.equal(await playing(), false);
  assert.equal(await p.evaluate(`document.querySelector('#progress').value`), '20');
});

test('no button moves at Pause or Play, and the five buttons are on one row', async () => {
  mock.state.items.get('r-web').article = article(LONG);
  const boxes = () => p.evaluate(`[...document.querySelectorAll('#stage .read-controls button')].map((b) => { const r = b.getBoundingClientRect(); return [r.left, r.top, r.width]; })`);
  for (const [width, height] of [...SIZES, [844, 340]]) {
    await p.goto(`${base}/__mock/blank`);
    await p.evaluate(`localStorage.clear()`);
    await view(width, height);
    await open();
    await click('#begin');
    const before = await boxes();
    assert.equal(before.length, 5);
    assert.equal(new Set(before.map(([, top]) => top)).size, 1, `one row at ${width}`);
    await click('#play');
    assert.equal(await visible('#context'), true);
    assert.deepEqual(await boxes(), before, `pause at ${width}x${height}`);
    await click('#play');
    assert.deepEqual(await boxes(), before, `play at ${width}x${height}`);
    assert.equal(await noSideways(), true, `${width}`);
  }
});

test('on a low screen the text stays readable after Pause, and the buttons stay on the screen', async () => {
  mock.state.items.get('r-web').article = article(LONG);
  for (const [width, height] of [[844, 390], [844, 340], [740, 300], [667, 260]]) {
    await p.goto(`${base}/__mock/blank`);
    await p.evaluate(`localStorage.clear()`);
    await view(width, height);
    await open();
    await click('#begin');
    await click('#play');
    const size = `${width}x${height}`;
    const got = await p.evaluate(`(() => {
      const box = (s) => document.querySelector(s).getBoundingClientRect();
      const buttons = [...document.querySelectorAll('#stage .read-controls button')].map((b) => b.getBoundingClientRect());
      const first = { word: box('#word').top, bar: box('.read-bar').bottom, buttons: Math.max(...buttons.map((r) => r.bottom)), context: box('#context').height };
      document.querySelector('#context').scrollIntoView({ block: 'end' });
      const r = box('#context');
      return { ...first, seen: Math.min(r.bottom, innerHeight) - Math.max(r.top, 0) };
    })()`);
    assert.ok(got.context >= 70, `paragraph at ${size}: ${got.context}`);
    assert.ok(got.seen >= 70, `paragraph scrolled into view at ${size}: ${got.seen}`);
    assert.ok(got.word >= got.bar, `word under the top bar at ${size}: ${got.word} < ${got.bar}`);
    assert.ok(got.buttons <= height, `buttons at ${size}: ${got.buttons}`);
  }
});

test('a page that has the room does not scroll', async () => {
  mock.state.items.get('r-web').article = article(LONG);
  for (const [width, height] of [[320, 568], [390, 844], [1280, 800]]) {
    await p.goto(`${base}/__mock/blank`);
    await p.evaluate(`localStorage.clear()`);
    await view(width, height);
    await open();
    await click('#begin');
    await click('#play');
    assert.equal(await p.evaluate(`document.documentElement.scrollHeight <= innerHeight`), true, `${width}x${height}`);
  }
});

test('a tap beside a button does not pause; a tap on the word does', async () => {
  await open();
  await click('#begin');
  const facts = await centre('.read-facts');
  await mouse(2, facts.y);
  await mouse(facts.x, facts.y);
  assert.equal(await playing(), true);
  const spot = await centre('#word');
  await mouse(spot.x, spot.y);
  assert.equal(await playing(), false);
});

const MIXED = Array.from({ length: 12 }, (_, i) => [
  { kind: 'heading', level: 2, text: `Part ${i + 1} of the text` },
  { kind: 'paragraph', text: 'A hook runs every time, so the rule holds even when the model is tired. Write the rule once and let the computer check it.' },
]).flat();

const speed = (wordsPerMinute) => p.evaluate(`localStorage.setItem('squirrel.read.settings', JSON.stringify({ speed: ${wordsPerMinute}, pauses: false }))`);
const progress = () => p.evaluate(`Number(document.querySelector('#progress').value)`);
const scrollTop = () => p.evaluate(`document.querySelector('#context').scrollTop`);
const inView = () => p.evaluate(`(() => { const b = document.querySelector('#context').getBoundingClientRect(), w = document.querySelector('#context [aria-current]').getBoundingClientRect(); return w.top >= b.top - 0.5 && w.bottom <= b.bottom + 0.5 && w.left >= b.left && w.right <= b.right; })()`);
const words = (count) => progress().then((from) => p.waitFor(`Number(document.querySelector('#progress').value) >= ${from + count}`, { what: `${count} words more` }));

test('while it plays at 1,000 words a minute, the one marked word is the word in the middle and it is in view', async () => {
  mock.state.items.get('r-web').article = article(MIXED);
  for (const [width, height] of SIZES) {
    await p.goto(`${base}/__mock/blank`);
    await p.evaluate(`localStorage.clear()`);
    await speed(1000);
    await view(width, height);
    await open();
    await click('#begin');
    const bad = await p.evaluate(`new Promise((resolve) => {
      const box = document.querySelector('#context');
      const bad = [];
      let count = 0;
      new MutationObserver((_, observer) => {
        const marked = box.querySelectorAll('[aria-current]');
        const shown = ['#before-text', '#letter', '#after-text'].map((s) => document.querySelector(s).textContent).join('');
        const b = box.getBoundingClientRect();
        const w = marked[0].getBoundingClientRect();
        if (marked.length !== 1 || marked[0].textContent !== shown || w.top < b.top - 0.5 || w.bottom > b.bottom + 0.5 || w.left < b.left || w.right > b.right || !box.checkVisibility({ visibilityProperty: true })) bad.push([shown, marked.length, w.top - b.top, b.bottom - w.bottom]);
        if (++count === 60) { observer.disconnect(); resolve(bad); }
      }).observe(box, { subtree: true, attributeFilter: ['aria-current'] });
    })`);
    assert.deepEqual(bad, [], `${width}x${height}`);
  }
});

test('the mark moves no line, and the text does not scroll while the word is in view', async () => {
  mock.state.items.get('r-web').article = article(MIXED);
  await open();
  await click('#begin');
  await click('#play');
  const boxes = () => p.evaluate(`[...document.querySelectorAll('#context .context-word')].slice(0, 60).map((w) => { const r = w.getBoundingClientRect(); return [r.left, r.top, r.width]; })`);
  await drag(0);
  const first = await boxes();
  const top = await scrollTop();
  for (let at = 1; at < 12; at++) {
    await drag(at);
    assert.deepEqual(await boxes(), first, `word ${at}`);
    assert.equal(await scrollTop(), top, `word ${at}`);
  }
  await drag(100);
  assert.notEqual(await scrollTop(), top, 'the page turns');
  assert.equal(await inView(), true);
  const offset = await p.evaluate(`document.querySelector('#context [aria-current]').offsetTop - document.querySelector('#context').scrollTop`);
  assert.ok(offset >= 0 && offset < 20, `the line of the word is at the top: ${offset}`);
});

test('a tap on a word while it plays goes on there', async () => {
  mock.state.items.get('r-web').article = article(MIXED);
  await open();
  await click('#begin');
  await tap('#context p:nth-of-type(1) .context-word:nth-of-type(8)');
  assert.equal(await playing(), true);
  const at = await progress();
  assert.ok(at >= 12 && at < 20, `${at}`);
});

test('a scroll of the reader stays while it plays, until he uses a control', async () => {
  mock.state.items.get('r-web').article = article(MIXED);
  const bottom = () => p.evaluate(`(() => { const b = document.querySelector('#context'); return b.scrollHeight - b.clientHeight; })()`);
  const scrolls = {
    wheel: async () => {
      const { x, y } = await centre('#context');
      await browser.send('Input.dispatchMouseEvent', { type: 'mouseWheel', x, y, deltaX: 0, deltaY: 5000 }, p.sessionId);
    },
    scrollbar: () => p.evaluate(`document.querySelector('#context').scrollTop = 100000`),
    keyboard: async () => {
      await p.evaluate(`document.querySelector('#context').focus()`);
      await key('End', 35);
    },
  };
  for (const [how, scroll] of Object.entries(scrolls)) {
    await p.goto(`${base}/__mock/blank`);
    await p.evaluate(`localStorage.clear()`);
    await speed(1000);
    await open();
    await click('#begin');
    await scroll();
    await p.waitFor(`document.querySelector('#context').scrollTop >= ${await bottom()} - 2`, { what: `the scroll by ${how}` });
    const put = await scrollTop();
    await words(20);
    assert.equal(await scrollTop(), put, how);
    assert.equal(await inView(), false, how);
    await click('#sentence-next');
    assert.equal(await inView(), true, `${how}, after Next sentence`);
  }
});

test('a scroll right at Start stays, and a scroll while paused stays when the screen turns', async () => {
  mock.state.items.get('r-web').article = article(MIXED);
  const frames = () => p.evaluate(`new Promise((resolve) => { requestAnimationFrame(() => requestAnimationFrame(resolve)); })`);
  await open();
  await p.evaluate(`document.querySelector('#begin').click(); document.querySelector('#context').scrollTop = 100000`);
  await frames();
  await words(3);
  assert.equal(await inView(), false, 'at Start');
  await click('#play');
  await click('#sentence-next');
  assert.equal(await inView(), true);
  await p.evaluate(`document.querySelector('#context').scrollTop = 100000`);
  await frames();
  await view(320, 568);
  await frames();
  assert.equal(await inView(), false, 'after the turn');
});

test('the word stays in view when the screen turns', async () => {
  mock.state.items.get('r-web').article = article(MIXED);
  await open();
  await click('#begin');
  await click('#play');
  await drag(150);
  for (const [width, height] of [[844, 390], [320, 568], [1280, 800]]) {
    await view(width, height);
    await p.evaluate(`new Promise((resolve) => { requestAnimationFrame(() => requestAnimationFrame(resolve)); })`);
    assert.equal(await inView(), true, `${width}x${height}`);
  }
});

test('code is marked as a whole, a tap on it shows it, and Play goes on after it', async () => {
  await open();
  await click('#begin');
  await click('#play');
  await click('#context pre');
  assert.equal(await playing(), true);
  await click('#word');
  assert.equal(await p.evaluate(`document.querySelector('#context pre').getAttribute('aria-current')`), 'true');
  assert.equal(await p.evaluate(`document.querySelectorAll('#context [aria-current]').length`), 1);
  await click('#play');
  assert.equal(await word(), 'Block');
});

test('the bar, the word and the buttons do not move at Start, Pause, Play and a new paragraph', async () => {
  mock.state.items.get('r-web').article = article(MIXED);
  const boxes = () => p.evaluate(`[...document.querySelectorAll('.read-bar, #word, #stage .read-controls button')].map((e) => { const r = e.getBoundingClientRect(); return [r.left, r.top, r.width, r.height]; })`);
  for (const [width, height] of SIZES) {
    await p.goto(`${base}/__mock/blank`);
    await p.evaluate(`localStorage.clear()`);
    await view(width, height);
    await open();
    await click('#begin');
    const first = await boxes();
    for (const step of [() => click('#play'), () => drag(3), () => drag(40), () => click('#play'), () => drag(200)]) {
      await step();
      assert.deepEqual(await boxes(), first, `${width}x${height}`);
    }
  }
});

test('a text of 20,000 words opens fast and keeps the pace', async () => {
  const sentence = 'A hook runs every time, so the rule holds even when the model is tired. ';
  const paragraphs = (count) => Array.from({ length: count }, () => ({ kind: 'paragraph', text: sentence.repeat(4) }));
  const run = async (blocks) => {
    mock.state.items.get('r-web').article = article(blocks);
    await p.goto(`${base}/__mock/blank`);
    await p.evaluate(`localStorage.clear()`);
    await speed(1000);
    const opening = Date.now();
    await open();
    const opened = Date.now() - opening;
    await click('#begin');
    await words(15);
    const began = await p.evaluate(`performance.now()`);
    const from = await progress();
    await words(100);
    const pace = await p.evaluate(`(performance.now() - ${began}) / (Number(document.querySelector('#progress').value) - ${from})`);
    return { opened, pace };
  };
  const short = await run(paragraphs(4));
  const long = await run(paragraphs(334));
  assert.ok(Number(await p.evaluate(`document.querySelector('#progress').max`)) >= 20000);
  assert.ok(long.opened < 2000, `opened in ${long.opened} ms`);
  assert.ok(long.pace <= short.pace * 1.1, `${long.pace} ms a word, short: ${short.pace}`);
});

test('the text has a name, takes the focus, is not a live region and shows HTML as text', async () => {
  await open();
  await click('#begin');
  assert.equal(await p.evaluate(`(() => { const box = document.querySelector('#context'); box.focus(); return document.activeElement === box; })()`), true);
  assert.equal(await p.evaluate(`document.querySelector('#context').closest('[aria-live], [role="status"], [role="log"], [role="alert"]') ?? document.querySelector('#context [aria-live]')`), null);
  assert.equal(await p.evaluate(`document.querySelectorAll('#context img').length`), 0);
  assert.match(await text('#context'), /<img src=x onerror="window\.pwned=1"> is shown as text\./);
  const { nodes } = await browser.send('Accessibility.getFullAXTree', {}, p.sessionId);
  assert.equal(nodes.filter((n) => !n.ignored && n.role?.value === 'region' && n.name?.value === 'The text with the current word').length, 1);
});

test('screens for the proof', { skip: !process.env.SHOT }, async () => {
  const shot = async (name) => {
    const { data } = await browser.send('Page.captureScreenshot', { format: 'png' }, p.sessionId);
    await writeFile(`${process.env.SHOT}${name}.png`, Buffer.from(data, 'base64'));
  };
  for (const [width, height] of [[390, 844], [1280, 800], [844, 340], [844, 390], [740, 300]]) {
    for (const scheme of ['light', 'dark']) {
      const name = (screen) => `-${screen}-${width}-${scheme}`;
      await p.goto(`${base}/__mock/blank`);
      await p.evaluate(`localStorage.clear()`);
      await view(width, height);
      await emulate(scheme);
      await open();
      await shot(name('start'));
      await click('#begin');
      await drag(14);
      await new Promise((resolve) => { setTimeout(resolve, 300); });
      await shot(name('word'));
      await space();
      await drag(12);
      await shot(name('pause'));
      await p.speedUp(20);
      await drag(Number(await p.evaluate(`document.querySelector('#progress').max`)) - 3);
      await click('#play');
      await waitVisible('#end');
      await waitVisible('#mark-read');
      await shot(name('end'));
    }
  }
  await view(390, 500);
  await emulate('light', 'no-preference');
  await p.goto(`${base}/__mock/blank`);
  await p.evaluate(`localStorage.clear()`);
  await open();
  await click('#begin');
  const began = Date.now();
  for (let frame = 0; Date.now() - began < 5000; frame++) {
    await shot(`-frame-${String(frame).padStart(3, '0')}-${Date.now() - began}`);
    await new Promise((resolve) => { setTimeout(resolve, 40); });
  }
});

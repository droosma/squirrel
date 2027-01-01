// The list of all learnings (learned.html, capture contract v23) in headless Chromium against the mock API, with the sample
// learnings of the design sketch. Run: cd web && npm run e2e. SHOT=<path prefix> also writes the three filters at 390 and
// 1280 px, by day and by night.
import { after, before, beforeEach, test } from 'node:test';
import assert from 'node:assert/strict';
import { writeFile } from 'node:fs/promises';
import { launch } from './browser.mjs';
import { createMockApi } from './mock-api.mjs';

let mock;
let base;
let browser;
let p;

const SAMPLE = [
  ['short', 'Keep CLAUDE.md to what Claude cannot see in the code', 'Shouted rules and descriptions make newer models apply them too widely.', ['blog', 'reel']],
  ['rules', 'Turn hard rules into deny rules, hooks or CI checks', '“Never” in a text is still up to the model. A gate is not.', ['blog', 'reel']],
  ['auto', 'Let auto mode approve commands', 'In a test it caught 89% of the dangerous commands. People caught 14%.', ['blog', 'reel']],
  ['undo', 'Block what you cannot undo', 'Ask yourself if you could take a wrong action back. If not, make it a deny rule.', ['blog', 'guard']],
  ['box', 'Run commands in a sandbox', 'A deny rule sees only the text of a command, not what it does while it runs.', ['blog', 'guard']],
  ['tests', 'Let Claude pass tests that were there first', 'Then the checks decide if it is done, and not the one who wrote it.', ['blog', 'guard']],
  ['review', 'Let a fresh Claude review every change', 'The one that wrote the code should not approve its own work.', ['blog']],
  ['lead', 'Let one main session start the others', 'Starting sessions is the last step that you still do by hand.', ['blog']],
  ['own', 'Run the tests on computers you already have', 'His GitHub bill of $20 a month went to zero. The computers did cost $10,000.', ['dorm']],
];

const learning = ([id, text, why, by], i, done = false) => ({
  id, text, why, how: null, done, createdAt: `2026-12-${String(20 - i).padStart(2, '0')}T10:00:00.000Z`, asks: [],
  sources: by.map((itemId, n) => ({ itemId, title: itemId, url: `https://example.com/${itemId}`, sourceType: 'web', creator: null, text, why, quote: null, original: n === 0, about: null })),
});
const sample = () => SAMPLE.map((l, i) => learning(l, i));
const many = (n) => Array.from({ length: n }, (_, i) => learning([`m${String(i).padStart(3, '0')}`, `Learning ${i}`, 'Why.', ['blog']], 0));

const view = (width, height = 844) => browser.send('Emulation.setDeviceMetricsOverride', { width, height, deviceScaleFactor: 1, mobile: width < 700 }, p.sessionId);
const emulate = (scheme) => browser.send('Emulation.setEmulatedMedia', { features: [{ name: 'prefers-color-scheme', value: scheme }, { name: 'prefers-reduced-motion', value: 'reduce' }] }, p.sessionId);
const block = (urls) => browser.send('Network.setBlockedURLs', { urls }, p.sessionId);
const text = (selector) => p.evaluate(`document.querySelector(${JSON.stringify(selector)})?.textContent ?? null`);
const texts = (selector) => p.evaluate(`[...document.querySelectorAll(${JSON.stringify(selector)})].map((n) => n.textContent)`);
const click = (selector) => p.evaluate(`document.querySelector(${JSON.stringify(selector)}).click()`);
const visible = (selector) => p.evaluate(`document.querySelector(${JSON.stringify(selector)})?.checkVisibility() ?? false`);
const settled = (expression, what) => p.waitFor(expression, { what });
const rowCount = (n) => settled(`document.querySelectorAll('#list li').length === ${n}`, `${n} rows`);
const status = (words) => settled(`document.querySelector('#learned-status').textContent === ${JSON.stringify(words)}`, words);
const titles = () => texts('#list b');
const pressed = () => texts('#learned-filters [aria-pressed="true"]');
const search = () => p.evaluate('location.search');
const EMPTY = 'No learnings yet. They come with the next link that you save. Older links follow by themselves.';

async function open(query = '') {
  await p.goto(`${base}/learned.html${query}`);
  await settled(`!['', 'Loading...'].includes(document.querySelector('#learned-status').textContent) || document.querySelector('#list li') !== null`, `the list ${query}`);
}

before(async () => {
  mock = createMockApi();
  base = await mock.listen();
  browser = await launch({ extraArgs: process.env.CI ? ['--no-sandbox'] : [] });
  p = await browser.newPage();
  await browser.send('Page.enable', {}, p.sessionId);
  await browser.send('Network.enable', {}, p.sessionId);
});

beforeEach(async () => {
  await block([]);
  await p.goto(`${base}/__mock/blank`);
  Object.assign(mock.state, { offline: false, auth: true, requests: [], learningFailures: 0 });
  mock.state.learnings = sample();
  mock.state.topics = [{ id: 't1', name: 'agentic-os', kind: 'topic', state: 'active', itemCount: 1, itemIds: ['guard'], items: [], entities: [], digest: null }];
  await view(390);
  await emulate('light');
});

after(async () => {
  await browser?.close();
  await mock?.close();
});

test('the three filters, each in the address, with the number of links and the ticks', async () => {
  mock.state.learnings.find((l) => l.id === 'own').done = true;
  await open();
  assert.equal(await text('#count'), '9 learnings from 4 links. You do 1 of them.');
  assert.deepEqual(await texts('#learned-filters button'), ['Most heard', 'Newest', 'Not doing yet']);
  assert.deepEqual(await pressed(), ['Most heard']);
  assert.deepEqual((await titles()).slice(0, 2), [SAMPLE[0][1], SAMPLE[1][1]]);
  assert.equal(await text('#list li:first-child .count'), '2');
  assert.equal(await text('#list li:first-child .why'), SAMPLE[0][2]);
  assert.equal(await p.evaluate(`document.querySelector('#list li:first-child a').getAttribute('href')`), '/learning.html?id=short');
  assert.equal(await text('#list li.done .n'), '✓You do this.');
  assert.equal(await p.evaluate(`document.querySelector('header .tabs a[aria-current]').textContent`), 'Topics');

  await click('[data-filter="newest"]');
  await settled(`document.querySelector('#list b')?.textContent === ${JSON.stringify(SAMPLE[0][1])} && document.querySelectorAll('#list li')[2].textContent.includes('auto mode')`, 'newest first');
  assert.equal(await search(), '?filter=newest');
  assert.deepEqual(await pressed(), ['Newest']);
  assert.deepEqual(await titles(), SAMPLE.map((l) => l[1]));

  await click('[data-filter="todo"]');
  await rowCount(8);
  assert.equal(await search(), '?filter=todo');
  assert.ok(!(await titles()).includes(SAMPLE[8][1]));
  assert.equal(await text('#count'), '9 learnings from 4 links. You do 1 of them.');
  await p.goto(`${base}/learned.html?filter=todo`);
  await rowCount(8);
  assert.deepEqual(await pressed(), ['Not doing yet']);

  await click('[data-filter="heard"]');
  await rowCount(9);
  assert.equal(await search(), '');
});

test('a ticked learning that no link says has these words and no acorns', async () => {
  Object.assign(mock.state.learnings.find((l) => l.id === 'own'), { done: true, sources: [] });
  await open();
  assert.equal(await text('#list li.done .gone'), 'No link says this any more');
  assert.equal(await p.evaluate(`document.querySelector('#list li.done b').getBoundingClientRect().width > 200`), true);
  assert.equal(await p.evaluate(`document.querySelector('#list li.done .acorns')`), null);
});

test('one topic: only its learnings, its name, the way back, and the filters keep it', async () => {
  await open('?topicId=t1');
  await rowCount(3);
  await settled(`document.querySelector('#count').textContent === '3 learnings in “agentic-os” from 2 links.'`, 'the name of the topic');
  assert.equal(await p.evaluate(`document.querySelector('#to-topic').getAttribute('href')`), '/topics.html?id=t1');
  assert.deepEqual(mock.state.requests.filter((r) => r.path.startsWith('/api/topics/')), [], 'the name does not need the topic in full');
  await click('[data-filter="todo"]');
  await rowCount(3);
  assert.equal(await search(), '?filter=todo&topicId=t1');
  await open('?topicId=none');
  assert.equal(await text('#learned-status'), EMPTY);
  assert.equal(await text('#count'), '0 learnings in this topic.');
});

test('the Topics page has the switch to the list, and the page of a topic has its learnings', async () => {
  await p.goto(`${base}/topics.html`);
  await settled(`document.querySelector('#topics li') !== null`, 'the topics');
  assert.deepEqual(await texts('#topic-list .seg3 a'), ['Topics', 'Learnings']);
  await click('#topic-list .seg3 a[href="/learned.html"]');
  await settled(`location.pathname === '/learned.html' && document.querySelectorAll('#list li').length === 9`, 'the list');
  assert.equal(await visible('#learned-of'), false);
  await p.goto(`${base}/topics.html?id=t1`);
  await settled(`document.querySelector('#topic-learned')?.checkVisibility() === true`, 'the link of the topic');
  assert.equal(await text('#topic-learned a'), 'What this topic taught you');
  await click('#topic-learned a');
  await settled(`location.search === '?topicId=t1' && document.querySelectorAll('#list li').length === 3`, 'the learnings of the topic');
});

test('50 at a time with "Show more", and an empty list and all ticked say so', async () => {
  mock.state.learnings = many(70);
  await open();
  await rowCount(50);
  assert.equal(await text('#count'), '70 learnings from 1 link.');
  await click('#more');
  await rowCount(70);
  assert.equal(await visible('#more'), false);
  assert.equal(await p.evaluate(`document.activeElement.querySelector('b').textContent`), 'Learning 50');

  mock.state.learnings = [];
  await open();
  assert.equal(await text('#learned-status'), EMPTY);
  assert.equal(await visible('#sheet'), false);
  assert.equal(await visible('#more'), false);

  mock.state.learnings = sample().map((l) => ({ ...l, done: true }));
  await open('?filter=todo');
  assert.equal(await text('#learned-status'), 'You do all of them.');
});

test('tick a learning and go back: it is gone from "Not doing yet" and the place in the list stays', async () => {
  mock.state.learnings = many(70);
  await open('?filter=todo');
  await rowCount(50);
  await click('#more');
  await rowCount(70);
  await p.evaluate(`document.querySelectorAll('#list a')[55].scrollIntoView({ block: 'center' })`);
  const y = await p.evaluate('scrollY');
  assert.ok(y > 1000);
  await p.evaluate(`document.querySelectorAll('#list a')[55].click()`);
  await settled(`location.pathname === '/learning.html' && document.querySelector('#learning .tick') !== null`, 'the learning');
  await click('#learning .tick');
  await settled(`document.querySelector('#note-text').textContent === 'Ticked off.'`, 'the tick');
  await click('#back');
  await settled(`location.pathname === '/learned.html' && document.querySelectorAll('#list li').length === 69 && scrollY > 0`, 'the list again');
  assert.ok(!(await titles()).includes('Learning 55'));
  assert.equal(await text('#list li:nth-child(56) b'), 'Learning 56');
  assert.ok(Math.abs(await p.evaluate('scrollY') - y) < 5);
  assert.equal(await search(), '?filter=todo');
});

test('offline, a server error and signed out each say what happened; a failed "Show more" keeps the list', async () => {
  mock.state.learnings = many(70);
  await open();
  await rowCount(50);
  mock.state.learningFailures = 1;
  await click('#more');
  await status('Could not load the learnings (HTTP 500).');
  await block(['*/api/learnings*']);
  await click('#more');
  await status('Offline. The learnings cannot be loaded.');
  assert.equal((await titles()).length, 50);
  await click('[data-filter="newest"]');
  await status('Offline. The learnings cannot be loaded.');
  assert.equal((await titles()).length, 0);
  await block([]);
  await click('[data-filter="heard"]');
  await rowCount(50);
  mock.state.offline = true;
  await open();
  assert.equal(await text('#learned-status'), 'Offline. The learnings cannot be loaded.');
  Object.assign(mock.state, { offline: false, auth: false });
  await p.goto(`${base}/learned.html`);
  await settled(`document.querySelector('#banner').checkVisibility()`, 'the sign-in banner');
});

test('no text of a model becomes HTML', async () => {
  const bad = '<img src=x onerror="window.pwned=1">';
  mock.state.learnings = [learning(['x', bad, bad, ['blog']], 0)];
  await open();
  assert.equal(await text('#list b'), bad);
  assert.equal(await p.evaluate(`document.querySelector('#list img') === null && window.pwned === undefined`), true);
});

test('by day and by night, at 360, 390 and 1280 px, the page stays inside the window', async () => {
  mock.state.learnings.find((l) => l.id === 'box').done = true;
  for (const scheme of ['light', 'dark']) {
    await emulate(scheme);
    for (const width of [360, 390, 1280]) {
      await view(width);
      for (const [filter, rows] of [['heard', 9], ['newest', 9], ['todo', 8]]) {
        await open(filter === 'heard' ? '' : `?filter=${filter}`);
        await rowCount(rows);
        assert.equal(await p.evaluate(`document.documentElement.scrollWidth <= innerWidth`), true, `${filter} ${width} ${scheme}`);
        assert.equal(await p.evaluate(`[...document.querySelectorAll('#learned a, #learned button')].filter((n) => n.checkVisibility()).every((n) => n.getBoundingClientRect().height >= 44)`), true);
        if (width >= 390) assert.equal(await p.evaluate(`new Set([...document.querySelectorAll('[data-filter]')].map((n) => n.getBoundingClientRect().top)).size`), 1, `one row of filters at ${width}`);
        if (!process.env.SHOT) continue;
        await view(width, await p.evaluate(`document.documentElement.scrollHeight`));
        const { data } = await browser.send('Page.captureScreenshot', {}, p.sessionId);
        await writeFile(`${process.env.SHOT}-${filter}-${width}-${scheme}.png`, Buffer.from(data, 'base64'));
        await view(width);
      }
    }
  }
});

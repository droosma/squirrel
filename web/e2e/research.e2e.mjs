// Start research from the Topics page (capture contract v18) in headless Chromium against the mock API.
// Run: cd web && npm run e2e. SHOT=<path prefix> also writes the page and the dialog at 390 and 1280 px, light and dark.
import { after, before, beforeEach, test } from 'node:test';
import assert from 'node:assert/strict';
import { writeFile } from 'node:fs/promises';
import { launch } from './browser.mjs';
import { createMockApi } from './mock-api.mjs';

let mock;
let base;
let browser;
let p;

const view = (width) => browser.send('Emulation.setDeviceMetricsOverride', { width, height: 844, deviceScaleFactor: 1, mobile: width < 700 }, p.sessionId);
const emulate = (scheme) => browser.send('Emulation.setEmulatedMedia', { features: [{ name: 'prefers-color-scheme', value: scheme }, { name: 'prefers-reduced-motion', value: 'reduce' }] }, p.sessionId);
const posts = () => mock.state.requests.filter((r) => r.method === 'POST' && r.path === '/api/research').map((r) => r.body);
const cards = () => p.evaluate(`[...document.querySelectorAll('#topics > li')].map((li) => li.querySelector('h3').textContent)`);
const focused = () => p.evaluate(`document.activeElement.id || document.activeElement.name || document.activeElement.textContent`);
const click = (selector) => p.evaluate(`document.querySelector(${JSON.stringify(selector)}).click()`);
const SUGGESTION = '[data-topic="s1"]';
const OPEN = `document.querySelector('.research-dialog[open]') !== null`;
const ERROR = `document.querySelector('.research-dialog .error')?.textContent`;

const topic = (id, name, state, extra = {}) => ({ id, name, state, itemIds: [], ...extra });

async function open(count = 4) {
  await p.goto(`${base}/topics.html`);
  await p.waitFor(`document.querySelectorAll('#topics > li').length === ${count}`, { what: 'the topics' });
}

async function ask(question) {
  if (question) await p.type('.research-dialog input', question);
  await click('.research-dialog button[type=submit]');
}

before(async () => {
  mock = createMockApi();
  base = await mock.listen();
  browser = await launch({ extraArgs: process.env.CI ? ['--no-sandbox'] : [] });
  p = await browser.newPage();
});

beforeEach(async () => {
  Object.assign(mock.state, { researchServed: true, digestRun: null, digestMs: 600, requests: [] });
  mock.state.topics = [
    topic('s1', 'Learning from mistakes', 'proposed'),
    topic('a1', 'Distributed systems', 'active', { digest: 'Logs, locks and retries.' }),
    topic('s2', '3D printing', 'proposed'),
    topic('r1', 'AI at home', 'active'),
  ];
  mock.state.research = [{ id: 'res1', topicId: 'r1', name: 'AI at home', question: 'Can I run a useful AI model at home?', status: 'running', stopped: false, answer: null, citations: [], findings: [], questions: [], sources: [], updatedAt: null, error: null, web: true, nextLookAt: null, suggestions: [] }];
  await view(390);
  await emulate('light');
});

after(async () => {
  await browser?.close();
  await mock?.close();
});

test('research comes first with its lantern, question and state, then active topics, then suggestions', async () => {
  await open();
  assert.deepEqual(await cards(), ['AI at home', 'Distributed systems', 'Learning from mistakes', '3D printing']);
  const first = `document.querySelector('#topics > li')`;
  assert.equal(await p.evaluate(`${first}.querySelector('.meta .lamp').nextSibling.textContent.startsWith('research · ')`), true);
  assert.equal(await p.evaluate(`${first}.querySelector('.question').textContent`), 'Can I run a useful AI model at home?');
  assert.equal(await p.evaluate(`${first}.querySelector('.research-state').textContent`), 'Working on it');
  assert.equal(await p.evaluate(`getComputedStyle(document.querySelector('.lamp')).width`), '12px');
  assert.deepEqual(await p.evaluate(`[...document.querySelectorAll('.research-this')].map((b) => b.closest('li').querySelector('.meta').textContent.split(' · ')[0])`), ['active', 'suggestion', 'suggestion']);
  assert.equal(await p.evaluate(`document.documentElement.scrollWidth <= 390`), true);
});

test('New research sends the question and opens the page of the research', async () => {
  await open();
  await click('#new-research');
  await ask('What is a good home server?');
  await p.waitFor(`location.search === '?id=topic5' && document.getElementById('topic-name').textContent === 'What is a good home server'`, { what: 'the research page' });
  assert.deepEqual(posts(), [{ question: 'What is a good home server?', web: true }]);
});

test('Research this sends the topic of the suggestion and opens its page', async () => {
  await open();
  await click(SUGGESTION);
  await ask('How do good teams learn?');
  await p.waitFor(`location.search === '?id=s1' && document.getElementById('topic-name').textContent === 'Learning from mistakes'`, { what: 'the research page' });
  assert.deepEqual(posts(), [{ question: 'How do good teams learn?', topicId: 's1', web: true }]);
});

test('Research this on an active topic without research sends its topicId', async () => {
  mock.state.topics.push(topic('old', 'Old hobby', 'archived'));
  await open(5);
  assert.equal(await p.evaluate(`document.querySelector('[data-topic="old"], [data-topic="r1"]')`), null);
  await click('[data-topic="a1"]');
  await ask('Which lock do I need?');
  await p.waitFor(`location.search === '?id=a1' && document.getElementById('topic-name').textContent === 'Distributed systems'`, { what: 'the research page' });
  assert.deepEqual(posts(), [{ question: 'Which lock do I need?', topicId: 'a1', web: true }]);
});

const SWITCH = `document.querySelector('.research-dialog [role="switch"]')`;

test('the dialog names the three places before research starts, and the switch is on', async () => {
  await open();
  await click('#new-research');
  assert.equal(await p.evaluate(`${SWITCH}.checked`), true);
  assert.equal(await p.evaluate(`${SWITCH}.closest('label').textContent`), 'Also look for new sources on the web');
  assert.equal(await p.evaluate(`document.getElementById(${SWITCH}.getAttribute('aria-describedby')).textContent`), 'Search words go to Hacker News, GitHub and arXiv. You decide what counts.');
  assert.equal(await p.evaluate(`document.getElementById('research-web-note').checkVisibility()`), true);
  assert.deepEqual(posts(), []);
});

test('the switch off starts research without the search, and the page does not ask again', async () => {
  await open();
  await click('#new-research');
  await p.evaluate(`${SWITCH}.click()`);
  await ask('What is a good home server?');
  await p.waitFor(`location.search === '?id=topic5' && document.querySelector('#research .research-state-line') !== null && document.querySelector('#research h1').textContent !== ''`, { what: 'the research page' });
  assert.deepEqual(posts(), [{ question: 'What is a good home server?', web: false }]);
  assert.equal(await p.evaluate(`document.querySelector('.web-ask').checkVisibility()`), false);
});

test('a server without web has no switch in the dialog', async () => {
  delete mock.state.research[0].web;
  await open();
  await click('#new-research');
  assert.equal(await p.evaluate(`${SWITCH}`), null);
  await ask('What is a good home server?');
  await p.waitFor(`location.search === '?id=topic5'`, { what: 'the research page' });
  assert.deepEqual(posts(), [{ question: 'What is a good home server?' }]);
});

test('an empty question keeps the dialog, puts the focus in the field and says why', async () => {
  await open();
  await click('#new-research');
  await p.evaluate(`document.querySelector('.research-dialog button[type=submit]').focus()`);
  await ask('');
  assert.equal(await p.evaluate(OPEN), true);
  assert.equal(await p.evaluate(ERROR), 'Write your question first.');
  assert.equal(await focused(), 'question');
  assert.deepEqual(posts(), []);
});

test('a 409 names the reason', async () => {
  await open();
  await click(SUGGESTION);
  mock.state.research.push({ id: 'other', topicId: 's1', question: 'q', status: 'ready', stopped: false });
  await ask('How do good teams learn?');
  await p.waitFor(`${ERROR} === 'This topic already has research.'`, { what: 'the reason' });
  assert.equal(await p.evaluate(OPEN), true);
  assert.equal(await p.evaluate(`document.querySelector('.research-dialog button[type=submit]').disabled`), false);
});

test('keyboard only: open, type, Escape gives the focus back; open again and start', async () => {
  await open();
  await p.evaluate(`document.getElementById('new-research').focus()`);
  await p.press('Enter');
  await p.waitFor(OPEN, { what: 'the dialog' });
  assert.equal(await focused(), 'question');
  await p.type('.research-dialog input', 'Why is the sky blue?');
  await p.press('Escape');
  await p.waitFor(`document.querySelector('.research-dialog') === null`, { what: 'closed' });
  assert.equal(await focused(), 'new-research');
  await p.press('Enter');
  await p.waitFor(OPEN, { what: 'the dialog again' });
  await p.type('.research-dialog input', 'Why is the sky blue?');
  await p.press('Enter');
  await p.waitFor(`location.search === '?id=topic5'`, { what: 'the research page' });
});

test('Escape gives the focus back to the suggestion after the list was drawn again', async () => {
  mock.state.digestRun = { id: 'run', status: 'running' };
  await open();
  await click(SUGGESTION);
  await p.evaluate(`window.old = document.querySelector('${SUGGESTION}')`);
  await p.waitFor(`!window.old.isConnected`, { what: 'the list drawn again' });
  await p.press('Escape');
  await p.waitFor(`document.querySelector('.research-dialog') === null`, { what: 'closed' });
  assert.equal(await p.evaluate(`document.activeElement.dataset.topic`), 's1');
});

test('a server without researchId: the page works as before', async () => {
  mock.state.researchServed = false;
  await open();
  assert.deepEqual(await cards(), ['Learning from mistakes', 'Distributed systems', '3D printing', 'AI at home']);
  assert.equal(await p.evaluate(`document.getElementById('new-research').hidden`), true);
  assert.equal(await p.evaluate(`document.querySelectorAll('.research-this, .lamp').length`), 0);
  assert.equal(await p.evaluate(`document.querySelector('#topics .meta').textContent`), 'proposed · 0 items');
  assert.ok(!mock.state.requests.some((r) => r.path.startsWith('/api/research')));
});

test('screenshots', { skip: !process.env.SHOT }, async () => {
  const shot = async (name) => {
    const { data } = await browser.send('Page.captureScreenshot', { format: 'png' }, p.sessionId);
    await writeFile(`${process.env.SHOT}${name}.png`, Buffer.from(data, 'base64'));
  };
  for (const scheme of ['light', 'dark']) {
    for (const width of [390, 1280]) {
      await view(width);
      await emulate(scheme);
      await open();
      await p.evaluate(`document.fonts.ready.then(() => new Promise((r) => setTimeout(r, 500)))`);
      await shot(`topics-${width}-${scheme}`);
      await click(SUGGESTION);
      await p.type('.research-dialog input', 'How do good teams learn from mistakes?');
      await p.evaluate(`new Promise((r) => setTimeout(r, 300))`);
      await shot(`dialog-${width}-${scheme}`);
    }
  }
});

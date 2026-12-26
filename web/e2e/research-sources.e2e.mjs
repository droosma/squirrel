// New sources on the research page (capture contract v19) in headless Chromium against the mock API.
// Run: cd web && npm run e2e. SHOT=<path prefix> also writes the page and the dialog at 390 and 1280 px, by day and by night.
import { after, before, beforeEach, test } from 'node:test';
import assert from 'node:assert/strict';
import { writeFile } from 'node:fs/promises';
import { launch } from './browser.mjs';
import { createMockApi } from './mock-api.mjs';

let mock;
let base;
let browser;
let p;

const suggestion = (id, title, place, reason) => ({ id, title, url: `https://example.com/${id}`, place, reason, foundAt: '2026-12-26T08:00:00.000Z' });
const TWO = () => [
  suggestion('s1', 'Show HN: a silent inference box', 'hackernews', 'A builder measured the power that it draws.'),
  suggestion('s2', 'ggml-org/llama.cpp', 'github', 'Runs models on a normal processor.'),
];
const FOUR = () => [...TWO(), suggestion('s3', 'Small language models: a survey', 'arxiv', 'Compares small models.'), suggestion('s4', 'A fourth one', 'lobsters', '<b>bold</b>')];

const sample = () => ({
  id: 'res1', topicId: 'r1', name: 'AI at home', question: 'Can I run a useful AI model at home?', status: 'ready', stopped: false,
  answer: 'Yes, for small daily jobs [1].', citations: ['l1'], findings: [],
  questions: [{ id: 'q1', text: 'What does it cost in electricity per month?', origin: 'model', state: 'open' }, { id: 'q2', text: 'Which model writes good Dutch?', origin: 'model', state: 'open' }],
  sources: [{ id: 'l1', title: 'Small models on a laptop', url: 'https://example.com/l1', sourceType: 'web', capturedAt: '2026-12-20T10:00:00.000Z', summary: 'What runs well on a laptop.' }],
  updatedAt: '2026-12-20T10:00:00.000Z', error: null,
  web: true, nextLookAt: '2099-01-04T12:00:00.000Z', suggestions: TWO(),
});

const research = () => mock.state.research[0];
const push = () => mock.push({ type: 'research', id: 'res1', status: research().status });
const texts = (selector) => p.evaluate(`[...document.querySelectorAll(${JSON.stringify(selector)})].filter((n) => n.checkVisibility()).map((n) => n.textContent)`);
const text = (selector) => p.evaluate(`document.querySelector(${JSON.stringify(selector)})?.textContent ?? null`);
const waitText = (selector, value) => p.waitFor(`document.querySelector(${JSON.stringify(selector)})?.textContent === ${JSON.stringify(value)}`, { what: `${selector}: ${value}` });
const titles = () => texts('.found-card h3');
const focusedText = () => p.evaluate(`(document.activeElement.querySelector('h3') ?? document.activeElement).textContent`);
const posts = () => mock.state.requests.filter((r) => r.method === 'POST').map((r) => r.path);
const stateLine = () => text('.research-state-line');
const view = (width, height = 800) => browser.send('Emulation.setDeviceMetricsOverride', { width, height, deviceScaleFactor: 1, mobile: false }, p.sessionId);
const emulate = (scheme) => browser.send('Emulation.setEmulatedMedia', { features: [{ name: 'prefers-color-scheme', value: scheme }] }, p.sessionId);
const CARD = (n) => `.found-card:nth-child(${n})`;
const control = (card, name) => `[...document.querySelectorAll('${card} button')].find((b) => b.textContent === '${name}')`;
const LOOK = `document.querySelector('[data-question="q1"] .look button')`;
const menu = (name) => `[...document.querySelectorAll('.research-menu button')].find((b) => b.textContent === '${name}')`;

async function open({ live = true } = {}) {
  mock.state.live = live;
  await p.goto(`${base}/topics.html?id=r1`);
  await p.waitFor(`document.querySelector('[data-section="sources"] li, [data-section="sources"] .status') !== null`, { what: 'the research' });
  if (live) {
    for (let i = 0; i < 100 && mock.liveClients() === 0; i++) await new Promise((r) => setTimeout(r, 50));
    assert.ok(mock.liveClients() > 0, 'the live socket');
  }
}

/** Presses a key on the focused control, as a keyboard user does. */
async function keyboard(target, key) {
  await p.evaluate(`${target}.focus()`);
  if (key === 'Enter') return p.press('Enter');
  for (const type of ['keyDown', 'keyUp']) await browser.send('Input.dispatchKeyEvent', { type, key: ' ', code: 'Space', windowsVirtualKeyCode: 32, text: type === 'keyDown' ? ' ' : undefined }, p.sessionId);
}

before(async () => {
  mock = createMockApi();
  base = await mock.listen();
  browser = await launch({ extraArgs: process.env.CI ? ['--no-sandbox'] : [] });
  p = await browser.newPage();
});

beforeEach(async () => {
  await p.goto(`${base}/__mock/blank`);
  await p.evaluate(`localStorage.clear()`);
  Object.assign(mock.state, { live: false, webServed: true, researchServed: true, requests: [], researchFailures: 0, sourceFailures: 0, lookRefusal: null });
  mock.state.items.clear();
  mock.seed([{ id: 'l1', url: 'https://example.com/l1', title: 'Small models on a laptop', status: 'summarised', tags: [], capturedAt: '2026-12-20T10:00:00.000Z' }]);
  mock.state.topics = [{ id: 'r1', name: 'AI at home', state: 'active', itemIds: ['l1'] }];
  mock.state.research = [sample()];
  await view(390);
  await emulate('light');
});

after(async () => {
  await browser?.close();
  await mock?.close();
});

test('a card per suggestion is above the sources, with title, place, reason, Keep and Skip', async () => {
  research().suggestions = [TWO()[0]];
  await open();
  assert.deepEqual(await texts('.found-card > *:not(.error):not(.actions)'), ['Squirrel found a new one', 'Show HN: a silent inference box', 'Hacker News', 'A builder measured the power that it draws.']);
  assert.deepEqual(await texts('.found-card button'), ['Keep', 'Skip']);
  assert.equal(await p.evaluate(`document.querySelector('.found-card h3 a').href`), 'https://example.com/s1');
  assert.equal(await p.evaluate(`!!(document.querySelector('.found-card').compareDocumentPosition(document.querySelector('[data-section="sources"]')) & Node.DOCUMENT_POSITION_FOLLOWING)`), true);
});

test('more than two fold behind "Show all", and markup shows as text', async () => {
  research().suggestions = FOUR();
  await open();
  assert.equal((await titles()).length, 2);
  await p.evaluate(`document.querySelector('.fresh > button').click()`);
  assert.equal((await titles()).length, 4);
  assert.equal(await focusedText(), 'Small language models: a survey');
  assert.equal(await text(`${CARD(4)} .meta`), 'lobsters');
  assert.equal(await text(`${CARD(4)} .reason`), '<b>bold</b>');
});

test('Keep with the keyboard: the card leaves, the link is a source with its status, and the answer is renewed', async () => {
  await open();
  await keyboard(control(CARD(1), 'Keep'), 'Enter');
  await p.waitFor(`document.querySelectorAll('li.source').length === 2`, { what: 'the source' });
  assert.deepEqual(await titles(), ['ggml-org/llama.cpp']);
  assert.match(await text('li.source:nth-child(2) .meta'), /Waiting to be read/);
  assert.equal(await stateLine(), 'Renewing the answer with the new link. This is the last answer.');
  assert.equal(await focusedText(), 'ggml-org/llama.cpp');
  assert.deepEqual(posts(), ['/api/research/res1/suggestions/s1/keep']);
  mock.state.items.get('kept-s1').status = 'summarised';
  Object.assign(research(), { updatedAt: '2026-12-26T10:00:00.000Z' });
  push();
  await p.waitFor(`document.querySelector('.research-state-line').textContent.startsWith('Answer ready')`, { what: 'the renewed answer' });
});

test('Skip with the keyboard: the card leaves, a text says so, and the focus goes to the next card, then to Sources', async () => {
  await open();
  await keyboard(control(CARD(1), 'Skip'), 'Space');
  await waitText('.said-skip', 'Skipped. It will not be suggested again.');
  assert.deepEqual(await titles(), ['ggml-org/llama.cpp']);
  assert.equal(await focusedText(), 'ggml-org/llama.cpp');
  await keyboard(control(CARD(1), 'Skip'), 'Enter');
  await p.waitFor(`document.querySelector('.found-card') === null`, { what: 'no card' });
  assert.equal(await focusedText(), 'Sources');
  assert.deepEqual(posts(), ['/api/research/res1/suggestions/s1/skip', '/api/research/res1/suggestions/s2/skip']);
});

test('after the last card of the list the focus goes to the heading "Sources"', async () => {
  await open();
  await keyboard(control(CARD(2), 'Keep'), 'Enter');
  await p.waitFor(`document.querySelectorAll('.found-card').length === 1`, { what: 'the card left' });
  assert.equal(await focusedText(), 'Sources');
});

test('a Keep or Skip that fails keeps the card with a text', async () => {
  await open();
  for (const [name, words] of [['Keep', 'Could not keep it. Try again.'], ['Skip', 'Could not skip it. Try again.']]) {
    mock.state.sourceFailures = 1;
    await keyboard(control(CARD(1), name), 'Enter');
    await waitText(`${CARD(1)} .error`, words);
    assert.equal((await titles()).length, 2);
  }
  await keyboard(control(CARD(1), 'Keep'), 'Enter');
  await p.waitFor(`document.querySelectorAll('.found-card').length === 1`, { what: 'the second try' });
});

test('Look: "Looking...", then the new card shows at once', async () => {
  research().suggestions = [];
  await open();
  await keyboard(LOOK, 'Enter');
  await p.waitFor(`${LOOK}.textContent === 'Looking...'`, { what: 'looking' });
  assert.deepEqual(posts(), ['/api/research/res1/questions/q1/look']);
  research().questions[0].state = 'open';
  research().suggestions = [TWO()[1]];
  push();
  await p.waitFor(`document.querySelector('.found-card') !== null`, { what: 'the new card' });
  assert.equal(await p.evaluate(`${LOOK}.textContent`), 'Look');
  assert.equal(await text('.research-new'), '');
});

test('without a socket the page polls fast while a look runs', async () => {
  await open({ live: false });
  await p.evaluate(`${LOOK}.click()`);
  await p.waitFor(`${LOOK}.textContent === 'Looking...'`, { what: 'looking' });
  research().questions[0].state = 'open';
  await waitText('[data-question="q1"] .look p', 'Nothing new found');
});

test('a switch that fails says why, on the card and in the menu', async () => {
  Object.assign(research(), { web: false, nextLookAt: null, suggestions: [] });
  await open();
  mock.state.research = [];
  await p.evaluate(`${control('.web-ask', 'Switch it on')}.click()`);
  await waitText('.web-ask .error', 'This research is not there any more.');
  await p.evaluate(`${menu('Look for new sources on the web')}.click()`);
  await waitText('.research-menu .error', 'This research is not there any more.');
});

test('a kept link that cannot be read ends the words about a renewed answer', async () => {
  await open();
  await p.evaluate(`${control(CARD(1), 'Keep')}.click()`);
  await p.waitFor(`document.querySelectorAll('li.source').length === 2`, { what: 'the source' });
  mock.state.items.get('kept-s1').status = 'failed';
  push();
  await p.waitFor(`document.querySelector('.research-state-line').textContent.startsWith('Answer ready')`, { what: 'no renewal' });
  assert.match(await text('li.source:nth-child(2) .meta'), /Could not be read/);
});

test('a second kept link that cannot be read ends the words, after a first one that was read', async () => {
  await open();
  await p.evaluate(`${control(CARD(1), 'Keep')}.click()`);
  await p.waitFor(`document.querySelectorAll('li.source').length === 2`, { what: 'the first source' });
  mock.state.items.get('kept-s1').status = 'summarised';
  research().updatedAt = '2026-12-26T10:00:00.000Z';
  push();
  await p.waitFor(`document.querySelector('.research-state-line').textContent.startsWith('Answer ready')`, { what: 'the renewed answer' });
  await p.evaluate(`${control(CARD(1), 'Keep')}.click()`);
  await p.waitFor(`document.querySelector('.research-state-line').textContent.startsWith('Renewing')`, { what: 'the second renewal' });
  mock.state.items.get('kept-s2').status = 'failed';
  push();
  await p.waitFor(`document.querySelector('.research-state-line').textContent.startsWith('Answer ready')`, { what: 'no renewal' });
});

test('with a socket and no research message the page still sees that a kept link cannot be read', async () => {
  await open();
  await p.evaluate(`${control(CARD(1), 'Keep')}.click()`);
  await p.waitFor(`document.querySelectorAll('li.source').length === 2`, { what: 'the source' });
  mock.state.items.get('kept-s1').status = 'failed';
  await p.waitFor(`document.querySelector('.research-state-line').textContent.startsWith('Answer ready')`, { what: 'no renewal' });
});

test('a kept link that is deleted ends the words about a renewed answer', async () => {
  await open();
  await p.evaluate(`${control(CARD(1), 'Keep')}.click()`);
  await p.waitFor(`document.querySelectorAll('li.source').length === 2`, { what: 'the source' });
  mock.state.items.delete('kept-s1');
  push();
  await p.waitFor(`document.querySelector('.research-state-line').textContent.startsWith('Answer ready')`, { what: 'no renewal' });
});

test('a look that the reader cancels leaves no words at the question', async () => {
  await open();
  await p.evaluate(`${LOOK}.click()`);
  await p.waitFor(`${LOOK}.textContent === 'Looking...'`, { what: 'looking' });
  await p.evaluate(`${menu('Stop looking for new sources')}.click()`);
  await p.waitFor(`document.querySelector('.look') === null`, { what: 'no Look' });
  await p.evaluate(`${menu('Look for new sources on the web')}.click()`);
  await p.waitFor(`document.querySelector('.look') !== null`, { what: 'on again' });
  assert.equal(await text('[data-question="q1"] .look p'), '');
});

test('Look that finds nothing says so', async () => {
  await open();
  await p.evaluate(`${LOOK}.click()`);
  await p.waitFor(`${LOOK}.textContent === 'Looking...'`, { what: 'looking' });
  research().questions[0].state = 'open';
  push();
  await waitText('[data-question="q1"] .look p', 'Nothing new found');
});

test('a 429 says when Look works again', async () => {
  mock.state.lookRefusal = [429, 'too-many-looks'];
  await open();
  await p.evaluate(`${LOOK}.click()`);
  await p.waitFor(`/It works again (today|tomorrow) at/.test(document.querySelector('[data-question="q1"] .look p').textContent)`, { what: 'the limit' });
  assert.equal(await p.evaluate(`${LOOK}.textContent`), 'Look');
});

test('a full week says why nothing came and when Look works again', async () => {
  mock.state.lookRefusal = [429, 'week-full', { lookAgainAt: '2027-01-01T09:30:00.000Z' }];
  await open();
  await p.evaluate(`${LOOK}.click()`);
  await p.waitFor(`/^This research got 5 new sources in the last 7 days\\. “Look” works again on Friday/.test(document.querySelector('[data-question="q1"] .look p').textContent)`, { what: 'the full week' });
  assert.equal(await p.evaluate(`${LOOK}.textContent`), 'Look');
});

test('the state line names the day, and the menu switches the search off and on', async () => {
  await open();
  const day = await p.evaluate(`new Date('2099-01-04T12:00:00.000Z').toLocaleDateString('en', { weekday: 'long' })`);
  assert.equal(await stateLine(), `Answer ready · Looks for more on ${day}`);
  await p.evaluate(`${menu('Stop looking for new sources')}.click()`);
  await waitText('.research-state-line', 'Answer ready');
  await p.waitFor(`document.querySelector('.look') === null`, { what: 'no Look' });
  assert.equal(await p.evaluate(`document.querySelector('.web-ask').checkVisibility()`), false);
  await p.evaluate(`${menu('Look for new sources on the web')}.click()`);
  await p.waitFor(`document.querySelector('.research-state-line').textContent === 'Answer ready · Looks for more today' && document.querySelector('.look') !== null`, { what: 'on again' });
  assert.deepEqual(mock.state.requests.filter((r) => r.method === 'PATCH').map((r) => r.body), [{ web: false }, { web: true }]);
});

test('research from before the search shows one card that switches it on', async () => {
  Object.assign(research(), { web: false, nextLookAt: null, suggestions: [] });
  await open();
  assert.deepEqual(await texts('.web-ask'), ['Look for new sources on the web?Search words go to Hacker News, GitHub and arXiv. You decide what counts.Switch it onNot now']);
  assert.equal(await p.evaluate(`document.querySelector('.look')`), null);
  await keyboard(control('.web-ask', 'Switch it on'), 'Enter');
  await p.waitFor(`!document.querySelector('.web-ask').checkVisibility() && document.querySelector('.look') !== null`, { what: 'switched on' });
  assert.equal(await focusedText(), 'Sources');
  assert.deepEqual(mock.state.requests.filter((r) => r.method === 'PATCH').map((r) => r.body), [{ web: true }]);
});

test('"Not now" puts the card away, also after a reload', async () => {
  Object.assign(research(), { web: false, nextLookAt: null, suggestions: [] });
  await open();
  await p.evaluate(`${control('.web-ask', 'Not now')}.click()`);
  assert.equal(await p.evaluate(`document.querySelector('.web-ask').checkVisibility()`), false);
  await p.goto(`${base}/__mock/blank`);
  await open();
  assert.equal(await p.evaluate(`document.querySelector('.web-ask').checkVisibility()`), false);
});

test('after "Not now" the same research offers no new version', async () => {
  Object.assign(research(), { web: false, nextLookAt: null, suggestions: [] });
  await open();
  await p.evaluate(`${control('.web-ask', 'Not now')}.click()`);
  research().status = 'running';
  push();
  await p.waitFor(`document.querySelector('.research-state-line').textContent.startsWith('Working on it')`, { what: 'the next version' });
  assert.equal(await text('.research-new'), '');
});

test('a server without web has no card, no Look and no switch in the menu', async () => {
  mock.state.webServed = false;
  const old = sample();
  for (const key of ['web', 'nextLookAt', 'suggestions']) delete old[key];
  old.questions = old.questions.map(({ state, ...question }) => question);
  mock.state.research = [old];
  await open();
  assert.equal(await p.evaluate(`document.querySelector('.look, .found-card')`), null);
  assert.equal(await p.evaluate(`document.querySelector('.web-ask').checkVisibility()`), false);
  assert.equal(await p.evaluate(`${menu('Look for new sources on the web')}.hidden`), true);
  assert.equal(await p.evaluate(`[...document.querySelectorAll('.research-menu button')].filter((b) => !b.hidden).length`), 2);
  assert.equal(await stateLine(), 'Answer ready');
});

test('screenshots', { skip: !process.env.SHOT }, async () => {
  const shot = async (name, full) => {
    const { data } = await browser.send('Page.captureScreenshot', { format: 'png', captureBeyondViewport: full }, p.sessionId);
    await writeFile(`${process.env.SHOT}${name}.png`, Buffer.from(data, 'base64'));
  };
  const settle = () => p.evaluate(`document.fonts.ready.then(() => new Promise((r) => setTimeout(r, 700)))`);
  for (const scheme of ['light', 'dark']) {
    for (const width of [390, 1280]) {
      await view(width);
      await emulate(scheme);
      mock.state.research = [sample()];
      research().questions[0].state = 'looking';
      await open();
      await settle();
      await shot(`sources-${width}-${scheme}`, true);
      await p.goto(`${base}/topics.html`);
      await p.waitFor(`!document.getElementById('new-research').hidden`, { what: 'the list' });
      await p.evaluate(`document.getElementById('new-research').click()`);
      await p.type('.research-dialog input[type="text"]', 'Which home server is quiet?');
      await settle();
      await shot(`sources-dialog-${width}-${scheme}`, false);
    }
  }
});

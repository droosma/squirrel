// The research view of topics.html?id=<topic> (capture contract v18) in headless Chromium against the mock API.
// Run: cd web && npm run e2e. SHOT=<path prefix> also writes the page at 390 and 1280 px, by day and by night.
import { after, before, beforeEach, test } from 'node:test';
import assert from 'node:assert/strict';
import { writeFile } from 'node:fs/promises';
import { launch } from './browser.mjs';
import { createMockApi } from './mock-api.mjs';

let mock;
let base;
let browser;
let p;

// The sample research of the design sketch.
const SOURCES = [
  ['l1', 'Small models on a laptop', 'web', '2026-12-20', 'What runs well on a normal laptop, with measured speeds for three model sizes.'],
  ['l2', 'I built a quiet AI server for my cupboard', 'youtube', '2026-12-18', 'A builder shows his parts, the noise and the power bill after three months.'],
  ['l3', 'ollama/ollama', 'github', '2026-12-14', 'Runs language models on your own computer with one command.'],
  ['l4', 'Why memory speed decides everything', 'web', '2026-12-11', 'Explains why a model waits for memory and not for the processor.'],
  ['l5', 'Local or hosted: a year of both', 'podcast', '2026-12-09', 'Two developers compare a year of using each.'],
].map(([id, title, sourceType, day, summary]) => ({ id, title, url: `https://example.com/${id}`, sourceType, capturedAt: `${day}T10:00:00.000Z`, summary }));

const finding = (id, text, citations, kind, origin = 'model') => ({ id, text, citations, kind, origin });

const sample = () => ({
  id: 'res1', topicId: 'r1', name: 'AI at home', question: 'Can I run a useful AI model at home?', status: 'ready', stopped: false,
  answer: 'Yes, for small daily jobs such as summaries and drafts. A laptop with 16 GB of memory is enough to start [1]. For long documents a hosted model is still clearly better [2].',
  citations: ['l1', 'l5'],
  findings: [
    finding('f1', 'A small model runs on an ordinary laptop with 16 GB of memory [1][2]', ['l1', 'l3'], 'agree'),
    finding('f2', 'Fast memory helps more than a fast processor [1]', ['l4'], 'one-source'),
    finding('f3', 'Running costs: cheap according to the builder [1], not cheap according to the podcast [2]', ['l2', 'l5'], 'disagree'),
  ],
  questions: [{ id: 'q1', text: 'What does it cost in electricity per month?', origin: 'model' }, { id: 'q2', text: 'Which model writes good Dutch?', origin: 'user' }],
  sources: SOURCES, updatedAt: '2026-12-24T10:00:00.000Z', error: null,
});

const view = (width, height = 844) => browser.send('Emulation.setDeviceMetricsOverride', { width, height, deviceScaleFactor: 1, mobile: width < 700 }, p.sessionId);
const emulate = (scheme) => browser.send('Emulation.setEmulatedMedia', { features: [{ name: 'prefers-color-scheme', value: scheme }, { name: 'prefers-reduced-motion', value: 'reduce' }] }, p.sessionId);
const textSize = (standard) => browser.send('Page.setFontSizes', { fontSizes: { standard } }, p.sessionId);
const text = (selector) => p.evaluate(`document.querySelector(${JSON.stringify(selector)})?.textContent ?? null`);
const texts = (selector) => p.evaluate(`[...document.querySelectorAll(${JSON.stringify(selector)})].map((n) => n.textContent)`);
const click = (selector) => p.evaluate(`document.querySelector(${JSON.stringify(selector)}).click()`);
const answerText = () => text('[data-section="answer"] .said');
const research = () => mock.state.research[0];
const change = (patch) => {
  Object.assign(research(), patch);
  mock.push({ type: 'research', id: 'res1', status: research().status });
};

async function open({ live = false } = {}) {
  mock.state.live = live;
  await p.goto(`${base}/topics.html?id=r1`);
  await p.waitFor(`document.querySelector('[data-section="sources"] li, [data-section="sources"] .status') !== null`, { what: 'the research' });
  if (live) {
    for (let i = 0; i < 100 && mock.liveClients() === 0; i++) await new Promise((r) => setTimeout(r, 50));
    assert.ok(mock.liveClients() > 0, 'the live socket');
  }
}

before(async () => {
  mock = createMockApi();
  base = await mock.listen();
  browser = await launch({ extraArgs: process.env.CI ? ['--no-sandbox'] : [] });
  p = await browser.newPage();
  await browser.send('Page.enable', {}, p.sessionId);
});

beforeEach(async () => {
  await p.goto(`${base}/__mock/blank`);
  Object.assign(mock.state, { live: false, researchServed: true, requests: [], researchFailures: 0, itemFailures: 0 });
  mock.state.items.clear();
  mock.seed(SOURCES.map((s) => ({ id: s.id, url: s.url, title: s.title, status: 'summarised', tags: [], capturedAt: s.capturedAt, summary: s.summary })));
  mock.state.topics = [{
    id: 'r1', name: 'AI at home', state: 'active', digest: 'A digest that research does not show.', itemIds: ['l1', 'l3'],
    entities: { project: [{ name: 'ollama/ollama', itemIds: ['l3'] }], book: [{ name: 'AI Engineering', itemIds: ['l1'] }] },
  }];
  mock.state.research = [sample()];
  await textSize(16);
  await view(390);
  await emulate('light');
});

after(async () => {
  await browser?.close();
  await mock?.close();
});

test('the page shows the parts in the order of the sketch, and no digest', async () => {
  await open();
  assert.equal(await text('#research h1'), 'Can I run a useful AI model at home?');
  assert.equal(await text('.research-state-line'), 'Answer ready');
  assert.deepEqual(await p.evaluate(`[...document.querySelectorAll('#topic-page h2')].filter((h) => h.checkVisibility()).map((h) => h.textContent)`),
    ['The answer so far', 'What it found', 'Still open', 'Sources', 'Books', 'Repos and projects']);
  assert.equal(await p.evaluate(`document.body.innerText.includes('A digest that research does not show.')`), false);
  assert.deepEqual(await texts('#research-findings .kind'), ['Two sources agree', 'One source', 'Your sources disagree']);
  assert.deepEqual(await texts('.open-questions li'), ['What does it cost in electricity per month?', 'Which model writes good Dutch?']);
  assert.equal((await texts('li.source h3')).length, 5);
});

test('20 findings with a reason show in the page itself, at 390 and 1280 px', async () => {
  research().findings = Array.from({ length: 20 }, (_, i) => ({
    ...finding(`f${i}`, `Use a tool guard in place of instruction number ${i + 1} [1]`, ['l1'], 'one-source'),
    why: 'A guard stops the wrong step each time, and an instruction can be read over. <b>Plain text.</b>',
  }));
  for (const width of [390, 1280]) {
    await view(width);
    await open();
    assert.equal((await texts('#research-findings li')).length, 20);
    assert.deepEqual(await texts('#research-findings li:last-child .why'), ['A guard stops the wrong step each time, and an instruction can be read over. <b>Plain text.</b>']);
    assert.equal(await p.evaluate(`[...document.querySelectorAll('#research-findings li')].filter((li) => li.checkVisibility()).length`), 5);
    await click('[data-section="found"] .show-all');
    await click('#research-findings li .finds-box');
    // No sideways scroll, and no box in the list that scrolls on its own.
    assert.equal(await p.evaluate(`document.documentElement.scrollWidth <= innerWidth`), true, `${width}`);
    assert.equal(await p.evaluate(`[...document.querySelectorAll('[data-section="found"], [data-section="found"] *')].some((n) => ['auto', 'scroll'].includes(getComputedStyle(n).overflowY))`), false);
    assert.equal(await p.evaluate(`(() => { const why = document.querySelector('.finds li .why'); return why.getBoundingClientRect().top >= why.previousElementSibling.getBoundingClientRect().bottom; })()`), true);
    if (process.env.SHOT) {
      const { data } = await browser.send('Page.captureScreenshot', { captureBeyondViewport: true }, p.sessionId);
      await writeFile(`${process.env.SHOT}-why-${width}.png`, Buffer.from(data, 'base64'));
    }
  }
  assert.equal((await texts('#research-findings .why b')).length, 0);
});

test('a finding with no reason has no second line, and a new reason is offered as a new version', async () => {
  await open({ live: true });
  assert.equal(await p.evaluate(`document.querySelector('.finds .why')`), null);
  await view(390, 400);
  await p.evaluate(`scrollTo(0, 500)`);
  change({ findings: research().findings.map((f) => ({ ...f, why: 'Now with a reason.' })) });
  await offered();
});

test('the heading of the answer is in its sheet, and each finding has its marker', async () => {
  await open();
  assert.deepEqual(await p.evaluate(`[...document.querySelectorAll('#research .sheet h2')].map((h) => h.textContent)`), ['The answer so far']);
  assert.equal(await p.evaluate(`document.querySelector('[data-section="answer"]').matches('.sheet') && document.querySelector('[data-section="answer"] .sheet') === null`), true);
  assert.deepEqual(await p.evaluate(`[...document.querySelectorAll('#research-findings li')].map((li) => {
    const gem = li.querySelector('.gem');
    return [gem.getAttribute('aria-hidden'), getComputedStyle(gem).getPropertyValue('--a') === getComputedStyle(gem).getPropertyValue('--info') ? 'info' : getComputedStyle(gem).getPropertyValue('--a') === getComputedStyle(gem).getPropertyValue('--ok') ? 'ok' : 'none'];
  })`), [['true', 'ok'], ['true', 'ok'], ['true', 'info']]);
});

test('the update line says yesterday, and the passing of a day changes its words without a bar', async () => {
  research().updatedAt = new Date().toISOString();
  await view(390, 400);
  await open({ live: true });
  const line = () => text('[data-section="answer"] .updated');
  const nextDay = () => p.evaluate(`(() => {
    const Real = Date;
    window.Date = class extends Real { constructor(...args) { super(...(args.length ? args : [Real.now() + 86400000])); } };
  })()`);
  assert.equal(await line(), 'Updated today, from 5 sources');
  await nextDay();
  change({});
  await p.waitFor(`document.querySelector('.updated').textContent === 'Updated yesterday, from 5 sources'`, { what: 'the day' });
  assert.equal(await barText(), '');
});

test('the words of the update line also change while a new version waits', async () => {
  research().updatedAt = new Date().toISOString();
  await view(390, 400);
  await open({ live: true });
  await p.evaluate(`scrollTo(0, 500)`);
  await p.evaluate(`(() => {
    const Real = Date;
    window.Date = class extends Real { constructor(...args) { super(...(args.length ? args : [Real.now() + 86400000])); } };
  })()`);
  change({ question: 'Which computer should I buy?' });
  await offered();
  assert.equal(await text('[data-section="answer"] .updated'), 'Updated yesterday, from 5 sources');
});

test('every marker is a button with the title of its source, and it goes to the row of that link', async () => {
  await open();
  const markers = await p.evaluate(`[...document.querySelectorAll('#research button.number')].map((b) => [b.textContent, b.getAttribute('aria-label')])`);
  assert.deepEqual(markers, [
    ['1', 'Small models on a laptop'], ['5', 'Local or hosted: a year of both'],
    ['1', 'Small models on a laptop'], ['3', 'ollama/ollama'], ['4', 'Why memory speed decides everything'],
    ['2', 'I built a quiet AI server for my cupboard'], ['5', 'Local or hosted: a year of both'],
  ]);
  await click('[data-section="found"] li:nth-child(2) button.number');
  assert.equal(await p.evaluate(`document.activeElement.getAttribute('href')`), '/index.html?item=l4');
  assert.equal(await p.evaluate(`location.search`), '?id=r1');
});

test('a source card and an entry of the lists open the page of the link', async () => {
  await open();
  assert.equal(await p.evaluate(`document.querySelector('li.source a.row-link').getAttribute('href')`), '/index.html?item=l1');
  assert.equal(await p.evaluate(`document.querySelector('#topic-lists .find-link').getAttribute('href')`), '/index.html?item=l1');
});

test('an answer with markup shows as text', async () => {
  research().answer = '<img src=x onerror="window.pwned=1"> <b>bold</b> [1]';
  research().citations = ['l1'];
  research().findings = [finding('f1', '<script>window.pwned=1</script> [1]', ['l1'], 'one-source')];
  await open();
  assert.equal(await answerText(), '<img src=x onerror="window.pwned=1"> <b>bold</b> 1');
  assert.equal(await p.evaluate(`window.pwned === undefined && document.querySelector('#research img, #research b, #research script') === null`), true);
});

test('a deleted source: its number is not a button, and the text says so', async () => {
  research().sources = SOURCES.filter((s) => s.id !== 'l4');
  mock.state.items.delete('l4');
  await open();
  assert.equal(await text('[data-section="found"] li:nth-child(2) .removed-source'), '5 This link was removed');
  assert.equal(await p.evaluate(`document.querySelector('[data-section="found"] li:nth-child(2) button')`), null);
  assert.equal((await texts('li.source')).length, 4);
});

test('a cited link that is not among the sources is read and listed', async () => {
  research().sources = SOURCES.filter((s) => s.id !== 'l4');
  await open();
  assert.equal(await p.evaluate(`document.querySelector('[data-section="found"] li:nth-child(2) button.number').getAttribute('aria-label')`), 'Why memory speed decides everything');
  assert.equal((await texts('li.source')).length, 5);
});

test('an empty research says that links saved from now on are used', async () => {
  Object.assign(research(), { status: 'ready', answer: null, citations: [], findings: [], questions: [], sources: [], updatedAt: null });
  await open();
  assert.equal(await text('.research-state-line'), 'Up to date');
  assert.equal(await text('[data-section="answer"] .status'), 'Nothing saved about this yet. Links that you save from now on are used.');
  assert.equal(await text('[data-section="found"] .status'), 'No findings yet.');
  assert.equal(await text('[data-section="open"] .status'), 'No open questions.');
});

test('a failed run keeps the old answer and names the error', async () => {
  Object.assign(research(), { status: 'failed', error: 'The model did not answer.' });
  await open();
  assert.equal(await text('.research-state-line'), 'Stopped with an error: The model did not answer. This is the last answer.');
  assert.match(await answerText(), /^Yes, for small daily jobs/);
});

test('a wait for the Claude limit keeps the old answer and says so', async () => {
  research().status = 'waiting-quota';
  await open();
  assert.equal(await text('.research-state-line'), 'Waiting for your Claude limit. This is the last answer.');
  assert.match(await answerText(), /^Yes, for small daily jobs/);
});

test('a live message brings the new answer', async () => {
  research().status = 'running';
  await open({ live: true });
  assert.equal(await text('.research-state-line'), 'Working on it. This is the last answer.');
  change({ status: 'ready', answer: 'Now it is certain [1].', citations: ['l1'] });
  await p.waitFor(`document.querySelector('[data-section="answer"] .said')?.textContent === 'Now it is certain 1.'`, { what: 'the new answer' });
  assert.equal(await text('.research-state-line'), 'Answer ready');
});

test('without a socket the page polls', async () => {
  research().status = 'running';
  await open();
  Object.assign(research(), { status: 'ready', answer: 'Polled [1].', citations: ['l1'] });
  await p.waitFor(`document.querySelector('[data-section="answer"] .said')?.textContent === 'Polled 1.'`, { what: 'the polled answer' });
});

const LONGER = `${'A much longer answer that needs more lines than the old one. '.repeat(12)}[1]`;
const topOf = (selector) => p.evaluate(`document.querySelector(${JSON.stringify(selector)}).getBoundingClientRect().top`);
const barText = () => text('.research-new');
const offered = () => p.waitFor(`document.querySelector('.research-new').textContent !== ''`, { what: 'the bar' });
const showIt = () => click('.research-new button');
const shownAnswer = (start) => p.waitFor(`document.querySelector('[data-section="answer"] .said').textContent.startsWith(${JSON.stringify(start)})`, { what: start });
const activeText = () => p.evaluate(`document.activeElement.textContent`);
const newAnswer = (patch = {}) => change({ answer: LONGER, citations: ['l1'], ...patch });

test('at the top without focus a new answer shows at once, with no bar', async () => {
  await open({ live: true });
  assert.equal(await barText(), '');
  newAnswer();
  await shownAnswer('A much longer');
  assert.equal(await barText(), '');
  assert.equal(await p.evaluate(`scrollY`), 0);
});

for (const [name, target] of [
  ['the findings', '#research-findings li:nth-child(2)'],
  ['the sources', 'li.source:nth-child(3)'],
  ['the topic lists', '#topic-lists section:last-child li'],
]) {
  test(`a reader of ${name} keeps the text, the place and the focus until "Show it"`, async () => {
    await view(390, 400);
    await open({ live: true });
    await p.evaluate(`document.fonts.ready.then(() => true)`);
    await p.evaluate(`document.querySelector('${target}').scrollIntoView({ block: 'start' })`);
    const state = () => p.evaluate(`({ scroll: scrollY, top: document.querySelector('${target}').getBoundingClientRect().top, text: document.querySelector('#topic-page [data-section="answer"]').textContent + document.querySelector('#research-findings').textContent + document.querySelector('[data-section="sources"]').textContent, focus: document.activeElement.tagName })`);
    const before = await state();
    assert.ok(before.scroll > 0);
    newAnswer({ findings: [...research().findings, finding('f4', 'A fourth finding [1]', ['l1'], 'one-source')] });
    await offered();
    assert.equal(await barText(), 'A new answer is readyShow it');
    assert.equal(await p.evaluate(`document.querySelector('.research-new').getAttribute('role')`), 'status');
    assert.equal(await p.evaluate(`document.querySelector('.research-new').getBoundingClientRect().bottom === innerHeight`), true);
    assert.deepEqual(await state(), before);
    await showIt();
    assert.match(await answerText(), /^A much longer/);
    assert.equal((await texts('#research-findings li')).length, 4);
    assert.equal(await activeText(), 'The answer so far');
    const top = await topOf('[data-section="answer"] h2');
    assert.ok(top >= 0 && top < 100, `the heading at ${top}`);
    assert.equal(await barText(), '');
  });
}

test('focus in the research view holds a new answer, also at the top', async () => {
  await view(1280, 1200);
  await open({ live: true });
  const MARKER = `document.querySelector('[data-section="found"] li:nth-child(2) button.number')`;
  await p.evaluate(`window.old = ${MARKER}; window.old.focus({ preventScroll: true })`);
  newAnswer({ findings: research().findings.map((f) => ({ ...f, text: `Still so: ${f.text}` })) });
  await offered();
  assert.equal(await p.evaluate(`scrollY`), 0);
  assert.equal(await p.evaluate(`document.activeElement === window.old`), true);
  assert.match(await answerText(), /^Yes, for small daily jobs/);
});

test('the bar does not offer an answer when there is none', async () => {
  Object.assign(research(), { status: 'running', answer: null, citations: [], findings: [], sources: [] });
  await view(390, 400);
  await open({ live: true });
  await p.evaluate(`document.querySelector('.research-menu summary').focus({ preventScroll: true })`);
  change({ status: 'ready' });
  await offered();
  assert.equal(await barText(), 'The research has changedShow it');
  newAnswer();
  await p.waitFor(`document.querySelector('.research-new').textContent === 'A new answer is readyShow it'`, { what: 'the words for an answer' });
});

test('a new question from another device is not offered as a new answer', async () => {
  await view(390, 400);
  await open({ live: true });
  await p.evaluate(`scrollTo(0, 500)`);
  change({ question: 'Which computer should I buy?', status: 'pending' });
  await offered();
  assert.equal(await barText(), 'The research has changedShow it');
  newAnswer({ status: 'ready' });
  await p.waitFor(`document.querySelector('.research-new').textContent === 'A new answer is readyShow it'`, { what: 'the words for an answer' });
});

test('the tap area of a marker does not cover the marker on the line above', async () => {
  research().answer = 'Same words [1]\nSame words [2]';
  await open();
  await p.evaluate(`document.fonts.ready.then(() => true)`);
  assert.equal(await p.evaluate(`(() => {
    const [upper, lower] = document.querySelectorAll('[data-section="answer"] button.number');
    const a = upper.getBoundingClientRect();
    const b = lower.getBoundingClientRect();
    return a.left === b.left && document.elementFromPoint(a.left + a.width / 2, a.bottom - 1) === upper;
  })()`), true);
});

test('the state line changes while the text waits', async () => {
  await view(390, 400);
  await open({ live: true });
  await p.evaluate(`scrollTo(0, 500)`);
  newAnswer({ status: 'running' });
  await offered();
  assert.equal(await text('.research-state-line'), 'Working on it. This is the last answer.');
});

test('a new status without new text brings no bar', async () => {
  await view(390, 400);
  await open({ live: true });
  await p.evaluate(`scrollTo(0, 500)`);
  change({ status: 'pending' });
  await p.waitFor(`document.querySelector('.research-state-line').textContent.startsWith('Working on it')`, { what: 'the state' });
  assert.equal(await barText(), '');
  assert.equal(await p.evaluate(`scrollY`), 500);
});

test('of two new answers "Show it" shows the last one, with the keyboard only', async () => {
  await view(390, 400);
  await open({ live: true });
  await p.evaluate(`scrollTo(0, 500)`);
  newAnswer();
  await offered();
  await p.evaluate(`document.querySelector('.research-new button').focus({ preventScroll: true }); window.show = document.activeElement`);
  change({ status: 'running' });
  await p.waitFor(`document.querySelector('.research-state-line').textContent.startsWith('Working on it')`, { what: 'the next run' });
  change({ status: 'ready', answer: 'The last answer [1].' });
  await p.waitFor(`document.querySelector('.research-state-line').textContent === 'Answer ready'`, { what: 'the second answer' });
  assert.equal(await p.evaluate(`document.activeElement === window.show`), true);
  await new Promise((r) => setTimeout(r, 200));
  for (const type of ['keyDown', 'keyUp']) await browser.send('Input.dispatchKeyEvent', { type, key: 'Enter', code: 'Enter', windowsVirtualKeyCode: 13, text: type === 'keyDown' ? '\r' : '' }, p.sessionId);
  await shownAnswer('The last answer');
  assert.equal(await activeText(), 'The answer so far');
});

test('a source that is replaced by another item with the same title gets a new button', async () => {
  await open({ live: true });
  const again = { ...SOURCES[3], id: 'l9' };
  mock.seed([{ id: 'l9', url: again.url, title: again.title, status: 'summarised', tags: [], capturedAt: again.capturedAt, summary: again.summary }]);
  const findings = research().findings.map((f) => (f.id === 'f2' ? { ...f, citations: ['l9'] } : f));
  change({ sources: SOURCES.map((s) => (s.id === 'l4' ? again : s)), findings });
  await p.waitFor(`document.querySelector('li.source a[href="/index.html?item=l9"]') !== null`, { what: 'the new source' });
  await click('[data-section="found"] li:nth-child(2) button.number');
  assert.equal(await p.evaluate(`document.activeElement.getAttribute('href')`), '/index.html?item=l9');
});

test('a source that could not be read and is deleted later loses its button', async () => {
  research().sources = SOURCES.filter((s) => s.id !== 'l4');
  mock.state.itemFailures = 1;
  await open({ live: true });
  const ROW = '[data-section="found"] li:nth-child(2)';
  if (await p.evaluate(`document.querySelector('${ROW} button.number') === null`)) assert.fail('no button for the unread source');
  mock.state.items.delete('l4');
  change({});
  await p.waitFor(`document.querySelector('${ROW} .removed-source') !== null`, { what: 'the removed source' });
  assert.equal(await p.evaluate(`document.querySelector('${ROW} button')`), null);
});

test('a first read that fails says so, and the page tries again', async () => {
  mock.state.researchFailures = 1;
  await p.goto(`${base}/topics.html?id=r1`);
  await p.waitFor(`document.querySelector('.research-state-line')?.textContent === 'Could not load the research. Trying again.'`, { what: 'the failure' });
  await p.waitFor(`document.querySelector('.research-state-line').textContent === 'Answer ready'`, { what: 'the research' });
});

test('Change the question sends the new one, and it shows at once, also for a reader who is not at the top', async () => {
  await view(390, 400);
  await open();
  await p.evaluate(`scrollTo(0, 500)`);
  await click('.research-menu summary');
  await p.evaluate(`[...document.querySelectorAll('.research-menu button')].find((b) => b.textContent === 'Change the question').click()`);
  assert.equal(await p.evaluate(`document.querySelector('.research-dialog input').value`), 'Can I run a useful AI model at home?');
  await p.evaluate(`document.querySelector('.research-dialog input').value = 'Which computer should I buy?'`);
  await click('.research-dialog button[type=submit]');
  await p.waitFor(`document.querySelector('#research h1').textContent === 'Which computer should I buy?'`, { what: 'the new question' });
  assert.equal(await barText(), '');
  assert.deepEqual(mock.state.requests.filter((r) => r.method === 'PATCH').map((r) => [r.path, r.body]), [['/api/research/res1', { question: 'Which computer should I buy?' }]]);
});

test('Stop research asks first', async () => {
  await open();
  const stop = `[...document.querySelectorAll('.research-menu button')].find((b) => b.textContent === 'Stop research').click()`;
  const patches = () => mock.state.requests.filter((r) => r.method === 'PATCH').map((r) => r.body);
  await p.evaluate(stop);
  await p.evaluate(`[...document.querySelectorAll('.research-dialog button')].find((b) => b.textContent === 'Keep going').click()`);
  await p.waitFor(`document.querySelector('.research-dialog') === null`, { what: 'closed' });
  assert.deepEqual(patches(), []);
  await p.evaluate(stop);
  await click('.research-dialog button[type=submit]');
  await p.waitFor(`document.querySelector('.research-state-line').textContent === 'Stopped. The answer is not renewed.'`, { what: 'stopped' });
  assert.deepEqual(patches(), [{ stopped: true }]);
  assert.equal(await p.evaluate(`document.querySelector('.research-menu').hidden`), true);
});

test('a stopped research stays readable after a reload, and Start again renews it', async () => {
  const line = (words) => p.waitFor(`document.querySelector('.research-state-line')?.textContent === '${words}'`, { what: words });
  const offered = () => p.evaluate(`document.querySelector('.research-again button').checkVisibility()`);
  await open();
  assert.equal(await offered(), false);
  await p.evaluate(`[...document.querySelectorAll('.research-menu button')].find((b) => b.textContent === 'Stop research').click()`);
  await click('.research-dialog button[type=submit]');
  await line('Stopped. The answer is not renewed.');
  await p.goto(`${base}/__mock/blank`);
  await open();
  await line('Stopped. The answer is not renewed.');
  assert.equal(await answerText(), 'Yes, for small daily jobs such as summaries and drafts. A laptop with 16 GB of memory is enough to start 1. For long documents a hosted model is still clearly better 5.');
  assert.equal((await texts('#research-findings li')).length, 3);
  assert.equal(await p.evaluate(`document.getElementById('ask-topic').checkVisibility()`), true);
  assert.equal(await offered(), true);
  await click('.research-again button');
  await line('Working on it. This is the last answer.');
  assert.equal(await offered(), false);
  assert.equal(await p.evaluate(`document.querySelector('.research-menu').hidden`), false);
  assert.equal(await p.evaluate(`document.activeElement.textContent`), 'The answer so far');
  assert.deepEqual(mock.state.requests.filter((r) => r.method === 'PATCH').map((r) => r.body), [{ stopped: true }, { stopped: false }]);
});

test('a stopped research keeps the digest and the items of its topic below it, until it runs again', async () => {
  const newer = { id: 'l9', url: 'https://example.com/l9', title: 'A link that joined after the stop', status: 'summarised', tags: [], capturedAt: '2026-12-25T10:00:00.000Z' };
  mock.seed([newer]);
  mock.state.topics[0].itemIds.push(newer.id);
  research().stopped = true;
  const visible = (selector) => p.evaluate(`document.querySelector('${selector}').checkVisibility()`);
  await open({ live: true });
  assert.equal(await visible('#topic-digest'), true);
  assert.equal(await text('#topic-digest'), 'A digest that research does not show.');
  assert.equal(await visible('#item-l9'), true);
  assert.equal(await text('#item-l9 h3'), newer.title);
  assert.equal(await p.evaluate(`!!(document.getElementById('research').compareDocumentPosition(document.getElementById('topic-digest')) & Node.DOCUMENT_POSITION_FOLLOWING)`), true);
  await click('#ask-topic');
  await p.waitFor(`!document.getElementById('research-chat').hidden`, { what: 'the chat' });
  assert.equal(await visible('#topic-digest'), false);
  await p.evaluate(`history.back()`);
  await p.waitFor(`document.getElementById('research-chat').hidden`, { what: 'the research page' });
  assert.equal(await visible('#topic-digest'), true);
  await click('.research-again button');
  await p.waitFor(`!document.getElementById('topic-digest').checkVisibility()`, { what: 'no digest while running' });
  assert.equal(await visible('#item-l9'), false);
});

test('a refused Start again says why and can be tried again', async () => {
  research().stopped = true;
  mock.state.research.push(...Array.from({ length: 10 }, (_, i) => ({ ...sample(), id: `other${i}`, topicId: `other${i}` })));
  await open();
  await click('.research-again button');
  await p.waitFor(`document.querySelector('.research-again .error').textContent === 'You have 10 research topics that are running. Stop one first.'`, { what: 'refused' });
  mock.state.research.length = 1;
  await click('.research-again button');
  await p.waitFor(`!document.querySelector('.research-again').checkVisibility()`, { what: 'started' });
  assert.equal(await text('.research-again .error'), '');
});

test('a research that is gone, and an ended session, say so', async () => {
  await open({ live: true });
  mock.state.research = [];
  mock.push({ type: 'research', id: 'res1', status: 'ready' });
  await p.waitFor(`document.querySelector('.research-state-line').textContent === 'This research is not there any more.'`, { what: 'gone' });
  mock.state.research = [sample()];
  await p.goto(`${base}/__mock/blank`);
  await open({ live: true });
  mock.state.auth = false;
  mock.push({ type: 'research', id: 'res1', status: 'ready' });
  await p.waitFor(`document.querySelector('.research-state-line').textContent === 'You are not signed in.' && !document.getElementById('banner').hidden`, { what: 'signed out' });
  mock.state.auth = true;
});

test('a refused change or stop says why and keeps the dialog', async () => {
  for (const name of ['Change the question', 'Stop research']) {
    mock.state.research = [sample()];
    await p.goto(`${base}/__mock/blank`);
    await open();
    await p.evaluate(`[...document.querySelectorAll('.research-menu button')].find((b) => b.textContent === '${name}').click()`);
    mock.state.research = [];
    await click('.research-dialog button[type=submit]');
    await p.waitFor(`document.querySelector('.research-dialog .error')?.textContent === 'This research is not there any more.'`, { what: name });
  }
});

test('200% text at 390 px: no sideways scrolling', async () => {
  research().question = 'Can I run a useful AI model at home, on the computer that I already have?';
  mock.state.items.delete('l4');
  research().sources = SOURCES.filter((s) => s.id !== 'l4');
  await textSize(32);
  await open();
  await p.evaluate(`document.fonts.ready.then(() => true)`);
  assert.equal(await p.evaluate(`document.documentElement.scrollWidth <= 390`), true);
  await click('.research-menu summary');
  assert.equal(await p.evaluate(`document.documentElement.scrollWidth <= 390`), true);
});

test('screenshots', { skip: !process.env.SHOT }, async () => {
  for (const scheme of ['light', 'dark']) {
    for (const width of [390, 1280]) {
      await view(width);
      await emulate(scheme);
      await open();
      await p.evaluate(`document.fonts.ready.then(() => new Promise((r) => setTimeout(r, 700)))`);
      const { data } = await browser.send('Page.captureScreenshot', { format: 'png', captureBeyondViewport: true }, p.sessionId);
      await writeFile(`${process.env.SHOT}research-${width}-${scheme}.png`, Buffer.from(data, 'base64'));
    }
  }
  await view(390);
  await emulate('light');
  await open({ live: true });
  await p.evaluate(`document.fonts.ready.then(() => true)`);
  await p.evaluate(`document.querySelector('[data-section="found"]').scrollIntoView()`);
  change({ answer: 'A newer answer [1].' });
  await offered();
  await new Promise((r) => setTimeout(r, 700));
  const { data } = await browser.send('Page.captureScreenshot', { format: 'png' }, p.sessionId);
  await writeFile(`${process.env.SHOT}research-bar.png`, Buffer.from(data, 'base64'));
});

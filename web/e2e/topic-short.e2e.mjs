// The short page of a topic (#1278) in headless Chromium against the mock API.
// Run: cd web && npm run e2e. SHOT=<path prefix> also writes the whole page at 390 and 1280 px, by day and by night.
import { after, before, beforeEach, test } from 'node:test';
import assert from 'node:assert/strict';
import { writeFile } from 'node:fs/promises';
import { launch } from './browser.mjs';
import { createMockApi } from './mock-api.mjs';
import { LINKS, research, topic } from './topic-short.fixture.mjs';

let mock;
let base;
let browser;
let p;

const view = (width, height = 844) => browser.send('Emulation.setDeviceMetricsOverride', { width, height, deviceScaleFactor: 1, mobile: false }, p.sessionId);
const height = () => p.evaluate(`document.documentElement.scrollHeight`);
const seen = (selector) => p.evaluate(`[...document.querySelectorAll(${JSON.stringify(selector)})].filter((n) => n.checkVisibility()).length`);
const click = (selector) => p.evaluate(`document.querySelector(${JSON.stringify(selector)}).click()`);
const expanded = (selector) => p.evaluate(`document.querySelector(${JSON.stringify(selector)}).getAttribute('aria-expanded')`);
const SOURCES = '#research-sources > li';
const FINDINGS = '#research-findings > li';
const SKILLS = '#entries-skill > li';
const ALL_SOURCES = '[data-section="sources"] .show-all';
const ALL_FINDINGS = '[data-section="found"] .show-all';
const ALL_SKILLS = '#entries-skill + .list-more';

async function open() {
  await p.goto(`${base}/topics.html?id=r1`);
  await p.waitFor(`document.querySelector('#topic-lists section') !== null && (document.getElementById('research').hidden || document.querySelector('[data-section="sources"] li, [data-section="sources"] .status') !== null)`, { what: 'the topic' });
  await p.evaluate(`document.fonts.ready.then(() => true)`);
}

async function enter(selector) {
  await p.evaluate(`document.querySelector(${JSON.stringify(selector)}).focus()`);
  await p.press('Enter');
}

const focused = (selector) => p.evaluate(`document.activeElement === document.querySelector(${JSON.stringify(selector)})`);

before(async () => {
  mock = createMockApi();
  base = await mock.listen();
  browser = await launch({ extraArgs: process.env.CI ? ['--no-sandbox'] : [] });
  p = await browser.newPage();
});

beforeEach(async () => {
  await p.goto(`${base}/__mock/blank`);
  Object.assign(mock.state, { live: false, researchServed: true, requests: [] });
  mock.state.items.clear();
  mock.seed(LINKS);
  mock.state.topics = [topic()];
  mock.state.research = [research()];
  await view(390);
});

after(async () => {
  await browser?.close();
  await mock?.close();
});

test('25 links, 18 findings and 45 skills make a page of at most 5,000 px, with no sideways scroll', async () => {
  for (const width of [320, 390, 1280]) {
    await view(width);
    await open();
    assert.deepEqual([await seen(SOURCES), await seen(FINDINGS), await seen(SKILLS)], [10, 5, 12], `${width}`);
    assert.equal(await p.evaluate(`document.documentElement.scrollWidth <= innerWidth`), true, `${width}`);
    if (width === 390) assert.ok(await height() <= 5000, `${await height()} px`);
  }
  assert.deepEqual(await p.evaluate(`[${JSON.stringify(ALL_FINDINGS)}, ${JSON.stringify(ALL_SOURCES)}, ${JSON.stringify(ALL_SKILLS)}].map((s) => document.querySelector(s).textContent)`), ['Show all 18', 'Show all 25', 'All 45']);
  assert.equal(await p.evaluate(`getComputedStyle(document.querySelector('#research .said')).fontStyle`), 'normal');
  assert.equal(await p.evaluate(`document.body.innerText.includes('belongs on the page of the link')`), false);
  assert.equal(await p.evaluate(`document.body.innerText.split('\\n').some((line) => line.trim() === '·')`), false);
});

test('with the keyboard each link, finding and entry can be reached, and the focus stays on what unfolds', async () => {
  await open();
  for (const button of [ALL_FINDINGS, ALL_SOURCES, ALL_SKILLS, `${FINDINGS} .finds-box`, `${SKILLS}:first-child .chip`]) {
    assert.equal(await expanded(button), 'false', button);
    await enter(button);
    assert.equal(await expanded(button), 'true', button);
    assert.equal(await focused(button), true, button);
  }
  assert.deepEqual([await seen(SOURCES), await seen(FINDINGS), await seen(SKILLS)], [25, 18, 45]);
  assert.equal(await seen(`${FINDINGS} .why`), 1);
  assert.equal(await seen(`${SKILLS}:first-child .find-link`), 14);
  assert.equal(await p.evaluate(`document.querySelector('${SKILLS} .about').textContent`), 'confirmed · Its own page');
  assert.equal(await p.evaluate(`[...document.querySelectorAll('#research-sources a, #entries-skill a, #entries-skill button')].filter((n) => n.checkVisibility()).every((n) => n.tabIndex === 0)`), true);
  await enter(ALL_SKILLS);
  assert.equal(await seen(SKILLS), 12);
  assert.equal(await focused(ALL_SKILLS), true);
});

test('a list that folds keeps its button in view', async () => {
  await view(390, 300); // low enough that each list can scroll its button to the top
  await open();
  await p.evaluate(`document.documentElement.style.overflowAnchor = 'none'`);
  for (const button of [ALL_SOURCES, ALL_SKILLS]) {
    await click(button);
    await p.evaluate(`document.querySelector(${JSON.stringify(button)}).scrollIntoView({ block: 'start' })`);
    await enter(button);
    assert.equal(await expanded(button), 'false', button);
    assert.equal(await p.evaluate(`(() => { const box = document.querySelector(${JSON.stringify(button)}).getBoundingClientRect(); return box.top >= 0 && box.bottom <= innerHeight; })()`), true, button);
  }
});

test('a source number opens the list and goes to its row', async () => {
  await open();
  await p.evaluate(`[...document.querySelectorAll('[data-section="answer"] button.number')].at(-1).click()`);
  assert.equal(await expanded(ALL_SOURCES), 'true');
  assert.equal(await p.evaluate(`document.activeElement.getAttribute('href')`), '/index.html?item=l15');
  assert.equal(await p.evaluate(`(() => { const box = document.activeElement.getBoundingClientRect(); return box.top >= 0 && box.bottom <= innerHeight; })()`), true);
  await click('[data-section="answer"] button.number');
  assert.equal(await p.evaluate(`document.activeElement.getAttribute('href')`), '/index.html?item=l1');
  assert.equal(await expanded(ALL_SOURCES), 'true');
});

test('back from a link gives the same place with the same boxes open', async () => {
  await open();
  for (const button of [ALL_FINDINGS, ALL_SOURCES, ALL_SKILLS, `${FINDINGS} .finds-box`, `${SKILLS}:first-child .chip`]) await click(button);
  await p.evaluate(`scrollTo(0, 1400)`);
  await click(`${SOURCES}:nth-child(12) a`);
  await p.waitFor(`location.search === '?item=l12'`, { what: 'the page of the link' });
  await p.evaluate(`history.back()`);
  await p.waitFor(`location.search === '?id=r1' && document.querySelectorAll('${SKILLS}').length === 45 && scrollY === 1400`, { what: 'the same place' });
  assert.deepEqual([await seen(SOURCES), await seen(FINDINGS), await seen(SKILLS), await seen(`${FINDINGS} .why`)], [25, 18, 45, 1]);
  assert.equal(await expanded(`${SKILLS}:first-child .chip`), 'true');
});

test('a topic with 2 links and nothing else shows them, with nothing to unfold', async () => {
  mock.state.topics = [{ id: 'r1', name: 'Two links', state: 'active', itemIds: ['l1', 'l2'] }];
  mock.state.research = [];
  for (const width of [320, 390, 1280]) {
    await view(width);
    await p.goto(`${base}/topics.html?id=r1`);
    await p.waitFor(`document.querySelectorAll('#topic-items > li').length === 2`, { what: 'the links' });
    assert.equal(await seen('#topic-page .show-all, #topic-page .list-more, #topic-more, #topic-lists section'), 0);
    assert.equal(await p.evaluate(`document.documentElement.scrollWidth <= innerWidth`), true, `${width}`);
  }
});

test('a research without an answer says so and keeps its sources and lists', async () => {
  Object.assign(mock.state.research[0], { status: 'running', answer: null, citations: [], findings: [], questions: [], updatedAt: null });
  for (const width of [320, 390, 1280]) {
    await view(width);
    await open();
    assert.equal(await seen('[data-section="answer"] .status'), 1);
    assert.equal(await seen(SOURCES), 10);
    assert.equal(await seen(ALL_FINDINGS), 0);
    assert.equal(await p.evaluate(`document.documentElement.scrollWidth <= innerWidth`), true, `${width}`);
  }
});

test('the number of links stands apart from the name of a chip, is never cut and is said in words (#1284)', async () => {
  const LONG = 'A sample skill with a very long name that does not fit in one line of a phone, 2'.padEnd(80, '0');
  const cases = [['Python 3', 12, 'Python 3, 12 links'], [LONG, 1234, `${LONG}, 1,234 links`], ['Sample tool', 1, 'Sample tool, 1 link']];
  mock.state.topics[0].entities = { skill: cases.map(([name, count], i) => ({ id: `s${i}`, name, url: null, status: null, itemIds: Array.from({ length: count }, (_, n) => `l${n + 1}`) })) };
  assert.equal(LONG.length, 80);
  for (const width of [320, 390, 1280]) {
    await view(width);
    await open();
    const chips = await p.evaluate(`[...document.querySelectorAll('${SKILLS} .chip')].map((chip) => {
      const [name, count] = chip.children;
      const box = chip.getBoundingClientRect(), n = name.getBoundingClientRect(), c = count.getBoundingClientRect();
      return { name: name.textContent, count: count.textContent, gap: c.left - n.right, inside: count.scrollWidth <= count.clientWidth && c.left >= box.left && c.right <= box.right && box.right <= innerWidth, cut: name.scrollWidth > name.clientWidth };
    })`);
    assert.deepEqual(chips.map((chip) => chip.count).sort(), ['1', '1,234', '12'], `${width}`);
    for (const chip of chips) {
      assert.ok(chip.gap >= 7.9, `${width} ${chip.name}: gap ${chip.gap}`);
      assert.equal(chip.inside, true, `${width} ${chip.name}`);
      if (width < 1280) assert.equal(chip.cut, chip.name === LONG, `${width} ${chip.name}`);
    }
    assert.equal(await p.evaluate(`document.documentElement.scrollWidth <= innerWidth`), true, `${width}`);
  }
  const { nodes } = await browser.send('Accessibility.getFullAXTree', {}, p.sessionId);
  const names = nodes.filter((node) => node.role?.value === 'button').map((node) => node.name?.value);
  for (const [, , said] of cases) assert.ok(names.includes(said), `${said} in ${names.join(' | ')}`);
  await view(320);
  await click(`${SKILLS} .chip`);
  assert.equal(await p.evaluate(`(() => { const name = document.querySelector('${SKILLS} .chip span'); return name.scrollWidth <= name.clientWidth; })()`), true, 'an open chip shows the whole name');
});

test('screens of the chips', { skip: !process.env.SHOT }, async () => {
  const skill = (name, count, i) => ({ id: `s${i}`, name, url: null, status: null, itemIds: Array.from({ length: count }, (_, n) => `l${n + 1}`) });
  mock.state.topics[0].entities = { skill: [skill('Sample skill 1', 14, 1), skill('Python 3', 12, 2), skill('Sample tool', 1, 3), skill('A sample skill with a very long name that does not fit in one line of a phone', 1234, 4)] };
  await view(390);
  for (const scheme of ['light', 'dark']) {
    await browser.send('Emulation.setEmulatedMedia', { features: [{ name: 'prefers-color-scheme', value: scheme }] }, p.sessionId);
    await open();
    const clip = await p.evaluate(`(() => { const box = document.querySelector('#topic-lists section').getBoundingClientRect(); return { x: 0, y: box.top + scrollY - 8, width: innerWidth, height: box.height + 16, scale: 1 }; })()`);
    const { data } = await browser.send('Page.captureScreenshot', { captureBeyondViewport: true, clip }, p.sessionId);
    await writeFile(`${process.env.SHOT}-chips-390-${scheme}.png`, Buffer.from(data, 'base64'));
  }
  await browser.send('Emulation.setEmulatedMedia', { features: [] }, p.sessionId);
});

test('screens', { skip: !process.env.SHOT }, async () => {
  for (const width of [390, 1280]) {
    for (const scheme of ['light', 'dark']) {
      for (const state of ['folded', 'unfolded']) {
        await view(width);
        await browser.send('Emulation.setEmulatedMedia', { features: [{ name: 'prefers-color-scheme', value: scheme }] }, p.sessionId);
        await open();
        if (state === 'unfolded') for (const button of [`${FINDINGS} .finds-box`, `${SKILLS}:first-child .chip`]) await click(button);
        const { data } = await browser.send('Page.captureScreenshot', { captureBeyondViewport: true }, p.sessionId);
        await writeFile(`${process.env.SHOT}-${state}-${width}-${scheme}.png`, Buffer.from(data, 'base64'));
        console.log(width, scheme, state, await height(), 'px');
      }
    }
  }
});

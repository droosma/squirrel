import { after, before, beforeEach, test } from 'node:test';
import assert from 'node:assert/strict';
import { writeFile } from 'node:fs/promises';
import { launch } from './browser.mjs';
import { createMockApi } from './mock-api.mjs';

let mock;
let base;
let browser;
let p;

const slug = (name) => name.toLowerCase().replaceAll(' ', '-').replaceAll("'", '');
const thing = (kind, label, name, over = {}) => ({
  kind, label, name, maker: null, said: null, rating: null, seen: ['screen'], status: 'confirmed', url: null, title: name, details: {}, itemId: null, ...over,
});
const book = ([name, maker, said, rating], i) => thing('book', 'Books', name, {
  maker, said, rating, url: `https://www.goodreads.com/book/isbn/97800000000${10 + i}`, itemId: `book-${i}`,
});

const BOOKS = [
  ['Project Hail Mary', 'Andy Weir', 'The one that got me back into reading', '10/10'],
  ['The Midnight Library', 'Matt Haig', 'Read it on a bad week', '8/10'],
  ['Piranesi', 'Susanna Clarke', 'Go in knowing nothing', '9/10'],
  ['Dune', 'Frank Herbert', 'Slow for a hundred pages, then you cannot stop', '9/10'],
  ['Circe', 'Madeline Miller', 'Myth told from the other side', '8/10'],
  ['Klara and the Sun', 'Kazuo Ishiguro', 'Quiet and sad', '7/10'],
  ['The Song of Achilles', 'Madeline Miller', 'Bring tissues', '9/10'],
  ['Tomorrow and Tomorrow', 'Gabrielle Zevin', 'Friends who make games', '8/10'],
  ['Babel', 'R. F. Kuang', 'For people who love words', '8/10'],
  ['A Gentleman in Moscow', 'Amor Towles', 'A warm blanket of a book', '10/10'],
].map(book);

const repo = (name, path, over = {}) => thing('tool', 'Tools', name, { url: `https://github.com/${path}`, title: path, itemId: `tool-${slug(name)}`, ...over });
const TOOLS = [
  repo('Superpowers', 'obra/superpowers', { said: 'Makes Claude plan before it types' }),
  repo('uv', 'astral-sh/uv', { said: 'Python without the waiting', rating: '10/10' }),
  repo('Playwright MCP', 'microsoft/playwright-mcp', { said: 'Claude clicks through your app' }),
  repo('AI Studio', 'example/ai-studio', { status: 'guess', itemId: null, said: 'Try a model before you pay' }),
  thing('tool', 'Tools', 'Sprite Stacking', { status: 'none', title: null, said: 'Claude draws a tiny car and stacks it into 3D' }),
];

const HAIL = {
  kind: 'book', label: 'Books', name: 'Project Hail Mary', maker: 'Andy Weir',
  details: { author: 'Andy Weir', year: 2021, series: 'Standalone #1', rating: '4.2 of 163 readers', openLibrary: 'OL21745884W', isbn: '9780593135204' },
};
const mention = (id, title, creator, said, rating, day) => ({ id, title, url: `https://www.instagram.com/reel/${id}/`, sourceType: 'instagram', relation: 'mentioned-by', creator, capturedAt: `2026-12-${day}T10:00:00.000Z`, said, rating, confirmedFacts: null });
const related = (id, name) => ({ id, title: name, url: `https://www.goodreads.com/book/isbn/${id}`, sourceType: 'web', relation: 'mentions', creator: null, capturedAt: '2026-12-28T10:00:00.000Z' });

const reel = (id, title, summary, things) => ({ id, url: `https://www.instagram.com/reel/${id}/`, title, sourceType: 'instagram', status: 'summarised', summary, capturedAt: '2026-12-28T10:00:00.000Z', things });
const items = () => structuredClone([
  { ...reel('books', 'Ten books that got me reading again', 'Ten novels, each with a score.', BOOKS), related: BOOKS.map((b) => related(b.itemId, b.name)) },
  reel('tools', 'Five tools I use with Claude Code', 'Five tools, from planning to a 3D car.', TOOLS),
  reel('films', 'Two films for a rainy night', 'Two films.', [thing('film', 'Films', 'Arrival', { maker: 'Denis Villeneuve', url: 'https://example.org/arrival' })]),
  {
    id: 'book-0', url: BOOKS[0].url, title: 'Project Hail Mary', sourceType: 'web', status: 'summarised', capturedAt: '2026-12-28T10:00:00.000Z',
    summary: 'A lone astronaut must save the earth.', thing: HAIL, foundVia: { id: 'books', title: 'Ten books that got me reading again' },
    related: [
      mention('books', 'Ten books that got me reading again', 'Sample Reader', 'The one that got me back into reading', '10/10', 28),
      mention('space', 'Science fiction for people who do not read it', 'Sample Astronomer', 'The science is the fun part', '9/10', 29),
    ],
  },
]);

const view = (width, height = 844) => browser.send('Emulation.setDeviceMetricsOverride', { width, height, deviceScaleFactor: 1, mobile: width < 700 }, p.sessionId);
const emulate = (scheme) => browser.send('Emulation.setEmulatedMedia', { features: [{ name: 'prefers-color-scheme', value: scheme }, { name: 'prefers-reduced-motion', value: 'reduce' }] }, p.sessionId);
const texts = (selector) => p.evaluate(`[...document.querySelectorAll(${JSON.stringify(selector)})].filter((n) => !n.closest('[hidden]')).map((n) => n.textContent)`);
const text = (selector) => p.evaluate(`document.querySelector(${JSON.stringify(selector)})?.textContent ?? null`);
const click = (label) => p.evaluate(`document.querySelector('[aria-label=${JSON.stringify(label)}]').click()`);
const noSideways = () => p.evaluate(`document.documentElement.scrollWidth <= innerWidth`);
const focused = () => p.evaluate(`document.activeElement.textContent`);
const answers = () => mock.state.requests.filter((r) => r.path.endsWith('/things/answer'));

async function open(id) {
  await p.goto(`${base}/link.html?id=${id}`);
  await p.waitFor(`document.querySelector('#link h1') !== null`, { what: `the page of ${id}` });
}

before(async () => {
  mock = createMockApi();
  base = await mock.listen();
  browser = await launch({ extraArgs: process.env.CI ? ['--no-sandbox'] : [] });
  p = await browser.newPage();
  await browser.send('Page.enable', {}, p.sessionId);
});

beforeEach(async () => {
  Object.assign(mock.state, { offline: false, requests: [], answerFailure: 0, making: [] });
  mock.state.items.clear();
  mock.seed(items().map((item) => ({ ...item, learnings: [] })));
  await view(390);
  await emulate('light');
});

after(async () => {
  await browser?.close();
  await mock?.close();
});

test('the reel with ten books lists five under their label and shows all ten on a tap', async () => {
  await open('books');
  assert.deepEqual(await texts('.in-post h3'), ['Books']);
  assert.deepEqual(await texts('.thing-name'), BOOKS.slice(0, 5).map((b) => b.name));
  assert.equal(await text('.things li'), 'Project Hail Mary↗Andy WeirThe one that got me back into readingTheir rating: 10/10');
  assert.equal(await p.evaluate(`document.querySelector('.thing-name').getAttribute('href')`), '/link.html?id=book-0');
  assert.deepEqual(await p.evaluate(`((a) => [a.getAttribute('href'), a.getAttribute('aria-label'), a.target])(document.querySelector('.thing-open'))`),
    [BOOKS[0].url, 'Open Project Hail Mary at Goodreads', '_blank']);
  assert.equal(await text('.eyebrow'), null, 'the books of the post are not articles that the reel is about');
  assert.equal(await text('.show-all'), 'Show all 10');
  await p.evaluate(`document.querySelector('.show-all').focus()`);
  await p.press('Enter');
  assert.deepEqual(await texts('.thing-name'), BOOKS.map((b) => b.name));
  assert.equal(await text('.show-all'), null);
  assert.equal(await focused(), BOOKS[5].name);
});

test('the reel with five tools opens each repository; a guess says Maybe, and Yes makes the item', async () => {
  await open('tools');
  assert.deepEqual(await texts('.thing-name'), TOOLS.map((t) => t.name));
  assert.deepEqual(await texts('.maybe-badge'), ['Maybe']);
  assert.deepEqual(await p.evaluate(`[...document.querySelectorAll('.thing-open')].map((a) => a.getAttribute('aria-label'))`), [
    'Open Superpowers at GitHub', 'Open uv at GitHub', 'Open Playwright MCP at GitHub', 'Open the guess for AI Studio at GitHub',
  ]);
  assert.equal(await p.evaluate(`document.querySelectorAll('.things a.thing-name').length`), 3);

  await p.evaluate(`document.querySelector('[aria-label="Yes, this is it, AI Studio"]').focus()`);
  await p.press('Enter');
  await p.waitFor(`document.querySelector('.maybe-badge') === null`, { what: 'the answered guess' });
  assert.deepEqual(answers()[0].body, { kind: 'tool', name: 'AI Studio', maker: null, url: 'https://github.com/example/ai-studio', answer: 'yes' });
  assert.equal(await text('#link-status'), 'Saved. Squirrel makes a link of AI Studio.');
  assert.deepEqual(await texts('.thing-pending'), ['Making a link of it…']);
  assert.equal(await noSideways(), true);
  if (process.env.PROOF_DIR) {
    const { data } = await browser.send('Page.captureScreenshot', { format: 'png', captureBeyondViewport: true }, p.sessionId);
    await writeFile(`${process.env.PROOF_DIR}/pending-390.png`, Buffer.from(data, 'base64'));
  }
  await p.waitFor(`[...document.querySelectorAll('a.thing-name')].some((a) => a.textContent === 'AI Studio')`, { what: 'the new item', timeout: 15000 });
  assert.equal(await focused(), 'AI Studio');
  assert.deepEqual(await texts('.thing-pending'), []);
});

test('a page opened while the link is made shows it when it is there, and at the limit of the day says tomorrow', async () => {
  const tools = mock.state.items.get('tools').things;
  Object.assign(tools[3], { status: 'confirmed', pending: true, waits: null });
  mock.state.making.push({ thing: tools[3], reads: 3 });
  await open('tools');
  assert.deepEqual(await texts('.thing-pending'), ['Making a link of it…']);
  await p.waitFor(`document.querySelector('.thing-pending') === null`, { what: 'the new item', timeout: 15000 });
  assert.equal(await p.evaluate(`document.querySelectorAll('.things a.thing-name').length`), 4);

  Object.assign(tools[3], { itemId: null, pending: true, waits: 'daily-limit' });
  await open('tools');
  assert.deepEqual(await texts('.thing-pending'), ["Tomorrow: today's limit is reached"]);
});

test('No takes the address of a guess away, also after a reload', async () => {
  await open('tools');
  await click('No, AI Studio');
  await p.waitFor(`document.querySelector('.maybe-badge') === null`, { what: 'the answered guess' });
  assert.equal(answers()[0].body.answer, 'no');
  assert.equal(await text('#link-status'), 'Saved. Squirrel keeps that address of AI Studio away.');
  assert.equal(await focused(), 'AI Studio');
  await open('tools');
  assert.equal(await p.evaluate(`document.querySelectorAll('.thing-open').length`), 3);
  assert.equal(await p.evaluate(`document.querySelectorAll('.things button').length`), 0);
});

test('an answer that fails says so and can be sent again', async () => {
  await open('tools');
  mock.state.answerFailure = 500;
  await click('No, AI Studio');
  await p.waitFor(`document.querySelector('.thing-problem').textContent !== ''`, { what: 'the problem' });
  assert.equal(await text('.thing-problem'), 'Your answer was not saved (HTTP 500).');
  mock.state.offline = true;
  await click('No, AI Studio');
  await p.waitFor(`document.querySelector('.thing-problem').textContent.startsWith('Offline')`, { what: 'offline' });
  Object.assign(mock.state, { offline: false, answerFailure: 0 });
  await click('No, AI Studio');
  await p.waitFor(`document.querySelector('.maybe-badge') === null`, { what: 'the answered guess' });
});

test('a second answer that fails after the page was drawn again still says so', async () => {
  Object.assign(mock.state.items.get('tools').things[4], { status: 'guess', url: 'https://github.com/example/sprites' });
  await open('tools');
  await click('Yes, this is it, AI Studio');
  await p.evaluate(`const send = window.fetch; window.fetch = (url, options) => String(url).endsWith('/things/answer')
    ? new Promise((resolve) => { window.fail = () => resolve(new Response('{}', { status: 500 })); })
    : send(url, options)`);
  await click('No, Sprite Stacking');
  await p.waitFor(`[...document.querySelectorAll('a.thing-name')].some((a) => a.textContent === 'AI Studio')`, { what: 'the new item', timeout: 15000 });
  await p.evaluate(`window.fail()`);
  await p.waitFor(`document.querySelector('.thing-problem').textContent !== ''`, { what: 'the problem' });
  assert.equal(await text('.thing-problem'), 'Your answer was not saved (HTTP 500).');
});

test('an answer on a guess that is gone shows what is there now', async () => {
  await open('tools');
  Object.assign(mock.state.items.get('tools').things[3], { status: 'none', url: null, title: null });
  await click('Yes, this is it, AI Studio');
  await p.waitFor(`document.querySelector('.maybe-badge') === null`, { what: 'the new list' });
  assert.equal(await text('#link-status'), '');
});

test('a kind that the page does not know shows with its label and works', async () => {
  await open('films');
  assert.deepEqual(await texts('.in-post h3'), ['Films']);
  assert.deepEqual(await texts('.thing-name'), ['Arrival']);
  assert.equal(await p.evaluate(`document.querySelector('.thing-open').getAttribute('aria-label')`), 'Open Arrival at example.org');
});

test('the page of a book says what is known and where it was seen', async () => {
  await open('book-0');
  assert.deepEqual(await texts('.thing-facts p'), ['by Andy Weir', '2021', 'Series: Standalone #1', '4.2 of 163 readers, Open Library']);
  assert.equal(await text('#link a.key'), 'Open at Goodreads');
  assert.equal((await texts('#link .meta')).join().includes('article'), false);
  assert.deepEqual(await texts('#link h2'), ['You saw this in']);
  assert.deepEqual(await texts('.saw-in b'), ['Ten books that got me reading again', 'Science fiction for people who do not read it']);
  const day = await p.evaluate(`new Date('2026-12-28T10:00:00.000Z').toLocaleDateString(undefined, { day: 'numeric', month: 'short' })`);
  assert.equal((await texts('.saw-in small'))[0], `reel · Sample Reader · ${day}`);
  assert.deepEqual(await texts('.saw-in .said'), ['The one that got me back into reading', 'The science is the fun part']);
  assert.deepEqual(await texts('.saw-in .reason'), ['Their rating: 10/10', 'Their rating: 9/10']);
  assert.equal(await p.evaluate(`document.querySelector('.saw-in a').getAttribute('href')`), '/link.html?id=books');
});

test('nothing scrolls sideways at 320 px, and each control is large enough to tap', async () => {
  mock.state.items.get('tools').things[3].name = 'a-very-long-name-'.repeat(6);
  await view(320);
  for (const id of ['books', 'tools', 'book-0']) {
    await open(id);
    assert.equal(await noSideways(), true, id);
    assert.deepEqual(await p.evaluate(`[...document.querySelectorAll('.in-post a, .in-post button, .saw-in a')].filter((e) => e.getClientRects().length && e.getBoundingClientRect().height < 44).map((e) => e.textContent)`), [], id);
  }
});

test('proof shots at 390 px and 1280 px, by day and by night (SHOT only)', async (t) => {
  if (!process.env.SHOT) return t.skip('SHOT not set');
  for (const width of [390, 1280]) {
    for (const scheme of ['light', 'dark']) {
      await emulate(scheme);
      for (const id of ['books', 'tools', 'book-0']) {
        await view(width);
        await open(id);
        await p.evaluate(`document.fonts.ready.then(() => true)`);
        const height = await p.evaluate(`document.documentElement.scrollHeight`);
        await view(width, Math.max(height, 844));
        const { data } = await browser.send('Page.captureScreenshot', { format: 'png' }, p.sessionId);
        await writeFile(`${process.env.SHOT}-${id}-${width}-${scheme}.png`, Buffer.from(data, 'base64'));
      }
    }
  }
});

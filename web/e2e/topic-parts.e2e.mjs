// A large topic in parts (capture contract v44) in headless Chromium against the mock API.
// Run: cd web && npm run e2e. SHOT=<path prefix> also writes the page at 390 and 1280 px, by day and by night, and prints its size.
import { after, before, beforeEach, test } from 'node:test';
import assert from 'node:assert/strict';
import { writeFile } from 'node:fs/promises';
import { launch } from './browser.mjs';
import { createMockApi } from './mock-api.mjs';

let mock;
let base;
let browser;
let p;

const ids = Array.from({ length: 120 }, (_, i) => `part${String(i + 1).padStart(3, '0')}`);
const books = Array.from({ length: 25 }, (_, i) => ({ id: `b${i}`, name: `Book ${String(i + 1).padStart(2, '0')}`, url: null, status: null, itemIds: ids.slice(0, 25 - i) }));
const items = `document.querySelectorAll('#topic-items > li')`;
const bookRows = `document.querySelectorAll('[aria-label="Books"] > li').length`;
const shownBooks = `[...document.querySelectorAll('[aria-label="Books"] > li')].filter((li) => !li.hidden).length`;
const listButton = `document.querySelector('.list-more')`;
const firstBook = (what) => `document.querySelector('[aria-label="Books"] > li ${what}')`;
const titles = `[...document.querySelector('[aria-label="Books"] > li').querySelectorAll('.find-link b')].map((b) => b.textContent)`;
const entityReads = () => mock.state.requests.filter((r) => r.path.endsWith('/entities')).length;

async function open(count) {
  await p.goto(`${base}/topics.html?id=big`);
  await p.waitFor(`${items}.length === ${count} && document.querySelector('#topic-lists section') !== null`, { what: `${count} items` });
}

before(async () => {
  mock = createMockApi();
  base = await mock.listen();
  browser = await launch({ extraArgs: process.env.CI ? ['--no-sandbox'] : [] });
  p = await browser.newPage();
});

beforeEach(() => {
  mock.seed(ids.map((id, i) => ({ id, url: `https://example.com/${id}`, title: `Sample item ${i + 1}`, status: 'summarised' })));
  Object.assign(mock.state, { researchServed: true, topicParts: true, entityItemsServed: true, entityItemsFailures: 0, moreFails: false, requests: [], research: [] });
  mock.state.topics = [{ id: 'big', name: 'Large', itemIds: ids, digest: 'A digest of the sample items.', entities: { book: books } }];
});

after(async () => {
  await browser?.close();
  await mock?.close();
});

test('120 items come in three parts, the lists can be completed, and the place stays on the way back', async () => {
  await open(50);
  assert.equal(await p.evaluate(`${items}[0].id`), 'item-part120');
  assert.equal(await p.evaluate(`document.getElementById('topic-more').hidden`), true);
  assert.equal(await p.evaluate(`document.getElementById('topic-all').textContent`), 'Show 50 of 120');
  await p.evaluate(`document.getElementById('topic-all').click()`);
  assert.equal(await p.evaluate(`document.getElementById('topic-more').hidden`), false);
  assert.equal(await p.evaluate(`${listButton}.textContent`), 'All 25');
  assert.equal(await p.evaluate(bookRows), 20);
  assert.equal(await p.evaluate(shownBooks), 12);
  assert.equal(await p.evaluate(`${firstBook('.chip b')}.textContent`), '25');
  assert.equal(await p.evaluate(`${firstBook('.rest')}.textContent`), '');

  await p.evaluate(`document.getElementById('topic-more').click()`);
  await p.waitFor(`${items}.length === 100`, { what: 'second part' });
  await p.evaluate(`document.getElementById('topic-more').click()`);
  await p.waitFor(`${items}.length === 120`, { what: 'third part' });
  assert.equal(await p.evaluate(`document.getElementById('topic-more').hidden`), true);
  assert.equal(await p.evaluate(`new Set([...${items}].map((li) => li.id)).size`), 120);
  await p.evaluate(`document.getElementById('topic-all').click()`);
  assert.equal(await p.evaluate(`document.getElementById('topic-all').textContent`), 'Show all 120');
  await p.evaluate(`document.getElementById('topic-all').click()`);
  // The items of the third part give the entries their titles.
  assert.equal(await p.evaluate(`${titles}.length`), 20);
  assert.equal(await p.evaluate(`${titles}[0]`), 'Sample item 25');

  await p.evaluate(`${listButton}.click()`);
  await p.waitFor(`${shownBooks} === 25 && ${listButton}.textContent === 'Show fewer'`, { what: 'all books' });

  await p.evaluate(`scrollTo(0, 1500)`);
  await p.evaluate(`document.getElementById('all-topics').querySelector('a').click()`);
  await p.waitFor(`location.search === '' && document.querySelector('#topics > li') !== null`, { what: 'the topics' });
  await p.evaluate(`history.back()`);
  await p.waitFor(`location.search === '?id=big' && ${items}.length === 120 && ${shownBooks} === 25 && scrollY === 1500`, { what: 'the same place' });
});

const chipBooks = (itemIds) => [{ id: 'far', name: 'A far book', url: null, status: null, itemIds }];
const chip = `${firstBook('.chip')}`;
const rows = `${titles}.length`;
const words = `${firstBook('.rest')}.textContent`;
const more = firstBook('.links-more');
const moreText = `(${more}.hidden ? null : ${more}.textContent)`;
const linkReads = () => mock.state.requests.filter((r) => r.path.endsWith('/items')).length;

async function tap(itemIds, count = 50) {
  mock.state.topics[0].entities = { book: chipBooks(itemIds) };
  await open(count);
  await p.evaluate(`${chip}.click()`);
}

test('a chip whose links are all in a part that is not loaded shows them after a tap, and a second tap asks nothing', async () => {
  await tap(ids.slice(0, 14));
  await p.waitFor(`${rows} === 14`, { what: 'the links' });
  assert.equal(await p.evaluate(`${titles}[0]`), 'Sample item 14');
  assert.deepEqual(await p.evaluate(`[${words}, ${moreText}]`), ['', null]);
  await p.evaluate(`${chip}.click()`);
  await p.evaluate(`${chip}.click()`);
  assert.equal(await p.evaluate(rows), 14);
  assert.equal(linkReads(), 1);
});

test('the links that are loaded show at once, "Loading..." stands below them and "Show more" gives the next part', async () => {
  mock.state.topics[0].entities = { book: chipBooks([...ids.slice(0, 30), ...ids.slice(-3)]) };
  await open(50);
  await p.evaluate(`{
    const real = window.fetch;
    window.fetch = (path, init) => (String(path).includes('/items') ? new Promise((done) => { window.release = () => done(real(path, init)); }) : real(path, init));
    ${chip}.click();
  }`);
  assert.deepEqual(await p.evaluate(`[${rows}, ${words}]`), [3, 'Loading...']);
  await p.evaluate(`window.release()`);
  await p.waitFor(`${rows} === 20`, { what: 'the first part' });
  assert.deepEqual(await p.evaluate(`[${words}, ${moreText}]`), ['', 'Show more']);
  await p.evaluate(`${more}.focus()`);
  await p.press('Enter');
  await p.evaluate(`window.release()`);
  await p.waitFor(`${rows} === 33`, { what: 'the second part' });
  assert.equal(await p.evaluate(moreText), null);
  assert.equal(await p.evaluate(`document.activeElement.querySelector('b').textContent`), 'Sample item 13');
});

test('a failure says so, and "Try again" gets the links, also with the keyboard', async () => {
  mock.state.entityItemsFailures = 1;
  await tap(ids.slice(0, 2));
  await p.waitFor(`${words} === 'The links cannot be loaded now'`, { what: 'the failure' });
  assert.equal(await p.evaluate(moreText), 'Try again');
  await p.evaluate(`${chip}.click()`);
  await p.evaluate(`${chip}.click()`);
  assert.equal(linkReads(), 1);
  await p.evaluate(`${more}.focus()`);
  await p.press('Enter');
  await p.waitFor(`${rows} === 2`, { what: 'the links' });
  assert.deepEqual(await p.evaluate(`[${words}, ${moreText}]`), ['', null]);
  assert.equal(await p.evaluate(`document.activeElement.querySelector('b').textContent`), 'Sample item 2');
});

test('the keyboard opens a chip and reaches its links', async () => {
  mock.state.topics[0].entities = { book: chipBooks(ids.slice(0, 2)) };
  await open(50);
  await p.evaluate(`${chip}.focus()`);
  await p.press('Enter');
  await p.waitFor(`${rows} === 2`, { what: 'the links' });
  assert.equal(await p.evaluate(`document.activeElement === ${chip}`), true);
  assert.equal(await p.evaluate(`${firstBook('.find-link')}.tabIndex`), 0);
});

test('a server without the route shows the links that are known and says how to see the rest', async () => {
  mock.state.entityItemsServed = false;
  await tap([...ids.slice(0, 2), ids.at(-1)]);
  await p.waitFor(`${words} === 'Show more items above to see the rest'`, { what: 'the hint' });
  assert.deepEqual(await p.evaluate(`[${rows}, ${moreText}]`), [1, null]);
});

test('back from a link keeps the chip open with the parts that were loaded', async () => {
  await tap(ids.slice(0, 30));
  await p.waitFor(`${rows} === 20`, { what: 'the first part' });
  await p.evaluate(`${more}.click()`);
  await p.waitFor(`${rows} === 30`, { what: 'the second part' });
  await p.evaluate(`document.getElementById('all-topics').querySelector('a').click()`);
  await p.waitFor(`location.search === '' && document.querySelector('#topics > li') !== null`, { what: 'the topics' });
  await p.evaluate(`history.back()`);
  await p.waitFor(`location.search === '?id=big' && ${rows} === 30`, { what: 'the same links' });
});

test('a topic of 25 links asks nothing when a chip opens', async () => {
  mock.state.topics[0] = { id: 'big', name: 'Small', itemIds: ids.slice(0, 25), entities: { book: chipBooks(ids.slice(0, 25)) } };
  await open(25);
  await p.evaluate(`${chip}.click()`);
  assert.equal(await p.evaluate(rows), 25);
  assert.equal(linkReads(), 0);
});

test('screens of an open chip', { skip: !process.env.SHOT }, async () => {
  mock.state.topics[0].entities = { skill: [{ id: 's', name: 'Sample tool', url: null, status: null, itemIds: ids.slice(0, 4) }] };
  await browser.send('Emulation.setDeviceMetricsOverride', { width: 390, height: 844, deviceScaleFactor: 1, mobile: true }, p.sessionId);
  for (const scheme of ['light', 'dark']) {
    await browser.send('Emulation.setEmulatedMedia', { features: [{ name: 'prefers-color-scheme', value: scheme }] }, p.sessionId);
    await open(50);
    await p.evaluate(`document.fonts.ready.then(() => true)`);
    await p.evaluate(`document.querySelector('#topic-lists .chip').click()`);
    await p.waitFor(`document.querySelector('#topic-lists .chip-panel .rest').textContent !== 'Loading...'`, { what: 'the links' });
    const clip = await p.evaluate(`(() => { const box = document.querySelector('#topic-lists section').getBoundingClientRect(); return { x: 0, y: box.top + scrollY - 8, width: innerWidth, height: box.height + 16, scale: 1 }; })()`);
    const { data } = await browser.send('Page.captureScreenshot', { captureBeyondViewport: true, clip }, p.sessionId);
    await writeFile(`${process.env.SHOT}-open-390-${scheme}.png`, Buffer.from(data, 'base64'));
  }
  await browser.send('Emulation.setEmulatedMedia', { features: [] }, p.sessionId);
});

test('a small topic shows its items in the order they joined it, without buttons', async () => {
  mock.state.topics[0] = { id: 'big', name: 'Small', itemIds: ids.slice(0, 3), entities: { book: [{ id: 'b', name: 'A book', url: null, status: null, itemIds: ids.slice(0, 2) }] } };
  await open(3);
  assert.deepEqual(await p.evaluate(`[...${items}].map((li) => li.id)`), ['item-part001', 'item-part002', 'item-part003']);
  assert.equal(await p.evaluate(`document.getElementById('topic-more').hidden`), true);
  assert.equal(await p.evaluate(`${listButton}.hidden`), true);
  assert.deepEqual(await p.evaluate(titles), ['Sample item 1', 'Sample item 2']);
});

test('a small topic with more than 20 books shows all of them with all their items', async () => {
  mock.state.topics[0] = { id: 'big', name: 'Small', itemIds: ids.slice(0, 25), entities: { book: books } };
  await open(25);
  assert.equal(await p.evaluate(bookRows), 25);
  assert.equal(await p.evaluate(shownBooks), 12);
  await p.evaluate(`${listButton}.click()`);
  await p.waitFor(`${shownBooks} === 25`, { what: 'all books' });
  assert.equal((await p.evaluate(titles)).at(-1), 'Sample item 25');
  assert.equal(entityReads(), 0);
});

test('a click that opens a new tab leaves the history entry as it was', async () => {
  await open(50);
  for (const init of ['{ ctrlKey: true }', '{ metaKey: true }', '{ shiftKey: true }', '{ button: 1 }']) {
    await p.evaluate(`{
      const a = document.querySelector('#topic-items a');
      a.addEventListener('click', (e) => e.preventDefault(), { once: true });
      a.dispatchEvent(new MouseEvent('click', { bubbles: true, cancelable: true, ...${init} }));
    }`);
    assert.deepEqual(await p.evaluate(`[history.scrollRestoration, history.state?.saved ?? null]`), ['auto', null], init);
  }
});

test('a page from the back/forward cache drops the kept place', async () => {
  await open(50);
  await p.evaluate(`{
    const a = document.querySelector('#topic-items a');
    a.addEventListener('click', (e) => e.preventDefault(), { once: true });
    a.click();
  }`);
  assert.equal(await p.evaluate(`history.scrollRestoration`), 'manual');
  await p.evaluate(`dispatchEvent(new PageTransitionEvent('pageshow', { persisted: true }))`);
  assert.deepEqual(await p.evaluate(`[history.scrollRestoration, history.state?.saved ?? null]`), ['auto', null]);
});

test('one press loads all parts of a list, also above the size of one part', async () => {
  mock.state.topics[0].entities = { book: Array.from({ length: 230 }, (_, i) => ({ id: `b${i}`, name: `Book ${String(i + 1).padStart(3, '0')}`, url: null, status: null, itemIds: [ids[0]] })) };
  await open(50);
  await p.evaluate(`document.querySelector('.list-more').click()`);
  await p.waitFor(`${shownBooks} === 230 && ${listButton}.textContent === 'Show fewer'`, { what: 'all 230 books' });
});

test('the button of a list stays disabled when "Show more" draws the lists during its request', async () => {
  await open(50);
  await p.evaluate(`{
    const real = window.fetch;
    window.fetch = (path, init) => (String(path).includes('/entities') ? new Promise((done) => { window.release = () => done(real(path, init)); }) : real(path, init));
    document.querySelector('.list-more').click();
    document.getElementById('topic-more').click();
  }`);
  await p.waitFor(`${items}.length === 100 && !document.getElementById('topic-more').disabled`, { what: 'second part' });
  assert.equal(await p.evaluate(`${listButton}.getAttribute('aria-disabled')`), 'true');
  await p.evaluate(`${listButton}.click()`);
  await p.evaluate(`window.release()`);
  await p.waitFor(`${shownBooks} === 25 && !${listButton}.hasAttribute('aria-disabled')`, { what: 'all books' });
  assert.equal(entityReads(), 1);
});

test('a server without the parts gives the whole topic and the page shows all of it', async () => {
  mock.state.topicParts = false;
  await open(120);
  assert.equal(await p.evaluate(`${items}[0].id`), 'item-part001');
  assert.equal(await p.evaluate(bookRows), 25);
  assert.equal(await p.evaluate(`document.getElementById('topic-more').hidden`), true);
  await p.evaluate(`${listButton}.click()`);
  await p.waitFor(`${shownBooks} === 25`, { what: 'all books' });
  assert.equal(entityReads(), 0);
});

test('a part that does not load says so and the button stays for another try', async () => {
  await open(50);
  mock.state.moreFails = true;
  for (const button of ['#topic-more', '.list-more']) {
    await p.evaluate(`document.querySelector('${button}').click()`);
    await p.waitFor(`document.querySelector('${button} + .status').textContent === 'Could not load more. Try again.' && !document.querySelector('${button}').matches(':disabled, [aria-disabled]')`, { what: `the message beside ${button}` });
  }
  mock.state.moreFails = false;
  await p.evaluate(`document.getElementById('topic-more').click()`);
  await p.waitFor(`${items}.length === 100 && document.getElementById('topic-status').textContent === ''`, { what: 'second part' });
});

test('a large topic with running research also lists its items, without a digest', async () => {
  mock.state.research = [{ id: 'res1', topicId: 'big', name: 'Large', question: 'What is in it?', status: 'running', stopped: false, answer: null, citations: [], findings: [], questions: [], sources: [], updatedAt: null, error: null, web: true, nextLookAt: null, suggestions: [] }];
  await open(50);
  assert.equal(await p.evaluate(`document.getElementById('topic-reading').hidden`), false);
  assert.equal(await p.evaluate(`document.getElementById('topic-digest-part').hidden`), true);
  await p.evaluate(`document.getElementById('topic-all').click()`);
  assert.equal(await p.evaluate(`document.getElementById('topic-more').hidden`), false);
});

test('screens', { skip: !process.env.SHOT }, async () => {
  await open(50);
  for (const width of [390, 1280]) {
    for (const scheme of ['light', 'dark']) {
      await browser.send('Emulation.setDeviceMetricsOverride', { width, height: 844, deviceScaleFactor: 1, mobile: width < 700 }, p.sessionId);
      await browser.send('Emulation.setEmulatedMedia', { features: [{ name: 'prefers-color-scheme', value: scheme }] }, p.sessionId);
      for (const [part, target] of [['top', 'topic-name'], ['more', 'topic-more']]) {
        await p.evaluate(`document.getElementById('${target}').scrollIntoView({ block: '${part === 'top' ? 'start' : 'center'}' })`);
        const data = await browser.send('Page.captureScreenshot', {}, p.sessionId);
        await writeFile(`${process.env.SHOT}-${part}-${width}-${scheme}.png`, Buffer.from(data.data, 'base64'));
      }
    }
  }
  console.log('elements of the page, first part:', await p.evaluate(`document.getElementsByTagName('*').length`));
});

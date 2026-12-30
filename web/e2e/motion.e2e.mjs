// The movements of the cards (#702) in headless Chromium against the mock API.
// Run: cd web && npm run e2e. SHOT=<path prefix> also writes three frames of a landing and of an archived card at 390 px.
import { after, before, beforeEach, test } from 'node:test';
import assert from 'node:assert/strict';
import { writeFile } from 'node:fs/promises';
import { launch } from './browser.mjs';
import { createMockApi } from './mock-api.mjs';

const sleep = (ms) => new Promise((resolve) => setTimeout(resolve, ms));
let mock;
let base;
let browser;
let p;

const item = (id, status = 'summarised', minute = 0) => ({
  id, url: `https://example.com/${id}`, title: `A link that is ${status}`, status, tags: ['rust'],
  summary: status === 'summarised' ? 'Keep events small and versioned.' : null, capturedAt: `2026-12-01T10:${String(minute).padStart(2, '0')}:00.000Z`,
});
const motion = (value) => browser.send('Emulation.setEmulatedMedia', { features: [{ name: 'prefers-reduced-motion', value }] }, p.sessionId);
const ROWS = `document.querySelectorAll('#server-list > li').length`;
// Records each card, tag, summary and squirrel movement as it starts.
const record = () => p.evaluate(`(() => { window.__moves = []; const animate = Element.prototype.animate; Element.prototype.animate = function (...args) { if (this.matches('li.item')) window.__moves.push(String(args[0][1]?.transform).startsWith('translateX') ? 'shake' : this.dataset.id); if (this.matches('.mate, .mate picture')) window.__moves.push('hop'); if (this.matches('.run-art')) window.__moves.push('close'); if (this.matches('.item-tags > *')) window.__moves.push('tag'); if (this.matches('p.summary')) window.__moves.push('summary'); return animate.apply(this, args); }; })()`);
const moves = () => p.evaluate(`window.__moves`);
const clean = () => p.evaluate(`document.querySelectorAll('.puff').length === 0 && [...document.querySelectorAll('#server-list > li, #server-list .run-art, .mate, .mate picture')].every((e) => !e.getAttribute('style'))`);

async function open(count) {
  await p.goto(`${base}/index.html`);
  await p.waitFor(`${ROWS} === ${count}`, { what: 'the rows' });
}

// The list page with its own live socket, so a created message reaches it.
async function openLive(count) {
  mock.state.live = true;
  const others = mock.liveClients();
  await open(count);
  for (let i = 0; i < 50 && mock.liveClients() <= others; i++) await sleep(100);
  await sleep(300);
}

const finish = (id) => Object.assign(mock.state.items.get(id), { status: 'summarised', summary: 'Done.', steps: [{ step: 'fetch', status: 'done', runId: 'r1' }] });
const fail = (id) => Object.assign(mock.state.items.get(id), { status: 'failed', steps: [{ step: 'fetch', status: 'failed', runId: 'r1' }] });

// The card of one item: the rows of the overview have no tags, summary or art.
async function openItem(id) {
  await p.goto(`${base}/index.html?item=${id}`);
  await p.waitFor(`document.querySelector('#server-list > li') !== null`, { what: id });
}

// Saves a link with the Add dialog. The sync sends it, and the list merges its row.
async function add() {
  await p.evaluate(`document.getElementById('add-link').click()`);
  await p.waitFor(`document.querySelector('dialog.add-dialog')?.open`, { what: 'the dialog' });
  await p.type('dialog input[name=url]', 'https://example.com/added');
  await p.evaluate(`[...document.querySelectorAll('dialog button')].find((b) => b.textContent === 'Save').click()`);
}

// Opens the menu of the first row, puts the focus on Archive and presses Enter.
async function archiveByKeyboard() {
  await p.evaluate(`(() => { const li = document.querySelector('#server-list > li'); li.querySelector('.row-menu').open = true; [...li.querySelectorAll('button')].find((b) => b.textContent === 'Archive').focus(); })()`);
  await p.press('Enter');
  await p.waitFor(`document.querySelector('#server-list > li [role=status]')?.textContent === 'Archived.'`, { what: '"Archived."' });
}

before(async () => {
  mock = createMockApi();
  base = await mock.listen();
  browser = await launch({ extraArgs: process.env.CI ? ['--no-sandbox'] : [] });
  p = await browser.newPage();
});

beforeEach(async () => {
  await p.goto(`${base}/__mock/blank`); // closes the live socket of the test before
  mock.state.live = false;
  mock.state.items.clear();
  mock.state.queue.clear();
  await browser.send('Emulation.setDeviceMetricsOverride', { width: 390, height: 700, deviceScaleFactor: 1, mobile: true }, p.sessionId);
  await motion('no-preference');
});

after(async () => {
  await browser?.close();
  await mock?.close();
});

test('Archive with the keyboard: the card flies to the squirrel, which hops, and the focus goes to the next item', async () => {
  mock.seed([item('first', 'summarised', 2), item('second', 'summarised', 1)]);
  await open(2);
  await record();
  await archiveByKeyboard();
  await p.waitFor(`${ROWS} === 1`, { what: 'the card is gone', timeout: 8000 });
  assert.deepEqual(await moves(), ['first', 'hop', 'first']);
  assert.equal(await p.evaluate(`document.activeElement.dataset.id`), 'second');
  assert.equal(await clean(), true);
});

test('Archive with the squirrel out of sight: the card fades as before', async () => {
  mock.seed([item('first', 'summarised', 2), item('second', 'summarised', 1)]);
  await open(2);
  await record();
  await archiveByKeyboard();
  // The class is there for a short time only, so an observer records it: a poll can miss it.
  await p.evaluate(`new MutationObserver((changes) => { if (changes.some((c) => c.target.classList.contains('removing'))) window.__faded = true; }).observe(document.querySelector('#server-list'), { subtree: true, attributeFilter: ['class'] })`);
  await p.evaluate(`document.body.style.minHeight = '3000px'; window.scrollTo(0, 1500)`);
  await p.waitFor(`${ROWS} === 1`, { what: 'the card is gone' });
  assert.equal(await p.evaluate(`window.__faded`), true);
  assert.deepEqual(await moves(), []);
});

test('ten items that arrive together: no more than 3 land, and nothing is left behind', async () => {
  mock.seed([item('old')]);
  await openLive(1);
  await record();
  const ids = Array.from({ length: 10 }, (_, i) => `new${i}`);
  mock.seed(ids.map((id, i) => item(id, 'summarised', i + 1)));
  // All in one task of the page, so they are together however slow the reads are.
  await p.evaluate(`(() => { const read = window.fetch; const held = []; window.fetch = (url, options) => (/captures\\/new/.test(url) ? new Promise((resolve) => { held.push(() => resolve(read(url, options))); if (held.length === 10) Promise.all(held.map((go) => go())); }) : read(url, options)); })()`);
  for (const id of ids) mock.push({ type: 'created', id });
  await p.waitFor(`${ROWS} === 11`, { what: 'all rows' });
  await p.waitFor(`document.querySelectorAll('.puff').length === 0`, { what: 'the leaves are gone' });
  const landed = new Set(await moves());
  assert.ok(landed.size >= 1 && landed.size <= 3, `${[...landed]}`);
  assert.equal(await clean(), true);
});

test('a card that finishes shows its tags and summary with a movement', async () => {
  mock.seed([item('slow', 'processing')]);
  await openItem('slow');
  await record();
  Object.assign(mock.state.items.get('slow'), { status: 'summarised', summary: 'Done.', steps: [{ step: 'fetch', status: 'done', runId: 'r1' }] });
  await p.waitFor(`document.querySelector('#server-list p.summary')`, { what: 'the summary', timeout: 20000 });
  assert.deepEqual(await moves(), ['tag', 'summary', 'hop']);
  // The CSS animations of the row art are not movements of the card.
  await p.waitFor(`document.querySelector('#server-list > li').getAnimations({ subtree: true }).every((a) => a.animationName || a.transitionProperty)`, { what: 'over' });
  assert.equal(await clean(), true);
});

test('the running row of a finished card fades and closes before it goes', async () => {
  mock.seed([item('slow', 'processing')]);
  await openItem('slow');
  await record();
  finish('slow');
  await p.waitFor(`document.querySelector('#server-list .run-art[data-state="stashed"]')`, { what: 'stashed', timeout: 20000 });
  await p.waitFor(`!document.querySelector('#server-list .run-art')`, { what: 'the row is gone', timeout: 8000 });
  assert.equal((await moves()).at(-1), 'close');
  assert.equal(await clean(), true);
});

test('a card shakes when its link fails', async () => {
  mock.seed([item('slow', 'processing')]);
  await open(1);
  await record();
  fail('slow');
  await p.waitFor(`document.querySelector('#server-list .row-problem')`, { what: 'stuck', timeout: 20000 });
  assert.deepEqual(await moves(), ['shake']);
});

test('a link added with Add lands when the sync merges it into the list', async () => {
  mock.seed([item('old')]);
  await open(1);
  await record();
  await add();
  await p.waitFor(`${ROWS} === 2`, { what: 'the new row', timeout: 20000 });
  const id = await p.evaluate(`document.querySelector('#server-list > li').dataset.id`);
  assert.deepEqual((await moves()).filter((move) => move !== 'tag'), [id]);
  await p.waitFor(`document.querySelectorAll('.puff').length === 0`, { what: 'the leaves are gone' });
  assert.equal(await clean(), true);
});

test('reduced motion: no card moves and no leaf is made', async () => {
  await motion('reduce');
  mock.seed([item('old'), item('slow', 'processing'), item('bad', 'processing')]);
  await openLive(3);
  await record();
  finish('slow');
  fail('bad');
  mock.push({ type: 'settled', id: 'slow' });
  mock.push({ type: 'settled', id: 'bad' });
  await p.waitFor(`!document.querySelector('#server-list li[data-id="slow"] .row-state') && document.querySelector('#server-list .row-problem')`, { what: 'both settled', timeout: 40000 });
  await add();
  await p.waitFor(`${ROWS} === 4`, { what: 'the added row', timeout: 20000 });
  mock.seed([item('new', 'summarised', 5)]);
  mock.push({ type: 'created', id: 'new' });
  await p.waitFor(`${ROWS} === 5`, { what: 'the new row' });
  await archiveByKeyboard();
  await p.waitFor(`${ROWS} === 4`, { what: 'the card is gone' });
  assert.deepEqual(await moves(), []);
  assert.equal(await clean(), true);
});

test('proof frames at 390 px (SHOT only)', async (t) => {
  if (!process.env.SHOT) return t.skip('SHOT is not set');
  // Holds each movement at `ms` and takes a picture.
  const frames = async (name, times) => {
    for (const [i, ms] of times.entries()) {
      await p.evaluate(`document.getAnimations().filter((a) => !a.animationName && !a.transitionProperty).forEach((a) => { a.pause(); a.currentTime = ${ms}; })`);
      const { data } = await browser.send('Page.captureScreenshot', { format: 'png' }, p.sessionId);
      await writeFile(`${process.env.SHOT}-${name}-${i + 1}.png`, Buffer.from(data, 'base64'));
    }
  };
  const statuses = ['captured', 'processing', 'summarised', 'processed', 'needs-extractor', 'blocked-quota', 'failed', 'blocked-auth'];
  mock.seed(statuses.map((s, i) => item(s, s, i)));
  await openLive(statuses.length);
  await p.waitFor(`[...document.images].every((i) => i.complete)`, { what: 'images' });
  mock.seed([item('arrives', 'summarised', 30)]);
  mock.push({ type: 'created', id: 'arrives' });
  await p.waitFor(`document.querySelector('.puff')`, { what: 'landing' });
  await frames('land', [200, 480, 800]);

  await open(statuses.length + 1);
  await archiveByKeyboard();
  await p.waitFor(`document.querySelector('#server-list > li').getAnimations().length > 0`, { what: 'the flight' });
  await frames('archive', [100, 350, 560]);
});

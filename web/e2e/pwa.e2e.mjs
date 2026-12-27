// E2E tests for the PWA in headless Edge (or Chrome) against the mock API.
// Run: cd web && npm run e2e. Not part of `npm test`, because it needs a browser.
import { after, before, test } from 'node:test';
import assert from 'node:assert/strict';
import { launch } from './browser.mjs';
import { ASK_FIXTURE, createMockApi } from './mock-api.mjs';

const UUID = /^[0-9a-f]{8}-[0-9a-f]{4}-4[0-9a-f]{3}-[89ab][0-9a-f]{3}-[0-9a-f]{12}$/;
const sleep = (ms) => new Promise((resolve) => setTimeout(resolve, ms));

let mock;
let base;
let browser;
let p;

async function until(fn, what, timeout = 10000) {
  const end = Date.now() + timeout;
  while (Date.now() < end) {
    const value = fn();
    if (value) return value;
    await sleep(100);
  }
  throw new Error(`Timed out waiting for: ${what}`);
}

const requests = (method, path) => mock.state.requests.filter((r) => r.method === method && (!path || r.path === path));
const js = (value) => JSON.stringify(value);

async function clickChip(text, scope = 'document') {
  await p.waitFor(`[...${scope}.querySelectorAll('button.chip')].some((b) => b.textContent === ${js(text)})`, { what: `chip ${text}` });
  await p.evaluate(`[...${scope}.querySelectorAll('button.chip')].find((b) => b.textContent === ${js(text)}).click()`);
}

async function clickButton(text) {
  await p.waitFor(`[...document.querySelectorAll('button')].some((b) => b.textContent === ${js(text)} && !b.closest('[hidden]'))`, { what: `button ${text}` });
  // A row action lives in the overflow menu: open the menu first, as a user does.
  await p.evaluate(`(() => {
    const b = [...document.querySelectorAll('button')].find((x) => x.textContent === ${js(text)} && !x.closest('[hidden]'));
    const menu = b.closest('details.row-menu');
    if (menu) menu.open = true;
    b.click();
  })()`);
}

async function share(fields) {
  await p.evaluate(`(() => {
    const f = document.createElement('form');
    f.method = 'POST'; f.action = '/share-target'; f.enctype = 'multipart/form-data';
    for (const [name, value] of Object.entries(${js(fields)})) {
      const input = document.createElement('input'); input.name = name; input.value = value; f.append(input);
    }
    document.body.append(f);
    f.submit();
  })()`);
  await p.waitFor(`location.pathname === '/note.html' && !document.getElementById('share').hidden`, { what: 'note page' });
}

// window.close() is a stub: it only logs. The log also gets 'committed' when a write to the captures store commits,
// so a test can prove the record is in IndexedDB before the page closes.
async function stubClose() {
  await p.evaluate(`(() => {
    window.__log = [];
    const transaction = IDBDatabase.prototype.transaction;
    IDBDatabase.prototype.transaction = function (stores, mode, ...rest) {
      const tx = transaction.call(this, stores, mode, ...rest);
      if (mode === 'readwrite' && [].concat(stores).includes('captures')) tx.addEventListener('complete', () => window.__log.push('committed'));
      return tx;
    };
    window.close = () => window.__log.push('close');
  })()`);
}

const SAVED_CONFIRMATION = 'Saved ✓ — press Back to return. Open the list';

// Waits until the list page loaded GET /api/captures with this query and rendered the result.
async function listLoaded(search) {
  await p.waitFor(`location.search === ${js(search)}`, { what: `page ${search}` });
  await until(() => requests('GET', '/api/captures').some((r) => r.query === search), `GET ${search}`);
  await p.waitFor(`document.getElementById('server-status').textContent !== 'Loading...'`, { what: 'list rendered' });
}

async function pressKey(key, code = key) {
  const text = key === 'Enter' ? '\r' : undefined;
  for (const type of ['rawKeyDown', 'keyUp']) {
    await browser.send('Input.dispatchKeyEvent', { type: type === 'rawKeyDown' && text ? 'keyDown' : type, key, code, text: type === 'keyUp' ? undefined : text, windowsVirtualKeyCode: key === 'Enter' ? 13 : 27 }, p.sessionId);
  }
}

// Hides the shares that earlier tests left. A style, not `hidden`: list.js reads IndexedDB and can unhide #local after the server rows show.
const hideLocal = () => p.evaluate(`(() => { const s = new CSSStyleSheet(); s.replaceSync('#local { display: none }'); document.adoptedStyleSheets.push(s); })()`);

const serverTitles = () => p.evaluate(`[...document.querySelectorAll('#server-list li h3')].map((h) => h.textContent)`);

before(async () => {
  mock = createMockApi();
  base = await mock.listen();
  mock.seed([
    { id: 's1', url: 'https://github.com/rust-lang/rust', title: 'Rust repo', note: 'needle in a haystack', tags: ['rust', 'tools'], capturedAt: '2026-11-20T10:00:00.000Z' },
    { id: 's2', url: 'https://github.com/golang/go', title: 'Go repo', tags: ['go', 'tools'], capturedAt: '2026-11-21T10:00:00.000Z' },
    { id: 's3', url: 'https://www.youtube.com/watch?v=1', title: 'A talk', tags: ['video'], capturedAt: '2026-11-22T10:00:00.000Z' },
    { id: 's4', url: 'https://example.com/untagged', title: 'Plain page', tags: [], capturedAt: '2026-11-23T10:00:00.000Z' },
    { id: 's5', url: 'https://github.com/x/y', title: 'Another rust thing', tags: ['rust'], capturedAt: '2026-11-24T10:00:00.000Z' },
    { id: 's6', url: 'https://example.com/xss', title: '<img src=x onerror="window.pwned=1">', tags: [], capturedAt: '2026-11-01T10:00:00.000Z' },
  ]);
  // A headless runner has no mouse, so (hover: hover) is false there: declare one (hover, fine pointer). Linux CI runners need --no-sandbox.
  const mouseDevice = '--blink-settings=primaryHoverType=2,availableHoverTypes=2,primaryPointerType=4,availablePointerTypes=4';
  browser = await launch({ extraArgs: [mouseDevice, ...(process.env.CI ? ['--no-sandbox'] : [])] });
  p = await browser.newPage();
});

after(async () => {
  await browser?.close();
  await mock?.close();
});

test('a pending v1 record from an older version survives the IndexedDB upgrade and posts as v1', async () => {
  const v1 = { schemaVersion: 1, id: '11111111-1111-4111-8111-111111111111', url: null, title: 'Old share', text: 'https://old.example/a', note: 'from v1', capturedAt: '2026-11-01T08:00:00.000Z', client: 'pwa/1' };
  await p.goto(`${base}/__mock/blank`); // no service worker yet: create the version 1 database like the old app did
  await p.evaluate(`new Promise((resolve, reject) => {
    const r = indexedDB.open('squirrel', 1);
    r.onupgradeneeded = () => r.result.createObjectStore('captures', { keyPath: 'id' }).createIndex('state', 'state');
    r.onsuccess = () => {
      const tx = r.result.transaction('captures', 'readwrite');
      tx.objectStore('captures').put({ ...${js(v1)}, state: 'pending-sync', updatedAt: 'x' });
      tx.oncomplete = () => { r.result.close(); resolve(true); };
    };
    r.onerror = () => reject(r.error);
  })`);
  await p.goto(`${base}/index.html`);
  const post = await until(() => requests('POST', '/api/captures').find((r) => r.body.id === v1.id), 'v1 POST');
  assert.deepEqual(post.body, v1);
  // The database is now version 2 and holds the tag cache.
  await p.waitFor(`new Promise((resolve) => { const r = indexedDB.open('squirrel'); r.onsuccess = () => { const ok = r.result.version === 2 && r.result.objectStoreNames.contains('kv'); r.result.close(); resolve(ok); }; })`, { what: 'db version 2' });
  await p.waitFor(`navigator.serviceWorker.controller !== null`, { what: 'service worker controls the page' });
});

test('art: a picture loads once into its own cache and then works without the network (#695)', async () => {
  await p.goto(`${base}/index.html`);
  await p.waitFor(`navigator.serviceWorker.controller !== null`, { what: 'service worker controls the page' });
  const load = `fetch('/art/1/wood.webp').then((r) => r.status + ' ' + r.headers.get('content-type'))`;
  assert.equal(await p.evaluate(load), '200 image/webp');
  await p.waitFor(`caches.open('squirrel-art-1').then((c) => c.match('/art/1/wood.webp')).then((r) => r !== undefined)`, { what: 'picture cached' });
  mock.state.artDown = true;
  try {
    assert.equal(await p.evaluate(load), '200 image/webp');
  } finally {
    mock.state.artDown = false;
  }
});

// optional: SHOT=<prefix> saves phone-width light and dark screenshots of the page as PR proof
async function pageShots(name, height = 700) {
  if (!process.env.SHOT) return;
  await browser.send('Emulation.setDeviceMetricsOverride', { width: 390, height, deviceScaleFactor: 2, mobile: true }, p.sessionId);
  for (const scheme of ['light', 'dark']) {
    await browser.send('Emulation.setEmulatedMedia', { features: [{ name: 'prefers-color-scheme', value: scheme }] }, p.sessionId);
    const data = await browser.send('Page.captureScreenshot', {}, p.sessionId);
    await (await import('node:fs/promises')).writeFile(`${process.env.SHOT}-${name}-${scheme}.png`, Buffer.from(data.data, 'base64'));
  }
  await browser.send('Emulation.setEmulatedMedia', { features: [{ name: 'prefers-color-scheme', value: 'light' }] }, p.sessionId);
}

// Proof shots of the token dialog at 390px and 1280px, light and dark (SHOT=<prefix>).
async function tokenShots(name) {
  if (!process.env.SHOT) return;
  for (const [width, height, mobile] of [[390, 760, true], [1280, 800, false]]) {
    await browser.send('Emulation.setDeviceMetricsOverride', { width, height, deviceScaleFactor: 1, mobile }, p.sessionId);
    for (const scheme of ['light', 'dark']) {
      await browser.send('Emulation.setEmulatedMedia', { features: [{ name: 'prefers-color-scheme', value: scheme }] }, p.sessionId);
      const data = await browser.send('Page.captureScreenshot', {}, p.sessionId);
      await (await import('node:fs/promises')).writeFile(`${process.env.SHOT}-${name}-${width}-${scheme}.png`, Buffer.from(data.data, 'base64'));
    }
  }
  await browser.send('Emulation.setEmulatedMedia', { features: [{ name: 'prefers-color-scheme', value: 'light' }] }, p.sessionId);
}

test('share -> note page: tap two suggestions, add one new tag, save; the POST body matches contract v2', async () => {
  await share({ title: 'Cool repo', text: 'Look at https://github.com/a/b', url: '' });
  assert.equal(await p.evaluate(`document.getElementById('share-title').textContent`), 'Cool repo');
  assert.equal(await p.evaluate(`document.getElementById('share-host').textContent`), 'github.com');
  assert.equal(await p.evaluate(`!!document.querySelector('#share picture.squirrel-holding')`), true);
  assert.equal(await p.evaluate(`document.querySelector('#share .voice').textContent`), 'Got it. Saved on this device.');
  await pageShots('share');
  // Same-site suggestions come first.
  await p.waitFor(`document.querySelector('.chips.suggestions button')?.textContent === '+ rust'`, { what: 'site suggestion first' });
  await clickChip('+ rust');
  await clickChip('+ tools');
  // The help button toggles the tag hint.
  assert.equal(await p.evaluate(`document.querySelector('.tag-help').hidden`), true);
  await p.evaluate(`document.querySelector('.tag-help-toggle').click()`);
  assert.equal(await p.evaluate(`document.querySelector('.tag-help-toggle').getAttribute('aria-expanded')`), 'true');
  assert.match(await p.evaluate(`document.querySelector('.tag-help').hidden ? '' : document.querySelector('.tag-help').textContent`), /Enter or comma/);
  await p.type('.tag-input', 'Machine Learning');
  assert.equal(await p.evaluate(`document.querySelector('.tag-hint').textContent`), 'Saved as: machine-learning');
  await p.press('Enter');
  await p.waitFor(`document.querySelector('.chips.chosen').textContent.includes('machine-learning')`);
  assert.equal(await p.evaluate(`location.pathname`), '/note.html', 'Enter in the tag input must not submit the form');
  await p.type('#note', 'read this weekend');
  await stubClose();
  await p.evaluate(`document.getElementById('save').click()`);
  // From a share: the record commits, then the page closes. The stub blocks the close, so the confirmation shows.
  await p.waitFor(`window.__log.includes('close')`, { what: 'window.close()' });
  // The save can commit twice when the debounced autosave and the Save click race: the order (commit before close) is the contract.
  assert.deepEqual((await p.evaluate(`window.__log`)).filter((e, i, log) => e !== log[i - 1]), ['committed', 'close']);
  await p.waitFor(`!document.getElementById('saved').hidden`, { what: 'confirmation' });
  assert.equal(await p.evaluate(`document.getElementById('saved').textContent`), SAVED_CONFIRMATION);
  assert.equal(await p.evaluate(`document.querySelector('#saved a').getAttribute('href')`), '/index.html');

  const post = await until(() => requests('POST', '/api/captures').find((r) => r.body.title === 'Cool repo'), 'POST');
  const body = post.body;
  assert.deepEqual(Object.keys(body).sort(), ['capturedAt', 'client', 'id', 'note', 'queue', 'schemaVersion', 'tags', 'text', 'title', 'url']);
  assert.equal(body.schemaVersion, 2);
  assert.match(body.id, UUID);
  assert.equal(body.url, null);
  assert.equal(body.text, 'Look at https://github.com/a/b');
  assert.equal(body.note, 'read this weekend');
  assert.equal(body.client, 'pwa/1');
  assert.match(body.capturedAt, /^\d{4}-\d\d-\d\dT\d\d:\d\d:\d\d\.\d{3}Z$/);
  assert.deepEqual(body.tags, ['rust', 'tools', 'machine-learning']);
  await p.waitFor(`document.getElementById('status').textContent === 'Saved and synced.'`);
});

test('"Save without note or tags" is one tap and sends no note and no tags', async () => {
  await share({ title: 'Quick one', text: 'https://quick.example/x', url: '' });
  await clickChip('+ rust');
  await p.type('#note', 'ignored');
  await stubClose();
  await p.evaluate(`document.getElementById('save-plain').click()`);
  await p.waitFor(`window.__log.includes('close')`, { what: 'window.close()' });
  // The debounced draft save may commit once more before the tap; close must come last, after a commit.
  const log = await p.evaluate(`window.__log`);
  assert.equal(log.at(-1), 'close');
  assert.ok(log.slice(0, -1).length > 0 && log.slice(0, -1).every((e) => e === 'committed'));
  const post = await until(() => requests('POST', '/api/captures').find((r) => r.body.title === 'Quick one'), 'POST');
  assert.equal(post.body.note, null);
  assert.deepEqual(post.body.tags, []);
});

test('offline: the note page shows cached suggestions, saves locally, and syncs later', async () => {
  mock.state.offline = true;
  await share({ title: 'Offline share', text: 'https://github.com/off/line', url: '' });
  await p.waitFor(`[...document.querySelectorAll('.chips.suggestions button')].map((b) => b.textContent).includes('+ rust')`, { what: 'cached suggestions' });
  await clickChip('+ go');
  await stubClose();
  await p.evaluate(`document.getElementById('save').click()`);
  await p.waitFor(`!document.getElementById('saved').hidden`, { what: 'confirmation while offline' });
  await p.waitFor(`document.getElementById('status').textContent === 'Saved on this device. It syncs when you are online.'`, { what: 'offline status' });
  mock.state.offline = false;
  await p.goto(`${base}/index.html`);
  const post = await until(() => requests('POST', '/api/captures').find((r) => r.body.title === 'Offline share'), 'POST after reconnect');
  assert.deepEqual(post.body.tags, ['go']);
});

test('note page opened from the list: the save goes back to the list, no close', async () => {
  await share({ title: 'From the list', text: 'https://list.example/a', url: '' });
  const id = await p.evaluate(`new URLSearchParams(location.search).get('id')`);
  await p.goto(`${base}/index.html`);
  await p.waitFor(`[...document.querySelectorAll('a')].some((a) => a.getAttribute('href') === '/note.html?id=' + ${js(id)})`, { what: 'Add tags link' });
  await p.evaluate(`[...document.querySelectorAll('a')].find((a) => a.getAttribute('href') === '/note.html?id=' + ${js(id)}).click()`);
  await p.waitFor(`location.pathname === '/note.html' && !document.getElementById('share').hidden`, { what: 'note page from the list' });
  await stubClose();
  await p.evaluate(`window.__oldPage = true; document.getElementById('save-plain').click()`);
  await p.waitFor(`location.pathname === '/index.html' && !window.__oldPage`, { what: 'back to the list' });
  await until(() => requests('POST', '/api/captures').find((r) => r.body.id === id), 'POST');
});

test('add dialog: keyboard open, invalid URL saves nothing, valid link with note and tags syncs, Escape returns focus', async () => {
  await p.goto(`${base}/index.html`);
  await p.waitFor(`document.querySelectorAll('#server-list li').length > 0`);
  const posts = () => requests('POST', '/api/captures').length;
  const before = posts();
  await p.evaluate(`document.getElementById('add-link').focus()`);
  await pressKey('Enter');
  await p.waitFor(`document.querySelector('dialog.add-dialog')?.open && document.activeElement.name === 'url'`, { what: 'dialog open, focus in' });
  await pressKey('Escape');
  await p.waitFor(`!document.querySelector('dialog.add-dialog') && document.activeElement.id === 'add-link'`, { what: 'Escape closes, focus returns' });
  await p.evaluate(`document.getElementById('add-link').click()`);
  await p.waitFor(`document.querySelector('dialog.add-dialog')?.open`);
  await addShots('empty');
  await p.type('dialog input[name=url]', 'ftp://nope.example/x');
  await p.evaluate(`[...document.querySelectorAll('dialog button')].find((b) => b.textContent === 'Save').click()`);
  await p.waitFor(`!document.querySelector('#add-url-error').hidden`, { what: 'URL error' });
  await sleep(300);
  assert.equal(posts(), before);
  await addShots('error');
  await p.evaluate(`document.querySelector('dialog input[name=url]').value = '  https://added.example/post  '`);
  await p.type('dialog textarea', 'from the add dialog');
  await p.type('.tag-input', 'Added Tag');
  await pressKey('Enter');
  await p.evaluate(`[...document.querySelectorAll('dialog button')].find((b) => b.textContent === 'Save').click()`);
  await p.waitFor(`!document.querySelector('dialog.add-dialog')`, { what: 'dialog closes' });
  const post = await until(() => requests('POST', '/api/captures').find((r) => r.body.url === 'https://added.example/post'), 'POST');
  assert.equal(post.body.note, 'from the add dialog');
  assert.deepEqual(post.body.tags, ['added-tag']);
  assert.equal(post.body.client, 'pwa/1');
  await p.waitFor(`document.querySelector('#server-list li')?.textContent.includes('added.example')`, { what: 'row at the top' });
  await addShots('saved');
});

test('add dialog: offline save stays on the device and syncs when online', async () => {
  await p.goto(`${base}/index.html`);
  await p.waitFor(`document.querySelectorAll('#server-list li').length > 0`);
  mock.state.offline = true;
  await p.evaluate(`document.getElementById('add-link').click()`);
  await p.waitFor(`document.querySelector('dialog.add-dialog')?.open`);
  await p.type('dialog input[name=url]', 'https://offline-add.example/p');
  await p.evaluate(`[...document.querySelectorAll('dialog button')].find((b) => b.textContent === 'Save').click()`);
  await p.waitFor(`document.getElementById('local-list').textContent.includes('waiting to sync')`, { what: 'pending row' });
  mock.state.offline = false;
  await p.goto(`${base}/index.html`);
  await until(() => requests('POST', '/api/captures').find((r) => r.body.url === 'https://offline-add.example/p'), 'POST after reconnect');
});

// Proof shots of the list header and the Add dialog at 390px and 1280px, light and dark (SHOT=<prefix>).
const addShots = async (name) => {
  await tokenShots(`add-${name}`);
  await browser.send('Emulation.clearDeviceMetricsOverride', {}, p.sessionId); // later tests expect the default viewport
};

test('list: search sends q and shows only matches; values render as text', async () => {
  await p.goto(`${base}/index.html`);
  await p.waitFor(`document.querySelectorAll('#server-list li').length > 0`);
  assert.equal(await p.evaluate(`document.querySelectorAll('#server-list img:not(picture.squirrel > img)').length`), 0);
  assert.ok((await serverTitles()).includes('<img src=x onerror="window.pwned=1">'));
  assert.equal(await p.evaluate(`window.pwned`), undefined);

  await p.type('input[name=q]', 'needle');
  await pressKey('Enter');
  await listLoaded('?q=needle');
  assert.deepEqual(await serverTitles(), ['Rust repo']);
  assert.ok(requests('GET', '/api/captures').some((r) => r.query === '?q=needle'));
});

test('list: a search with no match says so and offers a clear link', async () => {
  await p.goto(`${base}/index.html?q=zzz`);
  await listLoaded('?q=zzz');
  assert.equal(await p.evaluate(`document.getElementById('server-status').textContent`), 'No items match. Clear filters');
  assert.equal(await p.evaluate(`document.querySelector('#server-status a').getAttribute('href')`), '/index.html');
});

test('list: tag filter chips combine with AND; a chosen filter is removable', async () => {
  await p.goto(`${base}/index.html`);
  assert.ok(!(await p.evaluate(`document.getElementById('tag-filter').textContent.includes('#')`)), 'filter chips have no #');
  await clickChip('rust', `document.getElementById('tag-filter')`);
  await listLoaded('?tag=rust');
  const rust = await serverTitles();
  assert.ok(rust.includes('Rust repo') && rust.includes('Another rust thing'));
  await clickChip('tools', `document.getElementById('tag-filter')`);
  await listLoaded('?tag=rust&tag=tools');
  const both = await serverTitles();
  assert.ok(both.includes('Rust repo'));
  assert.ok(!both.includes('Another rust thing'));
  await clickChip('rust \u00d7');
  await p.waitFor(`location.search === '?tag=tools'`, { what: 'tag=tools' });
});

test('list: a tap on a tag of an item filters by it', async () => {
  await p.goto(`${base}/index.html?q=Go+repo`);
  await clickChip('go', `document.getElementById('server-list')`);
  await p.waitFor(`location.search === '?q=Go+repo&tag=go'`, { what: 'tag from item' });
});

test('list: "Untagged only" shows items without tags and hides the tag filter', async () => {
  await p.goto(`${base}/index.html?tag=rust`);
  await p.evaluate(`(() => { const c = document.querySelector('input[name=untagged]'); c.checked = true; c.dispatchEvent(new Event('change', { bubbles: true })); })()`);
  await listLoaded('?untagged=true');
  const titles = await serverTitles();
  assert.ok(titles.includes('Plain page'));
  assert.ok(!titles.includes('Rust repo'));
  assert.equal(await p.evaluate(`document.querySelectorAll('#tag-filter-options button').length`), 0);
});

test('list: edit note and tags with the chip editor; PATCH sends only the changes', async () => {
  await p.goto(`${base}/index.html?q=haystack`);
  await clickButton('Edit');
  await p.waitFor(`document.querySelector('.edit-form')`);
  assert.equal(await p.evaluate(`document.querySelector('#server-list .actions').checkVisibility()`), false, 'item buttons hide while editing');
  await clickChip('tools \u00d7', `document.querySelector('.edit-form')`);
  await clickChip('+ go', `document.querySelector('.edit-form')`);
  await p.evaluate(`document.querySelector('.edit-form textarea').value = ''`);
  await p.type('.edit-form textarea', 'new note');
  await clickButton('Save');
  const patch = await until(() => requests('PATCH', '/api/captures/s1')[0], 'PATCH');
  assert.deepEqual(patch.body, { note: 'new note', tags: ['rust', 'go'] });
  await p.waitFor(`!document.querySelector('.edit-form') && document.querySelector('#server-list .note')?.textContent === 'new note'`, { what: 'updated item' });
  assert.deepEqual(await p.evaluate(`[...document.querySelectorAll('#server-list .item-tags button')].map((b) => b.textContent)`), ['rust', 'go']);
});

test('list: an edit form that opens before the tag list is there gets the suggestions when it arrives (#745)', async () => {
  let release;
  mock.state.tagsGate = new Promise((resolve) => { release = resolve; });
  await p.goto(`${base}/index.html`);
  await p.evaluate(`new Promise((resolve, reject) => {
    const r = indexedDB.open('squirrel');
    r.onsuccess = () => {
      const tx = r.result.transaction('kv', 'readwrite');
      tx.objectStore('kv').delete('tags');
      tx.oncomplete = () => { r.result.close(); resolve(true); };
      tx.onerror = () => reject(tx.error);
    };
    r.onerror = () => reject(r.error);
  })`);
  try {
    await p.goto(`${base}/index.html?q=Another`);
    await clickButton('Edit');
    await clickChip('rust \u00d7', `document.querySelector('.edit-form')`); // the user starts before the list arrives
    assert.equal(await p.evaluate(`document.querySelectorAll('.edit-form .chips.suggestions button').length`), 0);
    release();
    await clickChip('+ rust', `document.querySelector('.edit-form')`);
    await clickButton('Cancel');
  } finally {
    release();
    mock.state.tagsGate = undefined;
  }
});

test('add dialog: opened before the tag list is there, it gets the suggestions when it arrives (#768)', async () => {
  let release;
  mock.state.tagsGate = new Promise((resolve) => { release = resolve; });
  await p.goto(`${base}/index.html`);
  await p.evaluate(`new Promise((resolve, reject) => {
    const r = indexedDB.open('squirrel');
    r.onsuccess = () => {
      const tx = r.result.transaction('kv', 'readwrite');
      tx.objectStore('kv').delete('tags');
      tx.oncomplete = () => { r.result.close(); resolve(true); };
      tx.onerror = () => reject(tx.error);
    };
    r.onerror = () => reject(r.error);
  })`);
  try {
    await p.goto(`${base}/index.html?q=Another`);
    await p.evaluate(`document.getElementById('add-link').click()`);
    await p.waitFor(`document.querySelector('dialog.add-dialog')?.open`);
    assert.equal(await p.evaluate(`document.querySelectorAll('.add-dialog .chips.suggestions button').length`), 0);
    release();
    await clickChip('+ rust', `document.querySelector('.add-dialog')`);
    await clickButton('Cancel');
  } finally {
    release();
    mock.state.tagsGate = undefined;
  }
});

test('list: archive shows "Archived." then removes the item; the archived view restores it the same way', async () => {
  await p.goto(`${base}/index.html?q=Plain`);
  await clickButton('Archive');
  const patch = await until(() => requests('PATCH', '/api/captures/s4')[0], 'PATCH archive');
  assert.deepEqual(patch.body, { archived: true });
  await p.waitFor(`document.querySelector('#server-list li [role=status]')?.textContent === 'Archived.'`, { what: '"Archived." in the item' });
  // After about 2.5 s the item fades out and leaves the DOM. Focus moves to the list heading (no other item here).
  await p.waitFor(`document.querySelectorAll('#server-list li').length === 0`, { what: 'archived item removed', timeout: 6000 });
  assert.equal(await p.evaluate(`document.activeElement.id`), 'saved-heading');

  await p.goto(`${base}/index.html?q=Plain&archived=true`);
  await p.waitFor(`document.querySelector('#server-list .badge:nth-child(3)')?.textContent === 'archived'`, { what: 'archived badge' });
  await clickButton('Unarchive');
  const unarchive = await until(() => requests('PATCH', '/api/captures/s4')[1], 'PATCH unarchive');
  assert.deepEqual(unarchive.body, { archived: false });
  await p.waitFor(`document.querySelector('#server-list li [role=status]')?.textContent === 'Restored.'`, { what: '"Restored." in the item' });
  await p.waitFor(`document.querySelectorAll('#server-list li').length === 0`, { what: 'restored item removed', timeout: 6000 });
});

test('list: in "All", archive and unarchive update the item in place with no leftover text', async () => {
  mock.state.items.get('s4').status = 'summarised'; // a captured item would show the live "Queued…" text
  await p.goto(`${base}/index.html?q=Plain&archived=all`);
  await clickButton('Archive');
  await p.waitFor(`document.querySelector('#server-list .badge:nth-child(3)')?.textContent === 'archived'`, { what: 'archived badge in place' });
  await clickButton('Unarchive');
  await p.waitFor(`!document.querySelector('#server-list .badge:nth-child(3)') && [...document.querySelectorAll('#server-list button')].some((b) => b.textContent === 'Archive')`, { what: 'active item in place' });
  await sleep(3000); // longer than the status time: the item must not fade out
  assert.equal(await p.evaluate(`document.querySelectorAll('#server-list li').length`), 1);
  assert.equal(await p.evaluate(`document.querySelector('#server-list [role=status]').textContent`), '');
  assert.equal(mock.state.items.get('s4').archivedAt, null);
});

test('list: delete asks for confirmation, then sends DELETE', async () => {
  await p.goto(`${base}/index.html?q=talk`);
  await clickButton('Delete');
  assert.equal(requests('DELETE').length, 0, 'the first tap only asks');
  await clickButton('Yes, delete');
  await until(() => requests('DELETE', '/api/captures/s3')[0], 'DELETE');
  await p.waitFor(`document.getElementById('server-list').textContent.includes('Deleted.')`);
  assert.equal(mock.state.items.has('s3'), false);
  // After about 2.5 s the deleted item fades out and leaves the DOM. Focus moves to the list heading (no other item here).
  await p.waitFor(`document.querySelectorAll('#server-list li').length === 0`, { what: 'deleted item removed', timeout: 6000 });
  assert.equal(await p.evaluate(`document.activeElement.id`), 'saved-heading');
});

test('list: Remove on a rejected share asks first; Cancel keeps the record, Yes removes it', async () => {
  const rec = { schemaVersion: 2, id: '22222222-2222-4222-8222-222222222222', url: null, title: 'Bad share', text: 'https://bad.example/a', note: '', tags: [], capturedAt: '2026-11-01T08:00:00.000Z', client: 'pwa/1', state: 'rejected', error: { message: 'No.' }, updatedAt: 'x' };
  await p.goto(`${base}/index.html`);
  const put = (record) => p.evaluate(`new Promise((resolve, reject) => {
    const r = indexedDB.open('squirrel');
    r.onsuccess = () => {
      const tx = r.result.transaction('captures', 'readwrite');
      tx.objectStore('captures').put(${js(record)});
      tx.oncomplete = () => { r.result.close(); resolve(true); };
      tx.onerror = () => reject(tx.error);
    };
    r.onerror = () => reject(r.error);
  })`);
  await put(rec);
  await p.goto(`${base}/index.html`);
  await clickButton('Remove');
  await p.waitFor(`document.body.textContent.includes('This is the only copy')`, { what: 'confirm' });
  // A sync result renders the local list again (#762). The new record shows that the render happened.
  const later = { ...rec, id: '33333333-3333-4333-8333-333333333333', title: 'Later share', capturedAt: '2026-10-01T08:00:00.000Z' };
  await put(later);
  await p.evaluate(`navigator.serviceWorker.ready.then((r) => r.active.postMessage({ type: 'sync' }))`);
  await p.waitFor(`document.getElementById('local-list').textContent.includes('Later share')`, { what: 'list rendered again' });
  assert.equal(await p.evaluate(`document.body.textContent.includes('This is the only copy')`), true, 'the confirm stays');
  assert.equal(await p.evaluate(`document.activeElement.textContent`), 'Cancel', 'the focus stays');
  await p.evaluate(`new Promise((resolve) => { const r = indexedDB.open('squirrel'); r.onsuccess = () => { const tx = r.result.transaction('captures', 'readwrite'); tx.objectStore('captures').delete(${js(later.id)}); tx.oncomplete = () => { r.result.close(); resolve(true); }; }; })`);
  await p.waitFor(`[...document.querySelectorAll('button')].some((b) => b.textContent === 'Copy link')`, { what: 'Copy link' });
  if (process.env.SHOT) { // optional: save a phone-width screenshot as PR proof
    await browser.send('Emulation.setDeviceMetricsOverride', { width: 390, height: 520, deviceScaleFactor: 2, mobile: true }, p.sessionId);
    const shot = await browser.send('Page.captureScreenshot', {}, p.sessionId);
    await (await import('node:fs/promises')).writeFile(process.env.SHOT, Buffer.from(shot.data, 'base64'));
  }
  await clickButton('Cancel');
  assert.notEqual(await p.evaluate(idbValue('captures', rec.id)), null, 'Cancel keeps the record');
  await clickButton('Remove');
  await clickButton('Yes, remove');
  await p.waitFor(`${idbValue('captures', rec.id)}.then((r) => r === null)`, { what: 'record removed' });
});

test('list: Reprocess from a chosen step sends POST /reprocess and returns focus to the row actions', async () => {
  await p.goto(`${base}/index.html?q=Plain`);
  await clickButton('Reprocess');
  await p.evaluate(`(() => { const s = document.querySelector('select[aria-label="Reprocess from step"]'); s.value = 'extract'; })()`);
  await clickButton('Start');
  const post = await until(() => requests('POST', '/api/captures/s4/reprocess')[0], 'POST reprocess');
  assert.deepEqual(post.body, { fromStep: 'extract' });
  await p.waitFor(`document.getElementById('server-list').textContent.includes('Queued…')`);
  assert.equal(await p.evaluate(`document.activeElement.matches('.row-menu summary')`), true, 'the menu closes and its button takes focus');
  const reprocessDisabled = `[...document.querySelectorAll('#server-list button')].find((b) => b.textContent === 'Reprocess').disabled`;
  assert.equal(await p.evaluate(reprocessDisabled), true, 'disabled while the job is pending');
  mock.state.items.get('s4').steps = [{ step: 'extract', status: 'done', runId: 'r-again', finishedAt: '2026-12-01T10:00:00.000Z' }];
  await p.waitFor(`!(${reprocessDisabled})`, { what: 'Reprocess enabled when final' });
});

const rowText = `document.querySelector('#server-list li').textContent`;

test('list: a captured item updates by itself when the worker finishes it; only its row changes', async () => {
  mock.seed([{ id: 'w1', url: 'https://example.com/w1', title: 'Watch me', capturedAt: '2026-11-30T10:00:00.000Z' }]);
  try {
    await p.goto(`${base}/index.html?q=Watch`);
    await p.waitFor(`${rowText}.includes('Queued…')`, { what: 'queued label' });
    const listGets = requests('GET', '/api/captures').length;
    const item = mock.state.items.get('w1');
    item.status = 'processing';
    await p.waitFor(`${rowText}.includes('Processing…')`, { what: 'processing label' });
    assert.equal(await p.evaluate(`document.querySelector('#server-list .gem[data-status]').classList.contains('tone-info')`), true);
    Object.assign(item, { status: 'summarised', summary: 'Done by the worker.', steps: [{ step: 'fetch', status: 'done', runId: 'r1' }] });
    await p.waitFor(`${rowText}.includes('Done by the worker.') && !${rowText}.includes('Processing…')`, { what: 'summary', timeout: 10000 });
    assert.equal(await p.evaluate(`document.querySelector('#server-list .gem[data-status]').textContent`), 'summarised');
    assert.equal(await p.evaluate(`document.querySelector('#server-list .gem[data-status]').classList.contains('tone-ok')`), true);
    assert.equal(requests('GET', '/api/captures').length, listGets, 'the list is not fetched again');
  } finally {
    mock.state.items.delete('w1');
  }
});

test('list: the live socket moves the step bar and a settled message loads the final item (#191)', async () => {
  // Leave the earlier page first: it retries /api/live and can connect once `live` is true. Its socket would then count as
  // this page's socket, and the push below would be lost (#725).
  await p.goto('about:blank');
  mock.state.live = true;
  mock.seed([{ id: 'l1', url: 'https://example.com/l1', title: 'Live me', capturedAt: '2026-11-30T10:00:00.000Z', status: 'processing' }]);
  try {
    await p.goto(`${base}/index.html?q=Live`);
    await p.waitFor(`${rowText}.includes('Processing…') && document.querySelector('#server-list .step-bar.waiting')`, { what: 'indeterminate bar' });
    await until(() => mock.liveClients() > 0, 'socket open');
    const shot = async (name) => { // optional: SHOT=<prefix> saves phone-width light and dark screenshots as PR proof
      if (!process.env.SHOT) return;
      await browser.send('Emulation.setDeviceMetricsOverride', { width: 390, height: 360, deviceScaleFactor: 2, mobile: true }, p.sessionId);
      await p.evaluate(`document.querySelector('#server-list').scrollIntoView()`);
      await new Promise((r) => setTimeout(r, 700)); // let the width transition finish
      for (const scheme of ['light', 'dark']) {
        await browser.send('Emulation.setEmulatedMedia', { features: [{ name: 'prefers-color-scheme', value: scheme }] }, p.sessionId);
        const data = await browser.send('Page.captureScreenshot', {}, p.sessionId);
        await (await import('node:fs/promises')).writeFile(`${process.env.SHOT}-${name}-${scheme}.png`, Buffer.from(data.data, 'base64'));
      }
      await browser.send('Emulation.setEmulatedMedia', { features: [{ name: 'prefers-color-scheme', value: 'light' }] }, p.sessionId);
    };
    assert.equal(await p.evaluate(`!!document.querySelector('#server-list picture.squirrel-burying')`), true);
    assert.notEqual(await p.evaluate(`getComputedStyle(document.querySelector('#server-list .step-bar')).animationName`), 'none'); // queued bar pulses
    await shot('queued');
    mock.push({ type: 'progress', id: 'l1', status: 'processing', progress: { step: 'extract', index: 2, total: 4 } });
    await p.waitFor(`${rowText}.includes('Step 2 of 4: extract')`, { what: 'step label' });
    await shot('running');
    const q = (js) => p.evaluate(js);
    assert.equal(await q(`!!document.querySelector('#server-list picture.squirrel-burying')`), true);
    assert.equal(await q(`document.querySelectorAll('#server-list .seg').length`), 4);
    assert.equal(await q(`document.querySelectorAll('#server-list .seg.done').length`), 1);
    assert.equal(await q(`document.querySelectorAll('#server-list .seg')[1].classList.contains('now')`), true);
    assert.equal(await q(`document.querySelector('#server-list .step-bar').getAttribute('aria-valuenow')`), '1');
    assert.equal(await q(`document.querySelector('#server-list .step-bar').getAttribute('aria-label')`), 'Step 2 of 4: extract');
    Object.assign(mock.state.items.get('l1'), { status: 'summarised', summary: 'Settled by socket.' });
    mock.push({ type: 'settled', id: 'l1' });
    await p.waitFor(`${rowText}.includes('Settled by socket.') && !document.querySelector('#server-list .step-bar')`, { what: 'final item', timeout: 5000 });
    await p.waitFor(`!!document.querySelector('#server-list picture.squirrel-stashed')`, { what: 'stashed art' });
    await shot('settled');
    await p.waitFor(`!document.querySelector('#server-list picture.squirrel-stashed')`, { what: 'stashed art gone', timeout: 6000 });
  } finally {
    mock.state.live = false;
    mock.state.items.delete('l1');
  }
});

test('list: with the socket refused, the poll watch still fills the bar and settles the row (#191)', async () => {
  mock.seed([{ id: 'l2', url: 'https://example.com/l2', title: 'Poll me', capturedAt: '2026-11-30T10:00:00.000Z', status: 'processing', progress: { step: 'fetch', index: 1, total: 4 } }]);
  try {
    await p.goto(`${base}/index.html?q=Poll`);
    await p.waitFor(`${rowText}.includes('Step 1 of 4: fetch')`, { what: 'bar from the list answer' });
    Object.assign(mock.state.items.get('l2'), { status: 'summarised', summary: 'Settled by poll.', progress: null });
    await p.waitFor(`${rowText}.includes('Settled by poll.') && !document.querySelector('#server-list .step-bar')`, { what: 'settled by poll', timeout: 10000 });
  } finally {
    mock.state.items.delete('l2');
  }
});

test('list: a settled item shows its display title and links without a reload (CQ-4)', async () => {
  mock.seed([{ id: 'w2', url: 'https://www.instagram.com/reel/w2/', title: 'Reel', sourceType: 'instagram', capturedAt: '2026-11-30T10:00:00.000Z' }]);
  try {
    await p.goto(`${base}/index.html?q=Reel`);
    await p.waitFor(`${rowText}.includes('Queued…')`, { what: 'queued label' });
    assert.deepEqual(await p.evaluate(`document.querySelectorAll('#server-list .links li').length`), 0);
    const shot = async (name) => { // optional: SHOT=<prefix> saves phone-width screenshots as PR proof
      if (!process.env.SHOT) return;
      await browser.send('Emulation.setDeviceMetricsOverride', { width: 390, height: 360, deviceScaleFactor: 2, mobile: true }, p.sessionId);
      await p.evaluate(`document.querySelector('#server-list').scrollIntoView()`);
      const data = await browser.send('Page.captureScreenshot', {}, p.sessionId);
      await (await import('node:fs/promises')).writeFile(`${process.env.SHOT}-${name}.png`, Buffer.from(data.data, 'base64'));
    };
    await shot('before');
    Object.assign(mock.state.items.get('w2'), {
      status: 'summarised', summary: 'Done.', displayTitle: 'shadcn-ui/ui', steps: [{ step: 'fetch', status: 'done', runId: 'r1' }],
      links: [{ url: 'https://github.com/shadcn-ui/ui', status: 'confirmed', title: 'shadcn-ui/ui' }],
    });
    await p.waitFor(`document.querySelector('#server-list h3').textContent === 'shadcn-ui/ui'`, { what: 'new heading', timeout: 10000 });
    await p.waitFor(`document.querySelector('#server-list .links li')?.textContent === 'Link: shadcn-ui/ui'`, { what: 'link row' });
    await shot('after');
  } finally {
    mock.state.items.delete('w2');
  }
});

test('list: a sync adds new items on top and an older answer never replaces a newer one (CQ-13)', async () => {
  mock.seed([
    { id: 'o1', url: 'https://example.com/o1', title: 'Order one', status: 'summarised', capturedAt: '2026-11-30T10:00:00.000Z' },
    { id: 'o2', url: 'https://example.com/o2', title: 'Order stale', status: 'summarised', capturedAt: '2026-11-30T11:00:00.000Z' },
  ]);
  try {
    await p.goto(`${base}/index.html?q=Order`);
    await p.waitFor(`document.querySelectorAll('#server-list li').length === 2`, { what: 'two items' });
    // Hold the first list answer until the second one has arrived.
    await p.evaluate(`(() => {
      const real = window.fetch;
      let calls = 0;
      let release;
      const gate = new Promise((r) => { release = r; });
      window.fetch = async (...args) => {
        const n = url_is_list(args[0]) ? ++calls : 0;
        const res = await real(...args);
        if (n === 1) await gate; else if (n === 2) setTimeout(release, 300);
        return res;
      };
      function url_is_list(u) { return String(u).startsWith('/api/captures?'); }
      document.querySelector('#server-list li').dataset.keep = 'yes'; // an existing row must stay
    })()`);
    const sync = `navigator.serviceWorker.dispatchEvent(new MessageEvent('message', { data: { type: 'sync-result', synced: 1 } }))`;
    await p.evaluate(sync); // request 1 sees o2 ("Order stale")
    mock.state.items.delete('o2');
    mock.seed([{ id: 'o3', url: 'https://example.com/o3', title: 'Order new', status: 'summarised', capturedAt: '2026-11-30T12:00:00.000Z' }]);
    await p.evaluate(sync); // request 2 sees o1 and o3
    await p.waitFor(`document.querySelectorAll('#server-list li').length >= 3`, { what: 'new item added', timeout: 5000 });
    await new Promise((r) => setTimeout(r, 800)); // the held answer arrives now
    const titles = await serverTitles();
    assert.ok(titles.includes('Order new'), 'the new item is shown');
    assert.ok(titles.includes('Order one'), 'the existing row stays');
    assert.equal(await p.evaluate(`document.querySelectorAll('#server-list li[data-keep]').length`), 1, 'rows are not replaced');
  } finally {
    for (const id of ['o1', 'o2', 'o3']) mock.state.items.delete(id);
  }
});

test('list: "Load more" comes back after a failed page load and loads the next page (CQ-12-13)', async () => {
  const ids = Array.from({ length: 55 }, (_, i) => `pg${i}`);
  mock.seed(ids.map((id, i) => ({ id, url: `https://example.com/${id}`, title: `Paged ${i}`, status: 'summarised', capturedAt: new Date(Date.UTC(2026, 10, 1, 0, i)).toISOString() })));
  try {
    await p.goto(`${base}/index.html?q=Paged`);
    await p.waitFor(`document.querySelectorAll('#server-list li').length === 50 && !document.getElementById('more').hidden`, { what: 'first page and More' });
    mock.state.listFailures = 1;
    await p.evaluate(`document.getElementById('more').click()`);
    await p.waitFor(`document.getElementById('server-status').textContent.includes('Could not load the list')`, { what: 'failure message' });
    assert.equal(await p.evaluate(`document.getElementById('more').hidden`), false, 'More is back after the failure');
    await p.evaluate(`document.getElementById('more').scrollIntoView()`);
    await tokenShots('more-after-failure');
    await p.evaluate(`document.getElementById('more').click()`);
    await p.waitFor(`document.querySelectorAll('#server-list li').length === 55 && document.getElementById('more').hidden`, { what: 'second page' });
  } finally {
    mock.state.listFailures = 0;
    for (const id of ids) mock.state.items.delete(id);
  }
});

const suggestedStep = (suggestedTags) => ({ step: 'summarise', status: 'done', runId: 'r1', result: { suggestedTags } });
const chipTexts = () => p.evaluate(`[...document.querySelectorAll('#server-list .item-suggestions button')].map((b) => b.textContent)`);

test('list: suggested tags show as chips, new ones marked; a tap adds the tag and the chip goes', async () => {
  mock.seed([{
    id: 'g1', url: 'https://example.com/g1', title: 'Suggest me', status: 'summarised', summary: 'S.', tags: ['go'], capturedAt: '2026-11-30T10:00:00.000Z',
    steps: [suggestedStep([{ tag: 'rust', kind: 'existing' }, { tag: 'go', kind: 'existing' }, { tag: 'new-idea', kind: 'new' }])],
  }]);
  try {
    await p.goto(`${base}/index.html?q=Suggest`);
    await p.waitFor(`document.querySelector('#server-list .item-suggestions')`, { what: 'suggestion chips' });
    assert.deepEqual(await chipTexts(), ['+ rust', '+ new-idea (new)']); // "go" is hidden: the item has it
    assert.deepEqual(mock.state.items.get('g1').tags, ['go'], 'nothing applied without a tap');
    await clickChip('+ new-idea (new)', `document.querySelector('#server-list')`);
    await p.waitFor(`!document.querySelector('#server-list').textContent.includes('+ new-idea')`, { what: 'chip gone' });
    assert.deepEqual(mock.state.items.get('g1').tags, ['go', 'new-idea']);
    assert.deepEqual(requests('PATCH', '/api/captures/g1').at(-1).body, { tags: ['go', 'new-idea'] });
    assert.deepEqual(await chipTexts(), ['+ rust']);
  } finally {
    mock.state.items.delete('g1');
  }
});

test('list: a tapped suggestion shows "Added <tag> · Undo"; Undo sends a PATCH that removes it; chips are 44 px high', async () => {
  mock.seed([{
    id: 'g4', url: 'https://example.com/g4', title: 'Undo me', status: 'summarised', summary: 'S.', tags: ['go'], capturedAt: '2026-11-30T10:00:00.000Z',
    steps: [suggestedStep([{ tag: 'rust', kind: 'existing' }])],
  }]);
  try {
    await p.goto(`${base}/index.html?q=Undo`);
    await p.waitFor(`document.querySelector('#server-list .item-suggestions')`, { what: 'suggestion chips' });
    const height = await p.evaluate(`document.querySelector('#server-list .item-suggestions button').getBoundingClientRect().height`);
    assert.ok(height >= 44, `chip height ${height}`);
    await clickChip('+ rust', `document.querySelector('#server-list')`);
    await p.waitFor(`document.querySelector('#server-list .undo-toast')?.textContent.startsWith('Added rust')`, { what: 'undo toast' });
    if (process.env.SHOT) { // optional: save a phone-width screenshot as PR proof
      await browser.send('Emulation.setDeviceMetricsOverride', { width: 390, height: 520, deviceScaleFactor: 2, mobile: true }, p.sessionId);
      await p.evaluate(`document.querySelector('#server-list .undo-toast').scrollIntoView({ block: 'center' })`);
      const shot = await browser.send('Page.captureScreenshot', {}, p.sessionId);
      await (await import('node:fs/promises')).writeFile(process.env.SHOT, Buffer.from(shot.data, 'base64'));
    }
    await p.evaluate(`document.querySelector('#server-list .undo-toast button').click()`);
    await until(() => requests('PATCH', '/api/captures/g4')[1], 'undo PATCH');
    assert.deepEqual(requests('PATCH', '/api/captures/g4')[1].body, { tags: ['go'] });
    assert.deepEqual(mock.state.items.get('g4').tags, ['go']);
  } finally {
    mock.state.items.delete('g4');
  }
});

test('list: editing tags after a tapped suggestion keeps the tapped tag', async () => {
  mock.seed([{
    id: 'g3', url: 'https://example.com/g3', title: 'Tap then edit', status: 'summarised', summary: 'S.', capturedAt: '2026-11-30T10:00:00.000Z',
    steps: [suggestedStep([{ tag: 'rust', kind: 'existing' }])],
  }]);
  try {
    await p.goto(`${base}/index.html?q=Tap%20then`);
    await p.waitFor(`document.querySelector('#server-list .item-suggestions')`, { what: 'suggestion chips' });
    await clickChip('+ rust', `document.querySelector('#server-list')`);
    await p.waitFor(`document.querySelector('#server-list .item-tags')`, { what: 'tag applied' });
    await clickButton('Edit');
    await p.waitFor(`document.querySelector('.edit-form')`);
    await p.type('.edit-form .tag-input', 'go');
    await clickButton('Save');
    await until(() => requests('PATCH', '/api/captures/g3')[1], 'second PATCH');
    assert.deepEqual(requests('PATCH', '/api/captures/g3')[1].body, { tags: ['rust', 'go'] });
  } finally {
    mock.state.items.delete('g3');
  }
});

test('list: suggested tags appear when the row updates by itself', async () => {
  mock.seed([{ id: 'g2', url: 'https://example.com/g2', title: 'Live suggest', capturedAt: '2026-11-30T10:00:00.000Z' }]);
  try {
    await p.goto(`${base}/index.html?q=Live%20suggest`);
    await p.waitFor(`document.querySelector('#server-list li')`, { what: 'row' });
    assert.deepEqual(await chipTexts(), []);
    Object.assign(mock.state.items.get('g2'), { status: 'summarised', summary: 'Done.', steps: [suggestedStep([{ tag: 'fresh', kind: 'new' }])] });
    await p.waitFor(`document.querySelector('#server-list .item-suggestions')`, { what: 'chips after the live update', timeout: 10000 });
    assert.deepEqual(await chipTexts(), ['+ fresh (new)']);
  } finally {
    mock.state.items.delete('g2');
  }
});

test('list: a 401 while polling shows the sign-in state', async () => {
  mock.seed([{ id: 'w2', url: 'https://example.com/w2', title: 'Watch auth', capturedAt: '2026-11-30T10:00:00.000Z' }]);
  try {
    await p.goto(`${base}/index.html?q=Watch`);
    await p.waitFor(`${rowText}.includes('Queued…')`, { what: 'queued label' });
    mock.state.auth = false;
    await p.waitFor(`!document.getElementById('welcome').hidden`, { what: 'welcome page' });
  } finally {
    mock.state.auth = true;
    mock.state.items.delete('w2');
  }
});

test('list: a failed row has the danger tone on its status gem', async () => {
  mock.seed([{ id: 'tf1', url: 'https://example.com/tf1', title: 'Tone failed', status: 'failed', capturedAt: '2026-11-30T10:00:00.000Z' }]);
  try {
    await p.goto(`${base}/index.html?q=Tone`);
    await p.waitFor(`document.querySelector('#server-list .gem')`, { what: 'gem' });
    assert.equal(await p.evaluate(`document.querySelector('#server-list .gem[data-status]').className`), 'gem tone-danger');
  } finally {
    mock.state.items.delete('tf1');
  }
});

test('list: Details toggles the step history and sets aria-expanded', async () => {
  mock.state.items.get('s4').steps = [
    { step: 'fetch', handler: 'GenericHttpFetch', version: '1', status: 'done', runId: 'r1', finishedAt: '2026-11-23T10:01:00.000Z' },
    { step: 'extract', handler: 'Readability', version: '1', status: 'failed', runId: 'r1', error: 'boom' },
  ];
  await p.goto(`${base}/index.html?q=Plain`);
  await clickButton('Details');
  await p.waitFor(`document.querySelectorAll('.step-details:not([hidden]) li').length === 2`, { what: 'two steps' });
  const text = await p.evaluate(`document.querySelector('.step-details').textContent`);
  assert.match(text, /fetch: done/);
  assert.match(text, /extract: failed .*error: boom/);
  assert.equal(await p.evaluate(`[...document.querySelectorAll('button')].find((b) => b.textContent === 'Details').getAttribute('aria-expanded')`), 'true');
  await clickButton('Details');
  assert.equal(await p.evaluate(`document.querySelector('.step-details').hidden`), true);
});

test('list: needs-extractor, blocked-auth and blocked-quota show a badge and an explanation; the blocked-quota filter works', async () => {
  const at = '2026-11-25T10:00:00.000Z';
  mock.seed([
    { id: 'st1', url: 'https://example.com/st1', title: 'Status needs', status: 'needs-extractor', capturedAt: at },
    { id: 'st2', url: 'https://example.com/st2', title: 'Status auth', status: 'blocked-auth', capturedAt: at },
    { id: 'st3', url: 'https://example.com/st3', title: 'Status quota', status: 'blocked-quota', capturedAt: at },
  ]);
  try {
    await p.goto(`${base}/index.html?q=Status`);
    await p.waitFor(`document.querySelectorAll('#server-list li').length === 3`, { what: 'three items' });
    const rows = await p.evaluate(`[...document.querySelectorAll('#server-list li')].map((li) => li.textContent)`);
    for (const [status, help] of [['needs-extractor', /cannot be read.*extractor/], ['blocked-auth', /cannot log in.*Renew the token/], ['blocked-quota', /usage limit.*No action needed/]]) {
      const row = rows.find((t) => t.includes(status));
      assert.ok(row, `a row shows the ${status} badge`);
      assert.match(row, help);
    }
    await p.evaluate(`(() => { const s = document.querySelector('input[name=status][value=blocked]'); s.checked = true; s.dispatchEvent(new Event('change', { bubbles: true })); })()`);
    await until(() => requests('GET', '/api/captures').some((r) => r.query === '?status=blocked-auth&status=blocked-quota&q=Status'), 'GET with both blocked statuses');
    await p.waitFor(`document.querySelectorAll('#server-list li').length === 2`, { what: 'two items' });
    assert.deepEqual((await serverTitles()).sort(), ['Status auth', 'Status quota']);
  } finally {
    for (const id of ['st1', 'st2', 'st3']) mock.state.items.delete(id);
  }
});

test('list: the heading is displayTitle, else title, else url', async () => {
  mock.seed([
    { id: 'dt1', url: 'https://www.instagram.com/reel/dt1/', title: "Comment JARVIS and I'll send you the setup", displayTitle: 'Build a personal JARVIS assistant with Claude Code', sourceType: 'instagram', status: 'summarised', capturedAt: '2026-11-25T10:00:00.000Z' },
    { id: 'dt2', url: 'https://example.com/dt2', title: 'Shared dt', displayTitle: null, sourceType: 'web', status: 'summarised', capturedAt: '2026-11-25T09:00:00.000Z' },
    { id: 'dt3', url: 'example.com/dt3', title: null, sourceType: 'web', status: 'summarised', capturedAt: '2026-11-25T08:00:00.000Z' },
  ]);
  try {
    await p.goto(`${base}/index.html`);
    await p.waitFor(`[...document.querySelectorAll('#server-list h3')].some((h) => h.textContent === 'Build a personal JARVIS assistant with Claude Code')`, { what: 'displayTitle heading' });
    const heads = await p.evaluate(`[...document.querySelectorAll('#server-list h3')].map((h) => h.textContent)`);
    assert.deepEqual(heads.filter((h) => ['Build a personal JARVIS assistant with Claude Code', 'Shared dt', 'example.com/dt3'].includes(h)), ['Build a personal JARVIS assistant with Claude Code', 'Shared dt', 'example.com/dt3']);
    if (process.env.SHOT) { // optional: save a screenshot as PR proof
      await browser.send('Emulation.setDeviceMetricsOverride', { width: 780, height: 480, deviceScaleFactor: 1, mobile: false }, p.sessionId);
      const shot = await browser.send('Page.captureScreenshot', {}, p.sessionId);
      await (await import('node:fs/promises')).writeFile(process.env.SHOT, Buffer.from(shot.data, 'base64'));
    }
  } finally {
    for (const id of ['dt1', 'dt2', 'dt3']) mock.state.items.delete(id);
  }
});

test('list: a confirmed link is shown as a link and a guess is labeled as a guess (D59)', async () => {
  mock.seed([{
    id: 'ln1', url: 'https://www.instagram.com/reel/Df75QIqDYcg/', title: 'Linked reel', sourceType: 'instagram', status: 'summarised', capturedAt: '2026-11-25T10:00:00.000Z',
    summary: 'The shadcn Improve agent skill.',
    links: [
      { url: 'https://github.com/shadcn-ui/ui', status: 'confirmed', title: 'shadcn-ui/ui' },
      { url: 'https://github.com/shadcn/skills', status: 'guess', title: 'shadcn/skills' },
    ],
  }]);
  try {
    await p.goto(`${base}/index.html?q=Linked`);
    await p.waitFor(`document.querySelectorAll('#server-list .links li').length === 2`, { what: 'two links' });
    const rows = await p.evaluate(`[...document.querySelectorAll('#server-list .links li')].map((li) => [li.textContent, li.querySelector('a').href])`);
    assert.deepEqual(rows, [['Link: shadcn-ui/ui', 'https://github.com/shadcn-ui/ui'], ['Possible link (a guess): shadcn/skills', 'https://github.com/shadcn/skills']]);
    if (process.env.SHOT) { // optional: save a screenshot as PR proof
      await browser.send('Emulation.setDeviceMetricsOverride', { width: 780, height: 620, deviceScaleFactor: 1, mobile: false }, p.sessionId);
      await p.evaluate('window.scrollTo(0, 280)');
      const shot = await browser.send('Page.captureScreenshot', {}, p.sessionId);
      await (await import('node:fs/promises')).writeFile(process.env.SHOT, Buffer.from(shot.data, 'base64'));
    }
  } finally {
    mock.state.items.delete('ln1');
  }
});

test('list: an edit while offline says so and keeps the input', async () => {
  await p.goto(`${base}/index.html?q=Another`);
  await clickButton('Edit');
  mock.state.offline = true;
  await p.type('.edit-form textarea', 'typed offline');
  await clickButton('Save');
  await p.waitFor(`document.querySelector('#server-list [role=status]').textContent.includes('offline')`, { what: 'offline message' });
  assert.equal(await p.evaluate(`document.querySelector('.edit-form textarea').value`), 'typed offline');
  mock.state.offline = false;
});

// BUG-1: the service worker promotes a pending-note after 10 minutes. The test makes the share 11 minutes old and asks
// for a sync, like the next app start or Background Sync would.
const idbValue = (store, key) => `new Promise((resolve, reject) => {
  const r = indexedDB.open('squirrel');
  r.onerror = () => reject(r.error);
  r.onsuccess = () => {
    const req = r.result.transaction(${js(store)}).objectStore(${js(store)}).get(${js(key)});
    req.onsuccess = () => { r.result.close(); resolve(req.result ?? null); };
    req.onerror = () => reject(req.error);
  };
})`;

async function backdateAndSync(id) {
  await p.evaluate(`new Promise((resolve, reject) => {
    const r = indexedDB.open('squirrel');
    r.onsuccess = () => {
      const tx = r.result.transaction('captures', 'readwrite');
      const s = tx.objectStore('captures');
      s.get(${js(id)}).onsuccess = (e) => s.put({ ...e.target.result, capturedAt: new Date(Date.now() - 11 * 60000).toISOString() });
      tx.oncomplete = () => { r.result.close(); resolve(true); };
      tx.onerror = () => reject(tx.error);
    };
  })`);
  await p.evaluate(`navigator.serviceWorker.ready.then((r) => r.active.postMessage({ type: 'sync' }))`);
}

async function promoteAndSync(id) {
  await backdateAndSync(id);
  const post = await until(() => requests('POST', '/api/captures').find((r) => r.body.id === id), 'POST of the promoted share');
  await p.waitFor(`${idbValue('captures', id)}.then((r) => r === null)`, { what: 'synced record leaves the device' });
  return post;
}

async function shareAndType(title, note) {
  await share({ title, text: `https://${title.replaceAll(' ', '-').toLowerCase()}.example/a`, url: '' });
  const id = await p.evaluate(`new URLSearchParams(location.search).get('id')`);
  await p.type('#note', note);
  await p.type('.tag-input', 'later');
  await p.press('Enter');
  await p.waitFor(`${idbValue('kv', `draft:note:${id}`)}.then((d) => d?.note === ${js(note)} && d.tags.includes('later'))`, { what: 'draft saved' });
  return id;
}

async function replaceNote(text) {
  await p.evaluate(`document.getElementById('note').select()`);
  await browser.send('Input.insertText', { text }, p.sessionId);
}

test('BUG-1: the promotion posts the draft; a note typed after it is sent as PATCH', async () => {
  const id = await shareAndType('Slow note', 'first words');
  const post = await promoteAndSync(id);
  assert.equal(post.body.note, 'first words', 'the promotion takes the draft note');
  assert.deepEqual(post.body.tags, ['later']);

  await replaceNote('final note');
  await stubClose();
  await p.evaluate(`document.getElementById('save').click()`);
  const patch = await until(() => requests('PATCH', `/api/captures/${id}`)[0], 'PATCH');
  assert.deepEqual(patch.body, { note: 'final note', tags: ['later'] });
  await p.waitFor(`window.__log.includes('close')`, { what: 'window.close()' });
  assert.equal(await p.evaluate(`document.getElementById('status').textContent`), 'Saved and synced.');
  assert.equal(mock.state.items.get(id).note, 'final note');
  assert.equal(await p.evaluate(idbValue('kv', `draft:note:${id}`)), null, 'draft cleared after the PATCH');
});

test('BUG-1: offline, the save of a synced share keeps the draft and says so; online it sends PATCH', async () => {
  const id = await shareAndType('Offline later', 'kept');
  await promoteAndSync(id);
  await replaceNote('typed after the sync');
  mock.state.offline = true;
  await p.evaluate(`document.getElementById('save').click()`);
  await p.waitFor(`document.getElementById('status').textContent.includes('offline')`, { what: 'offline message' });
  assert.equal(await p.evaluate(`document.getElementById('share').hidden`), false, 'the form stays');
  assert.equal((await p.evaluate(idbValue('kv', `draft:note:${id}`)))?.note, 'typed after the sync', 'the draft stays');
  assert.equal(requests('PATCH', `/api/captures/${id}`).length, 0);

  mock.state.offline = false;
  await stubClose();
  await p.evaluate(`document.getElementById('save').click()`);
  const patch = await until(() => requests('PATCH', `/api/captures/${id}`)[0], 'PATCH when online');
  assert.deepEqual(patch.body, { note: 'typed after the sync', tags: ['later'] });
  await p.waitFor(`document.getElementById('status').textContent === 'Saved and synced.'`, { what: 'saved' });
});

test('the share synced while the page was open: Save applies the changed queue switch with its route', async () => {
  const clickSwitch = () => p.evaluate(`document.getElementById('queue').click()`);
  const save = async () => {
    await stubClose();
    await p.evaluate(`document.getElementById('save').click()`);
    await p.waitFor(`window.__log.includes('close')`, { what: 'window.close()' });
  };

  const off = await shareAndType('Synced then off', 'n');
  assert.notEqual((await promoteAndSync(off)).body.queue, false);
  await clickSwitch();
  await save();
  assert.equal(requests('POST', `/api/captures/${off}/done`).length, 1);
  assert.equal(requests('POST', `/api/captures/${off}/queue`).length, 0);

  const on = await shareAndType('Synced then on', 'n');
  await clickSwitch();
  await p.waitFor(`${idbValue('captures', on)}.then((r) => r.queue === false)`, { what: 'switch off on the record' });
  assert.equal((await promoteAndSync(on)).body.queue, false);
  await clickSwitch();
  await save();
  assert.equal(requests('POST', `/api/captures/${on}/queue`).length, 1);
});

test('CQ-1: a note saved while the sync POST is slow reaches the server and shows on the item', async () => {
  const id = await shareAndType('Slow post', 'first words');
  mock.state.postDelay = 2000;
  const before = requests('POST', '/api/captures').length;
  await backdateAndSync(id);
  await until(() => requests('POST', '/api/captures').length > before, 'POST started');
  await replaceNote('saved during the POST');
  await stubClose();
  await p.evaluate(`document.getElementById('save').click()`);
  const patch = await until(() => requests('PATCH', `/api/captures/${id}`)[0], 'PATCH');
  mock.state.postDelay = 0;
  assert.deepEqual(patch.body, { note: 'saved during the POST', tags: ['later'] });
  await p.waitFor(`${idbValue('captures', id)}.then((r) => r === null)`, { what: 'record removed after the PATCH' });
  assert.equal(mock.state.items.get(id).note, 'saved during the POST');
  await p.goto(`${base}/index.html?q=during`);
  await p.waitFor(`document.getElementById('server-list').textContent.includes('saved during the POST')`, { what: 'note on the item' });
  if (process.env.SHOT2) {
    await browser.send('Emulation.setDeviceMetricsOverride', { width: 390, height: 900, deviceScaleFactor: 2, mobile: true }, p.sessionId);
    const shot = await browser.send('Page.captureScreenshot', {}, p.sessionId);
    await (await import('node:fs/promises')).writeFile(process.env.SHOT2, Buffer.from(shot.data, 'base64'));
  }
});

// S1: another site can POST a form to /share-target. Without a trusted input on the note page the record never syncs.
test('S1: a cross-site form POST to /share-target stays on the device and is never posted', async () => {
  await p.goto(`${base}/index.html`); // installs the worker on the app origin
  await p.waitFor(`navigator.serviceWorker.ready.then(() => true)`, { what: 'service worker' });
  const before = requests('POST', '/api/captures').length;
  await p.goto(base.replace('127.0.0.1', 'localhost') + '/__mock/blank'); // another origin
  await p.evaluate(`(() => {
    const f = document.createElement('form');
    f.method = 'POST'; f.action = ${js(base + '/share-target')}; f.enctype = 'multipart/form-data';
    for (const [name, value] of Object.entries({ title: 'Planted', text: 'https://planted.example/a', url: '' })) {
      const input = document.createElement('input'); input.name = name; input.value = value; f.append(input);
    }
    document.body.append(f);
    f.submit();
  })()`);
  await p.waitFor(`location.origin === ${js(base)} && location.pathname === '/note.html'`, { what: 'note page after the planted POST' });
  const id = await p.evaluate(`new URLSearchParams(location.search).get('id')`);
  await p.waitFor(`document.getElementById('share').hidden === false`, { what: 'note page shown' });
  await backdateAndSync(id);
  await sleep(1000);
  assert.equal(requests('POST', '/api/captures').length, before, 'no POST /api/captures');
  assert.equal((await p.evaluate(idbValue('captures', id))).state, 'pending-note');

  await p.goto(`${base}/index.html`);
  await p.waitFor(`document.getElementById('local-list').textContent.includes('never opened')`, { what: 'unseen share on the list' });
  if (process.env.SHOT) { // optional: save a phone-width screenshot as PR proof
    await browser.send('Emulation.setDeviceMetricsOverride', { width: 390, height: 820, deviceScaleFactor: 2, mobile: true }, p.sessionId);
    const shot = await browser.send('Page.captureScreenshot', {}, p.sessionId);
    await (await import('node:fs/promises')).writeFile(process.env.SHOT, Buffer.from(shot.data, 'base64'));
  }
  await clickButton('Discard');
  await p.waitFor(`${idbValue('captures', id)}.then((r) => r === null)`, { what: 'discarded' });
  assert.equal(requests('POST', '/api/captures').length, before);
});

// SEC-12-06: a tap or a key anywhere but the note field proves nothing about the planted share.
test('S1: trusted taps and keys outside the note field do not mark a planted share as seen', async () => {
  await p.goto(`${base}/index.html`);
  await p.waitFor(`navigator.serviceWorker.ready.then(() => true)`, { what: 'service worker' });
  const before = requests('POST', '/api/captures').length;
  await p.goto(base.replace('127.0.0.1', 'localhost') + '/__mock/blank');
  await p.evaluate(`(() => {
    const f = document.createElement('form');
    f.method = 'POST'; f.action = ${js(base + '/share-target')}; f.enctype = 'multipart/form-data';
    for (const [name, value] of Object.entries({ title: 'Planted tap', text: 'https://planted-tap.example/a', url: '' })) {
      const input = document.createElement('input'); input.name = name; input.value = value; f.append(input);
    }
    document.body.append(f);
    f.submit();
  })()`);
  await p.waitFor(`location.origin === ${js(base)} && location.pathname === '/note.html'`, { what: 'note page after the planted POST' });
  const id = await p.evaluate(`new URLSearchParams(location.search).get('id')`);
  await p.waitFor(`document.getElementById('share').hidden === false`, { what: 'note page shown' });
  await p.evaluate(`document.activeElement?.blur()`);
  for (const type of ['mousePressed', 'mouseReleased']) {
    await browser.send('Input.dispatchMouseEvent', { type, x: 5, y: 5, button: 'left', clickCount: 1 }, p.sessionId);
  }
  await p.press('a');
  await sleep(500);
  if (process.env.SHOT_NOTE) { // optional: phone-width screenshots, light and dark, as PR proof
    for (const scheme of ['light', 'dark']) {
      await browser.send('Emulation.setEmulatedMedia', { features: [{ name: 'prefers-color-scheme', value: scheme }] }, p.sessionId);
      await browser.send('Emulation.setDeviceMetricsOverride', { width: 390, height: 820, deviceScaleFactor: 2, mobile: true }, p.sessionId);
      const shot = await browser.send('Page.captureScreenshot', {}, p.sessionId);
      await (await import('node:fs/promises')).writeFile(`${process.env.SHOT_NOTE}-${scheme}.png`, Buffer.from(shot.data, 'base64'));
    }
  }
  assert.notEqual((await p.evaluate(idbValue('captures', id))).seen, true, 'seen stays false');
  await backdateAndSync(id);
  await sleep(1000);
  assert.equal(requests('POST', '/api/captures').length, before, 'no POST /api/captures');
  assert.equal((await p.evaluate(idbValue('captures', id))).state, 'pending-note');
});

test('S1: Save on an unseen share posts it', async () => {
  await share({ title: 'Saved unseen', text: 'https://saved-unseen.example/a', url: '' });
  const id = await p.evaluate(`new URLSearchParams(location.search).get('id')`);
  await p.goto(`${base}/index.html`);
  await clickButton('Save');
  await until(() => requests('POST', '/api/captures').find((r) => r.body.id === id), 'POST after Save');
});

test('S1: a real share with one user input on the note page syncs after the wait', async () => {
  await share({ title: 'Seen share', text: 'https://seen-share.example/a', url: '' });
  const id = await p.evaluate(`new URLSearchParams(location.search).get('id')`);
  await p.type('#note', 'x'); // trusted key events
  await p.waitFor(`${idbValue('captures', id)}.then((r) => r?.seen === true)`, { what: 'seen flag' });
  await promoteAndSync(id);
});

test('welcome page: signed out shows one GitHub button; the login returns to the list; the 403 state has Log out', async () => {
  Object.assign(mock.state, { requireCookie: true });
  const text = (sel) => p.evaluate(`document.querySelector(${js(sel)})?.textContent ?? null`);
  try {
    await p.goto(`${base}/index.html?q=rust`);
    await p.waitFor(`!document.getElementById('welcome').hidden`, { what: 'welcome page' });
    assert.deepEqual(await p.evaluate(`[...document.querySelectorAll('#welcome a.oauth')].map((a) => [a.textContent, a.getAttribute('href')])`),
      [['Sign in with GitHub', '/.auth/login/github?post_login_redirect_uri=%2Findex.html%3Fq%3Drust']]);
    assert.match(await p.evaluate(`getComputedStyle(document.querySelector('#welcome .pic'), '::before').backgroundImage`), /hero-day\.webp/);
    await pageShots('welcome');
    assert.equal(await text('#welcome .voice'), "Share a link. I'll bury it, and dig it up when you need it.");
    assert.equal(await p.evaluate(`document.getElementById('filters').hidden`), true);
    assert.equal(await p.evaluate(`document.body.innerHTML.includes('/.auth/login/aad')`), false);

    await p.evaluate(`document.querySelector('#welcome a.oauth').click()`); // the host sets the cookie and redirects back
    await p.waitFor(`location.pathname === '/index.html' && location.search === '?q=rust' && document.getElementById('welcome').hidden`, { what: 'back on the list' });
    await until(() => requests('GET', '/api/captures').some((r) => r.query.includes('q=rust')), 'GET list after the login');

    mock.state.forbidden = true;
    await p.goto(`${base}/index.html`);
    await p.waitFor(`!document.getElementById('banner').hidden`, { what: '403 banner' });
    assert.match(await text('#banner'), /tester.*no access.*sign in with an allowed account/);
    assert.equal(await p.evaluate(`document.querySelectorAll('#banner form.logout button').length`), 1);
    assert.equal(await p.evaluate(`document.getElementById('welcome').hidden`), true);
  } finally {
    Object.assign(mock.state, { requireCookie: false, forbidden: false });
  }
});

test('a share made while signed out still goes to the outbox; the note page banner has the sign-in button', async () => {
  mock.state.auth = false;
  try {
    await p.goto(`${base}/index.html`);
    await share({ title: 'Signed out share', text: 'https://signed-out.example/a' });
    await stubClose();
    await p.evaluate(`document.getElementById('save-plain').click()`);
    await p.waitFor(`document.querySelector('#banner a.oauth-github') !== null`, { what: 'sign-in button in the banner' });
    assert.match(await p.evaluate(`document.getElementById('banner').textContent`), /Your shares stay on this device until then/);
    assert.equal(await p.evaluate(`document.getElementById('status').textContent`), 'Saved on this device.');
  } finally {
    mock.state.auth = true;
  }
});

test('list: the Fraunces wordmark font loads from the host (font-src self)', async () => {
  await p.goto(`${base}/index.html`);
  await p.waitFor(`document.getElementById('server-status').textContent !== 'Loading...'`, { what: 'list rendered' });
  assert.equal(await p.evaluate(`document.fonts.load('600 16px Fraunces').then((f) => f.length)`), 1);
  assert.equal(await p.evaluate(`document.fonts.check('600 16px Fraunces')`), true);
});

const shotRows = async (name, height = 360) => { // optional: SHOT=<prefix> saves light and dark screenshots at 390px and 1280px as PR proof
  if (!process.env.SHOT) return;
  for (const width of [390, 1280]) {
    await browser.send('Emulation.setDeviceMetricsOverride', { width, height, deviceScaleFactor: 2, mobile: width < 600 }, p.sessionId);
    await p.evaluate(`document.querySelector('#server-list').scrollIntoView()`);
    await new Promise((r) => setTimeout(r, 700));
    for (const scheme of ['light', 'dark']) {
      await browser.send('Emulation.setEmulatedMedia', { features: [{ name: 'prefers-color-scheme', value: scheme }] }, p.sessionId);
      const data = await browser.send('Page.captureScreenshot', {}, p.sessionId);
      await (await import('node:fs/promises')).writeFile(`${process.env.SHOT}-${name}-${width}-${scheme}.png`, Buffer.from(data.data, 'base64'));
    }
  }
  await browser.send('Emulation.setEmulatedMedia', { features: [{ name: 'prefers-color-scheme', value: 'light' }] }, p.sessionId);
};

test('list: a failed row shows the Stuck squirrel and a loaded settled row shows no art (#214)', async () => {
  mock.seed([
    { id: 'f1', url: 'https://example.com/f1', title: 'Stuck one', capturedAt: '2026-11-30T10:00:00.000Z', status: 'failed', problem: { step: 'fetch', message: 'the page answered 403' } },
    { id: 'f2', url: 'https://example.com/f2', title: 'Stuck one done', capturedAt: '2026-11-30T09:00:00.000Z', status: 'summarised' },
  ]);
  try {
    await p.goto(`${base}/index.html?q=Stuck`);
    await p.waitFor(`document.querySelectorAll('#server-list li').length === 2`, { what: 'rows' });
    assert.equal(await p.evaluate(`document.querySelectorAll('#server-list picture.squirrel-stuck').length`), 1, 'the problem row has its squirrel');
    assert.equal(await p.evaluate(`document.querySelectorAll('#server-list picture.squirrel').length`), 1);
    await p.waitFor(`document.querySelector('#server-list picture.squirrel-stuck img').naturalWidth > 0`, { what: 'picture loaded' });
    assert.equal(await p.evaluate(`(() => { const e = document.body.appendChild(Object.assign(document.createElement('p'), { className: 'error' })); const warn = getComputedStyle(e).color; e.remove(); return getComputedStyle(document.querySelector('#server-list .run-art .status-help')).color === warn; })()`), true, 'the problem line uses the warn colour');
    assert.equal(await p.evaluate(`document.querySelector('#server-list .run-art .run-col button').textContent`), 'Retry');
    assert.equal(await p.evaluate(`document.querySelector('#server-list a.url').textContent`), 'example.com/f1', 'the URL shows without the scheme');
    await shotRows('failed');
  } finally {
    mock.state.items.delete('f1');
    mock.state.items.delete('f2');
  }
});

test('list: with reduced motion the page requests only the stills (#697)', async () => {
  mock.seed([{ id: 'm1', url: 'https://example.com/m1', title: 'Motionless queued', capturedAt: '2026-11-30T10:00:00.000Z', status: 'captured' }, { id: 'm2', url: 'https://example.com/m2', title: 'Motionless failed', capturedAt: '2026-11-30T09:00:00.000Z', status: 'failed' }]);
  const page = await browser.newPage();
  const art = [];
  browser.onEvent((msg) => {
    if (msg.sessionId === page.sessionId && msg.method === 'Network.requestWillBeSent' && msg.params.request.url.includes('/art/')) art.push(new URL(msg.params.request.url).pathname);
  });
  try {
    await browser.send('Network.enable', {}, page.sessionId);
    await browser.send('Emulation.setEmulatedMedia', { features: [{ name: 'prefers-reduced-motion', value: 'reduce' }] }, page.sessionId);
    await page.goto(`${base}/index.html?q=Motionless`);
    await page.waitFor(`document.querySelectorAll('#server-list picture.squirrel img').length === 2 && [...document.querySelectorAll('#server-list picture.squirrel img')].every((i) => i.complete && i.naturalWidth > 0)`, { what: 'both pictures' });
    // dapple.webp is the page background (D139), wood and paper are materials (D140) and pan-day is the scene (D142): one frame each, not a squirrel.
    assert.deepEqual([...new Set(art)].filter((path) => !/\/art\/1\/(dapple|wood|paper|pan-day)\.webp$/.test(path)).sort(), ['/art/1/holding-still.webp', '/art/1/stuck-still.webp']);
  } finally {
    await page.close();
    mock.state.items.delete('m1');
    mock.state.items.delete('m2');
  }
});

test('list: a queued row holds the nut with a waiting bar; reduced motion stops the animations (#214)', async () => {
  mock.seed([{ id: 'q1', url: 'https://example.com/q1', title: 'Queued one', capturedAt: '2026-11-30T10:00:00.000Z', status: 'captured' }, { id: 'q2', url: 'https://example.com/q2', title: 'Queued two', capturedAt: '2026-11-30T09:00:00.000Z', status: 'processing', progress: { step: 'extract', index: 2, total: 4 } }]);
  try {
    await p.goto(`${base}/index.html?q=Queued`);
    await p.waitFor(`document.querySelector('#server-list picture.squirrel-holding') && document.querySelector('#server-list .step-bar.waiting') && document.querySelector('#server-list picture.squirrel-burying')`, { what: 'queued row' });
    assert.equal(await p.evaluate(`document.querySelectorAll('#server-list .run-progress[data-state="holding"] .step-bar.waiting .seg:not(.done):not(.now)').length`), 4);
    assert.equal(await p.evaluate(`document.querySelector('#server-list .run-progress[data-state="holding"] .voice').textContent`), 'Queued… got it.');
    assert.equal(await p.evaluate(`document.querySelector('#server-list .run-progress[data-state="holding"] .step-label').hidden`), true);
    await shotRows('captured');
    const name = (sel, pseudo = '') => p.evaluate(`getComputedStyle(document.querySelector('${sel}'), '${pseudo}').animationName`);
    assert.notEqual(await name('#server-list .step-bar'), 'none');
    assert.equal(await name('#server-list .seg.now', '::before'), 'brew');
    await browser.send('Emulation.setEmulatedMedia', { features: [{ name: 'prefers-reduced-motion', value: 'reduce' }] }, p.sessionId);
    assert.equal(await name('#server-list .step-bar'), 'none');
    assert.equal(await name('#server-list .seg.now', '::before'), 'none');
    await p.waitFor(`[...document.querySelectorAll('#server-list picture.squirrel img')].every((i) => i.currentSrc.endsWith('-still.webp'))`, { what: 'stills' });
    await browser.send('Emulation.setEmulatedMedia', { features: [{ name: 'prefers-reduced-motion', value: 'no-preference' }] }, p.sessionId);
  } finally {
    mock.state.items.delete('q1');
    mock.state.items.delete('q2');
  }
});

const visible = (text) => p.evaluate(`[...document.querySelectorAll('#server-list button')].some((b) => b.textContent === ${js(text)} && b.checkVisibility())`);

test('list: the row actions live in an overflow menu; Escape closes it and one row opens at a time (#228)', async () => {
  mock.seed([
    { id: 'm1', url: 'https://example.com/m1', title: 'Menu one', capturedAt: '2026-11-30T10:00:00.000Z', status: 'summarised' },
    { id: 'm2', url: 'https://example.com/m2', title: 'Menu two', capturedAt: '2026-11-30T09:00:00.000Z', status: 'summarised' },
  ]);
  try {
    await p.goto(`${base}/index.html?q=Menu`);
    await p.waitFor(`document.querySelectorAll('#server-list li').length === 2`, { what: 'rows' });
    for (const name of ['Edit', 'Details', 'Reprocess', 'Archive', 'Delete']) assert.equal(await visible(name), false, `${name} hidden`);
    assert.equal(await p.evaluate(`document.querySelector('.row-menu summary').getAttribute('aria-label')`), 'Actions for Menu one');
    const rows = `document.querySelectorAll('#server-list li')`;
    await p.evaluate(`${rows}[0].querySelector('summary').click()`);
    for (const name of ['Edit', 'Details', 'Reprocess', 'Archive', 'Delete']) assert.equal(await visible(name), true, `${name} visible`);
    await p.evaluate(`${rows}[1].querySelector('summary').click()`);
    await p.waitFor(`!${rows}[0].querySelector('.row-menu').open && ${rows}[1].querySelector('.row-menu').open`, { what: 'the first menu closes' });
    await browser.send('Input.dispatchKeyEvent', { type: 'keyDown', key: 'Escape', code: 'Escape', windowsVirtualKeyCode: 27 }, p.sessionId);
    await p.waitFor(`!document.querySelector('.row-menu[open]')`, { what: 'Escape closes the menu' });
    assert.equal(await p.evaluate(`document.activeElement.matches('.row-menu summary')`), true);
  } finally {
    mock.state.items.delete('m1');
    mock.state.items.delete('m2');
  }
});

test('list: the menu button is reachable with Tab and opens with Enter (#228)', async () => {
  mock.seed([{ id: 'k1', url: 'https://example.com/k1', title: 'Key one', capturedAt: '2026-11-30T10:00:00.000Z', status: 'summarised' }]);
  try {
    await p.goto(`${base}/index.html?q=Key`);
    await p.waitFor(`document.querySelector('.row-menu summary')`, { what: 'menu' });
    await p.evaluate(`document.querySelector('.row-menu summary').focus()`);
    assert.equal(await p.evaluate(`document.activeElement.getAttribute('aria-label')`), 'Actions for Key one');
    await browser.send('Input.dispatchKeyEvent', { type: 'keyDown', key: 'Enter', code: 'Enter', windowsVirtualKeyCode: 13, text: '\r' }, p.sessionId);
    await browser.send('Input.dispatchKeyEvent', { type: 'keyUp', key: 'Enter', code: 'Enter', windowsVirtualKeyCode: 13 }, p.sessionId);
    await p.waitFor(`document.querySelector('.row-menu').open`, { what: 'Enter opens the menu' });
    assert.equal(await visible('Delete'), true);
    assert.ok(await p.evaluate(`document.querySelector('.row-menu summary').getBoundingClientRect().height >= 44`), '44 px target');
  } finally {
    mock.state.items.delete('k1');
  }
});

test('list: each Tab stop can be seen, and Enter in the search field still searches (#778)', async () => {
  const key = async (name, code, extra = {}) => {
    for (const type of ['keyDown', 'keyUp']) await browser.send('Input.dispatchKeyEvent', { type, key: name, code: name, windowsVirtualKeyCode: code, ...(type === 'keyDown' ? extra : {}) }, p.sessionId);
  };
  await p.goto(`${base}/index.html`);
  await p.waitFor(`document.querySelectorAll('#server-list li').length > 0`, { what: 'rows' });
  const stops = [];
  const unseen = [];
  for (let i = 0; i < 300; i++) {
    await key('Tab', 9);
    const stop = await p.evaluate(`(() => {
      const e = document.activeElement;
      if (!e || e === document.body || e.dataset.tabbed) return null;
      e.dataset.tabbed = '1';
      const r = e.getBoundingClientRect();
      return { name: e.outerHTML.slice(0, 120), seen: e.checkVisibility({ opacityProperty: true, visibilityProperty: true }) && r.width > 1 && r.height > 1 && !e.closest('.visually-hidden') };
    })()`);
    if (!stop) break;
    stops.push(stop.name);
    if (!stop.seen) unseen.push(stop.name);
  }
  assert.ok(stops.some((s) => s.includes('name="q"')) && stops.some((s) => s.includes('filter-')), `the walk passed the search row: ${stops}`);
  assert.deepEqual(unseen, []);

  await p.evaluate(`(() => { const q = document.querySelector('#filters input[name=q]'); q.value = 'needle'; q.focus(); })()`);
  await key('Enter', 13, { text: '\r' });
  await listLoaded('?q=needle');
});

test('list: a failed row shows Retry in the art column; it posts fetch and the row holds the nut (#228)', async () => {
  mock.seed([{ id: 'r1', url: 'https://example.com/r1', title: 'Retry one', capturedAt: '2026-11-30T10:00:00.000Z', status: 'failed' }]);
  try {
    await p.goto(`${base}/index.html?q=Retry`);
    await p.waitFor(`document.querySelector('#server-list .run-art .run-col button')`, { what: 'Retry' });
    assert.equal(await p.evaluate(`document.querySelector('#server-list .run-art .run-col button').textContent`), 'Retry');
    await p.evaluate(`document.querySelector('#server-list .run-art .run-col button').click()`);
    const post = await until(() => requests('POST', '/api/captures/r1/reprocess')[0], 'POST reprocess');
    assert.deepEqual(post.body, { fromStep: 'fetch' });
    await p.waitFor(`document.querySelector('#server-list picture.squirrel-holding, #server-list picture.squirrel-burying')`, { what: 'running squirrel' });
    await shotRows('retry');
  } finally {
    mock.state.items.delete('r1');
  }
});

test('list: an untitled failed row shows its short link once, without a scheme', async () => {
  mock.seed([{ id: 'u1', url: 'https://example.com/members/article', sourceType: 'web', capturedAt: '2026-11-30T10:00:00.000Z', status: 'failed' }]);
  try {
    await p.goto(`${base}/index.html?q=`);
    await p.waitFor(`document.querySelector('#server-list li[data-id=u1] h3 a')`, { what: 'row' });
    assert.equal(await p.evaluate(`document.querySelector('#server-list li[data-id=u1]').textContent.split('example.com/members/article').length - 1`), 1);
    assert.equal(await p.evaluate(`document.querySelector('#server-list li[data-id=u1] h3 a').href`), 'https://example.com/members/article');
    assert.ok(!(await p.evaluate(`document.querySelector('#server-list li[data-id=u1]').textContent`)).includes('https://'));
    // 390px: the link breaks at / not inside a word
    await browser.send('Emulation.setDeviceMetricsOverride', { width: 390, height: 700, deviceScaleFactor: 1, mobile: true }, p.sessionId);
    assert.equal(await p.evaluate(`(() => { const a = document.querySelector('#server-list li[data-id=u1] h3 a'); return a.scrollWidth <= a.parentElement.clientWidth; })()`), true);
    if (process.env.SHOT) for (const width of [390, 1280]) { // optional: SHOT=<prefix> saves light and dark screenshots as PR proof
      await browser.send('Emulation.setDeviceMetricsOverride', { width, height: 420, deviceScaleFactor: 2, mobile: width < 600 }, p.sessionId);
      await p.evaluate(width < 600 ? `document.querySelector('#server-list').scrollIntoView()` : `scrollTo(0, 0)`);
      await new Promise((r) => setTimeout(r, 700));
      for (const scheme of ['light', 'dark']) {
        await browser.send('Emulation.setEmulatedMedia', { features: [{ name: 'prefers-color-scheme', value: scheme }] }, p.sessionId);
        const data = await browser.send('Page.captureScreenshot', {}, p.sessionId);
        await (await import('node:fs/promises')).writeFile(`${process.env.SHOT}-untitled-${width}-${scheme}.png`, Buffer.from(data.data, 'base64'));
      }
      await browser.send('Emulation.setEmulatedMedia', { features: [{ name: 'prefers-color-scheme', value: 'light' }] }, p.sessionId);
    }
  } finally {
    mock.state.items.delete('u1');
  }
});

test('list: phone-width proof shots of the compact rows and the open menu (#228, SHOT only)', async (t) => {
  if (!process.env.SHOT) return t.skip('SHOT not set');
  mock.seed([
    { id: 'p1', url: 'https://www.instagram.com/reel/abc123/', title: 'Building a personal agent setup with Claude Code', sourceType: 'instagram', capturedAt: '2026-11-30T10:00:00.000Z', status: 'processing', progress: { step: 'extract', index: 2, total: 4 } },
    { id: 'p2', url: 'https://arxiv.org/abs/1706.03762', title: 'Attention Is All You Need', sourceType: 'arxiv', capturedAt: '2026-11-30T09:00:00.000Z', status: 'summarised', summary: 'Introduces the Transformer, a network built only on attention.', tags: ['ml', 'papers'] },
    { id: 'p3', url: 'https://example.com/members/article', title: 'example.com/members/article', sourceType: 'web', capturedAt: '2026-11-30T08:00:00.000Z', status: 'failed' },
  ]);
  try {
    await p.goto(`${base}/index.html?q=`);
    await p.waitFor(`document.querySelectorAll('#server-list li').length >= 3`, { what: 'rows' });
    await shotRows('list', 760);
    await p.evaluate(`document.querySelectorAll('#server-list .row-menu summary')[1].click()`);
    await shotRows('menu', 760);
  } finally {
    for (const id of ['p1', 'p2', 'p3']) mock.state.items.delete(id);
  }
});

test('list: the filters sit behind a Filters button; the list starts under the search row (#229)', async () => {
  mock.seed([{ id: 'x1', url: 'https://example.com/x1', title: 'Broken page', capturedAt: '2026-11-30T10:00:00.000Z', status: 'failed' }]);
  try {
    await browser.send('Emulation.setDeviceMetricsOverride', { width: 390, height: 700, deviceScaleFactor: 1, mobile: true }, p.sessionId);
    await p.goto(`${base}/index.html`);
    await p.waitFor(`document.querySelectorAll('#server-list li').length > 0`, { what: 'rows' });
    assert.equal(await p.evaluate(`document.getElementById('filter-panel').open`), false);
    assert.equal(await p.evaluate(`document.getElementById('filter-summary').textContent`), 'Filters');
    await hideLocal(); // shares left by earlier tests
    const gap = await p.evaluate(`document.querySelector('#server-list li').getBoundingClientRect().top - document.querySelector('.search-row').getBoundingClientRect().bottom`);
    assert.ok(gap < 160, `first row ${gap}px below the search row`);
    assert.ok(await p.evaluate(`document.getElementById('filter-summary').getBoundingClientRect().height >= 44`));
    await pageShots('filters-closed');

    await p.evaluate(`document.getElementById('filter-panel').open = true`);
    await p.evaluate(`(() => { const s = document.querySelector('input[name=status][value=failed]'); s.checked = true; s.dispatchEvent(new Event('change', { bubbles: true })); })()`);
    await listLoaded('?status=failed');
    assert.equal(await p.evaluate(`document.getElementById('filter-summary').textContent`), 'Filters (1)');
    assert.deepEqual(await serverTitles(), ['Broken page']);
    await p.evaluate(`document.getElementById('filter-panel').open = true`);
    const chip = await p.evaluate(`(() => { const b = document.querySelector('#tag-filter-options .chip'); return b && b.getBoundingClientRect().height; })()`);
    assert.ok(chip && chip < 32, `filter tag chip is a small pill, not ${chip}px`);
    await pageShots('filters-open');
  } finally {
    mock.state.items.delete('x1');
  }
});

test('list: at 1280 px the filters are a left pane and the cards form a grid; the collapse choice survives a reload (#240)', async () => {
  const at = '2026-11-30T10:00:00.000Z';
  const ids = ['d1', 'd2', 'd3', 'd4'];
  mock.seed(ids.map((id) => ({ id, url: `https://example.com/${id}`, title: `Desktop ${id}`, capturedAt: at, status: 'summarised' })));
  try {
    await browser.send('Emulation.setDeviceMetricsOverride', { width: 1280, height: 900, deviceScaleFactor: 1, mobile: false }, p.sessionId);
    await p.goto(`${base}/index.html?q=Desktop`);
    await p.evaluate(`localStorage.removeItem('squirrel.filterPane')`);
    await p.goto(`${base}/index.html?q=Desktop`);
    await p.waitFor(`document.querySelectorAll('#server-list li').length === 4`, { what: 'rows' });
    await hideLocal();
    const box = (sel) => p.evaluate(`(() => { const r = document.querySelector(${js(sel)}).getBoundingClientRect(); return { left: r.left, width: r.width, top: r.top, height: r.height }; })()`);
    assert.equal(await p.evaluate(`getComputedStyle(document.getElementById('filter-summary')).display`), 'none');
    const pane = await box('#filter-panel');
    assert.ok(pane.width >= 260 && pane.width <= 280 && pane.left === 0 && pane.height > 600, `pane ${JSON.stringify(pane)}`);
    await p.evaluate(`localStorage.setItem('squirrel.filterPane', 'collapsed')`);
    await p.goto(`${base}/index.html?q=Desktop`); // 4 narrower cards: the menu stays on the chip row
    await p.waitFor(`document.querySelectorAll('#server-list li').length === 4`, { what: 'rows' });
    assert.equal(await p.evaluate(`[...document.querySelectorAll('#server-list .row-menu')].every((m) => m.getBoundingClientRect().top < m.closest('li').getBoundingClientRect().top + 40)`), true, 'menu on the chip row');
    await p.evaluate(`localStorage.removeItem('squirrel.filterPane')`);
    await p.goto(`${base}/index.html?q=Desktop`);
    await p.waitFor(`document.querySelectorAll('#server-list li').length === 4`, { what: 'rows' });
    const tops = await p.evaluate(`[...document.querySelectorAll('#server-list li')].map((li) => Math.round(li.getBoundingClientRect().top))`);
    assert.equal(tops.filter((t) => t === tops[0]).length, 3, `3 cards in the first row: ${tops}`);

    const toggle = `document.getElementById('filter-pane-toggle')`;
    await p.evaluate(`${toggle}.focus()`); // Tab reaches it; Enter toggles
    await p.press('Enter');
    await p.waitFor(`${toggle}.getAttribute('aria-expanded') === 'false'`, { what: 'collapsed' });
    assert.equal(await p.evaluate(`${toggle}.getAttribute('aria-label')`), 'Show filters');
    assert.ok((await box('#filter-panel')).width < 100, 'rail');
    assert.equal(await p.evaluate(`getComputedStyle(document.querySelector('.filter-body')).display`), 'none');
    await p.goto(`${base}/index.html?q=Desktop`);
    await p.waitFor(`document.body.classList.contains('filters-collapsed')`, { what: 'collapsed after reload' });
    assert.equal(await p.evaluate(`${toggle}.getAttribute('aria-expanded')`), 'false');
    await p.evaluate(`${toggle}.click()`);
    assert.equal(await p.evaluate(`${toggle}.getAttribute('aria-expanded')`), 'true');
    assert.equal(await p.evaluate(`localStorage.getItem('squirrel.filterPane')`), 'open');

    await browser.send('Emulation.setDeviceMetricsOverride', { width: 390, height: 700, deviceScaleFactor: 2, mobile: true }, p.sessionId);
    await p.goto(`${base}/index.html?q=Desktop`);
    await p.waitFor(`document.querySelectorAll('#server-list li').length === 4`, { what: 'rows' });
    assert.ok((await box('#filter-summary')).height >= 44, 'Filters button shows');
    assert.equal(await p.evaluate(`getComputedStyle(document.querySelector('.pane-head')).display`), 'none');
    assert.equal(await p.evaluate(`document.getElementById('filter-panel').open`), false);
  } finally {
    for (const id of ids) mock.state.items.delete(id);
    await p.evaluate(`localStorage.removeItem('squirrel.filterPane')`);
  }
});

test('list: desktop proof shots with the pane open and collapsed (#240, SHOT only)', async (t) => {
  if (!process.env.SHOT) return t.skip('SHOT not set');
  const fs = await import('node:fs/promises');
  const at = '2026-11-30T10:00:00.000Z';
  const ids = ['e1', 'e2', 'e3', 'e4', 'e5', 'e6'];
  mock.seed(ids.map((id, i) => ({ id, url: `https://example.com/${id}`, title: `Saved link ${i + 1}`, capturedAt: at, status: 'summarised', summary: 'A short summary of the page.', tags: ['ml'] })));
  try {
    await browser.send('Emulation.setDeviceMetricsOverride', { width: 1280, height: 900, deviceScaleFactor: 1, mobile: false }, p.sessionId);
    for (const state of ['open', 'collapsed']) {
      await p.goto(`${base}/index.html?q=Saved%20link`);
      await p.evaluate(`localStorage.setItem('squirrel.filterPane', ${js(state)})`);
      await p.goto(`${base}/index.html?q=Saved%20link`);
      await p.waitFor(`document.querySelectorAll('#server-list li').length === 6`, { what: 'rows' });
      await hideLocal();
      for (const scheme of ['light', 'dark']) {
        await browser.send('Emulation.setEmulatedMedia', { features: [{ name: 'prefers-color-scheme', value: scheme }] }, p.sessionId);
        const { data } = await browser.send('Page.captureScreenshot', { format: 'png' }, p.sessionId);
        await fs.writeFile(`${process.env.SHOT}-desktop-${state}-${scheme}.png`, Buffer.from(data, 'base64'));
      }
      await browser.send('Emulation.setEmulatedMedia', { features: [{ name: 'prefers-color-scheme', value: 'light' }] }, p.sessionId);
    }
  } finally {
    for (const id of ids) mock.state.items.delete(id);
    await p.evaluate(`localStorage.removeItem('squirrel.filterPane')`);
  }
});

test('list: a summarised row shows the summary before small tag pills (#229)', async (t) => {
  mock.seed([{ id: 's1', url: 'https://arxiv.org/abs/1706.03762', title: 'Attention Is All You Need', sourceType: 'arxiv', capturedAt: '2026-11-30T09:00:00.000Z', status: 'summarised', summary: 'Introduces the Transformer, a network built only on attention.', tags: ['ml', 'papers'] }]);
  try {
    await p.goto(`${base}/index.html?q=Attention`);
    await p.waitFor(`document.querySelector('#server-list .item-tags')`, { what: 'tags' });
    assert.equal(await p.evaluate(`document.querySelector('#server-list p.summary').nextElementSibling.classList.contains('item-tags')`), true);
    assert.ok(await p.evaluate(`document.querySelector('#server-list .item-tags button').getBoundingClientRect().height < 32`), 'small pill');
    await hideLocal();
    await shotRows('row-tags', 420);
  } finally {
    mock.state.items.delete('s1');
  }
});

test('list: Status and Source are checkbox groups with counts; several values filter with OR (#239)', async () => {
  const at = '2026-11-30T10:00:00.000Z';
  mock.seed([
    { id: 'cg1', url: 'https://example.com/cg1', title: 'Group failed', status: 'failed', sourceType: 'web', capturedAt: at },
    { id: 'cg2', url: 'https://example.com/cg2', title: 'Group auth', status: 'blocked-auth', sourceType: 'github', capturedAt: at },
    { id: 'cg3', url: 'https://example.com/cg3', title: 'Group quota', status: 'blocked-quota', sourceType: 'web', capturedAt: at },
    { id: 'cg4', url: 'https://example.com/cg4', title: 'Group done', status: 'processed', sourceType: 'web', capturedAt: at },
  ]);
  try {
    await p.goto(`${base}/index.html?q=Group`);
    await p.waitFor(`document.querySelectorAll('#server-list li').length === 4`, { what: 'four rows' });
    await p.evaluate(`document.getElementById('filter-panel').open = true`);
    const n = (key) => p.evaluate(`document.querySelector('[data-count="${key}"]').textContent`);
    await p.waitFor(`document.querySelector('[data-count="status:blocked"]').textContent === '2'`, { what: 'blocked count' });
    assert.equal(await n('status:failed'), '1');
    assert.equal(await n('status:captured'), '0');
    assert.equal(await n('sourceType:web'), '3');
    const tick = (v) => p.evaluate(`(() => { const s = document.querySelector('input[name=status][value=${v}]'); s.checked = true; s.dispatchEvent(new Event('change', { bubbles: true })); })()`);
    await tick('failed');
    await p.waitFor(`location.search === '?status=failed&q=Group'`, { what: 'failed in URL' });
    await p.waitFor(`document.querySelectorAll('#server-list li').length === 1`, { what: 'one row' });
    await tick('blocked');
    await p.waitFor(`location.search === '?status=blocked-auth&status=blocked-quota&status=failed&q=Group'`, { what: 'URL with three statuses' });
    await p.waitFor(`document.querySelectorAll('#server-list li').length === 3`, { what: 'three rows' });
    assert.equal(await p.evaluate(`document.getElementById('filter-summary').textContent`), 'Filters (2)');
    assert.equal(await p.evaluate(`document.querySelectorAll('input[name=status]:checked').length`), 2);
    await p.evaluate(`document.getElementById('filter-panel').open = true`);
    await pageShots('filters-groups', 900);
  } finally {
    for (const id of ['cg1', 'cg2', 'cg3', 'cg4']) mock.state.items.delete(id);
  }
});

test('list: a tag chip in a row adds a tag filter and the count goes up (#229)', async () => {
  await p.goto(`${base}/index.html?q=Go+repo`);
  await clickChip('go', `document.getElementById('server-list')`);
  await p.waitFor(`location.search === '?q=Go+repo&tag=go'`, { what: 'tag from item' });
  await p.waitFor(`document.getElementById('filter-summary').textContent === 'Filters (1)'`, { what: 'count' });
});

test('list: the heading shows the server total, follows the filters and drops after a delete (#238)', async () => {
  mock.seed([
    { id: 'n1', url: 'https://example.com/n1', title: 'Count one', capturedAt: '2026-11-30T10:00:00.000Z', status: 'failed' },
    { id: 'n2', url: 'https://example.com/n2', title: 'Count two', capturedAt: '2026-11-30T10:01:00.000Z', status: 'captured' },
    { id: 'n3', url: 'https://example.com/n3', title: 'Count three', capturedAt: '2026-11-30T10:02:00.000Z', status: 'captured' },
  ]);
  try {
    await p.goto(`${base}/index.html?q=Count`);
    await p.waitFor(`document.getElementById('link-count').textContent === '3 links'`, { what: '3 links' });
    assert.ok(requests('GET', '/api/captures/counts').some((r) => r.query === '?q=Count'));
    await p.goto(`${base}/index.html?q=Count&status=failed`);
    await p.waitFor(`document.getElementById('link-count').textContent === '1 link'`, { what: '1 link' });
    assert.ok(requests('GET', '/api/captures/counts').some((r) => r.query === '?status=failed&q=Count'));
    await p.goto(`${base}/index.html?q=Count`);
    await p.waitFor(`document.getElementById('link-count').textContent === '3 links'`);
    await clickButton('Delete');
    await clickButton('Yes, delete');
    await p.waitFor(`document.getElementById('link-count').textContent === '2 links'`, { what: '2 links after delete' });
    await pageShots('list-top');
  } finally {
    for (const id of ['n1', 'n2', 'n3']) mock.state.items.delete(id);
  }
});

test('list: the account menu opens with Enter and a click, shows name and Log out, Escape closes; signed out has none (#238)', async () => {
  await p.goto(`${base}/index.html`);
  await p.waitFor(`document.querySelector('.account-menu summary')`, { what: 'account menu' });
  assert.equal(await p.evaluate(`document.querySelector('.account-menu summary').getAttribute('aria-label')`), 'Account');
  assert.ok(await p.evaluate(`document.querySelector('.account-menu summary').getBoundingClientRect().height >= 44`));
  await p.evaluate(`document.querySelector('.account-menu summary').focus()`);
  await pressKey('Enter');
  await p.waitFor(`document.querySelector('.account-menu').open`, { what: 'open by Enter' });
  assert.equal(await p.evaluate(`document.querySelector('.account-name').textContent`), 'tester');
  assert.equal(await p.evaluate(`document.querySelector('.account-panel form.logout button').textContent`), 'Log out');
  await pageShots('account-menu');
  await pressKey('Escape');
  await p.waitFor(`!document.querySelector('.account-menu').open`, { what: 'closed by Escape' });
  await p.evaluate(`document.querySelector('.account-menu summary').click()`);
  await p.waitFor(`document.querySelector('.account-menu').open`, { what: 'open by click' });

  mock.state.auth = false;
  try {
    await p.goto(`${base}/index.html`);
    await p.waitFor(`!document.getElementById('welcome').hidden`, { what: 'welcome' });
    assert.equal(await p.evaluate(`document.querySelectorAll('.account-menu').length`), 0);
  } finally {
    mock.state.auth = true;
  }
});

test('account menu: no Access tokens entry on a host without token routes (CQ-12-18)', async () => {
  mock.state.tokensServed = false;
  try {
    await p.goto(`${base}/index.html`);
    await p.waitFor(`document.querySelector('.account-menu summary')`, { what: 'account menu' });
    await until(() => requests('GET', '/api/tokens').length > 0, 'probe of /api/tokens');
    await sleep(300);
    assert.equal(await p.evaluate(`[...document.querySelectorAll('.account-panel button')].map((b) => b.textContent).join()`), 'Log out');
    await p.evaluate(`document.querySelector('.account-menu summary').click()`);
    await tokenShots('menu-without-tokens');
  } finally {
    mock.state.tokensServed = true;
  }
});

test('account menu: create a token (secret shown once, Copy), then revoke it (#274)', async () => {
  mock.state.tokens = [];
  await p.goto(`${base}/index.html`);
  await p.waitFor(`document.querySelector('.account-menu summary')`, { what: 'account menu' });
  await p.evaluate(`document.querySelector('.account-menu summary').click()`);
  await p.waitFor(`[...document.querySelectorAll('.account-panel button')].some((b) => b.textContent === 'Access tokens')`, { what: 'Access tokens entry' });
  await p.evaluate(`[...document.querySelectorAll('.account-panel button')].find((b) => b.textContent === 'Access tokens').click()`);
  await p.waitFor(`document.querySelector('dialog.token-dialog[open]')`, { what: 'token dialog' });
  assert.equal(await p.evaluate(`!document.querySelector('.account-menu').open`), true);
  await p.waitFor(`document.querySelector('.token-message').textContent === 'No tokens yet.'`, { what: 'empty list' });

  await p.evaluate(`(() => { const f = document.querySelector('.token-form'); f.name.value = 'laptop'; f.requestSubmit(); })()`);
  await p.waitFor(`!document.querySelector('.token-secret').hidden`, { what: 'secret box' });
  assert.equal(await p.evaluate(`document.querySelector('.token-value').textContent`), 'sqp_mockt1');
  await p.waitFor(`document.querySelector('.token-row strong')`, { what: 'token row' });
  assert.equal(await p.evaluate(`document.querySelector('.token-row strong').textContent`), 'laptop');
  assert.equal(await p.evaluate(`document.querySelector('.token-list').textContent.includes('sqp_')`), false); // the list never shows the secret
  assert.equal(await p.evaluate(`[...document.querySelectorAll('.token-secret button')].some((b) => b.textContent === 'Copy')`), true);
  await tokenShots('tokens-secret');

  await p.evaluate(`[...document.querySelectorAll('.token-secret button')].find((b) => b.textContent === 'I have copied it').click()`);
  assert.equal(await p.evaluate(`document.querySelector('.token-secret').hidden && document.querySelector('.token-value') === null`), true);
  await tokenShots('tokens-list');

  await p.evaluate(`document.querySelector('.token-row button').click()`);
  await p.waitFor(`document.querySelector('.token-row.token-revoked') && !document.querySelector('.token-row button')`, { what: 'revoked row, no Revoke button' });
  assert.match(await p.evaluate(`document.querySelector('.token-meta').textContent`), /^revoked \d{4}-\d{2}-\d{2}/);
  assert.equal(requests('DELETE', '/api/tokens/t1').length, 1);
  await tokenShots('tokens-revoked');
  await p.evaluate(`document.querySelector('.token-dialog > button.secondary').click()`);
  await p.waitFor(`!document.querySelector('dialog')`, { what: 'dialog removed' });
});

test('list: search and Filters share one row at 390px (#238)', async () => {
  await browser.send('Emulation.setDeviceMetricsOverride', { width: 390, height: 700, deviceScaleFactor: 1, mobile: true }, p.sessionId);
  try {
    await p.goto(`${base}/index.html`);
    await p.waitFor(`document.getElementById('filter-summary')`);
    const [a, b] = await p.evaluate(`[document.querySelector('input[name=q]'), document.getElementById('filter-summary')].map((e) => e.getBoundingClientRect().top)`);
    assert.ok(Math.abs(a - b) <= 4, `search ${a}px, filters ${b}px`);
    await new Promise((r) => setTimeout(r, 700)); // let the width transition finish
    const [need, room, h] = await p.evaluate(`(() => {
      const i = document.querySelector('input[name=q]');
      const cs = getComputedStyle(i);
      const c = document.createElement('canvas').getContext('2d');
      c.font = cs.fontSize + ' ' + cs.fontFamily;
      // an input's clientWidth is its text area, so the placeholder fits when its text is not wider
      return [Math.ceil(c.measureText(i.placeholder).width), i.clientWidth, document.getElementById('filter-summary').getBoundingClientRect().height];
    })()`);
    assert.ok(need + 16 <= room, // 16px: Chromium clips the last letters a little before the text area ends
       `placeholder needs ${need}px, the input has ${room}px`);
    assert.ok(h >= 44, `Filters tap target ${h}px`);
    await p.waitFor(`document.querySelector('#server-list .run-progress picture img')`, { what: 'a queued row' });
    assert.equal(await p.evaluate(`document.querySelector('#server-list .run-progress picture img').getAttribute('width')`), '158', 'a row squirrel is 158 px');
    await pageShots('phone-top', 900);
    await p.evaluate(`document.getElementById('filter-summary').click()`);
    await p.waitFor(`document.querySelector('#tag-filter-options button')`, { what: 'tag chips' });
    await p.evaluate(`document.getElementById('tag-filter').scrollIntoView()`);
    await pageShots('phone-tags', 900);
  } finally {
    await browser.send('Emulation.clearDeviceMetricsOverride', {}, p.sessionId);
  }
});

test('list: a failed card shows the problem line in the warn colour, then Retry; a null problem keeps the help text (#256)', async () => {
  mock.seed([
    { id: 'pl1', url: 'https://example.com/pl1', title: 'Problem line', capturedAt: '2026-11-30T10:00:00.000Z', status: 'failed', problem: { step: 'fetch', message: 'the page answered 403' } },
    { id: 'pl2', url: 'https://example.com/pl2', title: 'Problem line quota', capturedAt: '2026-11-30T09:00:00.000Z', status: 'blocked-quota', problem: null },
  ]);
  try {
    await p.goto(`${base}/index.html?q=Problem+line`);
    await p.waitFor(`document.querySelectorAll('#server-list li').length === 2`, { what: 'rows' });
    const col = (n) => `document.querySelectorAll('#server-list .run-art .run-col')[${n}]`;
    assert.equal(await p.evaluate(`${col(0)}.querySelector('.problem-line').textContent`), 'fetch: the page answered 403');
    assert.equal(await p.evaluate(`(() => { const e = document.body.appendChild(Object.assign(document.createElement('p'), { className: 'error' })); const warn = getComputedStyle(e).color; e.remove(); return getComputedStyle(${col(0)}.querySelector('.problem-line')).color === warn; })()`), true, 'warn colour');
    assert.equal(await p.evaluate(`${col(0)}.lastElementChild.textContent`), 'Retry');
    assert.equal(await p.evaluate(`${col(1)}.querySelector('.problem-line')`), null);
    assert.match(await p.evaluate(`${col(1)}.querySelector('.status-help').textContent`), /No action needed/);
    assert.equal(await p.evaluate(`${col(1)}.querySelector('button')`), null, 'a blocked-quota card has no Retry (#268)');
    await shotRows('quota-and-failed', 520);
  } finally {
    mock.state.items.delete('pl1');
    mock.state.items.delete('pl2');
  }
});

test('list: a created message pops the new row in at the top, once, only when it matches the filters (#345)', async () => {
  mock.state.live = true;
  mock.seed([{ id: 'n0', url: 'https://example.com/n0', title: 'Popin old', capturedAt: '2026-11-30T10:00:00.000Z', status: 'summarised' }]);
  try {
    // A share left by an earlier test would sync during this one, and that list reload adds n1 before this page's
    // own socket is up. Empty the outbox first, so only the socket can add the new row.
    await p.goto(`${base}/__mock/blank`);
    await p.evaluate(`new Promise((resolve, reject) => {
      const r = indexedDB.open('squirrel');
      r.onsuccess = () => {
        const tx = r.result.transaction('captures', 'readwrite');
        tx.objectStore('captures').clear();
        tx.oncomplete = () => { r.result.close(); resolve(true); };
      };
      r.onerror = () => reject(r.error);
    })`);
    await p.goto(`${base}/index.html?q=Popin`);
    await p.waitFor(`${rowText}.includes('Popin old')`, { what: 'first page' });
    await until(() => mock.liveClients() > 0, 'socket open without a watched item');
    const ids = () => p.evaluate(`[...document.querySelectorAll('#server-list > li')].map((li) => li.dataset.id).join()`);

    // The landing is over before the next poll can see it: record it as it happens.
    await p.evaluate(`window.__landed = []; const animate = Element.prototype.animate; Element.prototype.animate = function (...args) { if (this.matches('li.item')) window.__landed.push(this.dataset.id); return animate.apply(this, args); }`);
    mock.seed([{ id: 'n1', url: 'https://example.com/n1', title: 'Popin new', capturedAt: '2026-12-01T10:00:00.000Z', status: 'captured' }]);
    // A socket of an earlier page may still be counted, so send again until this page has its own socket (a repeat adds no row).
    for (let i = 0; i < 30 && (await p.evaluate(`document.querySelector('#server-list > li')?.dataset.id`)) !== 'n1'; i++) {
      mock.push({ type: 'created', id: 'n1' });
      await sleep(300);
    }
    await p.waitFor(`document.querySelector('#server-list > li')?.dataset.id === 'n1'`, { what: 'new row at the top' });
    assert.deepEqual(await p.evaluate(`window.__landed`), ['n1']); // the loaded row n0 did not move
    assert.equal(await p.evaluate(`document.getElementById('announce').textContent`), 'New item: Popin new');
    await p.waitFor(`!document.querySelector('#server-list .puff')`, { what: 'the leaves are gone' });
    await p.waitFor(`document.getElementById('link-count').textContent === '2 links'`, { what: 'count' });
    if (process.env.SHOT) { // optional: SHOT=<prefix> saves light and dark screenshots at 390 and 1280 px as PR proof
      for (const [width, mobile] of [[390, true], [1280, false]]) {
        await browser.send('Emulation.setDeviceMetricsOverride', { width, height: 700, deviceScaleFactor: 2, mobile }, p.sessionId);
        for (const scheme of ['light', 'dark']) {
          await browser.send('Emulation.setEmulatedMedia', { features: [{ name: 'prefers-color-scheme', value: scheme }] }, p.sessionId);
          const data = await browser.send('Page.captureScreenshot', {}, p.sessionId);
          await (await import('node:fs/promises')).writeFile(`${process.env.SHOT}-popin-${width}-${scheme}.png`, Buffer.from(data.data, 'base64'));
        }
      }
      await browser.send('Emulation.setEmulatedMedia', { features: [{ name: 'prefers-color-scheme', value: 'light' }] }, p.sessionId);
      await browser.send('Emulation.clearDeviceMetricsOverride', {}, p.sessionId);
    }

    mock.push({ type: 'created', id: 'n1' }); // the same id again: no second row
    mock.seed([{ id: 'n2', url: 'https://example.com/n2', title: 'Other thing', capturedAt: '2026-12-02T10:00:00.000Z', status: 'captured' }]);
    mock.push({ type: 'created', id: 'n2' }); // does not match q=Popin
    await sleep(700);
    assert.equal(await ids(), 'n1,n0');
    // Owner decision (#345): the filtered-out item shows a toast in the polite status region; filters stay.
    assert.equal(await p.evaluate(`document.getElementById('server-status').textContent`), 'New item not matching filters');
    assert.equal(await p.evaluate(`document.getElementById('server-status').getAttribute('role')`), 'status');
    assert.ok(await p.evaluate(`location.search.includes('q=Popin')`), 'filters unchanged');
    if (process.env.SHOT) {
      for (const [width, mobile] of [[390, true], [1280, false]]) {
        await browser.send('Emulation.setDeviceMetricsOverride', { width, height: 700, deviceScaleFactor: 2, mobile }, p.sessionId);
        for (const scheme of ['light', 'dark']) {
          await browser.send('Emulation.setEmulatedMedia', { features: [{ name: 'prefers-color-scheme', value: scheme }] }, p.sessionId);
          await p.evaluate(`document.getElementById('server-status').scrollIntoView({ block: 'center' })`);
          const data = await browser.send('Page.captureScreenshot', {}, p.sessionId);
          await (await import('node:fs/promises')).writeFile(`${process.env.SHOT}-toast-${width}-${scheme}.png`, Buffer.from(data.data, 'base64'));
        }
      }
      await browser.send('Emulation.setEmulatedMedia', { features: [{ name: 'prefers-color-scheme', value: 'light' }] }, p.sessionId);
      await browser.send('Emulation.clearDeviceMetricsOverride', {}, p.sessionId);
    }
    await p.waitFor(`document.getElementById('server-status').textContent === ''`, { what: 'toast gone after SHOW_MS' });

    await browser.send('Emulation.setEmulatedMedia', { features: [{ name: 'prefers-reduced-motion', value: 'reduce' }] }, p.sessionId);
    mock.seed([{ id: 'n3', url: 'https://example.com/n3', title: 'Popin calm', capturedAt: '2026-12-03T10:00:00.000Z', status: 'captured' }]);
    mock.push({ type: 'created', id: 'n3' });
    await p.waitFor(`document.querySelector('#server-list > li')?.dataset.id === 'n3'`, { what: 'third row' });
    assert.equal(await p.evaluate(`document.querySelector('#server-list > li').getAnimations({ subtree: true }).filter((a) => !a.animationName).length`), 0);
    assert.equal(await p.evaluate(`document.querySelector('#server-list .puff')`), null);
    assert.equal(await ids(), 'n3,n1,n0');
  } finally {
    await browser.send('Emulation.setEmulatedMedia', { features: [{ name: 'prefers-reduced-motion', value: 'no-preference' }] }, p.sessionId);
    mock.state.live = false;
    for (const id of ['n0', 'n1', 'n2', 'n3']) mock.state.items.delete(id);
  }
});

test('topics: Build digest shows a busy state, then the topic page shows the digest as text and the lists with links to their items', async () => {
  mock.seed([
    { id: 'tp1', url: 'https://github.com/rust-lang/rust', title: 'Rust repo', capturedAt: '2026-12-20T10:00:00.000Z' },
    { id: 'tp2', url: 'https://example.com/rust-two', title: 'Another rust thing', capturedAt: '2026-12-21T10:00:00.000Z' },
  ]);
  mock.state.topics = [{
    id: 't1', name: 'Rust', itemIds: ['tp1', 'tp2'], digest: null, pendingDigest: 'Rust ownership. <script>window.pwned=1</script>',
    entities: {
      book: [{ id: 'e1', name: 'The Rust Book', url: 'https://doc.rust-lang.org/book/', status: 'confirmed', itemIds: ['tp1'] }],
      skill: [{ id: 'e2', name: 'Borrow checking', url: null, status: null, itemIds: ['tp1', 'tp2'] }],
      project: [{ id: 'e3', name: 'rust-lang/rust', url: 'https://github.com/rust-lang/rust', status: 'confirmed', itemIds: ['tp1', 'tp2'] }],
    },
  }];
  mock.state.digestMs = 1500;
  const shot = async (name) => {
    if (!process.env.SHOT) return;
    await browser.send('Emulation.setDeviceMetricsOverride', { width: 390, height: 900, deviceScaleFactor: 2, mobile: true }, p.sessionId);
    const data = await browser.send('Page.captureScreenshot', {}, p.sessionId);
    await (await import('node:fs/promises')).writeFile(`${process.env.SHOT}-${name}.png`, Buffer.from(data.data, 'base64'));
    await browser.send('Emulation.clearDeviceMetricsOverride', {}, p.sessionId);
  };
  try {
    // The list shows the topic as a filter-pane link and as a chip on its items.
    await p.goto(`${base}/index.html`);
    await p.waitFor(`document.querySelectorAll('#server-list .item-topics a').length === 2`, { what: 'topic chips on tp1 and tp2' });
    assert.equal(await p.evaluate(`document.querySelector('#topic-filter-options a').textContent`), 'Rust');

    await p.goto(`${base}/topics.html`);
    await p.waitFor(`document.querySelectorAll('#topics > li').length === 1`, { what: 'topic card' });
    await clickButton('Build digest');
    await p.waitFor(`document.getElementById('build-digest').disabled && document.getElementById('topics-status').textContent === 'Building the digest...'`, { what: 'busy state' });
    // The page shows the busy state before it sends the request, so wait for the request.
    await until(() => requests('POST', '/api/topics/digest').length > 0, 'POST digest');
    await p.waitFor(`!document.getElementById('build-digest').disabled && document.querySelector('#topics .summary')?.textContent.startsWith('Rust ownership')`, { what: 'digest preview after the run' });
    assert.equal(requests('POST', '/api/topics/digest').length, 1);
    await shot('topics');

    await p.evaluate(`document.querySelector('#topics a').click()`);
    await p.waitFor(`document.getElementById('topic-name').textContent === 'Rust' && document.getElementById('topic-digest').textContent.includes('Rust ownership')`, { what: 'topic page' });
    assert.equal(await p.evaluate(`document.getElementById('topic-digest').textContent`), 'Rust ownership. <script>window.pwned=1</script>');
    assert.equal(await p.evaluate(`window.pwned`), undefined, 'the digest is text, not markup');
    await p.waitFor(`document.querySelectorAll('#topic-lists section').length === 3`, { what: 'three lists' });
    assert.deepEqual(await p.evaluate(`[...document.querySelectorAll('#topic-lists h2')].map((h) => h.textContent)`), ['Books', 'Skills', 'Repos and projects']);
    // The skill names both items: one entry, two links that point at the item rows.
    assert.deepEqual(await p.evaluate(`[...document.querySelectorAll('[aria-label="Skills"] li a')].map((a) => a.getAttribute('href'))`), ['#item-tp1', '#item-tp2']);
    assert.equal(await p.evaluate(`document.querySelector('[aria-label="Books"] h3 a').href`), 'https://doc.rust-lang.org/book/');
    await shot('topic-page');
  } finally {
    mock.state.topics = [];
    mock.state.items.delete('tp1');
    mock.state.items.delete('tp2');
    mock.state.digestRun = null;
  }
});

test('ask: type a query, see four groups; tap an item and land on it; a long question searches its words (#471, #530)', async () => {
  mock.seed([{ id: 'r1', url: 'https://example.com/ddia', title: 'Designing Data-Intensive Applications', status: 'summarised' }]);
  const headings = `[...document.querySelectorAll('#evidence h2')].map((h) => h.textContent)`;
  const columns = `new Set([...document.querySelectorAll('#evidence > section')].map((s) => s.offsetLeft)).size`;
  const viewport = (width, height) => browser.send('Emulation.setDeviceMetricsOverride', { width, height, deviceScaleFactor: 1, mobile: width < 500 }, p.sessionId);
  // SHOT=<prefix> saves the Ask view at 360 px and 1280 px as PR proof.
  const shot = async (width) => {
    if (!process.env.SHOT) return;
    const height = await p.evaluate(`document.documentElement.scrollHeight`);
    await viewport(width, height);
    const data = await browser.send('Page.captureScreenshot', {}, p.sessionId);
    await (await import('node:fs/promises')).writeFile(`${process.env.SHOT}-ask-${width}.png`, Buffer.from(data.data, 'base64'));
  };
  try {
    await viewport(360, 800);
    await p.goto(`${base}/index.html`);
    await p.evaluate(`document.querySelector('header .site-nav a[href="/ask.html"]').click()`);
    await p.waitFor(`location.pathname === '/ask.html' && document.readyState === 'complete'`, { what: 'ask page' });
    await p.type('#ask-form input', 'kleppmann');
    await p.press('Enter');
    await p.waitFor(`document.querySelectorAll('#evidence > section').length === 4`, { what: 'four groups' });
    assert.deepEqual(await p.evaluate(headings), ['Items', 'Claims', 'People and things', 'Topics']);
    assert.equal(await p.evaluate(`window.pwned`), undefined, 'the excerpt is text, not markup');
    assert.equal(await p.evaluate(columns), 1);
    assert.equal(await p.evaluate(`document.documentElement.scrollWidth <= 360`), true, 'no sideways scroll');
    await shot(360);

    await viewport(1280, 800);
    assert.equal(await p.evaluate(columns), 4);
    await shot(1280);

    await p.evaluate(`document.querySelector('#evidence h3 a').click()`);
    await p.waitFor(`location.search === '?item=r1' && document.querySelectorAll('#server-list > li').length === 1`, { what: 'item view' });
    assert.deepEqual(await serverTitles(), ['Designing Data-Intensive Applications']);
    assert.equal(await p.evaluate(`document.getElementById('filters').hidden`), true);

    // A plain question above the recall limit of 200 characters searches with its words (#530).
    await p.goto(`${base}/ask.html?${new URLSearchParams({ q: `What did I save from Kleppmann? ${'and what is it about '.repeat(12)}` })}`);
    await p.waitFor(`document.querySelectorAll('#evidence > section').length === 4`, { what: 'evidence for a long question' });
    assert.equal(new URLSearchParams(requests('GET', '/api/recall').at(-1).query).get('q'), 'save or kleppmann');
  } finally {
    await browser.send('Emulation.clearDeviceMetricsOverride', {}, p.sessionId);
    mock.state.items.delete('r1');
  }
});

const statusIs = (id, message) => p.waitFor(`document.getElementById(${js(id)}).textContent === ${js(message)}`, { what: message });

test('item view: a missing item, offline and signed out each show their message (#471)', async () => {
  try {
    await p.goto(`${base}/index.html?item=nope`);
    await statusIs('server-status', 'This item does not exist anymore.');

    mock.state.offline = true;
    await p.goto(`${base}/index.html?item=s1`);
    await statusIs('server-status', 'Offline. The item cannot be loaded.');
    mock.state.offline = false;

    mock.state.auth = false;
    await p.goto(`${base}/index.html?item=s1`);
    await p.waitFor(`!document.getElementById('welcome').hidden`, { what: 'welcome page' });
    assert.equal(await p.evaluate(`document.getElementById('filters').hidden`), true);
    mock.state.auth = true;

    mock.state.forbidden = true;
    await p.goto(`${base}/index.html?item=s1`);
    await p.waitFor(`!document.getElementById('banner').hidden`, { what: '403 banner' });
    assert.match(await p.evaluate(`document.getElementById('banner').textContent`), /no access/);
  } finally {
    Object.assign(mock.state, { offline: false, auth: true, forbidden: false });
  }
});

test('item view: a later live merge loads the item after a failed first load (#471)', async () => {
  mock.state.live = true;
  mock.seed([{ id: 'iv0', url: 'https://example.com/iv0', title: 'Item view merge', status: 'summarised' }]); // own item: earlier tests delete shared ones
  try {
    mock.state.offline = true;
    await p.goto(`${base}/index.html?item=iv0`);
    await statusIs('server-status', 'Offline. The item cannot be loaded.');
    mock.state.offline = false;
    // Hide and show the page: the socket closes and reconnects, which asks for a merge. A socket that never opened
    // does not count as a reconnect, and Chrome holds a new socket back for some seconds after refused ones
    // (earlier tests). So each try waits long enough for its socket to open.
    const visibility = (hidden) => p.evaluate(`Object.defineProperty(document, 'hidden', { configurable: true, get: () => ${hidden} }); document.dispatchEvent(new Event('visibilitychange'))`);
    const rows = () => p.evaluate(`document.querySelectorAll('#server-list > li').length`);
    for (let attempt = 0; attempt < 4 && await rows() === 0; attempt++) {
      await visibility(true);
      await visibility(false);
      for (let i = 0; i < 70 && await rows() === 0; i++) await sleep(100);
    }
    assert.deepEqual(await serverTitles(), ['Item view merge']);
  } finally {
    Object.assign(mock.state, { offline: false, live: false });
    mock.state.items.delete('iv0');
  }
});

test('item view: Archive and Unarchive keep the row in place (#471)', async () => {
  mock.seed([{ id: 'iv1', url: 'https://example.com/iv1', title: 'Item view archive', status: 'summarised' }]);
  const badges = `[...document.querySelectorAll('#server-list .badge')].map((b) => b.textContent)`;
  try {
    await p.goto(`${base}/index.html?item=iv1`);
    await clickButton('Archive');
    await p.waitFor(`${badges}.includes('archived')`, { what: 'archived badge' });
    assert.deepEqual(await serverTitles(), ['Item view archive']);
    await clickButton('Unarchive');
    await p.waitFor(`!${badges}.includes('archived')`, { what: 'no archived badge' });
    assert.deepEqual(await serverTitles(), ['Item view archive']);
  } finally {
    mock.state.items.delete('iv1');
  }
});

test('ask: a query of only spaces shows a message and does not search (#471)', async () => {
  const before = requests('GET', '/api/recall').length;
  await p.goto(`${base}/ask.html?q=%20%20`);
  await statusIs('ask-status', 'Type a word to search for.');
  assert.equal(requests('GET', '/api/recall').length, before);
});

const textOf = (selector) => `document.querySelector(${js(selector)})?.textContent`;
const panel = textOf('#answer-body');
const citations = `[...document.querySelectorAll('#answer-body a')].map((a) => a.getAttribute('href'))`;

test('ask: the answer arrives live with two links; a recent ask reopens and is asked again; without the socket it polls (#493)', async () => {
  const viewport = (width, height) => browser.send('Emulation.setDeviceMetricsOverride', { width, height, deviceScaleFactor: 1, mobile: width < 500 }, p.sessionId);
  // SHOT=<prefix> saves the answered ask at 360 px and 1280 px as PR proof.
  const shot = async (name, width) => {
    if (!process.env.SHOT) return;
    await viewport(width, 800);
    await viewport(width, await p.evaluate(`document.documentElement.scrollHeight`));
    const data = await browser.send('Page.captureScreenshot', {}, p.sessionId);
    await (await import('node:fs/promises')).writeFile(`${process.env.SHOT}-${name}-${width}.png`, Buffer.from(data.data, 'base64'));
  };
  const before = requests('POST', '/api/asks').length;
  const posts = () => requests('POST', '/api/asks').length - before;
  mock.state.asks = [{ ...ASK_FIXTURE, id: 'old', question: 'Who is Martin?', answer: 'An author [1].', citations: ['r1'] }];
  mock.state.live = true;
  try {
    await p.goto(`${base}/ask.html`);
    await until(() => mock.liveClients() > 0, 'live socket');
    await p.type('#ask-form input', ASK_FIXTURE.question);
    await p.press('Enter');
    await p.waitFor(`${panel} === 'Writing an answer…' && document.querySelectorAll('#evidence > section').length === 4`, { what: 'pending ask with evidence' });
    assert.equal(await p.evaluate(`location.search`), '?ask=a2');
    assert.equal(posts(), 1);

    mock.answerAsk('a2');
    mock.push({ type: 'ask', id: 'a2', status: 'answered' });
    await p.waitFor(`document.querySelectorAll('#answer-body a').length === 2`, { what: 'answer with links' });
    assert.deepEqual(await p.evaluate(citations), ['/index.html?item=r2', '/index.html?item=r1']);
    assert.equal(await p.evaluate(`!!(document.getElementById('answer').compareDocumentPosition(document.getElementById('evidence')) & Node.DOCUMENT_POSITION_FOLLOWING)`), true);
    await p.waitFor(`document.querySelectorAll('#recent-asks > li').length === 2 && document.querySelector('#recent-asks .badge').textContent === 'answered'`, { what: 'recent asks' });
    await shot('answer', 360);
    await viewport(360, 800);
    assert.equal(await p.evaluate(`document.documentElement.scrollWidth <= 360`), true, 'no sideways scroll');
    await shot('answer', 1280);

    // A reload of the submitted question opens the stored ask; it does not ask again.
    await p.goto(`${base}/ask.html?ask=a2`);
    await p.waitFor(`document.querySelectorAll('#answer-body a').length === 2`, { what: 'stored answer' });
    assert.equal(posts(), 1);

    await p.waitFor(`document.querySelectorAll('#recent-asks > li').length === 2`, { what: 'recent asks' });
    await p.evaluate(`[...document.querySelectorAll('#recent-asks a')].find((a) => a.textContent === 'Who is Martin?').click()`);
    await p.waitFor(`location.search === '?ask=old' && ${panel} === 'An author [1].' && document.querySelectorAll('#evidence > section').length === 4`, { what: 'old ask with its evidence' });

    mock.state.live = false;
    await p.goto(`${base}/ask.html?ask=old`);
    await p.waitFor(`${panel} === 'An author [1].'`, { what: 'old ask' });
    await p.evaluate(`document.getElementById('ask-again').click()`);
    await p.waitFor(`location.search === '?ask=a3' && ${panel} === 'Writing an answer…'`, { what: 'new pending ask' });
    assert.equal(requests('POST', '/api/asks/old/rerun').length, 1);
    mock.answerAsk('a3');
    await p.waitFor(`document.querySelectorAll('#answer-body a').length === 2`, { what: 'the poll reads the answer', timeout: 15000 });
    await p.waitFor(`document.querySelector('#recent-asks .badge').textContent === 'answered'`, { what: 'the list follows a polled answer' });

    // A rerun of an ask that is gone says so; it is not taken for a host without asks.
    mock.state.asks = [];
    await p.evaluate(`document.getElementById('ask-again').click()`);
    await p.waitFor(`${panel} === 'Could not answer: This ask does not exist.' && !document.getElementById('answer').hidden`, { what: 'rerun of a missing ask' });
  } finally {
    await browser.send('Emulation.clearDeviceMetricsOverride', {}, p.sessionId);
    mock.state.live = false;
    mock.state.asks = [];
  }
});

test('reading queue: the switch off sends queue false, also offline, and "Queue this" adds the item', async () => {
  await share({ title: 'Read already', text: 'https://read.example/a', url: '' });
  assert.equal(await p.evaluate(`document.getElementById('queue').checked`), true);
  mock.state.offline = true;
  await p.evaluate(`document.getElementById('queue').click()`);
  await pageShots('queue-switch', 980);
  await stubClose();
  await p.evaluate(`document.getElementById('save').click()`);
  await p.waitFor(`window.__log.includes('close')`, { what: 'saved offline' });
  mock.state.offline = false;
  await p.goto(`${base}/index.html`);
  const post = await until(() => requests('POST', '/api/captures').find((r) => r.body.title === 'Read already'), 'POST after reconnect');
  assert.equal(post.body.queue, false);

  const row = `document.querySelector('#server-list li[data-id="${post.body.id}"]')`;
  const queueButton = `[...${row}.querySelectorAll('button')].find((b) => b.textContent === 'Queue this')`;
  await p.waitFor(`!!${row} && !!${queueButton}`, { what: 'Queue this' });
  await p.evaluate(`(() => { const li = ${row}; li.scrollIntoView(); li.querySelector('details.row-menu').open = true; })()`);
  await tokenShots('queue-this');
  await browser.send('Emulation.clearDeviceMetricsOverride', {}, p.sessionId);
  await p.evaluate(`${queueButton}.click()`);
  await p.waitFor(`!${queueButton} && ${row}.querySelector('p.status').textContent === 'Added to the queue.'`, { what: 'action hidden' });
  assert.equal(requests('POST', `/api/captures/${post.body.id}/queue`).length, 1);
  assert.equal(mock.state.queue.get(post.body.id).done, false);
});

test('controls (#698): a pressed button moves 3 px down and comes back; no button, field or menu entry is smaller than 44 px', async () => {
  const statuses = ['captured', 'processing', 'summarised', 'processed', 'needs-extractor', 'blocked', 'failed'];
  mock.seed(statuses.map((status, i) => ({ id: `k${i}`, url: `https://example.com/k${i}`, title: `Control ${status}`, tags: ['rust'], status, capturedAt: `2026-11-30T1${i}:00:00.000Z` })));
  await browser.send('Emulation.setDeviceMetricsOverride', { width: 390, height: 844, deviceScaleFactor: 1, mobile: true }, p.sessionId);
  const top = (selector) => p.evaluate(`document.querySelector(${js(selector)}).getBoundingClientRect().top`);
  const mouse = (type, x, y) => browser.send('Input.dispatchMouseEvent', { type, x, y, button: 'left', buttons: type === 'mouseReleased' ? 0 : 1, clickCount: 1 }, p.sessionId);
  // Every visible control. Not here: the small tag pills (their ::after is the 44 px area) and the inline text link buttons.
  const small = () => p.evaluate(`[...document.querySelectorAll('button, select, textarea, input:not([type=checkbox], [type=radio]), summary:is(#filter-summary, .row-menu summary)')]
    .filter((e) => !e.closest('.item-tags, #tag-filter-options, #tag-filter-chosen, .visually-hidden') && !e.matches('.link, .visually-hidden'))
    .filter((e) => e.checkVisibility() && e.getBoundingClientRect().height < 44)
    .map((e) => e.tagName + ' ' + (e.textContent || e.name) + ' ' + e.getBoundingClientRect().height)`);
  try {
    await p.goto(`${base}/index.html?q=Control`);
    await p.waitFor(`document.querySelectorAll('#server-list li').length === ${statuses.length} && !!document.getElementById('add-link')`, { what: 'one row of each status' });
    const rest = await top('#add-link');
    const { x, y } = await p.evaluate(`(() => { const r = document.getElementById('add-link').getBoundingClientRect(); return { x: r.x + r.width / 2, y: r.y + r.height / 2 }; })()`);
    await mouse('mousePressed', x, y);
    await sleep(300);
    assert.equal(Math.round(await top('#add-link') - rest), 3, 'pressed');
    await mouse('mouseMoved', 5, 500); // release elsewhere: no click
    await mouse('mouseReleased', 5, 500);
    await sleep(300);
    assert.equal(await top('#add-link'), rest, 'released');

    await p.evaluate(`document.getElementById('filter-summary').click()`);
    assert.deepEqual(await small(), [], 'list with the filters open');
    await pageShots('controls-filters', 844);
    await p.evaluate(`document.getElementById('filter-summary').click(); document.querySelector('#server-list li .row-menu').open = true`);
    assert.deepEqual(await small(), [], 'row menu');
    await pageShots('controls-row-menu', 844);
    await p.evaluate(`document.querySelector('#server-list li .row-menu').open = false; document.getElementById('add-link').click()`);
    await p.waitFor(`document.querySelector('dialog.add-dialog')?.open`, { what: 'Add dialog' });
    assert.deepEqual(await small(), [], 'Add dialog');
    await pageShots('controls-add-dialog', 844);
  } finally {
    await browser.send('Emulation.clearDeviceMetricsOverride', {}, p.sessionId);
    statuses.forEach((_, i) => mock.state.items.delete(`k${i}`));
  }
});

test('controls (#698): with a mouse a pressed link chip moves down, a click on the top edge is kept, and reduced motion stops every key', async () => {
  const mouse = (type, x, y, buttons = 0) => browser.send('Input.dispatchMouseEvent', { type, x, y, button: buttons || type === 'mouseReleased' ? 'left' : 'none', buttons, clickCount: 1 }, p.sessionId);
  const box = (id) => p.evaluate(`(() => { const r = document.getElementById('${id}').getBoundingClientRect(); return { x: r.x + r.width / 2, y: r.y, height: r.height }; })()`);
  await browser.send('Emulation.setDeviceMetricsOverride', { width: 1280, height: 900, deviceScaleFactor: 1, mobile: false }, p.sessionId);
  try {
    await p.goto(`${base}/index.html`);
    await p.waitFor(`!!document.getElementById('add-link')`, { what: 'list' });
    // One control of each kind, away from the page content. Each counts its clicks.
    await p.evaluate(`(() => {
      const host = document.body.appendChild(document.createElement('div'));
      host.style.cssText = 'position: fixed; left: 100px; top: 300px; z-index: 100; display: flex; gap: 40px';
      host.innerHTML = '<a class="chip" id="t-link" href="#t">link chip</a><button type="button" class="chip" id="t-chip">chip</button><button type="button" id="t-key">key</button><button type="button" class="secondary" id="t-quiet">quiet</button>';
      window.clicks = {};
      for (const e of host.children) e.addEventListener('click', (event) => { event.preventDefault(); window.clicks[e.id] = (window.clicks[e.id] ?? 0) + 1; });
    })()`);
    assert.equal(await p.evaluate(`matchMedia('(hover: hover)').matches`), true, 'a device with a mouse');

    const rest = await box('t-link');
    await mouse('mouseMoved', rest.x, rest.y + rest.height / 2);
    await sleep(400);
    assert.ok((await box('t-link')).y < rest.y - 1, 'hover raises the chip');
    await mouse('mousePressed', rest.x, rest.y + rest.height / 2, 1);
    await sleep(400);
    assert.ok((await box('t-link')).y > rest.y + 1, 'press moves the chip down');
    await mouse('mouseReleased', rest.x, rest.y + rest.height / 2);

    for (const id of ['t-link', 't-chip', 't-key', 't-quiet']) {
      await mouse('mouseMoved', 5, 500);
      await sleep(400);
      const { x, y } = await box(id);
      const edge = id === 't-link' || id === 't-chip' ? y - 1 : y + 1; // a chip is 2 px higher under the pointer
      await p.evaluate(`window.clicks = {}`);
      await mouse('mouseMoved', x, y + 1);
      await sleep(400);
      await mouse('mouseMoved', x, edge);
      await mouse('mousePressed', x, edge, 1);
      await sleep(400);
      await mouse('mouseReleased', x, edge);
      assert.equal(await p.evaluate(`window.clicks['${id}'] ?? 0`), 1, `${id}: click on the top edge`);
    }

    await browser.send('Emulation.setEmulatedMedia', { features: [{ name: 'prefers-reduced-motion', value: 'reduce' }] }, p.sessionId);
    assert.deepEqual(await p.evaluate(`['#t-link', '#t-chip', '#t-key', '#t-quiet', '#filter-pane-toggle']
      .filter((s) => getComputedStyle(document.querySelector(s)).transitionDuration !== '0s')`), [], 'no transition with reduced motion');
  } finally {
    await browser.send('Emulation.setEmulatedMedia', { features: [{ name: 'prefers-reduced-motion', value: 'no-preference' }] }, p.sessionId);
    await browser.send('Emulation.clearDeviceMetricsOverride', {}, p.sessionId);
  }
});

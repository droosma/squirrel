// App update check against the REAL web host (D44). The host serves a temp copy of web/ (Web:Root), so the test can
// change a served file and restart the host, like a deploy. Checks:
// - path A: a new version that is ready at startup, before any interaction, activates and reloads the page at once;
// - no mixed versions (BUG-6): a page loaded after a deploy, before the new version activates, gets the old HTML with
//   the old JS. No page load mixes the HTML and the JS of two versions;
// - a share stored while the host is down survives the update and syncs after login;
// - path B: after an interaction, a bar offers Reload; the new version also activates when the page is hidden;
// - an app that comes back (focus) after a deploy is offered the new version within a minute (#944);
// - drafts: typed note and tags survive a forced reload, on the note page and in the list's edit form.
// Run: dotnet build src/Squirrel.Api.Web, then cd web && npm run check:install.
import { after, before, test } from 'node:test';
import assert from 'node:assert/strict';
import { appendFile, cp, mkdtemp, readFile, rm, writeFile } from 'node:fs/promises';
import { tmpdir } from 'node:os';
import { join } from 'node:path';
import { fileURLToPath } from 'node:url';
import { launch } from './browser.mjs';
import { freePort, startHost } from './host.mjs';

const js = (value) => JSON.stringify(value);
const sleep = (ms) => new Promise((resolve) => setTimeout(resolve, ms));
let temp;
let root;
let base;
let host;
let browser;
let p;
let shareId;
const workerErrors = [];
const workerStates = []; // what each worker did and when, for the report of a failed switch (#714)
let appWorker; // the last reported state of the app's own worker

async function start() {
  host = await startHost(base, { Web__Root: root, DataProtection__KeysPath: join(temp, 'keys') });
}

async function version() {
  return (await (await fetch(`${base}/version.json`)).json()).version;
}

/** The page, its registration and the worker states: why the new version did not take over (#714). */
async function switchReport() {
  const page = await p.evaluate(`navigator.serviceWorker.getRegistration().then(async (r) => ({
    href: location.href, ready: document.readyState, controller: navigator.serviceWorker.controller?.state,
    active: r?.active?.state, waiting: r?.waiting?.state ?? null, installing: r?.installing?.state ?? null,
    caches: await caches.keys(), loads: localStorage.getItem('${LOADS}'),
    requests: performance.getEntriesByType('resource').map((e) => [e.name.slice(location.origin.length), Math.round(e.startTime), Math.round(e.responseEnd)]),
  }))`).catch((err) => err.message);
  return `page at failure: ${JSON.stringify(page)}\nworker states:\n${workerStates.join('\n')}`;
}

/**
 * A new version: one more line in list.js (data-build) and a meta tag in index.html, so the page shows which version
 * of its JS and of its HTML runs.
 */
async function deploy(build) {
  const stopping = Date.now();
  await host.stop();
  // #721: an open page holds /api/live; the host closes it and does not wait for its 30 s shutdown timeout.
  assert.ok(Date.now() - stopping < 10000, `the host took ${Date.now() - stopping} ms to stop`);
  await appendFile(join(root, 'list.js'), `\ndocument.documentElement.dataset.build = ${js(build)};\n`);
  const index = join(root, 'index.html');
  const html = (await readFile(index, 'utf8')).replace(/\s*<meta name="build"[^>]*>/, '');
  await writeFile(index, html.replace('</head>', `  <meta name="build" content="${build}">\n</head>`));
  await start();
}

/**
 * Installs the new version and waits until it is waiting, on a page that does not run lib/update.js (/version.json).
 * The next page load then starts with a new version ready: the path A condition. The install time of a freshly started
 * host is then not part of the check.
 * The decision rules have unit tests (tests/update.test.js).
 */
async function installNewVersion(v) {
  await navigate(`${base}/version.json`);
  await p.waitFor(`location.pathname === '/version.json' && document.readyState === 'complete'`, { what: 'version page' });
  await p.waitFor(`navigator.serviceWorker.getRegistration().then(async (r) => {
    if (!r.waiting && !r.installing) await r.update().catch(() => {});
    return r.waiting !== null && (await caches.keys()).includes(${js(`squirrel-${v}`)});
  })`, { timeout: 30000, what: 'new version installed and waiting' });
}

const build = () => p.evaluate(`document.documentElement.dataset.build ?? null`);

// Every load of the list page records the version of its HTML (meta tag) and of its JS (data-build) in localStorage.
// DOMContentLoaded fires after the module scripts ran, so list.js has set data-build by then.
const LOADS = 'squirrel-test-loads';
const RECORD_LOADS = `addEventListener('DOMContentLoaded', () => {
  if (location.pathname !== '/' && location.pathname !== '/index.html') return;
  const loads = JSON.parse(localStorage.getItem('${LOADS}') ?? '[]');
  loads.push({ html: document.querySelector('meta[name=build]')?.content ?? null, js: document.documentElement.dataset.build ?? null });
  localStorage.setItem('${LOADS}', JSON.stringify(loads));
});`;
const loads = async () => JSON.parse(await p.evaluate(`localStorage.getItem('${LOADS}') ?? '[]'`));
// The shell caches only: the art cache (squirrel-art-<n>) stays through updates on purpose.
const cacheNames = async () => (await p.evaluate(`caches.keys()`)).filter((name) => !name.startsWith('squirrel-art-'));

// An expression that reads one IndexedDB value like the app does (database "squirrel"). null when absent.
function idbGet(storeName, key) {
  return `new Promise((resolve, reject) => {
    const r = indexedDB.open('squirrel');
    r.onerror = () => reject(r.error);
    r.onsuccess = () => {
      const req = r.result.transaction(${js(storeName)}).objectStore(${js(storeName)}).get(${js(key)});
      req.onsuccess = () => { r.result.close(); resolve(req.result ?? null); };
      req.onerror = () => reject(req.error);
    };
  })`;
}

const idb = (storeName, key) => p.evaluate(idbGet(storeName, key));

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
  await p.waitFor(`location.pathname === '/note.html' && !document.getElementById('share').hidden`, { what: 'note page', timeout: 15000 });
  return p.evaluate(`new URLSearchParams(location.search).get('id')`);
}

async function navigate(url) {
  await browser.send('Page.navigate', { url }, p.sessionId);
}

async function reload() {
  await p.evaluate(`window.__oldPage = true`);
  await browser.send('Page.reload', {}, p.sessionId);
  await p.waitFor(`!window.__oldPage && document.readyState === 'complete'`, { what: 'reload' });
}

before(async () => {
  temp = await mkdtemp(join(tmpdir(), 'squirrel-update-'));
  root = join(temp, 'web');
  const web = fileURLToPath(new URL('..', import.meta.url));
  await cp(web, root, { recursive: true, filter: (src) => !src.includes('node_modules') });
  base = `http://127.0.0.1:${await freePort()}`;
  await start();
  browser = await launch({ extraArgs: process.env.CI ? ['--no-sandbox'] : [] });
  browser.onEvent((msg) => {
    if (msg.method === 'ServiceWorker.workerVersionUpdated') {
      for (const v of msg.params.versions) {
        workerStates.push(`${Date.now()} ${v.versionId} ${v.status}/${v.runningStatus} clients=${v.controlledClients?.length ?? 0}`);
        if (v.scriptURL.startsWith(base) && v.status === 'activated') appWorker = v;
      }
    }
    if (msg.method === 'ServiceWorker.workerErrorReported') workerErrors.push(msg.params.errorMessage);
  });
  p = await browser.newPage();
  await browser.send('ServiceWorker.enable', {}, p.sessionId);
  await browser.send('Page.enable', {}, p.sessionId);
  await browser.send('Page.addScriptToEvaluateOnNewDocument', { source: RECORD_LOADS }, p.sessionId);
});

after(async () => {
  await browser?.close();
  await host?.stop();
  if (temp) await rm(temp, { recursive: true, force: true, maxRetries: 5, retryDelay: 200 });
});

test('version 1 installs; a share made while the host is down is saved on the device', async () => {
  await p.goto(`${base}/index.html`);
  await p.waitFor(`navigator.serviceWorker.controller !== null`, { timeout: 20000, what: 'first install controls the page' });
  assert.deepEqual(await cacheNames(), [`squirrel-${await version()}`]);

  await host.stop(); // offline: connection refused
  shareId = await share({ title: 'Offline share', text: 'https://offline.example/a', url: '' });
  await p.type('#note', 'kept over the update');
  await p.evaluate(`document.getElementById('save').click()`);
  await p.waitFor(`document.getElementById('status').textContent === 'Saved on this device. It syncs when you are online.'`, { what: 'offline status' });
  assert.equal((await idb('captures', shareId)).state, 'pending-sync');
});

test('path A: after a deploy, the new version activates at startup without user action and the page shows it', async () => {
  const before = (await cacheNames())[0];
  await p.evaluate(`localStorage.removeItem('${LOADS}')`);
  await deploy('v2');
  const v2 = await version();
  assert.notEqual(`squirrel-${v2}`, before);
  await installNewVersion(v2);

  await navigate(`${base}/index.html`);
  // list.js with data-build comes only from the new version's cache, so this proves the new worker controls the page.
  // Before the static network routes in sw.js, a page request during the switch restarted the old worker and Chromium
  // then held the activation until that worker stopped again (about 30 s): this wait timed out in about 1 of 3 CI runs.
  await p.waitFor(`document.documentElement.dataset.build === 'v2'`, { timeout: 20000, what: 'new version active after reload' })
    .catch(async (err) => { throw new Error(`${err.message}\n${await switchReport()}`); });
  assert.deepEqual(await cacheNames(), [`squirrel-${v2}`], 'activate deletes the old cache');
  // BUG-6: the first load after the deploy ran on the old version: old HTML with old JS, not new HTML with old JS.
  assert.deepEqual(await loads(), [{ html: null, js: null }, { html: 'v2', js: 'v2' }]);
  // Not logged in: the sync got 401, so the share is still on the device after the update.
  assert.equal((await idb('captures', shareId))?.state, 'pending-sync');
});

test('the pending share syncs after login', async () => {
  await navigate(`${base}/.auth/login/aad`); // fake login (Development), then back to /
  await p.waitFor(`location.pathname === '/' && document.readyState === 'complete'`, { what: 'login' });
  await p.waitFor(`fetch('/.auth/me').then((r) => r.json()).then((b) => b.clientPrincipal !== null)`, { what: 'logged in' });
  await p.evaluate(`navigator.serviceWorker.ready.then((r) => r.active.postMessage({ type: 'sync' }))`);
  await p.waitFor(`fetch('/api/captures').then((r) => r.json()).then((b) => b.items.some((i) => i.id === ${js(shareId)} && i.note === 'kept over the update'))`,
    { timeout: 15000, what: 'share on the server' });
  assert.equal(await idb('captures', shareId), null, 'synced records leave the device');
});

test('path B: after an interaction, the new version waits and activates when the page is hidden', async () => {
  await p.goto(`${base}/index.html`);
  await p.type('input[name=q]', 'typing'); // an interaction
  await p.evaluate(`window.__oldPage = true`);
  await deploy('v3');

  // The page checks for updates when it becomes visible again.
  await p.evaluate(`document.dispatchEvent(new Event('visibilitychange'))`);
  await p.waitFor(`navigator.serviceWorker.getRegistration().then((r) => r.waiting !== null)`, { timeout: 20000, what: 'new version waiting' });
  await sleep(1000);
  assert.equal(await p.evaluate(`window.__oldPage === true`), true, 'no reload while the user is on the page');
  assert.equal(await p.evaluate(`document.querySelectorAll('.update-bar[role=status]').length`), 1, 'one Update ready bar');
  assert.equal(await build(), 'v2');

  await p.evaluate(`Object.defineProperty(document, 'visibilityState', { configurable: true, get: () => 'hidden' });
    document.dispatchEvent(new Event('visibilitychange'))`);
  await p.waitFor(`!window.__oldPage && document.documentElement.dataset.build === 'v3'`, { timeout: 20000, what: 'reload into v3 on hide' });
  assert.deepEqual(await cacheNames(), [`squirrel-${await version()}`]);
  const all = await loads();
  assert.deepEqual(all.filter((load) => load.html !== load.js), [], 'no page load mixes the HTML and the JS of two versions');
  assert.deepEqual(all.at(-1), { html: 'v3', js: 'v3' });
});

test('note page: typed note and tags survive a forced reload; save clears the draft', async () => {
  await p.goto(`${base}/index.html`);
  const id = await share({ title: 'Draft share', text: 'https://draft.example/a', url: '' });
  await p.type('#note', 'half typed');
  await p.type('.tag-input', 'alpha,bet');
  await p.waitFor(`document.querySelector('.chips.chosen').textContent.includes('alpha')`, { what: 'tag chip' });
  await p.waitFor(`${idbGet('kv', `draft:note:${id}`)}.then((d) => d?.tagInput === 'bet')`, { what: 'draft saved' });

  await reload();
  await p.waitFor(`!document.getElementById('share').hidden`, { what: 'note page after reload' });
  assert.equal(await p.evaluate(`document.getElementById('note').value`), 'half typed');
  assert.equal(await p.evaluate(`document.querySelector('.tag-input').value`), 'bet');
  assert.match(await p.evaluate(`document.querySelector('.chips.chosen').textContent`), /alpha/);

  await p.evaluate(`document.getElementById('save').click()`);
  await p.waitFor(`document.getElementById('status').textContent === 'Saved and synced.'`, { timeout: 15000, what: 'saved' });
  assert.equal(await idb('kv', `draft:note:${id}`), null, 'draft cleared after save');
  shareId = id;
});

test('list edit form: typed input survives a forced reload; cancel clears the draft', async () => {
  await p.goto(`${base}/index.html`);
  const item = `[...document.querySelectorAll('#server-list .item')].find((li) => li.querySelector('h3').textContent === 'Draft share')`;
  await p.waitFor(`Boolean(${item})`, { what: 'synced item in the list' });
  await p.evaluate(`[...${item}.querySelectorAll('button')].find((b) => b.textContent === 'Edit').click()`);
  await p.waitFor(`document.querySelector('.edit-form textarea') !== null`, { what: 'edit form' });
  await p.evaluate(`document.querySelector('.edit-form textarea').select()`);
  await browser.send('Input.insertText', { text: 'edited later' }, p.sessionId);
  await p.waitFor(`${idbGet('kv', `draft:edit:${shareId}`)}.then((d) => d?.note === 'edited later')`, { what: 'edit draft saved' });

  await reload();
  await p.waitFor(`document.querySelector('.edit-form textarea')?.value === 'edited later'`, { what: 'edit form restored' });
  await p.evaluate(`[...document.querySelectorAll('.edit-form button')].find((b) => b.textContent === 'Cancel').click()`);
  await p.waitFor(`${idbGet('kv', `draft:edit:${shareId}`)}.then((d) => d === null)`, { what: 'edit draft cleared' });
  // A failed Background Sync run rejects on purpose (the browser retries it), while the host was down.
  const errors = workerErrors.filter((e) => e.sourceURL?.startsWith(base) && !e.errorMessage.includes('retry later'));
  assert.deepEqual(errors, [], 'service worker errors');
});

test('Update ready bar: Reload on the note page runs the new version and keeps the draft', async () => {
  await p.goto(`${base}/index.html`);
  await share({ title: 'Bar share', text: 'https://bar.example/a', url: '' });
  await p.type('#note', 'typed before the bar'); // an interaction
  await deploy('v4');
  await p.evaluate(`document.dispatchEvent(new Event('visibilitychange'))`);
  await p.waitFor(`document.querySelector('.update-bar button') !== null`, { timeout: 20000, what: 'update bar' });
  assert.equal(await p.evaluate(`document.querySelector('.update-bar').textContent`), 'A new version of Squirrel is ready.Reload');
  if (process.env.SHOT) { // optional: SHOT=<prefix> saves phone-width light and dark screenshots as PR proof
    await browser.send('Emulation.setDeviceMetricsOverride', { width: 390, height: 640, deviceScaleFactor: 2, mobile: true }, p.sessionId);
    for (const scheme of ['light', 'dark']) {
      await browser.send('Emulation.setEmulatedMedia', { features: [{ name: 'prefers-color-scheme', value: scheme }] }, p.sessionId);
      const data = await browser.send('Page.captureScreenshot', {}, p.sessionId);
      await writeFile(`${process.env.SHOT}-update-bar-${scheme}.png`, Buffer.from(data.data, 'base64'));
    }
  }
  await p.evaluate(`window.__oldPage = true; document.querySelector('.update-bar button').click()`);
  await p.waitFor(`!window.__oldPage && document.documentElement.dataset.build === undefined && document.getElementById('note')?.value === 'typed before the bar'`, { timeout: 20000, what: 'reload with draft' });
  assert.equal(await p.evaluate(`document.querySelector('.update-bar')`), null);
  await p.goto(`${base}/index.html`);
  assert.equal(await build(), 'v4');
});

test('a focus after a deploy offers the new version within a minute, also right after a check', async () => {
  await p.goto(`${base}/version.json`); // the list page is open: a goto to the same URL does not wait for the new load
  await p.goto(`${base}/index.html`);
  await p.type('input[name=q]', 'typing'); // an interaction: the bar, not a reload
  await sleep(5000); // past the registration and Chrome's own check after a page load: only the page can find the deploy
  await p.evaluate(`window.dispatchEvent(new Event('focus'))`); // a check now: the next one must wait for the minute
  await sleep(1000);
  await deploy('v5');
  const focused = Date.now();
  await p.evaluate(`window.dispatchEvent(new Event('focus'))`);
  await p.waitFor(`document.querySelector('.update-bar button') !== null`, { timeout: 70000, what: 'update bar' });
  assert.ok(Date.now() - focused <= 65000, `offered after ${Date.now() - focused} ms`);
});

// D53: Chromium stops the old worker to activate the new one. A request that starts it again holds the new version back.
test('a cached file is served without starting a stopped worker', async () => {
  await p.goto(`${base}/index.html`);
  await p.evaluate(`fetch('/art/1/wood.webp').then((r) => r.blob()).then(() => true)`);
  await p.waitFor(`caches.match('/art/1/wood.webp').then(Boolean)`, { what: 'picture in the art cache' });
  await p.goto(`${base}/version.json`); // a page that runs no app code, so nothing else talks to the worker
  await browser.send('ServiceWorker.stopAllWorkers', {}, p.sessionId);
  for (let i = 0; appWorker.runningStatus !== 'stopped' && i < 100; i++) await sleep(50);
  assert.equal(appWorker.runningStatus, 'stopped');

  const from = workerStates.length;
  const paths = ['/app.css', '/lib/update.js', '/fonts/fraunces-400-italic.woff2', '/art/1/wood.webp'];
  await host.stop(); // no network: only a cache can answer, a miss does not fall back to a new file of the host
  // 'no-store': the HTTP cache must not answer either.
  assert.deepEqual(await p.evaluate(`Promise.all(${js(paths)}.map((path) =>
    fetch(path, { cache: 'no-store' }).then((r) => r.status, (err) => path + ': ' + err.message)))`), [200, 200, 200, 200]);
  await sleep(500); // the worker reports arrive after the responses
  assert.deepEqual(workerStates.slice(from).filter((state) => /\/(starting|running) /.test(state)), [], 'the worker stays stopped');
});

test('a cached file does not reach a running worker; a missing picture comes back into the art cache', async () => {
  await host.stop(); // the test before stopped it, unless that test failed early
  await start();
  await p.goto(`${base}/index.html`);
  await p.waitFor(`caches.match('/art/1/wood.webp').then(Boolean)`, { what: 'picture in the art cache' });
  const paths = ['/app.css', '/lib/update.js', '/fonts/fraunces-400-italic.woff2', '/art/1/wood.webp'];
  const sources = new Map();
  let recording = true;
  browser.onEvent((msg) => {
    if (!recording || msg.sessionId !== p.sessionId || msg.method !== 'Network.responseReceived') return;
    const { url, serviceWorkerRouterInfo } = msg.params.response;
    const path = url.slice(base.length);
    if (msg.params.type === 'Fetch' && paths.includes(path)) sources.set(path, serviceWorkerRouterInfo?.actualSourceType ?? 'fetch-event');
  });
  await browser.send('Network.enable', {}, p.sessionId);
  await p.evaluate(`Promise.all(${js(paths)}.map((path) => fetch(path, { cache: 'no-store' }).then((r) => r.blob()).then(() => true)))`);
  await sleep(500);
  recording = false;
  assert.deepEqual(Object.fromEntries(sources), Object.fromEntries(paths.map((path) => [path, 'cache'])));

  await p.evaluate(`caches.open('squirrel-art-1').then((c) => c.delete('/art/1/wood.webp'))`);
  await p.evaluate(`fetch('/art/1/wood.webp').then((r) => r.blob()).then(() => true)`);
  await p.waitFor(`caches.match('/art/1/wood.webp').then(Boolean)`, { what: 'picture back in the art cache' });
});

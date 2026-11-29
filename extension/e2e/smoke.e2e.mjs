// Smoke test: loads the unpacked extension in headless Edge (or Chrome) and saves a page through
// the real popup against the mock API, with a SameSite=Lax HttpOnly session cookie and no CORS headers.
// Run: cd extension && npm run e2e. Not part of `npm test`, because it needs a browser.
//
// The test uses a copy of the extension with two test-only changes to the manifest:
// host_permissions for the mock origin (the real extension asks for it in the options page, which needs a click)
// and an empty background worker (so the test can find the extension id). The test calls chrome.* APIs
// from the extension's options page, because an idle worker can stop between calls.
import { after, before, test } from 'node:test';
import assert from 'node:assert/strict';
import { cp, mkdtemp, readFile, rm, writeFile } from 'node:fs/promises';
import { tmpdir } from 'node:os';
import { join } from 'node:path';
import { fileURLToPath } from 'node:url';
import { launch } from '../../web/e2e/browser.mjs';
import { createMockApi } from '../../web/e2e/mock-api.mjs';

const EXTENSION = fileURLToPath(new URL('..', import.meta.url));
const sleep = (ms) => new Promise((resolve) => setTimeout(resolve, ms));

let mock;
let base;
let browser;
let dir;
let ext; // the options page: an extension page that stays open

async function until(fn, what, timeout = 10000) {
  const end = Date.now() + timeout;
  while (Date.now() < end) {
    const value = await fn();
    if (value) return value;
    await sleep(150);
  }
  throw new Error(`Timed out waiting for: ${what}`);
}

const targets = async () => (await browser.send('Target.getTargets')).targetInfos;

/** Opens the real popup for the active tab with chrome.action.openPopup() and attaches to it. */
async function openPopup(tab) {
  await until(async () => !(await targets()).some((t) => t.url.endsWith('/popup.html')), 'the previous popup to close');
  await browser.send('Target.activateTarget', { targetId: tab.targetId });
  await tab.evaluate('document.title'); // make sure the tab is ready
  await ext.evaluate('chrome.action.openPopup()');
  const info = await until(async () => (await targets()).find((t) => t.url.endsWith('/popup.html')), 'popup target');
  return browser.attach(info.targetId);
}

before(async () => {
  mock = createMockApi();
  base = await mock.listen();
  mock.state.requireCookie = true;
  mock.seed([{ id: 's1', url: 'http://127.0.0.1/rust', title: 'Seed', tags: ['rust', 'tools'] }]);

  dir = await mkdtemp(join(tmpdir(), 'squirrel-ext-'));
  await cp(EXTENSION, dir, { recursive: true, filter: (src) => !/[\\/](e2e|tests|tools|node_modules)$/.test(src) });
  const manifest = JSON.parse(await readFile(join(dir, 'manifest.json'), 'utf8'));
  manifest.host_permissions = [`${base}/*`];
  manifest.background = { service_worker: 'smoke-bg.js' };
  await writeFile(join(dir, 'manifest.json'), JSON.stringify(manifest));
  await writeFile(join(dir, 'smoke-bg.js'), '// test-only background worker\n');

  browser = await launch({
    extraArgs: [`--load-extension=${dir}`, `--disable-extensions-except=${dir}`, '--disable-features=DisableLoadExtensionCommandLineSwitch'],
  });
  const info = await until(async () => (await targets()).find((t) => t.type === 'service_worker' && t.url.endsWith('/smoke-bg.js')), 'extension worker', 15000);
  ext = await browser.newPage(new URL('options.html', info.url).href);
  await ext.waitFor(`typeof chrome !== 'undefined' && document.readyState === 'complete'`, { what: 'options page' });
  await ext.evaluate(`chrome.storage.sync.set({ origin: ${JSON.stringify(base)} })`);
});

after(async () => {
  await browser?.close();
  await mock?.close();
  if (dir) await rm(dir, { recursive: true, force: true, maxRetries: 5, retryDelay: 200 });
});

test('popup: preview from page metadata, tag chips, save; the POST carries the session cookie', async () => {
  const login = await browser.newPage(`${base}/__mock/login`); // first-party login sets squirrel.auth (SameSite=Lax)
  await login.waitFor(`document.title === 'logged in'`);
  const article = await browser.newPage(`${base}/__mock/article?utm_source=x`);
  await article.waitFor(`document.readyState === 'complete'`);

  const popup = await openPopup(article);
  await popup.waitFor(`!document.getElementById('capture').hidden`, { what: 'capture form' });
  assert.equal(await popup.evaluate(`document.getElementById('title').textContent`), 'An article about Rust');
  assert.equal(await popup.evaluate(`document.getElementById('description').textContent`), 'Why ownership matters.');
  await popup.waitFor(`[...document.querySelectorAll('.chips.suggestions button')].some((b) => b.textContent === '+ rust')`, { what: 'suggestions from GET /api/tags' });
  await popup.evaluate(`[...document.querySelectorAll('.chips.suggestions button')].find((b) => b.textContent === '+ rust').click()`);
  await popup.evaluate(`document.querySelector('.tag-help-toggle').click()`);
  assert.match(await popup.evaluate(`document.querySelector('.tag-help').hidden ? '' : document.querySelector('.tag-help').textContent`), /Enter or comma/);
  await popup.type('.tag-input', 'Ownership');
  await popup.press('Enter');
  await popup.type('#note', 'desk note');
  if (process.env.SHOT_DIR) { // optional: a screenshot of the popup for a visual check
    const { data } = await browser.send('Page.captureScreenshot', { format: 'png' }, popup.sessionId);
    await writeFile(join(process.env.SHOT_DIR, 'popup.png'), Buffer.from(data, 'base64'));
  }
  await popup.evaluate(`document.getElementById('capture').requestSubmit()`);

  const post = await until(() => mock.state.requests.find((r) => r.method === 'POST' && r.body?.client === 'extension/1'), 'POST from the popup');
  assert.equal(post.cookie, true, 'the SameSite=Lax session cookie was sent');
  assert.match(post.origin ?? '', /^chrome-extension:\/\//);
  const { body } = post;
  assert.equal(body.schemaVersion, 2);
  assert.equal(body.url, `${base}/__mock/article`, 'canonical URL on the same host');
  assert.equal(body.title, 'An article about Rust');
  assert.equal(body.text, 'Why ownership matters.');
  assert.equal(body.note, 'desk note');
  assert.deepEqual(body.tags, ['rust', 'ownership']);
  assert.equal(mock.state.items.get(body.id)?.client, 'extension/1');
});

test('popup: without a session it shows "Log in", keeps the capture, and sends it after login', async () => {
  await browser.send('Storage.clearCookies');
  const article = await browser.newPage(`${base}/__mock/article?second=1`);
  await article.waitFor(`document.readyState === 'complete'`);
  let popup = await openPopup(article);
  await popup.waitFor(`!document.getElementById('capture').hidden`, { what: 'capture form' });
  await popup.type('#note', 'kept while logged out');
  await popup.evaluate(`document.getElementById('capture').requestSubmit()`);
  await popup.waitFor(`!document.getElementById('login').hidden && document.getElementById('status').textContent.includes('log in')`, { what: 'login prompt' });
  const pending = await ext.evaluate(`chrome.storage.local.get('pending').then((v) => Object.values(v.pending ?? {}))`);
  assert.equal(pending.length, 1);
  assert.equal(pending[0].note, 'kept while logged out');
  await popup.close().catch(() => {});

  const login = await browser.newPage(`${base}/__mock/login`);
  await login.waitFor(`document.title === 'logged in'`);
  popup = await openPopup(article);
  await until(() => mock.state.items.has(pending[0].id), 'pending capture sent after login');
  await popup.waitFor(`!document.getElementById('capture').hidden`);
  assert.deepEqual(await ext.evaluate(`chrome.storage.local.get('pending').then((v) => v.pending)`), {});
});

import { test } from 'node:test';
import assert from 'node:assert/strict';
import { chmodSync, mkdtempSync, rmSync, writeFileSync } from 'node:fs';
import { tmpdir } from 'node:os';
import { join } from 'node:path';
import { launch, page } from '../e2e/browser.mjs';

// A false Chrome on the DevTools pipe. It reports the lost script only to a session with the Network domain on.
const FALSE_CHROME = `#!${process.execPath}
const fs = require('node:fs');
const out = (message) => fs.writeSync(4, JSON.stringify(message) + '\\0');
const enabled = new Set(), lost = new Set(), stale = new Set(), navigated = new Set();
let text = '';
require('node:net').Socket({ fd: 3 }).on('data', (chunk) => {
  const parts = (text + chunk).split('\\0');
  text = parts.pop();
  for (const { id, method, params, sessionId } of parts.map((part) => JSON.parse(part))) {
    let result = {};
    if (method === 'Target.createTarget') result = { targetId: params.url === 'about:blank' ? 'new' : 'too-early' };
    if (method === 'Target.getTargetInfo') result = { targetInfo: { type: params.targetId === 'worker' ? 'service_worker' : 'page' } };
    if (method === 'Page.navigate' && enabled.has(sessionId)) navigated.add(sessionId);
    if (method === 'Target.attachToTarget') result = { sessionId: params.targetId };
    if (method === 'Network.enable') enabled.add(sessionId);
    if (method === 'Page.reload') stale.delete(sessionId);
    if (method === 'Runtime.evaluate') {
      if (enabled.has(sessionId) && !lost.has(sessionId)) {
        lost.add(sessionId);
        out({ method: 'Network.loadingFailed', sessionId, params: { errorText: 'net::ERR_NETWORK_CHANGED', type: 'Script' } });
      }
      if (params.expression === 'window.squirrelLost = true') stale.add(sessionId);
      let value = true;
      if (params.expression === '!window.squirrelLost') value = !stale.has(sessionId);
      if (params.expression === 'navigated') value = navigated.has(sessionId);
      result = { result: { value } };
    }
    out({ id, result });
    if (method === 'Browser.close') process.exit(0);
  }
});
`;

async function falseBrowser(t) {
  const dir = mkdtempSync(join(tmpdir(), 'false-chrome-'));
  const exe = join(dir, 'chrome.cjs');
  writeFileSync(exe, FALSE_CHROME);
  chmodSync(exe, 0o755);
  const browser = await launch({ exe, pipe: true });
  t.after(async () => {
    await browser.close();
    rmSync(dir, { recursive: true, force: true });
  });
  return browser;
}

test('a new page and an attached page hear of a lost part from the browser and load again', { skip: process.platform === 'win32' && 'the false Chrome is a script with a shebang' }, async (t) => {
  const warn = t.mock.method(console, 'warn', () => {});
  const browser = await falseBrowser(t);
  await (await browser.newPage()).waitFor('ready');
  assert.equal(warn.mock.callCount(), 1);
  await (await browser.attach('popup')).waitFor('ready');
  assert.equal(warn.mock.callCount(), 2);
  await (await browser.attach('worker')).waitFor('ready');
  assert.equal(warn.mock.callCount(), 2);
});

test('a new page with an address navigates after it hears of lost parts', { skip: process.platform === 'win32' && 'the false Chrome is a script with a shebang' }, async (t) => {
  const browser = await falseBrowser(t);
  t.mock.method(console, 'warn', () => {});
  await (await browser.newPage('http://squirrel.test/')).waitFor('navigated', { timeout: 2000 });
});

function fakePage({ throwsUntilReload = false, ready = () => true, reloadMs = 0 } = {}) {
  const sent = [];
  let listener;
  let stale = false;
  const send = async (method, params) => {
    sent.push(method);
    if (method === 'Page.reload') {
      await new Promise((resolve) => setTimeout(resolve, reloadMs));
      stale = false;
    }
    if (throwsUntilReload && params.expression === 'ready' && !sent.includes('Page.reload')) throw new Error('no element');
    if (params.expression === 'window.squirrelLost = true') stale = true;
    let value = true;
    if (params.expression === '!window.squirrelLost') value = !stale;
    if (params.expression === 'ready') value = ready(sent.includes('Page.reload'));
    return { result: { value } };
  };
  const p = page(send, 'session', 'target', (fn) => { listener = fn; });
  const emit = (method, params, sessionId = 'session') => listener({ method, sessionId, params });
  const fail = (errorText, type = 'Script', sessionId = 'session', requestId = 'lost') => emit('Network.loadingFailed', { errorText, type, requestId }, sessionId);
  return { p, emit, fail, reloads: () => sent.filter((method) => method === 'Page.reload').length };
}

test('a page that lost a part to a network change loads again before a wait takes its answer', async () => {
  for (const type of ['Document', 'Script', 'Stylesheet']) {
    const { p, fail, reloads } = fakePage();
    fail('net::ERR_NETWORK_CHANGED', type);
    await p.waitFor('ready');
    assert.equal(reloads(), 1, type);
    await p.waitFor('ready');
    assert.equal(reloads(), 1, type);
  }
});

test('a page that lost a part loads again also when the wait cannot read it', async () => {
  const { p, fail, reloads } = fakePage({ throwsUntilReload: true });
  fail('net::ERR_NETWORK_CHANGED');
  await p.waitFor('ready', { timeout: 2000 });
  assert.equal(reloads(), 1);
});

test('a lost fetch does not load the page again when the wait is satisfied', async () => {
  const { p, fail, reloads } = fakePage();
  fail('net::ERR_NETWORK_CHANGED', 'Fetch');
  await p.waitFor('ready');
  assert.equal(reloads(), 0);
});

test('a lost fetch gives the page a time to get the data by itself', async () => {
  let polls = 0;
  const { p, fail, reloads } = fakePage({ ready: () => ++polls > 2 });
  fail('net::ERR_NETWORK_CHANGED', 'Fetch');
  await p.waitFor('ready', { timeout: 2000 });
  assert.equal(reloads(), 0);
});

test('a lost fetch loads the page again when the data does not come', async (t) => {
  t.mock.method(console, 'warn', () => {});
  const { p, fail, reloads } = fakePage({ ready: (reloaded) => reloaded });
  fail('net::ERR_NETWORK_CHANGED', 'Fetch');
  await p.waitFor('ready', { timeout: 1000 });
  assert.equal(reloads(), 1);
});

function loseFetch({ emit, fail }, url) {
  emit('Network.requestWillBeSent', { requestId: 'first', request: { url } });
  fail('net::ERR_NETWORK_CHANGED', 'Fetch', 'session', 'first');
}

function finishFetch({ emit }, url) {
  emit('Network.requestWillBeSent', { requestId: 'later', request: { url } });
  emit('Network.loadingFinished', { requestId: 'later' });
}

function slowPage() {
  const ready = Date.now() + 700;
  return fakePage({ ready: () => Date.now() >= ready });
}

test('a later good fetch of the same address repairs a lost fetch', async () => {
  const fake = slowPage();
  loseFetch(fake, '/api/items');
  finishFetch(fake, '/api/items');
  await fake.p.waitFor('ready', { timeout: 1000 });
  assert.equal(fake.reloads(), 0);
});

test('a good fetch of another address does not repair a lost fetch', async (t) => {
  t.mock.method(console, 'warn', () => {});
  const fake = slowPage();
  loseFetch(fake, '/api/items');
  finishFetch(fake, '/api/things');
  await fake.p.waitFor('ready', { timeout: 1000 });
  assert.equal(fake.reloads(), 1);
});

test('a new document repairs the losses of the page before it', async () => {
  const fake = slowPage();
  loseFetch(fake, '/api/items');
  fake.fail('net::ERR_NETWORK_CHANGED', 'Script');
  fake.emit('Network.responseReceived', { requestId: 'page', type: 'Document', frameId: 'target' });
  await fake.p.waitFor('ready', { timeout: 1000 });
  assert.equal(fake.reloads(), 0);
});

test('the document of a frame in the page does not repair a lost fetch', async (t) => {
  t.mock.method(console, 'warn', () => {});
  const fake = slowPage();
  loseFetch(fake, '/api/items');
  fake.emit('Network.responseReceived', { requestId: 'frame', type: 'Document', frameId: 'frame' });
  await fake.p.waitFor('ready', { timeout: 1000 });
  assert.equal(fake.reloads(), 1);
});

test('a wait reads the page once after a reload that took the rest of its time', async (t) => {
  t.mock.method(console, 'warn', () => {});
  const { p, fail } = fakePage({ ready: (reloaded) => reloaded, reloadMs: 300 });
  fail('net::ERR_NETWORK_CHANGED');
  assert.equal(await p.waitFor('ready', { timeout: 200 }), true);
});

test('a page that does not come back does not make a wait longer than its time', async (t) => {
  t.mock.method(console, 'warn', () => {});
  const send = async (method, params) => ({ result: { value: params.expression !== '!window.squirrelLost' } });
  let listener;
  const p = page(send, 'session', 'target', (fn) => { listener = fn; });
  listener({ method: 'Network.loadingFailed', sessionId: 'session', params: { errorText: 'net::ERR_NETWORK_CHANGED', type: 'Script' } });
  const began = Date.now();
  await assert.rejects(p.waitFor('ready', { timeout: 300 }), /the page that loads again/);
  assert.ok(Date.now() - began < 5000);
});

test('another failure, a picture, or another page does not load the page again', async () => {
  const { p, fail, reloads } = fakePage();
  fail('net::ERR_EMPTY_RESPONSE');
  fail('net::ERR_NETWORK_CHANGED', 'Image');
  fail('net::ERR_NETWORK_CHANGED', 'Script', 'other');
  await p.waitFor('ready');
  assert.equal(reloads(), 0);
});

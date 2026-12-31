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
const enabled = new Set(), lost = new Set(), stale = new Set();
let text = '';
require('node:net').Socket({ fd: 3 }).on('data', (chunk) => {
  const parts = (text + chunk).split('\\0');
  text = parts.pop();
  for (const { id, method, params, sessionId } of parts.map((part) => JSON.parse(part))) {
    let result = {};
    if (method === 'Target.createTarget') result = { targetId: 'new' };
    if (method === 'Target.attachToTarget') result = { sessionId: params.targetId };
    if (method === 'Network.enable') enabled.add(sessionId);
    if (method === 'Page.reload') stale.delete(sessionId);
    if (method === 'Runtime.evaluate') {
      if (enabled.has(sessionId) && !lost.has(sessionId)) {
        lost.add(sessionId);
        out({ method: 'Network.loadingFailed', sessionId, params: { errorText: 'net::ERR_NETWORK_CHANGED', type: 'Script' } });
      }
      if (params.expression === 'window.squirrelLost = true') stale.add(sessionId);
      result = { result: { value: params.expression === '!window.squirrelLost' ? !stale.has(sessionId) : true } };
    }
    out({ id, result });
    if (method === 'Browser.close') process.exit(0);
  }
});
`;

test('a new page and an attached page hear of a lost part from the browser and load again', { skip: process.platform === 'win32' && 'the false Chrome is a script with a shebang' }, async (t) => {
  const dir = mkdtempSync(join(tmpdir(), 'false-chrome-'));
  t.after(() => rmSync(dir, { recursive: true, force: true }));
  const exe = join(dir, 'chrome.cjs');
  writeFileSync(exe, FALSE_CHROME);
  chmodSync(exe, 0o755);
  const warn = t.mock.method(console, 'warn', () => {});
  const browser = await launch({ exe, pipe: true });
  t.after(() => browser.close());
  await (await browser.newPage()).waitFor('ready');
  assert.equal(warn.mock.callCount(), 1);
  await (await browser.attach('popup')).waitFor('ready');
  assert.equal(warn.mock.callCount(), 2);
});

function fakePage({ throwsUntilReload = false } = {}) {
  const sent = [];
  let listener;
  let stale = false;
  const send = async (method, params) => {
    sent.push(method);
    if (method === 'Page.reload') stale = false;
    if (throwsUntilReload && params.expression === 'ready' && !sent.includes('Page.reload')) throw new Error('no element');
    if (params.expression === 'window.squirrelLost = true') stale = true;
    return { result: { value: params.expression === '!window.squirrelLost' ? !stale : true } };
  };
  const p = page(send, 'session', 'target', (fn) => { listener = fn; });
  const fail = (errorText, type = 'Script', sessionId = 'session') => listener({ method: 'Network.loadingFailed', sessionId, params: { errorText, type } });
  return { p, fail, reloads: () => sent.filter((method) => method === 'Page.reload').length };
}

test('a page that lost a part to a network change loads again before a wait takes its answer', async () => {
  for (const type of ['Document', 'Script', 'Stylesheet', 'Fetch']) {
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

test('another failure, a picture, or another page does not load the page again', async () => {
  const { p, fail, reloads } = fakePage();
  fail('net::ERR_EMPTY_RESPONSE');
  fail('net::ERR_NETWORK_CHANGED', 'Image');
  fail('net::ERR_NETWORK_CHANGED', 'Script', 'other');
  await p.waitFor('ready');
  assert.equal(reloads(), 0);
});

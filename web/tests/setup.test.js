import { test } from 'node:test';
import assert from 'node:assert/strict';
import { applySettings, firstOpenStep, hasLogin, linkKey, nginxBlock, unlockFailure, wrongLogins } from '../lib/setup.js';

const server = (isSet) => ({ source: 'server', isSet });
const stored = { source: 'stored', isSet: true };

test('the first open step: passed in this tab or saved counts as done', () => {
  const settings = { publicAddress: server(true), 'github.clientId': server(false), 'github.clientSecret': server(false) };
  assert.equal(firstOpenStep(settings, new Set()), 'address');
  assert.equal(firstOpenStep(settings, new Set(['address'])), 'signin');
  const saved = { publicAddress: stored, 'github.clientId': stored, 'github.clientSecret': stored };
  assert.equal(firstOpenStep(saved, new Set()), 'claude');
  assert.equal(firstOpenStep(saved, new Set(['claude', 'media', 'check'])), 'finish');
});

test('the key of a link comes from the fragment only', () => {
  assert.equal(linkKey('#key=abc123'), 'abc123');
  assert.equal(linkKey('#key=%20ABC%20'), 'ABC');
  assert.equal(linkKey('#key='), '');
  for (const hash of ['', '#', '#abc123', '#keys=abc123']) assert.equal(linkKey(hash), null, hash);
});

test('a login needs a client id and a secret, typed or on the server', () => {
  assert.equal(hasLogin({}, {}), false);
  assert.equal(hasLogin({}, { 'github.clientId': 'a', 'github.clientSecret': ' ' }), false);
  assert.equal(hasLogin({ 'github.clientSecret': server(true) }, { 'github.clientId': 'a' }), true);
  assert.equal(hasLogin({}, { 'microsoft.clientId': 'a', 'microsoft.clientSecret': 'b' }), true);
});

test('only a login that the check calls wrong holds the step', () => {
  assert.deepEqual(wrongLogins({ github: 'wrong', microsoft: 'unreachable' }).map((l) => l.provider), ['github']);
  assert.deepEqual(wrongLogins({ github: 'valid' }), []);
  assert.deepEqual(wrongLogins({ microsoft: 'wrong' }).map((l) => l.provider), ['aad']);
});

test('the nginx block names this server and the host of the public address', () => {
  const block = nginxBlock('https://notes.example.org:8443', '192.168.1.20:8080');
  assert.match(block, /server_name notes\.example\.org;/);
  assert.match(block, /proxy_pass http:\/\/192\.168\.1\.20:8080;/);
  assert.match(block, /listen 8443 ssl;/);
  assert.match(block, /Host +\$http_host;\n[^]*X-Forwarded-Host +\$http_host;/);
  const plain = nginxBlock('https://notes.example.org', '192.168.1.20:8080');
  assert.match(plain, /listen 443 ssl;/);
  assert.match(plain, /X-Forwarded-Host +\$host;/);
});

test('a locked address shows the waiting time in whole minutes', () => {
  assert.equal(unlockFailure({ status: 429, retryAfter: 61 }), 'Too many wrong keys. Try again in 2 minutes.');
  assert.equal(unlockFailure({ status: 429, retryAfter: 5 }), 'Too many wrong keys. Try again in 1 minute.');
});

/** Runs applySettings against an apply that answers `status`, with the health answers in `health` (then the last one). */
async function apply(status, health) {
  const real = globalThis.fetch;
  globalThis.fetch = async () => ({ status, json: async () => ({}) });
  let time = 0;
  try {
    return await applySettings({
      probe: async () => (health.length > 1 ? health.shift() : health[0]),
      wait: async (ms) => { time += ms; },
      now: () => time,
    });
  } finally {
    globalThis.fetch = real;
  }
}

test('apply goes on after a restart or when nothing restarts, and stops when the host stays away', async () => {
  assert.equal((await apply(202, [true, false, true])).ok, true);
  assert.equal((await apply(202, [true])).ok, true);
  assert.equal((await apply(202, [true, false])).ok, false);
  assert.equal((await apply(409, [true])).ok, false);
});

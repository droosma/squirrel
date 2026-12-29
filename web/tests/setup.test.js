import { test } from 'node:test';
import assert from 'node:assert/strict';
import { applySettings, arrivedText, uploadFailure, firstOpenStep, hasLogin, linkKey, nginxBlock, unlockFailure, wrongLogins, publicCheckText, waitForProxy } from '../lib/setup.js';

const server = (isSet) => ({ source: 'server', isSet });
const stored = { source: 'stored', isSet: true };

test('the first open step: passed in this tab or saved counts as done', () => {
  const settings = { publicAddress: server(true), 'github.clientId': server(false), 'github.clientSecret': server(false) };
  assert.equal(firstOpenStep(settings, new Set()), 'start');
  assert.equal(firstOpenStep(settings, new Set(['start'])), 'address');
  assert.equal(firstOpenStep(settings, new Set(['start', 'address'])), 'signin');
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
  assert.deepEqual(wrongLogins({ microsoft: 'wrong' }).map((l) => [l.provider, l.field]), [['aad', 'microsoft.clientSecret']]);
  assert.deepEqual(wrongLogins({ microsoft: 'wrong-accounts' }).map((l) => [l.provider, l.field]), [['aad', 'microsoft.accounts']]);
  assert.match(wrongLogins({ microsoft: 'wrong-accounts' })[0].text, /Check the client id, and choose the same as/);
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
  assert.equal((await apply(202, [true, false])).down, true);
  assert.equal((await apply(202, [true])).down, false);
  assert.equal((await apply(409, [true])).ok, false);
});

test('the heading after an import counts links and people, and says less when the server could not count', () => {
  assert.equal(arrivedText(10, 1), '10 links and 1 person are here');
  assert.equal(arrivedText(1, 2), '1 link and 2 people are here');
  assert.equal(arrivedText(0, 0), '0 links and 0 people are here');
  assert.equal(arrivedText(null, null), 'Everything is here');
});

test('an upload that the server did not take says what to do', () => {
  assert.match(uploadFailure({ status: 0, body: null }), /upload stopped.*again/);
  assert.match(uploadFailure({ status: 413, body: { error: 'body-too-large', message: 'x' } }), /more disk space/);
  assert.match(uploadFailure({ status: 400, body: { error: 'empty-file' } }), /Choose the file/);
  assert.match(uploadFailure({ status: 503, body: { error: 'not-supported' } }), /squirrel-import/);
  assert.equal(uploadFailure({ status: 415, body: { message: 'Wrong type.' } }), 'Wrong type.');
  assert.match(uploadFailure({ status: 500, body: null }), /500/);
});

test('the address step is done only with an nginx address', () => {
  const saved = { publicAddress: stored, 'github.clientId': stored, 'github.clientSecret': stored };
  assert.equal(firstOpenStep({ ...saved, proxyAddress: server(false) }, new Set(['start'])), 'address');
  assert.equal(firstOpenStep({ ...saved, proxyAddress: server(true) }, new Set(['start'])), 'claude');
});

test('a check from another address asks whether it is nginx, and a public one is not named', () => {
  assert.equal(publicCheckText({ result: 'wrong-proxy', detail: '10.0.0.12' }).text, 'It came from 10.0.0.12. Is that your nginx?');
  assert.doesNotMatch(publicCheckText({ result: 'wrong-proxy', detail: null }).text, /null|nginx\?/);
});

test('the wait for a new nginx address ends with the server that uses it, else after the limit', async () => {
  const answers = [{ status: 0 }, { status: 200, body: { settings: { proxyAddress: { value: '10.0.0.5' } } } },
    { status: 200, body: { settings: { proxyAddress: { value: '10.0.0.6' } } } }];
  let time = 0;
  const clock = { now: () => time, delay: async () => { time += 1000; } };
  assert.equal(await waitForProxy('10.0.0.6', { ...clock, read: async () => answers.shift() }), true);
  assert.equal(await waitForProxy('10.0.0.6', { ...clock, limit: 3000, read: async () => ({ status: 0 }) }), false);
});

import { test } from 'node:test';
import assert from 'node:assert/strict';
import { askAgainText, keepAdding, keepWanted, markUsed, mergeFailure, offerText, removeBlock, removeQuestion, returnText, takeAdding, takeWanted, wasUsed } from '../lib/logins.js';

const github = { provider: 'github', addedAt: '2026-12-01T10:00:00.000Z', current: true, removable: true };
const aad = { provider: 'aad', addedAt: '2026-12-02T10:00:00.000Z', current: false, removable: true };

test('the login of this session goes only after the other one signed in here', () => {
  const stored = new Map();
  const storage = { getItem: (k) => stored.get(k) ?? null, setItem: (k, v) => stored.set(k, v) };
  const used = (login) => wasUsed(login, storage);
  assert.match(removeBlock(github, [github, aad], used), /sign in with Microsoft once/);
  assert.equal(removeBlock(aad, [github, aad], used), null);
  markUsed(aad, storage);
  assert.equal(removeBlock(github, [github, aad], used), null);
  assert.equal(used({ ...aad, addedAt: '2026-12-03T10:00:00.000Z' }), false, 'added again, not used yet');
});

test('a browser without storage counts no login as used', () => {
  assert.doesNotThrow(() => markUsed(aad, undefined));
  assert.equal(wasUsed(aad, undefined), false);
});

test('a browser that refuses to give its storage counts no login as used', (t) => {
  const before = Object.getOwnPropertyDescriptor(globalThis, 'localStorage');
  t.after(() => (before ? Object.defineProperty(globalThis, 'localStorage', before) : delete globalThis.localStorage));
  Object.defineProperty(globalThis, 'localStorage', { configurable: true, get() { throw new Error('SecurityError'); } });
  assert.doesNotThrow(() => markUsed(aad));
  assert.equal(wasUsed(aad), false);
});

test('the only login and a login that nothing can replace say why', () => {
  assert.match(removeBlock({ ...github, removable: false }, [github]), /only login/);
  assert.match(removeBlock({ ...github, removable: false }, [github, aad]), /can take its place/);
});

test('the questions and the answers name the providers and the counts', () => {
  assert.equal(removeQuestion(aad, [github, aad]), 'You then sign in with GitHub only. Your links stay.');
  assert.equal(offerText({ provider: 'aad', items: 12, sameAddress: 3 }),
    'This Microsoft account has 12 links of its own here. Bring them together with yours? 3 are of the same page; both stay. This can not be undone.');
  assert.equal(offerText({ provider: 'github', items: 0, sameAddress: 0 }),
    'This GitHub account is a user of its own here. Bring it together with yours? This can not be undone.');
  assert.equal(returnText('added', aad), 'Microsoft connected. You can sign in with both.');
  assert.equal(returnText('added', undefined), null);
  assert.equal(returnText('toString'), null);
});

test('the request to sign in again names the logins and the button to choose after it', () => {
  assert.equal(askAgainText('add', ['github']), 'First sign in with GitHub again. That keeps your account safe. After that, choose Connect account.');
  assert.equal(askAgainText('remove', ['github', 'aad']), 'First sign in with GitHub or Microsoft again. That keeps your account safe. After that, choose Remove.');
  assert.match(askAgainText('merge', ['aad']), /with Microsoft again.*choose Bring together\.$/);
});

test('a failed merge says that nothing was changed, except when the server did not answer', () => {
  assert.match(mergeFailure({ status: 500, body: null }), /Nothing was changed/);
  assert.match(mergeFailure({ status: 403, body: null }), /Nothing was changed/);
  assert.doesNotMatch(mergeFailure({ status: 0, body: null }), /Nothing was changed/);
});

test('what the user wanted comes back once, and only for the same user', () => {
  const stored = new Map();
  const storage = { getItem: (k) => stored.get(k) ?? null, setItem: (k, v) => stored.set(k, v), removeItem: (k) => stored.delete(k) };
  const wanted = { user: 'github:1', action: 'add', provider: 'aad' };
  keepWanted(wanted, storage);
  assert.deepEqual(takeWanted('github:1', storage), wanted);
  assert.equal(takeWanted('github:1', storage), null, 'once');
  keepWanted(wanted, storage);
  assert.equal(takeWanted('github:2', storage), null, 'another user');
  assert.equal(takeWanted('github:1', storage), null, 'forgotten');
});

test('a browser without storage keeps nothing', () => {
  assert.doesNotThrow(() => keepWanted({ user: 'github:1' }, {}));
  assert.equal(takeWanted('github:1', {}), null);
});

test('a started login is told once, only to its user', () => {
  const stored = new Map();
  const storage = { getItem: (k) => stored.get(k) ?? null, setItem: (k, v) => stored.set(k, v), removeItem: (k) => stored.delete(k) };
  const adding = { user: 'github:1', provider: 'aad', flipped: true, note: 'sample' };
  keepAdding(adding, storage);
  assert.deepEqual(takeAdding('github:1', storage), adding);
  assert.equal(takeAdding('github:1', storage), null, 'once');
  keepAdding(adding, storage);
  assert.equal(takeAdding('github:2', storage), null, 'another user');
  assert.doesNotThrow(() => keepAdding(adding, {}));
  assert.equal(takeAdding('github:1', {}), null);
});

import { afterEach, test } from 'node:test';
import assert from 'node:assert/strict';
import { createToken, listTokens, revokeToken, tokenStatus } from '../lib/tokens.js';

const realFetch = globalThis.fetch;
afterEach(() => { globalThis.fetch = realFetch; });

test('tokenStatus: revoked beats expired beats active', () => {
  const now = Date.parse('2026-12-05T00:00:00Z');
  const base = { expiresAt: '2027-01-01T00:00:00Z', revokedAt: null };
  assert.equal(tokenStatus(base, now), 'active');
  assert.equal(tokenStatus({ ...base, expiresAt: '2026-12-05T00:00:00Z' }, now), 'expired');
  assert.equal(tokenStatus({ ...base, expiresAt: '2026-01-01T00:00:00Z', revokedAt: '2026-06-01T00:00:00Z' }, now), 'revoked');
});

test('create sends the trimmed name as JSON with the cookie and returns the secret', async () => {
  let seen;
  globalThis.fetch = async (url, init) => { seen = { url, init }; return { ok: true, status: 201, json: async () => ({ id: 't1', token: 'sqp_x' }) }; };
  assert.equal((await createToken('  laptop ')).token, 'sqp_x');
  assert.equal(seen.url, '/api/tokens');
  assert.equal(seen.init.method, 'POST');
  assert.equal(seen.init.credentials, 'include');
  assert.deepEqual(JSON.parse(seen.init.body), { name: 'laptop' });
});

test('list unwraps tokens; revoke sends DELETE with the escaped id and accepts 204', async () => {
  const calls = [];
  globalThis.fetch = async (url, init) => {
    calls.push([init.method, url]);
    return init.method === 'GET' ? { ok: true, status: 200, json: async () => ({ tokens: [{ id: 'a' }] }) } : { ok: true, status: 204 };
  };
  assert.deepEqual(await listTokens(), [{ id: 'a' }]);
  assert.equal(await revokeToken('a/b'), null);
  assert.deepEqual(calls, [['GET', '/api/tokens'], ['DELETE', '/api/tokens/a%2Fb']]);
});

test('an error status rejects', async () => {
  globalThis.fetch = async () => ({ ok: false, status: 403 });
  await assert.rejects(listTokens(), /HTTP 403/);
  await assert.rejects(revokeToken('a'), /HTTP 403/);
});

import { test } from 'node:test';
import assert from 'node:assert/strict';
import { displayName, failureText, isAdmin, isLastAdmin, LAST_ADMIN_REASON, openRequests, userUrl } from '../lib/users.js';

const user = (role, status) => ({ role, status });

test('the last admin is the only active admin; a blocked admin does not count', () => {
  const admin = user('admin', 'active');
  const blocked = user('admin', 'blocked');
  assert.equal(isLastAdmin(admin, [admin, blocked, user('user', 'active')]), true);
  assert.equal(isLastAdmin(blocked, [admin, blocked]), false);
  assert.equal(isLastAdmin(admin, [admin, user('admin', 'active')]), false);
});

test('name, else login, else id; the path parts are percent-encoded', () => {
  assert.equal(displayName({ name: null, login: 'octocat', userId: '1' }), 'octocat');
  assert.equal(displayName({ name: null, login: null, userId: '1' }), '1');
  assert.equal(userUrl({ provider: 'aad', userId: 'tid:oid' }), '/api/users/aad/tid%3Aoid');
});

test('admin role, open requests and failure texts', () => {
  assert.equal(isAdmin({ userRoles: ['authenticated', 'admin'] }), true);
  assert.equal(isAdmin({ userRoles: ['authenticated'] }), false);
  assert.equal(isAdmin(null), false);
  assert.equal(openRequests([user('user', 'requested'), user('user', 'declined')]).length, 1);
  assert.equal(failureText({ status: 409, body: { error: 'last-admin', message: 'x' } }), LAST_ADMIN_REASON);
  assert.equal(failureText({ status: 409, body: { error: 'owns-legacy-items', message: 'Items with no owner exist.' } }), 'Items with no owner exist.');
  assert.match(failureText({ status: 0, body: null }), /offline/);
});

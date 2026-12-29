import { test } from 'node:test';
import assert from 'node:assert/strict';
import { accountsFor, appExists, callbackUrl, checkFailure, turnOffNames } from '../lib/signin.js';

const ONE_DRIVE = '11111111-1111-1111-1111-aaaaaaaaaaaa';
const OTHER = '22222222-2222-2222-2222-222222222222';
const stored = (value) => ({ source: 'stored', isSet: true, value });

test('the address to register follows the public address', () => {
  assert.equal(callbackUrl('https://a.example/', 'aad'), 'https://a.example/signin-oidc');
  assert.equal(callbackUrl('https://a.example', 'github'), 'https://a.example/signin-github');
  assert.equal(callbackUrl(undefined, 'aad'), '');
});

test('the app of OneDrive is for personal accounts, another new app for all, a saved one keeps its kind', () => {
  const settings = { 'microsoft.clientId': stored(OTHER), 'microsoft.accounts': stored('personal') };
  assert.equal(accountsFor({ clientId: ONE_DRIVE.toUpperCase(), settings: {}, oneDriveClientId: ONE_DRIVE }), 'personal');
  assert.equal(accountsFor({ clientId: OTHER, settings: {}, oneDriveClientId: ONE_DRIVE }), 'all');
  assert.equal(accountsFor({ clientId: OTHER, settings: {}, oneDriveClientId: null }), 'all');
  assert.equal(accountsFor({ clientId: OTHER, settings, oneDriveClientId: ONE_DRIVE }), 'personal');
  assert.equal(accountsFor({ clientId: ONE_DRIVE, settings, oneDriveClientId: ONE_DRIVE, chosen: 'all' }), 'all');
  const both = { 'microsoft.clientId': stored(ONE_DRIVE), 'microsoft.accounts': stored('all') };
  assert.equal(accountsFor({ clientId: ONE_DRIVE, settings: both, oneDriveClientId: ONE_DRIVE }), 'all');
});

test('a failed check is told at the step of the wrong value', () => {
  assert.deepEqual(checkFailure('aad', 'wrong', 'clientId').steps, [2]);
  assert.deepEqual(checkFailure('aad', 'wrong', 'clientSecret').steps, [3]);
  assert.match(checkFailure('aad', 'wrong', 'clientSecret').text, /Value, not the Secret ID/);
  assert.doesNotMatch(checkFailure('github', 'wrong', 'clientSecret').text, /Secret ID/);
  assert.deepEqual(checkFailure('aad', 'wrong', undefined).steps, [2, 3]);
  assert.deepEqual(checkFailure('aad', 'wrong-accounts').steps, [2]);
});

test('turning off removes only what was stored here', () => {
  const settings = { 'microsoft.clientId': stored(OTHER), 'microsoft.clientSecret': { source: 'server', isSet: true }, 'microsoft.accounts': stored('all') };
  assert.deepEqual(turnOffNames(settings, 'aad'), ['microsoft.clientId', 'microsoft.accounts']);
  assert.deepEqual(turnOffNames({}, 'github'), []);
  assert.deepEqual(turnOffNames({ 'microsoft.accounts': stored('personal') }, 'aad'), []);
  assert.equal(appExists(settings, 'aad'), true);
  assert.equal(appExists({ 'github.clientId': stored('x') }, 'github'), false);
});

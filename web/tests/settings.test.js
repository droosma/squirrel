import { test } from 'node:test';
import assert from 'node:assert/strict';
import { passwordProblem, sentence, sizeText, callbackUrls, changedSettings, stateText, tokenWarning, waitForRestart } from '../lib/settings.js';

const stored = (extra) => ({ source: 'stored', isSet: true, updatedAt: '2026-12-23T12:00:00.000Z', ...extra });
const server = (extra) => ({ source: 'server', isSet: true, ...extra });

test('only changed names are sent; an empty secret field sends nothing', () => {
  const settings = { publicAddress: server({ value: 'https://a.example' }), 'claude.token': stored(), 'media.enabled': server({ value: false }) };
  assert.deepEqual(changedSettings(settings, { publicAddress: 'https://a.example', 'claude.token': '', 'media.enabled': 'false' }), {});
  assert.deepEqual(changedSettings(settings, { publicAddress: 'https://b.example ', 'claude.token': ' sk-ant-x\n', 'media.enabled': 'true' }),
    { publicAddress: 'https://b.example', 'claude.token': 'sk-ant-x', 'media.enabled': true });
});

test('an emptied field removes a stored value only', () => {
  const settings = { 'github.clientId': server({ value: 'a' }), 'speech.endpoint': stored({ value: 'https://s.example' }), 'speech.key': stored() };
  assert.deepEqual(changedSettings(settings, { 'github.clientId': '', 'speech.endpoint': '', 'speech.key': '' }),
    { 'speech.endpoint': null, 'speech.key': null });
});

test('the state line says where a value comes from', () => {
  assert.equal(stateText('claude.token', stored({ last4: '9f3a' })), 'set, ends in 9f3a, changed on 23 December 2026');
  assert.equal(stateText('speech.key', stored()), 'set, changed on 23 December 2026');
  assert.equal(stateText('publicAddress', server({ value: 'https://a.example' })), 'set on the server');
  assert.equal(stateText('claude.token', server({ isSet: false })), 'not set');
  assert.equal(stateText('claude.token', server({ isSet: null })), 'not saved here; a value on the server counts');
});

test('the token warning starts 30 days before one year after the change', () => {
  const token = stored(); // ends 23 December 2027
  assert.equal(tokenWarning(token, new Date('2027-11-23T11:00:00Z')), '');
  assert.match(tokenWarning(token, new Date('2027-11-23T13:00:00Z')), /ends around 23 December 2027/);
  assert.match(tokenWarning(token, new Date('2027-12-24T00:00:00Z')), /probably ended/);
  assert.equal(tokenWarning(server(), new Date('2030-01-01')), '');
});

test('callback addresses follow the public address', () => {
  assert.deepEqual(callbackUrls('https://a.example/'), [['Microsoft', 'https://a.example/signin-oidc'], ['GitHub', 'https://a.example/signin-github']]);
  assert.deepEqual(callbackUrls(undefined), []);
});

test('the restart is done only after /health failed and answers again', async () => {
  let clock = 0;
  const run = (answers) => waitForRestart({ probe: async () => answers.shift() ?? false, wait: async (ms) => { clock += ms; }, now: () => clock });
  assert.equal(await run([true, true, false, false, true]), true);
  clock = 0;
  assert.equal(await run(Array(100).fill(true)), false);
  assert.equal(clock, 60_000);
});

test('a password of an export needs 12 to 1024 characters and a repeat that is the same', () => {
  assert.equal(passwordProblem('a'.repeat(11), 'a'.repeat(11)).field, 'password');
  assert.equal(passwordProblem('a'.repeat(1025), 'a'.repeat(1025)).field, 'password');
  assert.equal(passwordProblem('a'.repeat(12), 'a'.repeat(13)).field, 'repeat');
  assert.equal(passwordProblem('a'.repeat(12), 'a'.repeat(12)), null);
});

test('the size of an export is short, and a message of the server ends as a sentence', () => {
  assert.equal(sizeText(10), '1 KB');
  assert.equal(sizeText(512_000), '512 KB');
  assert.equal(sizeText(12_300_000), '12 MB');
  assert.equal(sizeText(1_250_000_000), '1.3 GB');
  assert.equal(sentence('no space '), 'no space.');
  assert.equal(sentence('Done.'), 'Done.');
});

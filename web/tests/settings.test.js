import { test } from 'node:test';
import assert from 'node:assert/strict';
import { passwordProblem, sentence, sizeText, callbackUrls, changedSettings, stateText, tokenWarning, waitForRestart, fieldValue, followUpdate, versionView, UPDATE_SILENCE_MS, followProxy } from '../lib/settings.js';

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

test('the Microsoft accounts show all without a value, and only a change is sent', () => {
  assert.equal(fieldValue('microsoft.accounts', server({ isSet: false })), 'all');
  assert.equal(stateText('microsoft.accounts', server({ isSet: false })), '');
  assert.deepEqual(changedSettings({ 'microsoft.accounts': server({ isSet: false }) }, { 'microsoft.accounts': 'all' }), {});
  assert.deepEqual(changedSettings({ 'microsoft.accounts': server({ isSet: false }) }, { 'microsoft.accounts': 'personal' }), { 'microsoft.accounts': 'personal' });
  assert.deepEqual(changedSettings({ 'microsoft.accounts': stored({ value: 'personal' }) }, { 'microsoft.accounts': 'all' }), { 'microsoft.accounts': 'all' });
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

const shape = (extra) => ({ current: '0.23.0', latest: '0.24.0', available: true, state: 'idle', message: null, ...extra });

test('the version section says what the server knows', () => {
  assert.deepEqual(versionView(shape()), { text: 'Version 0.24.0 is ready', offer: true });
  assert.deepEqual(versionView(shape({ latest: '0.23.0', available: false, state: 'done' })), { text: 'Squirrel 0.23.0 is up to date' });
  assert.deepEqual(versionView(shape({ latest: null, available: false })), { text: 'Could not check for a new version' });
  assert.deepEqual(versionView(shape({ state: 'running' })), { text: 'Updating\u2026' });
  assert.deepEqual(versionView(shape({ state: 'failed', message: 'No backup.' })),
    { text: 'The update did not work. Squirrel still runs 0.23.0.', reason: 'No backup.', offer: true });
});

/** followUpdate with a clock that only the waits move; `answer(seconds)` is the server. */
function follow(answer) {
  let time = 0;
  return followUpdate({ read: async () => answer(time / 1000), wait: async (ms) => { time += ms; }, now: () => time })
    .then((result) => ({ ...result, time }));
}
const running = { status: 200, body: { state: 'running' } };
const away = { status: 0, body: null };

test('an update is followed over a server that is away, until it ends', async () => {
  const done = { status: 200, body: { state: 'done' } };
  const result = await follow((s) => (s < 10 ? running : s < 40 ? (s < 20 ? away : { status: 502, body: null }) : done));
  assert.deepEqual(result, { ...done, time: 42_000 });
});

test('the 5 minutes count only the time without an answer', async () => {
  const done = { status: 200, body: { state: 'failed' } };
  assert.equal((await follow((s) => (s < 600 ? running : s < 700 ? away : done))).status, 200);
  assert.deepEqual(await follow((s) => (s < 60 ? running : away)), { ...away, time: 60_000 + UPDATE_SILENCE_MS });
});

test('a device that slept sees the result: the time in which the page did not ask does not count', async () => {
  const done = { status: 200, body: { state: 'done' } };
  // The request (counted from 0) before which the device sleeps for 10 minutes: before a failure, or between two.
  for (const [answers, sleptBefore] of [[[running, away, done], 1], [[running, away, away, done], 2]]) {
    let time = 0;
    let asked = 0;
    const result = await followUpdate({
      read: async () => answers[asked++],
      wait: async (ms) => { time += asked === sleptBefore ? 600_000 : ms; },
      now: () => time,
    });
    assert.deepEqual(result, done, `slept before request ${sleptBefore}`);
  }
});

test('a sign-out or a lost role ends the watch at once', async () => {
  for (const status of [401, 403]) assert.equal((await follow(() => ({ status, body: null }))).status, status);
});

test('the trial of an nginx address is followed past the latest time that the old address comes back', async () => {
  let time = 0;
  const outcome = await followProxy('10.0.0.6', {
    now: () => time, delay: async () => { time += 3000; }, check: async () => {},
    read: async () => answer('10.0.0.5', time >= 12 * 60_000 ? 'reverted' : 'pending'),
  });
  assert.equal(outcome, 'reverted');
});

async function followTrial(reads, options = {}) {
  let time = 0;
  let checks = 0;
  const outcome = await followProxy('10.0.0.6', {
    now: () => time, delay: async () => { time += 3000; }, limit: 30_000,
    read: async () => (reads.length > 1 ? reads.shift() : reads[0]),
    check: async () => { checks++; },
    ...options,
  });
  return [outcome, checks];
}

const answer = (value, state, until = 'now', address = '10.0.0.6') => ({
  status: 200,
  body: { settings: { proxyAddress: { value } }, proxyChange: state ? { state, address, previous: '10.0.0.5', until } : null },
});

test('the trial of an nginx address: checked while pending, then kept or put back', async () => {
  assert.deepEqual(await followTrial([answer('10.0.0.5'), { status: 0 }, answer('10.0.0.6', 'pending'), answer('10.0.0.6', 'kept')]), ['kept', 1]);
  assert.deepEqual(await followTrial([{ status: 0 }, answer('10.0.0.5', 'reverted')]), ['reverted', 0]);
  assert.deepEqual(await followTrial([{ status: 0 }]), ['unknown', 0]);
  assert.deepEqual(await followTrial([answer('10.0.0.5', 'reverted', 'then'), answer('10.0.0.6', 'kept', 'now')], { earlier: 'then' }), ['kept', 0]);
});

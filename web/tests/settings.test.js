import { test } from 'node:test';
import assert from 'node:assert/strict';
import { backfillText, passwordProblem, sentence, sizeText, callbackUrls, changedSettings, stateText, tokenWarning, waitForRestart, restartWait, updateOutcome, fieldValue, followUpdate, versionView, UPDATE_SILENCE_MS, followProxy,
  addressState, claudeState, exportState, mediaState, obsidianState, peopleState, signInState, versionState } from '../lib/settings.js';

const stored = (extra) => ({ source: 'stored', isSet: true, updatedAt: '2026-12-23T12:00:00.000Z', ...extra });
const server = (extra) => ({ source: 'server', isSet: true, ...extra });

test('only changed names are sent; an empty secret field sends nothing', () => {
  const settings = { publicAddress: server({ value: 'https://a.example' }), 'claude.token': stored(), 'media.enabled': server({ value: false }) };
  assert.deepEqual(changedSettings(settings, { publicAddress: 'https://a.example', 'claude.token': '', 'media.enabled': 'false' }), {});
  assert.deepEqual(changedSettings(settings, { publicAddress: 'https://b.example ', 'claude.token': ' sk-ant-x\n', 'media.enabled': 'true' }),
    { publicAddress: 'https://b.example', 'claude.token': 'sk-ant-x', 'media.enabled': true });
  assert.deepEqual(changedSettings({ 'media.screen': server({ isSet: null }) }, { 'media.screen': 'false' }), { 'media.screen': false });
});

test('an emptied field removes a stored value only', () => {
  const settings = { 'github.clientId': server({ value: 'a' }), 'speech.endpoint': stored({ value: 'https://s.example' }), 'speech.key': stored() };
  assert.deepEqual(changedSettings(settings, { 'github.clientId': '', 'speech.endpoint': '', 'speech.key': '' }),
    { 'speech.endpoint': null, 'speech.key': null });
});

test('the state line says where a value comes from', () => {
  assert.equal(stateText('claude.token', stored({ last4: '9f3a' })), 'set, ends in 9f3a, changed on 23 December 2026');
  assert.equal(stateText('speech.key', stored()), 'set, changed on 23 December 2026');
  assert.equal(stateText('publicAddress', server({ value: 'https://a.example' })), 'from the server');
  assert.equal(stateText('claude.token', server({ isSet: false })), '');
  assert.equal(stateText('claude.token', server({ isSet: null })), 'a value on the server counts');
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

const marked = (text) => ({ text, marked: true });

test('each row says its state, and marks what needs the user', () => {
  const now = new Date('2026-12-29T00:00:00Z');
  const drive = (extra) => ({ state: 'connected', notes: { written: 318, waiting: 0 }, lastSyncedAt: '2026-12-29T00:00:00Z', trouble: null, ...extra });
  const trouble = (code) => drive({ trouble: { code } });
  const person = (status) => ({ status });
  for (const [actual, expected] of [
    [signInState([{ provider: 'github' }]), { text: 'GitHub' }],
    [signInState([{ provider: 'aad' }, { provider: 'github' }]), { text: 'GitHub and Microsoft' }],
    [signInState([{ provider: 'github' }], ['aad']), { text: 'GitHub. Microsoft: not connected yet' }],
    [obsidianState({ state: 'not-connected' }), { text: 'Not connected' }],
    [obsidianState({ state: 'not-available' }), { text: 'Not available' }],
    [obsidianState({ state: 'signing-in' }), { text: 'Waiting for Microsoft' }],
    [obsidianState(drive()), { text: '318 notes, up to date' }],
    [obsidianState(drive({ notes: { written: 1, waiting: 0 } })), { text: '1 note, up to date' }],
    [obsidianState(drive({ notes: { written: 120, waiting: 198 } })), { text: 'Writing: 120 of 318' }],
    [obsidianState(drive({ lastSyncedAt: null })), { text: 'Writing first notes' }],
    [obsidianState(trouble('signed-out')), marked('Sign in again')],
    [obsidianState(trouble('refused')), marked('Sign in again')],
    [obsidianState(trouble('full')), marked('OneDrive is full')],
    [obsidianState(trouble('busy')), { text: 'OneDrive is busy' }],
    [obsidianState(trouble('out-of-reach')), { text: 'OneDrive not reachable' }],
    [obsidianState({ state: 'not-connected', trouble: { code: 'sign-in-refused' } }), marked('Sign-in was refused')],
    [obsidianState({ state: 'not-connected', trouble: { code: 'sign-in-expired' } }), marked('Code ran out')],
    [obsidianState(trouble('new-code')), marked('Something went wrong')],
    [versionState({ current: '0.27.0', available: false, state: 'idle' }), { text: '0.27.0' }],
    [versionState({ current: '0.27.0', latest: '0.28.0', available: true, state: 'idle' }), { text: 'Update to 0.28.0', marked: true, act: true }],
    [versionState({ current: '0.27.0', state: 'running' }), { text: 'Updating\u2026' }],
    [versionState({ current: '0.27.0', available: true, state: 'failed' }), marked('Update failed')],
    [peopleState([person('active')]), { text: '1 person' }],
    [peopleState([person('active'), person('blocked'), person('declined')]), { text: '2 people' }],
    [peopleState([person('active'), person('requested')]), marked('1 request')],
    [peopleState([person('requested'), person('requested')]), marked('2 requests')],
    [claudeState(stored(), now), { text: 'Valid until Dec 2027' }],
    [claudeState(stored(), new Date('2027-12-01T00:00:00Z')), marked('Token ends soon')],
    [claudeState(stored(), new Date('2028-01-01T00:00:00Z')), marked('Token ended')],
    [claudeState(server({ isSet: false }), now), marked('Token missing')],
    [claudeState(server(), now), { text: 'From the server' }],
    [claudeState(server({ isSet: null }), now), { text: 'Not known' }],
    [addressState(server({ value: 'https://squirrel.example.com:8443/' })), { text: 'squirrel.example.com:8443' }],
    [addressState(server({ isSet: false })), marked('Address missing')],
    [mediaState(stored({ value: true })), { text: 'On' }],
    [mediaState(stored({ value: false })), { text: 'Off' }],
    [mediaState(server({ isSet: false })), { text: 'Off' }],
    [mediaState(server({ effective: true })), { text: 'On' }],
    [mediaState(server({ effective: false })), { text: 'Off' }],
    [mediaState(server({ isSet: false, effective: true })), { text: 'On' }],
    [mediaState(server()), { text: 'Not known' }],
    [mediaState(server({ isSet: null })), { text: 'Not known' }],
    [exportState('none'), { text: '' }],
    [exportState('running'), { text: '' }],
    [exportState('ready'), marked('File ready')],
    [exportState('failed'), { text: '' }],
  ]) assert.deepEqual(actual, expected);
});

test('the line of the older links says why they wait, with the time of this browser', () => {
  const until = new Date(2027, 0, 1, 3, 0).toISOString();
  assert.equal(backfillText({ left: 120, wait: null }), 'Older links get the new version: 120 left');
  assert.equal(backfillText({ left: 120, wait: { for: 'limit', until } }), 'Older links wait for Claude until 1 January, 3:00');
  assert.equal(backfillText({ left: 120, wait: { for: 'login', until: null } }), 'Older links wait for Claude to log in again');
});

test('restartWait: a second wait finds a server that stopped and came back in between', async () => {
  let clock = 0;
  let up = false;
  const wait = restartWait({ probe: async () => up, wait: async (ms) => { clock += ms; }, now: () => clock });
  assert.equal(await wait(), false);
  up = true;
  assert.equal(await wait(), true);
});

test('restartWait: a server that never stopped is not back, also the second time', async () => {
  let clock = 0;
  const wait = restartWait({ probe: async () => true, wait: async (ms) => { clock += ms; }, now: () => clock });
  assert.equal(await wait(), false);
  assert.equal(await wait(), false);
});

test('updateOutcome: done is back, no answer and failed are lost, a refusal stops', () => {
  const of = (status, state) => updateOutcome({ status, body: state ? { state } : null });
  assert.deepEqual([of(200, 'done'), of(200, 'idle'), of(200, 'failed'), of(0), of(401), of(403)], ['back', 'back', 'lost', 'lost', 'stop', 'stop']);
});

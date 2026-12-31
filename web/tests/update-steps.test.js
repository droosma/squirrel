import { test } from 'node:test';
import assert from 'node:assert/strict';
import { readFileSync } from 'node:fs';
import {
  failureSentences, progressLine, QUIET_WAIT_S, rowText, STEP_NAMES, stepRows, whileAway,
} from '../lib/update-steps.js';
import { followUpdate, UPDATE_POLL_MS, UPDATE_STEP_POLL_MS, versionView } from '../lib/settings.js';

const script = readFileSync(new URL('../../deploy/proxmox/install/squirrel.sh', import.meta.url), 'utf8').replaceAll('\r\n', '\n');
const at = (s) => `2026-12-30T10:00:${String(s).padStart(2, '0')}Z`;
const steps = (...names) => names.map((step, i) => ({ step, at: at(i * 5) }));
const view = (names, extra = {}) => ({ state: 'running', step: names.at(-1), steps: steps(...names), ...extra });
const shown = (rows) => rows.map((r) => `${r.step}:${r.status}${r.seconds === undefined ? '' : `:${r.seconds}`}`);

test('the page knows each step that the update script tells, and the wait of the script', () => {
  const told = [...script.matchAll(/^\s+step ([a-z]+)$/gm)].map((m) => m[1]);
  assert.deepEqual([...new Set(told)].sort(), Object.keys(STEP_NAMES).sort());
  assert.equal(Number(/SQUIRREL_QUIET_WAIT:-(\d+)/.exec(script)[1]), QUIET_WAIT_S);
});

test('done steps have their seconds, one runs and the rest is to come', () => {
  assert.deepEqual(shown(stepRows(view(['download', 'verify', 'quiet']))), [
    'download:done:5', 'verify:done:5', 'quiet:now', 'backup:todo', 'install:todo', 'database:todo', 'restart:todo', 'check:todo',
  ]);
});

test('an update from a file has no download', () => {
  assert.equal(stepRows(view(['verify']))[0].step, 'verify');
});

test('a failed step is marked; a failed health check marks the check and shows the way back', () => {
  assert.deepEqual(shown(stepRows(view(['download', 'verify'], { state: 'failed' }))).slice(0, 3), ['download:done:5', 'verify:failed', 'quiet:todo']);
  const back = view(['download', 'verify', 'quiet', 'backup', 'install', 'database', 'restart', 'check', 'back'], { state: 'failed' });
  assert.deepEqual(shown(stepRows(back)).slice(-2), ['check:failed', 'back:done']);
});

test('while the update goes back, the check is marked as failed', () => {
  const back = view(['download', 'verify', 'quiet', 'backup', 'install', 'database', 'restart', 'check', 'back']);
  assert.deepEqual(shown(stepRows(back)).slice(-2), ['check:failed', 'back:now']);
});

test('an old release that is not healthy either keeps the way back and says so', () => {
  const all = ['download', 'verify', 'quiet', 'backup', 'install', 'database', 'restart', 'check', 'back'];
  const sick = view(all, { state: 'failed', step: 'check', current: '0.28.0', from: '0.28.0', message: 'update to 0.29.0 failed' });
  assert.deepEqual(shown(stepRows(sick)).slice(-2), ['check:failed', 'back:done']);
  assert.equal(failureSentences(sick), 'update to 0.29.0 failed. Squirrel went back to 0.28.0, but it is not healthy either.');
});

test('an unknown step is "Working on it", after the steps that ran', () => {
  const rows = stepRows(view(['download', 'verify', 'polish']));
  assert.deepEqual(rows.at(-1), { step: 'polish', label: 'Working on it', status: 'now' });
  assert.deepEqual(shown(rows).slice(0, 3), ['download:done:5', 'verify:done:5', 'quiet:todo']);
});

test('a done update has each step done', () => {
  const all = ['download', 'verify', 'quiet', 'backup', 'install', 'database', 'restart', 'check'];
  assert.ok(stepRows(view(all, { state: 'done' })).every((r) => r.status === 'done'));
});

test('the download says how far it is and the wait how long at most', () => {
  const row = { step: 'download', label: 'Downloading', status: 'now' };
  assert.equal(rowText(row, { progress: 0.4375, size: 96_000_000 }), 'Downloading, 42 of 96 MB');
  assert.equal(rowText(row, { progress: null, size: null }), 'Downloading');
  assert.equal(rowText({ step: 'quiet', label: 'Waiting for running work to finish', status: 'now' }, {}), 'Waiting for running work to finish, at most 9 minutes');
});

test('a server that is away after the database restarts; another step stays', () => {
  assert.equal(whileAway({ step: 'database' }).step, 'restart');
  assert.equal(whileAway({ step: 'install' }).step, 'install');
});

test('the texts of the row and of a failure', () => {
  assert.equal(progressLine({ step: 'backup' }), 'Updating: making a backup');
  const failed = { current: '0.28.0', from: '0.28.0', message: 'the backup failed: nothing changed' };
  assert.equal(failureSentences({ ...failed, step: 'backup' }), 'the backup failed: nothing changed. Squirrel still runs 0.28.0.');
  assert.equal(failureSentences({ ...failed, step: 'back' }), 'the backup failed: nothing changed. Squirrel is back on 0.28.0. Nothing is lost.');
  assert.deepEqual(versionView({ ...failed, state: 'failed', available: true, step: 'back' }), {
    text: 'The update did not work. Squirrel is back on 0.28.0. Nothing is lost.',
    reason: 'It stopped at \u201cChecking that all is well\u201d. the backup failed: nothing changed',
    offer: true,
  });
  const sickSteps = [{ step: 'check' }, { step: 'back' }, { step: 'check' }];
  assert.deepEqual(versionView({ ...failed, state: 'failed', available: true, step: 'check', steps: sickSteps }), {
    text: 'The update did not work. Squirrel went back to 0.28.0, but it is not healthy either.',
    reason: 'It stopped at \u201cChecking that all is well\u201d. the backup failed: nothing changed',
    offer: true,
  });
});

test('the update is asked each second once it tells its step, and each answer is seen', async () => {
  const answers = [
    { status: 200, body: { state: 'running', step: null } },
    { status: 200, body: { state: 'running', step: 'verify' } },
    { status: 0, body: null },
    { status: 200, body: { state: 'done', step: 'check' } },
  ];
  const waits = [];
  const seen = [];
  await followUpdate({ read: async () => answers.shift(), wait: async (ms) => { waits.push(ms); }, seen: (body) => seen.push(body?.step ?? null) });
  assert.deepEqual(waits, [UPDATE_POLL_MS, UPDATE_POLL_MS, UPDATE_STEP_POLL_MS, UPDATE_STEP_POLL_MS]);
  assert.deepEqual(seen, [null, 'verify', null, 'check']);
  const first = [];
  await followUpdate({ first: { step: 'quiet' }, read: async () => ({ status: 200, body: { state: 'done' } }), wait: async (ms) => { first.push(ms); } });
  assert.deepEqual(first, [UPDATE_STEP_POLL_MS]);
});

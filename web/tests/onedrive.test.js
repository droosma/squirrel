import { test } from 'node:test';
import assert from 'node:assert/strict';
import {
  canWrite, endText, followRun, heardText, leftText, PROGRESS_POLL_MS, IDLE_POLL_MS, needsSignIn, notesText, pollDelay, SIGN_IN_POLL_MS, sinceText, spelled, troubleAdvice,
  WRITING_POLL_MS,
} from '../lib/onedrive.js';

const NOW = new Date(2026, 11, 28, 16, 0);
const AT = new Date(2026, 11, 28, 14, 5).toISOString();
const shape = (written, waiting, lastSyncedAt = AT, code = null) => ({
  state: 'connected', notes: { written, waiting }, lastSyncedAt, trouble: code && { code },
});

test('the notes line says how far the writing is, or since when the notes are up to date', () => {
  assert.equal(notesText(shape(318, 0), NOW), '318 notes, up to date since 14:05');
  assert.equal(notesText(shape(1, 0), NOW), '1 note, up to date since 14:05');
  assert.equal(notesText(shape(120, 198), NOW), 'Writing: 120 of 318');
  assert.equal(notesText(shape(120, 198, AT, 'full'), NOW), '120 of 318 notes written');
  assert.equal(notesText(shape(318, 0, AT, 'busy'), NOW), '318 notes, last up to date at 14:05');
  assert.equal(notesText(shape(0, 0, null), NOW), 'Writing your first notes\u2026');
  assert.equal(notesText(shape(2, 0, null, 'refused'), NOW), '2 notes written');
  assert.equal(sinceText(new Date(2026, 11, 27, 9, 0).toISOString(), NOW), '27 December, 09:00');
});

test('each trouble says what to do', () => {
  const codes = ['signed-out', 'refused', 'full', 'busy', 'out-of-reach', 'sign-in-refused', 'sign-in-expired'];
  for (const code of codes) assert.notEqual(troubleAdvice(code), troubleAdvice('a-new-code'), code);
  assert.equal(troubleAdvice('a-new-code'), 'Try again later.');
  assert.deepEqual(codes.filter(needsSignIn), ['signed-out', 'refused', 'sign-in-refused', 'sign-in-expired']);
  assert.deepEqual(codes.filter((code) => !canWrite(code)), ['signed-out', 'refused']);
});

test('a code is spelled letter by letter', () => {
  assert.equal(spelled('AB-C9'), 'A B dash C 9');
});

test('the page asks again only while something can change by itself', () => {
  assert.equal(pollDelay({ state: 'signing-in' }), SIGN_IN_POLL_MS);
  assert.equal(pollDelay(shape(1, 2)), WRITING_POLL_MS);
  assert.equal(pollDelay(shape(0, 0, null)), WRITING_POLL_MS);
  assert.equal(pollDelay(shape(3, 0)), IDLE_POLL_MS);
  assert.equal(pollDelay(shape(1, 2, AT, 'full')), IDLE_POLL_MS);
  assert.equal(pollDelay(shape(1, 2, AT, 'signed-out')), null);
  assert.equal(pollDelay({ state: 'not-connected' }), null);
  assert.equal(pollDelay({ state: 'not-available' }), null);
  assert.equal(pollDelay({ ...shape(1, 0), progress: { done: 1, total: 2 } }), PROGRESS_POLL_MS);
});

const answer = (progress, { waiting = 0, lastSyncedAt = null, code = null, written = progress?.done ?? 0, account = 'a' } = {}) => ({
  state: 'connected', account, progress, lastSyncedAt, folderUrl: 'https://onedrive.example/f',
  notes: { written, waiting }, trouble: code && { code },
});
const at = (done, total, current = 'Hyperion') => ({ done, total, current });

test('a writing counts forward, says the time left and ends with the number of notes', () => {
  let run = followRun(null, answer(at(0, 318)), 0);
  assert.equal(run.left, null);
  run = followRun(run, answer(at(20, 318)), 10_000);
  assert.equal(leftText(run.left), 'About 2 minutes left');
  run = followRun(run, answer(at(10, 318)), 12_000);
  assert.equal(run.done, 20);
  run = followRun(run, answer(at(300, 318)), 120_000);
  assert.equal(run.left, null, 'less than 30 seconds');
  run = followRun(run, answer(null, { written: 318, lastSyncedAt: AT }), 130_000);
  assert.deepEqual([run.kind, run.written, run.most, run.folderUrl], ['end', 318, 318, 'https://onedrive.example/f']);
  assert.equal(followRun(run, answer(null, { written: 318, lastSyncedAt: AT }), 140_000), run);
  assert.equal(followRun(run, answer(at(0, 3)), 150_000).most, 3);
  assert.equal(followRun(run, answer(null, { account: 'b' }), 150_000), null);
  assert.equal(followRun(run, { state: 'not-connected' }, 150_000), null);
});

test('a trouble, a dead worker or a second run keeps the bar where it was', () => {
  const half = followRun(null, answer(at(50, 100), { lastSyncedAt: AT }), 0);
  for (const stop of [{ code: 'full' }, { lastSyncedAt: AT }, { waiting: 1, lastSyncedAt: AT }]) {
    const stopped = followRun(half, answer(null, stop), 2000);
    assert.deepEqual([stopped.kind, stopped.done, stopped.shown, stopped.current], ['stopped', 50, 0.5, null]);
  }
  const more = followRun(half, answer(at(50, 200)), 4000);
  assert.deepEqual([more.shown, more.total, more.since.at], [0.5, 200, 0]);
});

test('after the end the row follows the number of notes, and a trouble or waiting notes end it', () => {
  const writing = followRun(null, answer(at(0, 318)), 0);
  const end = followRun(writing, answer(null, { written: 318, lastSyncedAt: AT }), 2000);
  const later = followRun(end, answer(null, { written: 319, lastSyncedAt: AT }), 32_000);
  assert.deepEqual([later.kind, later.written], ['end', 319]);
  assert.equal(followRun(end, answer(null, { written: 318, lastSyncedAt: AT, code: 'full' }), 32_000), null);
  assert.equal(followRun(end, answer(null, { written: 318, waiting: 1, lastSyncedAt: AT }), 32_000), null);
});

test('a new count after a stop takes the new numbers and keeps the bar', () => {
  const most = followRun(null, answer(at(316, 318), { lastSyncedAt: AT }), 0);
  const stopped = followRun(most, answer(null, { waiting: 2, lastSyncedAt: AT }), 2000);
  const anew = followRun(stopped, answer(at(0, 2), { lastSyncedAt: AT }), 4000);
  assert.deepEqual([anew.done, anew.total, anew.since.done, anew.shown], [0, 2, 0, stopped.shown]);
});

test('a screen reader hears the start, each quarter and the end', () => {
  let run = null;
  const heard = new Set();
  for (let done = 0; done <= 100; done++) {
    run = followRun(run, answer(at(done, 100)), done * 1000);
    heard.add(heardText(run));
  }
  heard.add(heardText(followRun(run, answer(null, { written: 100, lastSyncedAt: AT }), 200_000)));
  assert.equal(heard.size, 5);
  assert.equal(endText(1), '1 note is in your OneDrive');
});

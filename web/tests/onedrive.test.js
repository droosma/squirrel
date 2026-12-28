import { test } from 'node:test';
import assert from 'node:assert/strict';
import {
  canWrite, IDLE_POLL_MS, needsSignIn, notesText, pollDelay, SIGN_IN_POLL_MS, sinceText, spelled, troubleAdvice,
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
});

import { test } from 'node:test';
import assert from 'node:assert/strict';
import { afterSaveAction, leaveAfterSave, LIST_URL } from '../lib/after-save.js';

function fakeWindow({ closable }) {
  const calls = [];
  return {
    calls,
    closed: false,
    close() {
      calls.push('close');
      if (closable) this.closed = true;
    },
    location: { replace: (url) => calls.push(`replace ${url}`) },
  };
}

test('afterSaveAction: a share closes the window; the list link and an unknown origin go to the list', () => {
  assert.equal(afterSaveAction('?id=a&from=share'), 'close');
  assert.equal(afterSaveAction('?from=share&id=a'), 'close');
  assert.equal(afterSaveAction('?id=a'), 'list');
  assert.equal(afterSaveAction('?id=a&from=list'), 'list');
  assert.equal(afterSaveAction(''), 'list');
});

test('from a share: the window closes and no confirmation shows', async () => {
  const win = fakeWindow({ closable: true });
  let shown = false;
  const result = await leaveAfterSave('close', { win, showConfirmation: () => { shown = true; }, delayMs: 5 });
  assert.equal(result, 'closed');
  assert.deepEqual(win.calls, ['close']);
  assert.equal(shown, false);
});

test('from a share, close blocked: the confirmation shows after the delay', async () => {
  const win = fakeWindow({ closable: false });
  let shown = false;
  const pending = leaveAfterSave('close', { win, showConfirmation: () => { shown = true; }, delayMs: 5 });
  assert.equal(shown, false, 'no confirmation before the delay');
  assert.equal(await pending, 'confirm');
  assert.deepEqual(win.calls, ['close']);
  assert.equal(shown, true);
});

test('from the list: back to the list, no close', async () => {
  const win = fakeWindow({ closable: true });
  let shown = false;
  assert.equal(await leaveAfterSave('list', { win, showConfirmation: () => { shown = true; } }), 'list');
  assert.deepEqual(win.calls, [`replace ${LIST_URL}`]);
  assert.equal(shown, false);
});

import { test } from 'node:test';
import assert from 'node:assert/strict';
import { FADE_MS, fadeMs, focusTarget } from '../lib/remove-item.js';

test('fadeMs: a fade by default, none with reduced motion', () => {
  assert.equal(fadeMs(false), FADE_MS);
  assert.equal(fadeMs(true), 0);
});

test('focusTarget: next item, else previous item, else the heading', () => {
  assert.equal(focusTarget({ next: 'n', previous: 'p', heading: 'h' }), 'n');
  assert.equal(focusTarget({ next: null, previous: 'p', heading: 'h' }), 'p');
  assert.equal(focusTarget({ next: null, previous: null, heading: 'h' }), 'h');
});

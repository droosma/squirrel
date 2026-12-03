import { test } from 'node:test';
import assert from 'node:assert/strict';
import { FADE_MS, fadeMs, focusTarget, matchesArchived } from '../lib/remove-item.js';

test('fadeMs: a fade by default, none with reduced motion', () => {
  assert.equal(fadeMs(false), FADE_MS);
  assert.equal(fadeMs(true), 0);
});

test('focusTarget: next item, else previous item, else the heading', () => {
  assert.equal(focusTarget({ next: 'n', previous: 'p', heading: 'h' }), 'n');
  assert.equal(focusTarget({ next: null, previous: 'p', heading: 'h' }), 'p');
  assert.equal(focusTarget({ next: null, previous: null, heading: 'h' }), 'h');
});

test('matchesArchived: Active shows active items, Archived shows archived items, All shows both', () => {
  assert.equal(matchesArchived('false', false), true);
  assert.equal(matchesArchived('false', true), false);
  assert.equal(matchesArchived('true', true), true);
  assert.equal(matchesArchived('true', false), false);
  assert.equal(matchesArchived('all', true), true);
  assert.equal(matchesArchived('all', false), true);
});

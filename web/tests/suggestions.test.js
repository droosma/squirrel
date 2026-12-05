import assert from 'node:assert/strict';
import { test } from 'node:test';
import { suggestionsFor } from '../lib/suggestions.js';

const s = (tag, kind) => ({ tag, kind });

test('existing and new suggestions come from suggestedTags, normalized', () => {
  const item = { tags: [], suggestedTags: [s('Rust', 'existing'), s('Web Dev', 'new')] };
  assert.deepEqual(suggestionsFor(item), [s('rust', 'existing'), s('web-dev', 'new')]);
});

test('a suggestion the item already has is hidden, also as a variant', () => {
  const item = { tags: ['rust'], suggestedTags: [s('Rust', 'existing'), s('go', 'existing')] };
  assert.deepEqual(suggestionsFor(item), [s('go', 'existing')]);
});

test('a full item (steps, no suggestedTags) reads the summarise result; a plain string counts as existing', () => {
  const item = { tags: [], steps: [{ step: 'fetch', status: 'done' }, { step: 'summarise', status: 'done', result: { suggestedTags: ['rust', s('new-one', 'new')] } }] };
  assert.deepEqual(suggestionsFor(item), [s('rust', 'existing'), s('new-one', 'new')]);
});

test('bad data gives nothing or is cleaned: wrong shape, empty tag, duplicates, more than 3 new, a full item', () => {
  assert.deepEqual(suggestionsFor({ tags: [], suggestedTags: null }), []);
  assert.deepEqual(suggestionsFor({ tags: [] }), []);
  assert.deepEqual(suggestionsFor({ tags: [], suggestedTags: [7, null, s('', 'new'), s('a', 'new'), s('a', 'new')] }), [s('a', 'new')]);
  const many = ['a', 'b', 'c', 'd'].map((t) => s(t, 'new'));
  assert.deepEqual(suggestionsFor({ tags: [], suggestedTags: many }).map((x) => x.tag), ['a', 'b', 'c']);
  assert.deepEqual(suggestionsFor({ tags: Array.from({ length: 10 }, (_, i) => `t${i}`), suggestedTags: [s('x', 'new')] }), []);
});

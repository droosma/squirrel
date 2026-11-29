import { test } from 'node:test';
import assert from 'node:assert/strict';
import { buildQuery, editBody, failureMessage, hasFilters, parseFilters } from '../lib/list-api.js';

const DEFAULT = { status: '', sourceType: '', q: '', tags: [], untagged: false, archived: 'false' };

test('buildQuery: the default view sends no parameters', () => {
  assert.equal(buildQuery(DEFAULT).toString(), '');
  assert.equal(hasFilters(DEFAULT), false);
});

test('buildQuery: q is trimmed, tags repeat (AND), archived only when not the default', () => {
  const query = buildQuery({ ...DEFAULT, q: '  rust async ', tags: ['Rust', 'go'], archived: 'all', status: 'captured' });
  assert.equal(query.toString(), 'status=captured&q=rust+async&tag=rust&tag=go&archived=all');
});

test('buildQuery: never sends untagged together with tag (the server answers invalid-filter)', () => {
  assert.equal(buildQuery({ ...DEFAULT, untagged: true }).toString(), 'untagged=true');
  assert.equal(buildQuery({ ...DEFAULT, untagged: true, tags: ['a'] }).toString(), 'tag=a');
});

test('buildQuery: limits q to 200 characters and tags to 10; drops tags that normalize to empty', () => {
  const query = buildQuery({ ...DEFAULT, q: 'x'.repeat(250), tags: ['🔥', ...Array.from({ length: 12 }, (_, i) => `t${i}`)] });
  assert.equal(query.get('q').length, 200);
  assert.equal(query.getAll('tag').length, 10);
  assert.equal(query.getAll('tag')[0], 't0');
});

test('buildQuery: adds the continuation token with the same filters', () => {
  assert.equal(buildQuery({ ...DEFAULT, tags: ['a'] }, 'tok').toString(), 'tag=a&continuationToken=tok');
});

test('parseFilters reads the page URL and drops invalid values', () => {
  const f = parseFilters(new URLSearchParams('q=hi&tag=Rust&tag=rust&untagged=true&archived=maybe'));
  assert.deepEqual(f, { status: '', sourceType: '', q: 'hi', tags: ['rust'], untagged: false, archived: 'false' });
  assert.equal(parseFilters(new URLSearchParams('untagged=true&archived=true')).untagged, true);
  assert.equal(parseFilters(new URLSearchParams('archived=true')).archived, 'true');
});

test('parseFilters and buildQuery round-trip', () => {
  const query = 'q=a+b&tag=x&tag=y&archived=true';
  assert.equal(buildQuery(parseFilters(new URLSearchParams(query))).toString(), query);
});

test('editBody sends only the fields that changed', () => {
  const item = { note: 'old', tags: ['a', 'b'] };
  assert.equal(editBody(item, { note: 'old', tags: ['a', 'b'] }), null);
  assert.deepEqual(editBody(item, { note: null, tags: ['a', 'b'] }), { note: null });
  assert.deepEqual(editBody(item, { note: 'old', tags: ['b', 'a'] }), { tags: ['b', 'a'] });
  assert.deepEqual(editBody({ note: null }, { note: null, tags: [] }), null); // a v1 item without tags
  assert.deepEqual(editBody({}, { note: 'n', tags: ['x'] }), { note: 'n', tags: ['x'] });
});

test('failureMessage says clearly when the device is offline', () => {
  assert.match(failureMessage({ offline: true }), /offline/i);
  assert.match(failureMessage({ status: 401 }), /log in/);
  assert.match(failureMessage({ status: 400, error: { message: 'Too long.' } }), /Too long/);
  assert.match(failureMessage({ status: 503 }), /503/);
});

import { test } from 'node:test';
import assert from 'node:assert/strict';
import { activeFilterCount, groupCount, displayUrl, archiveOutcome, isProblem, showsRetry, problemLine, rowHeading, suggestionPatch, toneFor } from '../lib/row-rules.js';
import { suggestionsFor } from '../lib/suggestions.js';

test('suggestionPatch adds the tapped tag after the item tags', () => {
  assert.deepEqual(suggestionPatch({ tags: ['a'] }, 'b'), { tags: ['a', 'b'] });
  assert.deepEqual(suggestionPatch({}, 'b'), { tags: ['b'] });
});

test('suggestionPatch does not duplicate a tag and does not change the item', () => {
  const item = { tags: ['a'] };
  assert.deepEqual(suggestionPatch(item, 'a'), { tags: ['a'] });
  suggestionPatch(item, 'b');
  assert.deepEqual(item.tags, ['a']);
});

test('a tapped suggestion leaves the suggestion list of the replaced row (suggestion state)', () => {
  const item = { tags: [], suggestedTags: [{ tag: 'x', kind: 'new' }, { tag: 'y', kind: 'existing' }] };
  const next = { ...item, ...suggestionPatch(item, 'x') };
  assert.deepEqual(suggestionsFor(item).map((s) => s.tag), ['x', 'y']);
  assert.deepEqual(suggestionsFor(next).map((s) => s.tag), ['y']);
});

test('archiveOutcome: the row stays when it still matches the Show filter, else it leaves', () => {
  assert.equal(archiveOutcome('all', true), 'replace');
  assert.equal(archiveOutcome('all', false), 'replace');
  assert.equal(archiveOutcome('false', true), 'remove'); // Active list, item now archived
  assert.equal(archiveOutcome('false', false), 'replace');
  assert.equal(archiveOutcome('true', false), 'remove'); // Archived list, item now restored
  assert.equal(archiveOutcome('true', true), 'replace');
});

test('toneFor maps each status to its tone', () => {
  const table = {
    captured: 'info', processing: 'info', summarised: 'ok', processed: 'ok',
    'needs-extractor': 'attn', 'blocked-quota': 'attn', failed: 'danger', 'blocked-auth': 'danger',
  };
  for (const [status, tone] of Object.entries(table)) assert.equal(toneFor(status), tone, status);
  assert.equal(toneFor(undefined), null);
  assert.equal(toneFor('weird'), null);
  assert.equal(toneFor('toString'), null);
});

test('isProblem is true for the four problem statuses only', () => {
  for (const status of ['failed', 'needs-extractor', 'blocked-auth', 'blocked-quota']) assert.equal(isProblem(status), true, status);
  for (const status of ['captured', 'processing', 'summarised', 'processed', undefined]) assert.equal(isProblem(status), false, String(status));
});

test('showsRetry: every problem status except blocked-quota', () => {
  for (const [status, want] of [['failed', true], ['needs-extractor', true], ['blocked-auth', true], ['blocked-quota', false], ['processed', false], [undefined, false]]) assert.equal(showsRetry(status), want, String(status));
});

test('activeFilterCount counts status, source, a non-default show, untagged and each tag', () => {
  const base = { status: [], sourceType: [], archived: 'false', untagged: false, tags: [] };
  assert.equal(activeFilterCount(base), 0);
  assert.equal(activeFilterCount({ ...base, status: ['failed'] }), 1);
  assert.equal(activeFilterCount({ ...base, archived: 'all' }), 1);
  assert.equal(activeFilterCount({ ...base, untagged: true }), 1);
  assert.equal(activeFilterCount({ ...base, tags: ['a', 'b'] }), 2);
  assert.equal(activeFilterCount({ status: ['failed'], sourceType: ['web'], archived: 'true', untagged: true, tags: ['a'] }), 5);
});

test('displayUrl drops the scheme and a leading www', () => {
  assert.equal(displayUrl('https://www.instagram.com/reel/abc/'), 'instagram.com/reel/abc/');
  assert.equal(displayUrl('http://example.com/a'), 'example.com/a');
  assert.equal(displayUrl('https://example.com'), 'example.com');
  assert.equal(displayUrl('https://youtube.com/watch?v=x'), 'youtube.com/watch?v=x');
  assert.equal(displayUrl('not a url'), 'not a url');
});

test('groupCount adds the statuses of a group and treats absent as 0', () => {
  const counts = { failed: 2, 'blocked-auth': 1, 'blocked-quota': 3 };
  assert.equal(groupCount(counts, 'failed'), 2);
  assert.equal(groupCount(counts, 'blocked'), 4);
  assert.equal(groupCount(counts, 'captured'), 0);
  assert.equal(groupCount(undefined, 'web'), 0);
});

test('activeFilterCount counts blocked as one and each source', () => {
  const base = { archived: 'false', untagged: false, tags: [] };
  assert.equal(activeFilterCount({ ...base, status: ['blocked-auth', 'blocked-quota', 'failed'], sourceType: ['web'] }), 3);
});

test('rowHeading shows the short link once for an untitled row', () => {
  const url = 'https://www.example.com/members/article';
  assert.deepEqual(rowHeading({ title: 'T', url }), { title: 'T', showUrlLine: true });
  assert.deepEqual(rowHeading({ title: 'T' }), { title: 'T', showUrlLine: false });
  assert.deepEqual(rowHeading({ url }), { title: 'example.com/members/article', showUrlLine: false });
  assert.deepEqual(rowHeading({}), { title: '(no title)', showUrlLine: false });
});

test('problemLine is step: message, or null without a problem', () => {
  assert.equal(problemLine({ status: 'failed', problem: { step: 'fetch', message: 'the page answered 403' } }), 'fetch: the page answered 403');
  assert.equal(problemLine({ status: 'failed', problem: null }), null);
  assert.equal(problemLine({ status: 'failed' }), null);
  assert.equal(problemLine({ status: 'blocked-quota', problem: { step: 'summarise', message: 'limit' } }), 'summarise: limit');
});

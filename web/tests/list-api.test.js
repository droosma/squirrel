import { test } from 'node:test';
import assert from 'node:assert/strict';
import { buildQuery, editBody, failureMessage, hasFilters, linkCountLabel, parseFilters, patchCapture, statusHelp } from '../lib/list-api.js';

const DEFAULT = { status: [], sourceType: [], q: '', tags: [], untagged: false, archived: 'false' };

test('buildQuery: the default view sends no parameters', () => {
  assert.equal(buildQuery(DEFAULT).toString(), '');
  assert.equal(hasFilters(DEFAULT), false);
});

test('buildQuery: q is trimmed, tags repeat (AND), archived only when not the default', () => {
  const query = buildQuery({ ...DEFAULT, q: '  rust async ', tags: ['Rust', 'go'], archived: 'all', status: ['captured'] });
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
  assert.deepEqual(f, { status: [], sourceType: [], q: 'hi', tags: ['rust'], untagged: false, archived: 'false' });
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

test('patchCapture: 200 returns the item; the request is a same-origin PATCH with a JSON body', async () => {
  let call;
  const result = await patchCapture('a b', { note: 'n', tags: ['x'] }, async (url, init) => {
    call = { url, init };
    return { ok: true, status: 200, type: 'basic', json: async () => ({ id: 'a b', note: 'n' }) };
  });
  assert.deepEqual(result, { ok: true, body: { id: 'a b', note: 'n' } });
  assert.equal(call.url, '/api/captures/a%20b');
  assert.equal(call.init.method, 'PATCH');
  assert.equal(call.init.redirect, 'manual');
  assert.deepEqual(JSON.parse(call.init.body), { note: 'n', tags: ['x'] });
});

test('patchCapture: offline, errors and a login redirect give a result for failureMessage', async () => {
  const offline = await patchCapture('a', {}, async () => { throw new TypeError('Failed to fetch'); });
  assert.deepEqual(offline, { offline: true });
  assert.match(failureMessage(offline), /offline/);
  const notFound = await patchCapture('a', {}, async () => ({ ok: false, status: 404, type: 'basic', json: async () => ({ error: 'not-found' }) }));
  assert.deepEqual(notFound, { status: 404, error: { error: 'not-found' } });
  const redirect = await patchCapture('a', {}, async () => ({ ok: false, status: 0, type: 'opaqueredirect', json: async () => { throw new Error('no body'); } }));
  assert.deepEqual(redirect, { status: 401, error: null });
});

test('reprocessBody keeps a known step and defaults to fetch', async () => {
  const { reprocessBody } = await import('../lib/list-api.js');
  assert.deepEqual(reprocessBody('summarise'), { fromStep: 'summarise' });
  assert.deepEqual(reprocessBody('learnings'), { fromStep: 'learnings' });
  assert.deepEqual(reprocessBody('nope'), { fromStep: 'fetch' });
});

test('stepLines shows status and error per step, and a hint when empty', async () => {
  const { stepLines } = await import('../lib/list-api.js');
  assert.deepEqual(stepLines([]), ['No step results yet.']);
  const [line] = stepLines([{ step: 'fetch', status: 'failed', handler: 'GenericHttpFetch', version: '1', runId: 'r1', error: 'boom' }]);
  assert.equal(line, 'fetch: failed | GenericHttpFetch v1 | run r1 | error: boom');
});

test('failureMessage uses the given verb', async () => {
  const { failureMessage } = await import('../lib/list-api.js');
  assert.match(failureMessage({ status: 500 }, 'Not queued'), /^Not queued \(HTTP 500\)/);
});

test('statusHelp: explains the three blocked statuses and nothing else', () => {
  for (const status of ['needs-extractor', 'blocked-auth', 'blocked-quota']) assert.notEqual(statusHelp(status), '');
  assert.match(statusHelp('blocked-auth'), /Reprocess/);
  assert.equal(statusHelp('summarised'), '');
  assert.equal(statusHelp('something-new'), '');
});

test('linkCountLabel: singular only for 1', () => {
  assert.deepEqual([0, 1, 2].map(linkCountLabel), ['0 links', '1 link', '2 links']);
});

test('parseFilters and buildQuery round trip lists of status and sourceType', () => {
  const search = 'status=failed&status=blocked-auth&status=blocked-quota&sourceType=web&sourceType=github';
  const f = parseFilters(new URLSearchParams(search));
  assert.deepEqual(f.status, ['failed', 'blocked-auth', 'blocked-quota']);
  assert.deepEqual(f.sourceType, ['web', 'github']);
  assert.equal(buildQuery(f).toString(), search);
  assert.deepEqual(parseFilters(new URLSearchParams('')).status, []);
});

test('matchesFilters: status, source, archived, tags and search terms combine with AND', async () => {
  const { matchesFilters } = await import('../lib/list-api.js');
  const item = { status: 'captured', sourceType: 'web', title: 'Rust Ownership', url: 'https://example.com/a', tags: ['rust'], archivedAt: null };
  const f = (over) => ({ ...DEFAULT, ...over });
  assert.equal(matchesFilters(item, DEFAULT), true);
  assert.equal(matchesFilters(item, f({ q: 'ownership RUST' })), true);
  assert.equal(matchesFilters(item, f({ q: 'python' })), false);
  assert.equal(matchesFilters(item, f({ status: ['failed'] })), false);
  assert.equal(matchesFilters(item, f({ sourceType: ['web'], tags: ['rust'] })), true);
  assert.equal(matchesFilters(item, f({ untagged: true })), false);
  assert.equal(matchesFilters({ ...item, archivedAt: 'x' }, DEFAULT), false);
  assert.equal(matchesFilters({ ...item, archivedAt: 'x' }, f({ archived: 'all' })), true);
});

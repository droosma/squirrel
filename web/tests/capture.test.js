import { test } from 'node:test';
import assert from 'node:assert/strict';
import {
  buildCapture, captureBody, findFirstHttpUrl, isHttpUrl, linksOf, normalizeNote, NOTE_MAX, resolveUrl, summaryOf, toRequestBody, validateAddUrl,
} from '../lib/capture.js';

test('resolveUrl step 1: uses url when it is an absolute http(s) URL', () => {
  assert.equal(resolveUrl({ url: 'https://example.com/a', text: 'https://other.com' }), 'https://example.com/a');
  assert.equal(resolveUrl({ url: '  http://example.com/a  ' }), 'http://example.com/a');
});

test('resolveUrl step 2: Android leaves url empty and puts the URL in text with other words', () => {
  const share = { url: '', title: 'Cool article', text: 'Look at this: https://example.com/post?id=7 via App' };
  assert.equal(resolveUrl(share), 'https://example.com/post?id=7');
});

test('resolveUrl step 2: skips a url that is not http(s) and falls back to text', () => {
  assert.equal(resolveUrl({ url: 'ftp://example.com/x', text: 'https://example.com/y' }), 'https://example.com/y');
  assert.equal(resolveUrl({ url: '/relative/path', text: 'https://example.com/y' }), 'https://example.com/y');
  assert.equal(resolveUrl({ url: 'javascript:alert(1)', text: 'see https://example.com/y' }), 'https://example.com/y');
});

test('resolveUrl step 3: uses title when text has no URL', () => {
  assert.equal(resolveUrl({ url: null, text: 'no link here', title: 'Title https://example.com/t' }), 'https://example.com/t');
});

test('resolveUrl step 4: returns null when nothing resolves', () => {
  assert.equal(resolveUrl({ url: null, text: 'just words', title: 'and more words' }), null);
  assert.equal(resolveUrl({}), null);
  assert.equal(resolveUrl(), null);
});

test('findFirstHttpUrl takes the first URL and trims sentence punctuation', () => {
  assert.equal(findFirstHttpUrl('a https://one.com/x. b https://two.com'), 'https://one.com/x');
  assert.equal(findFirstHttpUrl('(see https://example.com/x)'), 'https://example.com/x');
  assert.equal(findFirstHttpUrl('"https://example.com/q?a=1",'), 'https://example.com/q?a=1');
  assert.equal(findFirstHttpUrl('https://en.wikipedia.org/wiki/Acorn_(nut)'), 'https://en.wikipedia.org/wiki/Acorn_(nut)');
  assert.equal(findFirstHttpUrl('HTTPS://Example.com/Path'), 'https://example.com/Path');
  assert.equal(findFirstHttpUrl('https://'), null);
  assert.equal(findFirstHttpUrl(null), null);
});

test('findFirstHttpUrl handles a URL on its own line after text', () => {
  assert.equal(findFirstHttpUrl('Episode 12\nhttps://pca.st/episode/abc?t=120'), 'https://pca.st/episode/abc?t=120');
});

test('isHttpUrl accepts only absolute http and https', () => {
  assert.equal(isHttpUrl('https://a.com'), true);
  assert.equal(isHttpUrl('http://a.com'), true);
  assert.equal(isHttpUrl('mailto:x@a.com'), false);
  assert.equal(isHttpUrl('javascript:alert(1)'), false);
  assert.equal(isHttpUrl('a.com'), false);
  assert.equal(isHttpUrl(42), false);
});

test('buildCapture creates a contract v2 body with UTC time, pwa/1 client and no tags', () => {
  const now = new Date(Date.UTC(2026, 10, 27, 20, 15, 0));
  const capture = buildCapture({ url: '', title: 'T', text: 'https://a.com' }, { id: 'id-1', now });
  assert.deepEqual(capture, {
    schemaVersion: 2,
    id: 'id-1',
    url: null,
    title: 'T',
    text: 'https://a.com',
    note: null,
    capturedAt: '2026-11-27T20:15:00.000Z',
    client: 'pwa/1',
    tags: [],
  });
});

test('buildCapture normalizes the tags', () => {
  const capture = buildCapture({ text: 'https://a.com', tags: ['#AI', 'ai', 'Machine Learning'] }, { id: 'x', now: new Date(0) });
  assert.deepEqual(capture.tags, ['ai', 'machine-learning']);
});

test('buildCapture turns missing, null and blank fields into null', () => {
  const capture = buildCapture({ url: null, title: '   ' }, { id: 'x', now: new Date(0) });
  assert.equal(capture.url, null);
  assert.equal(capture.title, null);
  assert.equal(capture.text, null);
});

test('buildCapture generates a UUID by default', () => {
  const capture = buildCapture({ text: 'https://a.com' });
  assert.match(capture.id, /^[0-9a-f]{8}-[0-9a-f]{4}-4[0-9a-f]{3}-[89ab][0-9a-f]{3}-[0-9a-f]{12}$/);
  assert.ok(capture.capturedAt.endsWith('Z'));
});

test('toRequestBody keeps only contract fields', () => {
  const record = { ...buildCapture({ text: 'https://a.com' }, { id: 'x', now: new Date(0) }), state: 'pending-sync', error: {}, updatedAt: 'y' };
  assert.deepEqual(Object.keys(toRequestBody(record)).sort(),
    ['capturedAt', 'client', 'id', 'note', 'schemaVersion', 'tags', 'text', 'title', 'url']);
});

test('toRequestBody: a v1 record from an older service worker posts as v1 without tags', () => {
  const v1 = { schemaVersion: 1, id: 'x', url: null, title: null, text: 'https://a.com', note: null, capturedAt: 'c', client: 'pwa/1', state: 'pending-sync' };
  const body = toRequestBody(v1);
  assert.equal(body.schemaVersion, 1);
  assert.equal('tags' in body, false);
});

test('normalizeNote trims, maps empty to null and enforces the 2000 limit', () => {
  assert.deepEqual(normalizeNote('  hi  '), { note: 'hi', error: null });
  assert.deepEqual(normalizeNote('   '), { note: null, error: null });
  assert.deepEqual(normalizeNote(null), { note: null, error: null });
  assert.equal(normalizeNote('x'.repeat(NOTE_MAX)).error, null);
  assert.notEqual(normalizeNote('x'.repeat(NOTE_MAX + 1)).error, null);
});

test('contract tokenizing: ends at whitespace, strips trailing chars, repeats until stable', () => {
  // Ends at the first whitespace.
  assert.equal(findFirstHttpUrl('https://a.com/x\tnext'), 'https://a.com/x');
  // Each of .,;:!?'" is stripped from the end.
  for (const ch of ['.', ',', ';', ':', '!', '?', "'", '"']) {
    assert.equal(findFirstHttpUrl(`https://a.com/x${ch}`), 'https://a.com/x', `char ${ch}`);
  }
  // Repeat: punctuation, then an unbalanced bracket, then punctuation again.
  assert.equal(findFirstHttpUrl('(https://a.com/x.)'), 'https://a.com/x');
  assert.equal(findFirstHttpUrl('[https://a.com/x!])."'), 'https://a.com/x');
  assert.equal(findFirstHttpUrl('https://a.com/x)))'), 'https://a.com/x');
  // Balanced brackets stay.
  assert.equal(findFirstHttpUrl('https://a.com/A_(b).'), 'https://a.com/A_(b)');
  assert.equal(findFirstHttpUrl('https://a.com/[1]'), 'https://a.com/[1]');
});

test('summaryOf reads the top-level summary only', () => {
  assert.equal(summaryOf({ summary: 'S' }), 'S');
  assert.equal(summaryOf({ summary: null, steps: [{ step: 'summarise', result: 'R' }] }), null);
  assert.equal(summaryOf({}), null);
});

test('linksOf keeps https links with a known status and keeps a guess marked as a guess', () => {
  const item = { links: [
    { url: 'https://github.com/a/b', status: 'confirmed', title: 'a/b' },
    { url: 'https://github.com/c/d', status: 'guess', title: 'c/d' },
    { url: 'javascript:alert(1)', status: 'confirmed', title: 'x' },
    { url: 'http://github.com/e/f', status: 'confirmed', title: 'y' },
    { url: 'https://github.com/g/h', status: 'verified', title: 'z' },
    null,
  ] };
  assert.deepEqual(linksOf(item).map((l) => [l.url, l.status]), [['https://github.com/a/b', 'confirmed'], ['https://github.com/c/d', 'guess']]);
  assert.deepEqual(linksOf({ links: null }), []);
  assert.deepEqual(linksOf({}), []);
});

test('validateAddUrl: trims, requires http or https, gives an error otherwise', () => {
  assert.deepEqual(validateAddUrl('  https://example.com/a  '), { url: 'https://example.com/a', error: null });
  assert.equal(validateAddUrl('http://example.com').error, null);
  for (const bad of ['', '   ', 'example.com', 'ftp://example.com', 'javascript:alert(1)', 'https://', null]) {
    const out = validateAddUrl(bad);
    assert.equal(out.url, null, String(bad));
    assert.ok(out.error, String(bad));
  }
});

test('the reading queue switch: on sends queue true, off sends queue false, a record without it sends none', () => {
  const record = buildCapture({ url: 'https://a.com/x' });
  for (const queue of [true, false]) {
    const saved = { ...record, ...captureBody({ url: record.url, note: null, tags: [], queue }) };
    assert.equal(toRequestBody(saved).queue, queue);
  }
  assert.equal('queue' in toRequestBody(record), false);
});

import { test } from 'node:test';
import assert from 'node:assert/strict';
import { hostOf, matchTags, normalizeTag, normalizeTags, parseTagList, suggestTags, TAGS_MAX } from '../lib/tags.js';

test('normalizeTag: the contract examples', () => {
  assert.equal(normalizeTag('  #Machine Learning '), 'machine-learning');
  assert.equal(normalizeTag('AI/ML'), 'ai-ml');
  assert.equal(normalizeTag('rock_n_roll'), 'rock-n-roll');
  assert.equal(normalizeTag('C++'), 'c++');
  assert.equal(normalizeTag('.NET'), '.net');
  assert.equal(normalizeTag('c#'), 'c#');
  assert.equal(normalizeTag('Café'), 'café');
  assert.equal(normalizeTag('日本語'), '日本語');
  assert.equal(normalizeTag('###'), null);
  assert.equal(normalizeTag('🔥'), null);
  assert.equal(normalizeTag('   '), null);
});

test('normalizeTag: NFC, so a decomposed é equals a composed é', () => {
  assert.equal(normalizeTag('Café'), 'café');
});

test('normalizeTag: combining marks and decimal digits stay; other symbols become a dash', () => {
  assert.equal(normalizeTag('हिन्दी'), 'हिन्दी'); // Devanagari with Mn/Mc marks
  assert.equal(normalizeTag('web3'), 'web3');
  assert.equal(normalizeTag("don't, stop"), 'don-t-stop');
  assert.equal(normalizeTag('a\tb\nc'), 'a-b-c');
  assert.equal(normalizeTag('½ & ²'), null); // No and Nl are not Nd
});

test('normalizeTag: runs of spaces and dashes become one dash; dashes at the ends go', () => {
  assert.equal(normalizeTag('--a -- b--'), 'a-b');
  assert.equal(normalizeTag('a - - b'), 'a-b');
  assert.equal(normalizeTag('-'), null);
});

test('normalizeTag: only # at the start is removed, after the first trim (step order)', () => {
  assert.equal(normalizeTag('##rust#'), 'rust#');
  assert.equal(normalizeTag(' # # rust'), '#-rust'); // the second # comes after a space, so it stays
  assert.equal(normalizeTag('-#foo'), '#foo'); // step 4 sees "-#foo"; step 5 then removes the dash
});

test('normalizeTag: cuts at 40 code points, then removes a dash at the end', () => {
  assert.equal(normalizeTag('a'.repeat(50)), 'a'.repeat(40));
  assert.equal(normalizeTag(`${'a'.repeat(39)} b`), 'a'.repeat(39));
  const emoji = '𝒳'.repeat(45); // letters outside the BMP: 2 UTF-16 units each
  assert.equal(Array.from(normalizeTag(emoji)).length, 40);
});

test('normalizeTag: non-strings are dropped', () => {
  assert.equal(normalizeTag(null), null);
  assert.equal(normalizeTag(7), null);
});

test('normalizeTags: normalize, drop empty, drop duplicates keeping the first, keep 10', () => {
  assert.deepEqual(normalizeTags(['Rust', '🔥', ' rust', 'Go', '#go']), ['rust', 'go']);
  const many = Array.from({ length: 15 }, (_, i) => `t${i}`);
  assert.deepEqual(normalizeTags(many), many.slice(0, TAGS_MAX));
  assert.deepEqual(normalizeTags(null), []);
});

test('hostOf: contract example and edge cases', () => {
  assert.equal(hostOf('https://www.GitHub.com:443/x'), 'github.com');
  assert.equal(hostOf('https://www.www.example.com/'), 'www.example.com');
  assert.equal(hostOf('https://bücher.example/'), 'xn--bcher-kva.example');
  assert.equal(hostOf('not a url'), null);
});

const LIST = parseTagList({
  tags: [
    { tag: 'rust', count: 12, lastUsedAt: '2026-11-20T00:00:00.000Z', hosts: [{ host: 'github.com', count: 7 }] },
    { tag: 'video', count: 9, lastUsedAt: '2026-11-01T00:00:00.000Z', hosts: [{ host: 'youtube.com', count: 9 }] },
    { tag: 'tools', count: 5, lastUsedAt: '2026-11-28T00:00:00.000Z', hosts: [{ host: 'github.com', count: 2 }] },
    { tag: 'go', count: 4, lastUsedAt: '2026-11-25T00:00:00.000Z', hosts: [{ host: 'github.com', count: 2 }] },
    { tag: 'reading', count: 3, lastUsedAt: '2026-10-01T00:00:00.000Z', hosts: [] },
  ],
});

test('parseTagList: skips entries with a wrong shape', () => {
  assert.deepEqual(parseTagList({ tags: [{ tag: 1 }, null, { tag: 'a' }] }), [{ tag: 'a', count: 0, lastUsedAt: '', hosts: [] }]);
  assert.deepEqual(parseTagList(null), []);
});

test('suggestTags: same site first (by host count, then lastUsedAt), then recent, then frequent', () => {
  const s = suggestTags(LIST, { url: 'https://www.github.com/a/b', perGroup: 2 });
  assert.deepEqual(s, [
    { tag: 'rust', group: 'site' },
    { tag: 'tools', group: 'site' }, // same host count as go, but used later
    { tag: 'go', group: 'recent' },
    { tag: 'video', group: 'recent' }, // rust and tools are shown already
    { tag: 'reading', group: 'frequent' },
  ]);
});

test('suggestTags: skips chosen tags; no URL means no same-site group', () => {
  const s = suggestTags(LIST, { chosen: ['tools'], perGroup: 2 });
  assert.deepEqual(s.map((x) => `${x.group}:${x.tag}`), ['recent:go', 'recent:rust', 'frequent:video', 'frequent:reading']);
});

test('suggestTags: an empty list gives no suggestions', () => {
  assert.deepEqual(suggestTags([], { url: 'https://github.com' }), []);
});

test('matchTags: prefix on the normalized input, most used first, chosen skipped', () => {
  assert.deepEqual(matchTags(LIST, 'R'), ['rust', 'reading']);
  assert.deepEqual(matchTags(LIST, ' #r', { chosen: ['rust'] }), ['reading']);
  assert.deepEqual(matchTags(LIST, '🔥'), []);
});

import { test } from 'node:test';
import assert from 'node:assert/strict';
import { foundViaOf, linksBesideThings, relatedOf } from '../lib/found.js';

const repo = 'https://github.com/o/r';

const thing = (status, url = repo) => ({ kind: 'tool', label: 'Tools', name: 'A', status, url });

test('linksBesideThings: the address of a thing is not listed again', () => {
  const links = [
    { url: 'https://github.com/O/R/', status: 'confirmed', title: 'O/R' },
    { url: 'https://github.com/o/other', status: 'confirmed', title: 'o/other' },
  ];
  assert.deepEqual(linksBesideThings({ links, things: [thing('confirmed')] }).map((l) => l.title), ['o/other']);
  assert.equal(linksBesideThings({ links }).length, 2);
});

test('linksBesideThings: a confirmed repository hides a guess link, a guess and another site do not', () => {
  const links = [
    { url: 'https://github.com/x/efficiency', status: 'guess', title: 'x/efficiency' },
    { url: 'https://github.com/o/other', status: 'confirmed', title: 'o/other' },
  ];
  assert.deepEqual(linksBesideThings({ links, things: [thing('confirmed')] }).map((l) => l.title), ['o/other']);
  assert.equal(linksBesideThings({ links, things: [thing('guess')] }).length, 2);
  assert.equal(linksBesideThings({ links, things: [thing('confirmed', 'https://www.goodreads.com/book/isbn/1')] }).length, 2);
});

test('foundViaOf: the badge goes to the source item', () => {
  assert.deepEqual(foundViaOf({ foundVia: { id: 'a b', title: 'Reel' } }), { href: '/index.html?item=a%20b', label: 'found via Reel' });
  assert.equal(foundViaOf({ foundVia: { id: 'a', title: null } }).label, 'found via another item');
  assert.equal(foundViaOf({ foundVia: null }), null);
});

test('relatedOf: title, else url', () => {
  assert.deepEqual(relatedOf({ related: [{ id: 'v', title: null, url: 'https://youtu.be/x', sourceType: 'youtube', relation: 'mentions' }] }), [
    { href: '/index.html?item=v', sourceType: 'youtube', label: 'https://youtu.be/x' },
  ]);
  assert.deepEqual(relatedOf({ related: null }), []);
});

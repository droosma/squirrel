import { test } from 'node:test';
import assert from 'node:assert/strict';
import { foundViaOf, linksBesideTools, relatedOf, toolsOf } from '../lib/found.js';

const repo = 'https://github.com/o/r';

test('toolsOf: a repository for confirmed and guess, only the name otherwise', () => {
  const rows = toolsOf({ tools: [
    { name: 'A', status: 'confirmed', url: repo, title: 'o/r' },
    { name: 'B', status: 'guess', url: repo, title: null },
    { name: 'C', status: 'none', url: repo, title: 'o/r' },
    { name: 'D', status: 'confirmed', url: 'javascript:alert(1)', title: 'x' },
    { name: 'E', status: 'guess', url: 'http://github.com/o/r', title: 'x' },
    { name: '' },
    null,
  ] });
  assert.deepEqual(rows, [
    { name: 'A', url: repo, title: 'o/r', guess: false },
    { name: 'B', url: repo, title: repo, guess: true },
    ...['C', 'D', 'E'].map((name) => ({ name, url: null, title: null, guess: false })),
  ]);
  assert.deepEqual(toolsOf({ tools: null }), []);
});

test('linksBesideTools: a repository of a tool is not listed again', () => {
  const links = [
    { url: 'https://github.com/O/R/', status: 'confirmed', title: 'O/R' },
    { url: 'https://github.com/o/other', status: 'confirmed', title: 'o/other' },
  ];
  const tools = [{ name: 'A', status: 'confirmed', url: repo, title: 'o/r' }];
  assert.deepEqual(linksBesideTools({ links, tools }).map((l) => l.title), ['o/other']);
  assert.equal(linksBesideTools({ links }).length, 2);
});

test('linksBesideTools: a confirmed tool hides a guess link, a guessed tool does not', () => {
  const links = [
    { url: 'https://github.com/x/efficiency', status: 'guess', title: 'x/efficiency' },
    { url: 'https://github.com/o/other', status: 'confirmed', title: 'o/other' },
  ];
  const tool = (status) => [{ name: 'A', status, url: repo, title: 'o/r' }];
  assert.deepEqual(linksBesideTools({ links, tools: tool('confirmed') }).map((l) => l.title), ['o/other']);
  assert.equal(linksBesideTools({ links, tools: tool('guess') }).length, 2);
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

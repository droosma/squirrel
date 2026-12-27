import { test } from 'node:test';
import assert from 'node:assert/strict';
import { readFileSync } from 'node:fs';
import { creatorOf, firstOpening, foundThroughOf, kindOf, rowWords, scoreOf, sharedOf, subjectsOf } from '../lib/learnings.js';

const NOW = Date.parse('2026-12-27T12:00:00.000Z');

test('the line of a row, from a list item and from a full item', () => {
  assert.equal(rowWords({ learningCount: 4, knownLearnings: 3 }), '4 things to learn, 1 new');
  assert.equal(rowWords({ learningCount: 1, knownLearnings: 1 }), '1 thing to learn');
  assert.equal(rowWords({ learnings: [{}, {}], knownLearnings: 0 }), '2 things to learn, 2 new');
  assert.equal(rowWords({ learnings: [] }), 'Nothing to learn');
  assert.equal(rowWords({ learnings: null, learningCount: null }), 'See what it teaches');
});

test('the score needs a known learning, and a first opening or a save of less than a day ago', () => {
  const item = { learnings: [{}, {}], knownLearnings: 1, capturedAt: '2026-12-01T00:00:00.000Z' };
  assert.equal(scoreOf(item, { firstOpen: true, now: NOW }).title, 'You already knew 1 of these 2');
  assert.equal(scoreOf(item, { firstOpen: true, now: NOW }).rest, 'Green is new. The other one was already in your links.');
  assert.equal(scoreOf(item, { firstOpen: false, now: NOW }), null);
  assert.ok(scoreOf({ ...item, capturedAt: '2026-12-26T13:00:00.000Z' }, { firstOpen: false, now: NOW }));
  assert.equal(scoreOf({ ...item, knownLearnings: 0 }, { firstOpen: true, now: NOW }), null);
  assert.equal(scoreOf({ learnings: null, knownLearnings: null }, { firstOpen: true, now: NOW }), null);
  const all = scoreOf({ learnings: [{}], knownLearnings: 1 }, { firstOpen: true, now: NOW });
  assert.deepEqual([all.title, all.rest], ['You already knew this one', 'All of them were already in your links.']);
});

test('a first opening is told once, also after a storage value that is not a list', () => {
  const values = new Map([['squirrel.seenLinks', '{broken']]);
  const storage = { getItem: (k) => values.get(k) ?? null, setItem: (k, v) => values.set(k, v) };
  assert.equal(firstOpening('a', storage), true);
  assert.equal(firstOpening('a', storage), false);
  assert.equal(firstOpening('b', storage), true);
});

test('a storage that refuses the write does not stop the page', () => {
  const storage = { getItem: () => null, setItem: () => { throw new Error('QuotaExceededError'); } };
  assert.equal(firstOpening('a', storage), true);
});

test('the heading of the subjects follows their number and kinds', () => {
  const heading = (sourceType, ...types) => subjectsOf({ sourceType, related: types.map((t, i) => ({ id: `s${i}`, relation: 'mentions', sourceType: t })) }).heading;
  assert.equal(heading('web', 'web'), 'This article is about another article');
  assert.equal(heading('youtube', 'web', 'web'), 'This video is about 2 articles');
  assert.equal(heading('youtube', 'arxiv', 'web'), 'This video is about an article and a paper');
  assert.equal(heading('web', 'web', 'web', 'arxiv'), 'This article is about 2 other articles and a paper');
});

test('the kind of a link in words', () => {
  assert.equal(kindOf('instagram', 'https://instagram.com/reel/x'), 'reel');
  assert.equal(kindOf('instagram', 'https://instagram.com/p/x'), 'post');
  assert.equal(kindOf('web'), 'article');
  assert.equal(kindOf('toString'), 'link');
});

test('a paper is a subject, a repository is not; the link that Squirrel found it in shows once', () => {
  const related = [{ id: 'g', relation: 'mentions', sourceType: 'github' }, { id: 'a', relation: 'mentions', sourceType: 'arxiv', title: 'Paper' }];
  const subjects = subjectsOf({ sourceType: 'youtube', related });
  assert.equal(subjects.heading, 'This video is about a paper');
  assert.deepEqual(subjects.cards.map((c) => c.title), ['Paper']);
  assert.equal(subjectsOf({ related: null }), null);
  assert.deepEqual(foundThroughOf({ foundVia: { id: 'r', title: 'A reel' } }).map((c) => [c.href, c.reason]), [['/link.html?id=r', 'Squirrel found it here']]);
  assert.equal(foundThroughOf({ foundVia: { id: 'r' }, related: [{ id: 'r', relation: 'mentioned-by', sourceType: 'instagram' }] }).length, 1);
});

test('a link that talks about this one, or that this one presents, does not say the same', () => {
  const source = (itemId, about = null) => ({ itemId, about, title: itemId });
  const details = [{ text: 'One', sources: [source('me', 'article'), source('article'), source('reel', 'me'), source('other')] }, null];
  assert.deepEqual(sharedOf({ id: 'me', related: null }, details).map((c) => [c.title, c.reason]), [['other', 'Also says: One']]);
});

test('"More from" needs a name and another link', () => {
  assert.equal(creatorOf({ creator: { name: 'Ada', items: [] } }), null);
  assert.equal(creatorOf({ creator: null }), null);
});

test('the service worker keeps the page of a link for offline use (D44)', () => {
  const shell = readFileSync(new URL('../sw.js', import.meta.url), 'utf8');
  for (const file of ['/link.html', '/link.js', '/learnings.css', '/lib/learnings.js']) assert.ok(shell.includes(`'${file}'`), file);
});

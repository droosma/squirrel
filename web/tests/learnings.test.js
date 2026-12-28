import { test } from 'node:test';
import assert from 'node:assert/strict';
import { readFileSync } from 'node:fs';
import { byOf, creatorOf, firstOpening, foundThroughOf, kindOf, realSourceWords, roleWords, rowWords, sayingWords, scoreOf, sharedOf, subjectsOf , countWords, emptyWords, filterOf, FILTERS, learnedAddress, learnedPath, extractsOf } from '../lib/learnings.js';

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

test('a card says who and when; a confirmed subject says why', () => {
  const day = new Date('2026-12-16T12:00:00.000Z').toLocaleDateString(undefined, { day: 'numeric', month: 'short' });
  const other = { id: 'b', url: 'https://www.claude.dev/x', sourceType: 'web', capturedAt: '2026-12-16T12:00:00.000Z', creator: null };
  const about = (extra) => subjectsOf({ sourceType: 'instagram', related: [{ ...other, relation: 'mentions', ...extra }] }).cards[0].about;
  assert.equal(about({ confirmedFacts: null }), `article · claude.dev · ${day}`);
  assert.equal(about({ confirmedFacts: 0 }), `article · claude.dev · ${day}`);
  assert.equal(about({ confirmedFacts: 1 }), 'claude.dev · found by Squirrel, confirmed on 1 fact');
  assert.equal(about({ confirmedFacts: 3, creator: 'Ada' }), 'Ada · found by Squirrel, confirmed on 3 facts');
  assert.equal(foundThroughOf({ related: [{ ...other, relation: 'mentioned-by', creator: 'Ada' }] })[0].about, `article · Ada · ${day}`);
  assert.equal(creatorOf({ creator: { name: 'Ada', items: [{ ...other, creator: 'Ada' }] } }).cards[0].about, `article · Ada · ${day}`);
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

test('the service worker keeps the pages of a link, a learning and all learnings for offline use (D44)', () => {
  const shell = readFileSync(new URL('../sw.js', import.meta.url), 'utf8');
  for (const file of ['/link.html', '/link.js', '/learning.html', '/learning.js', '/learned.html', '/learned.js', '/learnings.css', '/lib/learnings.js', '/lib/learning-row.js']) assert.ok(shell.includes(`'${file}'`), file);
});

test('the role of each link behind a learning', () => {
  const sources = [{ itemId: 'blog', original: true, about: null }, { itemId: 'reel', about: 'blog' }, { itemId: 'guard', about: null }, { itemId: 'other', about: 'guard' }];
  assert.deepEqual(sources.map((s) => roleWords(s, sources)), ['The original', 'About the original', 'Says it too', 'Says it too']);
});

test('the line about real sources says which links only repeat', () => {
  const blog = { itemId: 'blog', sourceType: 'web', about: null };
  const reel = (itemId, about = 'blog') => ({ itemId, sourceType: 'instagram', url: `https://instagram.com/reel/${itemId}`, about });
  const paper = { itemId: 'paper', sourceType: 'arxiv', about: null };
  assert.equal(realSourceWords([blog]), null);
  assert.equal(realSourceWords([blog, paper]), null);
  assert.equal(realSourceWords([blog, reel('a')]), 'One real source: the reel talks about the article.');
  assert.equal(realSourceWords([blog, reel('a'), reel('b')]), 'One real source: 2 links talk about the article.');
  assert.equal(realSourceWords([blog, paper, reel('a')]), '2 real sources: one reel only repeats the article.');
  assert.equal(realSourceWords([blog, paper, reel('a'), reel('b', 'paper'), reel('c')]), '2 real sources: 3 links only repeat the others.');
  assert.equal(realSourceWords([reel('a', 'gone')]), null);
  assert.equal(realSourceWords([blog, reel('a', 'gone')]), null);
  assert.equal(realSourceWords([blog, reel('a'), reel('b', 'gone')]), '2 real sources: one reel only repeats the article.');
  assert.equal(sayingWords(0), 'No link says this any more');
  assert.equal(sayingWords(1), 'One link says it');
  assert.equal(sayingWords(5), '5 of your links say it');
});

test('the list of all learnings: the filter and the topic are in the address and in the request', () => {
  const [heard, newest, todo] = FILTERS;
  assert.equal(filterOf('?filter=todo'), todo);
  assert.equal(filterOf('?filter=other'), heard);
  assert.equal(learnedAddress(heard, null), '/learned.html');
  assert.equal(learnedAddress(todo, 't 1'), '/learned.html?filter=todo&topicId=t+1');
  assert.equal(learnedPath(heard, null, null), '/api/learnings');
  assert.equal(learnedPath(newest, null, '50|x'), '/api/learnings?sort=newest&continuationToken=50%7Cx');
  assert.equal(learnedPath(todo, 't1', null), '/api/learnings?todo=true&topicId=t1');
});

test('the words of the list: counts, ticks, the topic and the two empty lists', () => {
  assert.equal(countWords(1, 0, null, 1), '1 learning from 1 link.');
  assert.equal(countWords(9, 2, 'Agents', 4), '9 learnings in “Agents” from 4 links. You do 2 of them.');
  assert.equal(countWords(9, 0, null, 4), '9 learnings from 4 links.');
  assert.equal(countWords(0, 0, '', 0), '0 learnings in this topic.');
  assert.match(emptyWords(0), /next link that you save\. Older links follow by themselves/);
  assert.equal(emptyWords(3), 'You do all of them.');
});

test('a link is from its creator, else from its site, and a reel without a creator names neither', () => {
  assert.equal(byOf({ sourceType: 'web', url: 'https://www.claude.dev/post' }), 'claude.dev');
  assert.equal(byOf({ sourceType: 'youtube', url: 'https://youtube.com/watch?v=1', creator: { name: 'Sam' } }), 'Sam');
  assert.equal(byOf({ sourceType: 'instagram', url: 'https://www.instagram.com/reel/abc' }), null);
});

test('each card of "More from" names the creator', () => {
  const more = creatorOf({ creator: { name: 'Ada', items: [{ id: 'b', title: 'B', url: 'https://www.instagram.com/reel/b', sourceType: 'instagram' }] } });
  assert.deepEqual(more.cards.map((c) => c.about), ['reel · Ada']);
});

test('a group of entries shows only with a label and an entry with a text', () => {
  const entries = [{ text: 'A fact.' }, { text: '' }, null];
  assert.deepEqual(extractsOf({ extracts: [{ kind: 'facts', label: 'Facts and numbers', entries }, { kind: 'x', label: 'X', entries: [] }, { kind: 'y', entries }] }),
    [{ label: 'Facts and numbers', entries: [{ text: 'A fact.' }] }]);
  assert.deepEqual(extractsOf({ extracts: null }), []);
});

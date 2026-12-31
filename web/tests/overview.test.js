import { test } from 'node:test';
import assert from 'node:assert/strict';
import { dayHeading, entryOf, firstSentence, kindWord, madeWords, problemWords, untilMidnight } from '../lib/overview.js';

test('each kind of source has its word', () => {
  const table = [
    ['instagram', 'https://instagram.com/reel/a/', 'Reel'], ['instagram', 'https://instagram.com/p/a/', 'Post'], ['web', 'https://example.com/a', 'Article'],
    ['web', 'https://www.goodreads.com/book/show/1', 'Book'], ['youtube', 'https://youtube.com/watch?v=1', 'Video'], ['github', 'https://github.com/a/b', 'Repository'],
    ['arxiv', 'https://arxiv.org/abs/1', 'Paper'], ['podcast', 'https://example.com/e', 'Podcast'], ['reddit', 'https://reddit.com/r/a', 'Post'], ['other', undefined, 'Link'],
  ];
  for (const [sourceType, url, word] of table) assert.equal(kindWord(sourceType, url), word, `${sourceType} ${url}`);
});

test('the day headings at midnight and at New Year', () => {
  const at = (...parts) => new Date(...parts).toISOString();
  const wednesday = new Date(2026, 11, 30, 12);
  assert.equal(dayHeading(at(2026, 11, 30, 0, 0), wednesday), 'Today');
  assert.equal(dayHeading(at(2026, 11, 29, 23, 59), wednesday), 'Yesterday');
  assert.equal(dayHeading(at(2026, 11, 28, 1), wednesday), 'This week');
  assert.equal(dayHeading(at(2026, 11, 27, 23), wednesday), 'Last week');
  assert.equal(dayHeading(at(2026, 11, 21, 1), wednesday), 'Last week');
  assert.equal(dayHeading(at(2026, 11, 20, 23), wednesday), 'December');
  assert.equal(dayHeading(at(2026, 10, 30), wednesday), 'November');
  const newYear = new Date(2027, 0, 1, 0, 0);
  assert.equal(dayHeading(at(2026, 11, 31, 23, 59), newYear), 'Yesterday');
  assert.equal(dayHeading(at(2026, 11, 28, 12), newYear), 'This week');
  assert.equal(dayHeading(at(2026, 11, 1), newYear), 'December 2026');
  assert.equal(dayHeading(at(2027, 0, 1), new Date(2027, 0, 1, 23)), 'Today');
  assert.equal(dayHeading('not a time', newYear), null);
  assert.equal(untilMidnight(new Date(2026, 11, 31, 23, 59, 59)), 1000);
});

test('the first sentence of a summary', () => {
  assert.equal(firstSentence('One thing. And more.'), 'One thing.');
  assert.equal(firstSentence('Version 1.5 is out! Read it.'), 'Version 1.5 is out!');
  assert.equal(firstSentence('No end\nSecond line.'), 'No end');
  assert.equal(firstSentence(null), '');
});

test('finds are counted by their kind, and more than the names end with dots', () => {
  assert.deepEqual(madeWords({ count: 1, kind: 'book', names: ['Dune'] }), { count: '1 book', names: 'Dune' });
  assert.deepEqual(madeWords({ count: 5, kind: 'tool', names: ['a', 'b', 'c', 'd', 'e'] }), { count: '5 tools', names: 'a, b, c, d, e' });
  assert.deepEqual(madeWords({ count: 20, kind: 'mixed', names: ['a', 'b'] }), { count: '20 finds', names: 'a, b…' });
  assert.equal(madeWords(null), null);
});

test('only a blocked or failed row says what to do', () => {
  assert.match(problemWords('blocked'), /Open it/);
  assert.match(problemWords('failed'), /Open it/);
  assert.equal(problemWords(null), null);
});

test('an entry of the overview stays as it is; a full item becomes one and keeps what only the overview says', () => {
  const entry = { id: 'a', state: null };
  assert.equal(entryOf(entry), entry);
  const item = { id: 'a', url: 'https://example.com', sourceType: 'web', capturedAt: 'x', title: 'T', status: 'failed', learnings: [{ isNew: true }, { isNew: true, done: true }, { isNew: false }], archivedAt: null };
  const made = entryOf(item, { minutes: 3, queued: true, made: { count: 1 }, via: { id: 'p' } });
  assert.deepEqual([made.state, made.newLearnings, made.minutes, made.queued, made.made, made.via, made.archived], ['failed', 1, 3, true, { count: 1 }, { id: 'p' }, false]);
  assert.equal(entryOf({ ...item, learnings: undefined, learningCount: 4, knownLearnings: 1, status: 'summarised' }).newLearnings, 3);
  assert.equal(entryOf({ ...item, learnings: null }).newLearnings, 0);
});

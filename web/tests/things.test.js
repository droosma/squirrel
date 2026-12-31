import { test } from 'node:test';
import assert from 'node:assert/strict';
import { factsOf, groupsOf, siteOf, thingsOf, isMaking, pendingWords } from '../lib/things.js';
import { sightingsOf, subjectsOf } from '../lib/learnings.js';

const thing = (over) => ({ kind: 'book', label: 'Books', name: 'Dune', maker: null, said: null, rating: null, status: 'confirmed', url: 'https://www.goodreads.com/book/isbn/1', title: 'Dune', details: {}, itemId: null, ...over });

test('thingsOf: only an https address opens, and only a guess with one asks for an answer', () => {
  const rows = thingsOf({ things: [
    thing({}),
    thing({ name: 'A', status: 'guess', url: 'https://github.com/o/r' }),
    thing({ name: 'B', status: 'none', url: 'https://www.goodreads.com/search?q=B' }),
    thing({ name: 'C', status: 'guess', url: 'javascript:alert(1)' }),
    thing({ name: '' }),
    null,
  ] });
  assert.deepEqual(rows.map((r) => [r.name, r.guess, r.opens]), [
    ['Dune', false, 'Open Dune at Goodreads'],
    ['A', true, 'Open the guess for A at GitHub'],
    ['B', false, 'Search for B at Goodreads'],
    ['C', false, null],
  ]);
  assert.deepEqual(rows[1].answer, { kind: 'book', name: 'A', maker: null, url: 'https://github.com/o/r' });
  assert.deepEqual(thingsOf({ things: null }), []);
});

test('groupsOf: each kind under its label, also a kind that the page does not know', () => {
  const groups = groupsOf(thingsOf({ things: [thing({ kind: 'film', label: 'Films', name: 'Arrival' }), thing({}), thing({ kind: 'film', label: 'Films', name: 'Sicario' })] }));
  assert.deepEqual(groups.map((g) => [g.label, g.things.map((t) => t.name)]), [['Films', ['Arrival', 'Sicario']], ['Books', ['Dune']]]);
});

test('factsOf: author, year, series and the rating of readers with its source', () => {
  assert.deepEqual(factsOf({ maker: 'F. Herbert', details: { author: 'Frank Herbert', year: 1965, series: 'Dune #1', rating: '4.2 of 163 readers', openLibrary: 'OL1W', isbn: '1' } }),
    ['by Frank Herbert', '1965', 'Series: Dune #1', '4.2 of 163 readers, Open Library']);
  assert.deepEqual(factsOf({ maker: 'Ann', details: { rating: '4.0 of 9 readers', isbn: '1' } }), ['by Ann', '4.0 of 9 readers, Google Books']);
  assert.deepEqual(factsOf({ maker: null, details: { unknown: 'x' } }), []);
  assert.deepEqual(factsOf(null), []);
});

test('siteOf: the name of a known site, else the host', () => {
  assert.deepEqual(['https://github.com/o/r', 'https://www.goodreads.com/x', 'https://example.org/a', 'nothing'].map(siteOf), ['GitHub', 'Goodreads', 'example.org', null]);
});

test('sightingsOf: the posts that name a thing, with their words; a thing of a post is not an article that the post is about', () => {
  const related = [
    { id: 'reel', relation: 'mentioned-by', title: 'Ten books', url: 'https://www.instagram.com/reel/a/', sourceType: 'instagram', creator: 'Ada', said: 'Read it', rating: '10/10' },
    { id: 'book', relation: 'mentions', title: 'Dune', url: 'https://www.goodreads.com/book/isbn/1', sourceType: 'web' },
  ];
  assert.deepEqual(sightingsOf({ related }).map((p) => [p.href, p.about, p.said, p.rating]), [['/link.html?id=reel', 'reel · Ada', 'Read it', '10/10']]);
  assert.equal(subjectsOf({ related, things: [thing({ itemId: 'book' })] }), null);
  assert.equal(subjectsOf({ related, things: null }).cards.length, 1);
});

test('a thing waits for its link: now, or tomorrow at the limit of the day', () => {
  const thing = (over) => thingsOf({ things: [{ kind: 'book', name: 'A', status: 'confirmed', ...over }] })[0];
  const now = thing({ pending: true });
  const tomorrow = thing({ pending: true, waits: 'daily-limit' });
  const made = thing({ pending: true, itemId: 'x' });

  assert.equal(pendingWords(now), 'Making a link of it…');
  assert.equal(pendingWords(tomorrow), "Tomorrow: today's limit is reached");
  assert.equal(pendingWords(made), null);
  assert.equal(isMaking([made, tomorrow]), false);
  assert.equal(isMaking([tomorrow, now]), true);
});

import { test } from 'node:test';
import assert from 'node:assert/strict';
import {
  addOpenQuestion, changeResearch, citedParts, followMessages, followResearch, getResearch, IDLE_POLL_MS, kindWords, missingAnswer, NO_SOURCES, numberSources, keepAnswer, kindTone, POLL_MS, questionProblem, readMessages, readResearch, readSource, sendMessage, startingQuestions, startResearch, stateLine, stateWords, unlistedCitations, updatedWords, lookDay, hasWeb, placeName, itemStatusWords, unreadable, declineWeb, webDeclined, keepSource, skipSource, lookForSources, lookAgainWords,
} from '../lib/research.js';
import { hasResearch, orderTopics } from '../lib/topics.js';

const answer = (status, body) => async () => ({ status, ok: status < 300, json: async () => body });

test('each state has its words, and an unknown state shows as it is', () => {
  assert.deepEqual(['pending', 'running', 'waiting-quota', 'failed', 'ready', 'paused'].map(stateWords),
    ['Working on it', 'Working on it', 'Waiting for your Claude limit', 'Stopped with an error', 'Answer ready', 'paused']);
});

test('questionProblem follows the limits of the server', () => {
  assert.equal(questionProblem(' \0 '), 'Write your question first.');
  assert.equal(questionProblem('a'.repeat(501)), 'Keep the question to 500 characters.');
  assert.equal(questionProblem(` ${'a'.repeat(500)} `), null);
});

test('startResearch sends the topic only when there is one', async () => {
  const bodies = [];
  const fetchFn = async (path, init) => { bodies.push([path, init.method, JSON.parse(init.body)]); return { status: 202, json: async () => ({ id: 'r' }) }; };
  assert.deepEqual(await startResearch({ question: 'Why?' }, fetchFn), { research: { id: 'r' } });
  await startResearch({ question: 'Why?', topicId: 't1' }, fetchFn);
  assert.deepEqual(bodies, [['/api/research', 'POST', { question: 'Why?' }], ['/api/research', 'POST', { question: 'Why?', topicId: 't1' }]]);
});

test('startResearch names the reason of a refusal', async () => {
  const why = async (fetchFn, topicId) => (await startResearch({ question: 'q', topicId }, fetchFn)).error;
  assert.equal(await why(answer(409, { error: 'research-exists' })), 'This topic already has research.');
  assert.equal(await why(answer(409, { error: 'too-many-research' })), 'You have 10 research topics that are running. Stop one first.');
  assert.equal(await why(answer(400, { error: 'invalid-question' })), 'Write a question of 1 to 500 characters.');
  assert.equal(await why(answer(404, null)), 'This server cannot do research yet.');
  assert.equal(await why(answer(404, null), 't1'), 'That topic is not there any more.');
  assert.equal(await why(answer(401, null)), 'You are not signed in. Sign in and try again.');
  assert.equal(await why(answer(500, null)), 'Could not start the research. Try again.');
  assert.equal(await why(async () => { throw new Error('offline'); }), 'Could not start the research. Try again.');
});

test('getResearch returns null on an error', async () => {
  assert.equal(await getResearch('r', answer(404, {})), null);
  assert.equal(await getResearch('r', async () => { throw new Error('offline'); }), null);
  assert.deepEqual(await getResearch('r', answer(200, { id: 'r' })), { id: 'r' });
});

test('orderTopics puts research first, then active topics, then suggestions', () => {
  const topics = [{ id: 's', state: 'proposed', researchId: null }, { id: 'x', state: 'archived' }, { id: 'a', state: 'active' }, { id: 'r', state: 'active', researchId: 'r1' }];
  assert.deepEqual(orderTopics(topics).map((t) => t.id), ['r', 'a', 's', 'x']);
});

test('hasResearch is false only for topics without researchId', () => {
  assert.deepEqual([[], [{ researchId: null }], [{ id: 't' }]].map(hasResearch), [true, true, false]);
});

const research = (patch = {}) => ({ status: 'ready', stopped: false, answer: 'A [1]', citations: ['a'], findings: [], sources: [{ id: 'a' }], error: null, ...patch });

test('the state line says that the answer is the old one while a run is busy and after a failed run', () => {
  assert.equal(stateLine(research()), 'Answer ready');
  assert.equal(stateLine(research({ status: 'running' })), 'Working on it. This is the last answer.');
  assert.equal(stateLine(research({ status: 'running', answer: null })), 'Working on it');
  assert.equal(stateLine(research({ status: 'failed', error: 'No luck.' })), 'Stopped with an error: No luck. This is the last answer.');
  assert.equal(stateLine(research({ stopped: true })), 'Stopped. The answer is not renewed.');
  assert.equal(stateLine(research({ answer: null })), 'Up to date');
});

test('missingAnswer names why there is no answer', () => {
  assert.equal(missingAnswer(research({ sources: [] })), NO_SOURCES);
  assert.equal(missingAnswer(research({ sources: [], stopped: true })), 'Nothing saved about this yet.');
  assert.equal(missingAnswer(research({ status: 'pending' })), 'No answer yet. Squirrel is reading your links.');
  assert.equal(missingAnswer(research({ status: 'pending', sources: [] })), 'No answer yet. Squirrel is reading your links.');
  assert.equal(missingAnswer(research({ status: 'waiting-quota' })), 'No answer yet.');
  assert.equal(missingAnswer(research({ status: 'waiting-quota', sources: [] })), 'No answer yet.');
  assert.equal(missingAnswer(research()), 'Your saved links do not hold an answer yet.');
  assert.equal(missingAnswer(research({ status: 'failed' })), 'No answer yet.');
});

test('a finding shows its kind in words, and a kept chat answer says so', () => {
  const words = (kind, origin = 'model') => kindWords({ kind, origin });
  assert.deepEqual([words('agree'), words('one-source'), words('disagree'), words('disagree', 'chat'), words('new')],
    ['Two sources agree', 'One source', 'Your sources disagree', 'Kept from the chat', 'new']);
});

test('sources keep one number on the page, and a deleted item has no source', () => {
  const page = research({ citations: ['gone'], findings: [{ citations: ['other', 'a'] }] });
  assert.deepEqual(unlistedCitations(page), ['gone', 'other']);
  const numbers = numberSources(page, new Map([['gone', null]]));
  assert.deepEqual([...numbers].map(([id, { n, source }]) => [id, n, source]), [['a', 1, { id: 'a' }], ['gone', 2, null], ['other', 3, { id: 'other' }]]);
});

test('citedParts keeps each citation openable', () => {
  assert.deepEqual(citedParts('x [2] y [9]', ['a', 'b']), [{ text: 'x ' }, { id: 'b' }, { text: ' y [9]' }, { text: ' ' }, { id: 'a' }]);
});

test('readSource tells a deleted item from one that cannot be read', async () => {
  assert.equal(await readSource('a', answer(404, null)), null);
  assert.equal(await readSource('a', answer(500, null)), undefined);
  assert.equal(await readSource('a', async () => { throw new Error('offline'); }), undefined);
  assert.equal((await readSource('a', answer(200, { url: 'https://x.example' }))).title, 'https://x.example');
});

test('changeResearch sends a PATCH and names a refusal', async () => {
  let sent;
  assert.deepEqual(await changeResearch('r 1', { stopped: true }, async (path, init) => { sent = [path, init.method, init.body]; return { status: 200, json: async () => ({ id: 'r' }) }; }), { research: { id: 'r' } });
  assert.deepEqual(sent, ['/api/research/r%201', 'PATCH', '{"stopped":true}']);
  assert.equal((await changeResearch('r', {}, answer(404, null))).error, 'This research is not there any more.');
  assert.equal((await changeResearch('r', {}, answer(500, null))).error, 'Could not change the research. Try again.');
  assert.equal((await changeResearch('r', {}, async () => { throw new Error('offline'); })).error, 'Could not change the research. Try again.');
});

test('readResearch throws with the status', async () => {
  await assert.rejects(readResearch('r', answer(404, null)), { status: 404 });
  await assert.rejects(readResearch('r', async () => { throw new Error('offline'); }), { status: 0 });
  await assert.rejects(readResearch('r', async () => ({ type: 'opaqueredirect', ok: false, status: 0 })), { status: 401 });
  assert.deepEqual(await readResearch('r', answer(200, { id: 'r' })), { id: 'r' });
});

test('followResearch polls without a socket, reads on a live message and drops a late read', async (t) => {
  t.mock.timers.enable({ apis: ['setTimeout'] });
  const seen = [];
  const reads = [];
  const follower = followResearch({ id: 'r', onResearch: (r) => seen.push(r.answer), onError: () => seen.push('error'), read: () => new Promise((resolve, reject) => reads.push({ resolve, reject })) });
  const settle = () => new Promise((resolve) => setImmediate(resolve));
  const answered = async (value) => { reads.at(-1).resolve(value); await settle(); };

  follower.refresh();
  await answered({ status: 'running', answer: 'one' });
  t.mock.timers.tick(POLL_MS);
  assert.equal(reads.length, 2);
  await answered({ status: 'ready', answer: 'two' });
  t.mock.timers.tick(POLL_MS);
  assert.equal(reads.length, 2);
  t.mock.timers.tick(IDLE_POLL_MS);
  assert.equal(reads.length, 3);

  follower.setLive(true);
  follower.notify({ id: 'other' });
  assert.equal(reads.length, 4);
  follower.notify({ id: 'r' });
  await answered({ status: 'ready', answer: 'new' });
  reads.at(-2).resolve({ status: 'ready', answer: 'late' });
  await settle();
  t.mock.timers.tick(IDLE_POLL_MS * 2);
  assert.equal(reads.length, 5);

  follower.notify({ id: 'r' });
  reads.at(-1).reject(Object.assign(new Error(), { status: 500 }));
  await settle();
  t.mock.timers.tick(IDLE_POLL_MS);
  assert.equal(reads.length, 7);
  reads.at(-1).reject(Object.assign(new Error(), { status: 404 }));
  await settle();
  t.mock.timers.tick(IDLE_POLL_MS * 2);
  assert.equal(reads.length, 7);
  assert.deepEqual(seen, ['one', 'two', 'new', 'error']);
});

test('followResearch polls fast also with a socket while something is pending', async (t) => {
  t.mock.timers.enable({ apis: ['setTimeout'] });
  let reads = 0;
  let waiting = true;
  const settle = () => new Promise((resolve) => setImmediate(resolve));
  const follower = followResearch({ id: 'r', onResearch: () => {}, onError: () => {}, read: async () => { reads++; return { status: 'ready' }; }, pending: () => waiting });
  follower.setLive(true);
  await settle();
  t.mock.timers.tick(POLL_MS);
  await settle();
  assert.equal(reads, 2);
  waiting = false;
  t.mock.timers.tick(POLL_MS);
  await settle();
  t.mock.timers.tick(IDLE_POLL_MS);
  assert.equal(reads, 3);
  follower.stop();
});

test('followResearch keeps the idle poll running while each retry of the socket reports closed again', async (t) => {
  t.mock.timers.enable({ apis: ['setTimeout'] });
  let reads = 0;
  const follower = followResearch({ id: 'r', onResearch: () => {}, onError: () => {}, read: async () => { reads++; return { status: 'ready' }; } });
  follower.setLive(true);
  await new Promise((resolve) => setImmediate(resolve));
  follower.setLive(false);
  for (let i = 1; i < IDLE_POLL_MS / 15000; i++) {
    t.mock.timers.tick(15000);
    follower.setLive(false);
  }
  t.mock.timers.tick(15000);
  assert.equal(reads, 2);
});

test('followResearch reports a failed read only while it has no research', async (t) => {
  t.mock.timers.enable({ apis: ['setTimeout'] });
  const retries = [];
  let fail = true;
  const follower = followResearch({
    id: 'r', onResearch: () => {}, onError: () => retries.push('error'), onRetry: (error) => retries.push(error.status),
    read: async () => {
      if (fail) throw Object.assign(new Error(), { status: 500 });
      return { status: 'ready' };
    },
  });
  await follower.refresh();
  assert.deepEqual(retries, [500]);
  fail = false;
  await follower.refresh();
  fail = true;
  await follower.refresh();
  assert.deepEqual(retries, [500]);
  follower.stop();
});

const json = (status, body) => ({ status, ok: status < 300, json: async () => body });

test('the chat requests give the body, or a text that says why not', async () => {
  const calls = [];
  const answers = (status, body) => async (url, init) => { calls.push([init?.method ?? 'GET', url, init?.body]); return json(status, body); };
  assert.deepEqual(await sendMessage('r 1', 'Why?', answers(202, { id: 'm1' })), { body: { id: 'm1' } });
  assert.deepEqual(await keepAnswer('r1', 'm1', answers(200, { id: 'f1' })), { body: { id: 'f1' } });
  assert.deepEqual(await addOpenQuestion('r1', 'Why?', answers(201, { id: 'q1' })), { body: { id: 'q1' } });
  assert.deepEqual(calls, [
    ['POST', '/api/research/r%201/messages', '{"question":"Why?"}'],
    ['POST', '/api/research/r1/messages/m1/keep', undefined],
    ['POST', '/api/research/r1/questions', '{"text":"Why?"}'],
  ]);
  assert.deepEqual(await sendMessage('r1', 'Why?', answers(409, { error: 'research-stopped' })), { error: 'This research is stopped. It takes no new questions.' });
  assert.deepEqual(await addOpenQuestion('r1', 'Why?', answers(409, { error: 'too-many-questions' })), { error: 'The open list is full.' });
  assert.deepEqual(await keepAnswer('r1', 'm1', answers(409, { error: 'nothing-to-keep' })), { error: 'There is nothing to keep in this answer.' });
  assert.deepEqual(await sendMessage('r1', 'Why?', async () => { throw new Error('offline'); }), { error: 'Could not send your question. Try again.' });
  await assert.rejects(readMessages('r1', answers(404, {})), { status: 404 });
  await assert.rejects(readMessages('r1', async () => { throw new Error('offline'); }), { status: 0 });
});

test('a conversation starts with at most three open questions', () => {
  const questions = ['a', 'b', 'c', 'd'].map((text) => ({ text }));
  assert.deepEqual(startingQuestions({ questions }), ['a', 'b', 'c']);
});

const tick = () => new Promise((r) => setImmediate(r));

test('a conversation polls only without a socket and while an answer is not final', async (t) => {
  t.mock.timers.enable({ apis: ['setTimeout'] });
  let status = 'answering';
  let reads = 0;
  const follower = followMessages({ id: 'r1', onMessages: () => {}, onError: () => {}, read: async () => { reads++; return [{ id: 'm1', status }]; } });
  await follower.refresh();
  t.mock.timers.tick(POLL_MS);
  await tick();
  assert.equal(reads, 2);
  status = 'answered';
  t.mock.timers.tick(POLL_MS);
  await tick();
  t.mock.timers.tick(POLL_MS * 10);
  assert.equal(reads, 3);
  follower.notify({ researchId: 'other' });
  assert.equal(reads, 3);
  follower.notify({ researchId: 'r1' });
  assert.equal(reads, 4);
});

test('an older read does not drop a message that was sent meanwhile', async () => {
  let release;
  const waiting = new Promise((r) => { release = r; });
  const reads = [() => waiting, async () => [{ id: 'm1', status: 'answered' }]];
  let shown = null;
  const follower = followMessages({ id: 'r1', onMessages: (next) => { shown = next; }, onError: () => {}, read: () => reads.shift()() });
  const old = follower.refresh();
  await follower.add({ id: 'm1', status: 'pending' });
  release([]);
  await old;
  assert.deepEqual(shown, [{ id: 'm1', status: 'answered' }]);
  follower.stop();
});

test('a change during a read reads again, so that the answer of that read is not lost', async () => {
  const pending = [];
  let shown = null;
  const follower = followMessages({ id: 'r1', onMessages: (next) => { shown = next; }, onError: () => {}, read: () => new Promise((r) => pending.push(r)) });
  follower.add({ id: 'm1', status: 'answered' });
  follower.notify({ researchId: 'r1' });
  follower.change('m1', { keptFindingId: 'f1' });
  const next = [{ id: 'm1', status: 'answered', keptFindingId: 'f1' }, { id: 'm2', status: 'answered' }];
  pending.at(-1)(next);
  await tick();
  assert.equal(pending.length, 3);
  assert.deepEqual(shown, next);
  follower.stop();
});

test('the marker of a finding has the second colour only for sources that disagree', () => {
  const tone = (kind, origin = 'model') => kindTone({ kind, origin });
  assert.deepEqual([tone('agree'), tone('one-source'), tone('disagree'), tone('disagree', 'chat')], ['tone-ok', 'tone-ok', 'tone-info', 'tone-ok']);
});

test('the update line says today, yesterday or the date, by the local day', () => {
  const now = new Date(2027, 0, 1, 0, 30);
  const line = (date, count = 5) => updatedWords(date.toISOString(), count, now);
  assert.equal(line(new Date(2027, 0, 1, 0, 1)), 'Updated today, from 5 sources');
  assert.equal(line(new Date(2026, 11, 31, 23, 59), 1), 'Updated yesterday, from 1 source');
  assert.equal(line(new Date(2026, 11, 31, 0, 0)), 'Updated yesterday, from 5 sources');
  const older = new Date(2026, 11, 30, 23, 59);
  assert.equal(line(older), `Updated ${older.toLocaleDateString()}, from 5 sources`);
});

test('the state line names the day of the next look, only for a ready research with the search on', () => {
  const now = new Date(2026, 11, 23, 12); // a Wednesday
  const research = { status: 'ready', stopped: false, answer: 'A', web: true, nextLookAt: new Date(2026, 11, 27, 9).toISOString() };
  assert.equal(stateLine(research, { now }), 'Answer ready · Looks for more on Sunday');
  assert.equal(stateLine({ ...research, answer: null }, { now }), 'Up to date · Looks for more on Sunday');
  assert.equal(stateLine({ ...research, web: false }, { now }), 'Answer ready');
  assert.equal(stateLine({ ...research, nextLookAt: null }, { now }), 'Answer ready');
  assert.equal(stateLine({ ...research, status: 'running' }, { now }), 'Working on it. This is the last answer.');
  assert.equal(lookDay(new Date(2026, 11, 20).toISOString(), now), 'today');
  assert.equal(lookDay(new Date(2026, 11, 23, 18).toISOString(), now), 'today');
});

test('after Keep the state line says that the answer is being renewed, unless the run waits or failed', () => {
  const research = { status: 'ready', stopped: false, answer: 'A' };
  assert.equal(stateLine(research, { renewing: true }), 'Renewing the answer with the new link. This is the last answer.');
  assert.equal(stateLine({ ...research, answer: null, status: 'pending' }, { renewing: true }), 'Renewing the answer with the new link');
  assert.equal(stateLine({ ...research, status: 'failed' }, { renewing: true }), 'Stopped with an error. This is the last answer.');
  assert.equal(stateLine({ ...research, stopped: true }, { renewing: true }), 'Stopped. The answer is not renewed.');
});

test('a server is without web only when it sends research without the field', () => {
  assert.equal(hasWeb([]), true);
  assert.equal(hasWeb([null]), true);
  assert.equal(hasWeb([{ web: false }]), true);
  assert.equal(hasWeb([{ id: 'r' }, null]), false);
});

test('a place and the status of a kept item show as words, an unknown value as it is', () => {
  assert.deepEqual(['hackernews', 'github', 'arxiv', 'lobsters'].map(placeName), ['Hacker News', 'GitHub', 'arXiv', 'lobsters']);
  assert.equal(itemStatusWords('captured'), 'Waiting to be read');
  assert.equal(itemStatusWords('odd'), 'odd');
  assert.equal(unreadable('failed'), true);
  assert.equal(unreadable('captured'), false);
});

test('a no to the search is remembered for one research', () => {
  const kept = new Map();
  const storage = { getItem: (k) => kept.get(k) ?? null, setItem: (k, v) => kept.set(k, v), removeItem: (k) => kept.delete(k) };
  declineWeb('a', true, storage);
  assert.equal(webDeclined('a', storage), true);
  assert.equal(webDeclined('b', storage), false);
  declineWeb('a', false, storage);
  assert.equal(webDeclined('a', storage), false);
});

const reply = (status, body) => async () => new Response(body === undefined ? null : JSON.stringify(body), { status });

test('keep, skip and look post to their routes and give a text for each refusal', async () => {
  const calls = [];
  const record = (status, body) => async (url, init) => { calls.push([init.method, url]); return reply(status, body)(); };
  assert.deepEqual(await keepSource('r', 's', record(200, { itemId: 'i' })), { body: { itemId: 'i' } });
  assert.deepEqual(await skipSource('r', 's', record(204)), { body: null });
  assert.deepEqual(await lookForSources('r', 'q', record(202, { state: 'looking' })), { body: { state: 'looking' } });
  assert.deepEqual(calls, [['POST', '/api/research/r/suggestions/s/keep'], ['POST', '/api/research/r/suggestions/s/skip'], ['POST', '/api/research/r/questions/q/look']]);
  assert.deepEqual(await keepSource('r', 's', reply(500, {})), { error: 'Could not keep it. Try again.' });
  assert.equal((await skipSource('r', 's', reply(409, { error: 'already-decided' }))).error, 'This source was already kept or skipped.');
  assert.equal((await lookForSources('r', 'q', reply(404, {}))).error, 'That question is not there any more.');
  assert.equal((await lookForSources('r', 'q', reply(409, { error: 'web-off' }))).error, 'The search on the web is off.');
  assert.match((await lookForSources('r', 'q', reply(429, { error: 'too-many-looks' }))).error, /^You used “Look” 10 times today\. It works again (today|tomorrow) at \d/);
});

test('a full week says why Look found nothing and when it works again', async () => {
  const lookAgainAt = '2027-01-01T09:30:00.000Z';
  const again = new Date(lookAgainAt);
  const day = again.toLocaleDateString('en', { weekday: 'long', day: 'numeric', month: 'long' });
  const words = `This research got 5 new sources in the last 7 days. “Look” works again on ${day} at ${again.toLocaleTimeString('en', { hour: '2-digit', minute: '2-digit' })}.`;
  assert.equal((await lookForSources('r', 'q', reply(429, { error: 'week-full', lookAgainAt }))).error, words);
});

test('the limit of Look ends at the next UTC midnight', () => {
  const now = new Date('2026-12-23T23:00:00Z');
  const again = new Date('2026-12-24T00:00:00Z');
  const day = again.toDateString() === now.toDateString() ? 'today' : 'tomorrow';
  assert.equal(lookAgainWords(now), `You used “Look” 10 times today. It works again ${day} at ${again.toLocaleTimeString('en', { hour: '2-digit', minute: '2-digit' })}.`);
});

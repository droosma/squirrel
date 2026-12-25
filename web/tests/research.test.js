import { test } from 'node:test';
import assert from 'node:assert/strict';
import { getResearch, questionProblem, startResearch, stateWords } from '../lib/research.js';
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

// Drift check: the e2e mock host must answer like docs/capture-contract.md (list search, paging, counts, error bodies).
import { after, before, test } from 'node:test';
import assert from 'node:assert/strict';
import { connect } from 'node:net';
import { createMockApi } from '../e2e/mock-api.mjs';

const mock = createMockApi();
let base;
before(async () => {
  base = await mock.listen();
  mock.seed([
    { id: 'a', title: 'Alpha', summary: 'about Kestrel', tags: ['bird'], capturedAt: '2026-11-01T00:00:00.000Z', status: 'summarised' },
    { id: 'b', title: 'Beta', url: 'https://b.example', tags: [], capturedAt: '2026-11-02T00:00:00.000Z', sourceType: 'github' },
    { id: 'c', title: 'Gamma', displayTitle: 'Shown', tags: ['x'], capturedAt: '2026-11-03T00:00:00.000Z' },
  ]);
});
after(() => mock.close());

const get = async (path) => {
  const res = await fetch(`${base}${path}`);
  return { status: res.status, body: await res.json() };
};

test('q matches summary, tags and displayTitle; an empty q means no search', async () => {
  assert.deepEqual((await get('/api/captures?q=kestrel')).body.items.map((i) => i.id), ['a']);
  assert.deepEqual((await get('/api/captures?q=BIRD')).body.items.map((i) => i.id), ['a']);
  assert.deepEqual((await get('/api/captures?q=shown')).body.items.map((i) => i.id), ['c']);
  assert.equal((await get('/api/captures?q=')).body.items.length, 3);
});

test('paging: pageSize and continuationToken, newest first; null token on the last page', async () => {
  const first = (await get('/api/captures?pageSize=2')).body;
  assert.deepEqual(first.items.map((i) => i.id), ['c', 'b']);
  assert.equal(typeof first.continuationToken, 'string');
  const second = (await get(`/api/captures?pageSize=2&continuationToken=${first.continuationToken}`)).body;
  assert.deepEqual(second.items.map((i) => i.id), ['a']);
  assert.equal(second.continuationToken, null);
});

test('errors: 400 bodies carry error and message', async () => {
  for (const [path, error] of [
    ['/api/captures?pageSize=0', 'invalid-page-size'],
    ['/api/captures?pageSize=x', 'invalid-page-size'],
    ['/api/captures?continuationToken=junk', 'invalid-continuation-token'],
    ['/api/captures?untagged=true&tag=a', 'invalid-filter'],
    ['/api/captures?archived=maybe', 'invalid-filter'],
    ['/api/captures?tag=', 'invalid-filter'],
    ['/api/captures/counts?untagged=true&tag=a', 'invalid-filter'],
  ]) {
    const { status, body } = await get(path);
    assert.equal(status, 400, path);
    assert.equal(body.error, error, path);
    assert.equal(typeof body.message, 'string', path);
  }
});

test('counts: total matches the list; each facet ignores its own filter; no list items carry text or steps', async () => {
  const counts = (await get('/api/captures/counts?sourceType=github')).body;
  assert.equal(counts.total, 1);
  assert.equal(counts.sourceType.web, 2); // sourceType facet ignores the sourceType filter
  assert.equal(counts.status.captured, 1);
  assert.equal(counts.status.summarised, undefined);
  const item = (await get('/api/captures')).body.items[0];
  assert.equal('text' in item || 'steps' in item, false);
});

test('asks: a new ask is pending, an answer shows on the ask, a rerun is a new ask (contract v11)', async () => {
  const post = async (path, body) => {
    const res = await fetch(`${base}${path}`, { method: 'POST', body: body && JSON.stringify(body) });
    return { status: res.status, body: await res.json() };
  };
  assert.equal((await post('/api/asks', { question: '  ' })).body.error, 'invalid-question');
  const ask = await post('/api/asks', { question: ' why? ' });
  assert.deepEqual([ask.status, ask.body.question, ask.body.status, ask.body.evidence], [202, 'why?', 'pending', null]);
  mock.answerAsk(ask.body.id);
  assert.equal((await get(`/api/asks/${ask.body.id}`)).body.status, 'answered');
  const again = await post(`/api/asks/${ask.body.id}/rerun`);
  assert.notEqual(again.body.id, ask.body.id);
  assert.deepEqual((await get('/api/asks')).body.items.map((a) => a.id), [again.body.id, ask.body.id]);
  assert.equal((await get('/api/asks/nope')).status, 404);
});

test('a client that resets a rejected live upgrade does not raise an uncaught error', async () => {
  const { hostname, port } = new URL(base);
  const client = connect(Number(port), hostname, () => client.write('GET /api/live HTTP/1.1\r\nHost: x\r\nUpgrade: websocket\r\nConnection: Upgrade\r\n\r\n'));
  await new Promise((resolve) => client.once('data', resolve));
  client.resetAndDestroy();
  await new Promise((resolve) => setTimeout(resolve, 100)); // the server reads the reset
});

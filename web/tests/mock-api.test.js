// Drift check: the e2e mock host must answer like docs/capture-contract.md (list search, paging, counts, error bodies).
import { after, before, test } from 'node:test';
import assert from 'node:assert/strict';
import { connect } from 'node:net';
import { createMockApi, LEARNINGS_FIXTURE } from '../e2e/mock-api.mjs';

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

test('items: learnings, knownLearnings, learningCount and creator answer as contract v23 says', async () => {
  mock.state.learnings = structuredClone(LEARNINGS_FIXTURE);
  mock.seed([
    { id: 'i1', creatorName: 'Ada', capturedAt: '2026-10-01T00:00:00.000Z' },
    { id: 'i2', creatorName: 'Ada', capturedAt: '2026-10-02T00:00:00.000Z', sourceType: 'instagram', title: 'Reel' },
    { id: 'i4', capturedAt: '2026-10-03T00:00:00.000Z' },
    { id: 'i5', capturedAt: '2026-10-04T00:00:00.000Z', learnings: [] },
  ]);
  mock.state.learnings[0].sources.push({ ...mock.state.learnings[0].sources[0], itemId: 'i4', original: false });

  const reel = (await get('/api/captures/i2')).body;
  assert.deepEqual(reel.learnings, [{ id: 'l1', text: 'Turn hard rules into hooks', why: 'An instruction can be forgotten.', how: 'Add a deny rule or a CI check.', links: 3, isNew: true, done: false }]);
  assert.equal(reel.knownLearnings, 0);
  assert.deepEqual(reel.creator, { name: 'Ada', items: [{ id: 'i1', title: null, sourceType: 'web', creator: 'Ada', capturedAt: '2026-10-01T00:00:00.000Z' }] });
  assert.equal((await get('/api/captures/i4')).body.knownLearnings, 1);
  assert.deepEqual([(await get('/api/captures/i5')).body.learnings, (await get('/api/captures/i5')).body.creator], [[], null]);
  assert.equal((await get('/api/captures/a')).body.learnings, null);

  const listed = Object.fromEntries((await get('/api/captures?pageSize=100')).body.items.map((i) => [i.id, i]));
  assert.deepEqual([listed.i4.learningCount, listed.i4.knownLearnings, listed.a.learningCount, listed.a.knownLearnings], [1, 1, null, null]);
  assert.ok(!('learnings' in listed.i4) && !('creator' in listed.i1));

  for (const id of ['i1', 'i2', 'i4', 'i5']) mock.state.items.delete(id);
});

test('learnings: the five routes answer as contract v23 says', async () => {
  mock.state.learnings = structuredClone(LEARNINGS_FIXTURE);
  mock.state.topics = [{ id: 't', name: 'T', itemIds: ['i3'] }];
  const send = async (method, path, body) => {
    const res = await fetch(`${base}/api/learnings${path}`, { method, body: body && JSON.stringify(body) });
    return { status: res.status, body: await res.json() };
  };

  const list = (await send('GET', '')).body;
  assert.deepEqual(list.learnings.map((l) => [l.id, l.links, l.sources]), [['l1', 2, 1], ['l2', 1, 1]]);
  assert.deepEqual([list.total, list.done, list.links, list.continuationToken], [2, 0, 3, null]);
  assert.deepEqual((await send('GET', '?sort=newest')).body.learnings.map((l) => l.id), ['l2', 'l1']);
  assert.deepEqual((await send('GET', '?topicId=t')).body.learnings.map((l) => l.id), ['l2']);
  assert.equal((await send('GET', '?topicId=none')).body.total, 0);
  assert.equal((await send('GET', '?sort=x')).body.error, 'invalid-filter');
  assert.equal((await send('GET', '?continuationToken=x')).body.error, 'invalid-continuation-token');

  const one = (await send('GET', '/l1')).body;
  assert.deepEqual(Object.keys(one.sources[0]), ['itemId', 'title', 'url', 'sourceType', 'creator', 'text', 'quote', 'original', 'about']);
  assert.deepEqual(one.asks.map((a) => a.id), ['l2']);
  assert.equal((await send('GET', '/nope')).status, 404);

  assert.equal((await send('PATCH', '/l2', { done: 'yes' })).body.error, 'invalid-body');
  assert.equal((await send('PATCH', '/l2', { done: true })).body.done, true);
  assert.deepEqual((await send('GET', '?todo=true')).body.learnings.map((l) => l.id), ['l1']);

  assert.equal((await send('POST', '/l2/split', { itemId: 'i3' })).body.error, 'last-source');
  assert.equal((await send('POST', '/l1/split', { itemId: 'i3' })).status, 404);
  assert.equal((await send('POST', '/l1/split', {})).status, 400);
  const split = (await send('POST', '/l1/split', { itemId: 'i2' })).body.id;
  assert.equal((await send('GET', `/${split}`)).body.text, 'Put a rule in a hook');

  assert.equal((await send('POST', '/l1/answer', { otherId: 'l1', same: true })).status, 400);
  assert.deepEqual((await send('POST', '/l1/answer', { otherId: split, same: true })).body, { id: 'l1' });
  assert.equal((await send('GET', `/${split}`)).status, 404);
  assert.equal((await send('POST', '/l1/answer', { otherId: split, same: true })).status, 404);
  assert.equal((await send('POST', '/l1/answer', { otherId: 'l2', same: false })).status, 200);
  assert.deepEqual((await send('GET', '/l1')).body.asks, []);
});

const oneDrive = async (method, route = '') => {
  const res = await fetch(`${base}/api/settings/onedrive${route}`, { method });
  assert.equal(res.headers.get('cache-control'), 'no-store', `${method} ${route}`);
  return { status: res.status, body: res.status === 204 ? null : await res.json() };
};

test('OneDrive: each state of the v28 shape, a sign-in that goes and one that fails, sync and disconnect', async () => {
  const drive = mock.state.oneDrive;
  assert.deepEqual((await oneDrive('GET')).body,
    { state: 'not-connected', account: null, folder: null, notes: null, lastSyncedAt: null, trouble: null, signIn: null });
  assert.equal((await oneDrive('POST', '/sync')).body.error, 'not-connected');

  const signingIn = (await oneDrive('POST', '/connect')).body;
  assert.equal(signingIn.state, 'signing-in');
  assert.deepEqual(Object.keys(signingIn.signIn), ['userCode', 'address', 'expiresAt']);
  assert.equal((await oneDrive('GET', '/connect')).body.state, 'signing-in');
  drive.answer = 'refused';
  assert.equal((await oneDrive('GET', '/connect')).body.trouble.code, 'sign-in-refused');

  await oneDrive('POST', '/connect');
  drive.answer = 'done';
  const connected = (await oneDrive('GET', '/connect')).body;
  assert.equal(connected.state, 'connected');
  assert.deepEqual(connected.notes, { written: 0, waiting: 0 });
  assert.equal(connected.trouble, null);
  assert.equal((await oneDrive('POST', '/sync')).status, 202);
  drive.connection.trouble = 'signed-out';
  assert.equal((await oneDrive('POST', '/sync')).body.error, 'sign-in-needed');

  assert.equal((await oneDrive('DELETE')).status, 204);
  assert.equal((await oneDrive('GET')).body.state, 'not-connected');

  drive.unreachable = true;
  assert.equal((await oneDrive('POST', '/connect')).body.error, 'onedrive-unreachable');
  drive.available = false;
  assert.equal((await oneDrive('GET')).body.state, 'not-available');
  for (const [method, route] of [['POST', '/connect'], ['GET', '/connect'], ['DELETE', ''], ['POST', '/sync']]) {
    assert.equal((await oneDrive(method, route)).status, 404, `${method} ${route}`);
  }
});

test('logins: the answers of the six routes and of a sign-in that adds a login', async () => {
  const own = createMockApi();
  const url = await own.listen();
  own.state.providers = ['aad', 'github'];
  const call = async (path, method = 'GET') => {
    const res = await fetch(`${url}${path}`, { method, redirect: 'manual' });
    const text = await res.text();
    return [res.status, res.headers.get('location') ?? (text ? JSON.parse(text) : null)];
  };
  try {
    assert.deepEqual((await call('/api/logins'))[1].available, ['aad']);
    assert.equal((await call('/api/logins/github', 'DELETE'))[1].error, 'last-login');
    assert.equal((await call('/api/logins/github', 'POST'))[1].error, 'has-provider');
    assert.equal((await call('/api/logins/google', 'POST'))[0], 404);
    assert.deepEqual(await call('/.auth/login/aad?add=other'), [302, '/settings.html?login=expired#logins']);
    const [, start] = await call('/api/logins/aad', 'POST');
    assert.deepEqual(await call(start.url), [302, '/settings.html?login=added#logins']);
    assert.deepEqual(await call(start.url), [302, '/settings.html?login=expired#logins']);
    const [, listed] = await call('/api/logins');
    assert.deepEqual(listed.logins.map((l) => [l.provider, l.current, l.removable]), [['github', true, true], ['aad', false, true]]);

    assert.equal((await call('/api/logins/merge'))[1].error, 'no-offer');
    own.state.loginOffer = 'not-allowed';
    assert.equal((await call('/api/logins/merge', 'POST'))[1].error, 'not-allowed');
    own.state.loginOffer = { provider: 'aad', name: null, items: 12, learnings: 30, sameAddress: 3, expiresAt: '2026-12-28T12:10:00.000Z' };
    assert.equal((await call('/api/logins/merge'))[1].items, 12);
    assert.deepEqual(await call('/api/logins/merge', 'POST'), [200, { items: 12 }]);
    assert.deepEqual(await call('/api/logins/merge', 'DELETE'), [204, null]);

    assert.deepEqual(await call('/api/logins/github', 'DELETE'), [204, null]);
    assert.equal((await call('/api/logins'))[0], 403);
  } finally {
    await own.close();
  }
});

import { test } from 'node:test';
import assert from 'node:assert/strict';
import { readFileSync } from 'node:fs';
import { followAsks, linkCitations, recall, recallQuestion, renderAnswer, renderEvidence, searchText, startAsk, STOP_WORDS } from '../lib/ask.js';

// A tiny DOM: enough for renderEvidence. It has no innerHTML, so markup can only reach the page as text.
class El {
  constructor(tag) { this.tag = tag; this.children = []; }
  append(...kids) { this.children.push(...kids.map((k) => (typeof k === 'string' ? { text: k } : k))); }
  appendChild(kid) { this.children.push(kid); return kid; }
  setAttribute(name, value) { (this.attrs ??= {})[name] = value; }
  replaceChildren(...kids) { this.children = []; this.append(...kids); }
  set textContent(value) { this.children = [{ text: String(value) }]; }
  get textContent() { return this.children.map((c) => c.text ?? c.textContent).join(''); }
  all(tag) { return this.children.flatMap((c) => (c instanceof El ? [...(c.tag === tag ? [c] : []), ...c.all(tag)] : [])); }
}
globalThis.document = { createElement: (tag) => new El(tag) };

const empty = { items: [], claims: [], entities: [], topics: [] };
const render = (result) => {
  const root = new El('div');
  renderEvidence(root, result);
  return root;
};

test('renderEvidence: four groups; an excerpt with markup stays text', () => {
  const root = render({
    items: [{ id: 'a/1', title: 'T', sourceType: 'web', capturedAt: '2026-12-01T10:00:00Z', archived: true, excerpt: '<img src=x onerror=p()> <b>lock</b>' }],
    claims: [{ itemId: 'a/1', text: 'A claim' }],
    entities: [{ id: 'e', name: 'Martin', type: 'person', itemIds: ['a/1', 'z'] }],
    topics: [{ id: 't 1', name: 'Systems', itemCount: 1 }],
  });
  assert.deepEqual(root.all('h2').map((h) => h.textContent), ['Items', 'Claims', 'People and things', 'Topics']);
  assert.equal(root.all('img').length, 0);
  assert.ok(root.textContent.includes('<img src=x onerror=p()> <b>lock</b>'));
  assert.deepEqual(root.all('a').map((a) => [a.textContent, a.href]), [
    ['T', '/index.html?item=a%2F1'],
    ['A claim', '/index.html?item=a%2F1'],
    ['T', '/index.html?item=a%2F1'],
    ['item 2', '/index.html?item=z'],
    ['Systems', '/topics.html?id=t%201'],
  ]);
  assert.ok(root.textContent.includes('archived'));
});

test('renderEvidence: highlights become <mark> around text; markup stays text; a bad range is left out', () => {
  const excerpt = 'A <b>lock</b> and a lock';
  const hit = (highlights) => ({ id: 'a', title: 'T', sourceType: 'web', excerpt, highlights });
  const root = render({ ...empty, items: [hit([{ start: 5, end: 9 }, { start: 20, end: 24 }])] });
  assert.deepEqual(root.all('mark').map((m) => m.textContent), ['lock', 'lock']);
  assert.equal(root.all('b').length, 0);
  assert.equal(root.all('p').find((p) => p.all('mark').length).textContent, excerpt);
  const bad = render({ ...empty, items: [hit([{ start: 5, end: 99 }, { start: 3, end: 3 }, { start: -1, end: 2 }, {}])] });
  assert.equal(bad.all('mark').length, 0);
  assert.ok(bad.textContent.includes(excerpt));
});

test('renderEvidence: all groups empty shows "Nothing found" once', () => {
  assert.equal(render(empty).textContent, 'Nothing found');
  const some = render({ ...empty, topics: [{ id: 't', name: 'N', itemCount: 2 }] });
  assert.ok(!some.textContent.includes('Nothing found'));
  assert.equal(some.all('h2').length, 4);
});

test('recall sends q and limit; a 400 returns the server message; offline says so', async () => {
  let url;
  const ok = await recall('a & b', { fetchImpl: async (u) => { url = u; return { ok: true, status: 200, json: async () => empty }; } });
  assert.equal(url, '/api/recall?q=a+%26+b&limit=20');
  assert.deepEqual(ok, { result: empty });
  const bad = await recall('x', { fetchImpl: async () => ({ ok: false, status: 400, json: async () => ({ error: 'invalid-query', message: 'q is too long.' }) }) });
  assert.deepEqual(bad, { error: { status: 400, message: 'q is too long.' } });
  const offline = await recall('x', { fetchImpl: async () => { throw new Error('offline'); } });
  assert.equal(offline.error.status, 0);
});

test('linkCitations maps [n] to the n-th citation and leaves other markers and HTML as text', () => {
  assert.deepEqual(linkCitations('<b>A</b> [1], B [2][3] and [0].', ['x', 'y']), [
    { text: '<b>A</b> ' }, { text: '[1]', itemId: 'x' }, { text: ', B ' }, { text: '[2]', itemId: 'y' }, { text: '[3] and [0].' },
  ]);
  assert.deepEqual(linkCitations('No sources [1].', []), [{ text: 'No sources [1].' }]);
  assert.deepEqual(linkCitations(null, []), []);
});

test('renderAnswer: a text for each status', () => {
  const root = new El('div');
  for (const [ask, expected] of [
    [{ status: 'pending' }, 'Writing an answer…'],
    [{ status: 'answering' }, 'Writing an answer…'],
    [{ status: 'waiting-quota' }, 'Waiting for quota'],
    [{ status: 'failed', error: '<i>boom</i>' }, 'Could not answer: <i>boom</i>'],
    [{ status: 'later-status' }, 'later-status'],
  ]) {
    renderAnswer(root, ask);
    assert.equal(root.textContent, expected);
    assert.equal(root.all('i').length, 0);
  }
});

test('renderAnswer: a waiting ask has the digging squirrel, which stays through the next read', () => {
  const root = new El('div');
  renderAnswer(root, { status: 'pending' });
  const [picture] = root.all('picture');
  assert.equal(picture.attrs.class, 'squirrel squirrel-burying');
  renderAnswer(root, { status: 'answering' });
  assert.equal(root.all('picture')[0], picture);
  renderAnswer(root, { status: 'waiting-quota' });
  assert.equal(root.all('picture').length, 0);
});

test('renderAnswer: an answer is text with citation links', () => {
  const root = new El('div');
  renderAnswer(root, { status: 'answered', answer: '<img src=x> one [1] two [2]', citations: ['a/1', 'b'] });
  assert.equal(root.textContent, '<img src=x> one [1] two [2]');
  assert.equal(root.all('img').length, 0);
  assert.deepEqual(root.all('a').map((a) => [a.textContent, a.href]), [['[1]', '/index.html?item=a%2F1'], ['[2]', '/index.html?item=b']]);
});

test('startAsk posts the question and returns the ask; an error carries the status and the server message', async () => {
  let call;
  const ask = { id: 'a1', status: 'pending' };
  assert.deepEqual(await startAsk('why?', { fetchImpl: async (url, init) => { call = [url, init.method, init.body]; return { ok: true, status: 202, json: async () => ask }; } }), ask);
  assert.deepEqual(call, ['/api/asks', 'POST', '{"question":"why?"}']);
  await assert.rejects(startAsk('', { fetchImpl: async () => ({ ok: false, status: 400, json: async () => ({ message: 'question is empty.' }) }) }), { status: 400, message: 'question is empty.' });
  await assert.rejects(startAsk('x', { fetchImpl: async () => { throw new Error('offline'); } }), { status: 0 });
});

const settle = () => new Promise((resolve) => setImmediate(resolve));

test('followAsks polls every 3 s while the socket is down and stops when the ask is final', async (t) => {
  t.mock.timers.enable({ apis: ['setTimeout'] });
  const answers = [{ id: 'a', status: 'answering' }, { id: 'a', status: 'answered' }];
  let reads = 0;
  const seen = [];
  const follower = followAsks({ read: async () => answers[reads++], onAsk: (ask) => seen.push(ask.status) });
  follower.follow({ id: 'a', status: 'pending' });
  t.mock.timers.tick(2999);
  assert.equal(reads, 0);
  t.mock.timers.tick(1);
  await settle();
  t.mock.timers.tick(3000);
  await settle();
  t.mock.timers.tick(30000);
  assert.deepEqual(seen, ['answering', 'answered']);
  assert.equal(reads, 2);
});

test('followAsks with an open socket reads only on open and on its own ask message', async (t) => {
  t.mock.timers.enable({ apis: ['setTimeout'] });
  let reads = 0;
  const follower = followAsks({ read: async () => { reads++; return { id: 'a', status: 'pending' }; }, onAsk: () => {} });
  follower.setLive(true);
  follower.follow({ id: 'a', status: 'pending' });
  await settle();
  t.mock.timers.tick(30000);
  follower.notify({ id: 'other' });
  assert.equal(reads, 1);
  follower.notify({ id: 'a' });
  await settle();
  assert.equal(reads, 2);
});

test('followAsks retries a failed read, and ends on a 404', async (t) => {
  t.mock.timers.enable({ apis: ['setTimeout'] });
  const failures = [500, 404];
  const errors = [];
  const follower = followAsks({ read: async () => { throw Object.assign(new Error('no'), { status: failures.shift() }); }, onAsk: () => {}, onError: (e) => errors.push(e.status) });
  follower.follow({ id: 'a', status: 'pending' });
  for (let i = 0; i < 3; i++) {
    t.mock.timers.tick(3000);
    await settle();
  }
  follower.setLive(true);
  follower.setLive(false);
  t.mock.timers.tick(3000);
  await settle();
  assert.deepEqual(errors, [404]);
  assert.deepEqual(failures, []);
});

test('followAsks reads an ask that became final before follow()', async () => {
  const seen = [];
  const follower = followAsks({ read: async () => ({ id: 'a', status: 'answered' }), onAsk: (ask) => seen.push(ask.status) });
  follower.setLive(true);
  follower.notify({ id: 'a' }); // the message arrives before the ask is known
  follower.follow({ id: 'a', status: 'pending' });
  await settle();
  assert.deepEqual(seen, ['answered']);
});

// The fixture that AskAnswerJobTests reads too, so the view and the job build one query.
const queryFixture = JSON.parse(readFileSync(new URL('../../tests/fixtures/ask-recall-query.json', import.meta.url), 'utf8'));

test('searchText builds the query of the ask job (#530)', () => {
  assert.deepEqual([...STOP_WORDS].sort(), [...new Set(queryFixture.stopWords)].sort());
  for (const { question, query } of queryFixture.cases) assert.equal(searchText(question), query, question);
});

test('recallQuestion sends the search words; a question without one makes no request (#530)', async () => {
  const urls = [];
  const fetchImpl = async (u) => { urls.push(u); return { ok: true, status: 200, json: async () => empty }; };
  await recallQuestion('What did I save about locks?', { fetchImpl });
  assert.equal(new URL(urls[0], 'http://x').searchParams.get('q'), 'save or locks');
  assert.deepEqual(await recallQuestion('What is it?', { fetchImpl }), { result: empty });
  assert.equal(urls.length, 1);
});

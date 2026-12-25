import assert from 'node:assert/strict';
import { test } from 'node:test';
import { connectLive } from '../lib/live.js';

function setup() {
  const sockets = [];
  class FakeWS { constructor(url) { this.url = url; this.closed = false; sockets.push(this); } close() { this.closed = true; } }
  const handlers = {};
  const doc = { hidden: false, addEventListener: (_, f) => { handlers.vis = f; }, removeEventListener: () => { handlers.vis = null; } };
  return { sockets, handlers, doc, WebSocketImpl: FakeWS, loc: { protocol: 'https:', host: 'x.test' } };
}
const timers = (t) => { t.mock.timers.enable({ apis: ['setTimeout'] }); };

test('reconnects after 1, 2, 5, 15, 15 s; a good open resets the delay', (t) => {
  timers(t);
  const env = setup();
  connectLive({}, env);
  assert.equal(env.sockets[0].url, 'wss://x.test/api/live');
  for (const [i, ms] of [1000, 2000, 5000, 15000, 15000].entries()) {
    env.sockets[i].onclose();
    t.mock.timers.tick(ms - 1);
    assert.equal(env.sockets.length, i + 1);
    t.mock.timers.tick(1);
    assert.equal(env.sockets.length, i + 2);
  }
  env.sockets[5].onopen();
  env.sockets[5].onclose();
  t.mock.timers.tick(1000);
  assert.equal(env.sockets.length, 7);
});

test('closes when hidden and opens again when visible', (t) => {
  timers(t);
  const env = setup();
  connectLive({}, env);
  env.doc.hidden = true;
  env.handlers.vis();
  assert.equal(env.sockets[0].closed, true);
  t.mock.timers.tick(60000);
  assert.equal(env.sockets.length, 1);
  env.doc.hidden = false;
  env.handlers.vis();
  assert.equal(env.sockets.length, 2);
});

test('no reconnect after close()', (t) => {
  timers(t);
  const env = setup();
  const live = connectLive({}, env);
  env.sockets[0].onclose();
  live.close();
  t.mock.timers.tick(60000);
  assert.equal(env.sockets.length, 1);
});

test('passes progress and settled messages and the open state on', () => {
  const env = setup();
  const got = [];
  connectLive({ onProgress: (m) => got.push(['p', m.id]), onSettled: (m) => got.push(['s', m.id]), onState: (o) => got.push(o) }, env);
  const ws = env.sockets[0];
  ws.onopen();
  ws.onmessage({ data: '{"type":"progress","id":"a"}' });
  ws.onmessage({ data: 'not json' });
  ws.onmessage({ data: '{"type":"settled","id":"a"}' });
  assert.deepEqual(got, [true, ['p', 'a'], ['s', 'a']]);
});

test('passes the research message on', () => {
  const env = setup();
  const got = [];
  connectLive({ onResearch: (m) => got.push([m.id, m.status]) }, env);
  env.sockets[0].onmessage({ data: '{"type":"research","id":"r1","status":"ready"}' });
  assert.deepEqual(got, [['r1', 'ready']]);
});

test('passes the research chat message on', () => {
  const env = setup();
  const got = [];
  connectLive({ onResearchMessage: (m) => got.push([m.researchId, m.id, m.status]) }, env);
  env.sockets[0].onmessage({ data: '{"type":"research-message","researchId":"r1","id":"m1","status":"answered"}' });
  assert.deepEqual(got, [['r1', 'm1', 'answered']]);
});

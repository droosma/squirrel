import { afterEach, mock, test } from 'node:test';
import assert from 'node:assert/strict';
import { POLL_MS, REQUEST_URL } from '../lib/access-request.js';

// A tiny DOM: enough for the panel.
class El {
  constructor(tag) { this.tag = tag; this.children = []; this.hidden = true; this.listeners = {}; this.style = { setProperty() {} }; }
  append(...kids) { this.children.push(...kids); }
  replaceChildren(...kids) { this.children = kids; }
  replaceChild(next, old) { this.children[this.children.indexOf(old)] = next; }
  querySelector(selector) { return this.children.find((c) => `.${c.className}` === selector) ?? null; }
  setAttribute() {}
  addEventListener(type, fn) { this.listeners[type] = fn; }
  text() { return [this.textContent ?? '', ...this.children.map((c) => c.text())].join(' '); }
  button(label) { return this.children.find((c) => c.tag === 'button' && c.textContent === label) ?? this.children.map((c) => c.button?.(label)).find(Boolean); }
}
globalThis.document = { createElement: (t) => new El(t) };

// A fresh module per test: it keeps its pending timer, which must not reach the next test's mock clock.
let fresh = 0;
const load = async () => (await import(`../lib/access-request.js?${++fresh}`)).showAccessRequest;

const realFetch = globalThis.fetch;
afterEach(() => { globalThis.fetch = realFetch; mock.timers.reset(); });

// Answers in order; the last one repeats.
function server(...answers) {
  const calls = [];
  globalThis.fetch = async (url, options) => {
    calls.push(`${options.method} ${url}`);
    const [status, body] = answers.length > 1 ? answers.shift() : answers[0];
    if (status === 'offline') throw new Error('offline');
    return { status, json: async () => body };
  };
  return calls;
}
const state = (status) => [200, { status }];
const settle = () => new Promise((resolve) => setImmediate(resolve));
async function tick() {
  mock.timers.tick(POLL_MS);
  await settle();
}

test('ask once, wait, and load the normal view after the admin accepts', async () => {
  const showAccessRequest = await load();
  mock.timers.enable({ apis: ['setTimeout'] });
  const calls = server(state('none'), [204], state('requested'), state('requested'), ['offline'], [409, { error: 'has-access' }]);
  const panel = new El('section');
  let reloads = 0;
  assert.equal(await showAccessRequest(panel, () => reloads++), true);
  assert.equal(panel.hidden, false);
  assert.match(panel.text(), /You have no access yet/);
  const [pic] = panel.children;
  assert.deepEqual(panel.children.map((c) => c.className), ['pic', 'hello-card']);

  panel.button('Ask for access').listeners.click();
  await settle();
  assert.match(panel.text(), /Waiting for an admin/);
  assert.equal(panel.children[0], pic, 'the picture stays, so its animations run on');
  assert.deepEqual(panel.children.map((c) => c.className), ['pic', 'hello-card']);
  assert.equal(panel.button('Ask for access'), undefined);
  assert.deepEqual(calls, [`GET ${REQUEST_URL}`, `POST ${REQUEST_URL}`, `GET ${REQUEST_URL}`]);

  await tick(); // still requested
  await tick(); // offline
  assert.equal(reloads, 0);
  await tick();
  assert.equal(reloads, 1);
});

test('a page that reports the problem twice still asks only once per interval', async () => {
  const showAccessRequest = await load();
  mock.timers.enable({ apis: ['setTimeout'] });
  const calls = server(state('requested'));
  const panel = new El('section');
  await showAccessRequest(panel);
  await showAccessRequest(panel);
  await tick();
  assert.equal(calls.length, 3);
});

test('a decline ends the waiting', async () => {
  const showAccessRequest = await load();
  mock.timers.enable({ apis: ['setTimeout'] });
  const calls = server(state('requested'), state('declined'));
  const panel = new El('section');
  await showAccessRequest(panel);
  await tick();
  assert.match(panel.text(), /declined your request/);
  assert.equal(panel.button('Ask for access'), undefined);
  await tick();
  assert.equal(calls.length, 2);
});

for (const [answer, message] of [
  [[429, { error: 'too-many-requests' }], /Too many requests are open/],
  [[409, { error: 'no-admin' }], /no admin yet/],
  [['offline'], /Could not send the request/],
]) {
  test(`a refused request keeps the button: ${answer}`, async () => {
    const showAccessRequest = await load();
    server(state('none'), answer);
    const panel = new El('section');
    await showAccessRequest(panel);
    panel.button('Ask for access').listeners.click();
    await settle();
    assert.match(panel.text(), message);
    assert.ok(panel.button('Ask for access'));
  });
}

test('no panel when the host has no route, the caller has access or the network is gone', async () => {
  const showAccessRequest = await load();
  for (const answer of [[404], [409, { error: 'has-access' }], ['offline']]) {
    server(answer);
    const panel = new El('section');
    assert.equal(await showAccessRequest(panel), false);
    assert.equal(panel.hidden, true);
  }
});

test('a removed login is offered nothing to ask, also when it learns that from the request', async () => {
  const showAccessRequest = await load();
  server(state('removed'));
  const removed = new El('section');
  await showAccessRequest(removed);
  assert.match(removed.text(), /removed as a login/);
  assert.equal(removed.button('Ask for access'), undefined);

  server(state('none'), [409, { error: 'login-removed' }]);
  const panel = new El('section');
  await showAccessRequest(panel);
  assert.match(panel.text(), /with another account\? Sign in with that one and add this one in Settings/);
  panel.button('Ask for access').listeners.click();
  await settle();
  assert.match(panel.text(), /removed as a login/);
  assert.equal(panel.button('Ask for access'), undefined);
});

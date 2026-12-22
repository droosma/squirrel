import { test } from 'node:test';
import assert from 'node:assert/strict';
import { recall, renderEvidence, splitHighlight } from '../lib/ask.js';

// A tiny DOM: enough for renderEvidence. It has no innerHTML, so markup can only reach the page as text.
class El {
  constructor(tag) { this.tag = tag; this.children = []; }
  append(...kids) { this.children.push(...kids.map((k) => (typeof k === 'string' ? { text: k } : k))); }
  replaceChildren(...kids) { this.children = []; this.append(...kids); }
  set textContent(value) { this.children = [{ text: String(value) }]; }
  get textContent() { return this.children.map((c) => c.text ?? c.textContent).join(''); }
  all(tag) { return this.children.flatMap((c) => (c instanceof El ? [...(c.tag === tag ? [c] : []), ...c.all(tag)] : [])); }
}
globalThis.document = { createElement: (tag) => new El(tag), createTextNode: (text) => ({ text }) };

const empty = { items: [], claims: [], entities: [], topics: [] };
const render = (result) => {
  const root = new El('div');
  renderEvidence(root, result);
  return root;
};

test('splitHighlight: no mark, one mark, adjacent marks and no excerpt', () => {
  assert.deepEqual(splitHighlight('plain text'), [{ text: 'plain text', hit: false }]);
  assert.deepEqual(splitHighlight('a <b>lock</b> here'), [{ text: 'a ', hit: false }, { text: 'lock', hit: true }, { text: ' here', hit: false }]);
  assert.deepEqual(splitHighlight('<b>fencing</b><b>token</b>'), [{ text: 'fencing', hit: true }, { text: 'token', hit: true }]);
  assert.deepEqual(splitHighlight(null), []);
});

test('splitHighlight keeps other markup and an unclosed mark as text', () => {
  assert.deepEqual(splitHighlight('<script>x()</script> <b>lock</b>'), [{ text: '<script>x()</script> ', hit: false }, { text: 'lock', hit: true }]);
  assert.deepEqual(splitHighlight('a <b>clipped'), [{ text: 'a <b>clipped', hit: false }]);
});

test('renderEvidence: four groups; an excerpt with HTML stays text and only marks become <mark>', () => {
  const root = render({
    items: [{ id: 'a/1', title: 'T', sourceType: 'web', capturedAt: '2026-12-01T10:00:00Z', archived: true, excerpt: '<img src=x onerror=p()> <b>lock</b>' }],
    claims: [{ itemId: 'a/1', text: 'A claim' }],
    entities: [{ id: 'e', name: 'Martin', type: 'person', itemIds: ['a/1', 'z'] }],
    topics: [{ id: 't 1', name: 'Systems', itemCount: 1 }],
  });
  assert.deepEqual(root.all('h2').map((h) => h.textContent), ['Items', 'Claims', 'People and things', 'Topics']);
  assert.equal(root.all('img').length, 0);
  assert.ok(root.textContent.includes('<img src=x onerror=p()> lock'));
  assert.deepEqual(root.all('mark').map((m) => m.textContent), ['lock']);
  assert.deepEqual(root.all('a').map((a) => [a.textContent, a.href]), [
    ['T', '/index.html?item=a%2F1'],
    ['A claim', '/index.html?item=a%2F1'],
    ['T', '/index.html?item=a%2F1'],
    ['item 2', '/index.html?item=z'],
    ['Systems', '/topics.html?id=t%201'],
  ]);
  assert.ok(root.textContent.includes('archived'));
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

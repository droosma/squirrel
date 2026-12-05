import assert from 'node:assert/strict';
import { readFileSync } from 'node:fs';
import { test } from 'node:test';
import { VOICE, squirrelArt, squirrelFor } from '../lib/squirrel.js';

const fakeDoc = () => ({
  createElementNS: (ns, tag) => {
    const node = { ns, tag, attrs: {}, children: [], text: '' };
    node.setAttribute = (k, v) => { node.attrs[k] = v; };
    node.appendChild = (c) => { node.children.push(c); return c; };
    Object.defineProperty(node, 'textContent', { set: (v) => { node.text = v; } });
    return node;
  },
});
const walk = (n) => [n, ...n.children.flatMap(walk)];
const classes = (svg) => walk(svg).map((n) => n.attrs.class).filter(Boolean);

test('squirrelFor', () => {
  const want = { captured: 'holding', processing: 'burying', failed: 'stuck', 'needs-extractor': 'stuck', 'blocked-auth': 'stuck', 'blocked-quota': 'stuck', summarised: null, done: null, undefined: null };
  for (const [status, state] of Object.entries(want)) assert.equal(squirrelFor(status === 'undefined' ? undefined : status), state, status);
});

test('every state has a voice line and a decorative svg', () => {
  for (const state of Object.keys(VOICE)) {
    const svg = squirrelArt(fakeDoc(), state, 130);
    assert.equal(svg.tag, 'svg');
    assert.equal(svg.attrs['aria-hidden'], 'true');
    assert.equal(svg.attrs.focusable, 'false');
    assert.equal(svg.attrs.viewBox, '0 0 130 100');
    assert.equal(svg.attrs.class, `squirrel squirrel-${state}`);
    assert.equal(svg.attrs.height, '100');
  }
  assert.equal(squirrelArt(fakeDoc(), 'holding', 65).attrs.height, '50');
});

test('animated classes per state', () => {
  const burying = squirrelArt(fakeDoc(), 'burying', 130);
  const all = walk(burying);
  assert.equal(classes(burying).filter((c) => c === 'sq-acorn').length, 1);
  assert.equal(classes(burying).filter((c) => c.startsWith('sq-dirt')).length, 3);
  const at = (pred) => burying.children.findIndex((n) => walk(n).some(pred));
  assert.ok(at((n) => n.attrs.class === 'sq-acorn') < at((n) => n.attrs.d === 'M82 88A22 12 0 0 1 126 88Z'));
  assert.ok(all.length > 10);
  const holding = classes(squirrelArt(fakeDoc(), 'holding', 130));
  assert.ok(holding.includes('sq-tail') && !holding.includes('sq-body'));
  for (const state of ['stashed', 'stuck']) assert.deepEqual(classes(squirrelArt(fakeDoc(), state, 130)), [`squirrel squirrel-${state}`]);
});

test('stuck art has the question mark and the rolled acorn', () => {
  const nodes = walk(squirrelArt(fakeDoc(), 'stuck', 130));
  assert.equal(nodes.find((n) => n.tag === 'text').text, '?');
  assert.equal(nodes.find((n) => n.tag === 'g').attrs.transform, 'rotate(70 114 82)');
});

test('unknown state throws', () => assert.throws(() => squirrelArt(fakeDoc(), 'asleep', 130)));

test('module source is CSP safe', () => {
  const src = readFileSync(new URL('../lib/squirrel.js', import.meta.url), 'utf8');
  assert.doesNotMatch(src, /innerHTML/);
  assert.doesNotMatch(src, /style/i);
});

import assert from 'node:assert/strict';
import { readFileSync } from 'node:fs';
import { test } from 'node:test';
import { VOICE, squirrelArt, squirrelFor } from '../lib/squirrel.js';

// Records each attribute in order, with whether the node had a parent at that moment.
const fakeDoc = () => ({
  createElement: (tag) => {
    const node = { tag, attrs: {}, children: [], parent: null, setWhileDetached: [] };
    node.setAttribute = (k, v) => { node.attrs[k] = v; if (!node.parent) node.setWhileDetached.push(k); };
    node.appendChild = (c) => { c.parent = node; node.children.push(c); return c; };
    return node;
  },
});
const STILL_MEDIA = '(prefers-reduced-motion: reduce)';

test('squirrelFor', () => {
  const want = { captured: 'holding', processing: 'burying', failed: 'stuck', 'needs-extractor': 'stuck', 'blocked-auth': 'stuck', 'blocked-quota': 'stuck', summarised: null, done: null, undefined: null };
  for (const [status, state] of Object.entries(want)) assert.equal(squirrelFor(status === 'undefined' ? undefined : status), state, status);
});

test('each state has a voice line and a decorative picture of its two files', () => {
  assert.deepEqual(Object.keys(VOICE), ['holding', 'burying', 'stashed', 'stuck']);
  for (const state of Object.keys(VOICE)) {
    const picture = squirrelArt(fakeDoc(), state, 158);
    assert.equal(picture.tag, 'picture');
    assert.deepEqual(picture.attrs, { class: `squirrel squirrel-${state}`, 'aria-hidden': 'true' });
    const [source, img] = picture.children;
    assert.deepEqual([source.tag, img.tag, picture.children.length], ['source', 'img', 2]);
    assert.deepEqual(source.attrs, { media: STILL_MEDIA, srcset: `/art/1/${state}-still.webp` });
    const { src, ...rest } = img.attrs;
    assert.match(src, state === 'stashed' ? /^\/art\/1\/stashed\.webp\?\d+$/ : new RegExp(`^/art/1/${state}\\.webp$`));
    assert.deepEqual(rest, { alt: '', width: '158', height: '122' });
    assert.ok(!img.setWhileDetached.includes('src'), 'src is set when the source is next to the img');
  }
  assert.equal(squirrelArt(fakeDoc(), 'holding', 448).children[1].attrs.height, '345');
});

test('each stashed picture has a new address, so the animation starts again', () => {
  const src = () => squirrelArt(fakeDoc(), 'stashed', 158).children[1].attrs.src;
  assert.notEqual(src(), src());
});

test('unknown state throws', () => {
  for (const state of ['asleep', 'toString']) assert.throws(() => squirrelArt(fakeDoc(), state, 158), /Unknown squirrel state/);
});

test('module source is CSP safe', () => {
  const src = readFileSync(new URL('../lib/squirrel.js', import.meta.url), 'utf8');
  assert.doesNotMatch(src, /innerHTML/);
  assert.doesNotMatch(src, /style/i);
});

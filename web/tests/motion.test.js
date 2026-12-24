import assert from 'node:assert/strict';
import { beforeEach, test } from 'node:test';
import { land, MAX_MOVING, settle, tuck } from '../lib/motion.js';

// A fake page: each animation is over when the test says so (`finishAll`).
let reduced;
let animations;
let created;

beforeEach(() => {
  reduced = false;
  animations = [];
  created = 0;
  globalThis.matchMedia = () => ({ matches: reduced });
  globalThis.innerHeight = 800;
  globalThis.document = { hidden: false, createElement: () => { created++; return node(); } };
});

function node({ top = 100, tags = 0, summary = false } = {}) {
  const el = {
    style: {}, children: [], parent: null, offsetWidth: 360, offsetHeight: 120,
    setAttribute() {},
    append(child) { child.parent = el; el.children.push(child); },
    remove() { el.parent.children.splice(el.parent.children.indexOf(el), 1); },
    getBoundingClientRect: () => ({ left: 0, top, width: 360, height: 120 }),
    querySelectorAll: () => Array.from({ length: tags }, () => node()),
    querySelector: () => (summary ? node() : null),
    animate(frames, options) {
      const animation = { el, frames, options };
      animation.finished = new Promise((resolve) => { animation.finish = resolve; });
      animations.push(animation);
      return animation;
    },
  };
  return el;
}

const mate = (top) => ({ querySelector: () => node({ top }) });

/** Ends the animations, also the ones that start after another one ended, until `promise` resolves. */
async function finishAll(promise) {
  let over = false;
  promise.then(() => { over = true; });
  while (!over) {
    animations.forEach((a) => a.finish());
    await new Promise((resolve) => setImmediate(resolve));
  }
  return promise;
}

test('reduced motion or a hidden page: each movement resolves at once, creates no element and animates nothing', async () => {
  for (const off of [() => { reduced = true; }, () => { reduced = false; document.hidden = true; }]) {
    off();
    const li = node({ tags: 2, summary: true });
    assert.deepEqual(await Promise.all([land(li), settle(li), tuck(li, mate(50))]), [false, false, false]);
    assert.deepEqual([created, animations.length, li.children.length], [0, 0, 0]);
  }
});

test('after each movement no extra element and no inline style is left', async () => {
  for (const run of [land, settle, (li) => tuck(li, mate(50))]) {
    const li = node({ tags: 2, summary: true });
    assert.equal(await finishAll(run(li)), true);
    assert.deepEqual([li.children.length, li.style], [0, {}]);
  }
});

test('land: the drop takes 760 ms and 12 leaves start when the card touches the list', async () => {
  const li = node();
  const landed = land(li);
  assert.equal(animations[0].options.duration, 760);
  assert.equal(li.children.length, 12);
  assert.deepEqual([...new Set(animations.slice(1).map((a) => a.options.delay))], [460]);
  await finishAll(landed);
});

test('settle: one tag and the summary take 700 ms; many tags take no longer than five', async () => {
  const li = node({ tags: 9, summary: true });
  const settled = settle(li);
  const ends = animations.map((a) => (a.options.delay ?? 0) + a.options.duration);
  assert.equal(ends[0], 700);
  assert.equal(Math.max(...ends), 1060);
  assert.equal(animations.at(-1).options.duration, 550);
  await finishAll(settled);
});

test('tuck: the card flies, closes its gap and the squirrel hops, in about 1 s', async () => {
  const li = node({ top: 300 });
  assert.equal(await finishAll(tuck(li, mate(50))), true);
  assert.deepEqual(animations.map((a) => [a.el === li, a.options.duration]), [[true, 640], [false, 560], [true, 300]]);
});

test('tuck: no flight when the squirrel is out of sight or not there', async () => {
  for (const squirrel of [mate(-500), mate(900), null, { querySelector: () => null }]) {
    assert.equal(await tuck(node(), squirrel), false);
  }
  assert.equal(animations.length, 0);
});

test('ten cards that arrive together: no more than 3 move; a card that moves may move again', async () => {
  const cards = Array.from({ length: 10 }, () => node({ tags: 1 }));
  const runs = cards.map(land);
  assert.equal(cards.filter((li) => li.children.length > 0).length, MAX_MOVING);
  const again = settle(cards[0]);
  const other = settle(cards[9]);
  assert.equal(await other, false);
  assert.equal((await finishAll(Promise.all([...runs, again]))).filter(Boolean).length, 4);
  assert.equal(await finishAll(land(cards[9])), true); // the places are free again
});

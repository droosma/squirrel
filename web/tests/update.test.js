import { test } from 'node:test';
import assert from 'node:assert/strict';
import { readFile } from 'node:fs/promises';
import { cacheNameFor, isVersioned, routeFor } from '../lib/sw-rules.js';
import { activate, CHECK_INTERVAL_MS, MIN_CHECK_GAP_MS, NUDGE_DELAYS_MS, updateAction, updateChecker, watchForUpdates } from '../lib/update.js';

test('version placeholder: an unreplaced placeholder means unknown ("dev")', () => {
  assert.equal(isVersioned('__SQUIRREL_VERSION__'), false);
  assert.equal(isVersioned(''), false);
  assert.equal(isVersioned('0123456789AB'), false, 'the host writes lower-case hex');
  assert.equal(isVersioned('0123456789ab'), true);
});

test('sw.js holds the placeholder exactly once, so the host replacement cannot touch other code', async () => {
  const sw = await readFile(new URL('../sw.js', import.meta.url), 'utf8');
  assert.equal(sw.split('__SQUIRREL_VERSION__').length - 1, 1);
  assert.match(sw, /^const VERSION = '__SQUIRREL_VERSION__';$/m);
});

test('cache name: one cache per version, squirrel-dev when the version is unknown', () => {
  assert.equal(cacheNameFor('a1b2c3d4e5f6'), 'squirrel-a1b2c3d4e5f6');
  assert.equal(cacheNameFor('__SQUIRREL_VERSION__'), 'squirrel-dev');
});

test('routes: share POST, API and login pass through; with a version, navigations and assets cache-first', () => {
  const r = (over) => routeFor({ method: 'GET', pathname: '/app.css', mode: 'no-cors', sameOrigin: true, versioned: true, ...over });
  assert.equal(r({ method: 'POST', pathname: '/share-target', mode: 'navigate' }), 'share');
  assert.equal(r({ method: 'POST', pathname: '/share-target', mode: 'navigate', versioned: false }), 'share');
  assert.equal(r({ pathname: '/api/captures', mode: 'cors' }), 'pass');
  assert.equal(r({ method: 'PATCH', pathname: '/api/captures/x' }), 'pass');
  assert.equal(r({ pathname: '/.auth/me' }), 'pass');
  assert.equal(r({ sameOrigin: false }), 'pass');
  assert.equal(r({ method: 'POST', pathname: '/other' }), 'pass');
  // BUG-6: the page comes from the same versioned cache as its scripts, so HTML and JS never mix versions.
  assert.equal(r({ pathname: '/note.html', mode: 'navigate' }), 'cache-first');
  assert.equal(r({ pathname: '/', mode: 'navigate' }), 'cache-first');
  assert.equal(r({}), 'cache-first');
  assert.equal(r({ pathname: '/lib/page.js', mode: 'cors' }), 'cache-first');
  // Unknown version (SWA, mock host): static files also go to the network first, so they are never stale.
  assert.equal(r({ versioned: false }), 'network-first');
  assert.equal(r({ pathname: '/note.html', mode: 'navigate', versioned: false }), 'network-first');
});

test('update decision: nothing waiting -> not yet', () => {
  assert.equal(updateAction({ waiting: false, hidden: true, interacted: false }), 'not-yet');
});

test('update decision: hidden -> now, also after an interaction', () => {
  assert.equal(updateAction({ waiting: true, hidden: true, interacted: true }), 'now');
});

test('update decision: not interacted -> now, no time limit', () => {
  assert.equal(updateAction({ waiting: true, hidden: false, interacted: false }), 'now');
});

test('update decision: interacted and visible -> prompt', () => {
  assert.equal(updateAction({ waiting: true, hidden: false, interacted: true }), 'prompt');
});

function fakeRegistration() {
  const sent = [];
  const worker = (name) => ({ postMessage: (message) => sent.push(`${name} ${message.type}`) });
  return { sent, registration: { active: worker('old'), waiting: worker('new') } };
}

test('activate: while the new worker still waits, the old one gets a few spaced messages (#791)', (t) => {
  t.mock.timers.enable({ apis: ['setTimeout'] });
  const { sent, registration } = fakeRegistration();
  activate(registration);
  assert.deepEqual(sent, ['new SKIP_WAITING']);
  for (const [i, delay] of NUDGE_DELAYS_MS.entries()) {
    t.mock.timers.tick(delay - 1);
    assert.equal(sent.length, i + 1, 'not before its delay');
    t.mock.timers.tick(1);
    assert.equal(sent.at(-1), 'old nudge');
  }
  t.mock.timers.tick(60000);
  assert.equal(sent.length, 1 + NUDGE_DELAYS_MS.length, 'the nudges end');
});

test('activate: no more messages once the new worker no longer waits', (t) => {
  t.mock.timers.enable({ apis: ['setTimeout'] });
  const { sent, registration } = fakeRegistration();
  activate(registration);
  registration.waiting = null;
  t.mock.timers.tick(60000);
  assert.deepEqual(sent, ['new SKIP_WAITING']);
  activate(registration); // nothing waits: nothing to do
  assert.deepEqual(sent, ['new SKIP_WAITING']);
});

test('update check: focus, online and show within one minute ask once; after 61 seconds again', (t) => {
  t.mock.timers.enable({ apis: ['setTimeout'] });
  let time = 0;
  let calls = 0;
  const check = updateChecker(async () => { calls++; }, () => time);
  for (time of [0, 10_000, 20_000]) check();
  assert.equal(calls, 1);
  time = MIN_CHECK_GAP_MS + 1000;
  check();
  assert.equal(calls, 2);
  t.mock.timers.tick(MIN_CHECK_GAP_MS * 3);
  assert.equal(calls, 2, 'the check that ran cancels the waiting one');
});

test('update check: a call inside the minute runs when the minute ends, once', (t) => {
  t.mock.timers.enable({ apis: ['setTimeout'] });
  let calls = 0;
  let time = 0;
  const check = updateChecker(async () => { calls++; }, () => time);
  check();
  time = 45_000;
  check();
  check();
  t.mock.timers.tick(MIN_CHECK_GAP_MS - 45_000 - 1);
  assert.equal(calls, 1);
  t.mock.timers.tick(1);
  assert.equal(calls, 2);
  t.mock.timers.tick(MIN_CHECK_GAP_MS * 3);
  assert.equal(calls, 2);
});

test('update check: a failed check (offline) is silent and the next one asks again', async () => {
  let calls = 0;
  let time = 0;
  const check = updateChecker(async () => { calls++; throw new TypeError('offline'); }, () => time);
  check();
  time = MIN_CHECK_GAP_MS;
  check();
  await new Promise((resolve) => setImmediate(resolve)); // an unhandled rejection would fail the test
  assert.equal(calls, 2);
});

/** watchForUpdates with a fake page: which events ask for a new version. */
async function watchedPage(t) {
  t.mock.timers.enable({ apis: ['setTimeout', 'setInterval'] });
  const page = { time: 0, calls: 0, window: new EventTarget(), document: new EventTarget() };
  page.document.visibilityState = 'visible';
  const registration = Object.assign(new EventTarget(), { update: async () => { page.calls++; }, waiting: null, installing: null });
  const globals = { window: page.window, document: page.document, navigator: { serviceWorker: new EventTarget() }, performance: { now: () => page.time } };
  for (const [name, value] of Object.entries(globals)) {
    const old = Object.getOwnPropertyDescriptor(globalThis, name);
    Object.defineProperty(globalThis, name, { configurable: true, value });
    t.after(() => (old ? Object.defineProperty(globalThis, name, old) : delete globalThis[name]));
  }
  await watchForUpdates(registration);
  return page;
}

test('update check: on open, and again at once on focus, online or show', async (t) => {
  const page = await watchedPage(t);
  assert.equal(page.calls, 1, 'on open');
  let expected = 1;
  for (const [target, type] of [[page.window, 'focus'], [page.window, 'online'], [page.document, 'visibilitychange']]) {
    page.time += MIN_CHECK_GAP_MS;
    target.dispatchEvent(new Event(type));
    assert.equal(page.calls, ++expected, type);
  }
});

test('update check: each 15 minutes while visible, not while hidden', async (t) => {
  const page = await watchedPage(t);
  assert.equal(CHECK_INTERVAL_MS, 15 * 60 * 1000);
  page.time = CHECK_INTERVAL_MS;
  t.mock.timers.tick(CHECK_INTERVAL_MS);
  assert.equal(page.calls, 2);
  page.document.visibilityState = 'hidden';
  page.time += CHECK_INTERVAL_MS;
  t.mock.timers.tick(CHECK_INTERVAL_MS);
  assert.equal(page.calls, 2);
});

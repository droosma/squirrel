import { test } from 'node:test';
import assert from 'node:assert/strict';
import { readFile } from 'node:fs/promises';
import { cacheNameFor, isVersioned, routeFor } from '../lib/sw-rules.js';
import { STARTUP_WINDOW_MS, updateAction } from '../lib/update.js';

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
  assert.equal(updateAction({ waiting: false, hidden: true, interacted: false, sinceLoadMs: 0 }), 'not-yet');
});

test('update decision A: at startup, before any interaction -> now', () => {
  assert.equal(updateAction({ waiting: true, hidden: false, interacted: false, sinceLoadMs: 300 }), 'now');
  assert.equal(updateAction({ waiting: true, hidden: false, interacted: false, sinceLoadMs: STARTUP_WINDOW_MS }), 'now');
});

test('update decision B: after an interaction or after the startup window -> on hide', () => {
  assert.equal(updateAction({ waiting: true, hidden: false, interacted: true, sinceLoadMs: 300 }), 'on-hide');
  assert.equal(updateAction({ waiting: true, hidden: false, interacted: false, sinceLoadMs: STARTUP_WINDOW_MS + 1 }), 'on-hide');
});

test('update decision B: the page is hidden -> now, also after an interaction', () => {
  assert.equal(updateAction({ waiting: true, hidden: true, interacted: true, sinceLoadMs: 600000 }), 'now');
});

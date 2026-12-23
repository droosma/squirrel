import { readFileSync } from 'node:fs';
import { test } from 'node:test';
import assert from 'node:assert/strict';
import { cacheNameFor, routeFor } from '../lib/sw-rules.js';

const route = (over) => routeFor({ method: 'GET', pathname: '/list.js', sameOrigin: true, versioned: true, ...over });

test('cache name: a new version gets a new cache, so activate deletes the old one', () => {
  assert.notEqual(cacheNameFor('aaaaaaaaaaaa'), cacheNameFor('bbbbbbbbbbbb'));
  assert.equal(cacheNameFor('short'), 'squirrel-dev');
  assert.equal(cacheNameFor(undefined), 'squirrel-dev');
});

test('fetch routing: share target only for a same-origin POST', () => {
  assert.equal(route({ method: 'POST', pathname: '/share-target' }), 'share');
  assert.equal(route({ method: 'POST', pathname: '/share-target', sameOrigin: false }), 'pass');
  assert.equal(route({ method: 'GET', pathname: '/share-target' }), 'cache-first');
  assert.equal(route({ method: 'POST', pathname: '/other' }), 'pass');
});

test('fetch routing: API and auth never use the cache, in both modes', () => {
  for (const versioned of [true, false]) {
    assert.equal(route({ pathname: '/api/captures', versioned }), 'pass');
    assert.equal(route({ pathname: '/.auth/me', versioned }), 'pass');
    assert.equal(route({ pathname: '/health', versioned }), 'pass');
  }
});

test('fetch routing: /setup is not handled, and the setup page is not in the offline list', () => {
  for (const versioned of [true, false]) {
    for (const pathname of ['/setup', '/setup/state', '/setup/public-check/abc']) assert.equal(route({ pathname, versioned }), 'pass', pathname);
  }
  const list = /const SHELL_FILES = \[([\s\S]*?)\];/.exec(readFileSync(new URL('../sw.js', import.meta.url), 'utf8'))[1];
  assert.doesNotMatch(list, /setup/);
});

test('fetch routing: shell files are cache-first when versioned, network-first when not', () => {
  assert.equal(route({ pathname: '/note.html' }), 'cache-first');
  assert.equal(route({ pathname: '/note.html', versioned: false }), 'network-first');
  assert.equal(route({ pathname: '/', sameOrigin: false }), 'pass');
});

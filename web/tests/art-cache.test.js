import { test } from 'node:test';
import assert from 'node:assert/strict';
import { artCacheName, artResponse, isStaleCache } from '../lib/art-cache.js';
import { cacheNameFor, routeFor } from '../lib/sw-rules.js';

const route = (over) => routeFor({ method: 'GET', pathname: '/art/1/wood.webp', sameOrigin: true, versioned: true, ...over });

// Enough of Cache Storage for artResponse: caches by name, entries by path.
function fakeCaches() {
  const caches = new Map();
  return {
    caches,
    async open(name) {
      const entries = caches.get(name) ?? new Map();
      caches.set(name, entries);
      return { match: async (path) => entries.get(path)?.clone(), put: async (path, res) => { entries.set(path, res); } };
    },
  };
}

async function get(cacheStorage, fetchFn, path = '/art/1/wood.webp') {
  const writes = [];
  const res = await artResponse({ path, request: path, cacheStorage, fetchFn, keep: (p) => writes.push(p) });
  await Promise.all(writes);
  return res;
}

const online = async () => new Response('picture');
const offline = async () => { throw new TypeError('Failed to fetch'); };

test('art route: /art/<number>/ in both modes, only a same-origin GET', () => {
  for (const versioned of [true, false]) assert.equal(route({ versioned }), 'art');
  assert.equal(route({ pathname: '/art/12/wood.webp' }), 'art');
  assert.equal(route({ pathname: '/app.css' }), 'cache-first');
  assert.equal(route({ pathname: '/art/wood.webp' }), 'cache-first');
  assert.equal(route({ method: 'POST' }), 'pass');
  assert.equal(route({ sameOrigin: false }), 'pass');
});

test('art: the first request fills squirrel-art-<number>, the second one works offline', async () => {
  const storage = fakeCaches();
  assert.equal(await (await get(storage, online)).text(), 'picture');
  assert.deepEqual([...storage.caches.keys()], ['squirrel-art-1']);
  assert.equal(await (await get(storage, offline)).text(), 'picture');
});

test('art: a failed request answers without an error and is not cached', async () => {
  const storage = fakeCaches();
  assert.equal((await get(storage, offline)).status, 503);
  for (const status of [404, 206, 500]) assert.equal((await get(storage, async () => new Response('x', { status }))).status, status);
  assert.equal(storage.caches.get('squirrel-art-1').size, 0);
});

test('art: without Cache Storage, or with a full one, the picture still comes from the network', async () => {
  const broken = { open: async () => { throw new Error('no storage'); } };
  assert.equal(await (await get(broken, online)).text(), 'picture');
  const full = { open: async () => ({ match: async () => undefined, put: async () => { throw new Error('quota'); } }) };
  assert.equal(await (await get(full, online)).text(), 'picture');
});

test('activate: a new app version drops the old shell cache and keeps the art cache', () => {
  const shell = cacheNameFor('bbbbbbbbbbbb');
  const keys = [cacheNameFor('aaaaaaaaaaaa'), shell, artCacheName(1), artCacheName(0), artCacheName(2)];
  assert.deepEqual(keys.filter((key) => isStaleCache(key, shell)), ['squirrel-aaaaaaaaaaaa', 'squirrel-art-0', 'squirrel-art-2']);
});

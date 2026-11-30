import { test } from 'node:test';
import assert from 'node:assert/strict';
import { DB_VERSION, MIGRATIONS, upgradeDb } from '../lib/db.js';

// A fake IDBDatabase during onupgradeneeded: stores with their records. Creating an existing store throws, like IndexedDB.
function fakeDb(stores = {}) {
  const map = new Map(Object.entries(stores).map(([name, records]) => [name, new Map(records.map((r) => [r.id, r]))]));
  return {
    map,
    createObjectStore(name) {
      if (map.has(name)) throw new Error(`ConstraintError: ${name} exists`);
      map.set(name, new Map());
      return { createIndex() {} };
    },
    deleteObjectStore(name) { map.delete(name); },
  };
}

const v1Body = { schemaVersion: 1, id: 'a', text: 'https://a.example', note: 'n', capturedAt: '2026-11-01T08:00:00.000Z', client: 'pwa/1', state: 'pending-sync' };
const v2Body = { ...v1Body, schemaVersion: 2, id: 'b', tags: ['rust'], state: 'pending-note' };

test('the schema version is the number of migration steps', () => {
  assert.equal(DB_VERSION, MIGRATIONS.length);
  assert.equal(DB_VERSION, 2);
});

test('a new database gets every store', () => {
  const db = fakeDb();
  upgradeDb(db, 0);
  assert.deepEqual([...db.map.keys()], ['captures', 'kv']);
});

test('upgrade from version 1 keeps pending v1 and v2 capture bodies', () => {
  const db = fakeDb({ captures: [v1Body, v2Body] });
  const captures = db.map.get('captures');
  upgradeDb(db, 1);
  assert.equal(db.map.get('captures'), captures, 'the captures store is not recreated');
  assert.deepEqual([...captures.values()], [v1Body, v2Body]);
  assert.ok(db.map.has('kv'));
});

test('the current version needs no step', () => {
  const db = fakeDb({ captures: [v1Body], kv: [] });
  upgradeDb(db, DB_VERSION);
  assert.deepEqual([...db.map.get('captures').values()], [v1Body]);
});

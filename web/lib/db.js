// IndexedDB helpers, shared by the service worker and the pages.
// Object store "captures" (key "id", index "state") and, since version 2, "kv" (key-value: tag cache, drafts).

const DB_NAME = 'squirrel';
const STORE = 'captures';
const KV = 'kv';

/**
 * Schema steps. Step i upgrades version i to version i + 1. Pending shares must survive every app update (D11, D44):
 * append new steps only, and never delete or recreate a store that holds data.
 */
export const MIGRATIONS = [
  (db) => db.createObjectStore(STORE, { keyPath: 'id' }).createIndex('state', 'state'),
  (db) => db.createObjectStore(KV),
];
export const DB_VERSION = MIGRATIONS.length;

/** Runs the steps after oldVersion. Called from onupgradeneeded. */
export function upgradeDb(db, oldVersion) {
  for (let version = oldVersion; version < MIGRATIONS.length; version++) MIGRATIONS[version](db);
}

let dbPromise = null;

function openDb() {
  dbPromise ??= new Promise((resolve, reject) => {
    const req = indexedDB.open(DB_NAME, DB_VERSION);
    req.onupgradeneeded = (event) => upgradeDb(req.result, event.oldVersion);
    req.onsuccess = () => {
      // A newer page or worker wants to upgrade: close, so it is not blocked. The next call opens again.
      req.result.onversionchange = () => {
        req.result.close();
        dbPromise = null;
      };
      resolve(req.result);
    };
    req.onerror = () => {
      dbPromise = null;
      reject(req.error);
    };
  });
  return dbPromise;
}

// Runs one request in its own transaction. Resolves when the transaction commits,
// so a caller that awaits a write knows the data is on disk.
async function run(mode, makeRequest, storeName = STORE) {
  const db = await openDb();
  return new Promise((resolve, reject) => {
    const tx = db.transaction(storeName, mode);
    const req = makeRequest(tx.objectStore(storeName));
    tx.oncomplete = () => resolve(req.result);
    tx.onerror = () => reject(tx.error);
    tx.onabort = () => reject(tx.error);
  });
}

export function getRecord(id) {
  return run('readonly', (s) => s.get(id));
}

export function putRecord(record) {
  return run('readwrite', (s) => s.put(record));
}

export function deleteRecord(id) {
  return run('readwrite', (s) => s.delete(id));
}

export function listByState(state) {
  return run('readonly', (s) => s.index('state').getAll(state));
}

export function listAll() {
  return run('readonly', (s) => s.getAll());
}

export function getValue(key) {
  return run('readonly', (s) => s.get(key), KV);
}

export function putValue(key, value) {
  return run('readwrite', (s) => s.put(value, key), KV);
}

export function deleteValue(key) {
  return run('readwrite', (s) => s.delete(key), KV);
}

/** The kv keys that start with prefix. */
export function listKeys(prefix) {
  return run('readonly', (s) => s.getAllKeys(IDBKeyRange.bound(prefix, `${prefix}\uffff`)), KV);
}

/** The store interface that lib/sync.js expects. */
export const idbStore = { get: getRecord, listByState, put: putRecord, remove: deleteRecord, getValue };

// IndexedDB helpers, shared by the service worker and the pages.
// Object store "captures" (key "id", index "state") and, since version 2, "kv" (key-value, for the tag cache).

const DB_NAME = 'squirrel';
const DB_VERSION = 2;
const STORE = 'captures';
const KV = 'kv';

let dbPromise = null;

function openDb() {
  dbPromise ??= new Promise((resolve, reject) => {
    const req = indexedDB.open(DB_NAME, DB_VERSION);
    req.onupgradeneeded = (event) => {
      const db = req.result;
      if (event.oldVersion < 1) db.createObjectStore(STORE, { keyPath: 'id' }).createIndex('state', 'state');
      if (event.oldVersion < 2) db.createObjectStore(KV);
    };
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

/** The store interface that lib/sync.js expects. */
export const idbStore = { listByState, put: putRecord, remove: deleteRecord };

// IndexedDB helpers, shared by the service worker and the pages.
// One object store "captures", key "id", index "state".

const DB_NAME = 'squirrel';
const DB_VERSION = 1;
const STORE = 'captures';

let dbPromise = null;

function openDb() {
  dbPromise ??= new Promise((resolve, reject) => {
    const req = indexedDB.open(DB_NAME, DB_VERSION);
    req.onupgradeneeded = () => {
      const store = req.result.createObjectStore(STORE, { keyPath: 'id' });
      store.createIndex('state', 'state');
    };
    req.onsuccess = () => resolve(req.result);
    req.onerror = () => {
      dbPromise = null;
      reject(req.error);
    };
  });
  return dbPromise;
}

// Runs one request in its own transaction. Resolves when the transaction commits,
// so a caller that awaits a write knows the data is on disk.
async function run(mode, makeRequest) {
  const db = await openDb();
  return new Promise((resolve, reject) => {
    const tx = db.transaction(STORE, mode);
    const req = makeRequest(tx.objectStore(STORE));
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

/** The store interface that lib/sync.js expects. */
export const idbStore = { listByState, put: putRecord, remove: deleteRecord };

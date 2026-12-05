// Drafts (D44): the note page and the list's edit form save typed input to IndexedDB (store "kv") while the user types,
// so a reload (for example an app update) never loses it. Cleared after a successful save or a cancel.
import { deleteValue, getValue, listKeys, putValue } from './db.js';

export const SAVE_DELAY_MS = 300;
const idbKv = { get: getValue, put: putValue, remove: deleteValue, keys: listKeys };
const drafts = new Set();

/**
 * A draft under one key. save(value) writes after SAVE_DELAY_MS without new input; flush() writes now.
 * Writes run in order, so a clear() after a save() always wins. Storage errors are swallowed: a draft is a safety net.
 */
export function createDraft(key, { store = idbKv, delayMs = SAVE_DELAY_MS } = {}) {
  let timer = null;
  let pending = null;
  let last = Promise.resolve();
  const queue = (write) => {
    last = last.then(write).catch(() => {});
    return last;
  };
  const write = () => {
    timer = null;
    const value = pending;
    pending = null;
    return queue(() => store.put(key, value));
  };

  const draft = {
    async load() {
      try {
        return (await store.get(key)) ?? null;
      } catch {
        return null;
      }
    },
    save(value) {
      pending = value;
      clearTimeout(timer);
      timer = setTimeout(write, delayMs);
    },
    flush() {
      if (timer === null) return last;
      clearTimeout(timer);
      return write();
    },
    clear() {
      clearTimeout(timer);
      timer = null;
      pending = null;
      return queue(() => store.remove(key));
    },
  };
  drafts.add(draft);
  return draft;
}

/** Writes every pending draft now (before a reload, or when the page is hidden). */
export function flushDrafts() {
  return Promise.all([...drafts].map((draft) => draft.flush()));
}

/** The draft keys that start with prefix. */
export async function draftKeys(prefix, store = idbKv) {
  try {
    return await store.keys(prefix);
  } catch {
    return [];
  }
}

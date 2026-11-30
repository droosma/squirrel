import { test } from 'node:test';
import assert from 'node:assert/strict';
import { createDraft, draftKeys, flushDrafts } from '../lib/draft.js';

function memoryKv() {
  const map = new Map();
  return {
    map,
    async get(key) { return map.get(key); },
    async put(key, value) { map.set(key, structuredClone(value)); },
    async remove(key) { map.delete(key); },
    async keys(prefix) { return [...map.keys()].filter((k) => k.startsWith(prefix)); },
  };
}

const wait = (ms) => new Promise((resolve) => { setTimeout(resolve, ms); });

test('save is debounced: only the last value is written, after the delay', async () => {
  const store = memoryKv();
  const draft = createDraft('draft:note:a', { store, delayMs: 20 });
  draft.save({ note: 'h' });
  draft.save({ note: 'hello' });
  assert.equal(store.map.size, 0, 'nothing written before the delay');
  await wait(40);
  assert.deepEqual(store.map.get('draft:note:a'), { note: 'hello' });
});

test('restore: load returns the saved draft, or null without one', async () => {
  const store = memoryKv();
  const draft = createDraft('draft:note:b', { store, delayMs: 1000 });
  assert.equal(await draft.load(), null);
  draft.save({ note: 'typed', tags: ['rust'], tagInput: 'mach' });
  await draft.flush();
  assert.deepEqual(await createDraft('draft:note:b', { store }).load(), { note: 'typed', tags: ['rust'], tagInput: 'mach' });
});

test('flushDrafts writes every pending draft at once (before a reload)', async () => {
  const store = memoryKv();
  createDraft('draft:edit:1', { store, delayMs: 60000 }).save({ note: 'one' });
  createDraft('draft:edit:2', { store, delayMs: 60000 }).save({ note: 'two' });
  await flushDrafts();
  assert.deepEqual(await draftKeys('draft:edit:', store), ['draft:edit:1', 'draft:edit:2']);
});

test('clear after save: the draft is gone, also when the save was still pending', async () => {
  const store = memoryKv();
  const draft = createDraft('draft:note:c', { store, delayMs: 10 });
  draft.save({ note: 'x' });
  await draft.flush();
  draft.save({ note: 'y' }); // still pending when the user saves
  await draft.clear();
  await wait(30);
  assert.equal(store.map.has('draft:note:c'), false);
});

test('storage errors do not break the page', async () => {
  const broken = { get: async () => { throw new Error('no idb'); }, put: async () => { throw new Error('no idb'); }, remove: async () => {}, keys: async () => { throw new Error('no idb'); } };
  const draft = createDraft('draft:note:d', { store: broken, delayMs: 1 });
  draft.save({ note: 'x' });
  await draft.flush();
  assert.equal(await draft.load(), null);
  assert.deepEqual(await draftKeys('draft:', broken), []);
});

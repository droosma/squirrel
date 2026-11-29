// Note page: the service worker sends the user here after a share (note.html?id=<id>).
// The share is already saved on the device (D11). This page only adds tags and a note.
// The preview uses only what the share gives (D41): no network fetch for page metadata.
// Typed input is kept as a draft (D44), so a reload (for example an app update) does not lose it.
import { NOTE_MAX, normalizeNote, resolveUrl, SCHEMA_VERSION, STATE } from './lib/capture.js';
import { getRecord, putRecord } from './lib/db.js';
import { createDraft } from './lib/draft.js';
import { onSyncResult, requestSync, showAuthProblem, startServiceWorker } from './lib/page.js';
import { cachedTags, refreshTagCache } from './lib/tag-cache.js';
import { createTagEditor } from './lib/tag-editor.js';
import { hostOf } from './lib/tags.js';

const $ = (id) => document.getElementById(id);
const id = new URLSearchParams(location.search).get('id');
let saved = false;
let editor = null;
const draft = createDraft(`draft:note:${id}`);

startServiceWorker();
onSyncResult(async (result) => {
  if (!saved) return;
  if (result.auth) {
    $('status').textContent = 'Saved on this device.';
    await showAuthProblem($('banner'));
  } else if (await stillLocal()) {
    $('status').textContent = 'Saved on this device. It syncs when you are online.';
  } else {
    $('status').textContent = 'Saved and synced.';
  }
});

show();

async function show() {
  const record = id ? await getRecord(id) : undefined;
  if (!record) {
    $('status').textContent = 'This share is not on this device. It may be synced already. Check the list.';
    return;
  }
  if (record.state === STATE.rejected) {
    $('status').textContent = `The server rejected this share: ${record.error?.message ?? 'unknown error'}`;
  }

  const url = resolveUrl(record);
  $('share-host').textContent = url ? hostOf(url) ?? '' : '';
  $('share-title').textContent = record.title ?? url ?? 'Shared item';
  // Android often sends "title + URL" as text. Show only what the title and the URL line do not show already.
  const extra = (record.text ?? '').replace(/https?:\/\/\S+/gi, '').trim();
  $('share-text').hidden = extra === '' || extra === record.title;
  $('share-text').textContent = extra;
  $('share-url').textContent = url ?? '';
  $('no-url').hidden = url !== null;
  const restored = await draft.load();
  $('note').value = restored?.note ?? record.note ?? '';
  updateCount();

  // Cached suggestions first, so the chips show at once, also offline. Then refresh in the background.
  editor = createTagEditor({
    tagList: await cachedTags(), url, initial: restored?.tags ?? record.tags ?? [], initialInput: restored?.tagInput ?? '', onChange: saveDraft,
  });
  $('tags').replaceChildren(editor.element);
  $('share').hidden = false;
  const fresh = await refreshTagCache();
  if (fresh) editor.setTagList(fresh);
}

function updateCount() {
  $('count').textContent = String($('note').value.length);
}

function saveDraft() {
  if (editor) draft.save({ note: $('note').value, ...editor.getDraft() });
}

async function save(noteValue, tags) {
  const { note, error } = normalizeNote(noteValue);
  $('note-error').hidden = !error;
  $('note-error').textContent = error ?? '';
  if (error) return;

  const record = await getRecord(id);
  if (!record) {
    $('status').textContent = 'This share is already synced.';
    return;
  }
  // A v1 record from an older service worker becomes v2 here, because it now has tags.
  await putRecord({
    ...record, schemaVersion: SCHEMA_VERSION, note, tags, state: STATE.pendingSync, error: undefined, updatedAt: new Date().toISOString(),
  });
  saved = true;
  await draft.clear();
  $('share').hidden = true;
  $('status').textContent = 'Saved. Syncing...';
  await requestSync();
}

async function stillLocal() {
  return (await getRecord(id)) !== undefined;
}

$('note').addEventListener('input', () => {
  updateCount();
  saveDraft();
});
$('note-form').addEventListener('submit', (event) => {
  event.preventDefault();
  save($('note').value, editor.getTags());
});
$('save-plain').addEventListener('click', () => save(null, []));
$('note').maxLength = NOTE_MAX;

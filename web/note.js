// Note page: the service worker sends the user here after a share (note.html?id=<id>&from=share).
// The list links here too (note.html?id=<id>) for a pending item. After a save, a share closes the page, so Android
// returns to the app the user shared from. From the list, the page goes back to the list (lib/after-save.js).
// The share is already saved on the device (D11). This page only adds tags, a note and the reading queue switch.
// The preview uses only what the share gives (D41): no network fetch for page metadata.
// Typed input is kept as a draft (D44), so a reload (for example an app update) does not lose it.
import { afterSaveAction, leaveAfterSave, LIST_URL } from './lib/after-save.js';
import { captureBody, NOTE_MAX, normalizeNote, resolveUrl, SCHEMA_VERSION, STATE } from './lib/capture.js';
import { getRecord, putRecord } from './lib/db.js';
import { createDraft } from './lib/draft.js';
import { failureMessage, markDone, patchCapture, queueItem } from './lib/list-api.js';
import { link, onSyncResult, renderAuthLink, requestSyncAfterClose, showAuthProblem, startServiceWorker, text } from './lib/page.js';
import { noteDraftKey } from './lib/sync.js';
import { cachedTags, refreshTagCache } from './lib/tag-cache.js';
import { createTagEditor } from './lib/tag-editor.js';
import { mountAir } from './lib/scene.js';
import { squirrelArt, VOICE } from './lib/squirrel.js';
import { hostOf } from './lib/tags.js';

const $ = (id) => document.getElementById(id);
const id = new URLSearchParams(location.search).get('id');
let saved = false;
let editor = null;
let queueChanged = false;
const draft = createDraft(noteDraftKey(id));

startServiceWorker();
mountAir(document.querySelector('header'));
renderAuthLink(document.getElementById('auth-link'));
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

// S1: only a trusted edit of the note field (or Save, below) marks the share as seen, so the 10 minute promotion (lib/sync.js) may send it.
// A tap or key elsewhere on the page proves nothing (SEC-12-06). 'input' covers soft keyboards that send no keydown.
$('note').addEventListener('input', async function markSeen(event) {
  if (!event.isTrusted) return;
  $('note').removeEventListener('input', markSeen);
  const record = id ? await getRecord(id) : undefined;
  if (record?.state === STATE.pendingNote && !record.seen) await putRecord({ ...record, seen: true });
});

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
  $('queue').checked = record.queue !== false;

  // Cached suggestions first, so the chips show at once, also offline. Then refresh in the background.
  editor = createTagEditor({
    tagList: await cachedTags(), url, initial: restored?.tags ?? record.tags ?? [], initialInput: restored?.tagInput ?? '', onChange: saveDraft,
  });
  $('tags').replaceChildren(editor.element);
  $('share-art').replaceChildren(squirrelArt(document, 'holding', 88));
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
  const queue = $('queue').checked;
  const { note, error } = normalizeNote(noteValue);
  $('note-error').hidden = !error;
  $('note-error').textContent = error ?? '';
  if (error) return;

  const record = await getRecord(id);
  if (!record) {
    await saveSynced(note, tags, queue);
    return;
  }
  // A v1 record from an older service worker becomes v2 here, because it now has tags.
  await putRecord({
    ...record, ...captureBody({ url: record.url, note, tags, queue }),
    schemaVersion: SCHEMA_VERSION, seen: true, state: STATE.pendingSync, error: undefined, updatedAt: new Date().toISOString(),
  });
  // putRecord resolved on the transaction's complete event: the record is committed, so closing the page cannot lose it.
  saved = true;
  await draft.clear();
  showStashed();
  $('status').textContent = 'Saved. Syncing...';
  await requestSyncAfterClose();
  await leaveAfterSave(afterSaveAction(location.search), { win: window, showConfirmation });
}

// BUG-1: the share synced while the user typed (lib/sync.js promotes it after 10 minutes). Send the note and tags as PATCH,
// and the reading queue switch with its own route.
// If that fails (offline, not logged in), the form and the draft stay, so the user can save again.
async function saveSynced(note, tags, queue) {
  $('status').textContent = 'Saving...';
  let result = await patchCapture(id, { note, tags });
  if (result.ok && !queue) result = await markDone(id);
  else if (result.ok && queueChanged) result = await queueItem(id);
  if (!result.ok) {
    await draft.flush();
    $('status').textContent = failureMessage(result);
    if (result.status === 401 || result.status === 403) await showAuthProblem($('banner'));
    return;
  }
  await draft.clear();
  showStashed();
  $('status').textContent = 'Saved and synced.';
  await leaveAfterSave(afterSaveAction(location.search), { win: window, showConfirmation });
}

// The form makes room for the stashed squirrel. The page does not wait for its animation: it leaves right after.
function showStashed() {
  $('share').hidden = true;
  $('stashed-art').replaceChildren(squirrelArt(document, 'stashed', 88));
  $('stashed').querySelector('.voice').textContent = VOICE.stashed;
  $('stashed').hidden = false;
}

// The browser blocked window.close() (a normal tab or a desktop window).
function showConfirmation() {
  $('saved').replaceChildren(text('Saved ✓ — press Back to return. '), link('Open the list', LIST_URL));
  $('saved').hidden = false;
}

async function stillLocal() {
  return (await getRecord(id)) !== undefined;
}

$('note').addEventListener('input', () => {
  updateCount();
  saveDraft();
});
// Kept on the record at once, so a reload, the 10 minute promotion and Save on the list all send it.
$('queue').addEventListener('change', async () => {
  queueChanged = true;
  const record = id ? await getRecord(id) : undefined;
  if (record) await putRecord({ ...record, queue: $('queue').checked, updatedAt: new Date().toISOString() });
});
$('note-form').addEventListener('submit', (event) => {
  event.preventDefault();
  save($('note').value, editor.getTags());
});
$('save-plain').addEventListener('click', () => save(null, []));
$('note').maxLength = NOTE_MAX;

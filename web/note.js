// Note page: the service worker sends the user here after a share (note.html?id=<id>).
import { NOTE_MAX, normalizeNote, resolveUrl, STATE } from './lib/capture.js';
import { getRecord, putRecord } from './lib/db.js';
import { onSyncResult, requestSync, showAuthProblem, startServiceWorker } from './lib/page.js';

const $ = (id) => document.getElementById(id);
const id = new URLSearchParams(location.search).get('id');
let saved = false;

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
  $('share-title').textContent = record.title ?? url ?? 'Shared item';
  $('share-url').textContent = url ?? '';
  $('no-url').hidden = url !== null;
  $('note').value = record.note ?? '';
  updateCount();
  $('share').hidden = false;
}

function updateCount() {
  $('count').textContent = String($('note').value.length);
}

async function save(noteValue) {
  const { note, error } = normalizeNote(noteValue);
  $('note-error').hidden = !error;
  $('note-error').textContent = error ?? '';
  if (error) return;

  const record = await getRecord(id);
  if (!record) {
    $('status').textContent = 'This share is already synced.';
    return;
  }
  await putRecord({ ...record, note, state: STATE.pendingSync, error: undefined, updatedAt: new Date().toISOString() });
  saved = true;
  $('share').hidden = true;
  $('status').textContent = 'Saved. Syncing...';
  await requestSync();
}

async function stillLocal() {
  return (await getRecord(id)) !== undefined;
}

$('note').addEventListener('input', updateCount);
$('note-form').addEventListener('submit', (event) => {
  event.preventDefault();
  save($('note').value);
});
$('save-plain').addEventListener('click', () => save(null));
$('note').maxLength = NOTE_MAX;

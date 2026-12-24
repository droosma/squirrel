// The Add dialog of the list page: save a link typed or pasted in the PWA. It uses the share path (D11):
// write the record to IndexedDB first, then ask the service worker to sync. A duplicate URL is a new item,
// as with the share target: the contract dedupes by id only.
import { buildCapture, normalizeNote, STATE, validateAddUrl } from './capture.js';
import { putRecord } from './db.js';
import { requestSyncAfterClose } from './page.js';
import { createTagEditor } from './tag-editor.js';

const el = (tag, className, label) => {
  const node = document.createElement(tag);
  if (className) node.className = className;
  if (label !== undefined) node.textContent = label;
  return node;
};

// Prefill only when the browser reads the clipboard without a prompt; otherwise the field stays empty.
async function clipboardUrl() {
  try {
    if ((await navigator.permissions.query({ name: 'clipboard-read' })).state !== 'granted') return '';
    return validateAddUrl(await navigator.clipboard.readText()).url ?? '';
  } catch {
    return '';
  }
}

/** Opens the dialog. It removes itself on close and returns focus to opener. onSaved runs after the record is committed. */
export function openAddDialog({ opener, tagList = [], onSaved = () => {} }) {
  const dialog = el('dialog', 'add-dialog');
  dialog.setAttribute('aria-labelledby', 'add-title');
  const form = el('form');
  const title = el('h2', '', 'Add a link');
  title.id = 'add-title';
  const urlLabel = el('label', '', 'Link');
  const url = el('input');
  Object.assign(url, { type: 'url', name: 'url', autocomplete: 'off', placeholder: 'https://' });
  url.setAttribute('aria-describedby', 'add-url-error');
  urlLabel.append(url);
  const urlError = el('p', 'error');
  urlError.id = 'add-url-error';
  urlError.setAttribute('role', 'alert');
  urlError.hidden = true;
  const noteLabel = el('label', '', 'Note (optional)');
  const note = el('textarea');
  Object.assign(note, { name: 'note', rows: 3 });
  noteLabel.append(note);
  const editor = createTagEditor({ tagList });
  dialog.setTagList = editor.setTagList;
  const save = el('button', '', 'Save');
  save.type = 'submit';
  const cancel = el('button', 'secondary', 'Cancel');
  cancel.type = 'button';
  cancel.addEventListener('click', () => dialog.close());
  const actions = el('div', 'actions');
  actions.append(save, cancel);
  form.append(title, urlLabel, urlError, noteLabel, editor.element, actions);
  dialog.append(form);
  dialog.addEventListener('close', () => { dialog.remove(); opener?.focus(); });

  const showError = (message) => {
    urlError.textContent = message ?? '';
    urlError.hidden = !message;
    url.setAttribute('aria-invalid', String(Boolean(message)));
  };

  form.addEventListener('submit', async (event) => {
    event.preventDefault();
    const checked = validateAddUrl(url.value);
    const { note: cleanNote, error: noteError } = normalizeNote(note.value);
    showError(checked.error ?? noteError);
    if (checked.error) { url.focus(); return; }
    if (noteError) { note.focus(); return; }
    save.disabled = true;
    try {
      const capture = buildCapture({ url: checked.url, note: cleanNote, tags: editor.getTags() });
      await putRecord({ ...capture, seen: true, state: STATE.pendingSync, updatedAt: new Date().toISOString() });
    } catch {
      showError('Could not save on this device. Try again.');
      save.disabled = false;
      return;
    }
    dialog.close();
    await onSaved();
    await requestSyncAfterClose();
  });

  document.body.append(dialog);
  dialog.showModal();
  url.focus();
  clipboardUrl().then((value) => { if (value && url.value === '') { url.value = value; url.select(); } });
  return dialog;
}

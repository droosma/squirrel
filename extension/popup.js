// Popup: preview of the current tab, tag chips, note, Save. Posts to the configured Squirrel origin
// with the user's cookie session (credentials: 'include'; see README.md for the cookie and CORS notes).
// A capture stays in chrome.storage.local until a POST returns 200 or 201 (contract "Client notes").
// All page and server text is set with textContent (D21).
import { apiUrl, buildBody, dropsPending, ignoreWhileRunning, draftFromPage, loginUrl, originStatus, outcome, pendingStatus, readPageMeta, rejectedStatus, saveStatus } from './lib/capture.js';
import { createTagEditor } from './lib/shared/tag-editor.js';
import { parseTagList } from './lib/shared/tags.js';

const $ = (id) => document.getElementById(id);
// Firefox: browser.* returns promises. Its chrome.* is a callback-style porting aid (MDN, WebExtensions JavaScript APIs).
const ext = globalThis.browser ?? chrome;
const statusOf = (res) => (res.type === 'opaqueredirect' ? 0 : res.status); // 0: a login redirect
const { origin } = await ext.storage.sync.get('origin');

if (origin) {
  await start(origin);
} else {
  $('setup').hidden = false;
  $('open-options').addEventListener('click', () => ext.runtime.openOptionsPage());
}

async function start(origin) {
  $('login').addEventListener('click', () => loginUrl(origin).then((url) => ext.tabs.create({ url })));
  await sendPending(origin);

  const [tab] = await ext.tabs.query({ active: true, currentWindow: true });
  const draft = draftFromPage(tab, await readMeta(tab));
  if (!draft.url) {
    $('status').textContent = 'This page has no web address that Squirrel can save.';
    return;
  }
  showPreview(draft);

  const { tags: cached } = await ext.storage.local.get('tags');
  const editor = createTagEditor({ tagList: parseTagList(cached), url: draft.url });
  $('tags').replaceChildren(editor.element);
  $('capture').hidden = false;
  editor.element.querySelector('input').focus();
  refreshTags(origin).then((list) => list && editor.setTagList(list));

  $('capture').addEventListener('keydown', (event) => {
    if (event.key === 'Enter' && (event.ctrlKey || event.metaKey)) $('capture').requestSubmit();
  });
  const captureId = crypto.randomUUID(); // one id per popup: a retry is the same capture on the server
  const submit = ignoreWhileRunning(async () => {
    $('save').disabled = true;
    const body = buildBody(draft, { note: $('note').value, tags: editor.getTags() }, { id: captureId });
    await save(origin, body);
    $('save').disabled = false;
  });
  $('capture').addEventListener('submit', (event) => {
    event.preventDefault();
    submit();
  });
}

async function readMeta(tab) {
  if (!tab?.id) return null;
  try {
    const [{ result }] = await ext.scripting.executeScript({ target: { tabId: tab.id }, func: readPageMeta });
    return result ?? null;
  } catch {
    return null; // The browser's own pages and the web store cannot be read. The tab title and URL still work.
  }
}

function showPreview(draft) {
  $('host').textContent = new URL(draft.url).hostname.replace(/^www\./, '');
  $('title').textContent = draft.title ?? draft.url;
  $('description').textContent = draft.text ?? '';
  $('description').hidden = !draft.text;
  if (draft.image) {
    $('image').src = draft.image;
    $('image').hidden = false;
    $('image').addEventListener('error', () => { $('image').hidden = true; });
  }
}

/** GET /api/tags for suggestions; cached for the next popup. Returns the parsed list, or null. */
async function refreshTags(origin) {
  try {
    const res = await fetch(apiUrl(origin, '/api/tags'), { credentials: 'include', redirect: 'manual' });
    if (outcome(statusOf(res)) === 'login') showLogin();
    if (!res.ok) return null;
    const body = await res.json();
    await ext.storage.local.set({ tags: body });
    return parseTagList(body);
  } catch {
    return null;
  }
}

async function post(origin, body) {
  try {
    const res = await fetch(apiUrl(origin, '/api/captures'), {
      method: 'POST',
      credentials: 'include',
      headers: { 'content-type': 'application/json' },
      body: JSON.stringify(body),
      redirect: 'manual',
    });
    const status = statusOf(res);
    const error = status === 400 || status === 403 || status === 413 || status === 415 ? await res.json().catch(() => null) : null;
    return { result: outcome(status, error?.error), error };
  } catch {
    return { result: outcome(null), error: null };
  }
}

async function save(origin, body) {
  await setPending({ ...(await getPending()), [body.id]: body });
  $('status').textContent = 'Saving...';
  const { result, error } = await post(origin, body);
  if (dropsPending(result)) await removePending(body.id); // a 400 does not get better by retrying
  $('status').textContent = saveStatus(result, error, location.origin);
  if (result === 'saved') {
    $('capture').hidden = true;
    setTimeout(() => window.close(), 800);
  } else if (result === 'login') {
    showLogin();
  }
}

/** Sends captures that an earlier popup could not send. Stops at the first login or network problem. */
async function sendPending(origin) {
  let stopped = null;
  const rejected = [];
  for (const body of Object.values(await getPending())) {
    const { result, error } = await post(origin, body);
    if (result === 'rejected') rejected.push(error?.message ?? 'unknown error');
    stopped = result;
    if (result === 'login') showLogin();
    if (result === 'login' || result === 'origin' || result === 'retry') break;
    await removePending(body.id);
  }
  const left = Object.keys(await getPending()).length;
  if (stopped === 'origin') {
    $('status').textContent = originStatus(location.origin);
    return;
  }
  const text = [rejectedStatus(rejected), left > 0 ? pendingStatus(left) : ''].filter(Boolean).join(' ');
  if (text) $('status').textContent = text;
}

function showLogin() {
  $('login').hidden = false;
}

async function getPending() {
  return (await ext.storage.local.get('pending')).pending ?? {};
}

function setPending(pending) {
  return ext.storage.local.set({ pending });
}

async function removePending(id) {
  const pending = await getPending();
  delete pending[id];
  await setPending(pending);
}

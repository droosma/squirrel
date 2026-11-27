// List page: local items first (not yet on the server), then GET /api/captures, newest first.
// Every value from the API or a share is set with textContent (D21).
import { isHttpUrl, resolveUrl, STATE, summaryOf } from './lib/capture.js';
import { deleteRecord, listAll } from './lib/db.js';
import { onSyncResult, renderAuthLink, showAuthProblem, startServiceWorker } from './lib/page.js';

const $ = (id) => document.getElementById(id);
const params = new URLSearchParams(location.search);
const filters = { status: params.get('status') ?? '', sourceType: params.get('sourceType') ?? '' };
let continuationToken = null;

const LOCAL_LABEL = {
  [STATE.pendingNote]: 'waiting for a note',
  [STATE.pendingSync]: 'waiting to sync',
  [STATE.rejected]: 'rejected',
};

startServiceWorker();
renderAuthLink($('auth-link'));
setUpFilters();
if (params.get('share') === 'lost') {
  $('banner').textContent = 'A share did not reach Squirrel. Share it again.';
  $('banner').hidden = false;
}
renderLocal();
loadServer();

onSyncResult(async (result) => {
  await renderLocal();
  if (result.auth) await showAuthProblem($('banner'));
  if (result.synced > 0) loadServer();
});

function setUpFilters() {
  const form = $('filters');
  for (const [name, value] of Object.entries(filters)) form.elements[name].value = value;
  form.addEventListener('change', () => form.requestSubmit());
  // Empty filters stay out of the URL.
  form.addEventListener('submit', (event) => {
    event.preventDefault();
    const query = new URLSearchParams();
    for (const name of Object.keys(filters)) {
      if (form.elements[name].value) query.set(name, form.elements[name].value);
    }
    location.search = query.toString();
  });
  $('more').addEventListener('click', () => loadServer(continuationToken));
}

async function renderLocal() {
  // Local items have no server status or source type, so they show only without filters.
  const noFilters = !filters.status && !filters.sourceType;
  const records = noFilters ? (await listAll()).filter((r) => r.state in LOCAL_LABEL) : [];
  records.sort((a, b) => b.capturedAt.localeCompare(a.capturedAt));
  $('local-list').replaceChildren(...records.map(localItem));
  $('local').hidden = records.length === 0;
}

function localItem(record) {
  const li = itemShell({
    title: record.title,
    url: resolveUrl(record),
    badges: [LOCAL_LABEL[record.state]],
    note: record.note,
    capturedAt: record.capturedAt,
  });
  if (record.state === STATE.rejected) {
    li.append(line('error', record.error?.message ?? 'The server rejected this capture.'));
    if (record.text) li.append(line('shared-text', record.text));
  }
  const actions = document.createElement('div');
  actions.className = 'actions';
  if (record.state === STATE.rejected) {
    const remove = document.createElement('button');
    remove.type = 'button';
    remove.className = 'secondary';
    remove.textContent = 'Remove';
    remove.addEventListener('click', async () => {
      await deleteRecord(record.id);
      renderLocal();
    });
    actions.append(remove);
  } else {
    const a = document.createElement('a');
    a.href = `/note.html?id=${encodeURIComponent(record.id)}`;
    a.textContent = record.state === STATE.pendingNote ? 'Add note' : 'Edit note';
    actions.append(a);
  }
  li.append(actions);
  return li;
}

async function loadServer(token = null) {
  const query = new URLSearchParams();
  for (const [name, value] of Object.entries(filters)) {
    if (value) query.set(name, value);
  }
  if (token) query.set('continuationToken', token);

  $('more').hidden = true;
  $('server-status').textContent = 'Loading...';
  let res;
  try {
    res = await fetch(`/api/captures?${query}`, { credentials: 'same-origin', redirect: 'manual' });
  } catch {
    $('server-status').textContent = 'Offline. Only items on this device are shown.';
    return;
  }
  if (res.status === 401 || res.status === 403 || res.type === 'opaqueredirect') {
    $('server-status').textContent = '';
    await showAuthProblem($('banner'));
    return;
  }
  if (!res.ok) {
    $('server-status').textContent = `Could not load the list (HTTP ${res.status}).`;
    return;
  }

  const body = await res.json();
  const items = Array.isArray(body.items) ? body.items : [];
  const nodes = items.map(serverItem);
  if (token) $('server-list').append(...nodes);
  else $('server-list').replaceChildren(...nodes);
  continuationToken = typeof body.continuationToken === 'string' ? body.continuationToken : null;
  $('more').hidden = continuationToken === null;
  $('server-status').textContent = $('server-list').children.length === 0 ? 'Nothing here yet.' : '';
}

function serverItem(item) {
  const li = itemShell({
    title: item.title,
    url: item.url,
    badges: [item.status, item.sourceType],
    note: item.note,
    capturedAt: item.capturedAt,
  });
  const summary = summaryOf(item);
  if (summary) li.append(line('summary', summary));
  return li;
}

function itemShell({ title, url, badges, note, capturedAt }) {
  const li = document.createElement('li');
  li.className = 'item';

  const heading = document.createElement('h3');
  heading.textContent = title || url || '(no title)';
  li.append(heading);

  if (url) {
    // Only http/https become links, so a javascript: URL from the data cannot run.
    if (isHttpUrl(url)) {
      const a = document.createElement('a');
      a.href = url;
      a.textContent = url;
      a.rel = 'noopener noreferrer';
      a.target = '_blank';
      a.className = 'url';
      li.append(a);
    } else {
      li.append(line('url', url));
    }
  }

  const meta = document.createElement('p');
  meta.className = 'meta';
  for (const badge of badges.filter(Boolean)) {
    const span = document.createElement('span');
    span.className = 'badge';
    span.textContent = String(badge);
    meta.append(span);
  }
  const when = Date.parse(capturedAt);
  if (!Number.isNaN(when)) {
    const time = document.createElement('time');
    time.dateTime = capturedAt;
    time.textContent = new Date(when).toLocaleString();
    meta.append(time);
  }
  li.append(meta);

  if (note) li.append(line('note', note));
  return li;
}

function line(className, value) {
  const p = document.createElement('p');
  p.className = className;
  p.textContent = String(value);
  return p;
}

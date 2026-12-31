// List page: local items first (not yet on the server), then GET /api/captures, newest first.
// Search, tag and archive filters; per item: edit note and tags, archive, delete (contract v2, D40).
// Edits need the network. Offline, the page says so and keeps the user's input (nothing is lost silently).
// An open edit form is kept as a draft (D44): after a reload (for example an app update) it opens again with the input.
// Every value from the API or a share is set with textContent (D21).
import { isHttpUrl, normalizeNote, resolveUrl, STATE, summaryOf } from './lib/capture.js';
import { deleteRecord, listAll, putRecord } from './lib/db.js';
import { showAccessRequest } from './lib/access-request.js';
import { createDraft, draftKeys } from './lib/draft.js';
import { foundViaOf, relatedOf } from './lib/found.js';
import { linksList } from './lib/things-view.js';
import { buildQuery, editBody, failureMessage, fetchCounts, FROM_STEPS, hasFilters, linkCountLabel, matchesFilters, parseFilters, queueItem, reprocessBody, statusHelp, stepLines } from './lib/list-api.js';
import { onSyncResult, renderAuthLink, requestSyncAfterClose, showAuthProblem as showAuth, startServiceWorker } from './lib/page.js';
import { focusTarget, SHOW_MS } from './lib/remove-item.js';
import { activeFilterCount, archiveOutcome, groupCount, isProblem, problemLine, rowHeading, showsRetry, STATUS_GROUPS, statusBox, suggestionPatch, toneFor } from './lib/row-rules.js';
import { cachedTags, refreshTagCache } from './lib/tag-cache.js';
import { openAddDialog } from './lib/add-dialog.js';
import { createTagEditor } from './lib/tag-editor.js';
import { linkHref, rowWords } from './lib/learnings.js';
import { connectLive } from './lib/live.js';
import { barFor, segmentsFor } from './lib/progress.js';
import { displayUrl } from './lib/row-rules.js';
import { cheer, closeRow, fadeOut, land, settle, shake, tuck } from './lib/motion.js';
import { helloPicture, mountScene } from './lib/scene.js';
import { squirrelArt, squirrelFor, VOICE } from './lib/squirrel.js';
import { getTopic, listTopics, topicsByItem } from './lib/topics.js';
import { forgetTagsToCheck, keepTagsToCheck, readTagsToCheck, suggestionsFor } from './lib/suggestions.js';
import { renderTagChips } from './lib/tag-filter.js';
import { unreadCount } from './queue.js';
import { dayHeading, entryOf, untilMidnight } from './lib/overview.js';
import { drawRow, drawState } from './lib/overview-row.js';
import { delayFor, isExpired, isFinal, isSettled, nextBatch, shouldPoll, stepsSignature } from './lib/watch.js';

const $ = (id) => document.getElementById(id);
const params = new URLSearchParams(location.search);
const filters = parseFilters(params);
const itemId = params.get('item'); // index.html?item=<id>: that one item only (the Ask view links here)
const EDIT_DRAFT = 'draft:edit:';
const CHECK_PAGES = 10;
let continuationToken = null;
let tagList = [];
let loadSeq = 0; // the latest loadServer call; an older answer is ignored
let listLoaded = false;
let itemLoaded = false; // item view: the one row is on the page
const editOpeners = new Map(); // item id -> opens its edit form (for drafts restored after a reload)
const queuedIds = new Set(); // added with "Queue this" on this page. Items carry no queue state (contract v10).

const LOCAL_LABEL = {
  [STATE.pendingNote]: 'waiting for a note',
  [STATE.pendingSync]: 'waiting to sync',
  [STATE.rejected]: 'rejected',
};

// Signed out: the welcome page replaces the filters and the server list. Signed in without access: the access request
// replaces them, on a host that has one. The outbox ("On this device") stays.
async function showAuthProblem(banner) {
  forgetTagsToCheck();
  const welcome = await showAuth(banner, $('welcome'));
  if (welcome && !$('welcome').querySelector('.pic')) $('welcome').prepend(helloPicture(document));
  const noAccess = !welcome && await showAccessRequest($('access-request'));
  if (noAccess) banner.hidden = true;
  $('filters').hidden = welcome || noAccess || itemId !== null;
  $('saved-section').hidden = welcome || noAccess;
}

startServiceWorker();
mountScene(document.querySelector('header'), $('server-list'));
renderAuthLink($('auth-link'));
setUpFilters();
filterPaneToggle();
if (itemId !== null) {
  $('filters').hidden = true;
  $('saved-heading').textContent = 'Item';
  $('saved-heading').classList.remove('visually-hidden');
  const all = document.createElement('a');
  all.href = '/index.html';
  all.textContent = 'All items';
  $('saved-heading').after(all);
} else {
  document.body.classList.add('overview');
  new MutationObserver(drawDays).observe($('server-list'), { childList: true });
  setUpDays();
  setUpTagsToCheck();
}
if (params.get('share') === 'lost') {
  $('banner').textContent = 'A share did not reach Squirrel. Share it again.';
  $('banner').hidden = false;
}
$('add-link').addEventListener('click', () => openAddDialog({ opener: $('add-link'), tagList, onSaved: renderLocal }));
renderLocal();
loadServer();
refreshCount();
loadTags();
loadTopics();

onSyncResult(async (result) => {
  await renderLocal();
  if (result.auth) await showAuthProblem($('banner'));
  if (result.synced > 0) {
    loadServer(null, true);
    refreshCount();
    loadTags();
  }
});

// Topics (D64): links in the filter pane, and a topic chip on each item. No new storage: both come from GET /api/topics.
// shortcut: one detail request per topic to learn each topic's items, fine at one owner's scale, upgrade with topic ids on the list items.
let topicsOfItem = new Map();
async function loadTopics() {
  const body = await listTopics();
  if (!body || body.topics.length === 0) return;
  $('topic-filter').hidden = false;
  $('topic-filter-options').replaceChildren(...body.topics.map((t) => topicLink(t, 'chip suggestion')));
  if (itemId === null) return;
  topicsOfItem = topicsByItem(await Promise.all(body.topics.map((t) => getTopic(t.id))));
  for (const li of $('server-list').children) addTopicChips(li);
}

function topicLink(topic, className) {
  const a = document.createElement('a');
  a.className = className;
  a.href = `/topics.html?id=${encodeURIComponent(topic.id)}`;
  a.textContent = topic.name;
  return a;
}

function addTopicChips(li) {
  li.querySelector(':scope > .item-topics')?.remove();
  const topics = topicsOfItem.get(li.dataset.id);
  if (!topics) return;
  const row = document.createElement('div');
  row.className = 'chips item-topics';
  row.setAttribute('aria-label', 'Topics');
  row.append(...topics.map((t) => topicLink(t, 'chip topic')));
  (li.querySelector(':scope > .item-tags') ?? li.querySelector(':scope > h3')).after(row);
}

async function loadTags() {
  tagList = await cachedTags();
  showTags();
  const fresh = await refreshTagCache();
  if (fresh) {
    tagList = fresh;
    showTags();
  }
}

// An edit form or the Add dialog can open before the tag list is there: give it the list too.
function showTags() {
  renderTagFilter();
  for (const form of document.querySelectorAll('.edit-form, .add-dialog')) form.setTagList(tagList);
}

function setUpFilters() {
  const form = $('filters');
  form.elements.q.value = filters.q;
  form.elements.archived.value = filters.archived;
  const boxes = new Set(filters.status.map(statusBox));
  for (const box of form.elements.status) box.checked = boxes.has(box.value);
  for (const box of form.elements.sourceType) box.checked = filters.sourceType.includes(box.value);
  form.elements.untagged.checked = filters.untagged;
  const count = activeFilterCount(filters);
  $('filter-label').textContent = count ? `Filters (${count})` : 'Filters';
  $('filter-panel').open = filters.tags.length > 0; // chosen tag chips show only in the panel; the other filters show in the count
  form.addEventListener('change', (event) => {
    if (event.target.name !== 'q') form.requestSubmit(); // the search box submits on Enter or the button
  });
  form.addEventListener('submit', (event) => {
    event.preventDefault();
    const untagged = form.elements.untagged.checked;
    navigate({
      status: checked(form.elements.status).flatMap((v) => STATUS_GROUPS[v] ?? [v]),
      sourceType: checked(form.elements.sourceType),
      q: form.elements.q.value,
      archived: form.elements.archived.value,
      untagged,
      tags: untagged ? [] : filters.tags, // the server rejects untagged together with tag
    });
  });
  $('more').addEventListener('click', () => loadServer(continuationToken));
}

// From 900 px the filter panel is a left pane (app.css). The panel stays open there; the button collapses it to a rail.
function filterPaneToggle() {
  const button = $('filter-pane-toggle');
  const wide = matchMedia('(min-width: 900px)');
  const show = (collapsed) => {
    document.body.classList.toggle('filters-collapsed', collapsed);
    button.setAttribute('aria-expanded', String(!collapsed));
    button.setAttribute('aria-label', collapsed ? 'Show filters' : 'Hide filters');
  };
  const keepOpen = () => { if (wide.matches) $('filter-panel').open = true; };
  show(localStorage.getItem('squirrel.filterPane') === 'collapsed');
  keepOpen();
  wide.addEventListener('change', keepOpen);
  button.addEventListener('click', () => {
    const collapsed = !document.body.classList.contains('filters-collapsed');
    show(collapsed);
    localStorage.setItem('squirrel.filterPane', collapsed ? 'collapsed' : 'open');
  });
}

const checked = (boxes) => [...boxes].filter((b) => b.checked).map((b) => b.value);

/** The page URL holds the filters. Empty and default filters stay out of it. */
function navigate(next) {
  location.search = buildQuery(next).toString();
}

function filterByTag(tag) {
  if (!filters.tags.includes(tag)) navigate({ ...filters, untagged: false, tags: [...filters.tags, tag] });
}

// Chosen tag filters combine with AND.
function renderTagFilter() {
  renderTagChips({
    chosenEl: $('tag-filter-chosen'),
    optionsEl: $('tag-filter-options'),
    chosen: filters.tags,
    tagList: filters.untagged ? [] : tagList,
    onPick: filterByTag,
    onRemove: (tag) => navigate({ ...filters, tags: filters.tags.filter((t) => t !== tag) }),
  });
}

async function renderLocal() {
  // Local items have no server status, source type or archived state, so they show only without filters.
  const records = hasFilters(filters) || itemId !== null ? [] : (await listAll()).filter((r) => r.state in LOCAL_LABEL);
  records.sort((a, b) => b.capturedAt.localeCompare(a.capturedAt));
  // A sync result renders again at any time. A row that asks "Remove this share?" stays, so the question does not vanish.
  const asking = new Map([...$('local-list').children].filter((li) => li.querySelector('.confirm')).map((li) => [li.dataset.id, li]));
  const focused = document.activeElement;
  $('local-list').replaceChildren(...records.map((r) => asking.get(r.id) ?? localItem(r)));
  if (focused?.isConnected) focused.focus(); // moving a kept row takes the focus away
  $('local').hidden = records.length === 0;
}

const unseen = (record) => record.state === STATE.pendingNote && !record.seen;

function localItem(record) {
  const li = itemShell({
    title: record.title,
    url: resolveUrl(record),
    status: unseen(record) ? 'unseen share' : LOCAL_LABEL[record.state],
    note: record.note,
    tags: record.tags,
    capturedAt: record.capturedAt,
  });
  li.dataset.id = record.id;
  if (record.state === STATE.rejected) {
    li.append(line('error', record.error?.message ?? 'The server rejected this capture.'));
    if (record.text) li.append(line('shared-text', record.text));
  }
  const actions = document.createElement('div');
  actions.className = 'actions';
  if (record.state === STATE.rejected) {
    // The rejected record is the only copy, so Remove asks first and offers Copy link so the URL is not lost.
    const remove = button('Remove', 'secondary', () => {
      const cancel = button('Cancel', 'secondary', () => { actions.replaceChildren(remove); remove.focus(); });
      actions.replaceChildren(
        line('confirm', 'Remove this share? This is the only copy.', 'span'),
        button('Copy link', 'secondary', (e) => {
          navigator.clipboard?.writeText(resolveUrl(record) || record.text || '').catch(() => {});
          e.target.textContent = 'Copied';
        }),
        button('Yes, remove', 'danger', async () => {
          await deleteRecord(record.id);
          renderLocal();
        }),
        cancel,
      );
      cancel.focus();
    });
    actions.append(remove);
  } else {
    const a = document.createElement('a');
    a.href = `/note.html?id=${encodeURIComponent(record.id)}`;
    a.textContent = record.state === STATE.pendingNote ? 'Add tags or a note' : 'Edit tags or note';
    actions.append(a);
    if (unseen(record)) {
      // S1: a share nobody opened never syncs by itself. The owner decides.
      li.append(line('error', 'Shared to Squirrel but never opened. Save it or discard it.'));
      actions.append(
        button('Save', 'primary', async () => {
          await putRecord({ ...record, seen: true, state: STATE.pendingSync, updatedAt: new Date().toISOString() });
          await requestSyncAfterClose();
          renderLocal();
        }),
        button('Discard', 'danger', async () => {
          await deleteRecord(record.id);
          renderLocal();
        }),
      );
    }
  }
  li.append(actions);
  return li;
}

// A failed or superseded load leaves the old rows and token: show "More" again when more pages exist.
const showMore = () => { $('more').hidden = continuationToken === null; };

// merge: a sync added items. Put the new ones at the top; keep rows, "More" pages and open edit forms.
async function loadServer(token = null, merge = false) {
  if (itemId !== null) return merge && itemLoaded ? undefined : loadItem(); // once loaded, the one row updates itself (watch)
  merge &&= listLoaded; // nothing to merge into before the first full load has finished
  const query = buildQuery(filters, token);
  query.set('view', 'overview');
  const seq = ++loadSeq;
  if (!merge) {
    $('more').hidden = true;
    $('server-status').textContent = 'Loading...';
  }
  let res;
  try {
    res = await fetch(`/api/captures?${query}`, { credentials: 'same-origin', redirect: 'manual' });
  } catch {
    if (seq !== loadSeq) return;
    $('server-status').textContent = 'Offline. Only items on this device are shown.';
    showMore();
    return;
  }
  if (seq !== loadSeq) return; // a newer load is under way: ignore this older answer
  if (res.status === 401 || res.status === 403 || res.type === 'opaqueredirect') {
    $('server-status').textContent = '';
    await showAuthProblem($('banner'));
    return;
  }
  if (!res.ok) {
    $('server-status').textContent = `Could not load the list (HTTP ${res.status}).`;
    showMore();
    return;
  }

  const body = await res.json().catch(() => ({}));
  if (seq !== loadSeq) return;
  const items = Array.isArray(body.items) ? body.items : [];
  const list = $('server-list');
  if (merge) {
    mergeRows(items);
    showMore(); // an older load that this merge superseded may have hidden the button
  } else {
    const nodes = items.map(serverItem);
    if (token) list.append(...nodes);
    else list.replaceChildren(...nodes);
    continuationToken = typeof body.continuationToken === 'string' ? body.continuationToken : null;
    $('more').hidden = continuationToken === null;
    listLoaded = true;
  }
  const status = $('server-status');
  status.textContent = '';
  if ($('server-list').children.length === 0) {
    if (hasFilters(filters)) {
      const clear = document.createElement('a');
      clear.href = '/index.html';
      clear.textContent = 'Clear filters';
      status.append('No items match. ', clear);
    } else {
      status.textContent = 'Nothing here yet.';
    }
  }
  await restoreEditDrafts();
}

// New entries take their place by time; a row that is there gets the new words.
function mergeRows(items) {
  const list = $('server-list');
  const added = [];
  for (const item of items) {
    const known = [...list.children].find((row) => row.dataset.id === item.id);
    if (known) {
      if (!known.querySelector(':scope > .row-card')) continue;
      const entry = entryOf(item, known.entry);
      updateRow(known, watched.has(item.id) ? { ...entry, state: 'working', status: known.entry.status } : entry);
      if (entry.state === 'working' && !watched.has(item.id)) watchItem(known, entry, { status: entry.status, signature: '[]' });
      continue;
    }
    const li = serverItem(item);
    const before = [...list.children].find((row) => row.dataset.sort < li.dataset.sort);
    if (!before && continuationToken !== null) continue; // older than the loaded rows: it belongs to a later page
    list.insertBefore(announce(li, item), before ?? null);
    added.push(li);
  }
  added.forEach(land); // as a row of the live socket (lib/motion.js)
  if (added.length) $('server-status').textContent = '';
  return added.length;
}

function drawDays() {
  let last = null;
  for (const li of $('server-list').children) {
    li.querySelector(':scope > .day-head')?.remove();
    const heading = li.querySelector(':scope > .row-card') && dayHeading(li.entry.capturedAt);
    if (!heading) continue;
    if (heading !== last) li.prepend(line('day-head', heading, 'h2'));
    last = heading;
  }
}

function setUpDays() {
  const atMidnight = () => setTimeout(() => { drawDays(); atMidnight(); }, untilMidnight() + 1000);
  atMidnight();
  document.addEventListener('visibilitychange', () => { if (!document.hidden) drawDays(); });
}

// The rows show no suggested tags, so the filters say how many links have some, and where. Read when the filters first show.
function setUpTagsToCheck() {
  let read = false;
  const draw = ({ links, more }) => {
    $('tags-to-check').hidden = links.length === 0;
    $('tags-to-check-count').textContent = `${links.length}${more ? '+' : ''}`;
    $('tags-to-check-list').replaceChildren(...links.map(({ id, name }) => {
      const li = document.createElement('li');
      li.append(itemLink(linkHref(id), name));
      return li;
    }));
  };
  const show = async () => {
    const rail = document.body.classList.contains('filters-collapsed') && matchMedia('(min-width: 900px)').matches;
    if (read || rail || !$('filter-panel').open) return;
    read = true;
    const cached = readTagsToCheck();
    if (cached) return draw(cached);
    const links = [];
    let token = null;
    try {
      for (let page = 0; page < CHECK_PAGES; page++) {
        const query = new URLSearchParams({ pageSize: '100' });
        if (token) query.set('continuationToken', token);
        const res = await fetch(`/api/captures?${query}`, { credentials: 'same-origin', redirect: 'manual' });
        if (!res.ok) throw new Error(`HTTP ${res.status}`);
        const body = await res.json();
        links.push(...body.items.filter((item) => suggestionsFor(item).length).map((item) => ({ id: item.id, name: item.displayTitle || item.title || displayUrl(item.url) })));
        token = body.continuationToken;
        if (!token) break;
      }
    } catch {
      read = false;
      return;
    }
    const found = { links, more: Boolean(token) };
    keepTagsToCheck(found);
    draw(found);
  };
  $('filter-panel').addEventListener('toggle', show);
  $('filter-pane-toggle').addEventListener('click', show);
  show();
}

async function loadItem() {
  const status = $('server-status');
  const seq = ++loadSeq;
  status.textContent = 'Loading...';
  let res;
  try {
    res = await fetch(`/api/captures/${encodeURIComponent(itemId)}`, { credentials: 'same-origin', redirect: 'manual' });
  } catch {
    if (seq === loadSeq) status.textContent = 'Offline. The item cannot be loaded.';
    return;
  }
  if (seq !== loadSeq) return;
  if (res.status === 401 || res.status === 403 || res.type === 'opaqueredirect') {
    status.textContent = '';
    await showAuthProblem($('banner'));
    return;
  }
  const item = res.ok ? await res.json().catch(() => null) : null;
  if (seq !== loadSeq) return;
  if (!item) {
    status.textContent = res.status === 404 ? 'This item does not exist anymore.' : `Could not load the item (HTTP ${res.status}).`;
    return;
  }
  status.textContent = '';
  $('server-list').replaceChildren(serverItem(item));
  itemLoaded = true;
  if (params.has('menu')) openMenu($('server-list').querySelector('.row-menu'));
  await restoreEditDrafts();
}

// The "More" of the page of a link (link.js) ends here, with the menu of the item open.
function openMenu(menu) {
  menu.open = true;
  menu.querySelector('summary').focus();
}

// The unread count of the "Queue" navigation entry. Empty when it cannot be read.
async function refreshQueueCount() {
  $('queue-count').textContent = await unreadCount();
}

// The server total for the current filters. On an error the number stays hidden.
async function refreshCount() {
  refreshQueueCount();
  if (itemId !== null) return;
  const counts = await fetchCounts(filters);
  $('link-count').textContent = counts ? linkCountLabel(counts.total) : '';
  if (!counts) return;
  for (const el of document.querySelectorAll('[data-count]')) {
    const [facet, value] = el.dataset.count.split(':');
    el.textContent = groupCount(counts[facet], value);
  }
}

async function restoreEditDrafts() {
  for (const key of await draftKeys(EDIT_DRAFT)) {
    const open = editOpeners.get(key.slice(EDIT_DRAFT.length));
    const draft = open ? await createDraft(key).load() : null;
    if (draft) open(draft);
  }
}

const serverItem = (item) => (itemId === null ? rowItem(entryOf(item)) : cardItem(item));

const isRow = (li) => li.classList.contains('row');

function rowItem(entry) {
  const li = document.createElement('li');
  li.className = 'item row';
  li.dataset.id = entry.id;
  li.dataset.sort = `${entry.capturedAt}|${entry.id}`;
  li.entry = { archived: filters.archived === 'all' ? undefined : filters.archived === 'true', ...entry };
  const card = document.createElement('div');
  card.className = 'row-card';
  li.append(card);
  const { menu, box } = itemActions({ id: entry.id, url: entry.url }, li, { title: entry.title || displayUrl(entry.url), archived: li.entry.archived, full: fullItemOf(entry.id) });
  card.append(menu, box);
  drawRow(card, li.entry, { showVia: hasFilters(filters) });
  if (entry.state === 'working') watchItem(li, entry, { status: entry.status, signature: '[]' });
  return li;
}

function updateRow(li, entry) {
  li.entry = entry;
  drawRow(li.querySelector(':scope > .row-card'), entry, { showVia: hasFilters(filters) });
  li.querySelector('.row-menu summary').setAttribute('aria-label', `Actions for ${li.querySelector('h3').textContent}`);
}

// A row holds no note, tags or archived time: the menu reads the item, once, when it needs them.
function fullItemOf(id) {
  let item = null;
  return async (message) => {
    item ??= (await callApi('GET', id, null, message, { busy: 'Loading...', failed: 'Not loaded' }))?.body ?? null;
    return item;
  };
}

function cardItem(item) {
  const li = itemShell({
    title: item.displayTitle || item.title,
    url: item.url,
    status: item.status,
    source: item.sourceType,
    archived: Boolean(item.archivedAt),
    note: item.note,
    tags: item.tags,
    onTag: filterByTag,
    capturedAt: item.capturedAt,
  });
  li.dataset.id = item.id;
  li.dataset.sort = `${item.capturedAt}|${item.id}`;
  addTopicChips(li);
  const summary = summaryOf(item);
  if (summary) li.append(line('summary', summary));
  tagsAfterSummary(li);
  li.append(Object.assign(itemLink(linkHref(item.id), rowWords(item)), { className: 'learn-line' }));
  const { menu, box } = itemActions(item, li, { title: li.querySelector(':scope > h3').textContent, archived: Boolean(item.archivedAt) });
  li.querySelector('.meta').append(menu);
  li.append(box);
  showFound(li, item);
  if (isProblem(item.status)) setRowArt(li, 'stuck', item, { still: true });
  showSuggestions(li, item);
  if (!isFinal(item.status)) watchItem(li, item);
  return li;
}

// Watch (issue #84): an item that is not final is polled with GET /api/captures/{id}. Only its own row changes.
const watched = new Map(); // item id -> { li, baseline }
let watchTimer = null;
let watchTick = 0;
let watchStart = 0;
let watchCursor = 0;
let live = null; // the /api/live socket (lib/live.js), open while the list is visible
let liveOpen = false; // while it is open, the poll watch only checks at the slowest delay

function onProgress({ id, status, progress }) {
  const w = watched.get(id);
  if (w?.li.isConnected) showBar(w.li, { status, progress });
}

// Contract: created. The socket is open while the page is visible (lib/live.js closes it when hidden).
// A reconnect reads the first page again: messages may have been missed meanwhile. Rows already in the list are skipped.
let liveWasOpen = false;
function onLiveState(open) {
  if (open === liveOpen) return;
  liveOpen = open;
  scheduleWatch();
  if (open && liveWasOpen && (listLoaded || itemId !== null)) { loadServer(null, true); refreshCount(); }
  liveWasOpen ||= open;
}

const NOT_MATCHING = 'New item not matching filters';

function announce(li, item) {
  $('announce').textContent = `New item: ${item.displayTitle || item.title || item.url}`;
  return li;
}

async function onCreated({ id }) {
  const list = $('server-list');
  if (!listLoaded || [...list.children].some((li) => li.dataset.id === id)) return;
  let res;
  try {
    res = await fetch(`/api/captures/${encodeURIComponent(id)}`, { credentials: 'same-origin', redirect: 'manual' });
  } catch {
    return;
  }
  const item = res.ok ? await res.json().catch(() => null) : null;
  // Check again: a reload may have added the row while the item was read.
  if (!item || [...list.children].some((li) => li.dataset.id === id)) return;
  if (!matchesFilters(item, filters)) { // owner decision (#345): tell, do not insert, do not touch the filters
    const status = $('server-status');
    status.textContent = NOT_MATCHING;
    setTimeout(() => { if (status.textContent === NOT_MATCHING) status.textContent = ''; }, SHOW_MS);
    return;
  }
  // The overview decides where it goes: a find of a post is no row of its own.
  await mergeCreated(item);
  refreshCount();
}

live = connectLive({ onProgress, onSettled, onCreated, onState: onLiveState });

function onSettled({ id }) {
  const w = watched.get(id);
  if (w) pollOne(id, w);
}

function watchItem(li, item, baseline = { status: item.status, signature: stepsSignature(item) }) {
  watched.set(item.id, { li, baseline });
  showBar(li, item);
  watchTick = 0;
  watchStart = Date.now();
  scheduleWatch();
}

function scheduleWatch() {
  clearTimeout(watchTimer);
  watchTimer = null;
  if (watched.size > 0 && !document.hidden) watchTimer = setTimeout(pollWatched, delayFor(liveOpen ? Infinity : watchTick));
}

document.addEventListener('visibilitychange', () => {
  clearTimeout(watchTimer);
  watchTimer = null;
  if (!document.hidden && watched.size > 0) pollWatched();
});

async function pollWatched() {
  watchTimer = null;
  for (const [id, w] of watched) if (!w.li.isConnected) watched.delete(id);
  if (watched.size === 0) return;
  if (isExpired(Date.now() - watchStart)) {
    for (const { li } of watched.values()) {
      showBar(li, null);
      setLive(li, 'Still processing. Reload later.');
    }
    watched.clear();
    return;
  }
  if (!shouldPoll({ hidden: document.hidden, elapsedMs: Date.now() - watchStart })) return;
  const next = nextBatch([...watched.keys()], watchCursor);
  watchCursor = next.cursor;
  const results = await Promise.all(next.batch.map((id) => pollOne(id, watched.get(id))));
  if (results.includes('auth')) {
    for (const { li } of watched.values()) showBar(li, null);
    watched.clear();
    await showAuthProblem($('banner'));
    return;
  }
  watchTick++;
  scheduleWatch();
}

async function pollOne(id, { li, baseline }) {
  let res;
  try {
    res = await fetch(`/api/captures/${encodeURIComponent(id)}`, { credentials: 'same-origin', redirect: 'manual' });
  } catch {
    return 'retry'; // offline: try again on the next tick
  }
  if (res.status === 401 || res.status === 403 || res.type === 'opaqueredirect') return 'auth';
  if (res.status === 404) {
    watched.delete(id);
    showBar(li, null); // the item is gone: no bar
    return 'ok';
  }
  const item = res.ok ? await res.json().catch(() => null) : null;
  if (!item || !li.isConnected) return 'retry';
  applyItem(li, item);
  if (isSettled(item, baseline)) {
    if (!watched.delete(id)) return 'ok'; // the socket and the poll read it together: it moves once
    showBar(li, null);
    if (isRow(li)) refreshRow(li); // the finds and the minutes come from the overview
    if (item.status === 'summarised' || item.status === 'processed') {
      if (!isRow(li)) showStashed(li);
      settle(li);
      cheer(document.querySelector('.scene .mate'));
    } else if (isProblem(item.status)) {
      shake(li);
    }
  } else {
    showBar(li, item);
  }
  return 'ok';
}

// The pages of the overview, for as long as the caller asks. It leaves loadSeq alone, so a "More" that runs is not dropped.
async function* overviewPages() {
  let token = null;
  do {
    const query = buildQuery(filters, token);
    query.set('view', 'overview');
    let body;
    try {
      const res = await fetch(`/api/captures?${query}`, { credentials: 'same-origin', redirect: 'manual' });
      if (!res.ok) return;
      body = await res.json();
    } catch {
      return;
    }
    yield body.items;
    token = body.continuationToken;
  } while (token);
}

const sortKey = (item) => `${item.capturedAt}|${item.id}`;

// Merges the pages up to the place of a new item, but not past the loaded rows when more pages exist.
async function mergeCreated(created) {
  for await (const items of overviewPages()) {
    mergeRows(items);
    const oldest = continuationToken === null ? '' : $('server-list').lastElementChild?.dataset.sort ?? '';
    const end = sortKey(created) > oldest ? sortKey(created) : oldest;
    if (items.some((item) => sortKey(item) <= end)) return;
  }
}

// Reads the overview up to the page that holds this row.
async function refreshRow(li) {
  for await (const items of overviewPages()) {
    const entry = items.find((item) => item.id === li.dataset.id);
    if (entry) {
      if (li.isConnected) updateRow(li, entry);
      return;
    }
    if (!li.isConnected || items.some((item) => sortKey(item) < li.dataset.sort)) return;
  }
}

// Shows a message in the row message, unless the row shows something else (for example a save error).
function setLive(li, text) {
  const message = li.querySelector('p.status');
  if (message && (message.textContent === '' || message.textContent === 'Still processing. Reload later.')) message.textContent = text;
}

const STASH_MS = 4000;

// The summary comes before the tags.
function tagsAfterSummary(li) {
  const tags = li.querySelector(':scope > .item-tags');
  if (tags) li.querySelector(':scope > p.summary')?.after(tags);
}
const QUEUED_VOICE = 'Queued… got it.';
const tail = (li) => li.querySelector(':scope > .row-tail'); // the insert point: everything above it is the card body

const ROW_ART_WIDTH = 158;

// The art box: the squirrel on the left, one column on its right. A problem row adds the help text and Retry to the column.
function artBox(state, item, li, still) {
  const box = line('run-art', '', 'div');
  box.dataset.state = state;
  const col = line('run-col', '', 'div');
  col.append(line('voice', VOICE[state]));
  if (state === 'stuck') col.append(...reasonLines(item), ...(showsRetry(item.status) ? [retryButton(item, li, li.querySelector('p.status'))] : []));
  box.append(squirrelArt(document, state, ROW_ART_WIDTH, { still }), col);
  return box;
}

// Why a problem row stopped: the `step: message` line (contract v5), then the status help when it adds something.
function reasonLines(item) {
  const text = problemLine(item);
  return [text && line('problem-line status-help', text), statusHelp(item.status) && line('status-help', statusHelp(item.status))].filter(Boolean);
}

function retryButton(item, li, message) {
  const b = button('Retry', 'secondary', async () => {
    b.disabled = true;
    if (!(await startReprocess(item, li, message, 'fetch'))) b.disabled = false;
  });
  return b;
}

// POST /reprocess, then note what the item is now (status and steps) and start the watch. False when the request failed.
async function startReprocess(item, li, message, from) {
  const result = await callApi('POST', item.id, reprocessBody(from), message, { busy: 'Queueing...', failed: 'Not queued' });
  if (!result) return false;
  // The status stays as it is until the worker starts, so note what it is now (status and steps) to see the change.
  const now = await callApi('GET', item.id, null, message, { busy: 'Queueing...', failed: 'Not loaded' });
  const current = now?.body ?? item;
  watchItem(li, current, { status: current.status, signature: stepsSignature(current) });
  return true;
}

// The art that sits on the row itself, outside the run box: Stuck for a problem row, Stashed for a row that just settled.
// still: a row that already had the problem when it was drawn does not move, so its animation is not downloaded.
function setRowArt(li, state, item, { still = false } = {}) {
  const old = li.querySelector(':scope > .run-art');
  if (old?.dataset.state === state) {
    if (item) {
      old.querySelectorAll('.status-help').forEach((e) => e.remove());
      old.querySelector('.run-col > .voice').after(...reasonLines(item));
    }
    return;
  }
  old?.remove();
  if (state) tail(li).before(artBox(state, item, li, still));
}

function showStashed(li) {
  setRowArt(li, 'stashed');
  setTimeout(async () => {
    const row = li.querySelector(':scope > .run-art[data-state="stashed"]');
    if (!row) return;
    await closeRow(li, row);
    row.remove();
  }, STASH_MS);
}

// The bar of a running row (lib/progress.js). A null item removes it. A not final item without a bar rule shows as queued.
function showBar(li, item) {
  if (isRow(li)) {
    if (li.reprocessButton) li.reprocessButton.disabled = Boolean(item);
    const card = li.querySelector(':scope > .row-card');
    if (card) drawState(card, item ? 'working' : li.entry.state, item ? item.status : li.entry.status);
    return;
  }
  const bar = item && (barFor(item) ?? barFor({ status: 'captured' }));
  if (li.reprocessButton) li.reprocessButton.disabled = Boolean(bar); // no double queue while a job is pending
  let box = li.querySelector(':scope > .run-progress');
  if (!bar) return box?.remove();
  if (!box) {
    box = line('run-progress', '', 'div');
    box.append(line('run-col', '', 'div'));
    box.lastChild.append(line('step-label', '', 'span'), line('step-bar', '', 'div'), line('voice', '', 'p'));
    tail(li).before(box);
  }
  li.querySelector(':scope > .run-art')?.remove();
  const state = [null, 'stuck'].includes(squirrelFor(item.status)) ? 'holding' : squirrelFor(item.status); // a queued retry of a problem row is not stuck
  if (box.dataset.state !== state) {
    box.dataset.state = state;
    box.querySelector('.squirrel')?.remove();
    box.prepend(squirrelArt(document, state, ROW_ART_WIDTH));
  }
  const queued = item.status === 'captured';
  box.querySelector('.voice').textContent = queued ? QUEUED_VOICE : VOICE[state];
  const steps = box.querySelector('.step-bar');
  const { count, done, now } = segmentsFor(bar);
  steps.className = bar.value === null ? 'step-bar waiting' : 'step-bar';
  steps.setAttribute('role', 'progressbar');
  steps.setAttribute('aria-label', bar.label);
  steps.setAttribute('aria-valuemin', '0');
  if (bar.max !== null) steps.setAttribute('aria-valuemax', bar.max);
  else steps.removeAttribute('aria-valuemax');
  if (bar.value !== null) steps.setAttribute('aria-valuenow', bar.value);
  else steps.removeAttribute('aria-valuenow');
  // The segments stay in place, so a new class moves the fill (app.css).
  while (steps.children.length > count) steps.lastChild.remove();
  while (steps.children.length < count) steps.append(line('seg', '', 'span'));
  [...steps.children].forEach((seg, i) => { seg.className = i < done ? 'seg done' : i === now ? 'seg now' : 'seg'; });
  const label = box.querySelector('.step-label');
  label.textContent = bar.label;
  label.hidden = queued; // the design shows the voice line only
}

// Updates status, help, summary, tags and open step details of one row in place. The edit form and focus stay.
function applyItem(li, item) {
  if (isRow(li)) {
    if (li.querySelector(':scope > .row-card')) updateRow(li, entryOf(item, li.entry));
    showSteps(li, item);
    return;
  }
  const shown = li.querySelector('.meta > .gem');
  if (shown && shown.textContent !== item.status) shown.replaceWith(turningGem(item.status));
  const heading = li.querySelector(':scope > h3');
  if (heading) syncHeading(li, { title: item.displayTitle || item.title, url: item.url });
  li.querySelector('.row-menu summary')?.setAttribute('aria-label', `Actions for ${heading.textContent}`);
  const text = summaryOf(item);
  const old = li.querySelector(':scope > p.summary');
  if (!text) old?.remove();
  else if (old) old.textContent = text;
  else li.querySelector(BELOW_SUMMARY).before(line('summary', text));
  li.querySelector(':scope > .learn-line').textContent = rowWords(item);
  showFound(li, item);
  const fresh = itemShell({ title: '', tags: item.tags, onTag: filterByTag }).querySelector('.item-tags');
  const tags = li.querySelector('.item-tags');
  if (tags && fresh) tags.replaceWith(fresh);
  else if (tags) tags.remove();
  else if (fresh) (li.querySelector(':scope > .url') ?? heading).after(fresh);
  tagsAfterSummary(li);
  showSuggestions(li, item);
  if (isProblem(item.status)) setRowArt(li, 'stuck', item);
  showSteps(li, item);
}

function showSteps(li, item) {
  const panel = li.querySelector('.step-details');
  if (panel && !panel.hidden) panel.replaceChildren(...stepLines(item.steps).map((text) => line('', text, 'li')));
}

// What follows the text of a row: the parts of showFound, its run box, its suggestions or its tail. The first match is the insert point.
const BELOW_SUMMARY = ':scope > :is(.learn-line, .links, .related, .run-art, .run-progress, .item-suggestions, .row-tail)';

// Contract v17: the "found via" badge, then the links and (on the page of one item) Related.
// A part that did not change stays, so a poll does not take the focus away.
function showFound(li, item) {
  li.related = item.related; // a PATCH response has no `related` (see patchedItem)
  showFoundVia(li, item);
  const parts = [
    ['links', linksList(item)],
    ['related', itemId === null ? null : relatedSection(item)],
  ];
  let previous = null;
  for (const [name, fresh] of parts) {
    let node = li.querySelector(`:scope > .${name}`);
    if (!fresh) {
      node?.remove();
      continue;
    }
    if (node?.dataset.key !== fresh.dataset.key) {
      if (node) node.replaceWith(fresh);
      else if (previous) previous.after(fresh);
      else li.insertBefore(fresh, li.querySelector(BELOW_SUMMARY)); // the row of serverItem has a tail already
      node = fresh;
    }
    previous = node;
  }
}

function showFoundVia(li, item) {
  const source = foundViaOf(item);
  const old = li.querySelector('.meta > .found-via');
  if (!source) return old?.remove();
  if (old?.getAttribute('href') === source.href && old.textContent === source.label) return;
  const a = itemLink(source.href, source.label);
  a.className = 'badge found-via';
  if (old) old.replaceWith(a);
  else li.querySelector('.meta').insertBefore(a, li.querySelector('.row-menu')); // after the plain words: the gem stays first
}

function itemLink(href, text) {
  const a = document.createElement('a');
  a.href = href;
  a.textContent = text;
  return a;
}

function section(className, heading, rows, data) {
  const box = line(className, '', 'div');
  box.dataset.key = JSON.stringify(data);
  const list = document.createElement('ul');
  list.setAttribute('aria-label', heading);
  list.append(...rows);
  box.append(line('section-head', heading), list);
  return box;
}

function relatedSection(item) {
  const related = relatedOf(item);
  if (related.length === 0) return null;
  const rows = related.map((r) => {
    const row = document.createElement('li');
    row.append(line('badge', r.sourceType, 'span'), ' ', itemLink(r.href, r.label));
    return row;
  });
  return section('related', 'Related', rows, related);
}

// The row after a PATCH: the response has no `related`, so the row keeps what it had.
const patchedItem = (li, body) => (isRow(li) ? rowItem(entryOf(body, li.entry)) : cardItem({ related: li.related, ...body }));

// Suggested tags (D39) as tap-to-add chips, the same look as the editor's suggestions. A tap sends the PATCH; nothing else applies a tag.
function showSuggestions(li, item) {
  li.querySelector(':scope > .item-suggestions')?.remove();
  const suggestions = suggestionsFor(item);
  if (suggestions.length === 0) return;
  const row = document.createElement('div');
  row.className = 'chips item-suggestions';
  row.setAttribute('aria-label', 'Suggested tags');
  row.append(...suggestions.map(({ tag, kind }) => {
    const b = chip(kind === 'new' ? `+ ${tag} (new)` : `+ ${tag}`, `Add ${kind} tag ${tag}`, `chip suggestion ${kind}`, async () => {
      b.disabled = true;
      const message = li.querySelector('p.status') ?? line('status', '');
      const result = await callApi('PATCH', item.id, suggestionPatch(item, tag), message);
      if (!result) {
        b.disabled = false;
        return;
      }
      const fresh = patchedItem(li, result.body); // one source of truth: the edit form reads the new item, as after an edit save
      li.replaceWith(fresh);
      offerUndo(fresh, item, tag);
    });
    return b;
  }));
  tail(li).before(row);
}

// "Added <tag> · Undo" for SHOW_MS. Undo sends a PATCH with the tags from before the tap.
function offerUndo(li, item, tag) {
  const toast = line('status undo-toast', `Added ${tag} · `);
  toast.setAttribute('role', 'status');
  const text = document.createTextNode('');
  const undo = button('Undo', 'secondary small', async () => {
    undo.disabled = true;
    const result = await callApi('PATCH', item.id, { tags: item.tags ?? [] }, toast);
    const row = toast.closest('li.item');
    if (result) row?.replaceWith(patchedItem(row, result.body));
    else undo.disabled = false;
  });
  toast.append(undo, text);
  li.append(toast);
  setTimeout(() => toast.remove(), SHOW_MS);
}

// The menu button sits at the end of the chip row. The panel holds the actions. Edit form, step details and message
// stay in the row tail below the card body, so they stay visible when the menu closes.
function rowMenu(title, actionsBox) {
  const menu = document.createElement('details');
  menu.className = 'row-menu';
  const summary = document.createElement('summary');
  summary.setAttribute('aria-label', `Actions for ${title}`);
  summary.innerHTML = '<svg viewBox="0 0 24 24" width="22" height="22" aria-hidden="true" fill="none" stroke="currentColor" stroke-width="2.4" stroke-linecap="round"><path d="M5 12h.01M12 12h.01M19 12h.01"/></svg>'; // static markup, no data
  const panel = document.createElement('div');
  panel.className = 'row-menu-panel';
  panel.append(actionsBox);
  menu.append(summary, panel);
  return menu;
}

// One open menu at a time; Escape closes it and returns focus to its button.
document.addEventListener('toggle', (event) => {
  if (!event.target.matches?.('.row-menu[open]')) return;
  for (const other of document.querySelectorAll('.row-menu[open]')) if (other !== event.target) other.open = false;
}, true);
document.addEventListener('keydown', (event) => {
  const menu = event.key === 'Escape' && document.querySelector('.row-menu[open]');
  if (!menu) return;
  menu.open = false;
  menu.querySelector('summary').focus();
});

function itemActions(item, li, { title, archived, full = null }) {
  const box = document.createElement('div');
  box.className = 'row-tail';
  const actions = document.createElement('div');
  actions.className = 'actions';
  const message = line('status', '');
  message.setAttribute('role', 'status');
  const current = async () => (full ? full(message) : item);
  const menu = rowMenu(title, actions);
  const closeMenu = (focus = false) => { // an action has finished
    menu.open = false;
    if (focus) menu.querySelector('summary').focus();
  };

  // restored: a draft from before a reload. The form opens once.
  const openEdit = async (restored = null) => {
    if (actions.hidden) return;
    actions.hidden = true;
    const loaded = await current();
    if (!loaded) {
      actions.hidden = false;
      return;
    }
    closeMenu();
    box.insertBefore(editForm(loaded, li, message, () => { actions.hidden = false; }, restored), message);
  };
  editOpeners.set(item.id, openEdit);
  const edit = button('Edit', 'secondary', () => openEdit());
  const archiveWords = () => (archived ? 'Unarchive' : 'Archive');
  const readArchived = async () => {
    if (archived !== undefined) return true;
    const loaded = await current();
    if (!loaded) return false;
    archived = Boolean(loaded.archivedAt);
    archive.textContent = archiveWords();
    return true;
  };
  const archive = button(archiveWords(), 'secondary', async () => {
    const pressed = archive.textContent;
    if (!await readArchived() || archive.textContent !== pressed) return;
    const result = await callApi('PATCH', item.id, { archived: !archived }, message);
    if (!result) return;
    if (!archived) queuedIds.delete(item.id); // archive marks the entry done
    refreshQueueCount();
    // An item that still matches the "Show" filter (for example "All") is updated in place. Otherwise it leaves the list.
    if (archiveOutcome(itemId === null ? filters.archived : 'all', !archived) === 'replace') li.replaceWith(patchedItem(li, result.body));
    else removeWithStatus(li, archived ? 'Restored.' : 'Archived.', { fly: !archived });
  });
  const restore = () => actions.replaceChildren(...[edit, queuedIds.has(item.id) ? null : queue, details, reprocess, archive, remove].filter(Boolean));
  const queue = button('Queue this', 'secondary', async () => {
    queue.disabled = true;
    message.textContent = 'Queueing...';
    const result = await queueItem(item.id);
    queue.disabled = false;
    if (!result.ok) {
      message.textContent = failureMessage(result, 'Not queued');
      if (result.status === 401 || result.status === 403) await showAuthProblem($('banner'));
      return;
    }
    queuedIds.add(item.id);
    queue.remove();
    closeMenu(true);
    message.textContent = 'Added to the queue.';
    refreshQueueCount();
  });
  const remove = button('Delete', 'secondary danger', () => {
    const cancel = button('Cancel', 'secondary', () => { restore(); remove.focus(); });
    actions.replaceChildren(
      line('confirm', 'Delete for good? There is no undo.', 'span'),
      button('Yes, delete', 'danger', async () => {
        if (await callApi('DELETE', item.id, null, message, { notFoundIsDone: true })) removeWithStatus(li, 'Deleted.');
      }),
      cancel,
    );
    cancel.focus();
  });
  const reprocess = button('Reprocess', 'secondary', () => {
    const from = document.createElement('select');
    from.setAttribute('aria-label', 'Reprocess from step');
    from.append(...FROM_STEPS.map((step) => new Option(step, step)));
    const back = () => { restore(); closeMenu(true); }; // the menu button takes focus: the closed panel cannot
    actions.replaceChildren(
      from,
      button('Start', '', async () => {
        if (await startReprocess(item, li, message, from.value)) back();
      }),
      button('Cancel', 'secondary', back),
    );
    from.focus();
  });
  li.reprocessButton = reprocess;
  menu.addEventListener('toggle', () => { if (menu.open) readArchived(); });
  const panel = document.createElement('ul');
  panel.className = 'step-details';
  panel.hidden = true;
  const details = button('Details', 'secondary', async () => {
    closeMenu(true);
    if (!panel.hidden) {
      panel.hidden = true;
      details.setAttribute('aria-expanded', 'false');
      return;
    }
    const result = await callApi('GET', item.id, null, message, { busy: 'Loading...', failed: 'Not loaded' });
    if (!result) return;
    panel.replaceChildren(...stepLines(result.body?.steps).map((text) => line('', text, 'li')));
    panel.hidden = false;
    details.setAttribute('aria-expanded', 'true');
  });
  details.setAttribute('aria-expanded', 'false');
  restore();
  box.append(panel, message);
  return { menu, box };
}

function editForm(item, li, message, close, restored) {
  const form = document.createElement('form');
  form.className = 'edit-form';
  const draft = createDraft(EDIT_DRAFT + item.id);
  const saveDraft = () => draft.save({ note: note.value, ...editor.getDraft() });
  const editor = createTagEditor({
    tagList, url: item.url, initial: restored?.tags ?? (Array.isArray(item.tags) ? item.tags : []), initialInput: restored?.tagInput ?? '', onChange: saveDraft,
  });
  form.setTagList = editor.setTagList;
  const note = document.createElement('textarea');
  note.rows = 3;
  note.maxLength = 2000;
  note.value = restored?.note ?? item.note ?? '';
  note.setAttribute('aria-label', 'Note');
  note.addEventListener('input', saveDraft);
  const actions = document.createElement('div');
  actions.className = 'actions';
  actions.append(button('Save', '', null, 'submit'), button('Cancel', 'secondary', () => {
    draft.clear();
    form.remove();
    message.textContent = '';
    close();
  }));
  form.append(line('label', 'Tags'), editor.element, line('label', 'Note'), note, actions);
  form.addEventListener('submit', async (event) => {
    event.preventDefault();
    const normalized = normalizeNote(note.value);
    if (normalized.error) {
      message.textContent = normalized.error;
      return;
    }
    const body = editBody(item, { note: normalized.note, tags: editor.getTags() });
    if (!body) {
      draft.clear();
      form.remove();
      close();
      return;
    }
    const result = await callApi('PATCH', item.id, body, message);
    if (!result) return; // The form stays open with the user's input, and the draft stays.
    draft.clear();
    li.replaceWith(patchedItem(li, result.body)); // contract: replace the local copy with the 200 response
    loadTags();
  });
  return form;
}

/**
 * Sends PATCH or DELETE. Returns { body } on success. On failure it shows why in `message`
 * and returns null, so the caller keeps the user's input.
 */
async function callApi(method, id, body, message, { notFoundIsDone = false, busy = null, failed } = {}) {
  message.textContent = busy ?? (method === 'DELETE' ? 'Deleting...' : 'Saving...');
  let res;
  try {
    res = await fetch(`/api/captures/${encodeURIComponent(id)}${method === 'POST' ? '/reprocess' : ''}`, {
      method,
      headers: body ? { 'content-type': 'application/json' } : {},
      body: body ? JSON.stringify(body) : undefined,
      credentials: 'same-origin',
      redirect: 'manual',
    });
  } catch {
    message.textContent = failureMessage({ offline: true });
    return null;
  }
  const status = res.type === 'opaqueredirect' ? 401 : res.status;
  const json = await res.json().catch(() => null);
  if (res.ok || (notFoundIsDone && status === 404)) {
    message.textContent = '';
    if (method === 'PATCH' && body.tags) forgetTagsToCheck();
    refreshCount();
    return { body: json };
  }
  message.textContent = failureMessage({ status, error: json }, failed);
  if (status === 401 || status === 403) await showAuthProblem($('banner'));
  return null;
}

// The item shows `text` ("Deleted.", "Archived." or "Restored.") for a moment, then leaves the DOM (lib/remove-item.js):
// an archived item (`fly`) goes into the satchel, else it fades out. Focus stays on the item while it shows, then moves
// to a neighbour or the heading, so it is never lost.
function removeWithStatus(li, text, { fly = false } = {}) {
  const status = line('status', text);
  status.setAttribute('role', 'status');
  li.replaceChildren(status);
  li.tabIndex = -1;
  li.focus();
  const leave = () => {
    const hadFocus = li.contains(document.activeElement) || document.activeElement === document.body;
    const target = focusTarget({ next: li.nextElementSibling, previous: li.previousElementSibling, heading: $('saved-heading') });
    li.remove();
    if (hadFocus) {
      target.tabIndex = -1;
      target.focus();
    }
  };
  setTimeout(async () => {
    if (!li.isConnected) return; // the list was loaded again in the meantime
    if (fly && await tuck(li, document.querySelector('.scene .mate'))) return leave();
    setTimeout(leave, fadeOut(li));
  }, SHOW_MS);
}

// Only http/https become links, so a javascript: URL from the data cannot run.
function urlElement(url, className, text) {
  if (!isHttpUrl(url)) return line(className, text);
  const a = document.createElement('a');
  a.href = url;
  a.append(...text.split(/(?<=[/?-])/).flatMap((part) => [part, document.createElement('wbr')]).slice(0, -1)); // break at / ? - first
  a.rel = 'noopener noreferrer';
  a.target = '_blank';
  a.className = className;
  return a;
}

// Fills the h3 and the URL line of a row. An untitled row shows its short link once, as the title.
function syncHeading(li, { title, url }) {
  const heading = li.querySelector(':scope > h3');
  const rule = rowHeading({ title, url });
  heading.replaceChildren(rule.showUrlLine || !isHttpUrl(url) ? rule.title : urlElement(url, '', rule.title));
  li.querySelector(':scope > .url')?.remove();
  if (rule.showUrlLine) heading.after(urlElement(url, 'url', displayUrl(url)));
}

// The status of a row: a gem in the colour of its tone, then the status word.
function statusGem(status) {
  const tone = toneFor(status);
  const gem = line(tone ? `gem tone-${tone}` : 'gem', '', 'span');
  gem.dataset.status = '';
  const stone = document.createElement('i');
  stone.setAttribute('aria-hidden', 'true');
  gem.append(stone, line('gem-word', status, 'span'));
  return gem;
}

// A gem for a status that changed while the row is on screen. The turn class goes when the ring has gone.
function turningGem(status) {
  const gem = statusGem(status);
  gem.classList.add('turn');
  gem.addEventListener('animationend', (event) => { if (event.animationName === 'gem-ring') gem.classList.remove('turn'); });
  return gem;
}

function itemShell({ title, url, status, source, archived, note, tags, onTag, capturedAt }) {
  const li = document.createElement('li');
  li.className = 'item';

  const meta = document.createElement('p');
  meta.className = 'meta';
  if (status) meta.append(statusGem(status));
  if (source) meta.append(line('source', source, 'span'));
  if (archived) meta.append(line('badge', 'archived', 'span'));
  const when = Date.parse(capturedAt);
  if (!Number.isNaN(when)) {
    const time = document.createElement('time');
    time.dateTime = capturedAt;
    time.textContent = new Date(when).toLocaleDateString();
    time.title = new Date(when).toLocaleString();
    meta.append(time);
  }
  li.append(meta);

  const heading = document.createElement('h3');
  li.append(heading);
  syncHeading(li, { title, url });

  if (Array.isArray(tags) && tags.length > 0) {
    const row = document.createElement('div');
    row.className = 'chips item-tags';
    // A tap on a tag of a server item filters the list by that tag.
    row.append(...tags.map((tag) => (onTag
      ? chip(tag, `Filter by tag ${tag}`, 'chip tag', () => onTag(tag))
      : line('chip tag', tag, 'span'))));
    li.append(row);
  }

  if (note) li.append(line('note', note));
  return li;
}

function button(label, className, onClick, type = 'button') {
  const b = document.createElement('button');
  b.type = type;
  if (className) b.className = className;
  b.textContent = label;
  if (onClick) b.addEventListener('click', onClick);
  return b;
}

function chip(label, ariaLabel, className, onClick) {
  const b = button(label, className, onClick);
  b.setAttribute('aria-label', ariaLabel);
  return b;
}

function line(className, value, tag = 'p') {
  const p = document.createElement(tag);
  p.className = className;
  p.textContent = String(value);
  return p;
}

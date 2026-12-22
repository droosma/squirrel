// Queue view (capture contract v10): the unread, settled items of GET /api/queue with Done and Archive.
// Both remove the card at once and put it back when the request fails.
// Sort and filters are in the page URL. Every value from the API is set with textContent (D21).
// list.js imports unreadCount from here, so the page code only runs on queue.html.
import { isHttpUrl, summaryOf } from './lib/capture.js';
import { failureMessage, patchCapture } from './lib/list-api.js';
import { renderAuthLink, showAuthProblem, startServiceWorker } from './lib/page.js';
import { focusTarget } from './lib/remove-item.js';
import { cachedTags, refreshTagCache } from './lib/tag-cache.js';
import { renderTagChips } from './lib/tag-filter.js';
import { normalizeTags } from './lib/tags.js';
import { listTopics } from './lib/topics.js';

const REQUEST = { credentials: 'same-origin', redirect: 'manual' };
const statusOf = (res) => (res.type === 'opaqueredirect' ? 401 : res.status);

/** GET /api/queue. Returns { items, continuationToken }, or { error } for failureMessage() (lib/list-api.js). */
export async function loadQueue({ sort = 'newest', topic, tag, token, pageSize } = {}, fetchImpl = fetch) {
  const query = new URLSearchParams({ sort });
  if (topic) query.set('topic', topic);
  if (tag) query.set('tag', tag);
  if (pageSize) query.set('pageSize', pageSize);
  if (token) query.set('continuationToken', token);
  let res;
  try {
    res = await fetchImpl(`/api/queue?${query}`, REQUEST);
  } catch {
    return { error: { offline: true } };
  }
  const body = await res.json().catch(() => null);
  if (!res.ok || !Array.isArray(body?.items)) return { error: { status: statusOf(res), error: body } };
  return { items: body.items, continuationToken: body.continuationToken ?? null };
}

/** POST /api/captures/{id}/done. { ok: true } on 204, and on 404: the contract says a client treats it as done. */
export async function markDone(id, fetchImpl = fetch) {
  let res;
  try {
    // keepalive: the request also finishes when a filter change leaves the page.
    res = await fetchImpl(`/api/captures/${encodeURIComponent(id)}/done`, { ...REQUEST, method: 'POST', keepalive: true });
  } catch {
    return { offline: true };
  }
  if (res.ok || res.status === 404) return { ok: true };
  return { status: statusOf(res), error: await res.json().catch(() => null) };
}

const VERBS = { read: 'read', listen: 'listen', watch: 'watch' };

/** { seconds, kind } -> "6 min read", "1 h 5 min watch". '' without an estimate. */
export function formatEstimate(estimate) {
  const verb = VERBS[estimate?.kind];
  if (!verb || !Number.isFinite(estimate.seconds)) return '';
  const minutes = Math.max(1, Math.round(estimate.seconds / 60));
  const hours = Math.floor(minutes / 60);
  const rest = minutes % 60;
  const time = hours === 0 ? `${minutes} min` : rest === 0 ? `${hours} h` : `${hours} h ${rest} min`;
  return `${time} ${verb}`;
}

/** The number for the "Queue" navigation entry: "3", "100+" when there are more pages, '' when it cannot be read. */
export async function unreadCount(fetchImpl = fetch) {
  const { items, continuationToken, error } = await loadQueue({ pageSize: 100 }, fetchImpl);
  if (error) return '';
  return `${items.length}${continuationToken ? '+' : ''}`;
}

/** The list order of the contract: by queuedAt, newest or oldest first, ties by id ascending (ordinal). */
export function compareEntries(a, b, sort) {
  if (a.queuedAt !== b.queuedAt) return (a.queuedAt < b.queuedAt ? -1 : 1) * (sort === 'oldest' ? 1 : -1);
  return a.id < b.id ? -1 : a.id > b.id ? 1 : 0;
}

/** Reads sort, topic and tag from the page URL (the same names as the API). */
export function parseQueueFilters(params) {
  return {
    sort: params.get('sort') === 'oldest' ? 'oldest' : 'newest',
    topic: params.get('topic') || null,
    tag: normalizeTags(params.getAll('tag'))[0] ?? null,
  };
}

if (typeof document !== 'undefined' && document.getElementById('queue-list')) startPage();

function startPage() {
  const $ = (id) => document.getElementById(id);
  const list = $('queue-list');
  const filters = parseQueueFilters(new URLSearchParams(location.search));
  const wide = matchMedia('(min-width: 1024px)');
  const entries = new WeakMap(); // card -> queue entry, to put a card back in order
  let continuationToken = null;
  let loading = false; // one page request at a time, so a page is not appended twice
  let selected = null; // the id shown in the detail pane

  const el = (tag, className, value) => {
    const node = document.createElement(tag);
    if (className) node.className = className;
    if (value !== undefined) node.textContent = value;
    return node;
  };
  const titleOf = (entry) => entry.displayTitle || entry.title || 'Untitled';

  function navigate(next) {
    const query = new URLSearchParams();
    const { sort, topic, tag } = { ...filters, ...next };
    if (sort === 'oldest') query.set('sort', sort);
    if (topic) query.set('topic', topic);
    if (tag) query.set('tag', tag);
    location.search = query.toString();
  }

  function showEmpty() {
    if (list.children.length > 0) return;
    if (continuationToken) load(continuationToken);
    else $('queue-status').textContent = filters.topic || filters.tag ? 'No items match.' : 'The queue is empty.';
  }

  async function load(token = null) {
    if (loading) return; // the running load calls showEmpty() when it ends
    loading = true;
    $('more').hidden = true;
    $('queue-status').textContent = 'Loading...';
    const result = await loadQueue({ ...filters, token });
    loading = false;
    if (result.error) {
      $('more').hidden = continuationToken === null;
      const { status } = result.error;
      if (status === 401 || status === 403) {
        $('queue-status').textContent = '';
        await showAuthProblem($('banner'));
      } else if (status === 404) {
        $('queue-status').textContent = 'The reading queue is not available on this host.';
      } else {
        $('queue-status').textContent = result.error.offline ? 'Offline. The queue cannot be loaded.' : `Could not load the queue (HTTP ${status}).`;
      }
      return;
    }
    list.append(...result.items.map(card));
    continuationToken = result.continuationToken;
    $('more').hidden = continuationToken === null;
    // A failed Done or Archive can have written its message while this page loaded: keep it.
    if ($('queue-status').textContent === 'Loading...') $('queue-status').textContent = '';
    showEmpty();
  }

  function card(entry) {
    const li = el('li', 'item');
    li.dataset.id = entry.id;
    entries.set(li, entry);

    const meta = el('p', 'meta');
    meta.append(el('span', 'badge', entry.sourceType));
    const estimate = formatEstimate(entry.estimate);
    if (estimate) meta.append(el('span', 'estimate', estimate));

    const heading = el('h3');
    const title = el('a', '', titleOf(entry));
    title.href = `/index.html?item=${encodeURIComponent(entry.id)}`;
    title.addEventListener('click', (event) => {
      if (!wide.matches || event.ctrlKey || event.metaKey || event.shiftKey) return;
      event.preventDefault();
      showDetail(entry);
    });
    heading.append(title);
    li.append(meta, heading);

    if (entry.summary) li.append(el('p', 'summary', entry.summary));
    if (entry.tags?.length) {
      const tags = el('div', 'chips item-tags');
      tags.append(...entry.tags.map((tag) => {
        const b = el('button', 'chip tag', tag);
        b.type = 'button';
        b.setAttribute('aria-label', `Filter by tag ${tag}`);
        b.addEventListener('click', () => navigate({ tag }));
        return b;
      }));
      li.append(tags);
    }

    const actions = el('div', 'actions');
    const action = (label, className, send) => {
      const b = el('button', className, label);
      b.type = 'button';
      b.setAttribute('aria-label', `${label}: ${titleOf(entry)}`);
      b.addEventListener('click', () => remove(li, send, label));
      return b;
    };
    actions.append(
      action('Done', 'primary', () => markDone(entry.id)),
      action('Archive', 'secondary', () => patchCapture(entry.id, { archived: true })),
    );
    li.append(actions);
    return li;
  }

  // The card leaves at once. On a failure it goes back to its place and the page says why.
  async function remove(li, send, label) {
    const entry = entries.get(li);
    const target = focusTarget({ next: li.nextElementSibling, previous: li.previousElementSibling, heading: null });
    const wasSelected = selected === entry.id;
    li.remove();
    target?.querySelector('button.primary').focus();
    if (wasSelected) clearDetail();
    $('queue-status').textContent = '';
    showEmpty();

    const result = await send();
    // 404 on the PATCH: the item is deleted, so its entry is gone too.
    if (result.ok || result.status === 404) return;
    const after = [...list.children].find((row) => compareEntries(entry, entries.get(row), filters.sort) < 0);
    list.insertBefore(li, after ?? null);
    $('queue-status').textContent = `${titleOf(entry)}: ${failureMessage(result, `${label} failed`)}`;
    if (result.status === 401 || result.status === 403) await showAuthProblem($('banner'));
  }

  function clearDetail() {
    selected = null;
    $('queue-detail').replaceChildren(el('p', 'status', 'Select a title to see the item here.'));
  }

  async function showDetail(entry) {
    selected = entry.id;
    const pane = $('queue-detail');
    pane.replaceChildren(el('p', 'status', 'Loading...'));
    let item = null;
    try {
      const res = await fetch(`/api/captures/${encodeURIComponent(entry.id)}`, REQUEST);
      if (res.ok) item = await res.json();
    } catch { /* offline: the message below */ }
    if (selected !== entry.id) return; // another title was selected, or the card left
    if (!item) {
      pane.replaceChildren(el('p', 'status', 'Could not load the item.'));
      return;
    }
    const heading = el('h2', '', titleOf(entry));
    const parts = [heading, el('p', 'meta', [item.sourceType, formatEstimate(entry.estimate)].filter(Boolean).join(' · '))];
    if (isHttpUrl(item.url)) {
      const source = el('a', 'url', item.url);
      source.href = item.url;
      source.rel = 'noopener noreferrer';
      parts.push(source);
    }
    const summary = summaryOf(item);
    if (summary) parts.push(el('p', 'summary', summary));
    if (item.note) parts.push(el('p', 'note', item.note));
    const open = el('a', '', 'Open item');
    open.href = `/index.html?item=${encodeURIComponent(entry.id)}`;
    parts.push(open);
    pane.replaceChildren(...parts);
  }

  async function loadTopics() {
    const topics = (await listTopics())?.topics ?? [];
    const chip = (name, active, next) => {
      const b = el('button', active ? 'chip chosen' : 'chip suggestion', name);
      b.type = 'button';
      b.setAttribute('aria-pressed', String(active));
      b.addEventListener('click', () => navigate({ topic: next }));
      return b;
    };
    const chips = topics.map((topic) => {
      const active = filters.topic === topic.id;
      return chip(topic.name, active, active ? null : topic.id);
    });
    // The topic in the URL has no chip (the list failed, or the topic is gone): the filter must stay removable.
    if (filters.topic && !topics.some((topic) => topic.id === filters.topic)) {
      const fallback = chip('Topic filter ×', true, null);
      fallback.setAttribute('aria-label', 'Remove topic filter');
      chips.unshift(fallback);
    }
    $('topic-filter').replaceChildren(...chips);
  }

  async function loadTags() {
    const render = (tagList) => renderTagChips({
      chosenEl: $('tag-filter-chosen'),
      optionsEl: $('tag-filter-options'),
      chosen: filters.tag ? [filters.tag] : [],
      tagList: filters.tag ? [] : tagList, // the route takes one tag
      onPick: (tag) => navigate({ tag }),
      onRemove: () => navigate({ tag: null }),
    });
    render(await cachedTags());
    const fresh = await refreshTagCache();
    if (fresh) render(fresh);
  }

  startServiceWorker();
  renderAuthLink($('auth-link'));
  const sortRadios = [...$('queue-sort').querySelectorAll('input')];
  // Also on pageshow: Back can restore this page from the back/forward cache with the radio that was clicked to leave it.
  const syncSort = () => {
    for (const radio of sortRadios) radio.checked = radio.value === filters.sort;
  };
  syncSort();
  addEventListener('pageshow', syncSort);
  for (const radio of sortRadios) radio.addEventListener('change', () => navigate({ sort: radio.value }));
  $('more').addEventListener('click', () => load(continuationToken));
  load();
  loadTopics();
  loadTags();
}

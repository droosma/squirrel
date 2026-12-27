// Pure helpers for the list page: filters <-> query string, and PATCH bodies.
// Contract: GET /api/captures (v2 filters), PATCH and DELETE /api/captures/{id}.
import { normalizeTags } from './tags.js';

export const Q_MAX = 200;
export const ARCHIVED_VALUES = ['false', 'true', 'all'];

/** Reads the filters from a URLSearchParams (the page URL uses the same names as the API). */
export function parseFilters(params) {
  const tags = normalizeTags(params.getAll('tag'));
  const archived = params.get('archived');
  return {
    status: params.getAll('status'),
    sourceType: params.getAll('sourceType'),
    q: (params.get('q') ?? '').slice(0, Q_MAX),
    tags,
    untagged: tags.length === 0 && params.get('untagged') === 'true',
    archived: ARCHIVED_VALUES.includes(archived) ? archived : 'false',
  };
}

/**
 * Builds the query for GET /api/captures (and for the page URL, without a token).
 * Leaves out empty and default values, and never sends a combination the server rejects
 * (`untagged=true` with `tag`, more than 10 tags, `q` over 200 characters).
 */
export function buildQuery(filters, continuationToken = null) {
  const query = new URLSearchParams();
  for (const status of filters.status) query.append('status', status);
  for (const sourceType of filters.sourceType) query.append('sourceType', sourceType);
  const q = (filters.q ?? '').trim().slice(0, Q_MAX);
  if (q) query.set('q', q);
  const tags = normalizeTags(filters.tags); // also keeps at most 10
  for (const tag of tags) query.append('tag', tag);
  if (filters.untagged && tags.length === 0) query.set('untagged', 'true');
  if (ARCHIVED_VALUES.includes(filters.archived) && filters.archived !== 'false') query.set('archived', filters.archived);
  if (continuationToken) query.set('continuationToken', continuationToken);
  return query;
}

/** "1 link", "4 links". */
export function linkCountLabel(total) {
  return `${total} ${total === 1 ? 'link' : 'links'}`;
}

/** GET /api/captures/counts with the current filters. Returns { total, status, sourceType }, or null on any error. */
export async function fetchCounts(filters, fetchFn = fetch) {
  try {
    const res = await fetchFn(`/api/captures/counts?${buildQuery(filters)}`, { credentials: 'same-origin', redirect: 'manual' });
    const body = res.ok ? await res.json() : null;
    return Number.isInteger(body?.total) ? body : null;
  } catch {
    return null;
  }
}

/** True when a stored item belongs in the list for these filters (same rules as GET /api/captures: AND, case-insensitive substring terms). */
export function matchesFilters(item, filters) {
  if (filters.status.length > 0 && !filters.status.includes(item.status)) return false;
  if (filters.sourceType.length > 0 && !filters.sourceType.includes(item.sourceType)) return false;
  const archived = Boolean(item.archivedAt);
  if (filters.archived === 'false' && archived) return false;
  if (filters.archived === 'true' && !archived) return false;
  const tags = Array.isArray(item.tags) ? item.tags : [];
  if (normalizeTags(filters.tags).some((t) => !tags.includes(t))) return false;
  if (filters.untagged && tags.length > 0) return false;
  const haystack = [item.note, item.title, item.displayTitle, item.url, item.summary, ...tags].filter(Boolean).join('\n').toLowerCase();
  return (filters.q ?? '').toLowerCase().split(/\s+/).filter(Boolean).every((term) => haystack.includes(term));
}

/** True when any filter differs from the default view. */
export function hasFilters(filters) {
  return buildQuery(filters).toString() !== '';
}

/** PATCH body with only the fields that changed, so an edit never overwrites more than it must. Null when nothing changed. */
export function editBody(item, { note, tags }) {
  const body = {};
  if ((item.note ?? null) !== note) body.note = note;
  const before = Array.isArray(item.tags) ? item.tags : [];
  if (before.length !== tags.length || before.some((t, i) => t !== tags[i])) body.tags = tags;
  return Object.keys(body).length === 0 ? null : body;
}

/**
 * Sends PATCH /api/captures/{id}. Returns { ok: true, body } on 200, else a result for failureMessage():
 * { offline: true } when fetch fails, or { status, error }. A login redirect counts as 401.
 */
export async function patchCapture(id, body, fetchFn = fetch) {
  let res;
  try {
    res = await fetchFn(`/api/captures/${encodeURIComponent(id)}`, {
      method: 'PATCH',
      headers: { 'content-type': 'application/json' },
      body: JSON.stringify(body),
      credentials: 'same-origin',
      redirect: 'manual',
      keepalive: true, // an edit or an Archive also finishes when the page is left
    });
  } catch {
    return { offline: true };
  }
  const json = await res.json().catch(() => null);
  if (res.ok) return { ok: true, body: json };
  return { status: res.type === 'opaqueredirect' ? 401 : res.status, error: json };
}

// POST /api/captures/{id}/<route> without a body (reading queue, contract v10).
async function postQueueRoute(id, route, fetchFn) {
  let res;
  try {
    // keepalive: the request also finishes when the page is left.
    res = await fetchFn(`/api/captures/${encodeURIComponent(id)}/${route}`, { method: 'POST', credentials: 'same-origin', redirect: 'manual', keepalive: true });
  } catch {
    return { offline: true };
  }
  if (res.ok) return { ok: true };
  return { status: res.type === 'opaqueredirect' ? 401 : res.status, error: await res.json().catch(() => null) };
}

/** POST /api/captures/{id}/queue. { ok: true } on 204, else a result for failureMessage(). */
export async function queueItem(id, fetchFn = fetch) {
  return postQueueRoute(id, 'queue', fetchFn);
}

/** POST /api/captures/{id}/done. { ok: true } on 204, and on 404: the contract says a client treats it as done. */
export async function markDone(id, fetchFn = fetch) {
  const result = await postQueueRoute(id, 'done', fetchFn);
  return result.status === 404 ? { ok: true } : result;
}

/** The text for a PATCH or DELETE that did not work. result: { offline } or { status, error }. */
export function failureMessage(result, failed = 'Not saved') {
  if (result.offline) return 'You are offline. Nothing was changed. Try again when you are online.';
  if (result.status === 401 || result.status === 403) return `${failed}: log in with an allowed account first.`;
  if (result.status === 404) return 'This item does not exist anymore.';
  if (result.status === 400) return `${failed}: ${result.error?.message ?? 'the server rejected the change.'}`;
  return `${failed} (HTTP ${result.status}). Try again later.`;
}

const STATUS_HELP = {
  'needs-extractor': 'The page cannot be read with the generic fetch. There is no summary. Reprocess it after an extractor exists.',
  'blocked-auth': 'The worker cannot log in to Claude Code. Renew the token, then use Reprocess.',
  'blocked-quota': 'The Claude Code usage limit is reached. The worker tries again by itself later. No action needed.',
};

/** A short explanation for a status that needs the reader's attention, or '' for any other status. */
export function statusHelp(status) {
  return STATUS_HELP[status] ?? '';
}

export const FROM_STEPS = ['fetch', 'extract', 'summarise', 'distil', 'learnings'];

/** Body for POST /api/captures/{id}/reprocess. An unknown step falls back to the default, `fetch`. */
export function reprocessBody(fromStep) {
  return { fromStep: FROM_STEPS.includes(fromStep) ? fromStep : 'fetch' };
}

/** One text line per step result for the detail view. Fields are plain text (D21): the caller sets them with textContent. */
export function stepLines(steps) {
  if (!Array.isArray(steps) || steps.length === 0) return ['No step results yet.'];
  return steps.map((s) => {
    const parts = [`${s.step}: ${s.status}`];
    if (s.handler) parts.push(`${s.handler} v${s.version ?? '?'}`);
    if (s.finishedAt) parts.push(`finished ${s.finishedAt}`);
    if (s.runId) parts.push(`run ${s.runId}`);
    if (s.error) parts.push(`error: ${s.error}`);
    return parts.join(' | ');
  });
}

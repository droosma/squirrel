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
    status: params.get('status') ?? '',
    sourceType: params.get('sourceType') ?? '',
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
  if (filters.status) query.set('status', filters.status);
  if (filters.sourceType) query.set('sourceType', filters.sourceType);
  const q = (filters.q ?? '').trim().slice(0, Q_MAX);
  if (q) query.set('q', q);
  const tags = normalizeTags(filters.tags); // also keeps at most 10
  for (const tag of tags) query.append('tag', tag);
  if (filters.untagged && tags.length === 0) query.set('untagged', 'true');
  if (ARCHIVED_VALUES.includes(filters.archived) && filters.archived !== 'false') query.set('archived', filters.archived);
  if (continuationToken) query.set('continuationToken', continuationToken);
  return query;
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
    });
  } catch {
    return { offline: true };
  }
  const json = await res.json().catch(() => null);
  if (res.ok) return { ok: true, body: json };
  return { status: res.type === 'opaqueredirect' ? 401 : res.status, error: json };
}

/** The text for a PATCH or DELETE that did not work. result: { offline } or { status, error }. */
export function failureMessage(result) {
  if (result.offline) return 'You are offline. Nothing was changed. Try again when you are online.';
  if (result.status === 401 || result.status === 403) return 'Not saved: log in with an allowed account first.';
  if (result.status === 404) return 'This item does not exist anymore.';
  if (result.status === 400) return `Not saved: ${result.error?.message ?? 'the server rejected the change.'}`;
  return `Not saved (HTTP ${result.status}). Try again later.`;
}

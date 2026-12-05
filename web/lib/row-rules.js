// Pure decisions of a list row (list.js). No DOM, so node --test can load this file.
import { matchesArchived } from './remove-item.js';

/** PATCH body for a tapped suggestion: the item's tags plus the new one (no duplicate). */
export function suggestionPatch(item, tag) {
  const have = item?.tags ?? [];
  return { tags: have.includes(tag) ? [...have] : [...have, tag] };
}

const TONES = {
  captured: 'info', processing: 'info', summarised: 'ok', processed: 'ok',
  'needs-extractor': 'attn', 'blocked-quota': 'attn', failed: 'danger', 'blocked-auth': 'danger',
};

/** Tone of a status badge (D63): 'info' | 'ok' | 'attn' | 'danger', or null for an unknown status. */
export function toneFor(status) {
  return Object.hasOwn(TONES, status) ? TONES[status] : null;
}

/** After an archive toggle: 'replace' keeps the row (it still matches the "Show" filter), 'remove' makes it leave the list. */
export function archiveOutcome(filter, archivedNow) {
  return matchesArchived(filter, archivedNow) ? 'replace' : 'remove';
}

const PROBLEM = new Set(['failed', 'needs-extractor', 'blocked-auth', 'blocked-quota']);

/** A row that needs the reader (shows Stuck and Retry): failed, needs-extractor, blocked-auth or blocked-quota. */
export function isProblem(status) {
  return PROBLEM.has(status);
}

/** Retry shows on a problem row except blocked-quota: the worker retries that one by itself (Reprocess stays in the menu). */
export function showsRetry(status) {
  return isProblem(status) && status !== 'blocked-quota';
}

/** One checkbox that stands for several statuses. */
export const STATUS_GROUPS = { blocked: ['blocked-auth', 'blocked-quota'] };

/** The checkbox value of a status: 'blocked-auth' -> 'blocked'; any other status is its own value. */
export function statusBox(status) {
  return Object.keys(STATUS_GROUPS).find((box) => STATUS_GROUPS[box].includes(status)) ?? status;
}

/** Count for a checkbox value from the counts response ({ status } or { sourceType }); 'blocked' adds its statuses; absent is 0. */
export function groupCount(counts, value) {
  return (STATUS_GROUPS[value] ?? [value]).reduce((sum, v) => sum + (counts?.[v] ?? 0), 0);
}

/** Number of active filters for the "Filters (n)" summary: each checked status box and source, a non-default "Show", untagged, and each tag. */
export function activeFilterCount(filters) {
  return new Set(filters.status.map(statusBox)).size + filters.sourceType.length + (filters.archived !== 'false') + Number(filters.untagged) + filters.tags.length;
}

/** The URL as the card shows it: host and path without the scheme and a leading 'www.'. An invalid URL stays as it is. */
export function displayUrl(url) {
  try {
    const { host, pathname, search } = new URL(url);
    return host.replace(/^www\./, '') + (pathname === '/' && !search ? '' : pathname) + search;
  } catch {
    return url;
  }
}

/** Heading of a row: its title, else its short link (and then no URL line, it would repeat), else '(no title)'. */
export function rowHeading({ title, url }) {
  if (title) return { title, showUrlLine: Boolean(url) };
  return { title: url ? displayUrl(url) : '(no title)', showUrlLine: false };
}

/** The `step: message` line of a problem item (contract v5), or null when the item has no problem. */
export function problemLine(item) {
  return item?.problem ? `${item.problem.step}: ${item.problem.message}` : null;
}

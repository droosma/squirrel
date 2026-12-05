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

/** Number of active filters for the "Filters (n)" summary: status, source, a non-default "Show", untagged, and each tag. */
export function activeFilterCount(filters) {
  return [filters.status, filters.sourceType, filters.archived !== 'false', filters.untagged].filter(Boolean).length + filters.tags.length;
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

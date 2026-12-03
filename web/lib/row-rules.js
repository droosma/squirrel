// Pure decisions of a list row (list.js). No DOM, so node --test can load this file.
import { matchesArchived } from './remove-item.js';

/** PATCH body for a tapped suggestion: the item's tags plus the new one (no duplicate). */
export function suggestionPatch(item, tag) {
  const have = item?.tags ?? [];
  return { tags: have.includes(tag) ? [...have] : [...have, tag] };
}

/** After an archive toggle: 'replace' keeps the row (it still matches the "Show" filter), 'remove' makes it leave the list. */
export function archiveOutcome(filter, archivedNow) {
  return matchesArchived(filter, archivedNow) ? 'replace' : 'remove';
}

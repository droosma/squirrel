// Suggested tags of the summary step (D39, contract v3). No DOM.
import { normalizeTag, TAGS_MAX } from './tags.js';

const MAX_NEW = 3;

/**
 * The suggestions to show for an item: [{ tag, kind: 'existing' | 'new' }].
 * Source: item.suggestedTags (list item, PATCH response), else the summarise step of a full item.
 * Untrusted text: each tag is normalized again, a tag the item has is hidden, at most 3 new, nothing when the item has 10 tags.
 * A plain string is an old result and counts as existing.
 */
export function suggestionsFor(item) {
  const have = Array.isArray(item?.tags) ? item.tags : [];
  if (have.length >= TAGS_MAX) return [];
  const step = (Array.isArray(item?.steps) ? item.steps : []).find((s) => s?.step === 'summarise' && s.status === 'done');
  const raw = Array.isArray(item?.suggestedTags) ? item.suggestedTags : step?.result?.suggestedTags;
  if (!Array.isArray(raw)) return [];
  const out = [];
  let fresh = 0;
  for (const entry of raw) {
    const tag = normalizeTag(typeof entry === 'string' ? entry : entry?.tag);
    if (tag === null || have.includes(tag) || out.some((s) => s.tag === tag)) continue;
    const kind = entry?.kind === 'new' ? 'new' : 'existing';
    if (kind === 'new' && ++fresh > MAX_NEW) continue;
    out.push({ tag, kind });
  }
  return out;
}

// The overview keeps its "Tags to check" for the tab, so that a new filter does not read every link again.
const CHECK_KEY = 'squirrel.tagsToCheck';
const CHECK_MS = 5 * 60_000;

export function readTagsToCheck() {
  try {
    const kept = JSON.parse(sessionStorage.getItem(CHECK_KEY));
    return kept && Date.now() - kept.at < CHECK_MS ? kept : null;
  } catch {
    return null;
  }
}

export function keepTagsToCheck(found) {
  try { sessionStorage.setItem(CHECK_KEY, JSON.stringify({ ...found, at: Date.now() })); } catch { /* no storage: the next load reads again */ }
}

export function forgetTagsToCheck() {
  try { sessionStorage.removeItem(CHECK_KEY); } catch { /* no storage: nothing is kept */ }
}

// Tag rules from docs/capture-contract.md ("Tags (v2)" and "GET /api/tags").
// Pure functions: no DOM, no storage. The browser extension uses a copy of this file
// (extension/lib/shared/tags.js, copied by extension/tools/copy-shared.mjs).

export const TAG_MAX_LENGTH = 40;
export const TAGS_MAX = 10;

const NOT_ALLOWED = /[^\p{L}\p{Mn}\p{Mc}\p{Nd}\-.+#]/gu;

/** Normalizes one tag. Returns null when the tag normalizes to empty (the server drops it). */
export function normalizeTag(value) {
  if (typeof value !== 'string') return null;
  let s = value.toLowerCase().normalize('NFC'); // steps 1 and 2
  s = s.replace(NOT_ALLOWED, ' '); // step 3
  s = s.replace(/^ +| +$/g, '').replace(/^#+/, '').replace(/^ +| +$/g, ''); // step 4
  s = s.replace(/[ -]+/g, '-').replace(/^-+|-+$/g, ''); // step 5
  const chars = Array.from(s); // step 6: count code points, not UTF-16 units
  if (chars.length > TAG_MAX_LENGTH) s = chars.slice(0, TAG_MAX_LENGTH).join('').replace(/-+$/, '');
  return s === '' ? null : s; // step 7
}

/** Normalizes a tag list: normalize each, drop empty, drop duplicates (keep the first), keep the first 10. */
export function normalizeTags(values) {
  if (!Array.isArray(values)) return [];
  const out = [];
  for (const value of values) {
    const tag = normalizeTag(value);
    if (tag !== null && !out.includes(tag)) out.push(tag);
  }
  return out.slice(0, TAGS_MAX);
}

/** Host of a URL: ASCII form, lowercase, no port, one leading "www." removed. Null when not a URL. */
export function hostOf(url) {
  try {
    return new URL(url).hostname.toLowerCase().replace(/^www\./, '') || null;
  } catch {
    return null;
  }
}

/**
 * Reads a GET /api/tags body (from the network or a cache) into a clean list.
 * Entries with a wrong shape are skipped, so a bad cache cannot break the page.
 */
export function parseTagList(body) {
  const tags = Array.isArray(body?.tags) ? body.tags : [];
  return tags
    .filter((t) => typeof t?.tag === 'string' && t.tag !== '')
    .map((t) => ({
      tag: t.tag,
      count: Number.isFinite(t.count) ? t.count : 0,
      lastUsedAt: typeof t.lastUsedAt === 'string' ? t.lastUsedAt : '',
      hosts: Array.isArray(t.hosts)
        ? t.hosts.filter((h) => typeof h?.host === 'string').map((h) => ({ host: h.host, count: Number.isFinite(h.count) ? h.count : 0 }))
        : [],
    }));
}

const byCount = (a, b) => b.count - a.count;
const byLastUsed = (a, b) => b.lastUsedAt.localeCompare(a.lastUsedAt);

/**
 * Suggestions in the contract order: same site, recent, frequent.
 * A tag shows once (in its first group) and never when it is already chosen.
 * tagList: the result of parseTagList. Returns [{ tag, group: 'site' | 'recent' | 'frequent' }].
 */
export function suggestTags(tagList, { url = null, chosen = [], perGroup = 5 } = {}) {
  const host = url ? hostOf(url) : null;
  const siteCount = (t) => t.hosts.find((h) => h.host === host)?.count ?? 0;
  const groups = [
    ['site', host ? tagList.filter((t) => siteCount(t) > 0).sort((a, b) => siteCount(b) - siteCount(a) || byLastUsed(a, b)) : []],
    ['recent', [...tagList].sort(byLastUsed)],
    ['frequent', [...tagList].sort(byCount)],
  ];

  const seen = new Set(chosen);
  const out = [];
  for (const [group, sorted] of groups) {
    let taken = 0;
    for (const { tag } of sorted) {
      if (taken === perGroup) break;
      if (seen.has(tag)) continue;
      seen.add(tag);
      out.push({ tag, group });
      taken++;
    }
  }
  return out;
}

/** Autocomplete: known tags that start with the normalized input, most used first. Chosen tags are skipped. */
export function matchTags(tagList, input, { chosen = [], limit = 6 } = {}) {
  const prefix = normalizeTag(input);
  if (prefix === null) return [];
  return tagList
    .filter((t) => t.tag.startsWith(prefix) && !chosen.includes(t.tag))
    .sort(byCount)
    .slice(0, limit)
    .map((t) => t.tag);
}

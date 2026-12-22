// Pure functions for capture records. No DOM, no IndexedDB, so node --test can load this file.
// Contract: docs/capture-contract.md (schemaVersion 2; records saved by an older service worker are v1).
import { normalizeTags } from './tags.js';

export const SCHEMA_VERSION = 2;
export const CLIENT = 'pwa/1';
export const NOTE_MAX = 2000;

// Local record states (IndexedDB only, never sent to the API).
export const STATE = Object.freeze({
  pendingNote: 'pending-note',
  pendingSync: 'pending-sync',
  rejected: 'rejected',
});

/** True when value is an absolute http or https URL. */
export function isHttpUrl(value) {
  if (typeof value !== 'string') return false;
  try {
    const u = new URL(value.trim());
    return u.protocol === 'http:' || u.protocol === 'https:';
  } catch {
    return false;
  }
}

/** Add dialog: returns { url, error }. The URL is trimmed and normalized; only http and https pass. */
export function validateAddUrl(value) {
  const trimmed = typeof value === 'string' ? value.trim() : '';
  if (trimmed === '') return { url: null, error: 'Enter a link.' };
  if (!isHttpUrl(trimmed)) return { url: null, error: 'Enter a link that starts with http:// or https://.' };
  return { url: new URL(trimmed).href, error: null };
}

const URL_CANDIDATE = /https?:\/\/\S+/gi;
const TRAILING_PUNCTUATION = /[.,;:!?'"]+$/;

// Contract rule: a URL starts at http:// or https:// and ends at the first whitespace. Then strip
// trailing .,;:!?'" and an unbalanced trailing ) or ]. Repeat until nothing changes.
// "see https://a.com/x." -> "https://a.com/x"; "(https://a.com/x)" -> "https://a.com/x";
// "https://en.wikipedia.org/wiki/A_(b)" stays as is.
function trimCandidate(candidate) {
  let s = candidate;
  for (;;) {
    const before = s;
    s = s.replace(TRAILING_PUNCTUATION, '');
    for (const [open, close] of [['(', ')'], ['[', ']']]) {
      if (s.endsWith(close) && count(s, close) > count(s, open)) s = s.slice(0, -1);
    }
    if (s === before) return s;
  }
}

function count(s, ch) {
  return s.split(ch).length - 1;
}

/** First http/https URL inside free text, or null. */
export function findFirstHttpUrl(text) {
  if (typeof text !== 'string') return null;
  for (const match of text.matchAll(URL_CANDIDATE)) {
    const candidate = trimCandidate(match[0]);
    if (isHttpUrl(candidate)) return new URL(candidate).href;
  }
  return null;
}

/**
 * Contract URL resolution rule:
 * 1. `url` if it is an absolute http/https URL.
 * 2. Else the first http/https URL in `text`.
 * 3. Else the first http/https URL in `title`.
 * 4. Else null (the server rejects with 400).
 */
export function resolveUrl({ url, text, title } = {}) {
  if (isHttpUrl(url)) return new URL(url.trim()).href;
  return findFirstHttpUrl(text) ?? findFirstHttpUrl(title);
}

/** Empty or whitespace-only strings become null. Other strings stay as shared. */
export function emptyToNull(value) {
  if (typeof value !== 'string') return null;
  return value.trim() === '' ? null : value;
}

/** Returns { note, error }. The note is trimmed; an empty note is null. */
export function normalizeNote(value) {
  const note = emptyToNull(typeof value === 'string' ? value.trim() : value);
  if (note !== null && note.length > NOTE_MAX) {
    return { note: null, error: `The note is longer than ${NOTE_MAX} characters.` };
  }
  return { note, error: null };
}

/** Builds a contract request body from shared fields. `id` and `now` are injectable for tests. */
export function buildCapture({ url, title, text, note = null, tags = [] } = {}, { id = crypto.randomUUID(), now = new Date() } = {}) {
  return {
    schemaVersion: SCHEMA_VERSION,
    id,
    url: emptyToNull(url),
    title: emptyToNull(title),
    text: emptyToNull(text),
    note: emptyToNull(note),
    capturedAt: now.toISOString(),
    client: CLIENT,
    tags: normalizeTags(tags),
  };
}

/** The fields a save on the note page puts on the record. `queue` is the reading queue switch (contract v10). */
export function captureBody({ url, note, tags, queue }) {
  return { url, note, tags, queue: queue !== false };
}

/**
 * Strips local fields (state, error, updatedAt) so only contract fields go to the API.
 * A v1 record (saved by an older service worker) posts as v1, without tags (D43).
 */
export function toRequestBody(record) {
  const { schemaVersion, id, url, title, text, note, capturedAt, client } = record;
  const body = { schemaVersion, id, url, title, text, note, capturedAt, client };
  if (schemaVersion === 2) body.tags = normalizeTags(record.tags);
  // Absent means true on the server, so a record without the switch value sends nothing.
  if (typeof record.queue === 'boolean') body.queue = record.queue;
  return body;
}

/** CaptureItem.summary (string or null). Always render the value as text. */
export function summaryOf(item) {
  return typeof item?.summary === 'string' ? item.summary : null;
}

/** CaptureItem.links (D59): the entries with an https URL and a known status. A guess stays marked as a guess. */
export function linksOf(item) {
  if (!Array.isArray(item?.links)) return [];
  return item.links
    .filter((l) => l && (l.status === 'confirmed' || l.status === 'guess') && typeof l.url === 'string' && l.url.startsWith('https://') && isHttpUrl(l.url))
    .map((l) => ({ url: l.url, status: l.status, title: typeof l.title === 'string' && l.title ? l.title : l.url }));
}

// Pure functions for the browser extension. No chrome.* calls, so node --test can load this file.
// Contract: docs/capture-contract.md (POST /api/captures, schemaVersion 2; "Client notes: Browser extension").
import { normalizeTags } from './shared/tags.js';

export const CLIENT = 'extension/1';
export const NOTE_MAX = 2000;
const LOOPBACK = new Set(['localhost', '127.0.0.1', '[::1]']);

/**
 * The Squirrel origin from what the user typed in the options page, or null.
 * "squirrel.example.com" becomes "https://squirrel.example.com". Plain http only for localhost (development).
 */
export function normalizeOrigin(input) {
  const value = typeof input === 'string' ? input.trim() : '';
  if (value === '') return null;
  try {
    const url = new URL(/^[a-z][a-z0-9+.-]*:\/\//i.test(value) ? value : `https://${value}`);
    if (url.protocol === 'https:' || (url.protocol === 'http:' && LOOPBACK.has(url.hostname))) return url.origin;
  } catch {
    // not a URL
  }
  return null;
}


/**
 * Where "Log in" goes. One provider: its login URL. Several, none or an error: the app root,
 * whose welcome page shows the buttons (same list as web/lib/page.js getProviders).
 */
export async function loginUrl(origin, fetchImpl = fetch) {
  try {
    const res = await fetchImpl(`${origin}/.auth/providers`);
    const providers = res.ok ? (await res.json())?.providers : null;
    if (Array.isArray(providers) && providers.length === 1 && typeof providers[0] === 'string') {
      return `${origin}/.auth/login/${encodeURIComponent(providers[0])}`;
    }
  } catch {
    // fall through to the app root
  }
  return `${origin}/`;
}
export const apiUrl = (origin, path) => `${origin}${path}`;

function isHttpUrl(value) {
  try {
    const { protocol } = new URL(value);
    return protocol === 'http:' || protocol === 'https:';
  } catch {
    return false;
  }
}

/**
 * Runs inside the page through chrome.scripting.executeScript, so it must not use anything
 * outside its own body. Reads the title, Open Graph tags and the canonical URL.
 */
export function readPageMeta() {
  const meta = (name) => {
    const el = document.querySelector(`meta[property="${name}"]`) ?? document.querySelector(`meta[name="${name}"]`);
    const value = el?.getAttribute('content')?.trim();
    return value ? value : null;
  };
  const absolute = (value) => {
    try {
      return value ? new URL(value, location.href).href : null;
    } catch {
      return null;
    }
  };
  return {
    url: location.href,
    title: document.title?.trim() || null,
    ogTitle: meta('og:title'),
    ogDescription: meta('og:description') ?? meta('description'),
    ogImage: absolute(meta('og:image')),
    canonical: absolute(document.querySelector('link[rel~="canonical"]')?.getAttribute('href')),
  };
}

/** The canonical URL when it is http(s) on the same host as the tab (some sites point it at the home page). Else the tab URL. */
export function pickUrl(tabUrl, canonical) {
  if (!canonical || !isHttpUrl(canonical) || !isHttpUrl(tabUrl)) return tabUrl;
  const c = new URL(canonical);
  const t = new URL(tabUrl);
  const homePage = c.pathname === '/' && t.pathname !== '/';
  return c.hostname === t.hostname && !homePage ? canonical : tabUrl;
}

/**
 * What the popup shows and saves. meta is the readPageMeta() result, or null when the page
 * cannot be read (for example the browser's own pages). Returns { url, title, text, image }.
 */
export function draftFromPage(tab, meta) {
  const url = pickUrl(meta?.url ?? tab?.url ?? null, meta?.canonical ?? null);
  return {
    url: isHttpUrl(url) ? url : null,
    title: meta?.ogTitle ?? meta?.title ?? (tab?.title?.trim() || null),
    text: meta?.ogDescription ?? null,
    image: isHttpUrl(meta?.ogImage) ? meta.ogImage : null,
  };
}

/** POST /api/captures body, schemaVersion 2. `id` and `now` are injectable for tests. */
/** Wraps an async function so a call while one is running is ignored (double click, held Ctrl+Enter). */
export function ignoreWhileRunning(fn) {
  let running = false;
  return async (...args) => {
    if (running) return;
    running = true;
    try {
      return await fn(...args);
    } finally {
      running = false;
    }
  };
}

export function buildBody(draft, { note = '', tags = [] } = {}, { id = crypto.randomUUID(), now = new Date() } = {}) {
  const trimmed = typeof note === 'string' ? note.trim() : '';
  return {
    schemaVersion: 2,
    id,
    url: draft.url,
    title: draft.title,
    text: draft.text,
    note: trimmed === '' ? null : trimmed.slice(0, NOTE_MAX),
    capturedAt: now.toISOString(),
    client: CLIENT,
    tags: normalizeTags(tags),
  };
}

/**
 * What to do after a POST (contract: keep the capture until 200 or 201).
 * status: the HTTP status, or null for a network error. code: the error code of the body, when known.
 * Returns 'saved' | 'rejected' | 'login' | 'origin' | 'retry'. 'origin': 403 forbidden-origin (a setup error, not a login).
 */
export function outcome(status, code = null) {
  if (status === 200 || status === 201) return 'saved';
  if (status === 400 || status === 413 || status === 415) return 'rejected'; // too large, unsupported type: retrying cannot fix them
  if (status === 403 && code === 'forbidden-origin') return 'origin';
  if (status === 401 || status === 403 || status === 0) return 'login'; // 0: an opaque redirect
  return 'retry';
}

/** True when a POST result ends the retry: saved, or a 400 that retrying cannot fix. */
export function dropsPending(result) {
  return result === 'saved' || result === 'rejected';
}

/** The popup status line after a POST: login, origin and retry keep the capture for the next popup. */
export function saveStatus(result, error, extensionOrigin) {
  if (result === 'saved') return 'Saved.';
  if (result === 'rejected') return `The server rejected this page: ${error?.message ?? 'unknown error'}`;
  if (result === 'login') return 'Not sent yet: log in to Squirrel first. The extension keeps this page and sends it when you open it again.';
  if (result === 'origin') return originStatus(extensionOrigin);
  return 'Not sent yet: the server is not reachable. The extension keeps this page and tries again when you open it.';
}

export function originStatus(extensionOrigin) {
  return `Not sent yet: the server does not know this extension. Add ${extensionOrigin} to Auth:ExtensionOrigins on the server. The extension keeps this page and sends it when you open it again.`;
}

/** Status line for pending captures the server rejected and the popup dropped, or '' for none. */
export function rejectedStatus(messages) {
  if (messages.length === 0) return '';
  const n = messages.length;
  return `The server rejected ${n} earlier ${n === 1 ? 'page' : 'pages'} and the extension dropped ${n === 1 ? 'it' : 'them'}: ${messages.join('; ')}`;
}

/** Status line for captures left in the pending store, or '' for none. */
export function pendingStatus(left) {
  return left > 0 ? `${left} earlier ${left === 1 ? 'page is' : 'pages are'} waiting to be sent.` : '';
}

// Shared page code: service worker registration, sync triggers, login state.
// All text from the API, the share or /.auth/me is set with textContent (D21).
import { flushDrafts } from './draft.js';
import { SYNC_TAG } from './sync.js';
import { watchForUpdates } from './update.js';

export const LOGIN_URL = '/.auth/login/aad';
export const LOGOUT_URL = '/.auth/logout';

/**
 * Registers the service worker, watches for app updates (lib/update.js) and asks the worker to sync now
 * and whenever the page regains focus. Drafts are written when the page is hidden or closed.
 */
export function startServiceWorker() {
  if (!('serviceWorker' in navigator)) return;
  const registered = navigator.serviceWorker.register('/sw.js', { type: 'module', scope: '/', updateViaCache: 'none' });
  // No sync message to an old worker that is being replaced: it would start it again and delay the switch (sw.js).
  // After the reload, the new page asks for the sync.
  watchForUpdates(registered, { beforeReload: flushDrafts })
    .then((activating) => { if (!activating) requestSync(); })
    .catch((err) => console.error('service worker registration failed', err));
  document.addEventListener('visibilitychange', () => {
    if (document.visibilityState === 'visible') requestSync();
    else flushDrafts();
  });
  window.addEventListener('pagehide', flushDrafts);
  window.addEventListener('focus', requestSync);
}

/** Asks the service worker to post pending records now. Waits for the worker, not for the network. */
export async function requestSync() {
  if (!('serviceWorker' in navigator)) return;
  const reg = await navigator.serviceWorker.ready;
  reg.active?.postMessage({ type: 'sync' });
}

/**
 * requestSync() plus Background Sync where the browser has it, so the sync also runs after the page closes.
 * Without Background Sync, the next app start syncs (startServiceWorker calls requestSync).
 */
export async function requestSyncAfterClose() {
  if (!('serviceWorker' in navigator)) return;
  const reg = await navigator.serviceWorker.ready;
  await reg.sync?.register(SYNC_TAG).catch(() => {}); // no permission: the next app start syncs
  await requestSync();
}

/** Calls handler(result) for every sync result the service worker sends. */
export function onSyncResult(handler) {
  if (!('serviceWorker' in navigator)) return;
  navigator.serviceWorker.addEventListener('message', (event) => {
    if (event.data?.type === 'sync-result') handler(event.data);
  });
}

/** Returns the SWA client principal, or null when logged out or offline. */
export async function getPrincipal() {
  try {
    const res = await fetch('/.auth/me', { credentials: 'same-origin' });
    if (!res.ok) return null;
    const body = await res.json();
    return body?.clientPrincipal ?? null;
  } catch {
    return null;
  }
}

/**
 * Shows a banner after a 401/403. A logged-in user who is not on the API allow-list gets 403,
 * so /.auth/me decides which text to show.
 */
export async function showAuthProblem(banner) {
  const principal = await getPrincipal();
  banner.replaceChildren();
  if (principal) {
    banner.append(
      text(`This account (${principal.userDetails ?? 'unknown'}) has no access to Squirrel. `),
      logoutForm('Log out'),
      text(' and log in with an allowed account.'),
    );
  } else {
    banner.append(link('Log in to sync', LOGIN_URL), text('. Your shares stay on this device until then.'));
  }
  banner.hidden = false;
}

/** Fills the header login/logout link. */
export async function renderAuthLink(el) {
  const principal = await getPrincipal();
  el.replaceChildren(principal
    ? logoutForm(`Log out (${principal.userDetails ?? 'user'})`)
    : link('Log in', LOGIN_URL));
}

export function text(value) {
  return document.createTextNode(String(value));
}

/** Logout is a POST (SEC-3): a form with one button that looks like a link. */
export function logoutForm(label) {
  const form = document.createElement('form');
  form.method = 'post';
  form.action = LOGOUT_URL;
  form.className = 'logout';
  const button = document.createElement('button');
  button.type = 'submit';
  button.className = 'link';
  button.textContent = label;
  form.append(button);
  return form;
}

export function link(label, href) {
  const a = document.createElement('a');
  a.href = href;
  a.textContent = label;
  return a;
}

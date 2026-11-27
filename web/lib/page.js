// Shared page code: service worker registration, sync triggers, login state.
// All text from the API, the share or /.auth/me is set with textContent (D21).

export const LOGIN_URL = '/.auth/login/aad';
export const LOGOUT_URL = '/.auth/logout';

/** Registers the service worker and asks it to sync now and whenever the page regains focus. */
export function startServiceWorker() {
  if (!('serviceWorker' in navigator)) return;
  navigator.serviceWorker
    .register('/sw.js', { type: 'module', scope: '/', updateViaCache: 'none' })
    .catch((err) => console.error('service worker registration failed', err));
  requestSync();
  document.addEventListener('visibilitychange', () => {
    if (document.visibilityState === 'visible') requestSync();
  });
  window.addEventListener('focus', requestSync);
}

/** Asks the service worker to post pending records now. */
export async function requestSync() {
  if (!('serviceWorker' in navigator)) return;
  const reg = await navigator.serviceWorker.ready;
  reg.active?.postMessage({ type: 'sync' });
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
 * Shows a banner after a 401/403. SWA can answer 401 also for a logged-in user without the role
 * "owner", so /.auth/me decides which text to show.
 */
export async function showAuthProblem(banner) {
  const principal = await getPrincipal();
  banner.replaceChildren();
  if (principal) {
    banner.append(
      text(`This account (${principal.userDetails ?? 'unknown'}) has no access to Squirrel. `),
      link('Log out', LOGOUT_URL),
      text(' and log in with the owner account.'),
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
    ? link(`Log out (${principal.userDetails ?? 'user'})`, LOGOUT_URL)
    : link('Log in', LOGIN_URL));
}

export function text(value) {
  return document.createTextNode(String(value));
}

export function link(label, href) {
  const a = document.createElement('a');
  a.href = href;
  a.textContent = label;
  return a;
}

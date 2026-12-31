// Shared page code: service worker registration, sync triggers, login state.
// All text from the API, the share or /.auth/me is set with textContent (D21).
import { keepLoadedArt } from './art-cache.js';
import { flushDrafts } from './draft.js';
import { forgetTagsToCheck } from './suggestions.js';
import { SYNC_TAG } from './sync.js';
import { openTokenDialog } from './token-dialog.js';
import { renderSettingsLink } from './users.js';
import { watchForUpdates } from './update.js';

export const PROVIDERS_URL = '/.auth/providers';
export const DEFAULT_PROVIDERS = ['aad']; // SWA has no providers route (D10): Microsoft is its login
export const LOGOUT_URL = '/.auth/logout';

/**
 * Registers the service worker, watches for app updates (lib/update.js) and asks the worker to sync now
 * and whenever the page regains focus. Drafts are written when the page is hidden or closed.
 */
export function startServiceWorker() {
  if (!('serviceWorker' in navigator)) return;
  keepLoadedArt();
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

const MARKS = {
  github: '<path fill="currentColor" d="M12 .5a11.5 11.5 0 0 0-3.64 22.41c.58.1.79-.25.79-.56v-2c-3.2.7-3.88-1.36-3.88-1.36-.52-1.33-1.28-1.69-1.28-1.69-1.04-.71.08-.7.08-.7 1.15.08 1.76 1.18 1.76 1.18 1.02 1.76 2.69 1.25 3.34.96.1-.74.4-1.25.73-1.54-2.55-.29-5.24-1.28-5.24-5.69 0-1.26.45-2.28 1.18-3.09-.12-.29-.51-1.46.11-3.05 0 0 .97-.31 3.17 1.18a11 11 0 0 1 5.78 0c2.2-1.49 3.17-1.18 3.17-1.18.62 1.59.23 2.76.11 3.05.74.81 1.18 1.83 1.18 3.09 0 4.42-2.69 5.39-5.25 5.68.41.36.78 1.06.78 2.14v3.17c0 .31.21.67.8.56A11.5 11.5 0 0 0 12 .5Z"/>',
  aad: '<path fill="#f25022" d="M2 2h9.5v9.5H2z"/><path fill="#7fba00" d="M12.5 2H22v9.5h-9.5z"/><path fill="#00a4ef" d="M2 12.5h9.5V22H2z"/><path fill="#ffb900" d="M12.5 12.5H22V22h-9.5z"/>',
};
const NAMES = { github: 'GitHub', aad: 'Microsoft' };

/** The login provider ids of this host. Falls back to Microsoft when the host has no providers route (SWA). */
export async function getProviders() {
  try {
    const res = await fetch(PROVIDERS_URL, { credentials: 'same-origin' });
    const providers = res.ok ? (await res.json())?.providers : null;
    return Array.isArray(providers) && providers.every((p) => typeof p === 'string') ? providers : DEFAULT_PROVIDERS;
  } catch {
    return DEFAULT_PROVIDERS;
  }
}

/** The login URL that returns the user to `returnTo` (a same-origin path). `again` asks the provider for a real sign-in. */
export function loginUrl(provider, returnTo, again = false) {
  return `/.auth/login/${encodeURIComponent(provider)}?${again ? 'again=1&' : ''}post_login_redirect_uri=${encodeURIComponent(returnTo)}`;
}

/** One "Sign in with X" button (a link) per provider, in the order given. A provider without a known name is skipped. */
export function signInButtons(providers, returnTo = location.pathname + location.search, again = false) {
  const box = document.createElement('div');
  box.className = 'oauth-buttons';
  for (const provider of providers.filter((p) => NAMES[p])) {
    const a = link(`Sign in with ${NAMES[provider]}`, loginUrl(provider, returnTo, again));
    a.className = `oauth oauth-${provider}`;
    // The marks are fixed strings from this file, not data (D21).
    a.insertAdjacentHTML('afterbegin', `<svg viewBox="0 0 24 24" width="20" height="20" aria-hidden="true">${MARKS[provider]}</svg>`);
    box.append(a);
  }
  return box;
}

const REFUSALS = {
  'microsoft-personal': 'Only personal accounts',
  'microsoft-all': 'Personal and work accounts',
};

/** What to say after a sign-in that Microsoft refused for the accounts setting (`?signin=`), or null. */
export function signInRefusal(search) {
  const value = new URLSearchParams(search).get('signin');
  if (!Object.hasOwn(REFUSALS, value)) return null;
  return `Microsoft refused the sign-in. An admin must choose \u201c${REFUSALS[value]}\u201d at Microsoft under Change app, in Sign-in on the Settings page, `
    + 'or on the setup page (run squirrel-setup on the server).';
}

function refusalNote() {
  const refusal = signInRefusal(location.search);
  if (!refusal) return null;
  const note = document.createElement('p');
  note.id = 'signin-refusal';
  note.className = 'error';
  note.setAttribute('role', 'alert');
  note.textContent = refusal;
  return note;
}

/**
 * Shows the sign-in problem after a 401/403. /.auth/me tells the two cases apart: a logged-in user who is not on
 * the API allow-list gets 403. With `welcome`, a signed-out user gets the welcome page and the function returns true;
 * without it, a banner with the sign-in buttons. Returns false when it showed the banner.
 */
export async function showAuthProblem(banner, welcome) {
  const principal = await getPrincipal();
  banner.replaceChildren();
  if (principal) {
    banner.append(
      text(`This account (${principal.userDetails ?? 'unknown'}) has no access to Squirrel. `),
      logoutForm('Log out'),
      text(' and sign in with an allowed account.'),
    );
    banner.hidden = false;
    if (welcome) welcome.hidden = true;
    return false;
  }
  const query = new URLSearchParams(location.search);
  query.delete('signin');
  const rest = query.toString();
  const buttons = signInButtons(await getProviders(), location.pathname + (rest ? `?${rest}` : ''));
  const note = refusalNote();
  if (note) buttons.prepend(note);
  if (welcome) {
    welcome.querySelector('.oauth-slot').replaceChildren(buttons);
    welcome.hidden = false;
    banner.hidden = true;
    return true;
  }
  banner.append(text('Sign in to sync. Your shares stay on this device until then.'), buttons);
  banner.hidden = false;
  return false;
}

const PERSON = '<svg viewBox="0 0 24 24" width="20" height="20" fill="none" stroke="currentColor" stroke-width="2" stroke-linecap="round" stroke-linejoin="round" aria-hidden="true"><circle cx="12" cy="8" r="4"/><path d="M4 21a8 8 0 0 1 16 0"/></svg>';
const CHEVRON = '<svg viewBox="0 0 24 24" width="16" height="16" fill="none" stroke="currentColor" stroke-width="2" stroke-linecap="round" stroke-linejoin="round" aria-hidden="true"><path d="m6 9 6 6 6-6"/></svg>';

/**
 * Fills the header account menu (avatar button, name, Settings, log-out form). A signed-out
 * user has the welcome page or the banner instead. A signed-in user sees a refused sign-in at the top of the page.
 */
export async function renderAuthLink(el) {
  const principal = await getPrincipal();
  if (!principal) return el.replaceChildren();
  const note = refusalNote();
  if (note) document.querySelector('main')?.prepend(note);
  const menu = document.createElement('details');
  menu.className = 'account-menu';
  const summary = document.createElement('summary');
  summary.id = 'account-button';
  summary.setAttribute('aria-label', 'Account');
  summary.insertAdjacentHTML('afterbegin', `<span class="avatar">${PERSON}<span id="avatar-count" class="queue-count" aria-hidden="true"></span></span>${CHEVRON}`);
  const panel = document.createElement('div');
  panel.className = 'account-panel';
  const name = document.createElement('p');
  name.className = 'account-name';
  name.textContent = principal.userDetails ?? 'user';
  const tokens = document.createElement('button');
  tokens.type = 'button';
  tokens.className = 'link';
  tokens.textContent = 'Access tokens';
  tokens.addEventListener('click', () => { menu.open = false; openTokenDialog(); });
  const settings = document.createElement('div');
  settings.className = 'account-settings';
  const logout = logoutForm('Log out');
  panel.append(name, settings, logout);
  // A host without token routes (Cosmos/Functions, D47) answers 404: show the entry only when /api/tokens is served.
  fetch('/api/tokens', { credentials: 'same-origin' }).then((r) => { if (r.status !== 404) logout.before(tokens); }, () => logout.before(tokens));
  menu.append(summary, panel);
  menu.addEventListener('keydown', (event) => {
    if (event.key === 'Escape' && menu.open) {
      menu.open = false;
      summary.focus();
    }
  });
  el.replaceChildren(menu);
  await renderSettingsLink(principal, settings);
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
  form.addEventListener('submit', forgetTagsToCheck);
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

export const el = (tag, className, ...children) => {
  const node = document.createElement(tag);
  if (className) node.className = className;
  node.append(...children.filter((child) => child !== null));
  return node;
};

export function anchor(href, className, ...children) {
  const a = el('a', className, ...children);
  a.href = href;
  return a;
}

/** Back goes where the user came from: the same place in the history, so a list keeps its filters and its scroll. */
export function setUpBack(back) {
  if (!document.referrer.startsWith(`${location.origin}/`)) return;
  back.href = document.referrer;
  back.addEventListener('click', (event) => {
    if (history.length < 2 || event.button !== 0 || event.ctrlKey || event.metaKey || event.shiftKey || event.altKey) return;
    event.preventDefault();
    history.back();
  });
}

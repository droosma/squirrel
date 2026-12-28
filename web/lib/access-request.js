// The start page of a signed-in user without access (contract v14, "Access requests"): ask once, then wait for an admin.
// All text is set with textContent (D21).
import { logoutForm } from './page.js';
import { helloPicture } from './scene.js';

export const REQUEST_URL = '/api/access-request';
export const POLL_MS = 10000;

let timer = null; // at most one next check, however often the page reports the auth problem

/**
 * Shows the request state in `panel` and returns true. False when there is nothing to ask: the caller has access,
 * the host has no access requests (Azure, D47) or it cannot be reached.
 */
export async function showAccessRequest(panel, reload = () => location.reload()) {
  const res = await call('GET');
  const status = res?.status === 200 ? (await res.json().catch(() => null))?.status : null;
  if (!status) return false;
  render(panel, status, reload);
  return true;
}

async function call(method) {
  try {
    return await fetch(REQUEST_URL, { method, credentials: 'same-origin', redirect: 'manual' });
  } catch {
    return null;
  }
}

function element(tag, textContent) {
  const el = document.createElement(tag);
  el.textContent = textContent;
  return el;
}

function render(panel, status, reload, problem = '') {
  const removed = status === 'removed';
  const parts = [element('h1', removed ? 'This account has no access' : 'You have no access yet')];
  if (removed) {
    parts.push(element('p', 'It was removed as a login. Log out and sign in with your other account.'));
  } else if (status === 'none') {
    const button = element('button', 'Ask for access');
    button.type = 'button';
    button.addEventListener('click', () => ask(panel, button, reload));
    parts.push(button);
  } else {
    parts.push(element('p', status === 'requested' ? 'Waiting for an admin' : 'An admin declined your request.'));
  }
  if (!removed) parts.push(element('p', 'Do you have links here with another account? Sign in with that one and add this one in Settings.'));
  const note = element('p', problem);
  note.setAttribute('role', 'status');
  parts.push(note, logoutForm('Log out'));
  const card = element('div', '');
  card.className = 'hello-card';
  card.append(...parts);
  // A later render replaces only the card: a new picture would start its rays and lights again.
  const shown = panel.querySelector('.hello-card');
  if (shown) panel.replaceChild(card, shown);
  else panel.replaceChildren(helloPicture(document), card);
  panel.hidden = false;
  if (status === 'requested') schedule(panel, reload);
}

async function ask(panel, button, reload) {
  button.disabled = true;
  const res = await call('POST');
  if (res?.status === 204) {
    // Read the state back: the row can be one that was declined before.
    if (!await showAccessRequest(panel, reload)) render(panel, 'requested', reload);
    return;
  }
  const error = res ? (await res.json().catch(() => null))?.error : null;
  if (error === 'has-access' || res?.status === 401) return reload();
  if (error === 'login-removed') return render(panel, 'removed', reload);
  const problem = error === 'too-many-requests' ? 'Too many requests are open. Try again later.'
    : error === 'no-admin' ? 'This server has no admin yet, so nobody can accept a request.'
    : 'Could not send the request. Try again.';
  render(panel, 'none', reload, problem);
}

// 409: the admin accepted. 401: signed out elsewhere. Both: load the page again, which shows the right view.
function schedule(panel, reload) {
  clearTimeout(timer);
  timer = setTimeout(async () => {
    const res = await call('GET');
    if (res?.status === 409 || res?.status === 401) return reload();
    const status = res?.status === 200 ? (await res.json().catch(() => null))?.status : null;
    if (status && status !== 'requested') render(panel, status, reload);
    else schedule(panel, reload); // still waiting, offline or a server error
  }, POLL_MS);
}

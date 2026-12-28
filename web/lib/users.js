// Users and access for an admin (capture contract v14): the /api/users calls and the rules of the Settings page.
// No DOM here except the header link. All text is set with textContent (D21).

export const USERS_URL = '/api/users';
export const ONEDRIVE_URL = '/api/settings/onedrive';
export const LOGINS_URL = '/api/logins';

/** Why the controls of the last admin are off. A 409 last-admin shows the same text. */
export const LAST_ADMIN_REASON = 'The last admin cannot be changed.';

export const isAdmin = (principal) => principal?.userRoles?.includes('admin') === true;
export const displayName = (user) => user.name || user.login || user.userId;
export const userUrl = (user) => `${USERS_URL}/${encodeURIComponent(user.provider)}/${encodeURIComponent(user.userId)}`;
export const openRequests = (users) => users.filter((u) => u.status === 'requested');

/** True for the only active admin: the server refuses every change that would leave none. */
export function isLastAdmin(user, users) {
  const admin = (u) => u.role === 'admin' && u.status === 'active';
  return admin(user) && users.filter(admin).length === 1;
}

/** One call. Returns { status, body }; status 0 when the server cannot be reached, 401 for a login redirect. */
export async function call(url, method = 'GET', body = undefined) {
  const options = { method, credentials: 'same-origin', redirect: 'manual' };
  if (body !== undefined) {
    options.headers = { 'content-type': 'application/json' };
    options.body = JSON.stringify(body);
  }
  try {
    const res = await fetch(url, options);
    if (res.type === 'opaqueredirect') return { status: 401, body: null };
    return { status: res.status, body: await res.json().catch(() => null) };
  } catch {
    return { status: 0, body: null };
  }
}

export const listUsers = () => call(USERS_URL);
export const addUser = (login) => call(USERS_URL, 'POST', { login });
export const changeUser = (user, change) => call(userUrl(user), 'PATCH', change);
export const deleteUser = (user) => call(userUrl(user), 'DELETE');

/** The message for a failed call. */
export function failureText({ status, body }) {
  if (status === 0) return 'You are offline. Nothing was changed.';
  if (status === 401) return 'You are signed out. Sign in again.';
  if (body?.error === 'last-admin') return LAST_ADMIN_REASON;
  return body?.message || `The server refused the change (${status}).`;
}

/** Shows the number of open requests on the Settings link; nothing for 0. */
export function setRequestCount(count) {
  const badge = document.getElementById('request-count');
  if (!badge) return;
  badge.textContent = count ? String(count) : '';
  if (count) badge.setAttribute('aria-label', `${count} open ${count === 1 ? 'request' : 'requests'}`);
  else badge.removeAttribute('aria-label');
}

/** True when Settings has something for a user: the logins, else the card of OneDrive. */
async function hasOwnSettings() {
  const logins = await call(LOGINS_URL);
  if (logins.status === 200 && logins.body?.logins) return true;
  const { status, body } = await call(ONEDRIVE_URL);
  return status === 200 && Boolean(body?.state) && body.state !== 'not-available';
}

/**
 * The Settings link of an admin, and of each user on a host with logins or OneDrive, in the header of `authLink`: in the page navigation, or before the account menu on a
 * page without one. Resolves after the number of open requests is on it. A user without access has none.
 */
export async function renderSettingsLink(principal, authLink) {
  if (!isAdmin(principal) && !(await hasOwnSettings())) return document.getElementById('settings-link')?.remove();
  document.getElementById('settings-link')?.remove();
  const link = document.createElement('a');
  link.id = 'settings-link';
  link.href = '/settings.html';
  link.textContent = 'Settings';
  if (location.pathname === '/settings.html') link.setAttribute('aria-current', 'page');
  const badge = document.createElement('span');
  badge.id = 'request-count';
  badge.className = 'queue-count';
  link.append(badge);
  const nav = authLink.closest('header')?.querySelector('.site-nav');
  if (nav) nav.append(link);
  else authLink.before(link);
  if (!isAdmin(principal)) return;
  const { status, body } = await listUsers();
  if (status === 200) setRequestCount(openRequests(body?.users ?? []).length);
}

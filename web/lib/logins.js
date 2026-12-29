// The row "Sign-in" of the Settings page (capture contract v29, "Logins of a user"): the /api/logins calls
// and the texts. No DOM here. All text is set with textContent (D21).
import { call, LOGINS_URL } from './users.js';

export const PROVIDER_NAMES = { aad: 'Microsoft', github: 'GitHub' };
const name = (provider) => PROVIDER_NAMES[provider] ?? provider;

export const readLogins = () => call(LOGINS_URL);
export const startLogin = (provider) => call(`${LOGINS_URL}/${encodeURIComponent(provider)}`, 'POST');
export const removeLogin = (provider) => call(`${LOGINS_URL}/${encodeURIComponent(provider)}`, 'DELETE');
export const readOffer = () => call(`${LOGINS_URL}/merge`);
export const acceptOffer = () => call(`${LOGINS_URL}/merge`, 'POST');
export const leaveOffer = () => call(`${LOGINS_URL}/merge`, 'DELETE');

const WANTED = 'squirrel.sign-in-again';

/** Keeps over the sign-in what the user wanted: `{ user, action, provider }`. */
export function keepWanted(wanted, storage) {
  try { (storage ?? globalThis.sessionStorage).setItem(WANTED, JSON.stringify(wanted)); } catch { /* no storage: the user starts over */ }
}

/** What `user` wanted before the sign-in, once. Null when another user signed in. */
export function takeWanted(user, storage) {
  try {
    const store = storage ?? globalThis.sessionStorage;
    const wanted = JSON.parse(store.getItem(WANTED));
    store.removeItem(WANTED);
    return wanted?.user === user ? wanted : null;
  } catch {
    return null;
  }
}

const ADDING = 'squirrel.adding-login';

/** Keeps over the visit to the provider what was started: `{ user, provider, flipped, note }`. */
export function keepAdding(adding, storage) {
  try { (storage ?? globalThis.sessionStorage).setItem(ADDING, JSON.stringify(adding)); } catch { /* no storage: the return says less */ }
}

/** The login that `user` went to add, once. */
export function takeAdding(user, storage) {
  try {
    const store = storage ?? globalThis.sessionStorage;
    const adding = JSON.parse(store.getItem(ADDING));
    store.removeItem(ADDING);
    return adding?.user === user ? adding : null;
  } catch {
    return null;
  }
}

/** Why `action` needs a new sign-in with one of `providers`, and what to choose after it. */
export function askAgainText(action, providers) {
  const button = { add: 'Connect account', merge: 'Bring together', remove: 'Remove' }[action];
  return `First sign in with ${providers.map(name).join(' or ')} again. That keeps your account safe. After that, choose ${button}.`;
}

export const SIGNED_IN_AGAIN = 'You are signed in again. One step left.';

const usedKey = (login) => `squirrel.login-used:${login.provider}:${login.addedAt}`;

export function markUsed(login, storage) {
  try { (storage ?? globalThis.localStorage).setItem(usedKey(login), '1'); } catch { /* no storage: Remove asks for a sign-in instead */ }
}

export function wasUsed(login, storage) {
  try { return (storage ?? globalThis.localStorage).getItem(usedKey(login)) === '1'; } catch { return false; }
}

/** Why Remove of `login` is off, or null. `used` says that a login signed in here, or was just added. */
export function removeBlock(login, logins, used = wasUsed) {
  const others = logins.filter((other) => other.provider !== login.provider);
  if (!others.length) return 'This is your only login, so you can not remove it. Connect another one first.';
  if (!login.removable) return 'You can not remove this login: no other login of yours can take its place now.';
  if (login.current && !others.some((other) => used(other))) return `To remove this one, sign in with ${name(others[0].provider)} once first.`;
  return null;
}

export function removeQuestion(login, logins) {
  const others = logins.filter((other) => other.provider !== login.provider).map((other) => name(other.provider));
  const again = login.current ? ` You are signed in with ${name(login.provider)} now, so you sign in again.` : '';
  return `You then sign in with ${others.join(' or ')} only. Your links stay.${again}`;
}

export function offerText({ provider, items, sameAddress }) {
  const account = `This ${name(provider)} account`;
  const question = items === 0
    ? `${account} is a user of its own here. Bring it together with yours?`
    : `${account} has ${items} ${items === 1 ? 'link' : 'links'} of its own here. Bring ${items === 1 ? 'it' : 'them'} together with yours?`;
  const same = sameAddress ? ` ${sameAddress} ${sameAddress === 1 ? 'is' : 'are'} of the same page; both stay.` : '';
  return `${question}${same} This can not be undone.`;
}

const RETURNS = {
  unchanged: 'You have this login already.',
  'not-allowed': 'That account can not be added to yours. Nothing was changed.',
  'has-provider': 'You have a login of this provider already. Nothing was changed.',
  expired: 'That took too long, so nothing was connected. Choose Connect account again.',
  failed: 'The sign-in did not work. Nothing was changed.',
};

/** What to say after the return from the provider (`?login=`), or null. `added` is the login that is new. */
export function returnText(result, added) {
  if (result === 'added') return added ? `${name(added.provider)} connected. You can sign in with both.` : null;
  return Object.hasOwn(RETURNS, result) ? RETURNS[result] : null;
}

/** What to say when the server has no offer. `added` is the offered login, when the list has it now. */
export function offerGoneText(added) {
  return added
    ? 'Your accounts are together. You can sign in with both.'
    : 'The offer has ended. Load this page again. If the account is not in your logins then, connect it again.';
}

/** What to say when an offer is refused, or when a merge failed. */
export function mergeFailure({ status, body }) {
  if (status === 0) return 'The server did not answer. Load this page again to see whether your links are together.';
  if (status === 401) return 'You are signed out. Sign in again.';
  if (body?.error === 'not-allowed') return 'That account can not be brought together with yours. Nothing was changed.';
  if (status >= 500) return 'Bringing together failed. Nothing was changed. Try again.';
  return body?.message || `The server refused the change (${status}). Nothing was changed.`;
}

// Stored settings for an admin (capture contract v15, "Settings"): the calls and the rules of the Settings page.
// No DOM here. A secret never comes back from the server and is never put into a field.
import { PROVIDER_NAMES } from './logins.js';
import { failureSentences, stepName } from './update-steps.js';
import { call } from './users.js';

export const SETTINGS_URL = '/api/settings';
export const SECRETS = new Set(['microsoft.clientSecret', 'github.clientSecret', 'claude.token', 'speech.key']);
export const STATUS_COMMAND = 'systemctl status squirrel-web squirrel-worker';
export const RESTART_LIMIT_MS = 60_000;

export const readSettings = () => call(SETTINGS_URL);
export const saveSettings = (settings) => call(SETTINGS_URL, 'PUT', { settings });
export const checkSettings = (settings) => call(`${SETTINGS_URL}/check`, 'POST', { settings });

// Export of the whole server (capture contract v21).
export const EXPORT_URL = '/api/export';
export const EXPORT_FILE_URL = `${EXPORT_URL}/file`;
export const readExport = () => call(EXPORT_URL);
export const startExport = (password) => call(EXPORT_URL, 'POST', { password });

// Update from the app (capture contract v20).
export const UPDATE_URL = '/api/update';
export const UPDATE_POLL_MS = 3000;
/** Once the server tells its step (v40), the page asks each second. */
export const UPDATE_STEP_POLL_MS = 1000;
export const UPDATE_SILENCE_MS = 5 * 60_000;
/** The most that one failed request adds to the silence: a longer gap is a device that slept, not a page that asked. */
export const UPDATE_GAP_MS = 30_000;
export const readUpdate = () => call(UPDATE_URL);
export const startUpdate = () => call(UPDATE_URL, 'POST');

export const PROXY_POLL_MS = 3000;
export const PROXY_LIMIT_MS = 13 * 60_000;

export async function checkThroughNginx({ request = fetch } = {}) {
  const { status, body } = await call(`${SETTINGS_URL}/public-check`, 'POST');
  if (status !== 200) return;
  try {
    await request(new URL(body.url).pathname, { cache: 'no-store' });
  } catch { /* nginx or the server is away: the next round tries again */ }
}

export async function followProxy(address, {
  earlier, read = readSettings, check = checkThroughNginx, now = Date.now, limit = PROXY_LIMIT_MS,
  delay = () => new Promise((resolve) => { setTimeout(resolve, PROXY_POLL_MS); }),
} = {}) {
  const end = now() + limit;
  while (now() < end) {
    const { status, body } = await read();
    if (status === 200 && body?.settings) {
      const change = body.proxyChange?.address === address && body.proxyChange.until !== earlier ? body.proxyChange : null;
      if (change?.state === 'reverted') return 'reverted';
      if (body.settings.proxyAddress?.value === address) {
        if (change?.state !== 'pending') return 'kept';
        await check();
      }
    }
    await delay();
  }
  return 'unknown';
}

/** What the section Version says for an update shape: { text, reason?, offer? }. `offer`: show the link and the button. */
export function versionView({ current, latest, available, state, message, step, steps, from }) {
  if (state === 'running') return { text: 'Updating\u2026' };
  if (state === 'failed') {
    const runs = failureSentences({ step, steps, current, from });
    const reason = step ? [`It stopped at \u201c${stepName(step === 'back' ? 'check' : step)}\u201d.`, message].filter(Boolean).join(' ') : message ?? '';
    return { text: `The update did not work. ${runs}`, reason, offer: available };
  }
  if (available) return { text: `Version ${latest} is ready`, offer: true };
  return { text: latest ? `Squirrel ${current} is up to date` : 'Could not check for a new version' };
}

/** Why a new export cannot start with this pair, as { field: 'password' | 'repeat', text }, or null. */
export function passwordProblem(password, repeat) {
  if (password.length < 12) return { field: 'password', text: 'Use at least 12 characters.' };
  if (password.length > 1024) return { field: 'password', text: 'Use at most 1024 characters.' };
  if (password !== repeat) return { field: 'repeat', text: 'The two passwords differ. Type the same one again.' };
  return null;
}

/** The size of a file for people: "12 MB". */
export function sizeText(bytes) {
  if (bytes >= 999.5e6) return `${(bytes / 1e9).toFixed(1)} GB`;
  if (bytes >= 999.5e3) return `${Math.round(bytes / 1e6)} MB`;
  return `${Math.max(1, Math.round(bytes / 1e3))} KB`;
}

/** A message of the server as a sentence that another can follow. */
export const sentence = (text) => String(text ?? '').trim().replace(/([^.!?])$/, '$1.');

/** What a field shows for its setting. Empty for a secret: the server never sends one. */
export function fieldValue(name, setting) {
  if (name === 'microsoft.accounts') return setting?.value || 'all';
  if (SECRETS.has(name) || setting?.value === undefined) return '';
  return String(setting.value);
}

/**
 * The body of a save or check: only the names whose field (`fields`: name -> text) differs from what the server has.
 * An empty secret field sends nothing. An emptied field removes a stored value (null), so the server value counts again.
 */
export function changedSettings(settings, fields) {
  const changes = {};
  for (const [name, raw] of Object.entries(fields)) {
    const text = raw.trim();
    if (text === fieldValue(name, settings[name]) || (SECRETS.has(name) && !text)) continue;
    if (!text) {
      if (settings[name]?.source === 'stored') changes[name] = null;
    } else {
      changes[name] = name === 'media.enabled' || name === 'media.screen' ? text === 'true' : text;
    }
  }
  // The speech endpoint and key are stored both or neither.
  if (changes['speech.endpoint'] === null && settings['speech.key']?.source === 'stored') changes['speech.key'] ??= null;
  return changes;
}

export function backfillText({ left, wait }) {
  if (wait?.for === 'login') return 'Older links wait for Claude to log in again';
  if (wait?.for === 'limit' && wait.until) {
    const until = new Date(wait.until);
    const day = until.toLocaleDateString('en-GB', { day: 'numeric', month: 'long' });
    return `Older links wait for Claude until ${day}, ${until.getHours()}:${String(until.getMinutes()).padStart(2, '0')}`;
  }
  return `Older links get the new version: ${left} left`;
}

const formatDate = (date) => date.toLocaleDateString('en-GB', { day: 'numeric', month: 'long', year: 'numeric' });

/** The line under a field: where its value comes from. */
export function stateText(name, setting) {
  if (!setting) return '';
  // The choice itself shows what counts when no value is set.
  if (name === 'microsoft.accounts' && setting.source === 'server' && !setting.isSet) return '';
  if (setting.source === 'stored') {
    const changed = `changed on ${formatDate(new Date(setting.updatedAt))}`;
    if (!SECRETS.has(name)) return `saved here, ${changed}`;
    return ['set', setting.last4 && `ends in ${setting.last4}`, changed].filter(Boolean).join(', ');
  }
  if (setting.isSet === null) return 'a value on the server counts';
  return setting.isSet ? 'from the server' : '';
}

/** A Claude Code token is valid for one year from the day it was saved. */
function tokenEnd(setting) {
  const end = new Date(setting.updatedAt);
  end.setUTCFullYear(end.getUTCFullYear() + 1);
  return end;
}

/** Returns the warning from 30 days before the end of the token, else ''. */
export function tokenWarning(setting, now = new Date()) {
  if (setting?.source !== 'stored') return '';
  const end = tokenEnd(setting);
  if (now >= end) return 'The token is a year old and has probably ended. Make a new one.';
  if (now < end.getTime() - 30 * 864e5) return '';
  return `The token ends around ${formatDate(end)}. Make a new one.`;
}

/** The redirect addresses to register with Microsoft and GitHub, or [] without a public address. */
export function callbackUrls(publicAddress) {
  if (!publicAddress) return [];
  const base = publicAddress.replace(/\/+$/, '');
  return [['Microsoft', `${base}/signin-oidc`], ['GitHub', `${base}/signin-github`]];
}

const sleep = (ms) => new Promise((resolve) => { setTimeout(resolve, ms); });

export async function healthy() {
  try {
    return (await fetch('/health', { cache: 'no-store', signal: AbortSignal.timeout(2000) })).ok;
  } catch {
    return false;
  }
}

/**
 * Asks for the update every 3 seconds, or each second when it tells its step, until it no longer runs. The server
 * restarts meanwhile, so a failed request is normal. `seen` gets each answer with a state, and null for a failed
 * request. `first`: what is already known. Returns the last { status, body }: 200 with the ended update, 401, 403, or 0
 * after 5 minutes of asking without an answer.
 */
export async function followUpdate({ read = readUpdate, wait = sleep, now = () => Date.now(), first = null, seen = () => {} } = {}) {
  let failedAt = null;
  let silence = 0;
  let steps = Boolean(first?.step);
  for (;;) {
    await wait(steps ? UPDATE_STEP_POLL_MS : UPDATE_POLL_MS);
    const { status, body } = await read();
    if (status === 401 || status === 403) return { status, body };
    if (status === 200 && body?.state) {
      steps ||= Boolean(body.step);
      seen(body);
      if (body.state !== 'running') return { status, body };
      failedAt = null;
      silence = 0;
    } else {
      seen(null);
      const at = now();
      if (failedAt !== null) silence += Math.min(at - failedAt, UPDATE_GAP_MS);
      failedAt = at;
      if (silence >= UPDATE_SILENCE_MS) return { status: 0, body: null };
    }
  }
}

/**
 * Asks /health every second after a save. The host still answers until it sees the change (within 5 s), so the restart
 * is done only when /health failed and then answers again (systemd waits 5 s before the start, so no poll misses it).
 * False after 60 seconds.
 */
export async function waitForRestart({ probe = healthy, wait = sleep, now = () => Date.now() } = {}) {
  const end = now() + RESTART_LIMIT_MS;
  let down = false;
  while (now() < end) {
    await wait(1000);
    const up = await probe();
    if (up && down) return true;
    down ||= !up;
  }
  return false;
}

/**
 * A waitForRestart() that can run once more: a server that stopped and answers again is back, also when it did so
 * between two waits. `down`: it is already known that the server stopped.
 */
export function restartWait({ down = false, probe = healthy, ...options } = {}) {
  let stopped = down;
  const seen = async () => {
    const up = await probe();
    stopped ||= !up;
    return up;
  };
  return async () => (stopped && await probe()) || waitForRestart({ ...options, probe: seen });
}

/** What the end of followUpdate() means for the pop-up (lib/restart-dialog.js). */
export function updateOutcome({ status, body }) {
  if (status === 401 || status === 403) return 'stop';
  return status === 0 || body?.state === 'failed' ? 'lost' : 'back';
}

export const NO_ANSWER = 'The server has not answered for 5 minutes. Load this page again later.';

// The state of each row of the page: { text, marked?, act? }. `marked`: the row needs the user, and comes first.
const count = (n, one, many) => `${n} ${n === 1 ? one : many}`;
const needs = (text) => ({ text, marked: true });

export function signInState(logins, available = []) {
  const order = ['github', 'aad'];
  const names = (providers) => [...providers].sort((a, b) => order.indexOf(a) - order.indexOf(b))
    .map((provider) => PROVIDER_NAMES[provider] ?? provider);
  const open = names(available).map((name) => `. ${name}: not connected yet`).join('');
  return { text: `${names(logins.map((login) => login.provider)).join(' and ')}${open}` };
}

const TROUBLES = {
  'signed-out': needs('Sign in again'),
  refused: needs('Sign in again'),
  full: needs('OneDrive is full'),
  busy: { text: 'OneDrive is busy' },
  'out-of-reach': { text: 'OneDrive not reachable' },
  'sign-in-refused': needs('Sign-in was refused'),
  'sign-in-expired': needs('Code ran out'),
};

export function obsidianState({ state, notes, lastSyncedAt, trouble, progress }) {
  if (state === 'not-available') return { text: 'Not available' };
  if (state === 'signing-in') return { text: 'Waiting for Microsoft' };
  if (trouble) return TROUBLES[trouble.code] ?? needs('Something went wrong');
  if (state !== 'connected') return { text: 'Not connected' };
  if (progress) return { text: `Writing: ${progress.done} of ${progress.total}` };
  const { written = 0, waiting = 0 } = notes ?? {};
  if (waiting > 0) return { text: `Writing: ${written} of ${written + waiting}` };
  if (!lastSyncedAt) return { text: 'Writing first notes' };
  return { text: `${count(written, 'note', 'notes')}, up to date` };
}

export function versionState({ current, latest, available, state }) {
  if (state === 'running') return { text: 'Updating\u2026' };
  if (state === 'failed') return needs('Update failed');
  if (available) return { text: `Update to ${latest}`, marked: true, act: true };
  return { text: current ?? '' };
}

export function peopleState(users) {
  const requests = users.filter((user) => user.status === 'requested').length;
  if (requests) return needs(count(requests, 'request', 'requests'));
  return { text: count(users.filter((user) => user.status !== 'declined').length, 'person', 'people') };
}

export function claudeState(setting, now = new Date()) {
  if (!setting) return { text: '' };
  if (setting.source === 'stored') {
    const end = tokenEnd(setting);
    if (now >= end) return needs('Token ended');
    if (tokenWarning(setting, now)) return needs('Token ends soon');
    return { text: `Valid until ${end.toLocaleDateString('en-GB', { month: 'short', year: 'numeric' })}` };
  }
  if (setting.isSet === false) return needs('Token missing');
  return { text: setting.isSet ? 'From the server' : 'Not known' };
}

export function addressState(setting) {
  if (!setting) return { text: '' };
  if (!setting.value) return needs('Address missing');
  try {
    return { text: new URL(setting.value).host };
  } catch {
    return { text: setting.value };
  }
}

/** A server value of the media switch comes without `value`: `effective` says what the worker runs with. */
export function mediaState(setting) {
  const on = setting?.value ?? setting?.effective;
  if (on !== undefined) return { text: String(on) === 'true' ? 'On' : 'Off' };
  return { text: setting?.isSet === false ? 'Off' : 'Not known' };
}

export function exportState(state) {
  return state === 'ready' ? needs('File ready') : { text: '' };
}

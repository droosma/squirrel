// Stored settings for an admin (capture contract v15, "Settings"): the calls and the rules of the Settings page.
// No DOM here. A secret never comes back from the server and is never put into a field.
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
      changes[name] = name === 'media.enabled' ? text === 'true' : text;
    }
  }
  // The speech endpoint and key are stored both or neither.
  if (changes['speech.endpoint'] === null && settings['speech.key']?.source === 'stored') changes['speech.key'] ??= null;
  return changes;
}

const formatDate = (date) => date.toLocaleDateString('en-GB', { day: 'numeric', month: 'long', year: 'numeric' });

/** The line under a field: where its value comes from. */
export function stateText(name, setting) {
  if (!setting) return '';
  if (setting.source === 'stored') {
    const changed = `changed on ${formatDate(new Date(setting.updatedAt))}`;
    if (!SECRETS.has(name)) return `saved here, ${changed}`;
    return ['set', setting.last4 && `ends in ${setting.last4}`, changed].filter(Boolean).join(', ');
  }
  if (setting.isSet === null) return 'not saved here; a value on the server counts';
  return setting.isSet ? 'set on the server' : 'not set';
}

/** A Claude Code token is valid for one year. Returns the warning from 30 days before that, else ''. */
export function tokenWarning(setting, now = new Date()) {
  if (setting?.source !== 'stored') return '';
  const end = new Date(setting.updatedAt);
  end.setUTCFullYear(end.getUTCFullYear() + 1);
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

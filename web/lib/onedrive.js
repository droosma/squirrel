// The card "Obsidian in OneDrive" of the Settings page (capture contract v28): the calls and the words. No DOM here.
import { call, ONEDRIVE_URL } from './users.js';

export const SIGN_IN_POLL_MS = 3000;
export const WRITING_POLL_MS = 3000;
export const IDLE_POLL_MS = 30_000;
export const GUIDE_URL = 'https://github.com/droosma/squirrel/blob/main/deploy/proxmox/README.md#onedrive';

export const readOneDrive = () => call(ONEDRIVE_URL);
export const pollSignIn = () => call(`${ONEDRIVE_URL}/connect`);
export const connectOneDrive = () => call(`${ONEDRIVE_URL}/connect`, 'POST');
export const disconnectOneDrive = () => call(ONEDRIVE_URL, 'DELETE');
export const writeNotes = () => call(`${ONEDRIVE_URL}/sync`, 'POST');

const ADVICE = {
  'signed-out': 'Press Connect again and sign in at Microsoft.',
  refused: 'Press Connect again and sign in at Microsoft.',
  full: 'Delete files you no longer need in OneDrive, or get more storage. Then press Write now.',
  busy: 'You have nothing to do. Look again later.',
  'out-of-reach': 'You have nothing to do. Look again later.',
  'sign-in-refused': 'To try again, connect and allow Squirrel at Microsoft.',
  'sign-in-expired': 'Connect again for a new code, and enter it soon.',
};

export const troubleAdvice = (code) => ADVICE[code] ?? 'Try again later.';

/** A failed sign-in or a stopped connection: only a new sign-in helps. */
export const needsSignIn = (code) => ['signed-out', 'refused', 'sign-in-refused', 'sign-in-expired'].includes(code);

/** Writing is refused (409) while the connection is stopped. */
export const canWrite = (code) => !['signed-out', 'refused'].includes(code);

/** The code letter by letter, so a screen reader does not read it as a word. */
export const spelled = (code) => [...code].map((c) => (c === '-' ? 'dash' : c)).join(' ');

export function sinceText(at, now = new Date()) {
  const date = new Date(at);
  const time = date.toLocaleTimeString('en-GB', { hour: '2-digit', minute: '2-digit' });
  if (date.toDateString() === now.toDateString()) return time;
  return `${date.toLocaleDateString('en-GB', { day: 'numeric', month: 'long' })}, ${time}`;
}

export function notesText({ notes, lastSyncedAt, trouble }, now = new Date()) {
  const { written = 0, waiting = 0 } = notes ?? {};
  const count = written === 1 ? '1 note' : `${written} notes`;
  if (waiting > 0) {
    const total = written + waiting;
    return trouble ? `${written} of ${total} notes written` : `Writing: ${written} of ${total}`;
  }
  if (lastSyncedAt && !trouble) return `${count}, up to date since ${sinceText(lastSyncedAt, now)}`;
  if (lastSyncedAt) return `${count}, last up to date at ${sinceText(lastSyncedAt, now)}`;
  return trouble ? `${count} written` : 'Writing your first notes\u2026';
}

/** How long until the page asks again, or null when nothing can change by itself. */
export function pollDelay({ state, notes, lastSyncedAt, trouble }) {
  if (state === 'signing-in') return SIGN_IN_POLL_MS;
  if (state !== 'connected' || !canWrite(trouble?.code)) return null;
  return !trouble && (notes?.waiting > 0 || !lastSyncedAt) ? WRITING_POLL_MS : IDLE_POLL_MS;
}

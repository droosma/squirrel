// The row "Obsidian" of the Settings page (capture contract v28, v37): the calls and the words. No DOM here.
import { call, ONEDRIVE_URL } from './users.js';

export const SIGN_IN_POLL_MS = 3000;
export const WRITING_POLL_MS = 3000;
export const IDLE_POLL_MS = 30_000;
export const PROGRESS_POLL_MS = 2000;
export const SQUIRREL_NOTES = 10;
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
export function pollDelay({ state, notes, lastSyncedAt, trouble, progress }) {
  if (state === 'signing-in') return SIGN_IN_POLL_MS;
  if (state !== 'connected' || !canWrite(trouble?.code)) return null;
  if (progress) return PROGRESS_POLL_MS;
  return !trouble && (notes?.waiting > 0 || !lastSyncedAt) ? WRITING_POLL_MS : IDLE_POLL_MS;
}

function secondsLeft(since, done, total, now) {
  const elapsed = (now - since.at) / 1000;
  const written = done - since.done;
  if (elapsed < 4 || written < 1) return null;
  const left = ((total - done) * elapsed) / written;
  return left > 30 ? left : null;
}

export function followRun(before, shape, now) {
  if (shape?.state !== 'connected') return null;
  const { account, progress, trouble, notes, lastSyncedAt, folderUrl } = shape;
  const last = before?.account === account ? before : null;
  const going = last && last.kind !== 'end' ? last : null;
  if (progress) {
    const countsAnew = going?.kind === 'stopped' && progress.done < going.done;
    const done = countsAnew ? progress.done : Math.max(progress.done, going?.done ?? 0);
    const total = Math.max(progress.total, done);
    const since = going?.kind === 'writing' ? going.since : { at: now, done: progress.done };
    return {
      kind: 'writing', account, done, total, since,
      current: progress.current,
      synced: going ? going.synced : lastSyncedAt,
      shown: Math.max(total ? done / total : 0, going?.shown ?? 0),
      most: Math.max(total, going?.most ?? 0),
      left: secondsLeft(since, done, total, now),
    };
  }
  if (!going) return last && afterEnd(last, shape);
  if (!trouble && !notes?.waiting && lastSyncedAt && lastSyncedAt !== going.synced) {
    return { kind: 'end', account, written: notes?.written ?? 0, most: going.most, folderUrl: folderUrl ?? null };
  }
  return { ...going, kind: 'stopped', current: null, left: null };
}

function afterEnd(end, { notes, trouble, folderUrl }) {
  if (trouble || notes?.waiting > 0) return null;
  const written = notes?.written ?? 0;
  const address = folderUrl ?? null;
  return written === end.written && address === end.folderUrl ? end : { ...end, written, folderUrl: address };
}

export function leftText(seconds) {
  const minutes = Math.max(1, Math.round(seconds / 60));
  return `About ${minutes === 1 ? '1 minute' : `${minutes} minutes`} left`;
}

export const endText = (written) => (written === 1 ? '1 note is in your OneDrive' : `${written} notes are in your OneDrive`);

export function heardText(run) {
  if (run?.kind === 'end') return `${endText(run.written)}.`;
  if (run?.kind !== 'writing') return null;
  const quarter = Math.min(3, Math.floor(run.shown * 4));
  return quarter ? `${quarter * 25} percent of your notes written.` : 'Squirrel writes your notes to your OneDrive.';
}

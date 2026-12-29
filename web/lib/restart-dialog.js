// The pop-up while the page waits for a restart or an update of the server (#1134). Every such wait goes through
// whileRestarting(). The pictures load with the page: the server cannot give them while it restarts.
import { ART_NUMBER } from './art-cache.js';

export const WAITING_TITLE = 'Waiting for Squirrel to be back';
export const WAITING_NOTE = 'This takes up to a minute. Your links are safe.';
const BACK_MS = 1000;
const STATES = ['holding', 'stashed', 'stuck'];
const pictures = new Map();

const still = () => matchMedia('(prefers-reduced-motion: reduce)').matches;

function picture(state) {
  const src = `/art/${ART_NUMBER}/${state}${still() ? '-still' : ''}.webp`;
  let entry = pictures.get(src);
  if (!entry) {
    const img = new Image(224, 172);
    img.alt = '';
    entry = { img, ok: false };
    img.addEventListener('load', () => { entry.ok = true; });
    img.addEventListener('error', () => pictures.delete(src));
    img.src = src;
    pictures.set(src, entry);
  }
  return entry;
}

const loadPictures = () => STATES.forEach(picture);
loadPictures();

const el = (tag, className, value) => {
  const node = document.createElement(tag);
  if (className) node.className = className;
  if (value !== undefined) node.textContent = value;
  return node;
};

/** Gives the focus back to the element that has it now, when it is lost, for example on a disabled button. */
export function keepFocus() {
  const at = document.activeElement;
  return () => {
    if (document.activeElement === document.body && at?.checkVisibility()) at.focus();
  };
}

/**
 * Opens the pop-up, runs `wait` and returns its result when the pop-up is closed again.
 * `outcome(result)`: 'back', 'lost' (the pop-up says `lost(result)` and offers Try again, which runs `wait` once more,
 * and Close; with `retry: false` in it, only Close) or 'stop' (close at once: the caller says why). `leaves`: the page goes away next, so no "is back".
 */
export async function whileRestarting(wait, {
  title = WAITING_TITLE, note = WAITING_NOTE, lost, outcome = (result) => (result ? 'back' : 'lost'), leaves = false,
}) {
  loadPictures();
  const dialog = el('dialog', 'token-dialog restart-dialog');
  dialog.tabIndex = -1;
  dialog.setAttribute('aria-labelledby', 'restart-title');
  dialog.setAttribute('aria-describedby', 'restart-text');
  const art = el('div', 'restart-art');
  art.setAttribute('aria-hidden', 'true');
  const words = el('div');
  words.setAttribute('role', 'status');
  words.setAttribute('aria-atomic', 'true');
  const heading = el('h2');
  heading.id = 'restart-title';
  const text = el('p');
  text.id = 'restart-text';
  words.append(heading, text);
  const seconds = el('p', 'meta restart-seconds');
  seconds.setAttribute('aria-hidden', 'true');
  const actions = el('div', 'actions');
  const retry = el('button', '', 'Try again');
  const close = el('button', 'secondary', 'Close');
  retry.type = 'button';
  close.type = 'button';
  actions.append(retry, close);
  dialog.append(art, words, seconds, actions);

  let waiting = true;
  let done = false;
  let shown;
  const show = (state, headline, line, { again = true } = {}) => {
    shown = state;
    const { img, ok } = picture(state);
    art.replaceChildren(...(ok ? [img] : []));
    if (!ok) img.addEventListener('load', () => { if (shown === state) art.replaceChildren(img); }, { once: true });
    retry.hidden = !again;
    heading.textContent = headline;
    text.textContent = line;
    actions.hidden = state !== 'stuck';
    seconds.hidden = state !== 'holding';
  };
  // While it waits, no key or tap closes it. A browser can still close it, for example with a second back gesture.
  dialog.addEventListener('keydown', (event) => { if (waiting && event.key === 'Escape') event.preventDefault(); });
  dialog.addEventListener('cancel', (event) => { if (waiting) event.preventDefault(); });
  dialog.addEventListener('close', () => { if (waiting && !done) dialog.showModal(); });
  document.body.append(dialog);

  let clock;
  try {
    for (;;) {
      waiting = true;
      const from = Date.now();
      const tick = () => { seconds.textContent = `${Math.floor((Date.now() - from) / 1000)} s`; };
      show('holding', title, note);
      tick();
      clock = setInterval(tick, 250);
      if (!dialog.open) dialog.showModal();
      dialog.focus();
      const result = await wait();
      clearInterval(clock);
      const end = outcome(result);
      if (end === 'back' && !leaves) {
        show('stashed', 'Squirrel is back', '');
        await new Promise((resolve) => { setTimeout(resolve, BACK_MS); });
      }
      if (end !== 'lost') return result;
      waiting = false;
      const said = lost(result);
      show('stuck', said.title ?? 'Squirrel is not back', said.text, { again: said.retry });
      (retry.hidden ? close : retry).focus();
      const again = await new Promise((resolve) => {
        retry.onclick = () => resolve(true);
        close.onclick = () => resolve(false);
        dialog.onclose = () => resolve(false);
      });
      dialog.onclose = null;
      if (!again) return result;
    }
  } finally {
    done = true;
    clearInterval(clock);
    dialog.close();
    dialog.remove();
  }
}

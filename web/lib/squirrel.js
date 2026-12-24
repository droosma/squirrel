// The squirrel mascot. Decoration only: the text next to it carries the meaning.
// The pictures are files in web/art/<number>/: an animation per state, and a still for reduced motion.
import { ART_NUMBER } from './art-cache.js';

export const VOICE = {
  holding: 'Got it. Waiting its turn.',
  burying: 'Burying it for later…',
  stashed: 'Stashed. Dig it up any time.',
  stuck: 'Couldn’t crack this one.',
};

const STUCK = new Set(['failed', 'needs-extractor', 'blocked-auth', 'blocked-quota']);

export function squirrelFor(status) {
  if (status === 'captured') return 'holding';
  if (status === 'processing') return 'burying';
  return STUCK.has(status) ? 'stuck' : null;
}

// Pictures of a stashed row so far. Its animation plays once, so each new picture needs a new address to start again.
let plays = 0;

// still: the picture without movement, for a row that did not change while it was on screen.
export function squirrelArt(doc, state, width, { still = false } = {}) {
  if (!Object.hasOwn(VOICE, state)) throw new Error(`Unknown squirrel state: ${state}`);
  const picture = doc.createElement('picture');
  picture.setAttribute('class', `squirrel squirrel-${state}`);
  picture.setAttribute('aria-hidden', 'true');
  const source = doc.createElement('source');
  source.setAttribute('media', '(prefers-reduced-motion: reduce)');
  source.setAttribute('srcset', `/art/${ART_NUMBER}/${state}-still.webp`);
  const img = doc.createElement('img');
  img.setAttribute('alt', '');
  img.setAttribute('width', String(width));
  img.setAttribute('height', String(Math.round(width * 345 / 448)));
  picture.appendChild(source);
  picture.appendChild(img);
  // Last: an img that gets its address before it is next to the source loads the animation also with reduced motion.
  img.setAttribute('src', still ? source.getAttribute('srcset') : `/art/${ART_NUMBER}/${state}.webp${state === 'stashed' ? `?${++plays}` : ''}`);
  return picture;
}

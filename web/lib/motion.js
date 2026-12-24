// The movements of the cards (#702, timings and curves of the prototype of D139): a new card lands, a finished card
// shows its tags and summary, a failed card shakes, the running row of a finished card closes, an archived card flies into
// the satchel of the squirrel.
// Each movement resolves to true when it ran, and to false when it did not: reduced motion, a hidden page, more than
// MAX_MOVING cards at the same time, or (tuck) a squirrel out of sight. Web Animations only, so no inline style stays.
import { CLOSE_MS, COLLAPSE_MS, fadeMs, FLY_MS, HOP_MS, LAND_MS, LEAVES_AT_MS, POP_MS, SHAKE_MS, UNFOLD_MS } from './remove-item.js';

export const MAX_MOVING = 3;
const LEAVES = 12;
const moving = new Map(); // card -> number of its running movements

const still = () => document.hidden || matchMedia('(prefers-reduced-motion: reduce)').matches;
const done = (animation) => animation.finished.catch(() => {}); // a cancelled animation is over too

async function move(li, run) {
  if (still() || (!moving.has(li) && moving.size >= MAX_MOVING)) return false;
  moving.set(li, (moving.get(li) ?? 0) + 1);
  try {
    await run();
  } finally {
    const left = moving.get(li) - 1;
    if (left) moving.set(li, left);
    else moving.delete(li);
  }
  return true;
}

// Leaves fly up where the card hits the list. The class shows nothing until the animation starts.
function leaves(li) {
  const width = li.offsetWidth;
  return Array.from({ length: LEAVES }, (_, i) => {
    const leaf = document.createElement('span');
    leaf.className = i % 3 ? 'puff' : 'puff b';
    leaf.setAttribute('aria-hidden', 'true');
    leaf.style.left = `${(width * (i + 0.5)) / LEAVES}px`;
    li.append(leaf);
    const dx = (i - 5.5) * 9;
    const up = 26 + ((i * 17) % 34);
    return done(leaf.animate([
      { transform: 'translate(0, 0) rotate(0deg)', opacity: 1 },
      { transform: `translate(${dx}px, ${-up}px) rotate(${dx * 7}deg)`, opacity: 1, offset: 0.45, easing: 'ease-in' },
      { transform: `translate(${dx * 1.7}px, 22px) rotate(${dx * 13}deg)`, opacity: 0 },
    ], { delay: LEAVES_AT_MS, duration: 900 + ((i * 70) % 300), easing: 'ease-out' })).then(() => leaf.remove());
  });
}

/** Starts the fade of a card that leaves its list (.item.removing). Returns its length in ms, 0 with reduced motion. */
export function fadeOut(li) {
  const ms = fadeMs(matchMedia('(prefers-reduced-motion: reduce)').matches);
  li.style.maxHeight = `${li.scrollHeight}px`; // max-height needs a start value to animate from
  li.getBoundingClientRect();
  li.classList.add('removing');
  return ms;
}

/** A new card drops into the list with a small bounce and a puff of leaves. */
export function land(li) {
  return move(li, () => {
    const room = `${-(li.offsetHeight + 14)}px`; // the cards below slide down to make room
    const drop = li.animate([
      { marginBottom: room, transform: 'translateY(-120px) rotate(-5deg) scale(1.05)', opacity: 0, zIndex: 2 },
      { opacity: 1, offset: 0.35 },
      { marginBottom: '0px', transform: 'translateY(0) rotate(1.2deg) scale(1.02, 0.96)', offset: 0.62 },
      { marginBottom: '0px', transform: 'translateY(-7px) rotate(-0.6deg)', offset: 0.8 },
      { marginBottom: '0px', transform: 'none', zIndex: 2 },
    ], { duration: LAND_MS, easing: 'cubic-bezier(.35, 0, .6, 1)' });
    return Promise.all([done(drop), ...leaves(li)]);
  });
}

/** A finished card: its tags pop one after the other and its summary unfolds. */
export function settle(li) {
  return move(li, () => {
    const tags = [...li.querySelectorAll('.item-tags > *, .item-suggestions > *')].map((tag, i) => tag.animate(
      [{ transform: 'scale(0) rotate(-14deg)' }, { transform: 'none' }],
      // From the fifth tag on they pop together, so a long row does not take longer.
      { delay: 250 + Math.min(i, 4) * 90, duration: POP_MS, easing: 'cubic-bezier(.3, 1.7, .5, 1)', fill: 'backwards' },
    ));
    const summary = li.querySelector(':scope > p.summary');
    const unfold = summary && summary.animate(
      [{ height: '0px', overflow: 'hidden' }, { height: `${summary.offsetHeight}px`, overflow: 'hidden' }],
      { duration: UNFOLD_MS, easing: 'cubic-bezier(.2, .9, .3, 1)' },
    );
    return Promise.all([...tags, ...(unfold ? [unfold] : [])].map(done));
  });
}

const hop = (mate) => mate.animate([
  { transform: 'none' },
  { transform: 'scale(1.06, 0.9)', offset: 0.18 },
  { transform: 'translateY(-16px) scale(0.96, 1.07)', offset: 0.48 },
  { transform: 'scale(1.05, 0.93)', offset: 0.76 },
  { transform: 'none' },
], { duration: HOP_MS, easing: 'ease-in-out' });

/** A finished link: the squirrel in `mate` hops. The hop is on `mate`, so a new picture inside it does not end it. */
export function cheer(mate) {
  if (mate && !still()) hop(mate);
}

/** A card whose link failed shakes its head. */
export function shake(li) {
  return move(li, () => done(li.animate(
    [0, -7, 6, -4, 3, 0].map((x) => ({ transform: `translateX(${x}px)` })),
    { duration: SHAKE_MS },
  )));
}

/**
 * The running row `row` of the card `li` fades and then closes its height. The row stays closed (the animation holds its
 * end), so the caller removes it at once, whether or not it moved.
 */
export function closeRow(li, row) {
  return move(li, () => {
    const height = `${row.offsetHeight}px`;
    const gap = parseFloat(getComputedStyle(li).rowGap) || 0; // the gap above the closed row goes too
    return done(row.animate([
      { height, opacity: 1, overflow: 'hidden' },
      { height, opacity: 0, overflow: 'hidden', offset: 0.4 },
      { height: '0px', opacity: 0, overflow: 'hidden', marginTop: '0px', marginBottom: `${-gap}px` },
    ], { duration: CLOSE_MS, easing: 'ease-in-out', fill: 'forwards' }));
  });
}

/**
 * An archived card flies into the satchel of the squirrel in `mate`, closes its gap, and the squirrel hops.
 * The card stays gone (the animations hold their end), so the caller removes it at once when this resolves to true.
 */
export async function tuck(li, mate) {
  const squirrel = mate?.querySelector('picture');
  if (!squirrel) return false;
  const to = squirrel.getBoundingClientRect();
  const x = to.left + to.width * 0.43; // the satchel in the picture
  const y = to.top + to.height * 0.6;
  if (to.width === 0 || y < 0 || y > innerHeight) return false; // out of sight
  return move(li, async () => {
    const from = li.getBoundingClientRect();
    const dx = x - (from.left + from.width / 2);
    const dy = y - from.top;
    await done(li.animate([
      { transform: 'none', zIndex: 9 },
      { transform: 'scale(1.03) rotate(1deg)', offset: 0.16 },
      { transform: `translate(${dx * 0.45}px, ${Math.min(dy, -60) - 34}px) scale(.42) rotate(-9deg)`, offset: 0.62 },
      { transform: `translate(${dx}px, ${dy}px) scale(.05) rotate(-24deg)`, opacity: 0.9, zIndex: 9 },
    ], { duration: FLY_MS, easing: 'cubic-bezier(.5, 0, .4, 1)', fill: 'forwards' }));
    hop(squirrel);
    await done(li.animate([
      { height: `${from.height}px`, minHeight: '0px', marginBottom: '0px', opacity: 0, overflow: 'hidden' },
      { height: '0px', minHeight: '0px', marginBottom: '-0.75rem', paddingTop: '0px', paddingBottom: '0px', borderWidth: '0px', opacity: 0, overflow: 'hidden' },
    ], { duration: COLLAPSE_MS, easing: 'ease-out', fill: 'forwards' }));
  });
}

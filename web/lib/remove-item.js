// Timing and focus rules for an item that leaves the list after a delete, archive or unarchive.
// No DOM access, so node --test can load this file.
// The item shows a short status ("Deleted.", "Archived.", "Restored.") for SHOW_MS, then fades out (FADE_MS) and leaves the DOM.
// An archived item flies into the satchel instead, when lib/motion.js can show it.

export const SHOW_MS = 2500;
export const FADE_MS = 300;

// The movements of lib/motion.js. An archived item flies (FLY_MS), then its gap closes (COLLAPSE_MS) instead of the fade.
export const LAND_MS = 760;
export const LEAVES_AT_MS = 460; // the card touches the list
export const POP_MS = 450;
export const UNFOLD_MS = 550;
export const FLY_MS = 640;
export const COLLAPSE_MS = 300;
export const HOP_MS = 560;
export const SHAKE_MS = 420;
export const CLOSE_MS = 520; // the running row of a finished card

/** The fade length in ms. No animation when the user asks for reduced motion. */
export function fadeMs(reducedMotion) {
  return reducedMotion ? 0 : FADE_MS;
}

/** Where focus goes when an item leaves the list: the next item, else the previous item, else the list heading. */
export function focusTarget({ next, previous, heading }) {
  return next ?? previous ?? heading;
}

/** True when an item with this archived state belongs in the "Show" filter ('false' = Active, 'true' = Archived, 'all'). */
export function matchesArchived(filter, archived) {
  return filter === 'all' || (filter === 'true') === archived;
}

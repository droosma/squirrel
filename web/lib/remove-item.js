// Timing and focus rules for an item that leaves the list after a delete, archive or unarchive.
// No DOM access, so node --test can load this file.
// The item shows a short status ("Deleted.", "Archived.", "Restored.") for SHOW_MS, then fades out (FADE_MS) and leaves the DOM.

export const SHOW_MS = 2500;
export const FADE_MS = 300;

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

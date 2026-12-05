// What the note page does after a save. No DOM access of its own, so node --test can load this file.
// - Opened by a share (note.html?id=<id>&from=share): close the window, so Android returns to the app the user shared from.
//   A browser can block the close (a normal tab, a desktop window): then the page shows a confirmation.
// - Opened from the list: go back to the list.

export const FROM_SHARE = 'share';
export const LIST_URL = '/index.html';
export const CLOSE_CHECK_MS = 400;

/** 'close' when the share target opened the page, else 'list'. search: location.search. */
export function afterSaveAction(search) {
  return new URLSearchParams(search).get('from') === FROM_SHARE ? 'close' : 'list';
}

/**
 * Leaves the note page. Call it only after the record is committed to IndexedDB and the sync is queued.
 * win: { close(), closed, location: { replace(url) } }.
 * Resolves with 'list', 'closed', or 'confirm' (the close was blocked and showConfirmation ran).
 */
export function leaveAfterSave(action, { win, showConfirmation, delayMs = CLOSE_CHECK_MS }) {
  if (action === 'list') {
    win.location.replace(LIST_URL);
    return Promise.resolve('list');
  }
  win.close();
  return new Promise((resolve) => {
    setTimeout(() => {
      if (win.closed) {
        resolve('closed');
        return;
      }
      showConfirmation();
      resolve('confirm');
    }, delayMs);
  });
}

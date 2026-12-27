// App updates (D44). The service worker of a new version waits. This page decides when it takes over:
// - at once when the page is hidden, or when the user has not tapped, clicked or typed since the page load;
// - else a bar "A new version of Squirrel is ready." with a Reload button. If the user ignores it, the next
//   switch-away updates.
// Then the page reloads once on controllerchange. Drafts (lib/draft.js) keep typed input over the reload.

export const CHECK_INTERVAL_MS = 15 * 60 * 1000;
export const MIN_CHECK_GAP_MS = 60 * 1000;
const INTERACTIONS = ['pointerdown', 'keydown', 'input'];
/** The waits before each nudge of activate(). Few and spaced, so the nudges cannot keep the old worker running. */
export const NUDGE_DELAYS_MS = [1000, 2000, 4000, 8000];

/**
 * What to do with the waiting worker: 'now' (activate and reload), 'prompt' (show the Update ready bar)
 * or 'not-yet' (no new version is waiting).
 */
export function updateAction({ waiting, hidden, interacted }) {
  if (!waiting) return 'not-yet';
  return hidden || !interacted ? 'now' : 'prompt';
}

/**
 * Tells the waiting worker to take over. Chromium then stops the old worker and checks again only when that one stops
 * or ends an event. A page request that arrives while it stops starts it again, and the switch can then wait about
 * 30 s (#791). So while the new worker still waits, the old one gets a message it ignores: a new event that ends.
 */
export function activate(registration, delays = NUDGE_DELAYS_MS) {
  const worker = registration.waiting;
  if (!worker) return;
  worker.postMessage({ type: 'SKIP_WAITING' });
  const nudge = ([delay, ...rest]) => {
    if (delay === undefined) return;
    setTimeout(() => {
      if (registration.waiting !== worker) return;
      registration.active?.postMessage({ type: 'nudge' });
      nudge(rest);
    }, delay);
  };
  nudge(delays);
}

/**
 * Asks for a new version, at most once in MIN_CHECK_GAP_MS. A call inside that time is not dropped: it runs when the
 * time ends, so an app that comes back just after a check still asks within one minute. A failed check is silent.
 */
export function updateChecker(update, now = () => performance.now()) {
  let last = -Infinity;
  let later = null;
  const run = () => {
    clearTimeout(later);
    later = null;
    last = now();
    update().catch(() => {}); // offline or busy: the next check tries again
  };
  return () => {
    const wait = last + MIN_CHECK_GAP_MS - now();
    if (wait <= 0) run();
    else later ??= setTimeout(run, wait);
  };
}

/** Appends the Update ready bar (one at most). Text is static; styles are in app.css (CSP). */
function showUpdateBar(onReload) {
  if (document.querySelector('.update-bar')) return;
  const bar = document.createElement('div');
  bar.className = 'update-bar';
  bar.setAttribute('role', 'status');
  const text = document.createElement('span');
  text.textContent = 'A new version of Squirrel is ready.';
  const button = document.createElement('button');
  button.type = 'button';
  button.textContent = 'Reload';
  button.addEventListener('click', onReload);
  bar.append(text, button);
  document.body.append(bar);
}

/**
 * Checks for updates on open, when the app comes back (visible, focus, online) and each CHECK_INTERVAL_MS while visible.
 * Activates a waiting worker as updateAction() says. beforeReload runs before the reload (for example to flush drafts).
 * Call it at page start with the register() promise, so no early interaction is missed.
 * Resolves to true when it activates a new version at startup: the page then sends nothing to the old worker
 * (see NETWORK_ROUTES in sw.js) and reloads on controllerchange.
 */
export async function watchForUpdates(registered, { beforeReload = async () => {} } = {}) {
  const sw = navigator.serviceWorker;
  let interacted = false;
  let controlled = Boolean(sw.controller);
  let reloading = false;

  for (const type of INTERACTIONS) {
    window.addEventListener(type, () => { interacted = true; }, { capture: true, passive: true });
  }

  sw.addEventListener('controllerchange', async () => {
    // The first install takes an uncontrolled page (clients.claim). Nothing changed for the page: no reload.
    if (!controlled) {
      controlled = true;
      return;
    }
    if (reloading) return; // one reload per page load: no reload loop
    reloading = true;
    await beforeReload();
    location.reload();
  });

  const registration = await registered;

  const check = updateChecker(() => registration.update());

  function consider() {
    const action = updateAction({
      waiting: Boolean(registration.waiting),
      hidden: document.visibilityState === 'hidden',
      interacted,
    });
    if (action === 'now') activate(registration);
    if (action === 'prompt') {
      showUpdateBar(async () => {
        await beforeReload();
        activate(registration);
      });
    }
    return action === 'now';
  }

  // A worker can already be installing when register() resolves (the browser checks on navigation too).
  const track = (worker) => worker?.addEventListener('statechange', () => {
    if (worker.state === 'installed') consider();
  });
  track(registration.installing);
  registration.addEventListener('updatefound', () => track(registration.installing));

  document.addEventListener('visibilitychange', () => {
    if (document.visibilityState === 'visible') check();
    else consider();
  });
  window.addEventListener('focus', check);
  window.addEventListener('online', check);
  setInterval(() => {
    if (document.visibilityState === 'visible') check();
  }, CHECK_INTERVAL_MS);

  const activating = consider();
  registration.update().catch(() => {}); // the check on open does not count for the limit: a deploy right after it is found
  return activating;
}

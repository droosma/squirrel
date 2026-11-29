// App updates (D44). The service worker of a new version waits. This page decides when it takes over:
// - at startup: a new version is ready within STARTUP_WINDOW_MS of the page load and the user did nothing yet;
// - else when the page becomes hidden (the user switched away).
// Then the page reloads once on controllerchange. No prompt. Drafts (lib/draft.js) keep typed input over the reload.

export const STARTUP_WINDOW_MS = 2000;
export const CHECK_INTERVAL_MS = 60 * 60 * 1000;
const INTERACTIONS = ['pointerdown', 'keydown', 'input'];

/**
 * What to do with the waiting worker: 'now' (activate and reload), 'on-hide' (wait until the page is hidden)
 * or 'not-yet' (no new version is waiting).
 */
export function updateAction({ waiting, hidden, interacted, sinceLoadMs }) {
  if (!waiting) return 'not-yet';
  if (hidden) return 'now';
  if (!interacted && sinceLoadMs <= STARTUP_WINDOW_MS) return 'now';
  return 'on-hide';
}

/**
 * Checks for updates on open, when the page becomes visible again and hourly while visible.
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

  const check = () => registration.update().catch(() => {}); // offline or busy: the next check tries again

  function consider() {
    const action = updateAction({
      waiting: Boolean(registration.waiting),
      hidden: document.visibilityState === 'hidden',
      interacted,
      sinceLoadMs: performance.now(),
    });
    if (action === 'now') registration.waiting.postMessage({ type: 'SKIP_WAITING' });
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
  setInterval(() => {
    if (document.visibilityState === 'visible') check();
  }, CHECK_INTERVAL_MS);

  const activating = consider();
  check();
  return activating;
}

// App updates (D44). The service worker of a new version waits. This page decides when it takes over:
// - at once when the page is hidden, or when the user has not tapped, clicked or typed since the page load;
// - else a bar "A new version of Squirrel is ready." with a Reload button. If the user ignores it, the next
//   switch-away updates.
// Then the page reloads once on controllerchange. Drafts (lib/draft.js) keep typed input over the reload.

export const CHECK_INTERVAL_MS = 60 * 60 * 1000;
const INTERACTIONS = ['pointerdown', 'keydown', 'input'];

/**
 * What to do with the waiting worker: 'now' (activate and reload), 'prompt' (show the Update ready bar)
 * or 'not-yet' (no new version is waiting).
 */
export function updateAction({ waiting, hidden, interacted }) {
  if (!waiting) return 'not-yet';
  return hidden || !interacted ? 'now' : 'prompt';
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
    });
    if (action === 'now') registration.waiting.postMessage({ type: 'SKIP_WAITING' });
    if (action === 'prompt') {
      showUpdateBar(async () => {
        await beforeReload();
        registration.waiting?.postMessage({ type: 'SKIP_WAITING' });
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
  setInterval(() => {
    if (document.visibilityState === 'visible') check();
  }, CHECK_INTERVAL_MS);

  const activating = consider();
  check();
  return activating;
}

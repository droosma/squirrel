// Options page: the Squirrel server address, plus the host permission for it.
import { loginUrl, normalizeOrigin } from './lib/capture.js';

const $ = (id) => document.getElementById(id);
// Firefox: browser.* returns promises. Its chrome.* is a callback-style porting aid (MDN, WebExtensions JavaScript APIs).
const ext = globalThis.browser ?? chrome;

function showLogin(origin) {
  loginUrl(origin).then((url) => {
    $('login-link').href = url;
    $('login').hidden = false;
  });
}

const { origin } = await ext.storage.sync.get('origin');
if (origin) {
  $('origin').value = origin;
  showLogin(origin);
}

$('options').addEventListener('submit', (event) => {
  event.preventDefault();
  const next = normalizeOrigin($('origin').value);
  if (!next) {
    $('status').textContent = 'Enter an https address, for example https://squirrel.example.com.';
    return;
  }
  // permissions.request needs the click (user gesture), so it runs before any await.
  ext.permissions.request({ origins: [`${next}/*`] }).then(async (granted) => {
    if (!granted) {
      $('status').textContent = 'Not saved: the extension needs access to this address to send your saves.';
      return;
    }
    await ext.storage.sync.set({ origin: next });
    $('origin').value = next;
    $('status').textContent = `Saved. The extension sends to ${next}.`;
    showLogin(next);
  });
});

# Squirrel browser extension

Saves the current page to your Squirrel server, with tags and a note (DESIGN.md D42).
Manifest V3, one folder for Chrome, Edge and Firefox (140 or later).
Tested in headless Chrome and Edge. Firefox passes `web-ext lint`, but nobody has run it in Firefox yet (see "Firefox" below).

## Install in Chrome or Edge (unpacked)

1. Open `chrome://extensions` (Chrome) or `edge://extensions` (Edge).
2. Turn on **Developer mode**.
3. Click **Load unpacked** and select this `extension/` folder.

## Install in Firefox (temporary add-on)

1. Open `about:debugging#/runtime/this-firefox`.
2. Click **Load Temporary Add-on** and select `extension/manifest.json`.
3. Firefox removes a temporary add-on when it closes. Load it again after a restart.
   A permanent install needs a version signed by Mozilla (`web-ext sign`).

## Set the server address

1. Open the extension's options (right-click the toolbar icon, then **Options**).
2. Enter the address of your Squirrel server, for example `https://squirrel.example.com`.
3. Click **Save**. The browser asks you to allow access to that address. Allow it.

Plain `http` works only for `localhost` and `127.0.0.1` (development).

## Log in

The extension uses your normal Squirrel login in the same browser profile. There is no separate token.
Open your Squirrel server in a tab and log in, or use the **Log in to Squirrel** button in the popup.

If you are not logged in, the popup keeps the page and sends it the next time you open the popup.

## Use

- Click the toolbar icon, or press **Alt+Shift+S**. Change the shortcut at `chrome://extensions/shortcuts`
  (Firefox: `about:addons`, gear menu, **Manage Extension Shortcuts**).
- The popup shows the page title, description and image. Tap tag suggestions or type a tag. Add a note if you want.
- **Save** (or Ctrl+Enter) sends the page.

## How it talks to the server

- The popup calls `POST /api/captures` and `GET /api/tags` on your server with `credentials: "include"`.
- The host permission for your server lets the popup call it without CORS headers.
- The server accepts saves only from extension origins in `Auth:ExtensionOrigins` (CSRF check, SEC-3). Add `chrome-extension://<id>`
  (id from `chrome://extensions` or `edge://extensions`) or `moz-extension://<uuid>` (Firefox: `about:debugging`, "Internal UUID").
  Without it, saves fail with 403 `forbidden-origin`.
- Tested in headless Edge 158 and Chrome 158 (`npm run e2e`): the `SameSite=Lax`, `HttpOnly`, `Secure` session cookie is sent on the POST from the popup.
  The request has the header `Origin: chrome-extension://<id>`.
- Chrome docs: an extension page "can talk to remote servers outside of its origin, as long as the extension requests host permissions"
  (https://developer.chrome.com/docs/extensions/develop/concepts/network-requests).

## Firefox

- The same `manifest.json` works in both browsers. There is no background script, so the service worker (Chromium)
  versus event page (Firefox) difference does not apply.
- `browser_specific_settings.gecko` holds the add-on id and the built-in data consent
  (`browsingActivity`, `websiteContent`: the extension sends the page address and text to your Squirrel server).
  Firefox shows this consent from version 140 (Android 142), so that is the minimum version.
- The popup and options page call `browser.*` when it exists (Firefox: promises) and else `chrome.*`.
- In Firefox, the user can turn the host permission for your server off in `about:addons` (**Permissions** tab).
  Then saves fail until you save the server address in the options again.
- **Not tested in Firefox** (Firefox is not installed on the development machine): the popup, the permission prompt,
  and whether Firefox sends the `SameSite=Lax` session cookie on the popup's POST. If the POST arrives without the cookie,
  the popup says "log in" and keeps the page.

## Development

- `lib/shared/` and `icons/icon-192.png` are copies of files in `web/`. After you change the originals, run `npm run sync-shared`.
  `npm test` fails while a copy is out of date.
- `npm test`: unit tests (no browser).
- `npm run e2e`: loads the extension in headless Edge or Chrome and saves a page against a mock server (set `BROWSER_PATH` for another browser).
  The test loads the extension with CDP `Extensions.loadUnpacked` over `--remote-debugging-pipe`, because Google Chrome 137 and later ignore `--load-extension`.
- `npm run lint:firefox`: runs Mozilla's `web-ext lint` (downloads web-ext 10.8.0 with npx).

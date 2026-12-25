# Squirrel browser extension

Saves the current page to your Squirrel server, with tags and a note (DESIGN.md D42).
Manifest V3, one folder for Chrome, Edge and Firefox (140 or later).
Tested in headless Chrome and Edge. Firefox passes `web-ext lint`, but nobody has run it in Firefox yet (see "Firefox" below).

## Get the extension

Every GitHub Release (https://github.com/droosma/squirrel/releases) has `squirrel-extension-<version>.zip`,
its `.sha256` and its `.sigstore.json` (the build provenance attestation). The manifest version in the zip is the release version.

1. Download the zip and its `.sha256` from the same release.
2. Check the checksum: `sha256sum -c squirrel-extension-<version>.zip.sha256` (Windows: `Get-FileHash` and compare).
   Optional: check the provenance with `gh attestation verify squirrel-extension-<version>.zip --repo droosma/squirrel`.
3. Unzip it into a folder that you keep, for example `Squirrel-extension`. The browser loads the extension from this folder.

## Extension id

The manifest has a public `key`, so Chrome and Edge give the extension the same id on every machine:
`meggmfccnnkhiioojonkdoehhjmikmfl`. `tests/shared.test.js` and the browser smoke test check it.
Set `Auth:ExtensionOrigins` on the server to `chrome-extension://meggmfccnnkhiioojonkdoehhjmikmfl`
(the Proxmox installer does this by default, `SQUIRREL_EXTENSION_ORIGINS`). The private key is not in the repository.

## Install in Chrome or Edge (unpacked)

1. Open `chrome://extensions` (Chrome) or `edge://extensions` (Edge).
2. Turn on **Developer mode**.
3. Click **Load unpacked** and select the unzipped folder. For development, run `npm run sync-shared` first
   and select this `extension/` folder.
4. Check that the id on the card is `meggmfccnnkhiioojonkdoehhjmikmfl`.

## Install in Firefox (temporary add-on)

1. Open `about:debugging#/runtime/this-firefox`.
2. Click **Load Temporary Add-on** and select `manifest.json` in the unzipped folder (or the zip itself).
3. Firefox removes a temporary add-on when it closes. Load it again after a restart.
   A permanent install needs a version signed by Mozilla (`web-ext sign`).
4. Firefox gives the add-on a random internal UUID (`about:debugging`, "Internal UUID"). Add `moz-extension://<uuid>`
   to `Auth:ExtensionOrigins` (Proxmox: `SQUIRREL_EXTENSION_ORIGINS`, comma-separated, after the Chrome origin).

## Update the extension

An unpacked extension does not update itself.

1. Download the zip of the new release and check its checksum (see "Get the extension").
2. Delete the old files in your extension folder and unzip the new zip into the same folder.
3. Chrome or Edge: click the reload button on the extension's card in `chrome://extensions` or `edge://extensions`.
   The id and the settings stay the same.
4. Firefox: click **Reload** in `about:debugging`, or load the new `manifest.json` again.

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
- The server accepts saves only from extension origins in `Auth:ExtensionOrigins` (CSRF check, SEC-3). Add `chrome-extension://meggmfccnnkhiioojonkdoehhjmikmfl`
  (the stable id, see "Extension id") or `moz-extension://<uuid>` (Firefox: `about:debugging`, "Internal UUID").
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

- `lib/shared/` and `icons/icon-192.png` are copies of files in `web/`. They are not in Git.
  The list is in `tools/copy-shared.mjs`.
- To load the extension unpacked, run `npm run sync-shared` first. Run it again after you change an original.
  `npm test`, `npm run e2e`, `npm run lint:firefox` and `deploy/build-extension.sh` run it for you.
- `npm test`: unit tests (no browser).
- `npm run e2e`: loads the extension in headless Edge or Chrome and saves a page against a mock server (set `BROWSER_PATH` for another browser).
  The test loads the extension with CDP `Extensions.loadUnpacked` over `--remote-debugging-pipe`, because Google Chrome 137 and later ignore `--load-extension`.
- `npm run lint:firefox`: runs Mozilla's `web-ext lint` (downloads web-ext 10.8.0 with npx).

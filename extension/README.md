# Squirrel browser extension

Saves the current page to your Squirrel server, with tags and a note (DESIGN.md D42).
Chromium Manifest V3: Chrome and Edge. Firefox is not tested.

## Install (unpacked)

1. Open `chrome://extensions` (Chrome) or `edge://extensions` (Edge).
2. Turn on **Developer mode**.
3. Click **Load unpacked** and select this `extension/` folder.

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

- Click the toolbar icon, or press **Alt+Shift+S**. Change the shortcut at `chrome://extensions/shortcuts`.
- The popup shows the page title, description and image. Tap tag suggestions or type a tag. Add a note if you want.
- **Save** (or Ctrl+Enter) sends the page.

## How it talks to the server

- The popup calls `POST /api/captures` and `GET /api/tags` on your server with `credentials: "include"`.
- The host permission for your server lets the popup call it without CORS headers. The server needs no change.
- Tested in headless Edge 158 (`npm run e2e`): the `SameSite=Lax`, `HttpOnly`, `Secure` session cookie is sent on the POST from the popup.
  The request has the header `Origin: chrome-extension://<id>`.
- Chrome docs: an extension page "can talk to remote servers outside of its origin, as long as the extension requests host permissions"
  (https://developer.chrome.com/docs/extensions/develop/concepts/network-requests).

## Development

- `lib/shared/` and `icons/icon-192.png` are copies of files in `web/`. After you change the originals, run `npm run sync-shared`.
  `npm test` fails while a copy is out of date.
- `npm test`: unit tests (no browser).
- `npm run e2e`: loads the extension in headless Edge or Chrome and saves a page against a mock server (set `BROWSER_PATH` for another browser).

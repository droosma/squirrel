// Install check against the REAL web host (src/Squirrel.Api.Web), not the mock API.
// It starts the built host with the in-memory store on a free port, loads / in headless Edge or Chrome,
// and checks what Chrome needs to install the PWA with its share target.
// Run: dotnet build src/Squirrel.Api.Web, then cd web && npm run check:install.
// Run it after every change to the host or to web/. CI runs it too (job "install check").
import { after, before, test } from 'node:test';
import assert from 'node:assert/strict';
import { launch } from './browser.mjs';
import { freePort, startHost } from './host.mjs';

let host;
let base;
let browser;
let p;
const workerErrors = [];

// The precache list from the served sw.js, and the cache name from the version the host serves (D44).
async function shellFromSw() {
  const sw = await (await fetch(`${base}/sw.js`)).text();
  const { version } = await (await fetch(`${base}/version.json`)).json();
  const files = sw.match(/const SHELL_FILES = \[([^\]]*)\]/)?.[1].match(/'[^']+'/g)?.map((s) => s.slice(1, -1));
  assert.ok(files?.length, 'sw.js must define SHELL_FILES');
  assert.ok(sw.includes(`const VERSION = '${version}';`), 'the host embeds the version in sw.js');
  return { cacheName: `squirrel-${version}`, files };
}

before(async () => {
  base = `http://127.0.0.1:${await freePort()}`;
  host = await startHost(base);

  // Linux CI runners need --no-sandbox for headless Chrome.
  browser = await launch({ extraArgs: process.env.CI ? ['--no-sandbox'] : [] });
  browser.onEvent((msg) => {
    if (msg.method === 'ServiceWorker.workerErrorReported') workerErrors.push(msg.params.errorMessage);
  });
  p = await browser.newPage();
  await browser.send('ServiceWorker.enable', {}, p.sessionId);
  await p.goto(`${base}/`);
});

after(async () => {
  await browser?.close();
  await host?.stop();
});

test('every precache file is a plain 200 from the host (no redirect, no 404)', async () => {
  const { files } = await shellFromSw();
  for (const path of files) {
    const res = await fetch(`${base}${path}`, { redirect: 'manual' });
    assert.equal(res.status, 200, `GET ${path}`);
  }
});

test('the service worker installs, precaches the whole shell into the versioned cache and activates', async () => {
  await p.waitFor(`navigator.serviceWorker.ready.then((r) => r.active?.state === 'activated')`,
    { timeout: 20000, what: 'service worker activated' });
  assert.deepEqual(workerErrors.filter((e) => e.sourceURL?.startsWith(base)), [], 'service worker errors');

  const { cacheName, files } = await shellFromSw();
  const cached = await p.evaluate(`caches.open(${JSON.stringify(cacheName)}).then(async (cache) =>
    (await cache.keys()).map((req) => new URL(req.url).pathname))`);
  assert.deepEqual([...cached].sort(), [...files].sort(), 'precache list fully cached');
});

test('Chrome reports no installability errors', async () => {
  const { installabilityErrors } = await browser.send('Page.getInstallabilityErrors', {}, p.sessionId);
  assert.deepEqual(installabilityErrors, []);
});

test('the manifest parses with icons and the share target', async () => {
  const { url, errors, data } = await browser.send('Page.getAppManifest', {}, p.sessionId);
  assert.equal(url, `${base}/manifest.webmanifest`);
  assert.deepEqual(errors, []);
  const manifest = JSON.parse(data);
  assert.equal(manifest.display, 'standalone');
  assert.deepEqual(manifest.share_target, {
    action: '/share-target',
    method: 'POST',
    enctype: 'multipart/form-data',
    params: { title: 'title', text: 'text', url: 'url' },
  });
  for (const [purpose, size] of [['any', '192x192'], ['any', '512x512'], ['maskable', '192x192'], ['maskable', '512x512'], ['monochrome', '192x192']]) {
    assert.ok(manifest.icons.some((i) => i.purpose === purpose && i.sizes === size && i.type === 'image/png'), `PNG icon ${purpose} ${size}`);
  }
  assert.equal(manifest.icons.at(-1).type, 'image/svg+xml', 'the SVG comes last');
  assert.deepEqual([manifest.id, manifest.start_url, manifest.scope], ['/', '/', '/'], 'an installed app stays the same app');
  assert.deepEqual(manifest.screenshots.map((s) => s.form_factor), ['narrow', 'narrow', 'wide']);
});

test('every icon and screenshot of the manifest exists and has the size that it names', async () => {
  const manifest = await (await fetch(`${base}/manifest.webmanifest`)).json();
  for (const image of [...manifest.icons, ...manifest.screenshots]) {
    const res = await fetch(`${base}${image.src}`, { redirect: 'manual' });
    assert.equal(res.status, 200, image.src);
    assert.equal(res.headers.get('content-type'), image.type, image.src);
    if (image.type !== 'image/png') continue;
    const bytes = Buffer.from(await res.arrayBuffer());
    assert.equal(`${bytes.readUInt32BE(16)}x${bytes.readUInt32BE(20)}`, image.sizes, image.src);
  }
  const { errors } = await browser.send('Page.getAppManifest', {}, p.sessionId);
  assert.deepEqual(errors, []);
});

test('the shell is anonymous and /api answers 401 without a redirect (D10, D36)', async () => {
  const res = await fetch(`${base}/api/captures`, { redirect: 'manual' });
  assert.equal(res.status, 401);
  assert.equal(res.headers.get('location'), null);
});

test('the content security policy blocks nothing on the app pages (SEC-5)', async () => {
  const res = await fetch(`${base}/`);
  assert.match(res.headers.get('content-security-policy') ?? '', /script-src 'self'/);
  await browser.send('Page.enable', {}, p.sessionId);
  await browser.send('Page.addScriptToEvaluateOnNewDocument', {
    source: `window.__csp = []; document.addEventListener('securitypolicyviolation', (e) => window.__csp.push(e.violatedDirective + ' ' + e.blockedURI));`,
  }, p.sessionId);
  for (const path of ['/index.html', '/note.html']) {
    await p.goto(`${base}${path}`);
    await new Promise((resolve) => { setTimeout(resolve, 500); });
    assert.deepEqual(await p.evaluate('window.__csp'), [], `CSP violations on ${path}`);
  }
});

test('the header logout button logs out with a POST from the page (SEC-3)', async () => {
  await browser.send('Page.navigate', { url: `${base}/.auth/login/aad?post_login_redirect_uri=/index.html` }, p.sessionId);
  await p.waitFor(`location.pathname === '/index.html' && document.querySelector('#auth-link form.logout button') !== null`, { what: 'logout button' });
  await p.evaluate(`document.querySelector('#auth-link form.logout button').click()`);
  await p.waitFor(`location.pathname === '/' && document.readyState === 'complete'`, { what: 'redirect after logout' });
  await p.waitFor(`fetch('/.auth/me').then((r) => r.json()).then((me) => me.clientPrincipal === null)`, { what: 'logged out' });
});

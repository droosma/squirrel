// Install check against the REAL web host (src/Squirrel.Api.Web), not the mock API.
// It starts the built host with the in-memory store on a free port, loads / in headless Edge or Chrome,
// and checks what Chrome needs to install the PWA with its share target.
// Run: dotnet build src/Squirrel.Api.Web, then cd web && npm run check:install.
// Run it after every change to the host or to web/. CI runs it too (job "install check").
import { after, before, test } from 'node:test';
import assert from 'node:assert/strict';
import { spawn } from 'node:child_process';
import { existsSync } from 'node:fs';
import { readFile } from 'node:fs/promises';
import { createServer } from 'node:net';
import { fileURLToPath } from 'node:url';
import { launch } from './browser.mjs';

const projectDir = fileURLToPath(new URL('../../src/Squirrel.Api.Web/', import.meta.url));
const hostDll = `${projectDir}bin/Debug/net10.0/Squirrel.Api.Web.dll`;
const sleep = (ms) => new Promise((resolve) => setTimeout(resolve, ms));

let host;
let hostLog = '';
let base;
let browser;
let p;
const workerErrors = [];

function freePort() {
  return new Promise((resolve, reject) => {
    const server = createServer().listen(0, '127.0.0.1', () => {
      const { port } = server.address();
      server.close(() => resolve(port));
    }).on('error', reject);
  });
}

// The precache list and cache name, read from sw.js, so this check follows every change to it.
async function shellFromSw() {
  const sw = await readFile(new URL('../sw.js', import.meta.url), 'utf8');
  const cacheName = sw.match(/const SHELL_CACHE = '([^']+)'/)?.[1];
  const files = sw.match(/const SHELL_FILES = \[([^\]]*)\]/)?.[1].match(/'[^']+'/g)?.map((s) => s.slice(1, -1));
  assert.ok(cacheName && files?.length, 'sw.js must define SHELL_CACHE and SHELL_FILES');
  return { cacheName, files };
}

before(async () => {
  if (!existsSync(hostDll)) throw new Error(`Build the host first: dotnet build src/Squirrel.Api.Web (missing ${hostDll})`);
  base = `http://127.0.0.1:${await freePort()}`;
  // Development: web/ comes from the repo folder (Web:Root), like `dotnet run`. In-memory store and queue.
  host = spawn('dotnet', [hostDll], {
    cwd: projectDir,
    env: {
      ...process.env,
      ASPNETCORE_ENVIRONMENT: 'Development',
      ASPNETCORE_URLS: base,
      Store__Provider: 'InMemory',
      Queue__Provider: 'InMemory',
    },
    stdio: ['ignore', 'pipe', 'pipe'],
  });
  for (const stream of [host.stdout, host.stderr]) stream.on('data', (chunk) => { hostLog += chunk; });

  for (let i = 0; i < 300; i++) {
    if (host.exitCode !== null) throw new Error(`The host stopped (exit ${host.exitCode}):\n${hostLog}`);
    try {
      if ((await fetch(`${base}/health`)).ok) break;
    } catch { /* not listening yet */ }
    await sleep(100);
  }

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
  host?.kill();
});

test('every precache file is a plain 200 from the host (no redirect, no 404)', async () => {
  const { files } = await shellFromSw();
  for (const path of files) {
    const res = await fetch(`${base}${path}`, { redirect: 'manual' });
    assert.equal(res.status, 200, `GET ${path}`);
  }
});

test('the service worker installs, precaches the whole shell and activates', async () => {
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
  for (const size of ['192x192', '512x512']) {
    const icon = manifest.icons.find((i) => i.sizes === size && i.type === 'image/png');
    assert.ok(icon, `PNG icon ${size}`);
    const res = await fetch(`${base}${icon.src}`, { redirect: 'manual' });
    assert.equal(res.status, 200, icon.src);
    assert.equal(res.headers.get('content-type'), 'image/png', icon.src);
  }
});

test('the shell is anonymous and /api answers 401 without a redirect (D10, D36)', async () => {
  const res = await fetch(`${base}/api/captures`, { redirect: 'manual' });
  assert.equal(res.status, 401);
  assert.equal(res.headers.get('location'), null);
});

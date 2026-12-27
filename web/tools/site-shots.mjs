// Makes the landing page screenshots (site/assets) from the real PWA on the e2e mock API.
// Run: node web/tools/site-shots.mjs [outDir]   (default: site/assets). Needs a Chromium browser (BROWSER_PATH).
import { writeFile } from 'node:fs/promises';
import { fileURLToPath } from 'node:url';
import { launch } from '../e2e/browser.mjs';
import { createMockApi } from '../e2e/mock-api.mjs';
import { DEMO_ITEMS } from './demo-items.mjs';

const out = process.argv[2] ?? fileURLToPath(new URL('../../site/assets/', import.meta.url));
const sleep = (ms) => new Promise((r) => setTimeout(r, ms));
const mock = createMockApi();
const base = await mock.listen();
mock.seed(DEMO_ITEMS);
const browser = await launch({ extraArgs: process.env.CI ? ['--no-sandbox'] : [] });
const p = await browser.newPage();
const view = (width, height, mobile) => browser.send('Emulation.setDeviceMetricsOverride', { width, height, deviceScaleFactor: mobile ? 2 : 1, mobile }, p.sessionId);
const shot = async (name) => {
  for (const scheme of ['light', 'dark']) {
    await browser.send('Emulation.setEmulatedMedia', { features: [{ name: 'prefers-color-scheme', value: scheme }] }, p.sessionId);
    await sleep(500);
    const d = await browser.send('Page.captureScreenshot', {}, p.sessionId);
    await writeFile(`${out}/${name}-${scheme}.png`, Buffer.from(d.data, 'base64'));
  }
};
try {
  await view(390, 844, true);
  await p.goto(`${base}/index.html`);
  await p.waitFor(`document.querySelectorAll('#server-list li').length >= 5`, { what: 'rows' });
  await shot('list');
  await view(1280, 800, false);
  await p.goto(`${base}/index.html?desktop`);
  await p.waitFor(`document.querySelectorAll('#server-list li').length >= 5`, { what: 'rows' });
  await shot('list-wide');
  await view(390, 844, true);
  await p.evaluate(`(() => {
    const f = document.createElement('form'); f.method = 'POST'; f.action = '/share-target'; f.enctype = 'multipart/form-data';
    for (const [n, v] of Object.entries({ title: 'MCP TypeScript SDK', text: 'https://github.com/modelcontextprotocol/typescript-sdk', url: '' })) {
      const i = document.createElement('input'); i.name = n; i.value = v; f.append(i);
    }
    document.body.append(f); f.submit();
  })()`);
  await p.waitFor(`location.pathname === '/note.html' && !document.getElementById('share').hidden`, { what: 'note page' });
  await p.evaluate(`document.activeElement?.blur()`);
  await shot('note');
} finally {
  await browser.close();
  await mock.close();
}

// Makes the screenshots of the manifest (the install window of Chrome) from the PWA on the e2e mock API.
// Run: node web/tools/manifest-shots.mjs   Needs a Chromium browser (BROWSER_PATH).
import { mkdir, writeFile } from 'node:fs/promises';
import { launch } from '../e2e/browser.mjs';
import { createMockApi } from '../e2e/mock-api.mjs';
import { DEMO_ITEMS } from './demo-items.mjs';

const out = new URL('../screenshots/', import.meta.url);
const mock = createMockApi();
const base = await mock.listen();
mock.seed(DEMO_ITEMS);
const browser = await launch({ extraArgs: process.env.CI ? ['--no-sandbox'] : [] });
const page = await browser.newPage();
const view = (width, height, scale, mobile) => browser.send('Emulation.setDeviceMetricsOverride', { width, height, deviceScaleFactor: scale, mobile }, page.sessionId);
const shot = async (name) => {
  await new Promise((resolve) => { setTimeout(resolve, 1000); }); // pictures and fonts
  const { data } = await browser.send('Page.captureScreenshot', {}, page.sessionId);
  await writeFile(new URL(`${name}.png`, out), Buffer.from(data, 'base64'));
};
const list = async (query) => {
  await page.goto(`${base}/index.html${query}`);
  await page.waitFor(`document.querySelectorAll('#server-list li').length >= ${DEMO_ITEMS.length}`, { what: 'rows' });
};
try {
  await mkdir(out, { recursive: true });
  await browser.send('Emulation.setEmulatedMedia', { features: [{ name: 'prefers-color-scheme', value: 'light' }] }, page.sessionId);
  await view(390, 844, 1.5, true);
  await list('');
  await shot('list');
  await page.evaluate(`(() => {
    const f = document.createElement('form'); f.method = 'POST'; f.action = '/share-target'; f.enctype = 'multipart/form-data';
    for (const [n, v] of Object.entries({ title: 'MCP TypeScript SDK', text: 'https://github.com/modelcontextprotocol/typescript-sdk', url: '' })) {
      const i = document.createElement('input'); i.name = n; i.value = v; f.append(i);
    }
    document.body.append(f); f.submit();
  })()`);
  await page.waitFor(`location.pathname === '/note.html' && !document.getElementById('share').hidden`, { what: 'note page' });
  await page.evaluate(`document.activeElement?.blur()`);
  await shot('note');
  await view(1280, 800, 1, false);
  await list('?wide');
  await shot('list-wide');
} finally {
  await browser.close();
  await mock.close();
}

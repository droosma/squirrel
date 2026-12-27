// The text pages of the website in headless Chromium, from the files in site/.
// Run: cd web && npm run e2e. SHOT=<path prefix> also writes each page at 390 px and 1280 px, light and dark.
import { after, before, test } from 'node:test';
import assert from 'node:assert/strict';
import { writeFile } from 'node:fs/promises';
import { launch } from './browser.mjs';

let browser;
let p;

before(async () => {
  browser = await launch();
  p = await browser.newPage();
});

after(async () => {
  await browser?.close();
});

for (const name of ['privacystatement', 'termsofservice', 'index']) {
  test(`${name} has no sideways scrolling at 360 px`, async () => {
    await browser.send('Emulation.setDeviceMetricsOverride', { width: 360, height: 800, deviceScaleFactor: 1, mobile: false }, p.sessionId);
    await p.goto(new URL(`../../site/${name}.html`, import.meta.url).href);
    assert.deepEqual(await p.evaluate('[innerWidth, document.documentElement.scrollWidth - document.documentElement.clientWidth]'), [360, 0]);
    if (!process.env.SHOT) return;
    for (const width of [390, 1280]) {
      for (const scheme of ['light', 'dark']) {
        await browser.send('Emulation.setDeviceMetricsOverride', { width, height: 800, deviceScaleFactor: 1, mobile: width < 800 }, p.sessionId);
        await browser.send('Emulation.setEmulatedMedia', { features: [{ name: 'prefers-color-scheme', value: scheme }] }, p.sessionId);
        await p.evaluate(`document.images.length && [...document.images].forEach((i) => { i.loading = 'eager'; })`);
        await p.waitFor(`[...document.images].every((i) => i.complete && i.naturalWidth > 0)`, { what: 'the pictures' });
        const shot = await browser.send('Page.captureScreenshot', { format: 'png', captureBeyondViewport: true }, p.sessionId);
        await writeFile(`${process.env.SHOT}${name}-${width}-${scheme}.png`, Buffer.from(shot.data, 'base64'));
      }
    }
  });
}

// The pages of the website in headless Chromium, from the files in site/.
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

const view = async (width, height, scheme, motion = 'no-preference', page = 'index') => {
  await browser.send('Emulation.setDeviceMetricsOverride', { width, height, deviceScaleFactor: 1, mobile: false }, p.sessionId);
  await browser.send('Emulation.setEmulatedMedia', { features: [{ name: 'prefers-color-scheme', value: scheme }, { name: 'prefers-reduced-motion', value: motion }] }, p.sessionId);
  await p.goto(new URL(`../../site/${page}.html`, import.meta.url).href);
  await p.waitFor(`document.fonts.status === 'loaded' && [...document.querySelectorAll('.scene img')].every((i) => i.complete && i.naturalWidth > 0)`, { what: 'the first screen' });
};

for (const [width, height] of [[390, 844], [1280, 800]]) {
  test(`the forest, the squirrel and the app are in the first screen at ${width} px`, async () => {
    await view(width, height, 'light');
    const seen = await p.evaluate(`['.forest img', '.mate img', '.hero-art .phone img'].map((s) => {
      const r = document.querySelector(s).getBoundingClientRect();
      return Math.round(100 * Math.max(0, Math.min(r.bottom, innerHeight) - Math.max(r.top, 0)) / Math.min(r.height, innerHeight));
    })`);
    assert.ok(seen[0] >= 90 && seen[1] >= 90 && seen[2] >= 60, `forest, squirrel, app: ${seen} %`);
  });
}

// The text is hidden, and then its place is compared, pixel by pixel, with its colour: the brightest pixel counts.
const OVER_FOREST = { index: ['.brand', 'h1', '.lead'], privacystatement: ['.brand'], termsofservice: ['.brand'] };
for (const [page, texts] of Object.entries(OVER_FOREST)) for (const width of [360, 768, 1280]) {
  for (const scheme of ['light', 'dark']) {
    test(`the text over the forest of ${page} has a contrast of 4.5:1 at ${width} px, ${scheme}`, async () => {
      await view(width, 900, scheme, 'reduce', page);
      const boxes = await p.evaluate(`${JSON.stringify(texts)}.map((s) => {
        const e = document.querySelector(s);
        const range = document.createRange();
        range.selectNodeContents(e);
        const r = range.getBoundingClientRect();
        const color = getComputedStyle(e).color.match(/\\d+/g).map(Number);
        return { s, color, x: r.x, y: r.y, width: r.width, height: r.height };
      })`);
      await p.evaluate(`document.querySelectorAll('${texts.join()}').forEach((e) => { e.style.visibility = 'hidden'; })`);
      for (const { s, color, ...box } of boxes) {
        const shot = await browser.send('Page.captureScreenshot', { format: 'png', clip: { ...box, scale: 1 } }, p.sessionId);
        const ratio = await p.evaluate(`(async () => {
          const image = new Image();
          image.src = 'data:image/png;base64,${shot.data}';
          await image.decode();
          const canvas = new OffscreenCanvas(image.width, image.height).getContext('2d');
          canvas.drawImage(image, 0, 0);
          const pixels = canvas.getImageData(0, 0, image.width, image.height).data;
          const lum = (r, g, b) => [r, g, b].map((c) => c / 255).map((c) => (c <= 0.04045 ? c / 12.92 : ((c + 0.055) / 1.055) ** 2.4))
            .reduce((sum, c, i) => sum + c * [0.2126, 0.7152, 0.0722][i], 0);
          let brightest = 0;
          for (let i = 0; i < pixels.length; i += 4) brightest = Math.max(brightest, lum(pixels[i], pixels[i + 1], pixels[i + 2]));
          return (lum(${color}) + 0.05) / (brightest + 0.05);
        })()`);
        assert.ok(ratio >= 4.5, `${s}: ${ratio.toFixed(2)}`);
      }
    });
  }
}

test('nothing moves with reduced motion', async () => {
  const mate = () => p.evaluate(`[document.querySelector('.mate img').currentSrc.split('/').pop(), document.getAnimations().length, getComputedStyle(document.documentElement).scrollBehavior, getComputedStyle(document.querySelector('.button')).transitionDuration]`);
  await view(390, 844, 'light');
  assert.equal((await mate())[0], 'burying.webp');
  await view(390, 844, 'light', 'reduce');
  assert.deepEqual(await mate(), ['burying-still.webp', 0, 'auto', '0s']);
});

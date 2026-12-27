// Makes the PNG icons from icons/icon.svg, so they stay equal. Run after a change of the SVG: node web/tools/make-icons.mjs
// Needs a Chromium browser (BROWSER_PATH). The SVG has the ground (#ground) and the acorn (#acorn).
import { readFile, writeFile } from 'node:fs/promises';
import { deflateSync, crc32 } from 'node:zlib';
import { launch } from '../e2e/browser.mjs';

// ground: 'rounded' as drawn, 'full' to the edges (the phone cuts its own shape), 'none' transparent.
// scale: the acorn around the centre (maskable safe zone). color: the whole acorn in one colour (themed icons: only the
// alpha counts).
const ICONS = [
  { file: 'icon-192.png', size: 192, ground: 'rounded' },
  { file: 'icon-512.png', size: 512, ground: 'rounded' },
  { file: 'icon-maskable-192.png', size: 192, ground: 'full', scale: 0.8 },
  { file: 'icon-maskable-512.png', size: 512, ground: 'full', scale: 0.8 },
  { file: 'icon-mono-192.png', size: 192, ground: 'none', color: '#fff' },
  { file: 'apple-touch-icon.png', size: 180, ground: 'full' },
];

/** Runs in the browser: draws one variant of the SVG and returns its RGBA pixels in base64. */
async function draw(source, { size, ground, scale = 1, color }) {
  const doc = new DOMParser().parseFromString(source, 'image/svg+xml');
  const svg = doc.documentElement;
  svg.setAttribute('width', size);
  svg.setAttribute('height', size);
  const back = doc.getElementById('ground');
  const acorn = doc.getElementById('acorn');
  if (ground === 'full') back.removeAttribute('rx');
  if (ground === 'none') back.remove();
  if (color) for (const shape of acorn.children) shape.setAttribute('fill', color);
  acorn.setAttribute('transform', `translate(50 50) scale(${scale}) translate(-50 -50)`);
  const image = new Image();
  image.src = `data:image/svg+xml,${encodeURIComponent(new XMLSerializer().serializeToString(doc))}`;
  await image.decode();
  const canvas = new OffscreenCanvas(size, size);
  const context = canvas.getContext('2d');
  context.drawImage(image, 0, 0, size, size);
  return btoa(Array.from(context.getImageData(0, 0, size, size).data, (byte) => String.fromCharCode(byte)).join(''));
}

/** RGBA pixels to a PNG. opaque: colour type RGB, no alpha channel (apple-touch-icon and maskable). */
function png(size, rgba, opaque) {
  const channels = opaque ? 3 : 4;
  const raw = Buffer.alloc(size * (size * channels + 1)); // each row starts with filter 0 (none)
  for (let i = 0; i < size * size; i++) rgba.copy(raw, i * channels + Math.floor(i / size) + 1, i * 4, i * 4 + channels);
  const header = Buffer.alloc(13);
  header.writeUInt32BE(size, 0);
  header.writeUInt32BE(size, 4);
  header[8] = 8; // bit depth
  header[9] = opaque ? 2 : 6; // colour type RGB or RGBA
  return Buffer.concat([
    Buffer.from([0x89, 0x50, 0x4e, 0x47, 0x0d, 0x0a, 0x1a, 0x0a]),
    chunk('IHDR', header),
    chunk('IDAT', deflateSync(raw)),
    chunk('IEND', Buffer.alloc(0)),
  ]);
}

function chunk(type, data) {
  const len = Buffer.alloc(4);
  len.writeUInt32BE(data.length);
  const body = Buffer.concat([Buffer.from(type, 'ascii'), data]);
  const crc = Buffer.alloc(4);
  crc.writeUInt32BE(crc32(body));
  return Buffer.concat([len, body, crc]);
}

const icons = new URL('../icons/', import.meta.url);
const source = await readFile(new URL('icon.svg', icons), 'utf8');
const browser = await launch({ extraArgs: process.env.CI ? ['--no-sandbox'] : [] });
try {
  const page = await browser.newPage();
  for (const icon of ICONS) {
    const pixels = await page.evaluate(`(${draw})(${JSON.stringify(source)}, ${JSON.stringify(icon)})`);
    await writeFile(new URL(icon.file, icons), png(icon.size, Buffer.from(pixels, 'base64'), icon.ground === 'full'));
  }
} finally {
  await browser.close();
}
console.log('icons written');

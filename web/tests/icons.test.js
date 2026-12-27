import { test } from 'node:test';
import assert from 'node:assert/strict';
import { readdirSync, readFileSync } from 'node:fs';
import { inflateSync } from 'node:zlib';

const read = (path) => readFileSync(new URL(`../${path}`, import.meta.url));
const svg = read('icons/icon.svg').toString();
const colour = (hex) => [1, 3, 5].map((at) => Number.parseInt(hex.slice(at, at + 2), 16));
const fill = (pattern) => colour(pattern.exec(svg)[1]);
const GROUND = fill(/id="ground"[^>]*fill="(#\w{6})"/);
const NUT = fill(/<ellipse[^>]*fill="(#\w{6})"/);

/** The pixels of a PNG that tools/make-icons.mjs wrote (8 bit, filter none). */
function decode(name) {
  const png = read(`icons/${name}`);
  const size = png.readUInt32BE(16);
  assert.equal(png.readUInt32BE(20), size);
  const channels = png[25] === 2 ? 3 : 4;
  const chunks = [];
  for (let at = 8; at < png.length; at += png.readUInt32BE(at) + 12) {
    if (png.toString('ascii', at + 4, at + 8) === 'IDAT') chunks.push(png.subarray(at + 8, at + 8 + png.readUInt32BE(at)));
  }
  const raw = inflateSync(Buffer.concat(chunks));
  const pixel = (x, y) => {
    const at = y * (size * channels + 1) + 1 + x * channels;
    return [...raw.subarray(at, at + 3), channels === 4 ? raw[at + 3] : 255];
  };
  return { size, opaque: channels === 3, pixel, at: (x, y) => pixel(Math.round(x * size), Math.round(y * size)) };
}

const near = (actual, expected, what) => expected.forEach((value, i) => assert.ok(Math.abs(actual[i] - value) <= 2, `${what}: ${actual} is not ${expected}`));

test('icons: each PNG has the colours of icon.svg, so they stay equal (tools/make-icons.mjs)', () => {
  for (const [name, size] of [['icon-192.png', 192], ['icon-512.png', 512], ['icon-maskable-192.png', 192], ['icon-maskable-512.png', 512], ['apple-touch-icon.png', 180]]) {
    const icon = decode(name);
    assert.equal(icon.size, size, name);
    near(icon.at(0.5, 0.65), NUT, `${name} nut`);
    near(icon.at(0.5, 0.1), GROUND, `${name} ground`);
  }
});

test('icons: maskable and apple-touch have no transparency, the others have round corners', () => {
  for (const name of ['icon-maskable-192.png', 'icon-maskable-512.png', 'apple-touch-icon.png']) {
    assert.ok(decode(name).opaque, name);
    near(decode(name).at(0, 0), GROUND, `${name} corner`);
  }
  for (const name of ['icon-192.png', 'icon-512.png']) assert.equal(decode(name).pixel(0, 0)[3], 0, name);
});

test('icons: the monochrome acorn is white on a transparent ground, inside the safe zone of 80 %', () => {
  const icon = decode('icon-mono-192.png');
  let drawn = 0;
  for (let y = 0; y < icon.size; y++) {
    for (let x = 0; x < icon.size; x++) {
      const [r, g, b, alpha] = icon.pixel(x, y);
      if (alpha === 0) continue;
      drawn++;
      assert.ok(Math.hypot(x + 0.5 - icon.size / 2, y + 0.5 - icon.size / 2) <= icon.size * 0.4 + 1, `outside at ${x},${y}`);
      if (alpha === 255) assert.deepEqual([r, g, b], [255, 255, 255], `colour at ${x},${y}`);
    }
  }
  assert.ok(drawn > icon.size * icon.size * 0.1, 'the acorn is there');
});

test('every app page links the home screen icon of the iPhone', () => {
  const pages = readdirSync(new URL('..', import.meta.url)).filter((name) => name.endsWith('.html'));
  assert.ok(pages.length > 5);
  for (const page of pages) assert.match(read(page).toString(), /<link rel="apple-touch-icon" href="\/icons\/apple-touch-icon\.png">/, page);
});

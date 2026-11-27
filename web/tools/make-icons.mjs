// Generates the PNG icons (an acorn) with no dependencies. Run: node tools/make-icons.mjs
// icons/icon.svg draws the same shapes by hand. Keep both in step.
import { writeFileSync } from 'node:fs';
import { deflateSync, crc32 } from 'node:zlib';

const BG = [0x6b, 0x44, 0x23];
const NUT = [0xf2, 0xc8, 0x79];
const CAP = [0x3e, 0x24, 0x12];

// Shapes in unit coordinates (0..1). `scale` shrinks them around the centre (maskable safe zone).
function colorAt(x, y, { scale, rounded }) {
  if (rounded && !inRoundedSquare(x, y, 0.22)) return null;
  const sx = 0.5 + (x - 0.5) / scale;
  const sy = 0.5 + (y - 0.5) / scale;
  if (sx > 0.47 && sx < 0.53 && sy > 0.22 && sy < 0.34) return CAP; // stem
  if (sy < 0.44 && inEllipse(sx, sy, 0.5, 0.44, 0.27, 0.14)) return CAP; // cap (top half)
  if (sy >= 0.44 && sy < 0.48 && sx > 0.23 && sx < 0.77) return CAP; // cap rim
  if (inEllipse(sx, sy, 0.5, 0.58, 0.21, 0.26)) return NUT; // nut
  return BG;
}

function inEllipse(x, y, cx, cy, rx, ry) {
  return ((x - cx) / rx) ** 2 + ((y - cy) / ry) ** 2 <= 1;
}

function inRoundedSquare(x, y, r) {
  const dx = Math.max(r - x, x - (1 - r), 0);
  const dy = Math.max(r - y, y - (1 - r), 0);
  return dx * dx + dy * dy <= r * r;
}

// 4x4 supersampling for smooth edges. Transparent where no shape covers the pixel.
function render(size, options) {
  const n = 4;
  const raw = Buffer.alloc(size * (size * 4 + 1));
  for (let py = 0; py < size; py++) {
    raw[py * (size * 4 + 1)] = 0; // filter: none
    for (let px = 0; px < size; px++) {
      let r = 0, g = 0, b = 0, a = 0;
      for (let i = 0; i < n; i++) {
        for (let j = 0; j < n; j++) {
          const c = colorAt((px + (i + 0.5) / n) / size, (py + (j + 0.5) / n) / size, options);
          if (c) { r += c[0]; g += c[1]; b += c[2]; a++; }
        }
      }
      const o = py * (size * 4 + 1) + 1 + px * 4;
      raw[o] = a ? Math.round(r / a) : 0;
      raw[o + 1] = a ? Math.round(g / a) : 0;
      raw[o + 2] = a ? Math.round(b / a) : 0;
      raw[o + 3] = Math.round((255 * a) / (n * n));
    }
  }
  return png(size, raw);
}

function png(size, raw) {
  const header = Buffer.alloc(13);
  header.writeUInt32BE(size, 0);
  header.writeUInt32BE(size, 4);
  header[8] = 8; // bit depth
  header[9] = 6; // colour type RGBA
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

const out = new URL('../icons/', import.meta.url);
writeFileSync(new URL('icon-192.png', out), render(192, { scale: 1, rounded: true }));
writeFileSync(new URL('icon-512.png', out), render(512, { scale: 1, rounded: true }));
writeFileSync(new URL('icon-maskable-512.png', out), render(512, { scale: 0.8, rounded: false }));
console.log('icons written');

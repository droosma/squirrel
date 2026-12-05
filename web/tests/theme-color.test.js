import { test } from 'node:test';
import assert from 'node:assert/strict';
import { readFileSync } from 'node:fs';

const bg = (css) => /prefers-color-scheme: dark\)\s*\{[^}]*--bg:\s*(#[0-9a-f]+)/i.exec(css)[1];
const darkBg = bg(readFileSync(new URL('../app.css', import.meta.url), 'utf8'));

for (const page of ['index.html', 'note.html']) {
  test(`${page}: has a light and a dark theme-color meta`, () => {
    const html = readFileSync(new URL(`../${page}`, import.meta.url), 'utf8');
    const metas = html.match(/<meta name="theme-color"[^>]*>/g) ?? [];
    assert.equal(metas.length, 2);
    assert.ok(metas.some((m) => !m.includes('media=')));
    assert.ok(metas.some((m) => m.includes('media="(prefers-color-scheme: dark)"') && m.includes(`content="${darkBg}"`)));
  });
}

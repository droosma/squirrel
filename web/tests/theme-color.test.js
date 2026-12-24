import { test } from 'node:test';
import assert from 'node:assert/strict';
import { readFileSync } from 'node:fs';

const css = readFileSync(new URL('../app.css', import.meta.url), 'utf8');
const lightBg = /--bg:\s*(#[0-9a-f]+)/i.exec(css)[1];
const darkBg = /prefers-color-scheme: dark\)\s*\{[^}]*--bg:\s*(#[0-9a-f]+)/i.exec(css)[1];

// A theme-color meta without `media` always matches, so it would hide the dark one that follows it.
for (const page of ['index', 'note', 'ask', 'queue', 'settings', 'setup', 'topics']) {
  test(`${page}.html: each theme-color meta names its colour scheme`, () => {
    const html = readFileSync(new URL(`../${page}.html`, import.meta.url), 'utf8');
    assert.deepEqual(html.match(/<meta name="theme-color"[^>]*>/g), [
      `<meta name="theme-color" media="(prefers-color-scheme: light)" content="${lightBg}">`,
      `<meta name="theme-color" media="(prefers-color-scheme: dark)" content="${darkBg}">`,
    ]);
  });
}

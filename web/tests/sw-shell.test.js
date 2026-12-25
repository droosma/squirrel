import { test } from 'node:test';
import assert from 'node:assert/strict';
import { readFileSync } from 'node:fs';
import { posix } from 'node:path';

const root = new URL('../', import.meta.url);
const read = (p) => readFileSync(new URL(p.slice(1), root), 'utf8');

const swSource = readFileSync(new URL('sw.js', root), 'utf8');
const list = /const SHELL_FILES = \[([\s\S]*?)\];/.exec(swSource)[1];
const shell = [...list.matchAll(/'([^']+)'/g)].map((m) => m[1]);

// Static imports and re-exports with a relative specifier, also over several lines.
const importsOf = (file) => [...read(file).matchAll(/^\s*(?:import|export)\s[^'";]*?from\s*['"](\.[^'"]+)['"]/gm)]
  .map((m) => posix.join(posix.dirname(file), m[1]));

test('SHELL_FILES lists every module a shell script imports (BUG-6, D44)', () => {
  const scripts = shell.filter((f) => f.endsWith('.js'));
  assert.ok(scripts.length > 5);
  for (const file of scripts) {
    for (const dep of importsOf(file)) assert.ok(shell.includes(dep), `${dep} (imported by ${file}) missing from SHELL_FILES`);
  }
});

test('SHELL_FILES lists every stylesheet a shell page links (D44)', () => {
  const pages = shell.filter((f) => f.endsWith('.html'));
  assert.ok(pages.length > 3);
  for (const page of pages) {
    for (const [, href] of read(page).matchAll(/<link rel="stylesheet" href="([^"]+)"/g)) assert.ok(shell.includes(href), `${href} (linked by ${page}) missing from SHELL_FILES`);
  }
});

test('SHELL_FILES has no file that does not exist', () => {
  for (const file of shell.filter((f) => f.endsWith('.js'))) assert.doesNotThrow(() => read(file), file);
});

test('SHELL_FILES has the Fraunces fonts and they exist on disk', () => {
  for (const file of ['/fonts/fraunces-600.woff2', '/fonts/fraunces-400-italic.woff2']) {
    assert.ok(shell.includes(file), file);
    assert.ok(readFileSync(new URL(file.slice(1), root)).length > 1000, file);
  }
});

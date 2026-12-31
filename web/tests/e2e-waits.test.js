import { test } from 'node:test';
import assert from 'node:assert/strict';
import { readdirSync, readFileSync } from 'node:fs';

const looksOnce = (source) => source.split('\n').map((line) => line.trim()).filter((line) => line && !line.startsWith('//'))
  .filter((line, i, lines) => /^await \w+\.goto\(/.test(lines[i - 1] ?? '') && /^assert[.\w]*\(.*(\bvisible\(|checkVisibility)/.test(line));

test('the rule finds a look directly after a navigation, and no look after a wait', () => {
  const look = "assert.equal(await visible('card'), false);";
  assert.deepEqual(looksOnce(`  await p.goto(url);\n\n  // a note\n  ${look}`), [look]);
  assert.deepEqual(looksOnce(`  await p.goto(url);\n  await shows(ready);\n  ${look}`), []);
  assert.deepEqual(looksOnce(`  await open();\n  ${look}`), []);
});

test('no browser test looks once for something on a page directly after a navigation: wait for the page first', () => {
  const dir = new URL('../e2e/', import.meta.url);
  const found = readdirSync(dir).filter((name) => name.endsWith('.mjs'))
    .flatMap((name) => looksOnce(readFileSync(new URL(name, dir), 'utf8')).map((line) => `${name}: ${line}`));
  assert.deepEqual(found, []);
});

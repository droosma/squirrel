// The picture of the install menu on the website names no version, so that it does not get old (#978).
import { test } from 'node:test';
import assert from 'node:assert/strict';
import { readFileSync } from 'node:fs';
import { withoutRelease } from '../tools/menu-screen.mjs';

test('the release row of the menu is left out, also with colour codes, and the other rows stay', () => {
  const screen = '| Disk 16 GB |\n| \x1b[38;5;64mRelease\x1b[0m   v1.2.3 |\n| Daily backup yes |';
  assert.equal(withoutRelease(screen), '| Disk 16 GB |\n| Daily backup yes |');
});

test('site-shots.mjs takes the release row out of the menu', () => {
  assert.match(readFileSync(new URL('../tools/site-shots.mjs', import.meta.url), 'utf8'), /return withoutRelease\(/);
});

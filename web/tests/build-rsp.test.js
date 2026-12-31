import { test } from 'node:test';
import assert from 'node:assert/strict';
import { readFileSync } from 'node:fs';

test('a build leaves no MSBuild worker processes behind: Directory.Build.rsp turns node reuse off', () => {
  const lines = readFileSync(new URL('../../Directory.Build.rsp', import.meta.url), 'utf8').split('\n');
  assert.ok(lines.includes('-nodeReuse:false'), 'Directory.Build.rsp needs the line -nodeReuse:false');
});

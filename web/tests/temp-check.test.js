import assert from 'node:assert/strict';
import { spawnSync } from 'node:child_process';
import { readFileSync } from 'node:fs';
import { test } from 'node:test';
import { fileURLToPath } from 'node:url';

const TOOL = fileURLToPath(new URL('../../tools/temp-check.mjs', import.meta.url));
const run = (...args) => spawnSync(process.execPath, [TOOL, ...args], { encoding: 'utf8' });
const script = (code) => run(process.execPath, '-e', `const fs = require('node:fs'); const dir = require('node:os').tmpdir(); ${code}`);

test('a command that leaves nothing passes', () => {
  const { status, stderr } = script(`fs.rmSync(fs.mkdtempSync(dir + '/squirrel-x-'), { recursive: true })`);
  assert.equal(status, 0, stderr);
});

test('a folder that is left fails the command and is named', () => {
  const { status, stderr } = script(`fs.mkdtempSync(dir + '/squirrel-left-')`);
  assert.equal(status, 1);
  assert.match(stderr, /1 entries are left[\s\S]* {2}squirrel-left-\w{6}\n/);
});

test('a folder without the prefix that holds a file is named, and an empty one of the test runner is not', () => {
  const { status, stderr } = script(`fs.mkdirSync(dir + '/AbC123'); fs.mkdirSync(dir + '/XyZ789'); fs.writeFileSync(dir + '/XyZ789/key', '')`);
  assert.equal(status, 1);
  assert.match(stderr, / {2}XyZ789\n/);
  assert.doesNotMatch(stderr, /AbC123/);
});

test('the status of a failed command stays, and a command that does not start fails', () => {
  assert.equal(script('process.exit(7)').status, 7);
  assert.equal(run('no-such-command-1283').status, 1);
  assert.equal(run().status, 2);
});

test('each test command of CI runs under the check', () => {
  const ci = readFileSync(new URL('../../.github/workflows/ci.yml', import.meta.url), 'utf8');
  const tests = ci.split('\n').filter((line) => /^\s+run: .*\b(dotnet test|npm test|npm run check:install|node --test .*e2e)/.test(line));
  assert.equal(tests.length, 7, tests.join('\n'));
  for (const line of tests) assert.match(line, /run: node (\.\.\/)?tools\/temp-check\.mjs (dotnet|npm|node) /);
});

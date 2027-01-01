import assert from 'node:assert/strict';
import { spawnSync } from 'node:child_process';
import { chmodSync, mkdtempSync, readdirSync, readFileSync, rmSync, writeFileSync } from 'node:fs';
import { tmpdir } from 'node:os';
import { join } from 'node:path';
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

// A script with the name of the command that has the exemption: it runs its arguments with sh.
function asDotnet(code) {
  const bin = mkdtempSync(join(tmpdir(), 'squirrel-dotnet-'));
  try {
    writeFileSync(join(bin, 'dotnet'), '#!/bin/sh\neval "$1"\n');
    chmodSync(join(bin, 'dotnet'), 0o755);
    return run(join(bin, 'dotnet'), code);
  } finally {
    rmSync(bin, { recursive: true, force: true });
  }
}

test('an empty folder of "dotnet test" passes, and a folder that holds a file is named', { skip: process.platform === 'win32' }, () => {
  const { status, stderr } = asDotnet('mkdir "$TMPDIR/AbC123" "$TMPDIR/XyZ789" && touch "$TMPDIR/XyZ789/key"');
  assert.equal(status, 1);
  assert.match(stderr, / {2}XyZ789\n/);
  assert.doesNotMatch(stderr, /AbC123/);
});

test('another command has no such exemption', () => {
  const { status, stderr } = script(`fs.mkdirSync(dir + '/AbC123')`);
  assert.equal(status, 1);
  assert.match(stderr, / {2}AbC123\n/);
});

test('only TempFolder makes temporary files in the .NET tests', () => {
  const tests = new URL('../../tests/', import.meta.url);
  const files = readdirSync(tests, { recursive: true })
    .filter((file) => file.endsWith('.cs') && !/(^|[\\/])(bin|obj)[\\/]/.test(file) && file !== 'TempFolder.cs');
  assert.ok(files.length > 50, `${files.length} files`);
  const own = files.filter((file) => /\b(CreateTempSubdirectory|GetTempFileName|GetTempPath)\b/.test(readFileSync(new URL(file, tests), 'utf8')));
  assert.deepEqual(own, [], 'use TempFolder (tests/TempFolder.cs)');
});

test('the status of a failed command stays, and a command that does not start fails', () => {
  assert.equal(script('process.exit(7)').status, 7);
  assert.equal(run('no-such-command-1283').status, 1);
  assert.equal(run().status, 2);
});

// The command lines of each "run:" of a workflow, also those of a block ("run: |").
function commands(workflow) {
  const found = [];
  let block = null;
  for (const line of workflow.replaceAll('\r\n', '\n').split('\n')) {
    const indent = line.search(/\S/);
    if (block !== null && (indent < 0 || indent > block)) {
      found.push(line.trim());
      continue;
    }
    block = null;
    const step = /^(\s*(?:- )?)run: (.*)$/.exec(line);
    if (!step) continue;
    if (/^[|>]/.test(step[2])) block = step[1].length;
    else found.push(step[2]);
  }
  return found;
}

const isTest = (command) => /\b(dotnet test|npm test|npm run (check:install|e2e)|node --test .*e2e)/.test(command);

test('the commands of a workflow include each line of a block', () => {
  const workflow = '      - run: |\n          echo a\n\n          npm run e2e\n        env: x\n      - name: b\n        run: dotnet test\n';
  assert.deepEqual(commands(workflow).filter(isTest), ['npm run e2e', 'dotnet test']);
});

test('each test command of CI runs under the check', () => {
  const tests = commands(readFileSync(new URL('../../.github/workflows/ci.yml', import.meta.url), 'utf8')).filter(isTest);
  assert.equal(tests.length, 7, tests.join('\n'));
  for (const command of tests) assert.match(command, /^node (\.\.\/)?tools\/temp-check\.mjs (dotnet|npm|node) /);
});

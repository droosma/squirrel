// #1121: CI runs the browser tests in parts; the needed check "test (web + extension)" is green only when all parts are.
import { test } from 'node:test';
import assert from 'node:assert/strict';
import { spawnSync } from 'node:child_process';
import { readFileSync } from 'node:fs';

const read = (path) => readFileSync(new URL(`../../${path}`, import.meta.url), 'utf8').replaceAll('\r\n', '\n');
const workflow = read('.github/workflows/ci.yml');
const job = (id) => new RegExp(`^  ${id}:\\n((?: {3}.*\\n|\\n)*)`, 'm').exec(workflow)?.[1] ?? '';
const parts = job('web-e2e');
const gate = job('web-test');

test('the needed check keeps its name, waits for the parts and also runs when one failed or was cancelled', () => {
  assert.match(gate, /^ {4}name: test \(web \+ extension\)$/m);
  assert.match(gate, /^ {4}needs: \[changes, web-e2e\]$/m);
  assert.match(gate, /^ {4}if: always\(\) && needs\.changes\.outputs\.code != 'false'$/m);
  assert.match(gate, /E2E_RESULT: \$\{\{ needs\.web-e2e\.result \}\}/);
  assert.doesNotMatch(gate, /continue-on-error/);
});

test('the needed check is red for each result of the parts but success', { skip: process.platform === 'win32' }, () => {
  const script = /- name: All parts of the browser tests passed\n[\s\S]*?run: \|\n((?: {10}.*\n)+)/.exec(gate)[1];
  const status = (result) => spawnSync('bash', ['-e', '-c', script], { env: { ...process.env, E2E_RESULT: result } }).status;
  assert.equal(status('success'), 0);
  for (const result of ['failure', 'cancelled', 'skipped', '']) assert.notEqual(status(result), 0, result);
});

test('the parts together run the files of "npm run e2e", each file once', () => {
  const list = /^ {8}part: \[([\d, ]+)\]$/m.exec(parts)[1].split(',').map(Number);
  assert.deepEqual(list, list.map((_, i) => i + 1));
  const command = /^ {8}run: node \.\.\/tools\/temp-check\.mjs (node --test .*)$/m.exec(parts)[1];
  assert.ok(command.includes(`--test-shard=\${{ matrix.part }}/${list.length} `), command);
  assert.equal(command.replace(/--test-shard=\$\{\{ matrix\.part \}\}\/\d+ /, ''), JSON.parse(read('web/package.json')).scripts.e2e);
  assert.doesNotMatch(parts, /continue-on-error/);
});

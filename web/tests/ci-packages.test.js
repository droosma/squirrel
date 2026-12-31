// #1174: a package server that does not answer must not hold up a run; deploy/retry.sh gives each call a time limit.
import { test } from 'node:test';
import assert from 'node:assert/strict';
import { spawnSync } from 'node:child_process';
import { mkdtempSync, readFileSync, rmSync } from 'node:fs';
import { tmpdir } from 'node:os';
import { join } from 'node:path';
import { fileURLToPath } from 'node:url';

const root = fileURLToPath(new URL('../../', import.meta.url));
const read = (path) => readFileSync(join(root, path), 'utf8').replaceAll('\r\n', '\n');
const skip = process.platform === 'win32';
const retry = (command, env = {}) => spawnSync('sh', [join(root, 'deploy/retry.sh'), 'the server (x)', ...command], { encoding: 'utf8', env: { ...process.env, ...env } });

test('a command that does not answer is stopped 3 times, and each try says what it waited for', { skip }, () => {
  const { status, stderr } = retry(['sleep', '30'], { RETRY_LIMIT_SECONDS: '1' });
  assert.equal(status, 1);
  for (const n of [1, 2, 3]) assert.match(stderr, new RegExp(`waiting for the server \\(x\\): try ${n} of 3, at most 1 s`));
  assert.match(stderr, /error: gave up after 3 tries, waited for the server \(x\)/);
});

test('a try that works ends the tries', { skip }, () => {
  const folder = mkdtempSync(join(tmpdir(), 'retry-'));
  try {
    const { status, stderr } = retry(['sh', '-c', `mkdir ${folder}/once && exit 7; exit 0`]);
    assert.equal(status, 0, stderr);
    assert.match(stderr, /try 1 of 3 failed \(exit 7\)/);
    assert.doesNotMatch(stderr, /try 3 of 3/);
  } finally {
    rmSync(folder, { recursive: true, force: true });
  }
});

test('3 tries of the default limit cost at most 10 minutes', () => {
  const script = read('deploy/retry.sh');
  const limit = Number(/RETRY_LIMIT_SECONDS:-(\d+)/.exec(script)[1]);
  const kill = Number(/timeout -k (\d+)/.exec(script)[1]);
  assert.equal(limit, 180);
  assert.ok(3 * (limit + kill) <= 600);
});

test('each call of a package server in the workflows and the container tests has the time limit', () => {
  const files = ['.github/workflows/ci.yml', '.github/workflows/deploy-tests.yml', '.github/workflows/mutation.yml',
    'deploy/build-whisper.sh', 'deploy/test/install/common.sh', 'deploy/test/test-guest-config.sh', 'deploy/test/test-ops-ubuntu.sh'];
  const call = /apt-get (-\S+ )*(install|update)\b|apk add|dotnet (tool )?restore|dotnet ef migrations bundle|squirrel\.sh runtime|"\$SH" runtime > \/tmp\/runtime|docker build/;
  // These lines name a call and make none, or ask no server.
  const none = /^\s*#|check "|apt-get install --simulate|grep -q/;
  let seen = 0;
  for (const file of files) {
    for (const line of read(file).split('\n')) {
      if (!call.test(line) || none.test(line)) continue;
      seen++;
      assert.match(line, /retry\.sh/, `${file}: ${line.trim()}`);
    }
  }
  assert.ok(seen >= 18, `${seen} calls`);
  assert.doesNotMatch(read('.github/workflows/ci.yml'), /dotnet build (?!.*--no-restore).*\n|dotnet test tests\/.*-c Release --filter/);
});

test('a package server that does not answer ends a container test at the first call that gives up', () => {
  for (const file of ['deploy/test/test-ops-ubuntu.sh', 'deploy/test/test-guest-config.sh']) {
    const lines = read(file).split('\n');
    lines.forEach((line, i) => {
      if (!line.includes('retry.sh')) return;
      const stops = /exit 1; \}$|\|\| exit 1$/.test(line) || lines.slice(i + 1, i + 3).includes('[ $rc = 0 ] || exit 1');
      assert.ok(stops, `${file}: ${line.trim()}`);
    });
  }
});

test('the install test stops the installer after at most 10 minutes, says so and ends the part', () => {
  const common = read('deploy/test/install/common.sh');
  assert.ok(Number(/installer\(\) \{\s+timeout (\d+) /.exec(common)[1]) <= 600);
  assert.match(common, /\[ "\$status" != 124 \] \|\| echo "error: stopped the installer after 600 s, waited for/);
  assert.match(common, /fail "install exits 0"; exit 1; \}/);
  for (const part of ['common', 'install', 'update', 'move']) {
    for (const [, limit] of read(`deploy/test/install/${part}.sh`).matchAll(/timeout (\d+) docker exec .*squirrel-install\.sh/g)) assert.ok(Number(limit) <= 600, `${part}: ${limit}`);
  }
});

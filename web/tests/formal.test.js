// formal/check.sh with a fake Java, a fake Docker and a fake jar, and the CI filter that starts it (#1082).
import assert from 'node:assert/strict';
import { execFileSync, spawnSync } from 'node:child_process';
import { createHash } from 'node:crypto';
import { chmodSync, existsSync, mkdirSync, mkdtempSync, readFileSync, rmSync, symlinkSync, writeFileSync } from 'node:fs';
import { availableParallelism, tmpdir } from 'node:os';
import { dirname, join } from 'node:path';
import { after, test } from 'node:test';
import { fileURLToPath } from 'node:url';

const root = fileURLToPath(new URL('../../', import.meta.url));
const script = readFileSync(join(root, 'formal/check.sh'), 'utf8');
const made = [];
after(() => made.forEach((dir) => rmSync(dir, { recursive: true, force: true })));

function temp() {
  const dir = mkdtempSync(join(tmpdir(), 'formal-'));
  made.push(dir);
  return dir;
}

function write(path, text, mode) {
  mkdirSync(dirname(path), { recursive: true });
  writeFileSync(path, text);
  if (mode) chmodSync(path, mode);
}

const passes = 'Model checking completed. No error has been found.\n9 states generated, 7 distinct states found, 0 states left on queue.\n';
const breaks = (rule) => `Error: Invariant ${rule} is violated.
State 1: <Initial predicate>
/\\ words = 0
State 2: <UserWrites line 9, col 15 to line 9, col 20 of module M>
/\\ words = 1
State 3: <Overwrite line 10, col 1 to line 10, col 20 of module M>
/\\ words = 0
5 states generated, 3 distinct states found, 1 states left on queue.
`;

// `settings` maps a case to what the fake TLC prints and its exit code.
function check(settings, { jar = 'jar', args = [], java = '21.0.1', docker = true, path = process.env.PATH, free = 16, jobs, ci = '', longest, seconds } = {}) {
  const dir = temp();
  const sha = createHash('sha256').update('jar').digest('hex');
  write(join(dir, 'formal/check.sh'), script.replace(/^sha=.*$/m, `sha=${sha}`).replace(/^longest=.*$/m, (line) => (longest === undefined ? line : `longest=${longest}`)), 0o755);
  write(join(dir, 'formal/M.tla'), '---- MODULE M ----\n\\* step: The user writes\nUserWrites == TRUE\nOverwrite == TRUE\n====\n');
  for (const [name, [output, status]] of Object.entries(settings)) {
    write(join(dir, `formal/M.${name}.cfg`), '');
    write(join(dir, `out/M.${name}.cfg`), output);
    write(join(dir, `out/M.${name}.cfg.status`), String(status));
  }
  write(join(dir, 'meminfo'), `MemTotal: 99999999 kB\nMemAvailable: ${Math.round(free * 1024 * 1024)} kB\n`);
  const tlc = `args="$*"
while [ "$1" != -config ]; do
  case $1 in
    -Djava.io.tmpdir=*) tmp=\${1#*=}; [ -d "$tmp" ] && [ -z "$(ls -A "$tmp")" ] && touch "$tmp/Naturals.tla" || tmp=unusable ;;
  esac
  shift
done
echo "$args" >>"${dir}/java-args"
echo start >>"${dir}/runs"
sleep "\${FAKE_SECONDS:-0}"
echo end >>"${dir}/runs"
cat "${dir}/out/$2"
exit "$(cat "${dir}/out/$2.status")"
`;
  write(join(dir, 'bin/java'), `#!/usr/bin/env bash
if [ "$1" = -version ]; then echo 'openjdk version "${java}"' >&2; exit 0; fi
${tlc}`, 0o755);
  if (docker) {
    write(join(dir, 'bin/docker'), `#!/usr/bin/env bash
printf '%s\\n' "$@" >"${dir}/docker-args"
${tlc}`, 0o755);
  }
  const cached = join(dir, `cache/tla2tools-${/^version=(.*)$/m.exec(script)[1]}.jar`);
  write(cached, jar);
  const run = spawnSync('bash', [join(dir, 'formal/check.sh'), ...args], {
    encoding: 'utf8',
    env: {
      ...process.env, PATH: `${join(dir, 'bin')}:${path}`, TLA_CACHE: join(dir, 'cache'), TLA_MEMINFO: join(dir, 'meminfo'),
      TLA_JOBS: jobs ?? '', FAKE_SECONDS: seconds ?? (jobs !== undefined || free !== 16 ? '1' : '0'), CI: ci,
    },
  });
  const recorded = join(dir, 'docker-args');
  const dockerArgs = existsSync(recorded) ? readFileSync(recorded, 'utf8').trimEnd().split('\n') : null;
  const lines = (name) => (existsSync(join(dir, name)) ? readFileSync(join(dir, name), 'utf8').trimEnd().split('\n') : []);
  let running = 0;
  const atOnce = Math.max(0, ...lines('runs').map((line) => (running += line === 'start' ? 1 : -1)));
  return { status: run.status, out: run.stdout + run.stderr, dir, jar: cached, dockerArgs, atOnce, javaArgs: lines('java-args') };
}

test('a rule that holds and a planted fault that is found pass, with the steps in words', () => {
  const run = check({ today: [passes, 0], 'planted-Kept-blind': [breaks('Kept'), 12] });
  assert.equal(run.status, 0, run.out);
  assert.match(run.out, /^M\.today: 7 situations, \d+ s, ok$/m);
  assert.match(run.out, /^M\.planted-Kept-blind: 3 situations, \d+ s, found as expected\n    1\. The user writes\n    2\. Overwrite$/m);
  assert.doesNotMatch(run.out, /words =/);
});

test('in CI, a setting that takes too long fails, also a planted fault that is found', () => {
  for (const [setting, output] of [['today', [passes, 0]], ['planted-Kept', [breaks('Kept'), 12]]]) {
    const run = check({ [setting]: output }, { ci: 'true', longest: 0, seconds: '2' });
    assert.equal(run.status, 1, run.out);
    assert.match(run.out, /, [1-9]\d* s, FAULT: the setting took more than 0 s, the limit in CI$/m);
  }
});

test('the time limit is 120 s, and it holds only in CI', () => {
  assert.match(script, /^longest=120$/m);
  assert.equal(check({ today: [passes, 0] }, { longest: 0, seconds: '2' }).status, 0);
  assert.equal(check({ today: [passes, 0] }, { ci: 'true', seconds: '2' }).status, 0);
});

test('a broken rule fails the check with its steps', () => {
  const run = check({ today: [breaks('Kept'), 12] });
  assert.equal(run.status, 1, run.out);
  assert.match(run.out, /M\.today: .*FAULT: Kept is broken\n    1\. The user writes/);
});

test('a planted fault that is not found fails the check', () => {
  const run = check({ 'planted-Kept': [passes, 0] });
  assert.equal(run.status, 1, run.out);
  assert.match(run.out, /FAULT: the planted fault was not found: Kept held/);
});

test('a planted fault that breaks another rule fails the check', () => {
  const run = check({ 'planted-Kept': [breaks('Other'), 12] });
  assert.equal(run.status, 1, run.out);
  assert.match(run.out, /FAULT: expected Kept to break, but Other broke$/m);
});

test('a model that TLC cannot run fails the check and shows why', () => {
  const run = check({ today: ['Parse error in module M\n', 150] });
  assert.equal(run.status, 1, run.out);
  assert.match(run.out, /FAULT: TLC stopped \(exit 150\)\nParse error/);
});

test('a planted fault with a model that TLC cannot run names the exit code', () => {
  const run = check({ 'planted-Kept': ['Parse error in module M\n', 150] });
  assert.equal(run.status, 1, run.out);
  assert.match(run.out, /FAULT: expected Kept to break, but TLC stopped \(exit 150\)$/m);
});

test('Java 17 or later runs TLC without Docker', () => {
  const run = check({ today: [passes, 0] }, { java: '17.0.1' });
  assert.equal(run.status, 0, run.out);
  assert.equal(run.dockerArgs, null);
});

test('an older Java runs TLC in Docker, with the model and the jar read only', () => {
  const run = check({ today: [passes, 0] }, { java: '11.0.2' });
  assert.equal(run.status, 0, run.out);
  assert.match(run.out, /^M\.today: 7 situations, \d+ s, ok$/m);
  const image = /^image=(.*)$/m.exec(script)[1];
  assert.deepEqual(run.dockerArgs, [
    'run', '--rm', '--network', 'none', '--memory', '1536m', '--memory-swap', '1536m', '--user', `${process.getuid()}:${process.getgid()}`, '-w', '/formal',
    '-v', `${join(run.dir, 'formal')}:/formal:ro`, '-v', `${run.jar}:/tla2tools.jar:ro`, image,
    'java', '-Xmx1024m', '-XX:+UseParallelGC', '-cp', '/tla2tools.jar', 'tlc2.TLC', '-metadir', '/tmp/states', '-config', 'M.today.cfg', 'M.tla',
  ]);
});

test('Java gets the same memory limit, and each run a temp folder and a state folder of its own', () => {
  const run = check({ first: [passes, 0], second: [passes, 0] });
  assert.equal(run.status, 0, run.out);
  const folders = run.javaArgs.map((args) => {
    assert.match(args, /^-Xmx1024m /);
    const tmp = / -Djava\.io\.tmpdir=(\S+)/.exec(args)[1];
    const states = / -metadir (\S+)/.exec(args)[1];
    assert.equal(dirname(states), dirname(tmp));
    assert.equal(existsSync(tmp), false);
    return dirname(tmp);
  });
  assert.equal(new Set(folders).size, 2);
});

test('a run removes its folder before the next run starts', () => {
  const dir = temp();
  const kept = join(dir, 'kept');
  write(join(dir, 'rm'), `#!/usr/bin/env bash
case "$2" in */run/*) echo "$2" >>"${kept}" ;; esac
exec /bin/rm "$@"
`, 0o755);
  const run = check({ first: [passes, 0], second: [passes, 0] }, { path: `${dir}:${process.env.PATH}` });
  assert.equal(run.status, 0, run.out);
  assert.equal(new Set(readFileSync(kept, 'utf8').trimEnd().split('\n')).size, 2);
});

const six = Object.fromEntries(['a', 'b', 'c', 'd', 'e', 'f'].map((name) => [name, [passes, 0]]));

test('little free memory gives one run at a time, and more memory gives no more than 4', () => {
  assert.equal(check(six, { free: 1 }).atOnce, 1);
  assert.equal(check(six, { free: 2.9 }).atOnce, 1);
  assert.equal(check(six, { free: 3 }).atOnce, Math.min(2, availableParallelism()));
  assert.equal(check(six, { free: 64 }).atOnce, Math.min(4, availableParallelism()));
});

test('TLA_JOBS sets the number of runs at the same time', () => {
  assert.equal(check(six, { free: 1, jobs: '3' }).atOnce, 3);
  const run = check(six, { jobs: 'many' });
  assert.equal(run.status, 1, run.out);
  assert.match(run.out, /TLA_JOBS must be a number of 1 or more, not many/);
});

for (const [name, output, status] of [
  ['TLC itself', 'Error: Java ran out of memory during liveness checking.  Running Java with a larger memory\n', 1],
  ['a Java error', 'Exception in thread "main" java.lang.OutOfMemoryError: Java heap space\n', 1],
  ['a JVM that cannot start', '# There is insufficient memory for the Java Runtime Environment to continue.\n', 1],
  ['a killed run', 'Computing initial states...\n', 137],
  ['a kill after a broken rule', breaks('Kept'), 137],
]) {
  test(`a run without enough memory (${name}) fails the check and does not say that a rule is broken`, () => {
    for (const setting of ['today', 'planted-Kept']) {
      const run = check({ [setting]: [output, status] });
      assert.equal(run.status, 1, run.out);
      assert.match(run.out, new RegExp(`FAULT: TLC ran out of memory \\(exit ${status}\\)$`, 'm'));
      assert.doesNotMatch(run.out, /is broken|to break|The user writes/);
    }
  });
}

test('an older Java without Docker stops with a clear text', () => {
  const tools = temp();
  for (const name of ['bash', 'cat', 'cut', 'dirname', 'head', 'mkdir', 'mktemp', 'rm', 'sed', 'sha256sum']) {
    symlinkSync(execFileSync('bash', ['-c', `command -v ${name}`], { encoding: 'utf8' }).trim(), join(tools, name));
  }
  const run = check({ today: [passes, 0] }, { java: '11.0.2', docker: false, path: tools });
  assert.equal(run.status, 1, run.out);
  assert.match(run.out, /needs Java 17 or later, or Docker/);
});

test('a changed jar stops with a clear text', () => {
  const run = check({ today: [passes, 0] }, { jar: 'other' });
  assert.equal(run.status, 1, run.out);
  assert.match(run.out, /is not tla2tools\.jar 1\.7\.4: its SHA-256 is [0-9a-f]{64}, expected/);
  assert.doesNotMatch(run.out, /situations/);
});

test('a model without a setting and an unknown name fail', () => {
  assert.match(check({}).out, /M has no setting/);
  assert.match(check({ today: [passes, 0] }, { args: ['Nothing'] }).out, /no model Nothing/);
});

const workflow = readFileSync(join(root, '.github/workflows/ci.yml'), 'utf8');

// Runs the `diff` step of the job `changes` for a pull request that changes one file.
function filter(file) {
  const step = /- id: diff\n[\s\S]*?run: \|\n((?: {10}.*\n)+)/.exec(workflow)[1];
  const dir = temp();
  const git = (...args) => execFileSync('git', ['-C', dir, '-c', 'user.name=t', '-c', 'user.email=t@t', '-c', 'commit.gpgsign=false', ...args]);
  git('init', '-q');
  git('commit', '-q', '--allow-empty', '-m', 'base');
  git('branch', 'base');
  write(join(dir, file), 'x');
  git('add', '-A');
  git('commit', '-q', '-m', 'change');
  const output = join(temp(), 'output');
  execFileSync('bash', ['-ec', step], { cwd: dir, env: { ...process.env, EVENT: 'pull_request', BASE: 'base', GITHUB_OUTPUT: output }, stdio: 'ignore' });
  return /^formal=(.*)$/m.exec(readFileSync(output, 'utf8'))[1];
}

test('CI runs the model check for a model, a contract and the workflow, also in a docs-only change', () => {
  for (const file of ['formal/M.tla', 'docs/vault-contract.md', '.github/workflows/ci.yml']) assert.equal(filter(file), 'true', file);
  for (const file of ['docs/extraction.md', 'src/a.cs', 'README.md']) assert.equal(filter(file), 'false', file);
});

test('the CI job of the model check follows that filter and runs the script', () => {
  const job = /\n  formal:\n([\s\S]*?)(?=\n  [a-z][a-z-]*:\n)/.exec(workflow)[1];
  assert.match(job, /if: needs\.changes\.outputs\.formal == 'true'/);
  assert.match(job, /run: formal\/check\.sh$/m);
  assert.match(workflow, /formal: \$\{\{ steps\.diff\.outputs\.formal \}\}/);
});

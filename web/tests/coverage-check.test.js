// tools/coverage-check.mjs stops a change with .NET code that no test runs (D1146).
import { test } from 'node:test';
import assert from 'node:assert/strict';
import { execFileSync, spawnSync } from 'node:child_process';
import { mkdirSync, mkdtempSync, readFileSync, realpathSync, renameSync, rmSync, writeFileSync } from 'node:fs';
import { tmpdir } from 'node:os';
import { dirname, join } from 'node:path';
import { fileURLToPath } from 'node:url';

const root = fileURLToPath(new URL('../../', import.meta.url));
const script = join(root, 'tools/coverage-check.mjs');
const lines = (count) => Array.from({ length: count }, (_, i) => `var a${i + 1} = ${i + 1};`);

// `before` and `after` map a path to its lines (null deletes). `hits` maps a path to { line: hits | [hits, condition] }.
function run({ before = {}, after = {}, moves = [], hits, reports = 1 }) {
  const repo = realpathSync(mkdtempSync(join(tmpdir(), 'coverage-check-')));
  const results = join(repo, '.results');
  const git = (...args) => execFileSync('git', ['-c', 'user.email=t@t', '-c', 'user.name=t', ...args], { cwd: repo, stdio: 'pipe' });
  const put = (files) => {
    for (const [path, content] of Object.entries(files)) {
      if (content === null) rmSync(join(repo, path));
      else {
        mkdirSync(dirname(join(repo, path)), { recursive: true });
        writeFileSync(join(repo, path), `${content.join('\n')}\n`);
      }
    }
  };
  const commit = () => {
    git('add', '-A', '--', '.', ':!.results');
    git('commit', '-q', '--allow-empty', '-m', 'c');
  };
  try {
    git('init', '-q', '-b', 'main');
    put(before);
    commit();
    git('checkout', '-q', '-b', 'change');
    for (const [from, to] of moves) {
      mkdirSync(dirname(join(repo, to)), { recursive: true });
      renameSync(join(repo, from), join(repo, to));
    }
    put(after);
    commit();
    for (let i = 0; i < reports; i++) {
      const classes = Object.entries(hits).map(([path, numbers]) => {
        const rows = Object.entries(numbers).map(([number, value]) => {
          const [count, condition] = [value].flat();
          const branch = condition ? ` branch="True" condition-coverage="${condition}"` : ' branch="False"';
          return `<line number="${number}" hits="${count}"${branch} />`;
        });
        return `<class name="C" filename="${path.slice(4)}"><methods /><lines>${rows.join('')}</lines></class>`;
      });
      mkdirSync(join(results, `r${i}`), { recursive: true });
      writeFileSync(join(results, `r${i}`, 'coverage.cobertura.xml'), `<coverage><sources><source>${repo}/src/</source></sources>${classes.join('')}</coverage>`);
    }
    const done = spawnSync(process.execPath, [script, 'main', results], { cwd: repo, encoding: 'utf8' });
    return { status: done.status, out: done.stdout + done.stderr };
  } finally {
    rmSync(repo, { recursive: true, force: true });
  }
}

const file = 'src/P/A.cs';

test('a changed line without a test fails with its file, line and text', () => {
  const { status, out } = run({ before: { [file]: lines(2) }, after: { [file]: [...lines(2), 'Boom();'] }, hits: { [file]: { 1: 1, 2: 1, 3: 0 } } });
  assert.equal(status, 1);
  assert.match(out, /FAIL src\/P\/A\.cs:3: no test runs this line: Boom\(\);/);
});

test('an old line without a test in a changed file does not stop the change', () => {
  const { status, out } = run({ before: { [file]: lines(2) }, after: { [file]: [...lines(2), 'Run();'] }, hits: { [file]: { 1: 0, 2: 0, 3: 4 } } });
  assert.equal(status, 0, out);
  assert.match(out, /1 lines of code checked, 0 without a test/);
});

test('a moved file has no new line, and an edit in it counts', () => {
  const to = 'src/P/Moved/A.cs';
  const still = run({ before: { [file]: lines(20) }, moves: [[file, to]], hits: { [to]: { 1: 0, 5: 0 } } });
  assert.equal(still.status, 0, still.out);
  const edited = lines(20);
  edited[4] = 'Boom();';
  const changed = run({ before: { [file]: lines(20) }, moves: [[file, to]], after: { [to]: edited }, hits: { [to]: { 1: 0, 5: 0 } } });
  assert.equal(changed.status, 1);
  assert.match(changed.out, /FAIL src\/P\/Moved\/A\.cs:5:/);
  assert.doesNotMatch(changed.out, /A\.cs:1:/);
});

test('a deleted file and a change without .NET code pass', () => {
  const other = 'src/P/B.cs';
  const deleted = run({ before: { [file]: lines(2), [other]: lines(2) }, after: { [other]: null }, hits: { [file]: { 1: 0 } } });
  assert.equal(deleted.status, 0, deleted.out);
  const docs = run({ before: { [file]: lines(2) }, after: { 'README.md': ['x'], 'tests/T/T.cs': lines(1), 'src/P/Migrations/M.cs': lines(1) }, hits: { [file]: { 1: 0 } } });
  assert.equal(docs.status, 0, docs.out);
  assert.match(docs.out, /0 lines of code checked/);
});

test('a missing report fails', () => {
  const { status, out } = run({ before: { [file]: lines(1) }, after: { 'README.md': ['x'] }, hits: {}, reports: 0 });
  assert.equal(status, 1);
  assert.match(out, /FAIL: no coverage report/);
});

test('a project that no report has fails', () => {
  const { status, out } = run({ before: { [file]: lines(1) }, after: { 'src/Q/New.cs': lines(1) }, hits: { [file]: { 1: 1 } } });
  assert.equal(status, 1);
  assert.match(out, /src\/Q\/New\.cs:1: no coverage report has the project src\/Q/);
});

test('one report that runs a line is enough, and half of the branches is a warning', () => {
  const { status, out } = run({ after: { [file]: ['if (x) Run();'] }, hits: { [file]: { 1: [3, '50% (1/2)'] } }, reports: 2 });
  assert.equal(status, 0, out);
  assert.match(out, /WARNING src\/P\/A\.cs:1: the tests take 1 of 2 branches/);
});

test('an exception with a reason passes and is listed; without a reason it fails', () => {
  const body = ['Run();', '// no-test: only a real disk fails here', 'Log();', 'Throw();', 'Stop(); // no-test: the process ends'];
  const hits = { [file]: { 1: 1, 3: 0, 4: 0, 5: 0 } };
  const excused = run({ after: { [file]: body }, hits });
  assert.equal(excused.status, 0, excused.out);
  assert.match(excused.out, /EXCEPTION src\/P\/A\.cs:2: only a real disk fails here/);
  assert.match(excused.out, /EXCEPTION src\/P\/A\.cs:5: the process ends/);
  const bare = run({ after: { [file]: ['Boom(); // no-test:'] }, hits: { [file]: { 1: 0 } } });
  assert.equal(bare.status, 1);
  assert.match(bare.out, /has no reason/);
});

test('CI collects the coverage of the whole suite and runs the check on a pull request', () => {
  const ci = readFileSync(join(root, '.github/workflows/ci.yml'), 'utf8');
  const job = /^  build-test:\n([\s\S]*?)^  azure-emulators:/m.exec(ci)[1];
  assert.equal(job.match(/--collect:"XPlat Code Coverage" --results-directory coverage/g).length, 2);
  assert.match(job, /fetch-depth: 0/);
  assert.match(job, /if: github\.event_name == 'pull_request'\n\s+env:\n\s+BASE: origin\/\$\{\{ github\.base_ref \}\}\n\s+run: node tools\/coverage-check\.mjs "\$BASE" coverage/);
});

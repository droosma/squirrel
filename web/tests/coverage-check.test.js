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

// `before` and `after` map a path to its lines (null deletes). `hits` maps a path to { line: hits | [hits, ...branchHits per report] }.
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
      const module = Object.fromEntries(Object.entries(hits).map(([path, numbers]) => {
        const data = { Lines: {}, Branches: [] };
        for (const [number, value] of Object.entries(numbers)) {
          const [count, ...perReport] = [value].flat();
          data.Lines[number] = count;
          (perReport[i] ?? perReport[0] ?? []).forEach((taken, at) => data.Branches.push({ Line: Number(number), Offset: 1, EndOffset: 2, Path: at, Hits: taken }));
        }
        return [join(repo, path), { C: { 'M()': data } }];
      }));
      mkdirSync(join(results, `r${i}`), { recursive: true });
      writeFileSync(join(results, `r${i}`, 'coverage.json'), JSON.stringify({ 'P.dll': module }));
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
  assert.match(out, /src\/Q\/New\.cs:1: no coverage report has the project src\/Q, .*a test project must reference it/);
});

test('a project that no report has passes with a marker or with only comments, and a marker needs a reason', () => {
  const change = (content) => run({ before: { [file]: lines(1) }, after: { 'src/Q/New.cs': content }, hits: { [file]: { 1: 1 } } });
  const excused = change(['// no-test: needs real hardware', 'class New;']);
  assert.equal(excused.status, 0, excused.out);
  assert.match(excused.out, /EXCEPTION src\/Q\/New\.cs:1: needs real hardware/);
  const comments = change(['// a note', '', '/* more */']);
  assert.equal(comments.status, 0, comments.out);
  const bare = change(['class New; // no-test:']);
  assert.equal(bare.status, 1);
  assert.match(bare.out, /has no reason/);
});

test('a changed line without a branch passes in a statement with an old untaken branch', () => {
  const dto = ['var d = new Dto', '{', '    Note = i.Note ?? "",'];
  const call = 'var d = Make(a ?? b,';
  const cases = [
    { before: [...dto, '};'], after: [...dto, '    Title = i.Title,', '};'], added: 4 },
    { before: ['if (x)', '    Run(1);'], after: ['if (x)', '    Run();'], added: 2 },
    ...['string? name,', 'List<int?>? all, int?[] some, "a ? b && c",', 'x => x.Id,'].map((line) => ({ before: [call, ');'], after: [call, line, ');'], added: 2 })),
  ];
  for (const { before, after, added } of cases) {
    const hits = { ...Object.fromEntries(after.map((_, i) => [i + 1, 1])), 1: [1, [1, 0]] };
    const { status, out } = run({ before: { [file]: before }, after: { [file]: after }, hits: { [file]: hits } });
    assert.equal(status, 0, `${after[added - 1]}\n${out}`);
    assert.match(out, /1 lines of code checked/);
  }
});

test('a changed line that can hold a branch answers for the branches of its statement', () => {
  const added = ['&& c', '|| c', '?? fallback', 'B = x ? y : z,', 'B = x?.Y,', '? y : z', 'is A or B', 'or B', 'and > 1', 'when ready', 'x switch { _ => 1 },'];
  for (const text of [...added, '2 => "b",']) {
    const before = ['var x = y switch', '{', '    1 => "a",', '};'];
    const after = before.toSpliced(3, 0, text);
    const { status, out } = run({ before: { [file]: before }, after: { [file]: after }, hits: { [file]: { 1: [1, [1, 0]], 4: 1 } } });
    assert.equal(status, 1, `${text}\n${out}`);
    assert.match(out, /A\.cs:4: the tests take 1 of 2 branches of the statement at line 1:/);
  }
});

test('a changed line with a branch that no test takes fails', () => {
  const { status, out } = run({ after: { [file]: ['if (x) Run();'] }, hits: { [file]: { 1: [3, [3, 0]] } } });
  assert.equal(status, 1);
  assert.match(out, /FAIL src\/P\/A\.cs:1: the tests take 1 of 2 branches: if \(x\) Run\(\);/);
});

test('the branches and lines of all reports count together', () => {
  const { status, out } = run({ after: { [file]: ['if (x) Run();'] }, hits: { [file]: { 1: [3, [3, 0], [0, 1]] } }, reports: 2 });
  assert.equal(status, 0, out);
});

test('a re-indented old line without a test does not stop the change', () => {
  const after = ['if (on)', '{', '    Old();', '}'];
  const { status, out } = run({ before: { [file]: ['Old();'] }, after: { [file]: after }, hits: { [file]: { 1: 1, 3: 0 } } });
  assert.equal(status, 0, out);
});

test('a marker above a block excuses its lines across braces and long statements, and not the code after the block', () => {
  const block = ['Run();', '// no-test: only a broken disk', 'if (x > 10)', '{', '    Log(a,', '        b);', '', '    return;', '}'];
  const hits = { [file]: { 1: 1, 3: [1, [1, 0]], 5: 0, 6: 0, 8: 0 } };
  const excused = run({ after: { [file]: block }, hits });
  assert.equal(excused.status, 0, excused.out);
  assert.match(excused.out, /EXCEPTION src\/P\/A\.cs:2: only a broken disk/);
  const inner = ['{', '    // no-test: only here', '    Log();', '}', 'Boom();'];
  const outside = run({ after: { [file]: inner }, hits: { [file]: { 3: 0, 5: 0 } } });
  assert.equal(outside.status, 1);
  assert.match(outside.out, /FAIL src\/P\/A\.cs:5:/);
  assert.doesNotMatch(outside.out, /FAIL src\/P\/A\.cs:3:/);
  const past = run({ after: { [file]: ['// no-test: first only', 'Throw();', 'Run();', 'Boom();'] }, hits: { [file]: { 2: 0, 3: 1, 4: 0 } } });
  assert.equal(past.status, 1);
  assert.match(past.out, /FAIL src\/P\/A\.cs:4:/);
});

test('a marker excuses only the first statement or block below it', () => {
  const guards = ['// no-test: only a broken disk', 'if (x > 10)', '{', '    return;', '}', 'if (y is null)', '{', '    Boom();', '}'];
  const two = run({ after: { [file]: guards }, hits: { [file]: { 2: [1, [1, 0]], 4: 0, 6: [1, [1, 0]], 8: 0 } } });
  assert.equal(two.status, 1);
  assert.match(two.out, /FAIL src\/P\/A\.cs:6:/);
  assert.match(two.out, /FAIL src\/P\/A\.cs:8:/);
  assert.doesNotMatch(two.out, /FAIL src\/P\/A\.cs:[24]:/);
  const catches = ['try { Run(); }', '// no-test: only a broken disk', 'catch (IOException)', '{', '    Log("}");', '}', 'catch (Exception)', '{', '    Boom();', '}'];
  const second = run({ after: { [file]: catches }, hits: { [file]: { 1: 1, 5: 0, 9: 0 } } });
  assert.match(second.out, /FAIL src\/P\/A\.cs:9:/);
  assert.doesNotMatch(second.out, /FAIL src\/P\/A\.cs:5:/);
  const chain = ['// no-test: only a broken disk', 'if (a)', '{', '    One();', '}', 'else', '{', '    Two();', '}'];
  const whole = run({ after: { [file]: chain }, hits: { [file]: { 4: 0, 8: 0 } } });
  assert.equal(whole.status, 0, whole.out);
});

test('a new line of an old statement fails when a branch of that statement is not taken', () => {
  const statements = [
    ['var x = a', '    ?? Fallback();'],
    ['var r = new R', '{', '    A = 1,', '    B = f ? 2 : 3,'],
    ['var r = Make(', '    "a;",', '    f ? 2 : 3);'],
    ['var r = items', '    .Where(i => { return i; })', '    .First() ?? none;'],
  ];
  for (const statement of statements) {
    const after = ['Old();', ...statement];
    const last = after.length;
    const hits = Object.fromEntries(after.map((_, i) => [i + 1, 1]));
    hits[2] = [1, [1, 0]];
    const { status, out } = run({ before: { [file]: after.slice(0, -1) }, after: { [file]: after }, hits: { [file]: hits } });
    assert.equal(status, 1, out);
    assert.ok(out.includes(`FAIL src/P/A.cs:${last}: the tests take 1 of 2 branches of the statement at line 2:`), out);
  }
});

test('a branch of the statement before a new line does not stop the change, and a marker above the statement excuses it', () => {
  const before = ['if (x)', '{', '    Old();', '}', 'var y = x ?? z;'];
  const hits = { [file]: { 1: [1, [1, 0]], 3: 1, 5: [1, [1, 0]], 6: 1 } };
  const next = run({ before: { [file]: before }, after: { [file]: [...before, 'Run();'] }, hits });
  assert.equal(next.status, 0, next.out);
  const marked = ['// no-test: no test can take it', 'var x = a', '    ?? b;'];
  const excused = run({ before: { [file]: marked.slice(0, 2) }, after: { [file]: marked }, hits: { [file]: { 2: [1, [1, 0]], 3: 1 } } });
  assert.equal(excused.status, 0, excused.out);
});

test('code that is excluded from coverage needs a reason, and a file without coverage data is named', () => {
  const other = 'src/P/B.cs';
  const bare = run({ after: { [file]: ['[ExcludeFromCodeCoverage]', 'class B;'], [other]: lines(1) }, hits: { [other]: { 1: 1 } } });
  assert.equal(bare.status, 1);
  assert.match(bare.out, /FAIL src\/P\/A\.cs:1: code is excluded from coverage/);
  assert.match(bare.out, /WARNING src\/P\/A\.cs: no coverage data/);
  const excused = run({ after: { [file]: ['// no-test: needs real hardware', '[ExcludeFromCodeCoverage]', 'class B;'], [other]: lines(1) }, hits: { [other]: { 1: 1 } } });
  assert.equal(excused.status, 0, excused.out);
  assert.match(excused.out, /EXCEPTION src\/P\/A\.cs:1: needs real hardware/);
});

test('an exception with a reason passes and is listed; without a reason it fails', () => {
  const body = ['Run();', '// no-test: only a real disk fails here', 'Log();', 'Run();', 'Stop(); // no-test: the process ends'];
  const hits = { [file]: { 1: 1, 3: 0, 4: 1, 5: 0 } };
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
  assert.equal(job.match(/--collect:"XPlat Code Coverage;Format=json" --results-directory coverage/g).length, 2);
  assert.match(job, /fetch-depth: 0/);
  assert.match(job, /if: github\.event_name == 'pull_request'\n\s+env:\n\s+BASE: origin\/\$\{\{ github\.base_ref \}\}\n\s+run: node tools\/coverage-check\.mjs "\$BASE" coverage/);
});

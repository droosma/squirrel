// Fails a change that adds or edits a .NET line which no test runs, or a branch which no test takes (D1146).
// Usage: node tools/coverage-check.mjs <base-ref> <results-dir>
import { execFileSync } from 'node:child_process';
import { existsSync, readdirSync, readFileSync, realpathSync } from 'node:fs';
import { join, relative } from 'node:path';
import { fileURLToPath } from 'node:url';

const reportName = 'coverage.json';
const marker = /\/\/\s*no-test(?![-\w]):?(.*)$/;
const markerAbove = /^\s*\/\/\s*no-test(?![-\w]):?(.*)$/;
const blockBegin = /^\s*\/\/\s*no-test-begin(?![-\w]):?(.*)$/;
const blockEnd = /^\s*\/\/\s*no-test-end(?![-\w])/;
// A line that starts as a comment, or is empty, holds no code.
const noCode = /^\s*($|\/\/|\*|\/\*(?!.*\*\/.*\S))/;
const excluded = /^(?!\s*\/\/).*\[[^\]]*\bExcludeFromCodeCoverage\b/;

export function readReport(json, root, files) {
  for (const module of Object.values(JSON.parse(json))) {
    for (const [path, classes] of Object.entries(module)) {
      const file = relative(root, path).replaceAll('\\', '/');
      const found = files.get(file) ?? { lines: new Map(), methods: new Map() };
      files.set(file, found);
      const at = (number) => {
        if (!found.lines.has(number)) found.lines.set(number, { hits: 0, branches: new Map() });
        return found.lines.get(number);
      };
      for (const [type, methods] of Object.entries(classes)) {
        for (const [method, data] of Object.entries(methods)) {
          const name = `${type}|${method}`;
          const numbers = found.methods.get(name) ?? new Set();
          found.methods.set(name, numbers);
          for (const [number, hits] of Object.entries(data.Lines)) {
            const line = at(Number(number));
            line.hits = Math.max(line.hits, hits);
            numbers.add(Number(number));
          }
          for (const branch of data.Branches) {
            const { branches } = at(branch.Line);
            const key = [name, branch.Offset, branch.EndOffset, branch.Path].join('|');
            branches.set(key, Math.max(branches.get(key) ?? 0, branch.Hits));
          }
        }
      }
    }
  }
  return files;
}

export function changedLines(diff) {
  const changed = new Map();
  let lines = null;
  let header = true;
  for (const text of diff.split('\n')) {
    if (text.startsWith('diff --git ')) {
      header = true;
      lines = null;
      continue;
    }
    if (header && text.startsWith('+++ ')) {
      const path = text.slice(4).replace(/\t$/, '');
      if (path !== '/dev/null') changed.set(path.slice(2), (lines = []));
      continue;
    }
    const hunk = /^@@ -\S+ \+(\d+)(?:,(\d+))? @@/.exec(text);
    if (!hunk) continue;
    header = false;
    const start = Number(hunk[1]);
    for (let i = 0; i < Number(hunk[2] ?? 1); i++) lines?.push(start + i);
  }
  return changed;
}

const inScope = (file) => file.startsWith('src/') && file.endsWith('.cs') && !file.includes('/Migrations/');
const projectOf = (file) => file.split('/').slice(0, 2).join('/');

const taken = (line) => [...line.branches.values()].filter((hits) => hits > 0).length;
const untaken = (line) => line !== undefined && taken(line) < line.branches.size;

// The nearest listed line above `number` in the method of that line; of nested methods, the smallest one.
function listedAbove({ lines, methods }, number) {
  const around = [...methods.values()]
    .map((numbers) => [...numbers].sort((a, b) => a - b))
    .filter((numbers) => numbers[0] <= number && number <= numbers.at(-1))
    .sort((a, b) => a.at(-1) - a[0] - (b.at(-1) - b[0]));
  const at = around[0]?.findLast((other) => other < number);
  return at === undefined ? null : { at, line: lines.get(at) };
}

// A marker excuses its own line, the line directly below it, or the lines up to "no-test-end".
function exceptionFor(source, number) {
  const own = marker.exec(source[number - 1] ?? '') ?? markerAbove.exec(source[number - 2] ?? '');
  if (own) return { at: marker.test(source[number - 1] ?? '') ? number : number - 1, reason: own[1].trim() };
  const isMarker = (text) => blockBegin.test(text) || blockEnd.test(text);
  const at = source.slice(0, number).findLastIndex(isMarker);
  const begin = blockBegin.exec(source[at] ?? '');
  if (!begin || !blockEnd.test(source.slice(number).find(isMarker) ?? '')) return null;
  return { at: at + 1, reason: begin[1].trim() };
}

export function check({ changed, covered, read }) {
  const failures = [];
  const warnings = [];
  const exceptions = new Map();
  const projects = new Set([...covered.keys()].map(projectOf));
  let checked = 0;
  const excuse = (file, exception, where, failure) => {
    if (exception?.reason) exceptions.set(`${file}:${exception.at}`, exception.reason);
    else if (exception) failures.push(`${where}: the exception at line ${exception.at} has no reason: write "// no-test: <reason>"`);
    else failures.push(`${where}: ${failure}`);
  };
  for (const [file, numbers] of changed) {
    if (!inScope(file) || numbers.length === 0) continue;
    const source = read(file).split('\n').map((text) => text.replace(/\r$/, ''));
    if (!projects.has(projectOf(file))) {
      const why = `no coverage report has the project ${projectOf(file)}, so no test loads it: a test project must reference it, or write "// no-test: <reason>"`;
      const before = failures.length;
      for (const number of numbers) {
        if (noCode.test(source[number - 1])) continue;
        excuse(file, exceptionFor(source, number), `${file}:${number}`, why);
        if (failures.length > before) break;
      }
      continue;
    }
    const found = covered.get(file) ?? { lines: new Map(), methods: new Map() };
    if (!covered.has(file)) warnings.push(`${file}: no coverage data, so no line of it is checked`);
    for (const number of numbers) {
      const text = source[number - 1] ?? '';
      const line = found.lines.get(number);
      const exclusion = excluded.test(text);
      if (line || exclusion) checked++;
      let failure;
      if (exclusion) failure = `code is excluded from coverage without "// no-test: <reason>": ${text.trim()}`;
      else if (line?.hits === 0) failure = `no test runs this line: ${text.trim()}`;
      else if (untaken(line)) failure = `the tests take ${taken(line)} of ${line.branches.size} branches: ${text.trim()}`;
      if (failure) excuse(file, exceptionFor(source, number), `${file}:${number}`, failure);
      else if (!line?.branches.size && !noCode.test(text)) {
        // coverlet puts each branch of a statement on the first line of that statement.
        const above = listedAbove(found, number);
        if (above && untaken(above.line)) warnings.push(`${file}:${number}: line ${above.at} above has a branch that no test takes (${taken(above.line)} of ${above.line.branches.size}): ${source[above.at - 1].trim()}`);
      }
    }
  }
  return { checked, failures, warnings, exceptions: [...exceptions].map(([where, reason]) => `${where}: ${reason}`) };
}

function reports(folder) {
  if (!existsSync(folder)) return [];
  return readdirSync(folder, { recursive: true, encoding: 'utf8' })
    .filter((name) => name === reportName || name.endsWith(`/${reportName}`) || name.endsWith(`\\${reportName}`))
    .map((name) => join(folder, name));
}

function main([base, folder]) {
  if (!base || !folder) {
    console.error('usage: node tools/coverage-check.mjs <base-ref> <results-dir>');
    return 2;
  }
  const git = (...args) => execFileSync('git', args, { encoding: 'utf8', maxBuffer: 1 << 28 });
  const root = realpathSync(git('rev-parse', '--show-toplevel').trim());
  const found = reports(folder);
  const covered = new Map();
  for (const report of found) readReport(readFileSync(report, 'utf8'), root, covered);
  if (![...covered.keys()].some(inScope)) {
    console.error(`FAIL: no coverage report of src/ in ${folder} (${found.length} files named ${reportName})`);
    return 1;
  }
  const diff = git('-c', 'core.quotepath=off', 'diff', '-U0', '-M', '-w', '--no-color', '--no-ext-diff', '--src-prefix=a/', '--dst-prefix=b/', `${base}...HEAD`, '--', 'src');
  const result = check({ changed: changedLines(diff), covered, read: (file) => readFileSync(join(root, file), 'utf8') });
  for (const text of result.exceptions) console.log(`EXCEPTION ${text}`);
  for (const text of result.warnings) console.log(`WARNING ${text}`);
  for (const text of result.failures) console.log(`FAIL ${text}`);
  console.log(`coverage of the changed lines: ${found.length} reports, ${result.checked} lines of code checked, ${result.failures.length} without a test, ${result.warnings.length} warnings, ${result.exceptions.length} exceptions`);
  return result.failures.length ? 1 : 0;
}

if (process.argv[1] === fileURLToPath(import.meta.url)) process.exit(main(process.argv.slice(2)));

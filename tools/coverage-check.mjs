// Fails a change that adds or edits a .NET line which no test runs, or a branch which no test takes (D1146).
// Usage: node tools/coverage-check.mjs <base-ref> <results-dir>
import { execFileSync } from 'node:child_process';
import { existsSync, readdirSync, readFileSync, realpathSync } from 'node:fs';
import { join, relative, resolve } from 'node:path';
import { fileURLToPath } from 'node:url';

const reportName = 'coverage.json';
const marker = /\/\/\s*no-test\b:?(.*)$/;
const markerLine = /^\s*\/\/\s*no-test\b:?(.*)$/;
const excluded = /^(?!\s*\/\/).*\[[^\]]*\bExcludeFromCodeCoverage\b/;

export function readReport(json, root, files) {
  for (const module of Object.values(JSON.parse(json))) {
    for (const [path, classes] of Object.entries(module)) {
      const file = relative(root, path).replaceAll('\\', '/');
      const lines = files.get(file) ?? new Map();
      files.set(file, lines);
      const at = (number) => {
        if (!lines.has(number)) lines.set(number, { hits: 0, branches: new Map() });
        return lines.get(number);
      };
      for (const [type, methods] of Object.entries(classes)) {
        for (const [method, data] of Object.entries(methods)) {
          for (const [number, hits] of Object.entries(data.Lines)) {
            const line = at(Number(number));
            line.hits = Math.max(line.hits, hits);
          }
          for (const branch of data.Branches) {
            const { branches } = at(branch.Line);
            const key = [type, method, branch.Offset, branch.EndOffset, branch.Path].join('|');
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
const tested = (line) => line !== undefined && line.hits > 0 && taken(line) === line.branches.size;
const indent = (text) => text.length - text.trimStart().length;

function exceptionFor(source, number, lines) {
  const own = marker.exec(source[number - 1] ?? '');
  if (own) return { at: number, reason: own[1].trim() };
  let outer = indent(source[number - 1] ?? '');
  for (let at = number - 1; at > 0; at--) {
    const text = source[at - 1] ?? '';
    const above = markerLine.exec(text);
    if (above && indent(text) <= outer) return { at, reason: above[1].trim() };
    if (tested(lines.get(at))) return null;
    if (text.trim()) outer = Math.min(outer, indent(text));
  }
  return null;
}

export function check({ changed, covered, read }) {
  const failures = [];
  const warnings = [];
  const exceptions = new Map();
  const projects = new Set([...covered.keys()].map(projectOf));
  let checked = 0;
  for (const [file, numbers] of changed) {
    if (!inScope(file) || numbers.length === 0) continue;
    if (!projects.has(projectOf(file))) {
      failures.push(`${file}:${numbers[0]}: no coverage report has the project ${projectOf(file)}, so no test loads it`);
      continue;
    }
    const lines = covered.get(file) ?? new Map();
    if (!covered.has(file)) warnings.push(`${file}: no coverage data, so no line of it is checked`);
    const source = read(file).split('\n').map((text) => text.replace(/\r$/, ''));
    for (const number of numbers) {
      const text = source[number - 1] ?? '';
      const line = lines.get(number);
      const exclusion = excluded.test(text);
      if (!line && !exclusion) continue;
      checked++;
      if (!exclusion && tested(line)) continue;
      const where = `${file}:${number}`;
      const exception = exceptionFor(source, number, lines);
      if (exception?.reason) exceptions.set(`${file}:${exception.at}`, exception.reason);
      else if (exception) failures.push(`${where}: the exception at line ${exception.at} has no reason: write "// no-test: <reason>"`);
      else if (exclusion) failures.push(`${where}: code is excluded from coverage without "// no-test: <reason>": ${text.trim()}`);
      else if (line.hits === 0) failures.push(`${where}: no test runs this line: ${text.trim()}`);
      else failures.push(`${where}: the tests take ${taken(line)} of ${line.branches.size} branches: ${text.trim()}`);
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

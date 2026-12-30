// Fails a change that adds or edits a .NET line which no test runs (D1146).
// Usage: node tools/coverage-check.mjs <base-ref> <results-dir>
import { execFileSync } from 'node:child_process';
import { existsSync, readdirSync, readFileSync, realpathSync } from 'node:fs';
import { join, relative, resolve } from 'node:path';
import { fileURLToPath } from 'node:url';

const reportName = 'coverage.cobertura.xml';
const marker = /\/\/\s*no-test\b:?(.*)$/;

const unescapeXml = (text) => text.replace(/&lt;/g, '<').replace(/&gt;/g, '>').replace(/&quot;/g, '"').replace(/&apos;/g, "'").replace(/&amp;/g, '&');

export function readReport(xml, root, files) {
  const sources = [...xml.matchAll(/<source>([^<]*)<\/source>/g)].map((m) => unescapeXml(m[1]));
  for (const [, filename, body] of xml.matchAll(/<class\s[^>]*?filename="([^"]*)"[^>]*?(?:\/>|>([\s\S]*?)<\/class>)/g)) {
    const name = unescapeXml(filename);
    const paths = (sources.length ? sources : ['']).map((source) => resolve(root, source, name));
    const path = paths.find(existsSync) ?? paths[0];
    const file = relative(root, path).replaceAll('\\', '/');
    const lines = files.get(file) ?? new Map();
    files.set(file, lines);
    for (const [tag] of (body ?? '').matchAll(/<line\s[^>]*>/g)) {
      const number = Number(/\snumber="(\d+)"/.exec(tag)[1]);
      const hits = Number(/\shits="(\d+)"/.exec(tag)[1]);
      const branches = /\scondition-coverage="[^"(]*\((\d+)\/(\d+)\)"/.exec(tag);
      const line = lines.get(number) ?? { hits: 0, taken: 0, branches: 0 };
      line.hits = Math.max(line.hits, hits);
      if (branches) {
        line.taken = Math.max(line.taken, Number(branches[1]));
        line.branches = Math.max(line.branches, Number(branches[2]));
      }
      lines.set(number, line);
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

// The marker on the line itself, or on a comment line above the run of lines without a test that the line is in.
function exceptionFor(source, number, missed) {
  const own = marker.exec(source[number - 1] ?? '');
  if (own) return { at: number, reason: own[1].trim() };
  let first = number;
  while (missed.has(first - 1)) first--;
  const above = /^\s*\/\/\s*no-test\b:?(.*)$/.exec(source[first - 2] ?? '');
  return above ? { at: first - 1, reason: above[1].trim() } : null;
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
    const lines = covered.get(file);
    if (!lines) continue;
    const source = read(file).split('\n').map((text) => text.replace(/\r$/, ''));
    const missed = new Set([...lines].filter(([, line]) => line.hits === 0).map(([number]) => number));
    for (const number of numbers) {
      const line = lines.get(number);
      if (!line) continue;
      checked++;
      const where = `${file}:${number}`;
      const code = (source[number - 1] ?? '').trim();
      if (line.hits === 0) {
        const exception = exceptionFor(source, number, missed);
        if (!exception) failures.push(`${where}: no test runs this line: ${code}`);
        else if (!exception.reason) failures.push(`${where}: the exception at line ${exception.at} has no reason: write "// no-test: <reason>"`);
        else exceptions.set(`${file}:${exception.at}`, exception.reason);
      } else if (line.taken < line.branches) {
        warnings.push(`${where}: the tests take ${line.taken} of ${line.branches} branches: ${code}`);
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
  const diff = git('-c', 'core.quotepath=off', 'diff', '-U0', '-M', '--no-color', '--no-ext-diff', '--src-prefix=a/', '--dst-prefix=b/', `${base}...HEAD`, '--', 'src');
  const result = check({ changed: changedLines(diff), covered, read: (file) => readFileSync(join(root, file), 'utf8') });
  for (const text of result.exceptions) console.log(`EXCEPTION ${text}`);
  for (const text of result.warnings) console.log(`WARNING ${text}`);
  for (const text of result.failures) console.log(`FAIL ${text}`);
  console.log(`coverage of the changed lines: ${found.length} reports, ${result.checked} lines of code checked, ${result.failures.length} without a test, ${result.warnings.length} warnings, ${result.exceptions.length} exceptions`);
  return result.failures.length ? 1 : 0;
}

if (process.argv[1] === fileURLToPath(import.meta.url)) process.exit(main(process.argv.slice(2)));

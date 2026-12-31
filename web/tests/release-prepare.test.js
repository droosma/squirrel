// deploy/release-prepare.sh on a temporary copy of the files it reads and writes (#792).
import { test } from 'node:test';
import assert from 'node:assert/strict';
import { spawnSync } from 'node:child_process';
import { cpSync, existsSync, mkdirSync, mkdtempSync, readdirSync, readFileSync, rmSync, writeFileSync } from 'node:fs';
import { tmpdir } from 'node:os';
import { dirname } from 'node:path';
import { fileURLToPath } from 'node:url';

const root = fileURLToPath(new URL('../../', import.meta.url));
const changelog = '# Changelog\n\n## [Unreleased]\n\nSee changelog.d/.\n\n## [0.1.0] - 2026-01-01\n\n- old\n';

// The real website, what it links to and what site.test.js reads, so that site.test.js can run on the copy.
function copy(t, entries) {
  const dir = mkdtempSync(`${tmpdir()}/release-`) + '/';
  t.after(() => rmSync(dir, { recursive: true, force: true }));
  const html = readFileSync(`${root}site/index.html`, 'utf8');
  const linked = [...html.matchAll(/github\.com\/droosma\/squirrel\/(?:blob|tree)\/main\/([^"#]+)/g)].map((m) => m[1]);
  for (const path of ['site', 'deploy/release-prepare.sh', 'deploy/release-notes.sh', 'web/package.json', 'web/tests/site.test.js', 'README.md', 'deploy/proxmox/ct/squirrel.sh', ...linked]) {
    mkdirSync(dirname(dir + path), { recursive: true });
    cpSync(root + path, dir + path, { recursive: true });
  }
  mkdirSync(`${dir}changelog.d`);
  writeFileSync(`${dir}changelog.d/README.md`, '# how\n');
  writeFileSync(`${dir}CHANGELOG.md`, changelog);
  for (const [file, text] of Object.entries(entries)) writeFileSync(`${dir}changelog.d/${file}`, text);
  return dir;
}

const run = (command, args, cwd) => {
  // Without NODE_TEST_CONTEXT the nested `node --test` runs and reports as usual.
  const { NODE_TEST_CONTEXT, ...env } = process.env;
  return spawnSync(command, args, { cwd, env, encoding: 'utf8' });
};
const prepare = (dir, version = '0.2.0', opening = 'A & B \\ done.') => run('bash', [`${dir}deploy/release-prepare.sh`, version, '2026-02-03', opening]);
const snapshot = (dir) => [
  readFileSync(`${dir}CHANGELOG.md`, 'utf8'),
  readFileSync(`${dir}site/index.html`, 'utf8'),
  ...readdirSync(`${dir}changelog.d`).sort(),
];

test('the section has the sentence and the entries by kind, the files are gone and the page has the version', (t) => {
  const dir = copy(t, { '3-fixed.md': '- fix three\n', '1-added.md': '\n- add one\n  second line\n\n', '2-fixed.md': '- fix two\n' });
  const result = prepare(dir);
  assert.equal(result.status, 0, result.stderr);

  const notes = run('bash', [`${dir}deploy/release-notes.sh`, '0.2.0']);
  assert.equal(notes.stdout, 'A & B \\ done.\n\n### Added\n\n- add one\n  second line\n\n### Fixed\n\n- fix two\n- fix three\n');
  assert.equal(readFileSync(`${dir}CHANGELOG.md`, 'utf8'),
    changelog.replace('## [0.1.0]', `## [0.2.0] - 2026-02-03\n\n${notes.stdout}\n## [0.1.0]`));
  assert.deepEqual(readdirSync(`${dir}changelog.d`), ['README.md']);
  const site = run(process.execPath, ['--test', 'web/tests/site.test.js'], dir);
  assert.equal(site.status, 0, site.stdout);
});

test('the kinds come in the order Added, Changed, Removed, Fixed, Security', (t) => {
  const kinds = ['security', 'fixed', 'removed', 'changed', 'added'];
  const dir = copy(t, Object.fromEntries(kinds.map((kind, i) => [`${i}-${kind}.md`, `- ${kind}\n`])));
  assert.equal(prepare(dir).status, 0);
  const headings = [...readFileSync(`${dir}CHANGELOG.md`, 'utf8').matchAll(/^### (\w+)$/gm)].map((m) => m[1]);
  assert.deepEqual(headings, ['Added', 'Changed', 'Removed', 'Fixed', 'Security']);
});

for (const [what, entries, version, message] of [
  ['there are no entries', {}, '0.2.0', /no entries/],
  ['a file name has an unknown kind', { '1-added.md': '- a\n', '2-improved.md': '- b\n' }, '0.2.0', /2-improved\.md/],
  ['the section exists', { '1-added.md': '- a\n' }, '0.1.0', /already has a section/],
]) {
  test(`nothing changes and the exit code is 1 when ${what}`, (t) => {
    const dir = copy(t, entries);
    const before = snapshot(dir);
    const result = prepare(dir, version);
    assert.equal(result.status, 1, result.stderr);
    assert.match(result.stderr, message);
    assert.deepEqual(snapshot(dir), before);
    assert.ok(existsSync(`${dir}changelog.d/README.md`));
  });
}

for (const [what, opening, message] of [
  ['more than 3 sentences', 'One. Two! Three? Four.', /has 4 sentences.*at most 3/],
  ['more than 300 characters', `A ${'x'.repeat(298)}.`, /has 301 characters.*at most 300/],
]) {
  test(`an opening text of ${what} stops the script and nothing changes`, (t) => {
    const dir = copy(t, { '1-added.md': '- a\n' });
    const before = snapshot(dir);
    const result = prepare(dir, '0.2.0', opening);
    assert.equal(result.status, 1, result.stderr);
    assert.match(result.stderr, message);
    assert.deepEqual(snapshot(dir), before);
  });
}

test('3 sentences of 300 characters pass, and a version number or an abbreviation ends no sentence', (t) => {
  const start = 'Version 0.30.0 is out, e.g. For Proxmox, i.e. Your server. It is “new.” ';
  const opening = `${start}A ${'é'.repeat(297 - start.length)}.`;
  assert.equal(opening.length, 300);
  const result = prepare(copy(t, { '1-added.md': '- a\n' }), '0.2.0', opening);
  assert.equal(result.status, 0, result.stderr);
});

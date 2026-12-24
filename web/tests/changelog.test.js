// A change adds its changelog entry as a file in changelog.d/, not to CHANGELOG.md, so that parallel changes
// do not conflict (#792, DESIGN.md D57). CI runs this file also for a pull request that changes only docs.
import { test } from 'node:test';
import assert from 'node:assert/strict';
import { readdirSync, readFileSync, statSync } from 'node:fs';
import { fileURLToPath } from 'node:url';

const root = fileURLToPath(new URL('../../', import.meta.url));
const name = /^\d+-(added|changed|fixed|removed|security)\.md$/;
const listItem = /^\s*(?:[-*+]|\d+\.)\s+\S/m;
const where = 'changelog.d/<issue>-<added|changed|fixed|removed|security>.md (see changelog.d/README.md)';

// `files` maps each name in changelog.d/ to its text, or to null for a folder.
export function problems(changelog, files) {
  const found = [];
  const unreleased = /^## \[Unreleased\]$([\s\S]*?)(?=^## |^\[[^\]]+\]: |(?![\s\S]))/m.exec(changelog)?.[1];
  if (unreleased === undefined) found.push('CHANGELOG.md has no "## [Unreleased]" section');
  else if (listItem.test(unreleased)) found.push(`CHANGELOG.md has an entry under "## [Unreleased]": move it to ${where}`);
  for (const [file, text] of Object.entries(files)) {
    if (file === 'README.md' || file.startsWith('.')) continue;
    if (text === null || !name.test(file)) found.push(`changelog.d/${file} has an unknown name: an entry belongs in ${where}`);
    else if (!listItem.test(text)) found.push(`changelog.d/${file} has no list item: write the entry as "- ..."`);
  }
  return found;
}

const changelog = (unreleased) => `# Changelog\n\n## [Unreleased]\n\n${unreleased}\n\n## [0.1.0] - 2026-01-01\n\n- old entry\n`;

test('an entry under [Unreleased] is refused and the message says where it belongs', () => {
  assert.deepEqual(problems(changelog('See changelog.d/.'), { 'README.md': '# x', '7-fixed.md': '- a fix\n' }), []);
  for (const entry of ['- a fix', '### Fixed\n\n* a fix']) {
    const [message, ...rest] = problems(changelog(entry), {});
    assert.match(message, /changelog\.d\/<issue>-<added\|changed\|fixed\|removed\|security>\.md/);
    assert.deepEqual(rest, []);
  }
});

test('a file with an unknown name or without a list item is refused', () => {
  const files = { '7-fix.md': '- a', 'fixed.md': '- a', '8-added.md': 'no list\n', '9-added.md': '', 'sub': null };
  const found = problems(changelog(''), files);
  assert.equal(found.length, 5, found.join('\n'));
});

test('the repository has its changelog entries in changelog.d/', () => {
  const dir = `${root}changelog.d/`;
  const files = Object.fromEntries(readdirSync(dir).map((file) =>
    [file, statSync(dir + file).isDirectory() ? null : readFileSync(dir + file, 'utf8')]));
  assert.deepEqual(problems(readFileSync(`${root}CHANGELOG.md`, 'utf8'), files), []);
});

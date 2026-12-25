// A new design decision is a file in docs/decisions/, not a row in DESIGN.md, so that parallel changes do not
// conflict and do not take the same number (#802). CI runs this file also for a pull request that changes only docs.
import { test } from 'node:test';
import assert from 'node:assert/strict';
import { readdirSync, readFileSync, statSync } from 'node:fs';
import { fileURLToPath } from 'node:url';

const root = fileURLToPath(new URL('../../', import.meta.url));
const lastRow = 145;
const row = /^[ \t]*\|[ \t*]*D(\d+[a-z]?)\b/gm;
const name = /^D([1-9]\d*)\.md$/;
const parts = ['Decision', 'Why', 'Consequences'];
const where = 'docs/decisions/D<issue>.md (see docs/decisions/README.md)';

const partText = (text, part) =>
  new RegExp(`^## ${part}[ \\t]*$([\\s\\S]*?)(?=^## |(?![\\s\\S]))`, 'm').exec(text)?.[1].trim();

// `files` maps each name in docs/decisions/ to its text, or to null for a folder.
export function problems(design, files) {
  const found = [];
  const seen = new Set();
  for (const [, id] of design.matchAll(row)) {
    // D81 has two rows from before this rule.
    const again = seen.has(id) && id !== '81';
    seen.add(id);
    if (again || !(Number(id) <= lastRow)) found.push(`DESIGN.md has a new decision row D${id}: it belongs in ${where}`);
  }
  for (const [file, text] of Object.entries(files)) {
    if (file === 'README.md' || file.startsWith('.')) continue;
    if (text === null || !(Number(name.exec(file)?.[1]) > lastRow)) {
      found.push(`docs/decisions/${file} has an unknown name: a decision belongs in ${where}`);
      continue;
    }
    for (const part of parts) {
      if (!partText(text, part)) found.push(`docs/decisions/${file} has no text under "## ${part}"`);
    }
  }
  return found;
}

const design = readFileSync(`${root}DESIGN.md`, 'utf8');
const dir = `${root}docs/decisions/`;
const files = Object.fromEntries(readdirSync(dir).map((file) =>
  [file, statSync(dir + file).isDirectory() ? null : readFileSync(dir + file, 'utf8')]));
const decision = '# D812\n\n## Decision\n\nA.\n\n## Why\n\nB.\n\n## Consequences\n\nC.\n';

test('a new decision row in DESIGN.md is refused and the message says where it belongs', () => {
  for (const added of ['| D146 | x | y |', '|D812| x | y |', '| **D146** | x | y |', '| D145a | x | y |', '| D145 | x | y |']) {
    const [message, ...rest] = problems(`${design}\n${added}\n`, {});
    assert.match(message ?? '', /docs\/decisions\/D<issue>\.md/, added);
    assert.deepEqual(rest, []);
  }
});

test('an old row may be edited', () => {
  assert.deepEqual(problems(design.replace('| D1 |', '| D1 | *(Superseded by D812.)*'), {}), []);
});

test('a file with an unknown name is refused', () => {
  const found = problems('', { 'D812-x.md': decision, 'd812.md': decision, '812.md': decision, 'D81.md': decision, 'D900.md': null });
  assert.equal(found.length, 5, found.join('\n'));
  for (const message of found) assert.match(message, /unknown name.*docs\/decisions\/D<issue>\.md/);
});

test('a file with a missing or empty part is refused', () => {
  assert.deepEqual(problems('', { 'README.md': '# x', 'D812.md': decision }), []);
  for (const part of parts) {
    const missing = decision.replace(`## ${part}\n`, '');
    const empty = decision.replace(new RegExp(`(## ${part}\n\n)[ABC]\\.\n`), '$1');
    for (const text of [missing, empty]) {
      assert.deepEqual(problems('', { 'D812.md': text }), [`docs/decisions/D812.md has no text under "## ${part}"`]);
    }
  }
});

test('the repository records its new decisions in docs/decisions/', () => {
  assert.deepEqual(problems(design, files), []);
});

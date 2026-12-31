import assert from 'node:assert/strict';
import { execFileSync, spawnSync } from 'node:child_process';
import { mkdtempSync, readFileSync, rmSync, writeFileSync } from 'node:fs';
import { tmpdir } from 'node:os';
import { join } from 'node:path';
import { test } from 'node:test';
import { fileURLToPath } from 'node:url';
import { split, longLines } from '../../tools/contract-lines.mjs';

const script = fileURLToPath(new URL('../../tools/contract-lines.mjs', import.meta.url));
const check = (...args) => spawnSync(process.execPath, [script, '--check', ...args], { encoding: 'utf8' });

function temp(t) {
  const dir = mkdtempSync(join(tmpdir(), 'contract-lines-'));
  t.after(() => rmSync(dir, { recursive: true, force: true }));
  return dir;
}

test('no line of the three contracts has more than one sentence', () => {
  const result = check();
  assert.equal(result.status, 0, result.stderr);
});

const cases = {
  'a paragraph': ['One. Two! Three? Four.', 'One.\nTwo!\nThree?\nFour.'],
  'a list item': ['- One. Two.\n  Three. Four.', '- One.\n  Two.\n  Three.\n  Four.'],
  'a numbered item in a list': ['  12. One. Two.', '  12. One.\n      Two.'],
  'a task item': ['- [ ] One. Two.', '- [ ] One.\n      Two.'],
  'a quote': ['> One. Two.', '> One.\n> Two.'],
  'a list item in a quote': ['> - One. Two.', '> - One.\n>   Two.'],
  'a sentence that ends in code': ['It is `a. B`. `c` follows.', 'It is `a. B`.\n`c` follows.'],
  'a sentence that ends in a bracket': ['It waits (see above.) Then it goes (D47). Then it stops.', 'It waits (see above.)\nThen it goes (D47).\nThen it stops.'],
  'bold that ends a sentence': ['**Failure.** The step stops. **(v8)** The host reads.', '**Failure.**\nThe step stops.\n**(v8)** The host reads.'],
  'a sentence that ends inside a code span': ['- Cite `the model [1][2].` A long text is cut.', '- Cite `the model [1][2].`\n  A long text is cut.'],
  'a wrapped sentence': ['The header must be this site\n(else 403).\n- It learns later, \n  so it reads. Then\n  it stops.', 'The header must be this site (else 403).\n- It learns later, so it reads.\n  Then it stops.'],
  'a wrapped sentence in a quote': ['> One\n> two.', '> One two.'],
  'a file with CRLF line ends': ['One. Two\r\nthree.\r\n```\r\nFour. Five.\r\n```\r\n', 'One.\r\nTwo three.\r\n```\r\nFour. Five.\r\n```\r\n'],
  'a paragraph of a list item after a nested list': ['- a.\n  - b.\n\n    One. Two.', '- a.\n  - b.\n\n    One.\n    Two.'],
  'a name with a dot or a digit': ['It stops. v29 adds it. whisper.cpp reads it.', 'It stops.\nv29 adds it.\nwhisper.cpp reads it.'],
};

for (const [name, [before, after]] of Object.entries(cases)) {
  test(`${name} gets one sentence on each line, and a second run changes nothing`, () => {
    assert.equal(split(before), after);
    assert.equal(split(after), after);
  });
}

const unchanged = {
  'a table': '| A. B. | C. D. |\n|---|---|\n> | E. F. |',
  'a code block': '```text\nOne. Two.\n```\n- item\n\n  ~~~\n  One. Two.\n  ~~~\n> ```\n> One. Two.\n> ```',
  'a longer fence with a shorter one inside': '````\n```\nOne. Two.\n````',
  'an indented code block': 'Text\n\n    One. Two.\n    Three. Four.',
  'an indented code block in a list item': '- Item.\n\n      One. Two.\n      Three\n      four.',
  'code that ends in a sign before a lowercase word': '`Extract.` is here and `…` or `...` was cut.',
  'lines that end in a hard break': 'One  \ntwo\\\nthree.',
  'a heading': '## One. Two.',
  'an abbreviation': 'Some, e.g. `Node.js`, i.e. One, or A vs. B, cf. Contract.',
  'a version number and a file name': 'Version 0.29.0 of docs/capture-contract.md and CLAUDE.md, etc. and more.',
  'code that holds two sentences': 'It says `One. Two.` here and ``a ` b. C.`` there.',
  'a link': 'See [the. Text](docs/a.md "One. Two.") and <https://example.com/a. B>.',
};

for (const [name, text] of Object.entries(unchanged)) {
  test(`${name} stays as it is`, () => {
    assert.equal(split(text), text);
    assert.deepEqual(longLines(text), []);
  });
}

const unsafe = {
  'a next line that would become a block': 'The steps are done. 2. Next. - Not a list. # Not a heading. > Not a quote.',
  'a sentence that starts with a lowercase word': 'The job stops. npm runs it.',
  'a sentence that starts with a placeholder': 'It stops. <word> is the kind.',
};

for (const [name, text] of Object.entries(unsafe)) {
  test(`${name} is not split, and --check names its line`, () => {
    assert.equal(split(text), text);
    assert.deepEqual(longLines(text), [1]);
  });
}

test('--check names each long line and changes nothing; a run without it splits the file', (t) => {
  const file = join(temp(t), 'a.md');
  const text = 'One. Two.\nThree.\n- Four. Five.\n';
  writeFileSync(file, text);

  const found = check(file);
  assert.equal(found.status, 1);
  assert.match(found.stderr, /a\.md:1: more than one sentence/);
  assert.match(found.stderr, /a\.md:3: more than one sentence/);
  assert.doesNotMatch(found.stderr, /a\.md:2:/);
  assert.equal(readFileSync(file, 'utf8'), text);

  execFileSync(process.execPath, [script, file]);
  assert.equal(readFileSync(file, 'utf8'), 'One.\nTwo.\nThree.\n- Four.\n  Five.\n');
  assert.equal(check(file).status, 0);
});

test('two changes to two sentences of one paragraph merge only when each sentence has its line', (t) => {
  const dir = temp(t);
  const merge = (base) => {
    const versions = { ours: base.replace('first', 'changed first'), base, theirs: base.replace('third', 'changed third') };
    for (const [name, text] of Object.entries(versions)) writeFileSync(join(dir, name), text);
    return spawnSync('git', ['merge-file', '-p', 'ours', 'base', 'theirs'], { cwd: dir, encoding: 'utf8' });
  };
  const paragraph = 'The first one. The second one. The third one.\n';

  assert.equal(merge(paragraph).status, 1);
  const merged = merge(split(paragraph));
  assert.equal(merged.status, 0);
  assert.equal(merged.stdout, 'The changed first one.\nThe second one.\nThe changed third one.\n');
});

test('CI runs this test also in a change of only documents', () => {
  const workflow = readFileSync(new URL('../../.github/workflows/ci.yml', import.meta.url), 'utf8');
  const job = /\n  changelog:\n([\s\S]*?)(?=\n  [a-z][a-z-]*:\n)/.exec(workflow)[1];
  assert.doesNotMatch(job, /^    (?:if|needs):/m);
  assert.match(job, /run: node --test .*web\/tests\/contract-lines\.test\.js/);
});

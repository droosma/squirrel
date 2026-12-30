// tools/workflow-state.mjs sees a workflow that somebody switched off (D1146).
import { test } from 'node:test';
import assert from 'node:assert/strict';
import { readFileSync } from 'node:fs';
import { run } from '../../tools/workflow-state.mjs';

function check(list, allowed = {}) {
  const said = [];
  const status = run(list, allowed, (text) => said.push(text));
  return { status, out: said.join('\n') };
}

test('a workflow that is off fails with its name', () => {
  const { status, out } = check(() => [{ name: 'ci', state: 'active' }, { name: 'mutation', state: 'disabled_manually' }]);
  assert.equal(status, 1);
  assert.match(out, /"mutation" is not active \(disabled_manually\)/);
  assert.doesNotMatch(out, /"ci"/);
});

test('a workflow that is off on purpose passes with its reason, and a deleted one is not one', () => {
  const { status, out } = check(() => [{ name: 'orders', state: 'disabled_manually' }, { name: 'old', state: 'deleted' }], { orders: 'no orders in this month' });
  assert.equal(status, 0);
  assert.match(out, /"orders" is off on purpose.*no orders in this month/);
});

test('no answer of GitHub is a warning, not a failure', () => {
  for (const list of [() => { throw new Error('HTTP 502'); }, () => []]) {
    const { status, out } = check(list);
    assert.equal(status, 0);
    assert.match(out, /^::warning::/);
  }
});

test('the changes job of CI runs the check and may read the workflows', () => {
  const ci = readFileSync(new URL('../../.github/workflows/ci.yml', import.meta.url), 'utf8');
  const job = /^  changes:\n([\s\S]*?)^  changelog:/m.exec(ci)[1];
  assert.match(job, /actions: read/);
  assert.match(job, /GH_TOKEN: \$\{\{ github\.token \}\}\n\s+run: node tools\/workflow-state\.mjs/);
});

// tools/workflow-state.mjs sees a workflow that somebody switched off (D1146).
import { test } from 'node:test';
import assert from 'node:assert/strict';
import { readFileSync } from 'node:fs';
import { run, workflowsFromGitHub } from '../../tools/workflow-state.mjs';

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

test('a refusal of GitHub fails, and a rate limit is a warning', () => {
  const refusal = (stderr) => check(() => workflowsFromGitHub(() => {
    throw Object.assign(new Error('Command failed: gh api'), { stderr });
  }, 'o/r'));
  for (const status of [401, 403, 404]) {
    const refused = refusal(`gh: Refused (HTTP ${status})\n`);
    assert.equal(refused.status, 1);
    assert.match(refused.out, /^::error::GitHub refuses the list of the workflows: gh: Refused/);
  }
  const limited = refusal('gh: API rate limit exceeded (HTTP 403)\n');
  assert.equal(limited.status, 0);
  assert.match(limited.out, /^::warning::.*rate limit/);
});

test('an active workflow that is still listed as off is a warning', () => {
  const { status, out } = check(() => [{ name: 'orders', state: 'active' }], { orders: 'no orders in this month' });
  assert.equal(status, 0);
  assert.match(out, /^::warning::.*"orders" is active again/);
});

test('the workflows come from the GitHub API, one name and state on each line', () => {
  let call;
  const list = workflowsFromGitHub((command, args) => {
    call = [command, ...args];
    return '["ci","active"]\n["mutation","disabled_manually"]\n';
  }, 'o/r');
  assert.deepEqual(call, ['gh', 'api', '--paginate', 'repos/o/r/actions/workflows', '--jq', '.workflows[] | [.name, .state] | @json']);
  assert.deepEqual(list, [{ name: 'ci', state: 'active' }, { name: 'mutation', state: 'disabled_manually' }]);
});

test('an answer that cannot be read fails', () => {
  for (const answer of ['<html>', '{"name":"ci"}', '[1,2]']) {
    const { status, out } = check(() => workflowsFromGitHub(() => answer, 'o/r'));
    assert.equal(status, 1, answer);
    assert.match(out, /^::error::The answer of GitHub cannot be read/);
  }
});

test('a job of CI that no job needs runs the check and may read the workflows', () => {
  const ci = readFileSync(new URL('../../.github/workflows/ci.yml', import.meta.url), 'utf8');
  const job = /^  workflows:\n([\s\S]*?)^  changelog:/m.exec(ci)[1];
  assert.match(job, /actions: read/);
  assert.match(job, /GH_TOKEN: \$\{\{ github\.token \}\}\n\s+run: node tools\/workflow-state\.mjs/);
  assert.doesNotMatch(ci, /needs:.*\bworkflows\b/);
});

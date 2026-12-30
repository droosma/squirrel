// Fails when a workflow of this repository is switched off (D1146).
// Usage: GH_TOKEN=... GITHUB_REPOSITORY=owner/name node tools/workflow-state.mjs
import { execFileSync } from 'node:child_process';
import { fileURLToPath } from 'node:url';

export const offOnPurpose = {
  mutation: 'Switched on by hand after the merge of #1146; this line then goes.',
};

export function parseWorkflows(text) {
  return text.split('\n').filter(Boolean).map((line) => {
    const [name, state] = [JSON.parse(line)].flat();
    if (typeof name !== 'string' || typeof state !== 'string') throw new SyntaxError(`not a name and a state: ${line}`);
    return { name, state };
  });
}

export function workflowsFromGitHub(exec = execFileSync, repository = process.env.GITHUB_REPOSITORY) {
  return parseWorkflows(exec('gh', ['api', '--paginate', `repos/${repository}/actions/workflows`, '--jq', '.workflows[] | [.name, .state] | @json'], {
    encoding: 'utf8',
    stdio: ['ignore', 'pipe', 'pipe'],
    timeout: 60_000,
  }));
}

export function run(list = workflowsFromGitHub, allowed = offOnPurpose, log = console.log) {
  let workflows;
  try {
    workflows = list();
    if (workflows.length === 0) throw new Error('the list is empty');
  } catch (error) {
    if (error instanceof SyntaxError) {
      log(`::error::The answer of GitHub cannot be read: ${error.message.split('\n')[0]}`);
      return 1;
    }
    const said = `${error.stderr ?? ''}${error.message}`.trim().split('\n')[0];
    // A refusal stays until somebody repairs it; a rate limit, a timeout or a 5xx does not.
    if (/HTTP 40[134]\b/.test(said) && !/rate limit/i.test(said)) {
      log(`::error::GitHub refuses the list of the workflows: ${said}`);
      return 1;
    }
    log(`::warning::The state of the workflows is not known, GitHub gave no answer: ${said}`);
    return 0;
  }
  let off = 0;
  for (const { name, state } of workflows) {
    if (state === 'deleted') continue;
    if (state === 'active') {
      if (Object.hasOwn(allowed, name)) log(`::warning::The workflow "${name}" is active again. Remove its line from tools/workflow-state.mjs.`);
      continue;
    }
    if (Object.hasOwn(allowed, name)) {
      log(`workflow "${name}" is off on purpose (${state}): ${allowed[name]}`);
      continue;
    }
    off++;
    log(`::error::The workflow "${name}" is not active (${state}). Switch it on (gh workflow enable "${name}") or add it with a reason to tools/workflow-state.mjs.`);
  }
  return off ? 1 : 0;
}

if (process.argv[1] === fileURLToPath(import.meta.url)) process.exit(run());

import { test } from 'node:test';
import assert from 'node:assert/strict';
import { readFileSync } from 'node:fs';

const read = (p) => readFileSync(new URL(p, import.meta.url), 'utf8');

test('the status filter offers every status of the capture contract', () => {
  const section = read('../../docs/capture-contract.md').split('## Item status')[1].split(/\n## /)[0];
  const contract = [...section.matchAll(/^\| `([a-z-]+)` \|/gm)].map((m) => m[1]);
  assert.ok(contract.includes('processed'));
  const select = read('../index.html').match(/<select name="status">([\s\S]*?)<\/select>/)[1];
  const options = [...select.matchAll(/<option value="([^"]+)">/g)].map((m) => m[1]);
  assert.deepEqual([...options].sort(), [...contract].sort());
});

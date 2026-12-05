import { test } from 'node:test';
import assert from 'node:assert/strict';
import { readFileSync } from 'node:fs';

const read = (p) => readFileSync(new URL(p, import.meta.url), 'utf8');

test('the status filter offers every status of the capture contract', () => {
  const section = read('../../docs/capture-contract.md').split('## Item status')[1].split(/\n## /)[0];
  const contract = [...section.matchAll(/^\| `([a-z-]+)` \|/gm)].map((m) => m[1]);
  assert.ok(contract.includes('processed'));
  const html = read('../index.html');
  const options = [...html.matchAll(/<input type="checkbox" name="status" value="([^"]+)"/g)].map((m) => m[1]);
  const sent = options.flatMap((v) => (v === 'blocked' ? ['blocked-auth', 'blocked-quota'] : [v]));
  assert.deepEqual([...sent].sort(), [...contract].sort());
});

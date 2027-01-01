// Runs a command with an empty folder as TMPDIR, and fails when the command leaves an entry there (#1283).
//   node tools/temp-check.mjs <command> [argument...]
import { spawnSync } from 'node:child_process';
import { mkdtempSync, readdirSync, rmSync } from 'node:fs';
import { tmpdir } from 'node:os';
import { basename, join } from 'node:path';

// Not from a test: Node keeps its compiled code here, and "dotnet test" leaves empty folders with 6 random characters.
// A test cannot make such a folder itself: web/tests/temp-check.test.js allows only TempFolder in tests/.
function isOfRuntime(dir, entry, command) {
  if (entry.name === 'node-compile-cache') return true;
  return basename(command) === 'dotnet' && entry.isDirectory() && /^[A-Za-z0-9]{6}$/.test(entry.name) && readdirSync(join(dir, entry.name)).length === 0;
}

const [command, ...args] = process.argv.slice(2);
if (!command) {
  console.error('usage: node tools/temp-check.mjs <command> [argument...]');
  process.exit(2);
}
const dir = mkdtempSync(join(tmpdir(), 'temp-check-'));
let status = 1;
try {
  const run = spawnSync(command, args, { stdio: 'inherit', env: { ...process.env, TMPDIR: dir } });
  if (run.error) console.error(`temp-check: ${run.error.message}`);
  status = run.status ?? 1;
  const left = readdirSync(dir, { withFileTypes: true }).filter((entry) => !isOfRuntime(dir, entry, command)).map((entry) => entry.name).sort();
  if (left.length) {
    console.error(`temp-check: ${left.length} entries are left in the temporary folder. Each test removes what it makes:`);
    for (const name of left) console.error(`  ${name}`);
    status ||= 1;
  }
} finally {
  rmSync(dir, { recursive: true, force: true });
}
process.exitCode = status;

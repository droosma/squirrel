// #1170: the start of the browser for the browser tests, with a false Chrome.
import { test } from 'node:test';
import assert from 'node:assert/strict';
import { chmodSync, existsSync, mkdtempSync, readFileSync, rmSync, writeFileSync } from 'node:fs';
import { tmpdir } from 'node:os';
import { join } from 'node:path';
import { browserPids, launch } from '../e2e/browser.mjs';

const skip = process.platform === 'win32' && 'the false Chrome is a script with a shebang';

// What each false Chrome does. `start` counts from 1; `profile` is its --user-data-dir.
const OPENS_PORT = `
  const { createHash } = await import('node:crypto');
  const { createServer } = await import('node:http');
  const server = createServer();
  server.on('upgrade', (request, socket) => {
    const accept = createHash('sha1').update(request.headers['sec-websocket-key'] + '258EAFA5-E914-47DA-95CA-C5AB0DC85B11').digest('base64');
    socket.write('HTTP/1.1 101 Switching Protocols\\r\\nUpgrade: websocket\\r\\nConnection: Upgrade\\r\\nSec-WebSocket-Accept: ' + accept + '\\r\\n\\r\\n');
    const answer = Buffer.from('{"id":1,"result":{}}');
    socket.once('data', () => socket.write(Buffer.concat([Buffer.from([0x81, answer.length]), answer])));
    socket.on('error', () => {});
  });
  server.listen(0, '127.0.0.1', () => fs.writeFileSync(profile + '/DevToolsActivePort', server.address().port + '\\n/devtools/browser/false'));`;
const HANGS = `
  for (let line = 1; line <= 50; line++) console.error('line ' + line + ' of start ' + start);
  setInterval(() => {}, 1000);`;
const ENDS = `
  console.error('cannot begin, start ' + start);
  process.exitCode = 7;`;
// One child stays in the process group, one leaves it and names the profile (as the crash handler of Chrome does).
const LEAVES_CHILDREN = `
  const { spawn } = await import('node:child_process');
  const wait = ['-e', 'setInterval(() => {}, 1000)'];
  for (const [args, detached] of [[wait, false], [[...wait, profile], true]]) {
    const child = spawn(process.execPath, args, { stdio: 'ignore', detached });
    child.unref();
    fs.appendFileSync(dir + '/children', child.pid + '\\n');
  }
  process.exitCode = 3;`;

function falseChrome(t, body) {
  const dir = mkdtempSync(join(tmpdir(), 'false-chrome-'));
  t.after(() => rmSync(dir, { recursive: true, force: true }));
  const exe = join(dir, 'chrome.mjs');
  writeFileSync(exe, `#!${process.execPath}
const fs = await import('node:fs');
const dir = ${JSON.stringify(dir)};
const profile = process.argv.find((a) => a.startsWith('--user-data-dir=')).slice('--user-data-dir='.length);
fs.appendFileSync(dir + '/profiles', profile + '\\n');
const start = fs.readFileSync(dir + '/profiles', 'utf8').trim().split('\\n').length;
${body}
`);
  chmodSync(exe, 0o755);
  const lines = (name) => (existsSync(join(dir, name)) ? readFileSync(join(dir, name), 'utf8').trim().split('\n') : []);
  return { exe, profiles: () => lines('profiles'), children: () => lines('children').map(Number) };
}

const alive = (pid) => {
  try { return !/^\d+ \(.*\) Z/.test(readFileSync(`/proc/${pid}/stat`, 'utf8')); } catch { return false; }
};

async function assertNothingLeft(chrome) {
  const profiles = chrome.profiles();
  assert.equal(new Set(profiles).size, profiles.length, 'each start has a new profile folder');
  for (const profile of profiles) assert.equal(existsSync(profile), false, `${profile} is removed`);
  for (let i = 0; i < 50 && chrome.children().some(alive); i++) await new Promise((resolve) => setTimeout(resolve, 100));
  assert.deepEqual(chrome.children().filter(alive), []);
  assert.deepEqual(browserPids(profiles), []);
}

const warnings = (t) => {
  const warn = t.mock.method(console, 'warn', () => {});
  return () => warn.mock.calls.map((call) => call.arguments.join(' '));
};

test('a browser that opens its port at the second start: the start succeeds and the first failure is in the output', { skip }, async (t) => {
  const chrome = falseChrome(t, `if (start === 1) {${HANGS}} else {${OPENS_PORT}}`);
  const said = warnings(t);
  const browser = await launch({ exe: chrome.exe, startTimeoutMs: 2000 });
  t.after(() => existsSync(browser.profile) && browser.close()); // only when an assert below failed
  assert.equal(said().length, 1);
  assert.match(said()[0], /^Chrome start 1 of 3 failed: no DevTools port after \d+\.\d s, processes running: (1|unknown)\n/);
  assert.match(said()[0], /stderr \(last 40 lines\):\nline 11 of start 1\n[\s\S]*line 50 of start 1$/);
  assert.doesNotMatch(said()[0], /line 10 of start/);
  assert.equal(browser.profile, chrome.profiles()[1]);
  await browser.close();
  assert.equal(chrome.profiles().length, 2);
  await assertNothingLeft(chrome);
});

test('a browser that never opens its port: three starts, then an error with the three reasons', { skip }, async (t) => {
  const chrome = falseChrome(t, HANGS);
  const said = warnings(t);
  await assert.rejects(launch({ exe: chrome.exe, startTimeoutMs: 1000 }), (err) => [1, 2, 3].every((n) =>
    err.message.includes(`Chrome start ${n} of 3 failed: no DevTools port`) && err.message.includes(`line 50 of start ${n}`)));
  assert.equal(said().length, 3);
  assert.equal(chrome.profiles().length, 3);
  await assertNothingLeft(chrome);
});

test('a browser that ends at once: each start says the exit code and does not wait for the time limit', { skip }, async (t) => {
  const chrome = falseChrome(t, ENDS);
  const said = warnings(t);
  const began = Date.now();
  await assert.rejects(launch({ exe: chrome.exe }), /Chrome start 3 of 3 failed: exit code 7, signal null after [\s\S]*cannot begin, start 3/);
  assert.ok(Date.now() - began < 20000);
  assert.equal(said().length, 3);
  await assertNothingLeft(chrome);
});

test('a browser that leaves child processes: each start ends them', { skip: skip || (!existsSync('/proc/self/cmdline') && 'needs /proc') }, async (t) => {
  const chrome = falseChrome(t, LEAVES_CHILDREN);
  warnings(t);
  await assert.rejects(launch({ exe: chrome.exe }), /Chrome start 3 of 3 failed: exit code 3/);
  assert.equal(chrome.children().length, 6);
  await assertNothingLeft(chrome);
});

test('over the pipe, a browser that does not answer is started again; three failed starts are an error', { skip }, async (t) => {
  const chrome = falseChrome(t, HANGS);
  warnings(t);
  await assert.rejects(launch({ exe: chrome.exe, pipe: true, startTimeoutMs: 500 }), /Chrome start 3 of 3 failed: no answer on the DevTools pipe/);
  await assertNothingLeft(chrome);
});

test('a browser file that cannot run is three failed starts, not a crash', async (t) => {
  warnings(t);
  await assert.rejects(launch({ exe: join(tmpdir(), 'no-such-chrome') }), /Chrome start 3 of 3 failed: .*ENOENT/);
});

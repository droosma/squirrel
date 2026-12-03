// Minimal Chrome DevTools Protocol client for headless Edge or Chrome. No third-party packages.
// Set BROWSER_PATH to use another Chromium browser.
import { spawn } from 'node:child_process';
import { existsSync, readdirSync } from 'node:fs';
import { mkdtemp, readdir, readFile, rm } from 'node:fs/promises';
import { homedir, tmpdir } from 'node:os';
import { join } from 'node:path';

const CANDIDATES = [
  process.env.BROWSER_PATH,
  'C:\\Program Files (x86)\\Microsoft\\Edge\\Application\\msedge.exe',
  'C:\\Program Files\\Microsoft\\Edge\\Application\\msedge.exe',
  'C:\\Program Files\\Google\\Chrome\\Application\\chrome.exe',
  '/usr/bin/microsoft-edge',
  '/usr/bin/google-chrome',
  '/usr/bin/chromium',
].filter(Boolean);

// Playwright Chromium download (the only browser on some aarch64 machines): chrome under chromium-N/chrome-linux-arm64 in ~/.cache/ms-playwright.
export function playwrightChromium(cacheDir = join(homedir(), '.cache', 'ms-playwright')) {
  let versions;
  try { versions = readdirSync(cacheDir).sort().reverse(); } catch { return null; } // newest first
  for (const v of versions) {
    for (const dir of ['chrome-linux64', 'chrome-linux-arm64', 'chrome-linux']) {
      const exe = join(cacheDir, v, dir, 'chrome');
      if (v.startsWith('chromium-') && existsSync(exe)) return exe;
    }
  }
  return null;
}

export function findBrowser() {
  return CANDIDATES.find((p) => existsSync(p)) ?? playwrightChromium();
}

const sleep = (ms) => new Promise((resolve) => setTimeout(resolve, ms));

/**
 * Starts the browser and connects over CDP. extraArgs: more command-line switches.
 * pipe: connect over --remote-debugging-pipe instead of a port. CDP allows Extensions.loadUnpacked only over the pipe,
 * and Google Chrome (137 and later) ignores --load-extension, so the extension smoke test uses the pipe.
 */
export async function launch({ extraArgs = [], pipe = false } = {}) {
  const exe = findBrowser();
  if (!exe) throw new Error('No Chromium browser found. Set BROWSER_PATH.');
  const profile = await mkdtemp(join(tmpdir(), 'squirrel-e2e-'));
  const args = [
    '--headless=new', pipe ? '--remote-debugging-pipe' : '--remote-debugging-port=0', `--user-data-dir=${profile}`,
    '--no-first-run', '--no-default-browser-check', '--disable-gpu', '--disable-sync', '--enable-logging=stderr', ...extraArgs, 'about:blank',
  ];
  const proc = spawn(exe, args, { stdio: pipe ? ['ignore', 'ignore', 'pipe', 'pipe', 'pipe'] : ['ignore', 'ignore', 'pipe'] });
  let stderr = '';
  proc.stderr.on('data', (chunk) => { stderr = (stderr + chunk).slice(-8000); });
  let exit = null; // set when the browser process ends
  proc.on('exit', (code, signal) => { exit = `exit code ${code}, signal ${signal}`; });

  const transport = pipe ? pipeTransport(proc) : await socketTransport(profile, proc, () => ({ exe, args, stderr, exit }));
  let nextId = 1;
  const pending = new Map();
  const listeners = [];
  transport.onMessage((text) => {
    const msg = JSON.parse(text);
    if (msg.id && pending.has(msg.id)) {
      const { resolve, reject } = pending.get(msg.id);
      pending.delete(msg.id);
      if (msg.error) reject(new Error(`${msg.error.message} ${msg.error.data ?? ''}`));
      else resolve(msg.result);
    } else if (msg.method) {
      for (const fn of listeners) fn(msg);
    }
  });

  function send(method, params = {}, sessionId = undefined) {
    const id = nextId++;
    transport.send(JSON.stringify({ id, method, params, sessionId }));
    return new Promise((resolve, reject) => {
      pending.set(id, { resolve, reject });
      setTimeout(() => {
        if (pending.delete(id)) reject(new Error(`CDP ${method} timed out`));
      }, 15000);
    });
  }

  return {
    send,
    onEvent: (fn) => listeners.push(fn),
    async newPage(url = 'about:blank') {
      const { targetId } = await send('Target.createTarget', { url });
      const { sessionId } = await send('Target.attachToTarget', { targetId, flatten: true });
      return page(send, sessionId, targetId);
    },
    /** Attaches to an existing target (for example an extension popup or service worker). */
    async attach(targetId) {
      const { sessionId } = await send('Target.attachToTarget', { targetId, flatten: true });
      return page(send, sessionId, targetId);
    },
    async close() {
      try { await send('Browser.close'); } catch { /* already gone */ }
      transport.close();
      await sleep(300);
      proc.kill();
      await rm(profile, { recursive: true, force: true, maxRetries: 5, retryDelay: 200 }).catch(() => {});
    },
  };
}

/** CDP over the pipe: the browser reads fd 3 and writes fd 4. Each message ends with a NUL byte. */
function pipeTransport(proc) {
  const [, , , input, output] = proc.stdio;
  let buffer = '';
  let handler = () => {};
  output.setEncoding('utf8');
  output.on('data', (chunk) => {
    buffer += chunk;
    let end;
    while ((end = buffer.indexOf('\0')) >= 0) {
      const text = buffer.slice(0, end);
      buffer = buffer.slice(end + 1);
      handler(text);
    }
  });
  return {
    send: (text) => input.write(`${text}\0`),
    onMessage: (fn) => { handler = fn; },
    close: () => input.end(),
  };
}

/** CDP over a WebSocket: the browser writes its port to DevToolsActivePort in the profile. */
async function socketTransport(profile, proc, diagnostics) {
  let endpoint = null;
  for (let i = 0; i < 300 && !endpoint; i++) { // a cold start on a CI runner can take more than 10 s
    await sleep(100);
    if (diagnostics().exit) break; // the browser already ended: waiting longer cannot help
    try {
      const [port, path] = (await readFile(join(profile, 'DevToolsActivePort'), 'utf8')).split('\n');
      endpoint = `ws://127.0.0.1:${port.trim()}${path.trim()}`;
    } catch { /* not written yet */ }
  }
  if (!endpoint) {
    const { exe, args, stderr, exit } = diagnostics();
    const profileFiles = await readdir(profile).catch((err) => `unreadable: ${err.message}`);
    proc.kill();
    throw new Error([
      `The browser did not open a DevTools port (${exit ?? 'still running after 30 s'}).`,
      `command: ${exe} ${args.join(' ')}`,
      `profile files: ${JSON.stringify(profileFiles)}`,
      `stderr (last 8000 chars):\n${stderr}`,
    ].join('\n'));
  }

  const ws = new WebSocket(endpoint);
  await new Promise((resolve, reject) => { ws.onopen = resolve; ws.onerror = reject; });
  return {
    send: (text) => ws.send(text),
    onMessage: (fn) => { ws.onmessage = (event) => fn(event.data); },
    close: () => ws.close(),
  };
}

function page(send, sessionId, targetId) {
  const api = {
    targetId,
    sessionId,
    async evaluate(expression) {
      const { result, exceptionDetails } = await send('Runtime.evaluate', { expression, awaitPromise: true, returnByValue: true }, sessionId);
      if (exceptionDetails) throw new Error(exceptionDetails.exception?.description ?? exceptionDetails.text);
      return result.value;
    },
    /** Polls the expression until it returns a truthy value. Navigation errors count as "not yet". */
    async waitFor(expression, { timeout = 10000, what = expression } = {}) {
      const end = Date.now() + timeout;
      let last = null;
      while (Date.now() < end) {
        try {
          const value = await api.evaluate(expression);
          if (value) return value;
        } catch (err) {
          last = err;
        }
        await sleep(100);
      }
      throw new Error(`Timed out waiting for: ${what}${last ? ` (last error: ${last.message})` : ''}`);
    },
    async goto(url) {
      await send('Page.navigate', { url }, sessionId);
      await api.waitFor(`location.href === ${JSON.stringify(url)} && document.readyState === 'complete'`, { what: `load ${url}` });
    },
    /** Types into a focused input like a user: insertText fires input events. */
    async type(selector, text) {
      await api.evaluate(`document.querySelector(${JSON.stringify(selector)}).focus()`);
      await send('Input.insertText', { text }, sessionId);
    },
    async press(key) {
      const code = key === 'Enter' ? 13 : 0;
      for (const type of ['keyDown', 'keyUp']) {
        await send('Input.dispatchKeyEvent', { type, key, code: key, windowsVirtualKeyCode: code, text: type === 'keyDown' && key === 'Enter' ? '\r' : undefined }, sessionId);
      }
    },
    close: () => send('Target.closeTarget', { targetId }),
  };
  return api;
}

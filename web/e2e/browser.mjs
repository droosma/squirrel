// Minimal Chrome DevTools Protocol client for headless Edge or Chrome. No third-party packages.
// Set BROWSER_PATH to use another Chromium browser.
import { spawn } from 'node:child_process';
import { existsSync, readdirSync, readFileSync, rmSync } from 'node:fs';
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

const WAIT_MS = 30000;

export async function until(read, what, timeout = WAIT_MS) {
  const end = Date.now() + timeout;
  while (Date.now() < end) {
    const value = read();
    if (value) return value;
    await sleep(100);
  }
  throw new Error(`Timed out waiting for: ${what}`);
}

// Browsers that must not outlive this process. Each profile folder name carries the pid of its owner.
const live = new Set();
const PROFILE_PREFIX = 'squirrel-e2e-';
const REMOVE = { recursive: true, force: true, maxRetries: 5, retryDelay: 200 };
const TMPDIR_MAX = 60;
let handlersInstalled = false;

/** Kills the browser with its renderers and zygotes: it leads its own process group (not on Windows). */
function killTree(proc) {
  if (!proc.pid) return; // the spawn failed
  if (process.platform === 'win32') { proc.kill(); return; }
  try { process.kill(-proc.pid, 'SIGKILL'); } catch { /* already gone */ }
}

/** Synchronous, because an 'exit' handler cannot wait. */
function killAll() {
  for (const { proc, profile } of live) {
    killTree(proc);
    try { rmSync(profile, REMOVE); } catch { /* the next run removes it */ }
  }
  live.clear();
}

function installHandlers() {
  if (handlersInstalled) return;
  handlersInstalled = true;
  process.on('exit', killAll);
  for (const signal of ['SIGINT', 'SIGTERM', 'SIGHUP']) {
    process.once(signal, () => {
      killAll();
      if (process.listenerCount(signal) === 0) process.kill(process.pid, signal); // keep the default: end by this signal
    });
  }
}

function isRunning(pid) {
  try { process.kill(pid, 0); return true; } catch (err) { return err.code === 'EPERM'; }
}

/**
 * Ends the browsers and removes the profiles of test processes that no longer run. A process ended with SIGKILL runs no handler.
 * The process search needs /proc (Linux).
 */
export function reapStale(dir = tmpdir()) {
  const stale = readdirSync(dir)
    .filter((name) => {
      const owner = new RegExp(`^${PROFILE_PREFIX}(\\d+)-\\w{6}$`).exec(name)?.[1];
      return owner && !isRunning(Number(owner));
    })
    .map((name) => join(dir, name));
  if (!stale.length) return;
  for (const pid of browserPids(stale)) {
    try { process.kill(pid, 'SIGKILL'); } catch { /* already gone */ }
  }
  for (const profile of stale) {
    try { rmSync(profile, REMOVE); } catch { /* another user's, or still in use: the next run tries again */ }
  }
}

/** The ids of the processes that use one of these profile folders. */
export function browserPids(profiles) {
  let entries;
  try { entries = readdirSync('/proc'); } catch { return []; }
  return entries.filter((entry) => /^\d+$/.test(entry)).map(Number).filter((pid) => {
    try {
      const cmdline = readFileSync(`/proc/${pid}/cmdline`, 'utf8');
      return profiles.some((profile) => cmdline.includes(profile));
    } catch { return false; }
  });
}

const STARTS = 3;
const LINES_KEPT = 40;

/**
 * Starts the browser and connects over CDP. extraArgs: more command-line switches. exe: another browser than the one found.
 * pipe: connect over --remote-debugging-pipe instead of a port. CDP allows Extensions.loadUnpacked only over the pipe,
 * and Google Chrome (137 and later) ignores --load-extension, so the extension smoke test uses the pipe.
 * A start that fails (no connection in startTimeoutMs, or the browser ends) is tried again, at most 3 starts in total.
 */
export async function launch({ extraArgs = [], pipe = false, exe = findBrowser(), startTimeoutMs = 30000 } = {}) {
  if (!exe) throw new Error('No Chromium browser found. Set BROWSER_PATH.');
  reapStale();
  installHandlers();
  const failures = [];
  let started;
  for (let n = 1; n <= STARTS && !started; n++) {
    try {
      started = await start(exe, extraArgs, pipe, startTimeoutMs);
    } catch (err) {
      failures.push(`Chrome start ${n} of ${STARTS} failed: ${err.message}`);
      console.warn(failures.at(-1));
    }
  }
  if (!started) throw new Error(`The browser did not start.\n${failures.join('\n')}`);
  const { entry, transport } = started;
  const { proc, profile } = entry;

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
      // Cleared with the answer: a timer that stays would hold the test process open for 15 s after its last test.
      const timer = setTimeout(() => {
        if (pending.delete(id)) reject(new Error(`CDP ${method} timed out`));
      }, 15000);
      pending.set(id, {
        resolve: (value) => { clearTimeout(timer); resolve(value); },
        reject: (err) => { clearTimeout(timer); reject(err); },
      });
    });
  }

  return {
    profile,
    send,
    onEvent: (fn) => listeners.push(fn),
    async newPage(url = 'about:blank') {
      const { targetId } = await send('Target.createTarget', { url: 'about:blank' });
      const { sessionId } = await send('Target.attachToTarget', { targetId, flatten: true });
      await send('Network.enable', {}, sessionId);
      if (url !== 'about:blank') await send('Page.navigate', { url }, sessionId);
      return page(send, sessionId, targetId, (fn) => listeners.push(fn));
    },
    /** Attaches to an existing target (for example an extension popup or service worker). */
    async attach(targetId) {
      const { targetInfo } = await send('Target.getTargetInfo', { targetId });
      const { sessionId } = await send('Target.attachToTarget', { targetId, flatten: true });
      if (targetInfo.type === 'page') await send('Network.enable', {}, sessionId);
      return page(send, sessionId, targetId, (fn) => listeners.push(fn));
    },
    async close() {
      try { await send('Browser.close'); } catch { /* already gone */ }
      transport.close();
      await sleep(300);
      await end(entry);
    },
  };
}

/** One start with its own profile folder. A start that fails leaves no process and no folder. */
async function start(exe, extraArgs, pipe, timeoutMs) {
  const profile = await mkdtemp(join(tmpdir(), `${PROFILE_PREFIX}${process.pid}-`));
  const args = [
    '--headless=new', pipe ? '--remote-debugging-pipe' : '--remote-debugging-port=0', `--user-data-dir=${profile}`,
    '--no-first-run', '--no-default-browser-check', '--disable-gpu', '--disable-sync', '--enable-logging=stderr', ...extraArgs, 'about:blank',
  ];
  const stdio = pipe ? ['ignore', 'ignore', 'pipe', 'pipe', 'pipe'] : ['ignore', 'ignore', 'pipe'];
  // The browser makes its temporary folders in the profile, so they go with it, also after a kill (#1283).
  // Its socket in such a folder has a path limit: with a long temporary folder it stays outside.
  const env = profile.length <= TMPDIR_MAX ? { ...process.env, TMPDIR: profile } : process.env;
  const began = Date.now();
  const proc = spawn(exe, args, { env, stdio, detached: process.platform !== 'win32' }); // detached: a process group to kill
  const entry = { proc, profile };
  live.add(entry);
  let stderr = '';
  proc.stderr.on('data', (chunk) => { stderr = (stderr + chunk).slice(-64000).split('\n').slice(-LINES_KEPT - 1).join('\n'); });
  let ended = null; // set when the browser process ends, or did not begin
  proc.on('exit', (code, signal) => { ended = `exit code ${code}, signal ${signal}`; });
  proc.on('error', (err) => { ended = err.message; });

  try {
    const transport = await (pipe ? openPipe : openSocket)(entry, () => ended, began + timeoutMs);
    return { entry, transport };
  } catch (err) {
    const reason = ended ?? err.message; // read before the kill below ends it
    const seconds = ((Date.now() - began) / 1000).toFixed(1);
    const processes = existsSync('/proc') ? browserPids([profile]).length : 'unknown';
    const profileFiles = await readdir(profile).catch((e) => `unreadable: ${e.message}`);
    await end(entry);
    throw new Error([
      `${reason} after ${seconds} s, processes running: ${processes}`,
      `command: ${exe} ${args.join(' ')}`,
      `profile files: ${JSON.stringify(profileFiles)}`,
      `stderr (last ${LINES_KEPT} lines):\n${stderr.trimEnd()}`,
    ].join('\n'));
  }
}

/** Ends the browser with all its processes, also one that left its process group, and removes its profile. */
async function end(entry) {
  const { proc, profile } = entry;
  killTree(proc);
  for (let i = 0; i < 50; i++) {
    const pids = browserPids([profile]);
    if (!pids.length) break;
    for (const pid of pids) {
      try { process.kill(pid, 'SIGKILL'); } catch { /* already gone */ }
    }
    await sleep(100);
  }
  await rm(profile, REMOVE).catch(() => {});
  live.delete(entry);
}

/** The pipe is open when the browser answers on it. */
async function openPipe({ proc }, ended, deadline) {
  if (!proc.pid) throw new Error('the browser did not begin');
  const transport = pipeTransport(proc);
  let answered = false;
  transport.onMessage(() => { answered = true; });
  transport.send(JSON.stringify({ id: 0, method: 'Browser.getVersion' }));
  while (!answered) {
    if (ended() || Date.now() >= deadline) throw new Error('no answer on the DevTools pipe');
    await sleep(100);
  }
  return transport;
}

/** CDP over the pipe: the browser reads fd 3 and writes fd 4. Each message ends with a NUL byte. */
function pipeTransport(proc) {
  const [, , , input, output] = proc.stdio;
  let buffer = '';
  let handler = () => {};
  input.on('error', () => {}); // the browser ended: the start or the call reports it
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
async function openSocket({ profile }, ended, deadline) {
  let endpoint = null;
  while (!endpoint) { // a cold start on a CI runner can take more than 10 s
    await sleep(100);
    if (ended() || Date.now() >= deadline) throw new Error('no DevTools port'); // an ended browser: waiting longer cannot help
    try {
      const [port, path] = (await readFile(join(profile, 'DevToolsActivePort'), 'utf8')).split('\n');
      endpoint = `ws://127.0.0.1:${port.trim()}${path.trim()}`;
    } catch { /* not written yet */ }
  }

  const ws = new WebSocket(endpoint);
  await new Promise((resolve, reject) => {
    const timer = setTimeout(() => { ws.close(); reject(new Error('no DevTools connection')); }, Math.max(0, deadline - Date.now()));
    ws.onopen = () => { clearTimeout(timer); resolve(); };
    ws.onerror = () => { clearTimeout(timer); reject(new Error('the DevTools connection failed')); };
  });
  return {
    send: (text) => ws.send(text),
    onMessage: (fn) => { ws.onmessage = (event) => fn(event.data); },
    close: () => ws.close(),
  };
}

const PAGE_PARTS = new Set(['Document', 'Script', 'Stylesheet']);
const FETCH_GRACE_MS = 2000;

export function page(send, sessionId, targetId, onEvent) {
  let lostPart = false;
  const lostFetches = new Set();
  const urls = new Map();
  onEvent(({ method, params, sessionId: from }) => {
    if (from !== sessionId) return;
    if (method === 'Network.requestWillBeSent') urls.set(params.requestId, params.request.url);
    if (method === 'Network.responseReceived' && params.type === 'Document' && params.frameId === targetId) {
      lostPart = false;
      lostFetches.clear();
    }
    if (method === 'Network.loadingFinished') lostFetches.delete(urls.get(params.requestId));
    if (method === 'Network.loadingFailed' && params.errorText === 'net::ERR_NETWORK_CHANGED') {
      if (PAGE_PARTS.has(params.type)) lostPart = true;
      if (params.type === 'Fetch') lostFetches.add(urls.get(params.requestId) ?? params.requestId);
    }
    if (method === 'Network.loadingFinished' || method === 'Network.loadingFailed') urls.delete(params.requestId);
  });
  async function loadAgain(timeout) {
    console.warn('The network of the computer changed and the page lost a part: it loads again.');
    await api.evaluate('window.squirrelLost = true');
    lostPart = false;
    lostFetches.clear();
    await send('Page.reload', {}, sessionId);
    await api.waitFor('!window.squirrelLost', { timeout, what: 'the page that loads again' });
  }
  const api = {
    targetId,
    sessionId,
    async evaluate(expression) {
      const { result, exceptionDetails } = await send('Runtime.evaluate', { expression, awaitPromise: true, returnByValue: true }, sessionId);
      if (exceptionDetails) throw new Error(exceptionDetails.exception?.description ?? exceptionDetails.text);
      return result.value;
    },
    /**
     * Polls the expression until it returns a truthy value. Navigation errors count as "not yet".
     * A page that lost a part to a network change of the computer (Chromium then ends its requests) never gets there: it loads again.
     * A lost fetch loads it again only when the wait is not satisfied after a time, because a page that polls gets the data later.
     * A later good request for the same address, or a new document, repairs the loss.
     */
    async waitFor(expression, { timeout = WAIT_MS, what = expression } = {}) {
      const end = Date.now() + timeout;
      const patient = Date.now() + Math.min(FETCH_GRACE_MS, timeout / 2);
      let last = null;
      let loadedAgain = false;
      while (loadedAgain || Date.now() < end) {
        loadedAgain = false;
        try {
          const value = await api.evaluate(expression).catch((err) => { last = err; });
          if (lostPart || (lostFetches.size && !value && Date.now() >= patient)) {
            await loadAgain(end - Date.now());
            loadedAgain = true;
          } else if (value) return value;
        } catch (err) {
          last = err;
        }
        if (!loadedAgain) await sleep(100);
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
      const code = { Enter: 13, Escape: 27, Tab: 9 }[key] ?? 0;
      for (const type of ['keyDown', 'keyUp']) {
        await send('Input.dispatchKeyEvent', { type, key, code: key, windowsVirtualKeyCode: code, text: type === 'keyDown' && key === 'Enter' ? '\r' : undefined }, sessionId);
      }
    },
    /** The clock and the waits of the page run `factor` times as fast, until it loads again. The clock of the mock API does not. */
    speedUp: (factor) => api.evaluate(`(() => { const real = Date.now.bind(Date), later = window.setTimeout.bind(window), from = real(); Date.now = () => from + (real() - from) * ${factor}; window.setTimeout = (run, ms) => later(run, ms / ${factor}); })()`),
    close: () => send('Target.closeTarget', { targetId }),
  };
  return api;
}

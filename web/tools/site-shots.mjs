// Makes the landing page screenshots (site/assets) from the real PWA on the e2e mock API, and from the real menu of
// deploy/proxmox/ct/squirrel.sh in a pseudo-terminal with stubbed Proxmox commands. All data is made up.
// Run: node web/tools/site-shots.mjs [outDir]   (default: site/assets). Needs a Chromium browser (BROWSER_PATH) and,
// for the install menu, Linux with python3.
import { spawn } from 'node:child_process';
import { chmod, mkdir, mkdtemp, readFile, rm, writeFile } from 'node:fs/promises';
import { tmpdir } from 'node:os';
import { join } from 'node:path';
import { fileURLToPath } from 'node:url';
import { launch } from '../e2e/browser.mjs';
import { createMockApi } from '../e2e/mock-api.mjs';
import { DEMO_ITEMS } from './demo-items.mjs';

const root = fileURLToPath(new URL('../../', import.meta.url));
const out = process.argv[2] ?? join(root, 'site/assets');
const sleep = (ms) => new Promise((r) => setTimeout(r, ms));
const release = /^## \[(\d+\.\d+\.\d+)\]/m.exec(await readFile(join(root, 'CHANGELOG.md'), 'utf8'))[1];

const run = (command, args, options) => new Promise((resolve, reject) => {
  const child = spawn(command, args, { stdio: 'inherit', ...options });
  child.on('error', reject);
  child.on('exit', (code) => (code === 0 ? resolve() : reject(new Error(`${command} exited with ${code}`))));
});

const STUBS = {
  pct: `case "$1" in
  list) printf 'VMID Status Lock Name\\n101 running nginx\\n' ;;
  config) printf 'hostname: nginx\\nnet0: name=eth0,bridge=vmbr0,ip=192.168.1.10/24\\n' ;;
  *) exit 1 ;;
esac`,
  pvesm: `echo 'Name Type Status Total Used Available %'
case "$*" in
  *rootdir*) echo 'local-lvm lvmthin active 0 0 52428800 0%' ;;
  *backup*) echo 'backup pbs active 0 0 104857600 0%' ;;
  *) echo 'local dir active 0 0 104857600 0%' ;;
esac`,
  pvesh: `case "$*" in
  "get /cluster/nextid") echo 105 ;;
  "get /cluster/backup "*) echo '[]' ;;
esac`,
  pveam: ':',
  id: 'echo 0',
  free: `echo '              total used free shared cache available'
echo 'Mem: 0 0 0 0 0 8388608'`,
};

/** The last screen of the install menu, as the terminal got it. */
async function installMenu() {
  const dir = await mkdtemp(join(tmpdir(), 'squirrel-menu-'));
  try {
    const stubs = join(dir, 'stubs');
    await mkdir(stubs);
    for (const [name, body] of Object.entries(STUBS)) {
      await writeFile(join(stubs, name), `#!/bin/sh\n${body}\n`);
      await chmod(join(stubs, name), 0o755);
    }
    const log = join(dir, 'screen');
    const env = { PATH: `${stubs}:${process.env.PATH}`, HOME: dir, TMPDIR: dir, TERM: 'xterm-256color', LANG: 'C.UTF-8' };
    await run('python3', [join(root, 'deploy/test/pty-keys.py'), '22', '76', log, 'expect:Cancel', 'sleep:1', 'send:\\x1b', '--',
      'bash', join(root, 'deploy/proxmox/ct/squirrel.sh'), '--version', `v${release}`], { env });
    const screen = (await readFile(log, 'utf8')).split('\x1b[0m\x1b[?25h')[0];
    return screen.split('\x1b[H\x1b[2J').at(-1);
  } finally {
    await rm(dir, { recursive: true, force: true });
  }
}

const TERMINAL = {
  light: { bg: '#fbf6e6', fg: '#26200f', 64: '#3f6b12', 130: '#8a4b16', 214: '#9a5b00', 166: '#a3420a' },
  dark: { bg: '#0b1318', fg: '#f0ead8', 64: '#9fc45a', 130: '#d39252', 214: '#ffc24d', 166: '#f08a4b' },
};

function terminalPage(screen, colors) {
  const escape = (text) => text.replace(/&/g, '&amp;').replace(/</g, '&lt;');
  const text = screen.replace(/\x1b\[(\d+);1H/, '\r\n').replaceAll('\r', '');
  let style = '';
  const html = text.split(/(\x1b\[[0-9;]*m)/).map((part) => {
    const sgr = /^\x1b\[([0-9;]*)m$/.exec(part);
    if (!sgr) return part && `<span style="${style}">${escape(part)}</span>`;
    const color = /38;5;(\d+)/.exec(sgr[1])?.[1];
    style = color ? `color:${colors[color]};${sgr[1].startsWith('1;') ? 'font-weight:700' : ''}` : '';
    return '';
  }).join('');
  return `<!doctype html><meta charset="utf-8"><body style="margin:0;background:${colors.bg};color:${colors.fg}">
<pre style="margin:0;padding:16px;font:14px/1.3 'DejaVu Sans Mono',Menlo,Consolas,monospace;display:inline-block">${html}</pre>`;
}

const mock = createMockApi();
const base = await mock.listen();
const browser = await launch({ extraArgs: process.env.CI ? ['--no-sandbox'] : [] });
const p = await browser.newPage();
const view = (width, height, mobile) => browser.send('Emulation.setDeviceMetricsOverride', { width, height, deviceScaleFactor: mobile ? 2 : 1, mobile }, p.sessionId);
const scheme = (name) => browser.send('Emulation.setEmulatedMedia', { features: [{ name: 'prefers-color-scheme', value: name }, { name: 'prefers-reduced-motion', value: 'reduce' }] }, p.sessionId);
const capture = async (file, options = {}) => {
  const d = await browser.send('Page.captureScreenshot', options, p.sessionId);
  await writeFile(join(out, `${file}.png`), Buffer.from(d.data, 'base64'));
};
const shot = async (name) => {
  for (const s of ['light', 'dark']) {
    await scheme(s);
    await sleep(800);
    await capture(`${name}-${s}`);
  }
};
const scrollTo = (selector) => p.evaluate(`window.scrollTo(0, document.querySelector(${JSON.stringify(selector)}).getBoundingClientRect().top + scrollY - 8)`);
const rows = (count) => p.waitFor(`document.querySelectorAll('#server-list li').length >= ${count}`, { what: 'rows' });

const reel = {
  id: 'reel', url: 'https://www.instagram.com/reel/abc/', sourceType: 'instagram', status: 'summarised', tags: ['agents', 'ai'],
  title: 'Three habits for coding agents', displayTitle: 'Three habits for coding agents', capturedAt: '2026-12-11T10:00:00.000Z',
  summary: 'A short reel about an article on working with coding agents.',
};
const article = {
  id: 'article', url: 'https://example.com/working-with-coding-agents', status: 'summarised', tags: ['agents', 'ai'],
  title: 'How we work with coding agents', displayTitle: 'How we work with coding agents', capturedAt: '2026-12-11T10:00:01.000Z',
  summary: 'A team describes how it plans, checks and reviews the work of a coding agent.', foundVia: { id: 'reel', title: reel.title },
};
const research = {
  id: 'res1', topicId: 'agents', name: 'Coding agents', question: 'What can I learn from the reel about coding agents?', status: 'ready', stopped: false,
  answer: 'Give the agent a small task, a way to check its own work and a second pair of eyes on the result [1].',
  citations: ['article'],
  findings: [
    { id: 'f1', text: 'Write the plan first and keep each task small [1]', citations: ['article'], kind: 'agree', origin: 'model' },
    { id: 'f2', text: 'Let tests tell the agent when it is done [1][2]', citations: ['article', 'reel'], kind: 'agree', origin: 'model' },
    { id: 'f3', text: 'Review its changes as you review those of a colleague [1]', citations: ['article'], kind: 'one-source', origin: 'model' },
  ],
  questions: [], sources: [article, reel], updatedAt: '2026-12-11T12:00:00.000Z', error: null,
};

try {
  await mkdir(out, { recursive: true });
  mock.seed([...DEMO_ITEMS, reel, article]);
  await view(390, 844, true);
  await p.goto(`${base}/index.html`);
  await rows(7);
  await shot('list');

  await p.evaluate(`(() => {
    const f = document.createElement('form'); f.method = 'POST'; f.action = '/share-target'; f.enctype = 'multipart/form-data';
    for (const [n, v] of Object.entries({ title: ${JSON.stringify(reel.title)}, text: ${JSON.stringify(reel.url)}, url: '' })) {
      const i = document.createElement('input'); i.name = n; i.value = v; f.append(i);
    }
    document.body.append(f); f.submit();
  })()`);
  await p.waitFor(`location.pathname === '/note.html' && !document.getElementById('share').hidden`, { what: 'note page' });
  await p.evaluate(`document.activeElement?.blur()`);
  await shot('note');
  await p.evaluate(`document.querySelector('#share button[type="submit"]').click()`);
  await sleep(1500);

  await p.goto(`${base}/__mock/blank`);
  mock.state.items.clear();
  mock.seed([reel, article]);
  await p.goto(`${base}/index.html?found`);
  await rows(2);
  await scrollTo('#server-list');
  await shot('found');

  mock.state.topics = [{ id: 'agents', name: 'Coding agents', state: 'active', digest: null, itemIds: ['article', 'reel'], entities: {} }];
  mock.state.research = [research];
  await p.goto(`${base}/topics.html?id=agents`);
  await p.waitFor(`document.querySelector('[data-section="sources"] li') !== null`, { what: 'research' });
  await scrollTo('#research');
  await shot('research');

  mock.state.admin = true;
  const [major, minor] = release.split('.').map(Number);
  const [current, latest] = [`${major}.${minor + 1}.0`, `${major}.${minor + 2}.0`]; // the button is in no release yet
  mock.state.update = { current, latest, available: true, state: 'idle', from: null, to: null, message: null, notesUrl: 'https://github.com/droosma/squirrel/releases/latest' };
  await p.goto(`${base}/settings.html`);
  await p.waitFor(`!document.getElementById('version-offer').hidden`, { what: 'update offer' });
  await shot('update');

  mock.state.setup = { key: 'mock-setup-key', wrong: 0, unsaved: false, publicCheck: null, checkResult: { result: 'ok', detail: null } };
  await p.goto(`${base}/__mock/blank`);
  await browser.send('Page.navigate', { url: `${base}/setup#key=mock-setup-key` }, p.sessionId); // the page takes the key out of the address
  await p.waitFor(`location.pathname === '/setup' && document.querySelector('[data-step="start"]:not([hidden])') !== null`, { what: 'setup' });
  await p.evaluate(`document.activeElement?.blur()`);
  await shot('setup');

  const screen = await installMenu();
  for (const s of ['light', 'dark']) {
    await view(720, 460, true);
    await scheme(s);
    await p.goto(`data:text/html;base64,${Buffer.from(terminalPage(screen, TERMINAL[s])).toString('base64')}`);
    await p.waitFor(`document.querySelector('pre') !== null`, { what: 'terminal' });
    const [width, height] = await p.evaluate(`[document.querySelector('pre').offsetWidth, document.querySelector('pre').offsetHeight]`);
    console.log(`menu-${s}: ${width}x${height}`);
    await capture(`menu-${s}`, { captureBeyondViewport: true, clip: { x: 0, y: 0, width, height, scale: 1 } });
  }
} finally {
  await browser.close();
  await mock.close();
}

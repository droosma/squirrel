// The setup page of a new server (#612) in headless Chromium against the mock API with setup open. No real secret.
// Run: cd web && npm run e2e. SHOT=<path prefix> also writes the 390 px and 1280 px screenshots.
import { after, before, beforeEach, test } from 'node:test';
import assert from 'node:assert/strict';
import { mkdtemp, rm, writeFile } from 'node:fs/promises';
import { tmpdir } from 'node:os';
import { join } from 'node:path';
import { launch } from './browser.mjs';
import { createMockApi } from './mock-api.mjs';
import { popup, WAITING } from './restart-popup.mjs';

let mock;
let base;
let browser;
let p;
const exports = [];

const KEY = 'test-setup-key';
const SECRET = 'test-only-client-secret';
const TOKEN = 'sk-ant-oat01-test-only-not-a-real-token';
const SETTINGS = () => ({
  proxyAddress: { source: 'server', isSet: true, value: '10.0.0.5' },
  publicAddress: { source: 'server', isSet: true, value: 'https://squirrel.example.com' },
  'microsoft.clientId': { source: 'server', isSet: false },
  'microsoft.clientSecret': { source: 'server', isSet: false },
  'microsoft.accounts': { source: 'server', isSet: false },
  'github.clientId': { source: 'server', isSet: false },
  'github.clientSecret': { source: 'server', isSet: false },
  'claude.token': { source: 'server', isSet: null },
  'media.enabled': { source: 'server', isSet: null },
  'speech.endpoint': { source: 'server', isSet: null },
  'speech.key': { source: 'server', isSet: null },
});

const width = (w) => browser.send('Emulation.setDeviceMetricsOverride', { width: w, height: 900, deviceScaleFactor: 1, mobile: false }, p.sessionId);
const current = () => p.evaluate(`document.querySelector('[data-step]:not([hidden])')?.dataset.step`);
const on = (step, options) => p.waitFor(`document.querySelector('[data-step="${step}"]')?.hidden === false`, { what: `step ${step}`, ...options });
const inStep = (step, selector) => `document.querySelector('[data-step="${step}"] ${selector}')`;
const nextButton = (step) => inStep(step, step === 'check' ? '[data-next]' : '[type="submit"]');
const next = (step) => p.evaluate(`${nextButton(step)}.click()`);
const disabled = (step) => p.evaluate(`${nextButton(step)}.disabled`);
const skip = (step) => p.evaluate(`${inStep(step, '[data-skip]')}.click()`);
const says = (expression, part) => p.waitFor(`${expression}.textContent.includes(${JSON.stringify(part)})`, { what: part });
const value = (id) => p.evaluate(`document.getElementById('${id}').value`);
const writes = () => mock.state.requests.filter((r) => r.method !== 'GET').map((r) => [r.method, r.path, r.body]);
const sideways = () => p.evaluate(`document.documentElement.scrollWidth > innerWidth`);
const everything = () => p.evaluate(`[...document.querySelectorAll('input, select')].map((i) => i.value).join() + document.documentElement.outerHTML + JSON.stringify(sessionStorage)`);

async function shot(name, w) {
  assert.equal(await sideways(), false, `${name} at ${w}`);
  if (!process.env.SHOT) return;
  await browser.send('Page.bringToFront', {}, p.sessionId); // the check opens a tab, and a hidden tab takes no screenshot
  const { data } = await browser.send('Page.captureScreenshot', { format: 'png', captureBeyondViewport: true }, p.sessionId);
  await writeFile(`${process.env.SHOT}-${name}-${w}.png`, Buffer.from(data, 'base64'));
}

/** A clean tab: no session cookie and nothing remembered. */
async function open() {
  await p.goto(`${base}/__mock/blank`);
  await browser.send('Network.clearBrowserCookies', {}, p.sessionId);
  await p.evaluate(`sessionStorage.clear()`);
  await p.goto(`${base}/setup`);
  await on('key');
}

async function enterKey(key = KEY) {
  await p.evaluate(`document.getElementById('f-key').value = ''`);
  await p.type('#f-key', key);
  await p.press('Enter');
}

/** Puts an export file into the file field of the first step. */
async function chooseExport() {
  const folder = await mkdtemp(join(tmpdir(), 'squirrel-setup-'));
  const file = join(folder, 'squirrel-old.squirrel');
  await writeFile(file, 'the export');
  exports.push(folder);
  const { result: input } = await browser.send('Runtime.evaluate', { expression: `document.getElementById('f-export')` }, p.sessionId);
  await browser.send('DOM.setFileInputFiles', { files: [file], objectId: input.objectId }, p.sessionId);
}

/** Leaves the first step as it is, "Start fresh". */
async function fresh() {
  await on('start');
  await next('start');
  await on('address');
}

/** From the key to the check step, with a GitHub login, no Claude token and no media. */
async function toCheck() {
  await enterKey();
  await fresh();
  await next('address');
  await on('signin');
  await p.type('#f-github-clientId', 'Iv1.demo');
  await p.type('#f-github-clientSecret', SECRET);
  await next('signin');
  await on('claude');
  await skip('claude');
  await on('media');
  await skip('media');
  await on('check');
}

before(async () => {
  mock = createMockApi();
  base = await mock.listen();
  browser = await launch({ extraArgs: process.env.CI ? ['--no-sandbox'] : [] });
  p = await browser.newPage();
});

beforeEach(async () => {
  mock.state.settings = SETTINGS();
  mock.state.setup = { key: KEY, wrong: 0, unsaved: false, publicCheck: null, checkResult: { result: 'ok', detail: null } };
  mock.state.requests.length = 0;
  mock.state.downFrom = 0;
  mock.state.downUntil = 0;
  mock.state.restartDelayMs = 1200;
  mock.state.restartMs = 2500;
  await width(390);
});

after(async () => {
  await browser?.close();
  await mock?.close();
  await Promise.all(exports.map((folder) => rm(folder, { recursive: true, force: true })));
});

test('a wrong key shows a message and the field keeps the focus; a locked address shows the waiting time', async () => {
  await open();
  assert.equal(await p.evaluate(`document.getElementById('key-result').textContent`), ''); // no session yet is no error
  await enterKey('wrong');
  await says(`document.getElementById('key-result')`, 'The key is wrong or was already used.');
  assert.equal(await p.evaluate(`document.activeElement.id`), 'f-key');
  assert.equal(await value('f-key'), 'wrong');
  mock.state.setup.wrong = 5;
  await enterKey();
  await says(`document.getElementById('key-result')`, 'Try again in 15 minutes.');
  assert.equal(await current(), 'key');
});

test('a strip of the welcome picture is above the steps, from this server (#701)', async () => {
  for (const [w, art] of [[390, 'hero-day'], [1280, 'wide-day']]) {
    await width(w);
    await open();
    const strip = await p.evaluate(`getComputedStyle(document.querySelector('header')).backgroundImage`);
    assert.equal(strip, `url("${base}/art/1/${art}.webp")`);
    assert.equal(await p.evaluate(`fetch('/art/1/${art}.webp').then((r) => r.status)`), 200);
  }
});

test('the steps go from the key to the sign-in link, with Restarting on the way', async () => {
  await open();
  await enterKey();
  await fresh();
  assert.equal(await value('f-publicAddress'), 'https://squirrel.example.com');
  await next('address');
  await on('signin');
  assert.deepEqual(await p.evaluate(`[...document.querySelectorAll('#callback-list code')].map((c) => c.textContent)`),
    ['https://squirrel.example.com/signin-oidc', 'https://squirrel.example.com/signin-github']);
  assert.deepEqual(await p.evaluate(`[...document.querySelectorAll('#callback-list a')].map((a) => new URL(a.href).hostname)`),
    ['entra.microsoft.com', 'github.com']);

  // Both providers empty, then only one half: Next is not possible.
  assert.equal(await disabled('signin'), true);
  await p.press('Enter');
  await p.type('#f-github-clientId', 'Iv1.demo');
  assert.equal(await disabled('signin'), true);
  assert.deepEqual(writes().filter(([method]) => method === 'PUT'), []);
  await p.type('#f-github-clientSecret', SECRET);
  assert.equal(await disabled('signin'), false);
  await next('signin');

  await on('claude');
  await says(inStep('claude', 'p'), 'not summarised');
  assert.equal(await disabled('claude'), true);
  await p.type('#f-claude-token', TOKEN);
  await next('claude');
  await on('media');
  await says(inStep('media', 'p'), 'not turned into text');
  await skip('media');

  await on('check');
  await says(`document.getElementById('nginx')`, 'server_name squirrel.example.com;');
  await says(`document.getElementById('nginx')`, `proxy_pass ${base};`);
  await next('check');
  await popup(p).says(WAITING);
  await on('finish', { timeout: 20000 });
  const link = `document.querySelector('#sign-in-links a')`;
  await p.waitFor(`${link} !== null`, { what: 'sign-in link' });
  assert.equal(await p.evaluate(`${link}.textContent`), 'Sign in with GitHub');
  assert.equal(await p.evaluate(`${link}.href`), 'https://squirrel.example.com/.auth/login/github?setup=ticket-github');

  assert.deepEqual(writes(), [
    ['POST', '/setup/unlock', { key: KEY }],
    ['POST', '/setup/check', { settings: { 'github.clientId': 'Iv1.demo', 'github.clientSecret': SECRET } }],
    ['PUT', '/setup/settings', { settings: { 'github.clientId': 'Iv1.demo', 'github.clientSecret': SECRET } }],
    ['PUT', '/setup/settings', { settings: { 'claude.token': TOKEN } }],
    ['POST', '/setup/apply', null],
    ['POST', '/setup/claim', { provider: 'github' }],
  ]);
});

test('a reload keeps the finished steps, shows the saved values and no secret', async () => {
  await open();
  await enterKey();
  await fresh();
  await next('address');
  await on('signin');
  await p.type('#f-github-clientId', 'Iv1.demo');
  await p.type('#f-github-clientSecret', SECRET);
  await next('signin');
  await on('claude');
  await skip('claude'); // a skipped step stores nothing and stays finished too

  await p.goto(`${base}/setup`);
  await on('media');
  await p.evaluate(`${inStep('media', '[data-back]')}.click()`);
  await on('claude');
  await p.evaluate(`${inStep('claude', '[data-back]')}.click()`);
  await on('signin');
  assert.equal(await value('f-github-clientId'), 'Iv1.demo');
  assert.equal(await value('f-github-clientSecret'), '');
  assert.equal(await disabled('signin'), false); // the saved secret counts
  const all = await everything();
  assert.equal(all.includes(SECRET), false);
  assert.equal(all.includes(KEY), false);

  // A new tab has nothing remembered: the saved steps still count.
  await p.evaluate(`sessionStorage.clear()`);
  mock.state.settings.publicAddress = { source: 'stored', isSet: true, value: 'https://squirrel.example.com', updatedAt: '2026-12-23T12:00:00.000Z' };
  await p.goto(`${base}/setup`);
  await on('claude');
});

test('an ended session goes back to the key', async () => {
  await open();
  await enterKey();
  await fresh();
  await browser.send('Network.clearBrowserCookies', {}, p.sessionId);
  await p.type('#f-publicAddress', '/');
  await next('address');
  await on('key');
  await says(`document.getElementById('key-result')`, 'The session ended.');
});

test('the check opens the public address and shows the result', async () => {
  await open();
  await toCheck();
  await p.evaluate(`document.getElementById('run-check').click()`);
  // Headless Chromium may refuse the new tab for a scripted click: the link does the same.
  await p.waitFor(`!document.getElementById('open-check').hidden`, { what: 'check link' });
  await p.evaluate(`fetch(document.getElementById('open-check').href).then(() => true)`);
  await says(`document.getElementById('check-outcome')`, 'The public address works');
});

test('a secret that the provider refuses is said at the field, and is saved only after a fix or "Go on anyway"', async () => {
  mock.state.setup.checks = { github: 'wrong' };
  await open();
  await enterKey();
  await fresh();
  await next('address');
  await on('signin');
  await p.type('#f-github-clientId', 'Iv1.demo');
  await p.type('#f-github-clientSecret', SECRET);
  mock.state.requests.length = 0;
  const warning = `document.getElementById('f-github-clientSecret-wrong')`;
  const goOn = `document.getElementById('go-on')`;
  await next('signin');
  await says(warning, 'GitHub does not accept this client id and secret');
  await p.waitFor(`!${goOn}.hidden`, { what: 'go on' });
  assert.equal(await current(), 'signin');
  const pair = { settings: { 'github.clientId': 'Iv1.demo', 'github.clientSecret': SECRET } };
  assert.deepEqual(writes(), [['POST', '/setup/check', pair]]);
  await shot('signin-wrong', 390);

  await p.type('#f-github-clientSecret', 'x');
  assert.equal(await p.evaluate(`${goOn}.hidden && ${warning}.textContent === ''`), true);
  await next('signin');
  await p.waitFor(`!${goOn}.hidden`, { what: 'go on again' });
  mock.state.requests.length = 0;
  await p.evaluate(`${goOn}.click()`);
  await on('claude');
  assert.deepEqual(writes(), [['PUT', '/setup/settings', { settings: { ...pair.settings, 'github.clientSecret': `${SECRET}x` } }]]);
});

test('the Microsoft accounts are sent with the check and the save, and a refused choice is said at the select', async () => {
  mock.state.setup.checks = { microsoft: 'wrong-accounts' };
  await open();
  await enterKey();
  await fresh();
  await next('address');
  await on('signin');
  await p.type('#f-microsoft-clientId', 'demo-client');
  await p.type('#f-microsoft-clientSecret', SECRET);
  await p.evaluate(`document.getElementById('f-microsoft-accounts').value = 'personal'`);
  mock.state.requests.length = 0;
  await next('signin');
  await says(`document.getElementById('f-microsoft-accounts-wrong')`, 'Check the client id');
  assert.equal(await p.evaluate(`document.activeElement.id`), 'f-microsoft-accounts');
  assert.equal(await p.evaluate(`document.getElementById('f-microsoft-accounts').getAttribute('aria-invalid')`), 'true');
  const settings = { 'microsoft.clientId': 'demo-client', 'microsoft.clientSecret': SECRET, 'microsoft.accounts': 'personal' };
  assert.deepEqual(writes(), [['POST', '/setup/check', { settings }]]);
  mock.state.requests.length = 0;
  await p.evaluate(`document.getElementById('go-on').click()`);
  await on('claude');
  assert.deepEqual(writes(), [['PUT', '/setup/settings', { settings }]]);
});

for (const [status, step] of [[504, 'claude'], [400, 'signin']]) {
  test(`a check of the sign-in secrets that answers ${status} leaves the page at the step ${step}`, async () => {
    mock.state.setup.checkStatus = status;
    await open();
    await enterKey();
    await fresh();
    await next('address');
    await on('signin');
    await p.type('#f-github-clientId', 'Iv1.demo');
    await p.type('#f-github-clientSecret', SECRET);
    mock.state.requests.length = 0;
    await next('signin');
    if (status === 400) await says(inStep('signin', '[data-result]'), '(400)');
    else await on(step);
    assert.equal(await current(), step);
    assert.deepEqual(writes().map(([method]) => method), status === 400 ? ['POST'] : ['POST', 'PUT']);
  });
}

const checkLink = `document.getElementById('open-check')`;
const signInLinks = `document.querySelectorAll('#sign-in-links a')`;
const back = (step) => p.evaluate(`${inStep(step, '[data-back]')}.click()`);

/** Starts a check and returns its address, with the request from the new tab not yet made. */
async function pendingCheck() {
  await open();
  await toCheck();
  // No new tab: the test makes the request itself, when it wants the result.
  await p.evaluate(`window.open = () => null`);
  await p.evaluate(`document.getElementById('run-check').click()`);
  await p.waitFor(`!${checkLink}.hidden`, { what: 'check link' });
  return p.evaluate(`${checkLink}.href`);
}

test('a check that is still pending is polled again after Back and Next', async () => {
  const address = await pendingCheck();
  await back('check');
  await on('media');
  await skip('media');
  await on('check');
  await says(`document.getElementById('check-outcome')`, 'Waiting for the request');
  assert.equal(await p.evaluate(`${checkLink}.hidden`), false);
  await p.evaluate(`fetch(${JSON.stringify(address)}).then(() => true)`);
  await says(`document.getElementById('check-outcome')`, 'The public address works');
});

test('a check that is still pending is polled again after a reload', async () => {
  const address = await pendingCheck();
  await p.goto(`${base}/setup`);
  await on('check');
  await says(`document.getElementById('check-outcome')`, 'Waiting for the request');
  await p.evaluate(`fetch(${JSON.stringify(address)}).then(() => true)`);
  await says(`document.getElementById('check-outcome')`, 'The public address works');
});

/** From the key to the finish step, with a GitHub login. */
async function toFinish() {
  await open();
  await toCheck();
  await next('check');
  await on('finish', { timeout: 20000 });
  await p.waitFor(`${signInLinks}.length === 1`, { what: 'sign-in link' });
}

test('a restart that is not done: Close says what to do, Try again finds the server that is back', async () => {
  Object.assign(mock.state, { restartDelayMs: 0, restartMs: 3_600_000 });
  const minuteIsOver = async () => {
    await p.waitFor(`(() => { const all = performance.getEntriesByType('resource'); const apply = all.find((e) => e.name.endsWith('/setup/apply')); return apply !== undefined && all.some((e) => e.name.endsWith('/health') && e.startTime >= apply.responseEnd); })()`, { what: 'first probe' });
    await p.evaluate(`{ const real = Date.now; Date.now = () => real() + 61000; }`);
  };
  const press = async () => {
    await p.evaluate(`performance.clearResourceTimings()`);
    await next('check');
  };
  const lost = () => popup(p).says('Squirrel is not back', 'On the server, run: systemctl status');
  await open();
  await toCheck();
  await press();
  await popup(p).says(WAITING);
  await minuteIsOver();
  await lost();
  await popup(p).press('Close');
  await popup(p).gone();
  await says(inStep('check', '[data-result]'), 'The restart is not done after 60 seconds.');
  assert.equal(await current(), 'check');
  assert.equal(await disabled('check'), false);

  await press();
  await popup(p).says(WAITING);
  await minuteIsOver();
  await lost();
  mock.state.downUntil = 0;
  mock.state.requests.length = 0;
  await popup(p).press('Try again');
  await on('finish', { timeout: 20000 });
  await popup(p).gone();
  assert.deepEqual(writes().filter(([, path]) => path === '/setup/apply'), []);
});

test('a login that was changed and not restarted yet restarts from the finish step', async () => {
  await toFinish();
  for (const [step, before] of [['finish', 'check'], ['check', 'media'], ['media', 'claude'], ['claude', 'signin']]) {
    await back(step);
    await on(before);
  }
  await p.evaluate(`document.getElementById('f-github-clientId').value = ''`);
  await p.type('#f-github-clientId', 'Iv1.other');
  await next('signin');
  await on('claude');
  mock.state.requests.length = 0;

  await p.goto(`${base}/setup`);
  await on('finish');
  await p.waitFor(`${signInLinks}.length === 1`, { what: 'sign-in link', timeout: 20000 });
  assert.deepEqual(writes(), [
    ['POST', '/setup/claim', { provider: 'github' }],
    ['POST', '/setup/apply', null],
    ['POST', '/setup/claim', { provider: 'github' }],
  ]);
});

test('Back and Next while a claim is in flight leaves one sign-in link', async () => {
  await toFinish();
  mock.state.setup.claimDelay = 500;
  await back('finish');
  await on('check');
  await next('check');
  await on('finish');
  await back('finish');
  await on('check');
  await next('check');
  await on('finish');
  await p.waitFor(`${signInLinks}.length > 0`, { what: 'sign-in link' });
  await p.evaluate(`new Promise((resolve) => setTimeout(resolve, 1000))`);
  assert.equal(await p.evaluate(`${signInLinks}.length`), 1);
});

const unlocks = () => writes().filter(([, path]) => path === '/setup/unlock');
const address = () => p.evaluate(`location.href`);
const keyResult = `document.getElementById('key-result')`;

/** A clean tab that opens a setup link. */
async function openLink(suffix = `#key=${KEY}`) {
  await p.goto(`${base}/__mock/blank`);
  await browser.send('Network.clearBrowserCookies', {}, p.sessionId);
  await p.evaluate(`sessionStorage.clear()`);
  await browser.send('Page.navigate', { url: `${base}/setup${suffix}` }, p.sessionId);
  await p.waitFor(`location.pathname === '/setup' && document.querySelector('[data-step]:not([hidden])') !== null`, { what: 'a step' });
}

test('a link opens the first step without a click; the key is in no address, history entry or console', async () => {
  const sent = [];
  const logged = [];
  browser.onEvent(({ method, params, sessionId }) => {
    if (sessionId !== p.sessionId) return;
    if (method === 'Network.requestWillBeSent') sent.push(params.request);
    if (method === 'Runtime.consoleAPICalled' || method === 'Log.entryAdded') logged.push(JSON.stringify(params));
  });
  for (const domain of ['Network', 'Runtime', 'Log']) await browser.send(`${domain}.enable`, {}, p.sessionId);
  try {
    await openLink();
    await on('start');
    assert.equal(await address(), `${base}/setup`);
    const { entries } = await browser.send('Page.getNavigationHistory', {}, p.sessionId);
    // `userTypedURL` of an entry is the browser's own record of what was typed, which no page can change (D896).
    assert.deepEqual(entries.map((e) => e.url).filter((url) => url.includes(KEY)), []);
    assert.equal((await everything()).includes(KEY), false);
    assert.deepEqual(unlocks(), [['POST', '/setup/unlock', { key: KEY }]]);
    // The browser reports the address of the document that the test opens with its fragment apart: it is not sent.
    const carries = sent.filter((r) => `${r.url}${JSON.stringify(r.headers)}`.includes(KEY));
    assert.deepEqual(carries.map((r) => r.url), []);
    assert.deepEqual(sent.filter((r) => r.postData?.includes(KEY)).map((r) => new URL(r.url).pathname), ['/setup/unlock']);
    assert.equal(logged.join().includes(KEY), false);
  } finally {
    for (const domain of ['Network', 'Runtime', 'Log']) await browser.send(`${domain}.disable`, {}, p.sessionId);
  }
});

test('a reload after the link and the same link again keep the session and send no key', async () => {
  await openLink();
  await fresh();
  await next('address');
  await on('signin');
  await p.type('#f-github-clientId', 'Iv1.demo');
  await p.evaluate(`location.hash = 'key=${KEY}'`);
  await p.waitFor(`location.hash === ''`, { what: 'fragment gone' });
  await p.evaluate(`new Promise((resolve) => setTimeout(resolve, 500))`);
  assert.equal(await current(), 'signin');
  assert.equal(await value('f-github-clientId'), 'Iv1.demo');
  await p.goto(`${base}/setup`);
  await on('signin');
  await p.goto(`${base}/__mock/blank`);
  await browser.send('Page.navigate', { url: `${base}/setup#key=${KEY}` }, p.sessionId);
  await on('signin');
  assert.equal(await address(), `${base}/setup`);
  assert.equal(unlocks().length, 1);
});

test('a page that is open already takes the key of a new link', async () => {
  await open();
  await p.evaluate(`location.hash = 'key=${KEY}'`);
  await on('start');
  assert.equal(await address(), `${base}/setup`);
  assert.deepEqual(unlocks(), [['POST', '/setup/unlock', { key: KEY }]]);
});

for (const [name, change, key, text] of [
  ['wrong', {}, 'wrong', 'The key is wrong or was already used.'],
  ['used', { used: true }, KEY, 'The key is wrong or was already used.'],
  ['expired', { expired: true }, KEY, 'The key is older than 24 hours.'],
  ['locked, after five wrong ones,', { wrong: 5 }, KEY, 'Try again in 15 minutes.'],
]) {
  test(`a ${name} link leaves the form with the reason`, async () => {
    Object.assign(mock.state.setup, change);
    await openLink(`#key=${key}`);
    await says(keyResult, text);
    assert.equal(await current(), 'key');
    assert.equal(await address(), `${base}/setup`);
    assert.equal(await value('f-key'), '');
  });
}

test('an empty fragment, another fragment and a key in the query make no call', async () => {
  for (const suffix of ['#key=', `#${KEY}`, '#', `?key=${KEY}`]) {
    await openLink(suffix);
    await on('key');
    await p.evaluate(`new Promise((resolve) => setTimeout(resolve, 300))`);
    assert.equal(await current(), 'key', suffix);
    assert.deepEqual(unlocks(), [], suffix);
  }
});

test('proof shots of the first step after a link, by day and by night', async () => {
  for (const scheme of ['light', 'dark']) {
    await browser.send('Emulation.setEmulatedMedia', { features: [{ name: 'prefers-color-scheme', value: scheme }] }, p.sessionId);
    for (const w of [390, 1280]) {
      mock.state.settings = SETTINGS();
      mock.state.setup = { key: KEY, wrong: 0, unsaved: false, publicCheck: null };
      await width(w);
      await openLink();
      await on('start');
      await shot(`link-${scheme === 'light' ? 'day' : 'night'}`, w);
    }
  }
  await browser.send('Emulation.setEmulatedMedia', { features: [] }, p.sessionId);
});

test('proof shots at 390 px and 1280 px: the key, the sign-in step and a check with an error', async () => {
  for (const w of [390, 1280]) {
    mock.state.settings = SETTINGS();
    mock.state.setup = { key: KEY, wrong: 0, unsaved: false, publicCheck: null, checkResult: { result: 'no-https', detail: 'proxy_set_header X-Forwarded-Proto $scheme;' } };
    await width(w);
    await open();
    await shot('key', w);
    await enterKey();
    await fresh();
    await next('address');
    await on('signin');
    await shot('signin', w);
    await p.type('#f-github-clientId', 'Iv1.demo');
    await p.type('#f-github-clientSecret', SECRET);
    await next('signin');
    await on('claude');
    await skip('claude');
    await on('media');
    await skip('media');
    await on('check');
    await p.evaluate(`document.getElementById('run-check').click()`);
    await p.waitFor(`!document.getElementById('open-check').hidden`, { what: 'check link' });
    await p.evaluate(`fetch(document.getElementById('open-check').href).then(() => true)`);
    await says(`document.getElementById('check-outcome')`, 'Add this line to nginx');
    await shot('check-error', w);
  }
});

test('the address step shows the nginx address that the menu found', async () => {
  await open();
  await enterKey();
  await fresh();
  assert.equal(await value('f-proxyAddress'), '10.0.0.5');
  assert.equal(await disabled('address'), false);
});

test('without a found nginx, the address step asks for it and waits for the server', async () => {
  mock.state.settings.proxyAddress = { source: 'server', isSet: false };
  await open();
  await enterKey();
  await fresh();
  assert.equal(await value('f-proxyAddress'), '');
  assert.equal(await disabled('address'), true);
  await p.type('#f-proxyAddress', '10.0.0.7');
  await next('address');
  await popup(p).says(WAITING);
  await on('signin');
  await popup(p).gone();
  assert.deepEqual(writes().filter(([method]) => method === 'PUT'), [['PUT', '/setup/settings', { settings: { proxyAddress: '10.0.0.7' } }]]);
});

test('bringing over a server without a found nginx asks for its address first', async () => {
  mock.state.settings.proxyAddress = { source: 'server', isSet: false };
  await open();
  await enterKey();
  await on('start');
  await p.evaluate(`document.querySelector('input[value="bring"]').click()`);
  assert.equal(await p.evaluate(`document.getElementById('bring-proxy').hidden`), false);
  await p.type('#f-export-password', 'x');
  await chooseExport();
  assert.equal(await disabled('start'), true);
  await p.type('#f-bring-proxy', '10.0.0.7');
  assert.equal(await disabled('start'), false);
});

test('bringing over a server saves the nginx address and waits for it before the upload', async () => {
  mock.state.settings.proxyAddress = { source: 'server', isSet: false };
  mock.state.setup.password = 'x';
  await open();
  await enterKey();
  await on('start');
  await p.evaluate(`document.querySelector('input[value="bring"]').click()`);
  await p.type('#f-export-password', 'x');
  await chooseExport();
  await p.type('#f-bring-proxy', '10.0.0.7');
  mock.state.requests.length = 0;
  await p.evaluate(`document.querySelector('[data-step="start"] [type="submit"]').click()`);
  await on('moved');
  const calls = mock.state.requests.map((r) => `${r.method} ${r.path}`);
  const saved = calls.indexOf('PUT /setup/settings');
  const waited = calls.indexOf('GET /setup/state', saved + 1);
  const uploaded = calls.indexOf('PUT /setup/import/file');
  assert.ok(saved >= 0 && saved < waited && waited < uploaded, calls.join(', '));
  assert.deepEqual(mock.state.requests[saved].body, { settings: { proxyAddress: '10.0.0.7' } });
});

test('a check from another address offers that address', async () => {
  mock.state.setup.checkResult = { result: 'wrong-proxy', detail: '10.0.0.12' };
  for (const w of [390, 1280]) {
    mock.state.settings = SETTINGS();
    mock.state.setup = { key: KEY, wrong: 0, unsaved: false, publicCheck: null, checkResult: { result: 'wrong-proxy', detail: '10.0.0.12' } };
    mock.state.requests.length = 0;
    await width(w);
    await open();
    await toCheck();
    assert.equal(await p.evaluate(`document.getElementById('use-proxy').hidden`), true);
    await p.evaluate(`document.getElementById('run-check').click()`);
    await p.waitFor(`!document.getElementById('open-check').hidden`, { what: 'check link' });
    await p.evaluate(`fetch(document.getElementById('open-check').href).then(() => true)`);
    await says(`document.getElementById('check-outcome')`, 'It came from 10.0.0.12. Is that your nginx?');
    for (const scheme of ['light', 'dark']) {
      await browser.send('Emulation.setEmulatedMedia', { features: [{ name: 'prefers-color-scheme', value: scheme }] }, p.sessionId);
      await shot(`nginx-check-${scheme}`, w);
    }
    await p.evaluate(`document.getElementById('use-proxy').click()`);
    await says(inStep('check', '[data-result]'), 'nginx is now 10.0.0.12');
    assert.deepEqual(writes().at(-1), ['PUT', '/setup/settings', { settings: { proxyAddress: '10.0.0.12' } }]);
  }
});

test('proof shots of the address step, by day and by night', async () => {
  for (const w of [390, 1280]) {
    mock.state.setup = { key: KEY, wrong: 0, unsaved: false, publicCheck: null, checkResult: { result: 'ok', detail: null } };
    await width(w);
    await open();
    await enterKey();
    await fresh();
    for (const scheme of ['light', 'dark']) {
      await browser.send('Emulation.setEmulatedMedia', { features: [{ name: 'prefers-color-scheme', value: scheme }] }, p.sessionId);
      await shot(`nginx-step-${scheme}`, w);
    }
  }
  await browser.send('Emulation.setEmulatedMedia', { features: [] }, p.sessionId);
});

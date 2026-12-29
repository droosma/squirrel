// The Settings page: the stored settings (#603) and the section Users (#591) in headless Chromium against the mock API.
// Run: cd web && npm run e2e. SHOT=<path prefix> also writes the 390 px and 1280 px screenshots.
import { after, before, beforeEach, test } from 'node:test';
import assert from 'node:assert/strict';
import { writeFile } from 'node:fs/promises';
import { launch } from './browser.mjs';
import { createMockApi } from './mock-api.mjs';

let mock;
let base;
let browser;
let p;

const user = (userId, login, extra = {}) => ({ provider: 'github', userId, login, name: null, role: 'user', status: 'active', createdAt: '2026-12-01T10:00:00.000Z', isMe: false, ...extra });
const ADMIN = () => user('1', 'tester', { role: 'admin', isMe: true });
const TOKEN = 'sk-ant-oat01-test-only-not-a-real-token';
// One stored and one server value.
const SETTINGS = () => ({
  proxyAddress: { source: 'server', isSet: true, value: '10.0.0.5' },
  publicAddress: { source: 'server', isSet: true, value: 'https://squirrel.example.com' },
  'microsoft.clientId': { source: 'server', isSet: false },
  'microsoft.clientSecret': { source: 'server', isSet: false },
  'microsoft.accounts': { source: 'server', isSet: false },
  'github.clientId': { source: 'server', isSet: true, value: 'Iv1.demo' },
  'github.clientSecret': { source: 'server', isSet: true },
  'claude.token': { source: 'stored', isSet: true, last4: '9f3a', updatedAt: '2026-12-23T12:00:00.000Z' },
  'media.enabled': { source: 'server', isSet: null },
  'speech.endpoint': { source: 'server', isSet: null },
  'speech.key': { source: 'server', isSet: null },
});
const USERS = () => [ADMIN(), user('2', 'monalisa', { name: 'Mona <b>Lisa</b>' }), user('3', 'hubot', { status: 'requested' })];

const width = (w) => browser.send('Emulation.setDeviceMetricsOverride', { width: w, height: 900, deviceScaleFactor: 1, mobile: false }, p.sessionId);
const card = (id) => `document.querySelector('#user-list li[data-id="github:${id}"]')`;
const control = (id, label) => `[...${card(id)}.querySelectorAll('button')].find((b) => b.textContent === '${label}')`;
const press = (id, label) => p.evaluate(`${control(id, label)}.click()`);
const toggle = (id) => p.evaluate(`${card(id)}.querySelector('[role="switch"]').click()`);
const checked = (id) => p.evaluate(`${card(id)}.querySelector('[role="switch"]').checked`);
const text = (id) => p.evaluate(`document.getElementById('${id}').textContent`);
const shows = (expression, what) => p.waitFor(expression, { what });
const writes = () => mock.state.requests.filter((r) => r.method !== 'GET').map((r) => [r.method, r.path, r.body]);

async function open() {
  await p.goto(`${base}/settings.html`);
  await shows(`document.querySelectorAll('#user-list li').length > 0 && document.getElementById('settings-link') !== null`, 'users');
}

before(async () => {
  mock = createMockApi();
  base = await mock.listen();
  browser = await launch({ extraArgs: process.env.CI ? ['--no-sandbox'] : [] });
  p = await browser.newPage();
});

beforeEach(async () => {
  mock.state.admin = true;
  mock.state.loginsServed = true;
  mock.state.oneDrive.available = true;
  mock.state.users = USERS();
  mock.state.userFailures = 0;
  mock.state.githubLogins = { octocat: '583231' };
  mock.state.requests.length = 0;
  mock.state.settings = SETTINGS();
  mock.state.settingsFailure = null;
  mock.state.proxyChange = null;
  mock.state.backfill = null;
  mock.state.proxyWrong = false;
  mock.state.downFrom = 0;
  mock.state.downUntil = 0;
  await width(390);
});

after(async () => {
  await browser?.close();
  await mock?.close();
});

test('the account menu of each page has Settings with the open requests, for an admin only on a host without logins and OneDrive', async () => {
  for (const page of ['index', 'queue', 'topics', 'ask', 'note', 'link', 'learning', 'learned', 'settings']) {
    await p.goto(`${base}/${page}.html`);
    await shows(`document.querySelector('.account-panel #request-count')?.textContent === '1'`, `count on ${page}`);
    assert.equal(await p.evaluate(`document.querySelector('.account-menu .avatar #avatar-count').textContent`), '1', page);
    assert.equal(await p.evaluate(`document.querySelector('.account-menu').open || document.querySelector('.site-nav a[href="/settings.html"]') !== null`), false, page);
    assert.equal(await p.evaluate(`document.getElementById('settings-link').getAttribute('href')`), '/settings.html');
    assert.equal(await p.evaluate(`document.documentElement.scrollWidth <= 390`), true, page);
  }
  mock.state.admin = false;
  mock.state.loginsServed = false;
  mock.state.oneDrive.available = true;
  await p.goto(`${base}/topics.html`);
  await shows(`document.getElementById('settings-link') !== null`, 'the link to OneDrive');
  mock.state.oneDrive.available = false;
  mock.state.requests.length = 0;
  await p.goto(`${base}/topics.html`);
  await shows(`document.querySelector('.account-menu') !== null`, 'account menu');
  assert.equal(await p.evaluate(`document.getElementById('settings-link')`), null);
  assert.ok(!mock.state.requests.some((r) => r.path === '/api/users'));
});

const menuParts = () => p.evaluate(`[...document.querySelectorAll('.account-panel > *')].map((e) => e.textContent)`);
const accountName = () => p.evaluate(`document.getElementById('account-button').getAttribute('aria-label')`);

test('the menu is name, Settings, Access tokens, Log out, and the account button says how many requests are open', async () => {
  for (const [requests, label, badge] of [[0, 'Account', ''], [1, 'Account, 1 open request', '1'], [2, 'Account, 2 open requests', '2']]) {
    mock.state.users = [ADMIN(), ...Array.from({ length: requests }, (_, i) => user(`r${i}`, `asks${i}`, { status: 'requested' }))];
    mock.state.requests.length = 0;
    await p.goto(`${base}/topics.html`);
    await shows(`document.getElementById('account-button')?.getAttribute('aria-label') === '${label}' && document.querySelectorAll('.account-panel button').length === 2 && document.getElementById('settings-link') !== null`, label);
    assert.deepEqual(await menuParts(), ['tester', `Settings${badge}`, 'Access tokens', 'Log out']);
    assert.equal(await p.evaluate(`document.getElementById('avatar-count').textContent`), badge);
    assert.equal(await p.evaluate(`document.getElementById('avatar-count').checkVisibility()`), requests > 0);
  }
  await open();
  await shows(`document.getElementById('account-button').getAttribute('aria-label') === 'Account, 2 open requests'`, 'on Settings');
  assert.equal(await p.evaluate(`document.getElementById('settings-link').getAttribute('aria-current')`), 'page');
  await p.evaluate(`document.querySelector('[aria-label="Accept asks0"]').click()`);
  await shows(`document.getElementById('account-button').getAttribute('aria-label') === 'Account, 1 open request'`, 'after Accept');
});

test('by keyboard: open the menu, reach Settings, Escape gives the focus back', async () => {
  await p.goto(`${base}/topics.html`);
  await shows(`document.getElementById('settings-link') !== null`, 'entry');
  await p.evaluate(`document.getElementById('account-button').focus()`);
  await p.press('Enter');
  await shows(`document.querySelector('.account-menu').open`, 'open');
  await p.evaluate(`document.getElementById('settings-link').focus()`);
  assert.equal(await p.evaluate(`document.activeElement.id`), 'settings-link');
  await p.press('Escape');
  await shows(`!document.querySelector('.account-menu').open`, 'closed');
  assert.equal(await p.evaluate(`document.activeElement.id`), 'account-button');
  assert.equal(await accountName(), 'Account, 1 open request');
});

test('the place of Settings is kept until the rights of a user are known', async () => {
  mock.state.admin = false;
  let release;
  mock.state.loginsGate = new Promise((resolve) => { release = resolve; });
  try {
    await p.goto(`${base}/topics.html`);
    await shows(`document.querySelectorAll('.account-panel button').length === 2`, 'menu');
    await p.evaluate(`document.querySelector('.account-menu').open = true`);
    const top = () => p.evaluate(`[...document.querySelectorAll('.account-panel button')].map((b) => b.getBoundingClientRect().top).join()`);
    const before = await top();
    assert.equal(await p.evaluate(`document.getElementById('settings-link')`), null);
    release();
    await shows(`document.getElementById('settings-link') !== null`, 'entry');
    assert.equal(await top(), before);
    assert.equal(await accountName(), 'Account');
  } finally {
    release();
    mock.state.loginsGate = null;
  }
});

test('at 320, 390 and 1280 px the header and the open menu scroll nothing sideways, and the pages stand on one row', async () => {
  mock.state.users.push(user('4', 'spam', { status: 'requested' }));
  for (const w of [320, 390, 1280]) {
    await width(w);
    await p.goto(`${base}/topics.html`);
    await shows(`document.getElementById('avatar-count')?.textContent === '2'`, 'count');
    assert.equal(await p.evaluate(`new Set([...document.querySelectorAll('.site-nav a')].map((a) => a.offsetTop)).size`), 1, `${w}`);
    await p.evaluate(`document.querySelector('.account-menu').open = true`);
    assert.equal(await p.evaluate(`document.documentElement.scrollWidth <= ${w}`), true, `${w}`);
  }
});

test('a user without the admin role gets "Only an admin can open this" on a host without logins and OneDrive', async () => {
  mock.state.admin = false;
  mock.state.loginsServed = false;
  mock.state.oneDrive.available = false;
  await p.goto(`${base}/settings.html`);
  await shows(`document.getElementById('settings-status').textContent === 'Only an admin can open this'`, 'refusal');
  assert.equal(await p.evaluate(`document.getElementById('users').hidden`), true);
  assert.equal(await p.evaluate(`document.getElementById('settings-link')`), null);
  assert.equal(mock.state.requests.filter((r) => r.path === '/api/users').length, 0);
});

test('Accept moves a request to the list without a reload; Decline declines', async () => {
  mock.state.users.push(user('4', 'spam', { status: 'requested' }));
  await open();
  await p.evaluate(`window.sameDocument = true`);
  await p.evaluate(`document.querySelector('[aria-label="Accept hubot"]').click()`);
  await shows(`${card('3')} !== null`, 'accepted');
  await shows(`document.getElementById('request-count').textContent === '1'`, 'one request left');
  await p.evaluate(`document.querySelector('[aria-label="Decline spam"]').click()`);
  await shows(`document.getElementById('requests').hidden && ${card('4')}.textContent.includes('declined')`, 'declined');
  assert.equal(await text('request-count'), '');
  assert.equal(await p.evaluate(`window.sameDocument`), true);
  assert.deepEqual(writes(), [['PATCH', '/api/users/github/3', { status: 'active' }], ['PATCH', '/api/users/github/4', { status: 'declined' }]]);
});

test('an admin adds, changes, blocks and unblocks a user; a name with <b> shows as text', async () => {
  await open();
  assert.equal(await p.evaluate(`${card('2')}.querySelector('h3').textContent`), 'Mona <b>Lisa</b>');
  assert.equal(await p.evaluate(`document.querySelectorAll('#users b').length`), 0);

  await p.type('#add-login', 'octocat');
  await p.press('Enter');
  await shows(`${card('583231')} !== null && document.getElementById('add-login').value === ''`, 'added');

  await toggle('2');
  await shows(`${card('2')}.querySelector('.meta').textContent.includes('admin')`, 'admin');
  assert.equal(await checked('2'), true);
  await press('2', 'Block');
  await shows(`${control('2', 'Unblock')} !== undefined`, 'blocked');
  await press('2', 'Unblock');
  await shows(`${control('2', 'Block')} !== undefined`, 'unblocked');
  assert.deepEqual(writes(), [
    ['POST', '/api/users', { login: 'octocat' }],
    ['PATCH', '/api/users/github/2', { role: 'admin' }],
    ['PATCH', '/api/users/github/2', { status: 'blocked' }],
    ['PATCH', '/api/users/github/2', { status: 'active' }],
  ]);
});

test('every card in the list shows the status of the user', async () => {
  mock.state.users.push(user('4', 'spam', { status: 'blocked' }));
  await open();
  const facts = (id) => p.evaluate(`${card(id)}.querySelector('.meta').textContent.split(' · ')`);
  assert.ok((await facts('2')).includes('active'));
  assert.ok((await facts('4')).includes('blocked'));
});

test('an unknown GitHub name shows the message and keeps the input', async () => {
  await open();
  await p.type('#add-login', 'nobody');
  await p.press('Enter');
  await shows(`document.getElementById('users-status').textContent === 'GitHub has no user with this login.'`, 'message');
  assert.equal(await p.evaluate(`document.getElementById('add-login').value`), 'nobody');
});

test('Delete asks first with the name; Cancel sends nothing; Delete removes the user', async () => {
  await open();
  await press('2', 'Delete');
  await shows(`document.getElementById('delete-dialog').open`, 'question');
  assert.equal(await text('delete-question'), 'Delete Mona <b>Lisa</b>? Their items go too. This cannot be undone.');
  await p.evaluate(`document.querySelector('#delete-dialog button[value="cancel"]').click()`);
  await shows(`!document.getElementById('delete-dialog').open`, 'closed');
  assert.deepEqual(writes(), []);
  await press('2', 'Delete');
  await p.evaluate(`document.querySelector('#delete-dialog button[value="delete"]').click()`);
  await shows(`${card('2')} === null`, 'deleted');
  assert.deepEqual(writes(), [['DELETE', '/api/users/github/2', null]]);
});

test('the controls of the last admin are disabled with the reason', async () => {
  await open();
  assert.equal(await p.evaluate(`[...${card('1')}.querySelectorAll('button, input')].map((c) => c.disabled).join()`), 'true,true,true');
  assert.ok((await p.evaluate(`${card('1')}.textContent`)).includes('The last admin cannot be changed.'));
  assert.equal(await p.evaluate(`[...${card('2')}.querySelectorAll('button, input')].some((c) => c.disabled)`), false);
});

test('409 last-admin shows the message and the role switch returns', async () => {
  mock.state.users[1].role = 'admin';
  await open();
  mock.state.users[0].role = 'user'; // another admin changed this meanwhile: monalisa is now the only one
  await toggle('2');
  await shows(`document.getElementById('users-status').textContent === 'The last admin cannot be changed.'`, 'reason');
  await shows(`${card('2')}.querySelector('[role="switch"]').disabled`, 'last admin');
  assert.equal(await checked('2'), true);
});

test('a failed change keeps the state and says why', async () => {
  await open();
  mock.state.userFailures = 1;
  await toggle('2');
  await shows(`document.getElementById('users-status').textContent === 'Test failure.'`, 'message');
  assert.equal(await checked('2'), false);
});

test('proof shots at 390 px and 1280 px; nothing scrolls sideways', async () => {
  mock.state.users[1].name = 'Mona Lisa';
  for (const w of [390, 1280]) {
    await width(w);
    await open();
    await shows(`document.getElementById('request-count').textContent === '1'`, 'count');
    assert.equal(await p.evaluate(`document.documentElement.scrollWidth <= ${w}`), true, `${w}`);
    if (!process.env.SHOT) continue;
    const { data } = await browser.send('Page.captureScreenshot', { format: 'png', captureBeyondViewport: true }, p.sessionId);
    await writeFile(`${process.env.SHOT}-${w}.png`, Buffer.from(data, 'base64'));
  }
});

const form = (section) => `document.querySelector('form[data-section="${section}"]')`;
const result = (section) => p.evaluate(`${form(section)}.querySelector('[data-result]').textContent`);
const says = (section, part, options) => p.waitFor(`${form(section)}.querySelector('[data-result]').textContent.includes(${JSON.stringify(part)})`, { what: part, ...options });
const save = (section) => p.evaluate(`${form(section)}.querySelector('[type="submit"]').click()`);
const value = (id) => p.evaluate(`document.getElementById('${id}').value`);
/** Every field value, all text and all markup of the page. */
const everything = () => p.evaluate(`[...document.querySelectorAll('input, select')].map((i) => i.value).join() + document.documentElement.outerHTML`);

async function openConfig() {
  await open();
  await shows(`!document.getElementById('config').hidden`, 'settings');
}

async function shot(name, w) {
  if (!process.env.SHOT) return;
  const { data } = await browser.send('Page.captureScreenshot', { format: 'png', captureBeyondViewport: true }, p.sessionId);
  await writeFile(`${process.env.SHOT}-${name}-${w}.png`, Buffer.from(data, 'base64'));
}

test('one line says how many older links still get the new version, and only then', async () => {
  mock.state.backfill = { left: 120 };
  await openConfig();
  assert.equal(await text('backfill'), 'Older links get the new version: 120 left');
  assert.equal(await p.evaluate(`document.getElementById('backfill').hidden`), false);
  assert.equal(await p.evaluate(`document.documentElement.scrollWidth <= 390`), true);
  await shot('backfill', 390);
  mock.state.backfill = null;
  await openConfig();
  assert.equal(await p.evaluate(`document.getElementById('backfill').hidden`), true);
});

test('the sections show where each value comes from and no secret', async () => {
  await openConfig();
  assert.deepEqual(await p.evaluate(`[...document.querySelectorAll('#config h2')].map((h) => h.textContent)`), ['Public address', 'nginx', 'Sign-in', 'Claude', 'Media']);
  assert.equal(await text('f-claude-token-state'), 'set, ends in 9f3a, changed on 23 December 2026');
  assert.equal(await text('f-github-clientSecret-state'), 'set on the server');
  assert.equal(await value('f-claude-token'), '');
  assert.equal(await value('f-publicAddress'), 'https://squirrel.example.com');
  assert.deepEqual(await p.evaluate(`[...document.querySelectorAll('#callback-list code')].map((c) => c.textContent)`),
    ['https://squirrel.example.com/signin-oidc', 'https://squirrel.example.com/signin-github']);
  assert.ok((await p.evaluate(`${form('claude')}.textContent`)).includes('claude setup-token'));
});

test('Save sends only the changed names, waits for the restart and shows the new state', async () => {
  await openConfig();
  await save('claude');
  assert.equal(await result('claude'), 'Nothing changed.'); // an empty secret field sends nothing
  assert.deepEqual(writes(), []);

  await p.type('#f-github-clientId', 'x'); // typed in another section: the save must not take or lose it
  await p.type('#f-claude-token', TOKEN);
  await save('claude');
  await says('claude', 'Restarting');
  assert.equal(await value('f-claude-token'), '');
  await says('claude', 'Saved and restarted', { timeout: 20000 });
  assert.deepEqual(writes(), [['PUT', '/api/settings', { settings: { 'claude.token': TOKEN } }]]);
  assert.ok((await text('f-claude-token-state')).includes('ends in oken'));
  assert.match(await value('f-github-clientId'), /x/);
  assert.equal((await everything()).includes(TOKEN), false);
});

test('Check sends the changed names and stores nothing', async () => {
  await openConfig();
  await p.type('#f-claude-token', TOKEN);
  await p.evaluate(`${form('claude')}.querySelector('[data-check]').click()`);
  await says('claude', 'right format');
  assert.deepEqual(writes(), [['POST', '/api/settings/check', { settings: { 'claude.token': TOKEN } }]]);
});

test('the Microsoft accounts are one choice under the client id and a change is saved', async () => {
  await openConfig();
  assert.equal(await value('f-microsoft-accounts'), 'all');
  await p.evaluate(`document.getElementById('f-microsoft-accounts').value = 'personal'`);
  await save('signin');
  await says('signin', 'Saved and restarted', { timeout: 20000 });
  assert.deepEqual(writes(), [['PUT', '/api/settings', { settings: { 'microsoft.accounts': 'personal' } }]]);
  assert.equal(await value('f-microsoft-accounts'), 'personal');
});

test('409 no-login-left shows the reason and keeps the input', async () => {
  await openConfig();
  mock.state.settingsFailure = [409, { error: 'no-login-left', message: 'No login would work after this change.' }];
  await p.type('#f-microsoft-clientSecret', 'new-secret');
  await save('signin');
  await says('signin', 'No login would work after this change.');
  assert.equal(await value('f-microsoft-clientSecret'), 'new-secret');
  assert.equal(await p.evaluate(`${form('signin')}.querySelector('[type="submit"]').disabled`), false);
});

test('a restart that takes longer than 60 seconds names the status command', async () => {
  mock.state.restartDelayMs = 0;
  mock.state.restartMs = 3_600_000;
  try {
    await openConfig();
    await p.type('#f-claude-token', TOKEN);
    await save('claude');
    await says('claude', 'Restarting');
    await p.evaluate(`{ const real = Date.now; Date.now = () => real() + 61000; }`); // the minute is over
    await says('claude', 'systemctl status squirrel-web squirrel-worker');
  } finally {
    mock.state.restartDelayMs = 1200;
    mock.state.restartMs = 2500;
  }
});

test('proof shots of the Restarting state at 390 px and 1280 px; nothing scrolls sideways', async () => {
  for (const w of [390, 1280]) {
    mock.state.downFrom = 0;
    mock.state.downUntil = 0;
    mock.state.settings = SETTINGS();
    await width(w);
    await openConfig();
    await shot('settings', w);
    await p.type('#f-claude-token', TOKEN);
    await save('claude');
    await says('claude', 'Restarting');
    assert.equal(await p.evaluate(`document.documentElement.scrollWidth <= ${w}`), true, `${w}`);
    await shot('restarting', w);
    await says('claude', 'Saved and restarted', { timeout: 20000 });
  }
});

async function changeNginx(address) {
  await openConfig();
  await p.evaluate(`document.getElementById('f-proxyAddress').value = ''`);
  await p.type('#f-proxyAddress', address);
  await save('nginx');
}

test('a new nginx address is kept after the check passed through it', async () => {
  await changeNginx('10.0.0.6');
  await says('nginx', 'comes back within 10 minutes');
  await says('nginx', '10.0.0.6 works.', { timeout: 20000 });
  assert.deepEqual(writes(), [['PUT', '/api/settings', { settings: { proxyAddress: '10.0.0.6' } }], ['POST', '/api/settings/public-check', null]]);
  assert.equal(await value('f-proxyAddress'), '10.0.0.6');
});

test('a wrong nginx address says that the old one is back', async () => {
  mock.state.proxyWrong = true;
  await changeNginx('10.0.0.99');
  await says('nginx', '10.0.0.99 did not work. The old address is back.', { timeout: 20000 });
  assert.equal(await value('f-proxyAddress'), '10.0.0.5');
});

test('proof shots of the nginx card, by day and by night', async () => {
  for (const w of [390, 1280]) {
    await width(w);
    await openConfig();
    for (const scheme of ['light', 'dark']) {
      await browser.send('Emulation.setEmulatedMedia', { features: [{ name: 'prefers-color-scheme', value: scheme }] }, p.sessionId);
      await shot(`nginx-settings-${scheme}`, w);
    }
  }
  await browser.send('Emulation.setEmulatedMedia', { features: [] }, p.sessionId);
});

test('proof shots of the sign-in section, by day and by night; nothing scrolls sideways', async () => {
  for (const w of [390, 1280]) {
    await width(w);
    await openConfig();
    assert.equal(await p.evaluate(`document.documentElement.scrollWidth <= ${w}`), true, `${w}`);
    for (const scheme of ['light', 'dark']) {
      await browser.send('Emulation.setEmulatedMedia', { features: [{ name: 'prefers-color-scheme', value: scheme }] }, p.sessionId);
      if (!process.env.SHOT) continue;
      const clip = await p.evaluate(`(() => { const r = document.getElementById('signin-heading').parentElement.getBoundingClientRect();
        return { x: r.x, y: r.y + scrollY, width: r.width, height: r.height, scale: 1 }; })()`);
      const { data } = await browser.send('Page.captureScreenshot', { format: 'png', captureBeyondViewport: true, clip }, p.sessionId);
      await writeFile(`${process.env.SHOT}-signin-${scheme}-${w}.png`, Buffer.from(data, 'base64'));
    }
  }
  await browser.send('Emulation.setEmulatedMedia', { features: [] }, p.sessionId);
});

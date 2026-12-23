// The Settings page, section Users (#591) in headless Chromium against the mock API.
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
  mock.state.users = USERS();
  mock.state.userFailures = 0;
  mock.state.githubLogins = { octocat: '583231' };
  mock.state.requests.length = 0;
  await width(390);
});

after(async () => {
  await browser?.close();
  await mock?.close();
});

test('the header of the pages has a Settings link with the open requests, for an admin only', async () => {
  for (const page of ['index', 'queue', 'topics', 'ask', 'note']) {
    await p.goto(`${base}/${page}.html`);
    await shows(`document.querySelector('header #request-count')?.textContent === '1'`, `count on ${page}`);
    assert.equal(await p.evaluate(`document.getElementById('settings-link').getAttribute('href')`), '/settings.html');
    assert.equal(await p.evaluate(`document.documentElement.scrollWidth <= 390`), true, page);
  }
  mock.state.admin = false;
  mock.state.requests.length = 0;
  await p.goto(`${base}/topics.html`);
  await shows(`document.querySelector('.account-menu') !== null`, 'account menu');
  assert.equal(await p.evaluate(`document.getElementById('settings-link')`), null);
  assert.ok(!mock.state.requests.some((r) => r.path === '/api/users'));
});

test('a user without the admin role gets "Only an admin can open this"', async () => {
  mock.state.admin = false;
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

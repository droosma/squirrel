// The rows of the Settings page (#1105) in headless Chromium against the mock API. Sample data only.
// Run: cd web && npm run e2e. SHOT=<path prefix> also writes each screen at 390 and 1280 px, by day and by night.
import { after, before, beforeEach, test } from 'node:test';
import assert from 'node:assert/strict';
import { writeFile } from 'node:fs/promises';
import { launch } from './browser.mjs';
import { createMockApi } from './mock-api.mjs';

let mock;
let base;
let browser;
let p;

const ROWS = ['logins', 'onedrive', 'version', 'users', 'claude', 'address', 'media', 'move'];
const user = (userId, login, extra = {}) => ({ provider: 'github', userId, login, name: null, role: 'user', status: 'active', createdAt: '2026-12-01T10:00:00.000Z', isMe: false, ...extra });
const SETTINGS = () => ({
  proxyAddress: { source: 'server', isSet: true, value: '10.0.0.5' },
  publicAddress: { source: 'server', isSet: true, value: 'https://squirrel.example.com' },
  'microsoft.clientId': { source: 'server', isSet: false },
  'microsoft.clientSecret': { source: 'server', isSet: false },
  'microsoft.accounts': { source: 'server', isSet: false },
  'github.clientId': { source: 'server', isSet: true, value: 'Iv1.demo' },
  'github.clientSecret': { source: 'server', isSet: true },
  'claude.token': { source: 'stored', isSet: true, last4: '9f3a', updatedAt: new Date().toISOString() },
  'media.enabled': { source: 'stored', isSet: true, value: true, updatedAt: '2026-12-23T12:00:00.000Z' },
  'speech.endpoint': { source: 'server', isSet: null },
  'speech.key': { source: 'server', isSet: null },
});
const UPDATE = (extra = {}) => ({ current: '0.27.0', latest: '0.27.0', available: false, notesUrl: 'https://example.com/notes', state: 'idle', from: null, to: null, message: null, ...extra });

const send = (method, params) => browser.send(method, params, p.sessionId);
const width = (w) => send('Emulation.setDeviceMetricsOverride', { width: w, height: 900, deviceScaleFactor: 1, mobile: false });
const shows = (expression, what) => p.waitFor(expression, { what, timeout: 15000 });
const name = (id) => p.evaluate(`document.querySelector('#${id} > summary').getAttribute('aria-label')`);
const named = (id, words) => shows(`document.querySelector('#${id} > summary').getAttribute('aria-label') === ${JSON.stringify(words)}`, words);
const shown = (group) => p.evaluate(`[...document.querySelectorAll('#${group} details.row')].filter((r) => r.checkVisibility()).map((r) => r.id)`);
const open = () => p.evaluate(`[...document.querySelectorAll('details.row[open]')].map((r) => r.id)`);
const focused = () => p.evaluate(`document.activeElement.id`);
const fits = (w) => p.evaluate(`document.documentElement.scrollWidth <= ${w}`);

/** A page that loads again, also when only the part after `#` differs. */
async function visit(path = '/settings.html') {
  await p.goto(`${base}/__mock/blank`);
  await p.evaluate(`location.href = '${path}'`);
  await shows(`location.pathname === '/settings.html' && document.readyState === 'complete' && !document.getElementById('you').hidden`, path);
}

/** All rows have their state. */
async function loaded() {
  const admin = mock.state.admin;
  const ids = admin ? ROWS : ['logins', 'onedrive'];
  // "Backup and move" has no state without a file: its form, download link or progress line says that the export was read.
  await shows(`${JSON.stringify(ids)}.every((id) => id === 'move'
    ? !document.getElementById('export-form').hidden || !document.getElementById('export-download').hidden || document.getElementById('export-result').textContent !== ''
    : document.querySelector('#' + id + ' .row-state').textContent !== '')`, 'the states');
}

before(async () => {
  mock = createMockApi();
  base = await mock.listen();
  browser = await launch({ extraArgs: process.env.CI ? ['--no-sandbox'] : [] });
  p = await browser.newPage();
});

beforeEach(async () => {
  Object.assign(mock.state, {
    admin: true, auth: true, offline: false, requests: [], providers: ['github', 'aad'], loginsServed: true, loginOffer: null,
    logins: [{ provider: 'github', name: 'sample-user', addedAt: '2026-11-01T12:00:00.000Z', current: true }],
    users: [user('1', 'tester', { role: 'admin', isMe: true }), user('2', 'monalisa', { name: 'Mona Lisa' })],
    settings: SETTINGS(), settingsServed: true, proxyChange: null, backfill: null, update: UPDATE(), exported: null, exportServed: true, exportFailure: 0, awayUntil: 0,
  });
  Object.assign(mock.state.oneDrive, { available: true, connection: null, signIn: null, failure: null, failWith: null, failReads: 0 });
  await width(390);
});

after(async () => {
  await browser?.close();
  await mock?.close();
});

test('at 390 px the closed page is at most 900 px high and every row says its state', async () => {
  await visit();
  await loaded();
  assert.deepEqual(await shown('you'), ['logins', 'onedrive']);
  assert.deepEqual(await shown('server'), ['version', 'users', 'claude', 'address', 'media', 'move']);
  const nextYear = new Date(mock.state.settings['claude.token'].updatedAt);
  nextYear.setUTCFullYear(nextYear.getUTCFullYear() + 1);
  const names = [];
  for (const id of ROWS) names.push(await name(id));
  assert.deepEqual(names, [
    'Sign-in, GitHub. Microsoft: not connected yet', 'Obsidian, not connected', 'Version, 0.27.0', 'People, 2 people',
    `Claude, valid until ${nextYear.toLocaleDateString('en-GB', { month: 'short', year: 'numeric' })}`,
    'Address, squirrel.example.com', 'Audio and video, on', 'Backup and move',
  ]);
  assert.deepEqual(await open(), []);
  assert.ok(await p.evaluate(`document.documentElement.scrollHeight`) <= 900);
  assert.equal(await fits(390), true);
});

test('by keyboard one row opens at a time', async () => {
  await visit();
  await loaded();
  await p.evaluate(`document.getElementById('logins-heading').focus()`);
  await p.press('Enter');
  await shows(`document.getElementById('logins').open`, 'open');
  await p.evaluate(`document.getElementById('claude-heading').focus()`);
  await p.press('Enter');
  await shows(`document.getElementById('claude').open`, 'open');
  assert.deepEqual(await open(), ['claude']);
});

test('each link opens its row and puts the focus there', async () => {
  for (const id of ROWS) {
    await visit(`/settings.html#${id}`);
    await shows(`document.activeElement.id === '${id}-heading'`, id);
    await loaded();
    assert.deepEqual(await open(), [id], id);
    assert.equal(await focused(), `${id}-heading`, id);
  }
  await visit('/settings.html?login=unchanged#logins');
  await shows(`document.getElementById('logins-result').textContent === 'You have this login already.'`, 'the return');
  assert.deepEqual(await open(), ['logins']);
  await p.evaluate(`location.hash = 'media'`);
  await shows(`document.getElementById('media').open && document.activeElement.id === 'media-heading'`, 'a link on the page');
});

test('a user who is no admin sees only You', async () => {
  mock.state.admin = false;
  await visit('/settings.html#users');
  await loaded();
  assert.equal(await p.evaluate(`document.getElementById('server').checkVisibility()`), false);
  assert.deepEqual(await shown('you'), ['logins', 'onedrive']);
  assert.deepEqual(await open(), []);
  assert.equal(await p.evaluate(`document.querySelector('#logins .change-app, #logins form')`), null);
});

test('two requests come first, and a row that is open does not move', async () => {
  mock.state.users.push(user('3', 'hubot', { status: 'requested' }), user('4', 'octocat', { status: 'requested' }));
  await visit();
  await loaded();
  await named('users', 'People, 2 requests');
  assert.deepEqual(await shown('server'), ['users', 'version', 'claude', 'address', 'media', 'move']);
  assert.equal(await p.evaluate(`document.querySelector('#users .row-state').classList.contains('marked')`), true);
  assert.deepEqual(await open(), []);

  await p.evaluate(`document.getElementById('users').open = true`);
  await p.evaluate(`document.querySelector('[aria-label="Accept hubot"]').click()`);
  await named('users', 'People, 1 request');
  await p.evaluate(`document.querySelector('[aria-label="Accept octocat"]').click()`);
  await named('users', 'People, 4 people');
  assert.equal((await shown('server'))[0], 'users');
  await p.evaluate(`document.getElementById('users').open = false`);
  await shows(`document.querySelector('#server details').id === 'version'`, 'back in its place');
});

test('a problem, a missing token and an update are seen without opening a row, and come first', async () => {
  mock.state.oneDrive.connection = { account: 'name@example.com', folder: 'Apps/Squirrel', written: 120, waiting: 198, lastSyncedAt: null, trouble: 'signed-out' };
  mock.state.update = UPDATE({ latest: '0.28.0', available: true });
  mock.state.settings['claude.token'] = { source: 'server', isSet: false };
  await visit();
  await loaded();
  await named('onedrive', 'Obsidian, sign in again');
  await named('version', 'Version, update to 0.28.0');
  await named('claude', 'Claude, token missing');
  assert.deepEqual(await shown('you'), ['onedrive', 'logins']);
  assert.deepEqual(await shown('server'), ['version', 'claude', 'users', 'address', 'media', 'move']);
  assert.deepEqual(await open(), []);
});

test('a row that could not be read says so', async () => {
  mock.state.settings = null;
  mock.state.users = null;
  await visit();
  for (const [id, words] of [['claude', 'Claude'], ['address', 'Address'], ['media', 'Audio and video'], ['users', 'People']]) await named(id, `${words}, could not load`);
});

test('a state of the export that cannot be read is said, and read again', async () => {
  for (const [away, failure] of [[0, 500], [60_000, 0]]) {
    Object.assign(mock.state, { exportFailure: failure, awayUntil: Date.now() + away });
    await visit();
    await named('move', 'Backup and move, could not load');
    assert.equal(await p.evaluate(`document.querySelector('#move .row-state').classList.contains('marked')`), true);
    assert.equal(await p.evaluate(`document.getElementById('export-result').textContent`), 'Could not load the state of the file. Squirrel asks again.');
    Object.assign(mock.state, { exportFailure: 0, awayUntil: 0 });
    await named('move', 'Backup and move');
    assert.equal(await p.evaluate(`document.getElementById('export-result').textContent`), '');
    assert.equal(await p.evaluate(`document.getElementById('export-form').hidden`), false);
  }
});

test('without stored settings an admin gets no way to set up a provider', async () => {
  const controls = `document.querySelectorAll('#logins .change-app, [data-setup="aad"], #logins form').length`;
  mock.state.providers = ['github'];
  await visit('/settings.html#logins');
  await shows(`${controls} === 2`, 'Change app and Add');
  for (const prepare of [() => { mock.state.settings = null; }, () => { mock.state.settingsServed = false; }]) {
    Object.assign(mock.state, { settings: SETTINGS(), settingsServed: true });
    prepare();
    await visit('/settings.html#logins');
    await shows(`document.querySelector('#login-list li') !== null`, 'the logins');
    await p.evaluate(`new Promise((resolve) => setTimeout(resolve, 500))`);
    assert.equal(await p.evaluate(controls), 0);
  }
});

test('a host without stored settings and logins shows an admin no empty row', async () => {
  Object.assign(mock.state, { settingsServed: false, loginsServed: false });
  await visit();
  await shows(`['logins', 'claude', 'address', 'media'].every((id) => document.getElementById(id).hidden)`, 'no rows');
  assert.deepEqual(await shown('you'), ['onedrive']);
});

test('the name of the own user is shown, not a number', async () => {
  mock.state.users[0] = user('1', null, { role: 'admin', isMe: true });
  await visit('/settings.html#users');
  await loaded();
  assert.equal(await p.evaluate(`document.querySelector('#user-list h3').textContent`), 'tester');
});

test('each address to register has a copy icon directly after it', async () => {
  mock.state.providers = ['github'];
  await visit('/settings.html#logins');
  await shows(`document.querySelector('[data-setup="aad"][aria-expanded]') !== null && document.querySelector('#logins .change-app') !== null`, 'Add');
  await p.evaluate(`document.querySelector('[data-setup="aad"]').click(); document.querySelector('#logins [aria-label="Change app of GitHub"]').click()`);
  await shows(`document.querySelectorAll('#login-list form .copy').length === 2`, 'addresses');
  await p.evaluate(`navigator.clipboard.writeText = (value) => { window.copied = value; return Promise.resolve(); }`);
  await p.evaluate(`document.querySelector('#app-aad .copy').click()`);
  await shows(`window.copied === 'https://squirrel.example.com/signin-oidc' && document.querySelector('#app-aad .copy-line [role="status"]').textContent === 'Copied'`, 'copied');
  assert.deepEqual(await p.evaluate(`[...document.querySelectorAll('#login-list form .copy')].map((b) => {
    const code = b.previousElementSibling.getBoundingClientRect();
    const r = b.getBoundingClientRect();
    return [b.getAttribute('aria-label'), r.width, r.height, r.left >= code.right, r.top < code.bottom && r.bottom > code.top];
  })`), [['Copy the address', 44, 44, true, true], ['Copy the address', 44, 44, true, true]]);
});

test('at 320 px and with large text nothing scrolls sideways, closed or with any row open', async () => {
  mock.state.oneDrive.connection = { account: 'name@example.com', folder: 'Apps/Squirrel', written: 120, waiting: 198, lastSyncedAt: null, trouble: null };
  mock.state.update = UPDATE({ latest: '0.28.0', available: true });
  await send('Page.enable', {});
  try {
    for (const size of [16, 32]) {
      await send('Page.setFontSizes', { fontSizes: { standard: size, fixed: size } });
      await width(320);
      await visit();
      await loaded();
      assert.equal(await p.evaluate(`getComputedStyle(document.body).fontSize`), `${size}px`);
      assert.equal(await fits(320), true, `closed ${size}`);
      for (const id of ROWS) {
        await p.evaluate(`document.getElementById('${id}').open = true`);
        assert.equal(await fits(320), true, `${id} ${size}`);
      }
    }
  } finally {
    await send('Page.setFontSizes', { fontSizes: { standard: 16, fixed: 13 } });
  }
});

test('proof shots of each screen at 390 and 1280 px, by day and by night (SHOT only)', async (t) => {
  if (!process.env.SHOT) return t.skip('SHOT is not set');
  const problem = () => {
    mock.state.users.push(user('3', 'hubot', { status: 'requested' }), user('4', 'octocat', { status: 'requested' }));
    mock.state.oneDrive.connection = { account: 'name@example.com', folder: 'Apps/Squirrel', written: 120, waiting: 198, lastSyncedAt: null, trouble: 'signed-out' };
    mock.state.update = UPDATE({ latest: '0.28.0', available: true });
    mock.state.settings['claude.token'] = { source: 'server', isSet: false };
  };
  const screens = [
    ['admin', '', () => {}],
    ['user', '', () => { mock.state.admin = false; }],
    ['problem', '', problem],
    ...ROWS.map((id) => [id, `#${id}`, () => {}]),
  ];
  const saved = { users: mock.state.users, settings: mock.state.settings, update: mock.state.update };
  for (const [screen, hash, prepare] of screens) {
    for (const w of [390, 1280]) {
      for (const scheme of ['light', 'dark']) {
        Object.assign(mock.state, { admin: true, users: [...saved.users], settings: { ...saved.settings }, update: saved.update });
        mock.state.oneDrive.connection = null;
        prepare();
        await width(w);
        await send('Emulation.setEmulatedMedia', { features: [{ name: 'prefers-color-scheme', value: scheme }] });
        await visit(`/settings.html${hash}`);
        await loaded();
        await p.evaluate(`document.activeElement.blur(); scrollTo(0, 0)`);
        await new Promise((resolve) => { setTimeout(resolve, 600); });
        const { data } = await send('Page.captureScreenshot', { format: 'png', captureBeyondViewport: true });
        await writeFile(`${process.env.SHOT}-${screen}-${w}-${scheme}.png`, Buffer.from(data, 'base64'));
      }
    }
  }
  await send('Emulation.setEmulatedMedia', { features: [] });
});

const stored = (value) => ({ source: 'stored', isSet: true, value, updatedAt: '2026-12-23T12:00:00.000Z' });
const file = (state) => ({ state, size: state === 'ready' ? 12_300_000 : null, message: null, readyAt: Date.now() + 600_000, then: null });

test('Audio and video says On or Off, and Backup and move says only that a file is ready', async () => {
  const cases = [
    ['stored-on', stored(true), file('ready'), 'on', ', file ready'],
    ['stored-off', stored(false), null, 'off', ''],
    ['server-on', { source: 'server', isSet: true, effective: true }, file('running'), 'on', ''],
    ['server-off', { source: 'server', isSet: true, effective: false }, null, 'off', ''],
    ['not-installed', { source: 'server', isSet: false, effective: false }, null, 'off', ''],
  ];
  for (const [shot, media, exported, on, ready] of cases) {
    mock.state.settings['media.enabled'] = media;
    mock.state.exported = exported;
    await visit();
    await loaded();
    await named('media', `Audio and video, ${on}`);
    await named('move', `Backup and move${ready}`);
    if (process.env.SHOT) {
      const { data } = await send('Page.captureScreenshot', { captureBeyondViewport: true });
      await writeFile(`${process.env.SHOT}-${shot}.png`, Buffer.from(data, 'base64'));
    }
    await p.evaluate(`document.getElementById('media').open = true`);
    if (media.source === 'server') {
      assert.equal(await p.evaluate(`document.getElementById('f-media-enabled').value`), '', shot);
      assert.equal(await p.evaluate(`document.getElementById('f-media-enabled-state').textContent`), media.isSet ? 'from the server' : '', shot);
    }
  }
});

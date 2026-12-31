// Setting up a login provider in three steps in the row "Sign-in" (#1106), in headless Chromium against the mock API.
// Sample data only. Run: cd web && npm run e2e. SHOT=<path prefix> also writes the screens at 390 and 1280 px, by day and by night.
import { after, before, beforeEach, test } from 'node:test';
import assert from 'node:assert/strict';
import { writeFile } from 'node:fs/promises';
import { launch } from './browser.mjs';
import { createMockApi } from './mock-api.mjs';
import { popup, WAITING } from './restart-popup.mjs';

let mock;
let base;
let browser;
let p;

const ONE_DRIVE = '11111111-1111-1111-1111-111111111111';
const APP = '22222222-2222-2222-2222-222222222222';
const SECRET = 'sample-secret-value-9zq';
const server = (value) => ({ source: 'server', isSet: true, ...(value === undefined ? {} : { value }) });
const none = () => ({ source: 'server', isSet: false });
const SETTINGS = () => ({
  publicAddress: server('https://squirrel.example.com'),
  'microsoft.clientId': none(),
  'microsoft.clientSecret': none(),
  'microsoft.accounts': none(),
  'github.clientId': server('Iv1.demo'),
  'github.clientSecret': server(),
});
const login = (provider, name, current = false) => ({ provider, name, addedAt: '2026-11-01T12:00:00.000Z', current });

const shows = (expression, what, timeout = 40000) => p.waitFor(expression, { what, timeout });
const says = (selector, words) => shows(`document.querySelector('${selector}')?.textContent.includes(${JSON.stringify(words)})`, words);
const result = () => p.evaluate(`document.getElementById('logins-result').textContent`);
const width = (w) => browser.send('Emulation.setDeviceMetricsOverride', { width: w, height: 900, deviceScaleFactor: 1, mobile: false }, p.sessionId);
const puts = () => mock.state.requests.filter((r) => r.method === 'PUT' && r.path === '/api/settings').map((r) => r.body.settings);
const posts = () => mock.state.requests.filter((r) => r.method === 'POST' && r.path.startsWith('/api/logins/')).length;
const focused = () => p.evaluate(`document.activeElement.id || document.activeElement.getAttribute('aria-label') || document.activeElement.textContent`);
const state = () => p.evaluate(`document.querySelector('#logins .row-state').textContent`);
const value = (id) => p.evaluate(`document.getElementById('${id}').value`);
const form = (provider = 'aad') => `#app-${provider}`;
const press = (label) => p.evaluate(`document.querySelector('#logins [aria-label="${label}"]').click()`);
const type = async (id, words) => {
  await p.evaluate(`document.getElementById('${id}').value = ''`);
  await p.type(`#${id}`, words);
};
const submit = (provider = 'aad') => p.evaluate(`document.querySelector('${form(provider)} [type="submit"]').click()`);
const button = (label, provider = 'aad') => p.evaluate(`[...document.querySelectorAll('${form(provider)} button')].find((b) => b.textContent === '${label}').click()`);
const stepError = (n, provider = 'microsoft') => p.evaluate(`document.getElementById('f-${provider}-step${n}').textContent`);
/** Everything that could hold a secret: the page, its fields, its address and its storage. */
const everything = () => p.evaluate(`document.documentElement.outerHTML + [...document.querySelectorAll('input')].map((i) => i.value).join()
  + location.href + JSON.stringify(sessionStorage) + JSON.stringify(localStorage)`);

async function open(query = '') {
  await p.goto(`${base}/__mock/blank`);
  await p.evaluate(`location.href = '/settings.html${query}#logins'`);
  await shows(`location.pathname === '/settings.html' && document.querySelector('#login-list li.login') !== null && document.querySelector('#logins .change-app') !== null`, 'the logins');
}

async function openSteps() {
  await open();
  await press('Set up at Microsoft');
  await shows(`document.querySelector('${form()}') !== null`, 'steps');
}

async function fillIn(clientId = APP, secret = SECRET) {
  await type('f-microsoft-clientId', clientId);
  await type('f-microsoft-clientSecret', secret);
}

before(async () => {
  mock = createMockApi();
  base = await mock.listen();
  browser = await launch({ extraArgs: process.env.CI ? ['--no-sandbox'] : [] });
  p = await browser.newPage();
});

beforeEach(async () => {
  Object.assign(mock.state, {
    admin: true, auth: true, offline: false, requests: [], providers: ['github'], signedOut: false, forbidden: false,
    logins: [login('github', 'sample-user', true)], loginsServed: true, loginsFail: 0, loginTicket: null, addResult: 'added',
    addName: 'sample@example.com', loginOffer: null, staleSignIn: false, userId: '1', nextUserId: null,
    settings: SETTINGS(), settingsServed: true, settingsFailure: null, checks: null, checkStatus: 0, checkName: null, oneDriveClientId: ONE_DRIVE,
    restartDelayMs: 1200, restartMs: 2500, downFrom: 0, downUntil: 0, users: [], proxyChange: null, backfill: null,
  });
  Object.assign(mock.state.oneDrive, { available: false, connection: null, signIn: null, failWith: null, failReads: 0 });
  await width(390);
  await p.goto(`${base}/__mock/blank`);
  await p.evaluate(`sessionStorage.clear(); localStorage.clear()`);
});

after(async () => {
  await browser?.close();
  await mock?.close();
});

test('by keyboard from no Microsoft app to signed in with both', async () => {
  await open();
  assert.equal(await state(), 'GitHub');
  await p.evaluate(`document.querySelector('[aria-label="Set up at Microsoft"]').focus()`);
  await p.press('Enter');
  await shows(`document.activeElement.id === 'app-aad'`, 'the steps have the focus');
  const reached = [];
  for (let i = 0; i < 5; i += 1) {
    await p.press('Tab');
    reached.push(await focused());
    if (reached.at(-1) === 'f-microsoft-clientId') break;
  }
  assert.deepEqual(reached, ['your app at Microsoft', 'Copy the address', 'f-microsoft-clientId']);
  assert.equal(await p.evaluate(`document.querySelector('${form()} code').textContent`), 'https://squirrel.example.com/signin-oidc');
  assert.equal(await p.evaluate(`document.getElementById('f-microsoft-accounts').checkVisibility()`), false, 'no question about accounts');
  await p.type('#f-microsoft-clientId', APP);
  await p.press('Tab');
  assert.equal(await focused(), 'f-microsoft-clientSecret');
  await p.type('#f-microsoft-clientSecret', SECRET);
  await p.press('Enter');
  await says('#logins-result', 'Microsoft connected. You can sign in with both.');
  assert.equal(await state(), 'GitHub and Microsoft');
  assert.deepEqual(puts(), [{ 'microsoft.clientId': APP, 'microsoft.clientSecret': SECRET }]);
  assert.equal(await focused(), 'logins-heading');
  assert.equal((await everything()).includes(SECRET), false);
  assert.equal(mock.state.requests.some((r) => r.path.includes(SECRET)), false);
});

test('the client id of OneDrive gets personal accounts without a question', async () => {
  await openSteps();
  await fillIn(ONE_DRIVE);
  await submit();
  await says('#logins-result', 'Microsoft connected.');
  assert.deepEqual(puts(), [{ 'microsoft.clientId': ONE_DRIVE, 'microsoft.clientSecret': SECRET, 'microsoft.accounts': 'personal' }]);
});

test('a wrong client id and a wrong secret are told at their step; the client id stays and the secret does not', async () => {
  await openSteps();
  for (const [field, step, words] of [['clientId', 2, 'Microsoft does not know this client ID.'], ['clientSecret', 3, 'Copy the Value, not the Secret ID.']]) {
    mock.state.checks = () => ({ checks: { microsoft: 'wrong' }, wrongFields: { microsoft: field } });
    await fillIn();
    await submit();
    await shows(`document.getElementById('f-microsoft-step${step}').textContent.includes(${JSON.stringify(words)})`, words);
    assert.equal(await stepError(step === 2 ? 3 : 2), '');
    assert.equal(await value('f-microsoft-clientId'), APP);
    assert.equal(await value('f-microsoft-clientSecret'), '');
    await shows(`document.activeElement.id === 'f-microsoft-${field}'`, 'focus on the wrong field');
    assert.equal((await everything()).includes(SECRET), false);
  }
  assert.deepEqual(puts(), []);
});

test('a missing value and a value that the server refuses are told at their step', async () => {
  await openSteps();
  await submit();
  await says('#f-microsoft-step2', 'Type the client ID.');
  await type('f-microsoft-clientId', APP);
  await submit();
  await says('#f-microsoft-step3', 'Type the client secret.');
  mock.state.checkStatus = 400;
  await fillIn();
  await submit();
  await says(`${form()} [data-result]`, 'Test failure.');
  for (const [field, step] of [['clientId', 2], ['clientSecret', 3]]) {
    mock.state.checkName = `microsoft.${field}`;
    await submit();
    await says(`#f-microsoft-step${step}`, 'Test failure.');
    assert.equal(await stepError(step === 2 ? 3 : 2), '');
    await says(`${form()} [data-result]`, 'Nothing was saved.');
    await shows(`document.activeElement.id === 'f-microsoft-${field}'`, 'focus on the refused field');
  }
  assert.deepEqual(puts(), []);
});

test('an app for the other kind of accounts: Squirrel changes it, says so and goes on once', async () => {
  mock.state.checks = (settings) => ({ checks: { microsoft: settings['microsoft.accounts'] === 'personal' ? 'valid' : 'wrong-accounts' } });
  await openSteps();
  await fillIn();
  await submit();
  await says('#logins-result', 'Microsoft connected. You can sign in with both. Your app is for personal accounts only, so Squirrel set that.');
  assert.deepEqual(puts(), [{ 'microsoft.clientId': APP, 'microsoft.clientSecret': SECRET, 'microsoft.accounts': 'personal' }]);

  mock.state.checks = () => ({ checks: { microsoft: 'wrong-accounts' } });
  mock.state.requests.length = 0;
  Object.assign(mock.state, { providers: ['github'], logins: [login('github', 'sample-user', true)], settings: SETTINGS() });
  await openSteps();
  await fillIn();
  await submit();
  await says('#f-microsoft-step2', 'does not take this app');
  assert.equal(mock.state.requests.filter((r) => r.path === '/api/settings/check').length, 2);
  assert.deepEqual(puts(), []);
});

test('when the sign-in says the other kind of accounts, Squirrel sets it and goes to Microsoft once more', async () => {
  mock.state.addResult = ['failed&signin=microsoft-personal', 'added'];
  await openSteps();
  await fillIn();
  await submit();
  await says('#logins-result', 'Microsoft connected. You can sign in with both. Your app is for personal accounts only, so Squirrel set that.');
  assert.deepEqual(puts(), [{ 'microsoft.clientId': APP, 'microsoft.clientSecret': SECRET }, { 'microsoft.accounts': 'personal' }]);
  assert.equal(posts(), 2);
  assert.equal(await p.evaluate(`document.getElementById('signin-refusal')`), null);

  Object.assign(mock.state, { providers: ['github'], logins: [login('github', 'sample-user', true)], settings: SETTINGS(), requests: [] });
  mock.state.addResult = ['failed&signin=microsoft-personal', 'failed&signin=microsoft-all'];
  await openSteps();
  await fillIn();
  await submit();
  await says('#f-microsoft-step2', 'Microsoft still does not take this app.');
  assert.equal(posts(), 2, 'once');
});

test('a link alone never changes the kind of accounts', async () => {
  await open('?login=failed&signin=microsoft-personal');
  await says('#logins-result', 'The sign-in did not work.');
  assert.deepEqual(puts(), []);
});

test('a sign-in that fails, for example for an address that is not registered, names step 1 and keeps the client id', async () => {
  mock.state.addResult = 'failed';
  await openSteps();
  await fillIn();
  await submit();
  await says('#logins-result', 'When the provider said that the address does not match, look at step 1.');
  assert.equal(await value('f-microsoft-clientId'), APP);
  assert.equal(await value('f-microsoft-clientSecret'), '');
});

test('back from the provider half way, the steps are there again, also when the browser restores the page', async () => {
  mock.state.addResult = 'added';
  await openSteps();
  await fillIn();
  // The provider shows its own error page and the user presses Back.
  await p.evaluate(`window.realFetch = window.fetch; window.fetch = async (url, options) => {
    const res = await window.realFetch(url, options);
    return url === '/api/logins/aad' && options.method === 'POST' ? new Response('{"url":"/__mock/blank"}') : res;
  }`);
  await submit();
  await shows(`location.pathname === '/__mock/blank'`, 'at the provider');
  await open();
  await says('#logins-result', 'You are back without signing in with Microsoft. Nothing was connected.');
  await shows(`document.getElementById('f-microsoft-clientId')?.value === '${APP}'`, 'filled in');
  assert.equal(await value('f-microsoft-clientSecret'), '');

  await p.evaluate(`sessionStorage.setItem('squirrel.adding-login', JSON.stringify({ user: 'github:1', provider: 'aad' }))`);
  await p.evaluate(`document.getElementById('logins-result').textContent = ''; window.dispatchEvent(new PageTransitionEvent('pageshow', { persisted: true }))`);
  await says('#logins-result', 'You are back without signing in with Microsoft.');
});

test('an old sign-in asks for a new one before the login is added', async () => {
  mock.state.staleSignIn = true;
  await openSteps();
  await fillIn();
  await submit();
  await shows(`document.querySelector('#login-list li[data-provider="aad"] #login-again')?.checkVisibility()`, 'sign in again');
  assert.equal(await p.evaluate(`document.querySelector('${form()}')`), null, 'the steps are closed');
  await p.evaluate(`window.oldPage = true; document.querySelector('#login-again a.oauth-github').click()`);
  await shows(`window.oldPage === undefined && document.getElementById('login-row-result')?.textContent.includes('One step left.')`, 'back');
  await p.press('Enter');
  await says('#logins-result', 'Microsoft connected.');
});

test('a restart that takes long is said, and Continue goes on without saving again', async () => {
  mock.state.restartDelayMs = 0;
  mock.state.restartMs = 3_600_000;
  await openSteps();
  await fillIn();
  await submit();
  await popup(p).says(WAITING);
  assert.equal(await value('f-microsoft-clientSecret'), '');
  await p.evaluate(`{ const real = Date.now; Date.now = () => real() + 61000; }`);
  await popup(p).says('Squirrel is not back', 'systemctl status squirrel-web squirrel-worker');
  await popup(p).press('Close');
  await says(`${form()} [data-result]`, 'systemctl status squirrel-web squirrel-worker');
  mock.state.downUntil = 0;
  await submit();
  await says('#logins-result', 'Microsoft connected.');
  assert.equal(puts().length, 1);
});

test('a set-up whose restart takes longer than the fresh time asks to sign in again at Connect account', async () => {
  mock.state.restartDelayMs = 0;
  mock.state.restartMs = 3_600_000;
  await openSteps();
  await fillIn();
  assert.equal(await p.evaluate(`document.querySelector('${form()} [type="submit"]').textContent`), 'Save and continue');
  await submit();
  await popup(p).says(WAITING);
  await p.evaluate(`{ const real = Date.now; Date.now = () => real() + 700000; }`);
  await popup(p).says('Squirrel is not back');
  await popup(p).press('Close');
  await popup(p).gone();
  await says(`${form()} [data-result]`, 'restart is not done');
  mock.state.downUntil = 0;
  mock.state.staleSignIn = true;
  await submit();
  await shows(`document.querySelector('#login-list li[data-provider="aad"] #login-again')?.checkVisibility()`, 'at the row');
  assert.equal(await p.evaluate(`document.querySelector('#login-list li[data-provider="aad"] button[data-add]').textContent`), 'Connect account');
  assert.equal(await focused(), 'login-again');
});

test('a provider out of reach offers Save anyway', async () => {
  mock.state.checks = () => ({ checks: { microsoft: 'unreachable' } });
  await openSteps();
  await fillIn();
  await submit();
  await says(`${form()} [data-result]`, 'could not be checked');
  await button('Save anyway');
  await says('#logins-result', 'Microsoft connected.');
});

test('without a public address step 1 sends to Address', async () => {
  mock.state.settings.publicAddress = none();
  await openSteps();
  assert.match(await p.evaluate(`document.querySelector('${form()} li').innerText`), /Save the public address of this server first/);
  await p.evaluate(`document.querySelector('${form()} a[href="#address"]').click()`);
  await shows(`document.getElementById('address').open`, 'Address');
});

test('Change app has the choice of accounts, and saves a new one', async () => {
  mock.state.settings = { ...SETTINGS(), 'microsoft.clientId': server(APP), 'microsoft.clientSecret': server() };
  mock.state.providers = ['github', 'aad'];
  mock.state.logins.push(login('aad', 'sample@example.com'));
  await open();
  await press('Change app of Microsoft');
  await shows(`document.getElementById('f-microsoft-accounts')?.checkVisibility()`, 'choice');
  assert.equal(await value('f-microsoft-clientId'), APP);
  assert.equal(await value('f-microsoft-clientSecret'), '');
  assert.equal(await p.evaluate(`document.querySelector('${form()} [type="submit"]').textContent`), 'Save');
  await submit();
  await says(`${form()} [data-result]`, 'Nothing changed.');
  await p.evaluate(`document.querySelector('${form()} [data-result]').classList.remove('pressed-again')`);
  await submit();
  await shows(`document.querySelector('${form()} [data-result]').classList.contains('pressed-again')`, 'a second press is shown');
  await p.evaluate(`{ const s = document.getElementById('f-microsoft-accounts'); s.value = 'personal';
    for (const type of ['input', 'change']) s.dispatchEvent(new Event(type, { bubbles: true })); }`);
  assert.equal(await value('f-microsoft-accounts'), 'personal');
  await submit();
  await says(`${form()} [data-result]`, 'Saved and restarted.');
  assert.deepEqual(puts(), [{ 'microsoft.accounts': 'personal' }]);
  await press('Change app of Microsoft');
  assert.equal(await p.evaluate(`document.querySelector('${form()}')`), null);
});

const confirmOff = async (provider = 'github') => {
  await button('Turn off', provider);
  await shows(`document.getElementById('turn-off-dialog').open`, 'question');
  await p.evaluate(`document.querySelector('#turn-off-dialog button[value="off"]').click()`);
};
const stored = (extra = {}) => ({ source: 'stored', isSet: true, updatedAt: '2026-12-01T12:00:00.000Z', ...extra });

test('turning off the only way in is refused with the reason', async () => {
  mock.state.settings = { ...SETTINGS(), 'github.clientId': stored({ value: 'Iv1.demo' }), 'github.clientSecret': stored() };
  await open();
  await press('Change app of GitHub');
  await confirmOff();
  await says(`${form('github')} [data-result]`, 'You can not turn off GitHub: then no admin could sign in.');
  assert.deepEqual(mock.state.providers, ['github']);
});

test('turning off a provider takes it away; an app from the server files stays', async () => {
  mock.state.providers = ['github', 'aad'];
  mock.state.settings = { ...SETTINGS(), 'microsoft.clientId': stored({ value: APP }), 'microsoft.clientSecret': stored() };
  await open();
  await press('Change app of Microsoft');
  await confirmOff('aad');
  await says('#logins-result', 'Microsoft is off.');
  assert.deepEqual(puts(), [{ 'microsoft.clientId': null, 'microsoft.clientSecret': null }]);
  assert.equal(await p.evaluate(`document.querySelector('${form()}')`), null);

  await press('Set up at Microsoft');
  await shows(`document.querySelector('${form()}') !== null`, 'steps again');
  await shows(`[...document.querySelectorAll('${form()} button.action')].every((b) => !b.disabled)`, 'buttons that work');
  await fillIn();
  await submit();
  await says('#logins-result', 'Microsoft connected.');

  await open();
  await press('Change app of GitHub');
  await confirmOff();
  await says(`${form('github')} [data-result]`, 'This app comes from the files on the server.');
});

test('a user who is no admin sees only the providers that are on, and no app', async () => {
  mock.state.admin = false;
  await p.goto(`${base}/settings.html#logins`);
  await shows(`document.querySelector('#login-list li.login') !== null`, 'logins');
  assert.deepEqual(await p.evaluate(`[...document.querySelectorAll('#login-list h3')].map((h) => h.textContent)`), ['GitHub']);
  assert.equal(await p.evaluate(`document.querySelector('#logins .change-app, #logins form')`), null);
  assert.equal(await result(), '');
  mock.state.providers = ['github', 'aad'];
  await p.goto(`${base}/__mock/blank`);
  await p.goto(`${base}/settings.html#logins`);
  await shows(`document.querySelector('[aria-label="Connect account at Microsoft"]') !== null`, 'Connect account');
});

test('screens of the flow; nothing scrolls sideways', async () => {
  const screens = [
    ['one', async () => open()],
    ['steps', async () => openSteps()],
    ['error', async () => {
      mock.state.checks = () => ({ checks: { microsoft: 'wrong' }, wrongFields: { microsoft: 'clientSecret' } });
      await openSteps();
      await fillIn();
      await submit();
      await says('#f-microsoft-step3', 'does not accept');
    }],
    ['both', async () => {
      mock.state.providers = ['github', 'aad'];
      mock.state.logins = [login('github', 'sample-user', true), login('aad', 'sample@example.com')];
      mock.state.settings = { ...SETTINGS(), 'microsoft.clientId': stored({ value: APP }), 'microsoft.clientSecret': stored() };
      await open();
    }],
  ];
  const saved = { providers: mock.state.providers, logins: mock.state.logins };
  for (const [name, show] of screens) {
    for (const w of [320, 390, 1280]) {
      for (const scheme of ['light', 'dark']) {
        Object.assign(mock.state, { providers: [...saved.providers], logins: [...saved.logins], settings: SETTINGS(), checks: null });
        await width(w);
        await browser.send('Emulation.setEmulatedMedia', { features: [{ name: 'prefers-color-scheme', value: scheme }] }, p.sessionId);
        await show();
        assert.equal(await p.evaluate(`document.documentElement.scrollWidth <= document.documentElement.clientWidth`), true, `${name} ${w}`);
        if (!process.env.SHOT || w === 320) continue;
        await p.evaluate(`document.activeElement.blur(); scrollTo(0, 0)`);
        await new Promise((resolve) => { setTimeout(resolve, 600); });
        const { data } = await browser.send('Page.captureScreenshot', { format: 'png', captureBeyondViewport: true }, p.sessionId);
        await writeFile(`${process.env.SHOT}-${name}-${w}-${scheme}.png`, Buffer.from(data, 'base64'));
      }
    }
  }
  await browser.send('Emulation.setEmulatedMedia', { features: [] }, p.sessionId);
});

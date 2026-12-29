// The section "How you sign in" of the Settings page (#1036) in headless Chromium against the mock API.
// Run: cd web && npm run e2e. SHOT=<path prefix> also writes the screenshot of each state at 390 px and 1280 px, light and dark.
import { after, before, beforeEach, test } from 'node:test';
import assert from 'node:assert/strict';
import { writeFile } from 'node:fs/promises';
import { launch } from './browser.mjs';
import { createMockApi } from './mock-api.mjs';

let mock;
let base;
let browser;
let p;

const ADDED_AT = '2026-11-01T12:00:00.000Z';
const login = (provider, name, current = false) => ({ provider, name, addedAt: ADDED_AT, current });
const offer = (extra = {}) => ({ provider: 'aad', name: 'sample@example.com', items: 12, learnings: 30, sameAddress: 3, expiresAt: '2026-12-28T12:10:00.000Z', ...extra });
const item = (id, title) => ({ id, title, url: `https://example.com/${id}` });

const width = (w) => browser.send('Emulation.setDeviceMetricsOverride', { width: w, height: 900, deviceScaleFactor: 1, mobile: false }, p.sessionId);
const scheme = (value) => browser.send('Emulation.setEmulatedMedia', { features: [{ name: 'prefers-color-scheme', value }] }, p.sessionId);
const shows = (expression, what) => p.waitFor(expression, { what, timeout: 15000 });
const text = (id) => p.evaluate(`document.getElementById('${id}').textContent`);
const says = (id, part) => shows(`document.getElementById('${id}')?.textContent.includes(${JSON.stringify(part)})`, part);
const visible = (id) => p.evaluate(`document.getElementById('${id}').checkVisibility()`);
const focused = () => p.evaluate(`document.activeElement.id`);
const button = (label) => `[...document.querySelectorAll('#logins button')].find((b) => (b.getAttribute('aria-label') ?? b.textContent) === '${label}')`;
const enter = async (label) => {
  await p.evaluate(`${button(label)}.focus()`);
  await p.press('Enter');
};
const answer = async (value) => {
  await shows(`document.getElementById('remove-login-dialog').open`, 'question');
  await p.evaluate(`document.querySelector('#remove-login-dialog button[value="${value}"]').focus()`);
  await p.press('Enter');
  await shows(`!document.getElementById('remove-login-dialog')?.open`, 'closed');
};
const calls = () => mock.state.requests.filter((r) => r.path.startsWith('/api/logins') && r.method !== 'GET').map((r) => `${r.method} ${r.path.slice('/api/logins'.length)}`);
const rows = () => p.evaluate(`[...document.querySelectorAll('#login-list li.login')].map((li) => li.querySelector('h3').textContent + (li.querySelector('button.danger') ? '' : ' (off)'))`);
const reason = (provider) => p.evaluate(`document.querySelector('#login-list li[data-provider="${provider}"] .reason')?.textContent ?? null`);
const fits = () => p.evaluate(`document.documentElement.scrollWidth <= document.documentElement.clientWidth`);

/** Goes to a page that redirects or changes its own address, which `goto` cannot wait for. */
async function visit(path) {
  await p.goto(`${base}/__mock/blank`);
  await p.evaluate(`location.href = '${path}'`);
}

const openRow = () => p.evaluate(`document.getElementById('logins').open = true`);

async function open(query = '') {
  await visit(`/settings.html${query}`);
  await shows(`document.querySelector('#login-list li') !== null`, 'logins');
  await openRow();
}

before(async () => {
  mock = createMockApi();
  base = await mock.listen();
  browser = await launch({ extraArgs: process.env.CI ? ['--no-sandbox'] : [] });
  p = await browser.newPage();
});

beforeEach(async () => {
  Object.assign(mock.state, {
    admin: false, offline: false, requests: [], users: [], settings: {}, providers: ['github', 'aad'], signedOut: false, forbidden: false,
    loginsServed: true, loginsFail: 0, loginTicket: null, addResult: 'added', addName: 'sample@example.com', loginOffer: null, mergeFails: false, offerFails: 0,
    otherItems: [], logins: [login('github', 'sample-user', true)], staleSignIn: false, userId: '1', nextUserId: null,
  });
  Object.assign(mock.state.oneDrive, { available: false, connection: null, signIn: null, failWith: null, failReads: 0 });
  mock.state.items.clear();
  await width(390);
  await p.goto(`${base}/__mock/blank`);
  await p.evaluate(`localStorage.clear()`);
});

after(async () => {
  await browser?.close();
  await mock?.close();
});

const signIn = async (provider) => {
  await shows(`document.getElementById('login-again').checkVisibility()`, 'sign in again');
  assert.equal(await focused(), 'login-again');
  assert.match(await p.evaluate(`document.querySelector('#login-again a.oauth-${provider}').getAttribute('href')`), /[?&]again=1&/);
  await p.evaluate(`window.oldPage = true; document.querySelector('#login-again a.oauth-${provider}').focus()`);
  await p.press('Enter');
  await shows(`window.oldPage === undefined && document.querySelector('#login-list li') !== null`, 'back');
};

test('after a refusal the user signs in again and adds the login, by keyboard', async () => {
  mock.state.staleSignIn = true;
  await open();
  await enter('Connect account at Microsoft');
  await shows(`document.getElementById('login-again').checkVisibility()`, 'sign in again');
  assert.equal(await text('login-again-text'), 'First sign in with GitHub again. That keeps your account safe. After that, choose Connect account.');
  assert.deepEqual(await p.evaluate(`[...document.querySelectorAll('#login-again a')].map((a) => a.textContent)`), ['Sign in with GitHub']);
  assert.equal(mock.state.loginTicket, null);

  await signIn('github');
  await says('login-row-result', 'You are signed in again. One step left.');
  assert.equal(await p.evaluate(`document.activeElement.getAttribute('aria-label')`), 'Connect account at Microsoft');
  assert.equal(await p.evaluate(`location.search + location.hash`), '#logins');
  assert.equal(await visible('login-again'), false);
  assert.deepEqual(calls(), ['POST /aad'], 'nothing happens by itself');

  await p.press('Enter');
  await says('logins-result', 'Microsoft connected. You can sign in with both.');
  assert.deepEqual(await rows(), ['GitHub', 'Microsoft']);
});

test('after a new sign-in the user goes on with a removal or a merge; nothing happens by itself', async () => {
  const both = () => [login('github', 'sample-user', true), login('aad', 'sample@example.com')];
  mock.state.logins = both();
  mock.state.staleSignIn = true;
  await open();
  await enter('Remove Microsoft');
  await answer('remove');
  await signIn('github');
  await says('login-row-result', 'You are signed in again. One step left.');
  assert.equal(await p.evaluate(`document.activeElement.getAttribute('aria-label')`), 'Remove Microsoft');
  assert.deepEqual(await rows(), ['GitHub (off)', 'Microsoft']);

  mock.state.logins = [login('github', 'sample-user', true)];
  mock.state.loginOffer = offer();
  mock.state.staleSignIn = true;
  await open('?login=offer');
  await offerShows();
  await enter('Bring together');
  await signIn('github');
  await says('login-row-result', 'You are signed in again. One step left.');
  assert.equal(await focused(), 'login-merge');
  assert.equal(mock.state.logins.length, 1);
  await p.press('Enter');
  await says('logins-result', 'Brought together.');
});

test('a new change takes the request to sign in again away', async () => {
  mock.state.loginOffer = offer();
  mock.state.staleSignIn = true;
  await open('?login=offer');
  await offerShows();
  await enter('Bring together');
  await shows(`document.getElementById('login-again').checkVisibility()`, 'sign in again');
  await enter('Leave it');
  await says('logins-result', 'Left as it is.');
  assert.equal(await visible('login-again'), false);

  mock.state.logins = [login('github', 'sample-user', true), login('aad', 'sample@example.com')];
  await open();
  await enter('Remove Microsoft');
  await answer('remove');
  await shows(`document.getElementById('login-again').checkVisibility()`, 'sign in again');
  mock.state.staleSignIn = false;
  await enter('Remove Microsoft');
  await answer('remove');
  await says('logins-result', 'Microsoft removed.');
  assert.equal(await visible('login-again'), false);
});

test('a sign-in of another user goes on with nothing', async () => {
  mock.state.staleSignIn = true;
  mock.state.nextUserId = '2';
  await open();
  await enter('Connect account at Microsoft');
  await signIn('github');
  await shows(`location.search === '' && document.querySelector('#login-list li') !== null`, 'normal page');
  assert.equal(await text('logins-result'), '');
  assert.equal(await p.evaluate(`sessionStorage.length`), 0);
});

test('a user moves from GitHub to Microsoft with links in both, by keyboard', async () => {
  mock.seed([item('own-github', 'Saved with GitHub')]);
  mock.state.otherItems = [item('own-microsoft', 'Saved with Microsoft')];
  mock.state.addResult = 'offer';
  await p.goto(`${base}/topics.html`);
  await shows(`document.getElementById('settings-link') !== null`, 'the Settings link of a user');
  await open();
  await shows(`document.getElementById('settings-link') !== null`, 'the link stays');
  assert.equal(await text('settings-status'), '');
  assert.deepEqual(await rows(), ['GitHub (off)']);

  // Back from Microsoft, the server holds the offer. A new POST forgets an older one, so the test sets it on the return.
  await enter('Connect account at Microsoft');
  await says('logins-result', 'The offer has ended.');
  mock.state.loginOffer = offer({ items: 1, sameAddress: 1 });
  await open('?login=offer');
  await shows(`document.getElementById('login-offer').checkVisibility()`, 'offer');
  assert.equal(await text('login-offer-text'), 'This Microsoft account has 1 link of its own here. Bring it together with yours? 1 is of the same page; both stay. This can not be undone.');
  assert.equal(await focused(), 'login-offer');

  await enter('Bring together');
  await says('logins-result', 'Brought together. 1 link came to yours. You can sign in with both.');
  assert.equal(await focused(), 'logins-heading');
  assert.equal(await visible('login-offer'), false);
  assert.equal(await p.evaluate(`location.search`), '');
  assert.deepEqual(await rows(), ['GitHub', 'Microsoft']);

  await visit('/.auth/login/aad?post_login_redirect_uri=/settings.html');
  await shows(`document.querySelector('#login-list li[data-provider="aad"] .meta')?.textContent.includes('this session')`, 'signed in with Microsoft');
  await openRow();
  await enter('Remove GitHub');
  await shows(`document.getElementById('remove-login-dialog').open`, 'question');
  assert.equal(await text('remove-login-question'), 'You then sign in with Microsoft only. Your links stay.');
  await answer('remove');
  await says('logins-result', 'GitHub removed. Your links stay.');
  assert.equal(await focused(), 'logins-heading');
  assert.deepEqual(await rows(), ['Microsoft (off)']);
  assert.equal(await reason('aad'), null);
  assert.deepEqual(calls(), ['POST /aad', 'POST /merge', 'DELETE /github']);

  await p.goto(`${base}/index.html`);
  await shows(`document.querySelectorAll('#server-list li.item').length === 2`, 'both links');
  const list = await p.evaluate(`document.getElementById('server-list').textContent`);
  assert.match(list, /Saved with GitHub/);
  assert.match(list, /Saved with Microsoft/);
});

test('after adding a login it says so, and the login of this session can be removed, which signs out', async () => {
  await open();
  await enter('Connect account at Microsoft');
  await says('logins-result', 'Microsoft connected. You can sign in with both.');
  assert.equal(await focused(), 'logins-heading');
  assert.deepEqual(await rows(), ['GitHub', 'Microsoft']);
  assert.equal(await p.evaluate(`location.search + location.hash`), '#logins');

  await enter('Remove GitHub');
  await shows(`document.getElementById('remove-login-dialog').open`, 'question');
  assert.equal(await text('remove-login-question'), 'You then sign in with Microsoft only. Your links stay. You are signed in with GitHub now, so you sign in again.');
  await answer('cancel');
  assert.deepEqual(calls(), ['POST /aad']);
  await enter('Remove GitHub');
  await answer('remove');
  await shows(`location.pathname === '/' && document.getElementById('welcome')?.checkVisibility()`, 'signed out');
  assert.equal(mock.state.signedOut, true);
});

test('the last login has no Remove; a login that never signed in here does not free this one', async () => {
  await open();
  assert.deepEqual(await rows(), ['GitHub (off)']);
  assert.equal(await reason('github'), null, 'nobody looks for Remove next to the only login');

  mock.state.logins.push({ ...login('aad', 'sample@example.com'), addedAt: '2026-12-01T12:00:00.000Z' });
  await open();
  assert.deepEqual(await rows(), ['GitHub (off)', 'Microsoft']);
  assert.equal(await reason('github'), 'To remove this one, sign in with Microsoft once first.');

  mock.state.providers = ['github'];
  await open();
  assert.match(await reason('github'), /no other login of yours can take its place/);
});

test('a provider without an app: an admin gets the steps behind Add, another user nothing', async () => {
  mock.state.providers = ['github'];
  await open();
  assert.equal(await p.evaluate(`document.querySelector('#logins [data-add="aad"], #logins [data-setup="aad"]')`), null);

  mock.state.admin = true;
  await open();
  await shows(`document.querySelector('[aria-label="Set up at Microsoft"]') !== null`, 'Set up');
  await enter('Set up at Microsoft');
  await shows(`document.getElementById('f-microsoft-clientId') !== null`, 'the steps');
});

test('each other return from the provider says what happened and takes the focus', async () => {
  for (const [result, words] of [
    ['unchanged', 'You have this login already.'], ['not-allowed', 'can not be added'], ['has-provider', 'a login of this provider already'],
    ['expired', 'took too long'], ['failed', 'did not work'],
  ]) {
    await open(`?login=${result}`);
    await says('logins-result', words);
    assert.equal(await focused(), 'logins-heading', result);
  }
  await open('?login=offer');
  await says('logins-result', 'The offer has ended.');
  mock.state.loginOffer = 'not-allowed';
  await open('?login=offer');
  await says('logins-result', 'can not be brought together');
  assert.equal(await visible('login-offer'), false);
});

test('the API fails in the middle of a merge: nothing was changed, and Leave it forgets the offer', async () => {
  mock.state.loginOffer = offer();
  mock.state.mergeFails = true;
  await open('?login=offer');
  await shows(`document.getElementById('login-offer').checkVisibility()`, 'offer');
  await enter('Bring together');
  await says('login-row-result', 'Bringing together failed. Nothing was changed.');
  assert.equal(await visible('login-offer'), true);
  assert.equal(await focused(), 'login-merge');
  assert.deepEqual(await rows(), ['GitHub (off)']);

  await enter('Leave it');
  await says('logins-result', 'Left as it is. Nothing was moved.');
  assert.equal(await focused(), 'logins-heading');
  assert.equal(mock.state.loginOffer, null);
  assert.deepEqual(calls(), ['POST /merge', 'DELETE /merge']);
});

const offerShows = () => shows(`document.getElementById('login-offer').checkVisibility()`, 'offer');
const reload = async () => {
  await p.evaluate(`window.beforeReload = true; location.reload()`);
  await shows(`window.beforeReload === undefined && document.querySelector('#login-list li') !== null`, 'loaded again');
};
/** The server merges, and the page never gets the answer. */
const loseMergeAnswer = () => p.evaluate(`window.fetchBefore = window.fetch; window.fetch = async (url, options) => {
  const res = await window.fetchBefore(url, options);
  if (url !== '/api/logins/merge' || options.method !== 'POST') return res;
  window.fetch = window.fetchBefore;
  throw new TypeError('lost');
}`);

test('after a lost merge answer, a reload and a second try both say that the accounts are together', async () => {
  for (const [again, next] of [['reload', reload], ['retry', () => enter('Bring together')]]) {
    mock.state.logins = [login('github', 'sample-user', true)];
    mock.state.loginOffer = offer();
    await open('?login=offer');
    await offerShows();
    await loseMergeAnswer();
    await enter('Bring together');
    await says('login-row-result', 'The server did not answer.');
    await next();
    await says('logins-result', 'Your accounts are together. You can sign in with both.');
    assert.equal(await visible('login-offer'), false, again);
    assert.equal(await p.evaluate(`location.search`), '', again);
    assert.deepEqual(await rows(), ['GitHub', 'Microsoft'], again);
  }
});

test('after a lost merge answer, Leave it says what happened and never that nothing was moved', async () => {
  for (const [leaving, prepare, words, logins] of [
    ['204', () => {}, 'Your accounts are together. You can sign in with both.', ['GitHub', 'Microsoft']],
    ['no-offer', () => p.evaluate(`window.fetch = (url, options) => url === '/api/logins/merge' && options.method === 'DELETE' ? Promise.resolve(new Response('{"error":"no-offer"}', { status: 404 })) : window.fetchBefore(url, options)`), 'Your accounts are together. You can sign in with both.', ['GitHub', 'Microsoft']],
    ['failed read', () => p.evaluate(`window.fetch = (url, options) => url === '/api/logins' ? Promise.resolve(new Response('', { status: 500 })) : window.fetchBefore(url, options)`), 'The offer has ended. Load this page again.', ['GitHub (off)']],
  ]) {
    mock.state.logins = [login('github', 'sample-user', true)];
    mock.state.loginOffer = offer();
    await open('?login=offer');
    await offerShows();
    await loseMergeAnswer();
    await enter('Bring together');
    await says('login-row-result', 'The server did not answer.');
    await prepare();
    await enter('Leave it');
    await says('logins-result', words);
    assert.equal(await visible('login-offer'), false, leaving);
    assert.equal(await focused(), 'logins-heading', leaving);
    assert.deepEqual(await rows(), logins, leaving);
  }
});

test('a failed read of the offer keeps it for a reload', async () => {
  for (const status of [500, 503]) {
    mock.state.loginOffer = offer();
    mock.state.offerFails = status;
    await open('?login=offer');
    await says('logins-result', 'Could not read the offer. Load this page again.');
    assert.equal(await p.evaluate(`location.search`), '?login=offer');
    mock.state.offerFails = 0;
    await reload();
    await offerShows();
  }
});

test('an Add button works again when Back restores the page', async () => {
  await open();
  await p.evaluate(`document.querySelector('[data-add="aad"]').disabled = true`);
  await p.evaluate(`window.dispatchEvent(new PageTransitionEvent('pageshow', { persisted: true }))`);
  assert.equal(await p.evaluate(`document.querySelector('[data-add="aad"]').disabled`), false);
});

test('a refused add and remove say why', async () => {
  mock.state.logins.push({ ...login('aad', 'sample@example.com'), current: false });
  await open();
  mock.state.offline = true;
  await enter('Remove Microsoft');
  await answer('remove');
  await says('login-row-result', 'You are offline.');
  assert.equal(await p.evaluate(`document.activeElement.getAttribute('aria-label')`), 'Remove Microsoft');
  mock.state.offline = false;

  mock.state.logins.pop();
  await open();
  mock.state.providers = ['github'];
  await enter('Connect account at Microsoft');
  await says('login-row-result', 'This provider is not on.');
  assert.equal(await p.evaluate(`document.activeElement.getAttribute('aria-label')`), 'Connect account at Microsoft');
});

test('a failed read, a failed Leave it and an offer that ended meanwhile say why', async () => {
  mock.state.loginOffer = offer();
  await open('?login=offer');
  await shows(`document.getElementById('login-offer').checkVisibility()`, 'offer');
  mock.state.loginsFail = 500;
  await enter('Leave it');
  await says('login-row-result', 'Test failure.');
  assert.equal(await visible('login-offer'), true);
  assert.equal(await focused(), 'login-leave');
  mock.state.loginsFail = 0;
  mock.state.loginOffer = null;
  await enter('Bring together');
  await says('logins-result', 'The offer has ended.');
  assert.equal(await visible('login-offer'), false);

  mock.state.loginsFail = 500;
  await visit('/settings.html');
  await says('logins-result', 'Could not load your logins.');
  assert.equal(await p.evaluate(`document.querySelector('#logins .row-state').textContent`), 'Could not load');
  mock.state.loginsFail = 401;
  await visit('/settings.html');
  await shows(`document.getElementById('banner').checkVisibility()`, 'signed out');
});

test('a login of this provider that came meanwhile is shown', async () => {
  await open();
  mock.state.logins.push(login('aad', 'sample@example.com'));
  await enter('Connect account at Microsoft');
  await says('login-row-result', 'You have a login of this provider.');
  await shows(`document.querySelectorAll('#login-list li.login').length === 2`, 'read again');
});

test('a host without logins has no section', async () => {
  mock.state.loginsServed = false;
  await p.goto(`${base}/settings.html`);
  await says('settings-status', 'Only an admin can open this');
  assert.equal(await visible('logins'), false);
});

test('the page for an account without access tells how to add it, and a removed login asks for nothing', async () => {
  mock.state.forbidden = true;
  const request = async (status) => {
    await p.goto(`${base}/__mock/blank`);
    await p.goto(`${base}/index.html`);
    await p.evaluate(`window.fetchBefore = window.fetch; window.fetch = (url, options) => url === '/api/access-request' ? Promise.resolve(new Response(JSON.stringify({ status: '${status}' }))) : window.fetchBefore(url, options)`);
    await p.evaluate(`import('/lib/access-request.js').then((m) => m.showAccessRequest(document.getElementById('access-request')))`);
    return p.evaluate(`document.getElementById('access-request').textContent`);
  };
  const stranger = await request('none');
  assert.match(stranger, /Ask for access/);
  assert.match(stranger, /Do you have links here with another account\? Sign in with that one and add this one in Settings\./);
  const removed = await request('removed');
  assert.match(removed, /removed as a login/);
  assert.doesNotMatch(removed, /Ask for access/);
});

const rowOf = (provider) => `document.querySelector('#login-list li[data-provider="${provider}"]')`;
const mainButtons = (provider) => p.evaluate(`[...${rowOf(provider)}.querySelectorAll('button:not(.secondary):not(.link)')].filter((b) => b.checkVisibility()).map((b) => b.textContent)`);
const stateOf = (provider) => p.evaluate(`${rowOf(provider)}.querySelector('.provider-head p')?.textContent`);
const inView = (selector) => p.evaluate(`(() => { const r = document.querySelector('${selector}').getBoundingClientRect(); return r.height > 0 && r.top >= 0 && r.bottom <= innerHeight; })()`);
const phone = () => browser.send('Emulation.setDeviceMetricsOverride', { width: 390, height: 700, deviceScaleFactor: 1, mobile: false }, p.sessionId);
const pressedAgain = (id) => p.evaluate(`document.getElementById('${id}').classList.contains('pressed-again')`);
const labelled = () => p.evaluate(`document.activeElement.getAttribute('aria-label')`);

test('each row has one state in words and at most one main button, for both providers', async () => {
  for (const [own, other, ownName, otherName] of [['github', 'aad', 'GitHub', 'Microsoft'], ['aad', 'github', 'Microsoft', 'GitHub']]) {
    const mine = login(own, 'sample-user', true);

    Object.assign(mock.state, { admin: true, settings: {}, providers: [own], logins: [mine] });
    await open();
    await shows(`${rowOf(other)}?.querySelector('[data-setup]') !== null`, 'Set up');
    assert.equal(await stateOf(other), 'Not set up');
    assert.deepEqual(await mainButtons(other), ['Set up']);
    await enter(`Set up at ${otherName}`);
    await shows(`${rowOf(other)}.querySelector('form') !== null`, 'the steps');
    assert.deepEqual(await mainButtons(other), ['Save and continue']);

    Object.assign(mock.state, { admin: false, providers: [own, other] });
    await open();
    assert.equal(await stateOf(other), 'Ready. Your account is not connected yet.');
    assert.deepEqual(await mainButtons(other), ['Connect account']);
    assert.equal(await p.evaluate(`document.querySelector('#logins .change-app, #logins form')`), null, 'no admin');
    assert.equal(await p.evaluate(`document.querySelector('#logins .row-state').textContent`), `${ownName}. ${otherName}: not connected yet`);

    const key = other === 'aad' ? 'microsoft' : 'github';
    const saved = { source: 'stored', isSet: true, value: 'sample-app' };
    Object.assign(mock.state, { admin: true, settings: { [`${key}.clientId`]: saved, [`${key}.clientSecret`]: saved } });
    await open();
    await shows(`${rowOf(other)}.querySelector('.change-app') !== null`, 'Change app');
    assert.equal(await p.evaluate(`${rowOf(other)}.querySelector('form')`), null, 'the steps are closed');
    await enter(`Change app of ${otherName}`);
    await shows(`${rowOf(other)}.querySelector('form') !== null`, 'the steps');
    assert.deepEqual(await mainButtons(other), ['Save']);

    mock.state.logins = [mine, login(other, 'sample@example.com')];
    await open();
    assert.equal(await stateOf(other), 'sample@example.com');
    assert.equal(await stateOf(own), 'sample-user \u00b7 this session');
    assert.deepEqual(await mainButtons(other), []);
    assert.equal(await p.evaluate(`${rowOf(other)}.querySelector('[data-remove]') !== null`), true);
  }
});

test('a session that is not fresh is answered inside the row of the pressed button, in view, and a second press says it again', async () => {
  await phone();
  const connect = 'Connect account at Microsoft';
  const inMicrosoft = '#login-list li[data-provider="aad"] #login-again';
  const asked = (selector, what) => shows(`document.querySelector('${selector}')?.checkVisibility() && document.activeElement.id === 'login-again'`, what);
  mock.state.staleSignIn = true;
  await open();
  await enter(connect);
  await asked(inMicrosoft, 'at the row');
  assert.equal(await inView(inMicrosoft), true);
  assert.equal(await pressedAgain('login-again'), false);
  assert.deepEqual(await mainButtons('aad'), [], 'the sign-in is the next step');
  await enter(connect);
  await shows(`document.getElementById('login-again').classList.contains('pressed-again') && document.activeElement.id === 'login-again'`, 'again');
  assert.equal(await inView(inMicrosoft), true);

  mock.state.logins = [login('github', 'sample-user', true), login('aad', 'sample@example.com')];
  await open();
  await enter('Remove Microsoft');
  await answer('remove');
  await asked(inMicrosoft, 'at Remove');
  assert.equal(await p.evaluate(`document.querySelector('#login-list [data-remove="aad"]').compareDocumentPosition(document.getElementById('login-again')) & Node.DOCUMENT_POSITION_FOLLOWING`), 4);
  assert.match(await text('login-again-text'), /choose Remove\.$/);
  assert.equal(await inView(inMicrosoft), true);

  mock.state.logins = [login('github', 'sample-user', true)];
  mock.state.loginOffer = offer();
  await open('?login=offer');
  await offerShows();
  await enter('Bring together');
  await asked('#login-offer #login-again', 'at Bring together');
  assert.equal(await inView('#login-offer #login-again'), true);
  assert.match(await text('login-again-text'), /choose Bring together\.$/);
});

test('after the new sign-in the row is in view, Connect account has the focus, and one press goes to the provider', async () => {
  await phone();
  mock.state.staleSignIn = true;
  await open();
  await enter('Connect account at Microsoft');
  await signIn('github');
  await says('login-row-result', 'You are signed in again. One step left.');
  assert.equal(await labelled(), 'Connect account at Microsoft');
  assert.equal(await inView('#login-list li[data-provider="aad"]'), true);
  await p.press('Enter');
  await says('logins-result', 'Microsoft connected.');
  assert.deepEqual(calls(), ['POST /aad', 'POST /aad']);
});

test('each press that is refused for another reason says so in the row, also the second time', async () => {
  await open();
  mock.state.offline = true;
  for (let i = 0; i < 2; i += 1) {
    await enter('Connect account at Microsoft');
    await shows(`document.querySelector('#login-list li[data-provider="aad"] #login-row-result')?.textContent.includes('You are offline.')`, 'in the row');
    assert.equal(await pressedAgain('login-row-result'), true);
    assert.equal(await labelled(), 'Connect account at Microsoft');
  }
});

test('proof shots of each state at 390 px and 1280 px, by day and by night; nothing scrolls sideways at 320 px', async () => {
  const both = () => [login('github', 'sample-user', true), login('aad', 'sample@example.com')];
  const states = [
    ['one', async () => open()],
    ['setup', async () => { mock.state.admin = true; mock.state.providers = ['github']; await open(); await shows(`document.querySelector('[data-setup="aad"]') !== null`, 'Set up'); }],
    ['ask', async () => { mock.state.staleSignIn = true; await open(); await enter('Connect account at Microsoft'); await shows(`document.getElementById('login-again').checkVisibility()`, 'sign in again'); }],
    ['return', async () => {
      mock.state.staleSignIn = true;
      await open();
      await enter('Connect account at Microsoft');
      await signIn('github');
      await says('login-row-result', 'One step left.');
    }],
    ['again', async () => {
      mock.state.logins = both();
      mock.state.staleSignIn = true;
      await open();
      await enter('Remove Microsoft');
      await answer('remove');
      await shows(`document.getElementById('login-again').checkVisibility()`, 'sign in again');
    }],
    ['two', async () => { mock.state.logins = both(); await open(); }],
    ['offer', async () => { mock.state.loginOffer = offer(); await open('?login=offer'); await shows(`document.getElementById('login-offer').checkVisibility()`, 'offer'); }],
    ['remove', async () => {
      mock.state.logins = both();
      await open('?login=added');
      await enter('Remove GitHub');
      await shows(`document.getElementById('remove-login-dialog').open`, 'question');
    }],
  ];
  for (const [name, show] of states) {
    for (const w of [320, 390, 1280]) {
      for (const day of ['light', 'dark']) {
        mock.state.logins = [login('github', 'sample-user', true)];
        mock.state.loginOffer = null;
        Object.assign(mock.state, { staleSignIn: false, admin: false, providers: ['github', 'aad'] });
        await width(w);
        await scheme(day);
        await show();
        assert.equal(await fits(), true, `${name} ${w}`);
        if (!process.env.SHOT || w === 320) continue;
        const { data } = await browser.send('Page.captureScreenshot', { format: 'png', captureBeyondViewport: true }, p.sessionId);
        await writeFile(`${process.env.SHOT}-${name}-${w}-${day}.png`, Buffer.from(data, 'base64'));
      }
    }
  }
  await scheme('light');
});

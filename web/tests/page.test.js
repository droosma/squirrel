import { afterEach, test } from 'node:test';
import assert from 'node:assert/strict';
import { DEFAULT_PROVIDERS, getProviders, loginUrl, renderAuthLink, showAuthProblem } from '../lib/page.js';

// A tiny DOM: enough for page.js to build a banner and a welcome slot.
class El {
  constructor(tag) { this.tag = tag; this.children = []; this.hidden = false; this.attrs = {}; }
  append(...kids) { this.children.push(...kids); }
  prepend(...kids) { this.children.unshift(...kids); }
  setAttribute(name, value) { this.attrs[name] = value; }
  replaceChildren(...kids) { this.children = kids; }
  insertAdjacentHTML() {}
  addEventListener() {}
  before() {}
  remove() {}
  querySelector() { return this.slot ??= new El('div'); }
  set textContent(v) { this.children = [{ text: v }]; }
  set href(v) { this.attrs.href = v; }
  get href() { return this.attrs.href; }
  text() { return this.children.map((c) => c.text ?? c.text?.() ?? (c instanceof El ? c.text() : '')).join(''); }
  all(tag) { return this.children.flatMap((c) => (c instanceof El ? [...(c.tag === tag ? [c] : []), ...c.all(tag)] : [])); }
}
globalThis.document = { createElement: (t) => new El(t), createTextNode: (text) => ({ text }) };
globalThis.location = { pathname: '/index.html', search: '?q=a' };

const realFetch = globalThis.fetch;
afterEach(() => { globalThis.fetch = realFetch; });

const respond = (routes) => async (url) => {
  const r = routes[url];
  if (r === 'throw') throw new Error('offline');
  return r === undefined ? { ok: false, status: 404 } : { ok: true, status: 200, json: async () => r };
};
const ME = (principal) => ({ '/.auth/me': { clientPrincipal: principal } });

test('providers: the host list is used; a missing route, bad body or offline falls back to aad', async () => {
  globalThis.fetch = respond({ '/.auth/providers': { providers: ['github'] } });
  assert.deepEqual(await getProviders(), ['github']);
  globalThis.fetch = respond({});
  assert.deepEqual(await getProviders(), DEFAULT_PROVIDERS);
  globalThis.fetch = respond({ '/.auth/providers': { providers: 'github' } });
  assert.deepEqual(await getProviders(), ['aad']);
  globalThis.fetch = respond({ '/.auth/providers': 'throw' });
  assert.deepEqual(await getProviders(), ['aad']);
});

test('loginUrl asks for a real sign-in with again=1', () => {
  assert.equal(loginUrl('aad', '/settings.html', true), '/.auth/login/aad?again=1&post_login_redirect_uri=%2Fsettings.html');
});

test('loginUrl returns the user to the page they came from', () => {
  assert.equal(loginUrl('github', '/index.html?q=a'), '/.auth/login/github?post_login_redirect_uri=%2Findex.html%3Fq%3Da');
});

test('state signed out: welcome page with one button per provider, banner hidden', async () => {
  globalThis.fetch = respond({ ...ME(null), '/.auth/providers': { providers: ['github', 'aad'] } });
  const banner = new El('p');
  const welcome = new El('section');
  assert.equal(await showAuthProblem(banner, welcome), true);
  assert.equal(welcome.hidden, false);
  assert.equal(banner.hidden, true);
  const links = welcome.querySelector().all('a');
  assert.deepEqual(links.map((a) => a.text()), ['Sign in with GitHub', 'Sign in with Microsoft']);
  assert.match(links[0].href, /^\/\.auth\/login\/github\?post_login_redirect_uri=/);
  assert.match(links[1].href, /^\/\.auth\/login\/aad\?/);
});

test('a sign-in that Microsoft refused says which accounts to choose, and the next sign-in drops the parameter', async () => {
  globalThis.fetch = respond({ ...ME(null), '/.auth/providers': { providers: ['aad'] } });
  try {
    for (const [value, choice] of [['microsoft-personal', 'Only personal accounts'], ['microsoft-all', 'Personal and work accounts']]) {
      globalThis.location.search = `?q=a&signin=${value}`;
      const welcome = new El('section');
      await showAuthProblem(new El('p'), welcome);
      assert.ok(welcome.querySelector().all('p')[0].text().includes(`choose \u201c${choice}\u201d`), value);
      assert.equal(welcome.querySelector().all('a')[0].href, loginUrl('aad', '/index.html?q=a'));
    }
    globalThis.location.search = '?signin=toString';
    const welcome = new El('section');
    await showAuthProblem(new El('p'), welcome);
    assert.equal(welcome.querySelector().all('p').length, 0);
  } finally {
    globalThis.location.search = '?q=a';
  }
});

test('a signed-in user sees at the top of the page that Microsoft refused the sign-in', async () => {
  globalThis.fetch = respond(ME({ userDetails: 'octocat' }));
  const main = new El('main');
  const realQuerySelector = globalThis.document.querySelector;
  const realGetElementById = globalThis.document.getElementById;
  globalThis.document.querySelector = (selector) => (selector === 'main' ? main : null);
  globalThis.document.getElementById = () => null;
  try {
    globalThis.location.search = '?signin=microsoft-all';
    await renderAuthLink(new El('span'));
    assert.equal(main.all('p').length, 1);
    assert.equal(main.all('p')[0].attrs.role, 'alert');
    assert.ok(main.all('p')[0].text().includes('choose \u201cPersonal and work accounts\u201d'));
  } finally {
    globalThis.location.search = '?q=a';
    globalThis.document.querySelector = realQuerySelector;
    globalThis.document.getElementById = realGetElementById;
  }
});

test('the next sign-in keeps the query in a browser without URLSearchParams.size', async () => {
  globalThis.fetch = respond({ ...ME(null), '/.auth/providers': { providers: ['aad'] } });
  const size = Object.getOwnPropertyDescriptor(URLSearchParams.prototype, 'size');
  delete URLSearchParams.prototype.size;
  try {
    const welcome = new El('section');
    await showAuthProblem(new El('p'), welcome);
    assert.equal(welcome.querySelector().all('a')[0].href, loginUrl('aad', '/index.html?q=a'));
  } finally {
    Object.defineProperty(URLSearchParams.prototype, 'size', size);
  }
});

test('state signed out without a welcome page: banner with buttons and the outbox text', async () => {
  globalThis.fetch = respond({ ...ME(null), '/.auth/providers': { providers: ['github'] } });
  const banner = new El('p');
  assert.equal(await showAuthProblem(banner), false);
  assert.equal(banner.hidden, false);
  assert.match(banner.text(), /Your shares stay on this device until then/);
  assert.deepEqual(banner.all('a').map((a) => a.text()), ['Sign in with GitHub']);
});

test('state signed in but not allowed (403): account name, Log out form, no welcome page', async () => {
  // The allowed state never calls showAuthProblem (the API answers 200); the e2e test covers it.
  globalThis.fetch = respond(ME({ userDetails: 'octocat' }));
  const banner = new El('p');
  const welcome = new El('section');
  assert.equal(await showAuthProblem(banner, welcome), false);
  assert.match(banner.text(), /octocat.*no access.*sign in with an allowed account/);
  assert.equal(banner.all('form').length, 1, 'Log out is a form (POST)');
  assert.equal(welcome.hidden, true);
});

import { test } from 'node:test';
import assert from 'node:assert/strict';
import { buildBody, dropsPending, pendingStatus, rejectedStatus, saveStatus, ignoreWhileRunning, CLIENT, draftFromPage, loginUrl, normalizeOrigin, outcome, pickUrl, readPageMeta } from '../lib/capture.js';

test('normalizeOrigin: https origins, bare host names, and http only for localhost', () => {
  assert.equal(normalizeOrigin(' https://squirrel.example.com/some/path '), 'https://squirrel.example.com');
  assert.equal(normalizeOrigin('squirrel.example.com'), 'https://squirrel.example.com');
  assert.equal(normalizeOrigin('https://squirrel.example.com:8443'), 'https://squirrel.example.com:8443');
  assert.equal(normalizeOrigin('http://localhost:5080'), 'http://localhost:5080');
  assert.equal(normalizeOrigin('http://squirrel.example.com'), null);
  assert.equal(normalizeOrigin('ftp://x.example'), null);
  assert.equal(normalizeOrigin(''), null);
  assert.equal(normalizeOrigin(null), null);
});

const providers = (list) => async () => ({ ok: true, json: async () => ({ providers: list }) });
const O = 'https://s.example';

test('loginUrl opens the login of the only provider', async () => {
  assert.equal(await loginUrl(O, providers(['github'])), `${O}/.auth/login/github`);
});

test('loginUrl opens the app root for several providers, none, a bad answer or an error', async () => {
  assert.equal(await loginUrl(O, providers(['github', 'aad'])), `${O}/`);
  assert.equal(await loginUrl(O, providers([])), `${O}/`);
  assert.equal(await loginUrl(O, async () => ({ ok: false })), `${O}/`);
  assert.equal(await loginUrl(O, async () => { throw new Error('offline'); }), `${O}/`);
});

test('pickUrl: canonical only when it is on the same host and not the home page', () => {
  const tab = 'https://www.example.com/post/1?utm_source=x';
  assert.equal(pickUrl(tab, 'https://www.example.com/post/1'), 'https://www.example.com/post/1');
  assert.equal(pickUrl(tab, 'https://other.example/post/1'), tab);
  assert.equal(pickUrl(tab, 'https://www.example.com/'), tab);
  assert.equal(pickUrl(tab, null), tab);
  assert.equal(pickUrl(tab, 'javascript:alert(1)'), tab);
});

// A small stand-in for the DOM that readPageMeta uses.
function withPage({ href, title, metas = {}, canonical = null }, fn) {
  const saved = { document: globalThis.document, location: globalThis.location };
  globalThis.location = { href };
  globalThis.document = {
    title,
    querySelector(selector) {
      if (selector.startsWith('link')) return canonical === null ? null : { getAttribute: () => canonical };
      const key = /"(.+)"/.exec(selector)[1];
      const kind = selector.includes('property=') ? 'property' : 'name';
      const value = metas[`${kind}:${key}`];
      return value === undefined ? null : { getAttribute: () => value };
    },
  };
  try {
    return fn();
  } finally {
    Object.assign(globalThis, saved);
  }
}

test('readPageMeta reads title, Open Graph tags and canonical; relative URLs become absolute', () => {
  const meta = withPage({
    href: 'https://news.example/a/b?x=1',
    title: '  Page title ',
    metas: { 'property:og:title': 'OG title', 'property:og:description': ' About it ', 'property:og:image': '/img.png' },
    canonical: '/a/b',
  }, readPageMeta);
  assert.deepEqual(meta, {
    url: 'https://news.example/a/b?x=1',
    title: 'Page title',
    ogTitle: 'OG title',
    ogDescription: 'About it',
    ogImage: 'https://news.example/img.png',
    canonical: 'https://news.example/a/b',
  });
});

test('readPageMeta falls back to meta name="description"; empty values are null', () => {
  const meta = withPage({ href: 'https://a.example/', title: '', metas: { 'name:description': 'Plain', 'property:og:title': '  ' } }, readPageMeta);
  assert.equal(meta.title, null);
  assert.equal(meta.ogTitle, null);
  assert.equal(meta.ogDescription, 'Plain');
  assert.equal(meta.canonical, null);
});

test('readPageMeta has no free variables, so executeScript can run it in the page', () => {
  const source = readPageMeta.toString();
  assert.doesNotMatch(source, /\b(isHttpUrl|pickUrl|normalizeTags|LOOPBACK)\b/);
});

test('draftFromPage prefers og:title, uses the description as text, and only http(s) images', () => {
  const tab = { url: 'https://a.example/x', title: 'Tab title' };
  const meta = { url: 'https://a.example/x', title: 'Doc', ogTitle: 'OG', ogDescription: 'Desc', ogImage: 'data:image/png;base64,AA', canonical: null };
  assert.deepEqual(draftFromPage(tab, meta), { url: 'https://a.example/x', title: 'OG', text: 'Desc', image: null });
});

test('draftFromPage without page access uses the tab; a browser page has no URL to save', () => {
  assert.deepEqual(draftFromPage({ url: 'https://a.example/x', title: ' T ' }, null), { url: 'https://a.example/x', title: 'T', text: null, image: null });
  assert.equal(draftFromPage({ url: 'edge://newtab/', title: 'New tab' }, null).url, null);
});

test('buildBody: a contract v2 body with extension/1, trimmed note and normalized tags', () => {
  const draft = { url: 'https://a.example/x', title: 'T', text: null, image: 'https://a.example/i.png' };
  const body = buildBody(draft, { note: '  why  ', tags: ['#AI', 'ai', 'Deep Learning'] }, { id: 'id-1', now: new Date(Date.UTC(2026, 10, 29, 9)) });
  assert.deepEqual(body, {
    schemaVersion: 2,
    id: 'id-1',
    url: 'https://a.example/x',
    title: 'T',
    text: null,
    note: 'why',
    capturedAt: '2026-11-29T09:00:00.000Z',
    client: CLIENT,
    tags: ['ai', 'deep-learning'],
  });
  assert.equal(CLIENT, 'extension/1');
  assert.equal(buildBody(draft).note, null);
  assert.match(buildBody(draft).id, /^[0-9a-f-]{36}$/);
});

test('outcome: keep the capture until 200 or 201', () => {
  assert.equal(outcome(201), 'saved');
  assert.equal(outcome(200), 'saved');
  assert.equal(outcome(400), 'rejected');
  assert.equal(outcome(413), 'rejected');
  assert.equal(outcome(415), 'rejected');
  assert.equal(dropsPending(outcome(413)), true);
  assert.equal(outcome(401), 'login');
  assert.equal(outcome(403), 'login');
  assert.equal(outcome(0), 'login');
  assert.equal(outcome(403, 'forbidden-origin'), 'origin');
  assert.equal(outcome(403, 'other'), 'login');
  assert.equal(outcome(401, 'forbidden-origin'), 'login');
  assert.equal(outcome(null), 'retry');
  assert.equal(outcome(503), 'retry');
});

test('ignoreWhileRunning: a call during a running one is ignored, and a later call runs', async () => {
  let release;
  let calls = 0;
  const submit = ignoreWhileRunning(() => { calls++; return new Promise((r) => { release = r; }); });
  const first = submit();
  await submit();
  assert.equal(calls, 1);
  release();
  await first;
  const again = submit();
  assert.equal(calls, 2);
  release();
  await again;
});

test('buildBody keeps the given id across calls', () => {
  const draft = { url: 'https://a.example/' };
  assert.equal(buildBody(draft, {}, { id: 'x' }).id, buildBody(draft, {}, { id: 'x' }).id);
});

test('ignoreWhileRunning: a failing call frees the guard', async () => {
  let calls = 0;
  const submit = ignoreWhileRunning(async () => { calls++; throw new Error('boom'); });
  await assert.rejects(submit());
  await assert.rejects(submit());
  assert.equal(calls, 2);
});

test('dropsPending: only saved and rejected end the retry', () => {
  assert.deepEqual(['saved', 'rejected', 'login', 'origin', 'retry'].map(dropsPending), [true, true, false, false, false]);
});

test('saveStatus: one message per result; the rejected message shows the server text', () => {
  assert.equal(saveStatus('saved', null, O), 'Saved.');
  assert.match(saveStatus('rejected', { message: 'bad url' }, O), /rejected this page: bad url$/);
  assert.match(saveStatus('rejected', null, O), /unknown error$/);
  assert.match(saveStatus('login', null, O), /log in to Squirrel first/);
  assert.match(saveStatus('origin', null, O), new RegExp(`Add ${O} to Auth:ExtensionOrigins`));
  assert.match(saveStatus('retry', null, O), /not reachable/);
});

test('pendingStatus: singular, plural and none', () => {
  assert.equal(pendingStatus(0), '');
  assert.equal(pendingStatus(1), '1 earlier page is waiting to be sent.');
  assert.equal(pendingStatus(2), '2 earlier pages are waiting to be sent.');
});

test('rejectedStatus: shows the count and the server messages', () => {
  assert.equal(rejectedStatus([]), '');
  assert.equal(rejectedStatus(['too big']), 'The server rejected 1 earlier page and the extension dropped it: too big');
  assert.match(rejectedStatus(['a', 'b']), /rejected 2 earlier pages and the extension dropped them: a; b$/);
});

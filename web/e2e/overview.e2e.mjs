// The short rows of the overview (#1158) in headless Chromium against the mock API.
// Run: cd web && npm run e2e. SHOT=<path prefix> also writes the 390 px and 1280 px screenshots, light and dark.
import { after, before, beforeEach, test } from 'node:test';
import assert from 'node:assert/strict';
import { writeFile } from 'node:fs/promises';
import { launch } from './browser.mjs';
import { createMockApi } from './mock-api.mjs';

let mock;
let base;
let browser;
let p;

const minutesAgo = (n) => new Date(Date.now() - n * 60_000).toISOString();
const daysAgo = (n) => { const d = new Date(); d.setDate(d.getDate() - n); d.setHours(12, 0, 0, 0); return d.toISOString(); };
const item = (id, fields = {}) => ({ id, url: `https://example.com/${id}`, title: `Link ${id}`, status: 'summarised', capturedAt: minutesAgo(1), summary: 'First sentence. Second sentence.', tags: ['secret-tag'], ...fields });
const finds = (post, count, kind = 'tool') => {
  const capturedAt = minutesAgo(2);
  return Array.from({ length: count }, (_, i) => item(`${post}-f${i}`, {
    title: `Find ${post} ${i}`, client: 'squirrel/found', thingKind: kind, url: `https://github.com/o/${post}-${i}`, sourceType: 'github',
    foundVia: { id: post, title: `Link ${post}` }, capturedAt,
  }));
};
const SOURCES = [
  ['reel', 'instagram', 'https://instagram.com/reel/a/', 'Reel'], ['article', 'web', 'https://example.com/a', 'Article'], ['video', 'youtube', 'https://youtube.com/watch?v=a', 'Video'],
  ['repo', 'github', 'https://github.com/a/b', 'Repository'], ['paper', 'arxiv', 'https://arxiv.org/abs/1', 'Paper'], ['cast', 'podcast', 'https://example.com/e', 'Podcast'], ['book', 'web', 'https://www.goodreads.com/book/show/1', 'Book'],
];

const row = (id) => `document.querySelector('#server-list li[data-id="${id}"]')`;
const q = (expression) => p.evaluate(expression);
const view = (width, height = 844) => browser.send('Emulation.setDeviceMetricsOverride', { width, height, deviceScaleFactor: 1, mobile: width < 600 }, p.sessionId);
const emulate = (scheme) => browser.send('Emulation.setEmulatedMedia', { features: [{ name: 'prefers-color-scheme', value: scheme }] }, p.sessionId);
const key = async (name, code, text) => {
  for (const type of ['keyDown', 'keyUp']) await browser.send('Input.dispatchKeyEvent', { type, key: name, code: name, windowsVirtualKeyCode: code, text: type === 'keyDown' ? text : undefined }, p.sessionId);
};
const shots = async (name) => {
  if (!process.env.SHOT) return;
  for (const [width, height] of [[390, 844], [1280, 800]]) {
    await view(width, height);
    for (const scheme of ['light', 'dark']) {
      await emulate(scheme);
      await new Promise((r) => setTimeout(r, 400));
      const { data } = await browser.send('Page.captureScreenshot', { format: 'png' }, p.sessionId);
      await writeFile(`${process.env.SHOT}-${name}-${width}-${scheme}.png`, Buffer.from(data, 'base64'));
    }
  }
  await view(390);
  await emulate('light');
};

async function open(count, search = '') {
  await p.goto(`${base}/index.html${search}`);
  await p.waitFor(`document.querySelectorAll('#server-list > li .row-link').length === ${count}`, { what: `${count} rows` });
}

before(async () => {
  mock = createMockApi();
  base = await mock.listen();
  browser = await launch({ extraArgs: process.env.CI ? ['--no-sandbox'] : [] });
  p = await browser.newPage();
});

beforeEach(async () => {
  await p.goto(`${base}/__mock/blank`);
  await q('sessionStorage.clear(); localStorage.clear()');
  mock.state.items.clear();
  mock.state.queue.clear();
  mock.state.live = false;
  mock.state.offline = false;
  await view(390);
  await emulate('light');
});

after(async () => {
  await browser?.close();
  await mock?.close();
});

test('each kind of source has its word and icon; minutes and what is new stand in one line, nothing for what is not', async () => {
  mock.seed(SOURCES.map(([id, sourceType, url], i) => item(id, { sourceType, url, capturedAt: minutesAgo(i + 1) })));
  mock.seed([item('new', { learnings: [], capturedAt: minutesAgo(20) })]);
  mock.state.learnings = [{ id: 'l1', text: 't', done: false, sources: [{ itemId: 'article' }] }];
  mock.seedQueue([{ id: 'article', estimate: { seconds: 190 } }]);
  await open(SOURCES.length + 1);
  for (const [id, , , word] of SOURCES) {
    assert.equal(await q(`${row(id)}.querySelector('.row-line > span').textContent`), word, id);
    assert.equal(await q(`${row(id)}.querySelector('.row-icon svg') !== null && ${row(id)}.querySelector('.row-icon').getAttribute('aria-hidden')`), 'true', id);
  }
  assert.equal(await q(`${row('article')}.querySelector('.row-line').textContent`), 'Article · 3 min · 1 new to learn');
  assert.equal(await q(`${row('new')}.querySelector('.row-line').textContent`), 'Article');
  assert.equal(await q(`document.querySelectorAll('#server-list .row-state').length`), 0);
});

test('a row has no summary, tags, address, status or date at 390 px, is at most 110 px high, and 7 of them fit', async () => {
  mock.seed(Array.from({ length: 9 }, (_, i) => item(`r${i}`, { title: i === 0 ? 'Word' : i === 1 ? 'very long title '.repeat(13).slice(0, 200) : `A link with a normal title of some words ${i}`, capturedAt: minutesAgo(i + 1), note: 'a note' })));
  await open(9);
  const heights = await q(`[...document.querySelectorAll('.row-card')].map((c) => c.getBoundingClientRect().height)`);
  assert.ok(heights.every((h) => h <= 110), `${heights}`);
  assert.equal(await q(`[...document.querySelectorAll('#server-list li')].some((li) => /First sentence|secret-tag|example\\.com|summarised|a note/.test(li.innerText))`), false);
  assert.equal(await q(`document.querySelectorAll('#server-list :is(time, .gem, .chips, .url)').length`), 0);
  await q(`document.querySelector('#server-list').scrollIntoView()`);
  assert.ok(await q(`[...document.querySelectorAll('.row-card')].filter((c) => { const r = c.getBoundingClientRect(); return r.top >= 0 && r.bottom <= innerHeight; }).length`) >= 7);
  assert.equal(await q(`getComputedStyle(document.getElementById('saved-heading')).width`), '1px');
});

test('a row with found via or a state is at most 110 px high at 390 px', async () => {
  const title = 'very long title '.repeat(12);
  mock.seed([item('post', { title })]);
  mock.seed([
    item('plain', { title: `find me ${title}`, client: 'squirrel/found', thingKind: 'tool', foundVia: { id: 'post', title } }),
    item('stuck', { title: `find me too ${title}`, status: 'blocked-auth', client: 'squirrel/found', thingKind: 'tool', foundVia: { id: 'post', title } }),
    item('auth', { title: `find me blocked ${title}`, status: 'blocked-auth' }),
    item('bad', { title: `find me failed ${title}`, status: 'failed' }),
    item('busy', { title: `find me busy ${title}`, status: 'processing' }),
  ]);
  await open(5, '?q=find+me');
  await p.waitFor(`${row('busy')}.querySelector('.row-state img') !== null`, { what: 'the animation' });
  assert.equal(await q(`document.querySelectorAll('.row-found').length`), 2);
  const heights = await q(`[...document.querySelectorAll('.row-card')].map((c) => c.getBoundingClientRect().height)`);
  assert.ok(heights.every((h) => h <= 110), `${heights}`);
  assert.ok(await q(`${row('plain')}.querySelector('.row-found a').getBoundingClientRect().height`) >= 44, 'the tap area');
});

test('Archive on an archived link in All does not unarchive it before the row knows it', async () => {
  mock.seed([item('gone', { archivedAt: '2026-01-02T00:00:00.000Z' })]);
  await open(1, '?archived=all');
  await q(`(() => {
    const real = window.fetch;
    let failed = false;
    window.fetch = (url, options) => {
      if (!failed && String(url) === '/api/captures/gone') { failed = true; return Promise.reject(new TypeError('offline')); }
      return real(url, options);
    };
    ${row('gone')}.querySelector('.row-menu').open = true;
  })()`);
  await p.waitFor(`${row('gone')}.querySelector('.row-tail > .status').textContent !== ''`, { what: 'the failed read' });
  const press = (name) => q(`[...${row('gone')}.querySelectorAll('button')].find((b) => b.textContent === '${name}').click()`);
  await press('Archive');
  await p.waitFor(`[...${row('gone')}.querySelectorAll('button')].some((b) => b.textContent === 'Unarchive')`, { what: 'the true label' });
  await new Promise((r) => setTimeout(r, 500));
  assert.equal(mock.state.items.get('gone').archivedAt, '2026-01-02T00:00:00.000Z');
  await press('Unarchive');
  await p.waitFor(`[...${row('gone')}.querySelectorAll('button')].some((b) => b.textContent === 'Archive')`, { what: 'unarchived' });
  assert.equal(mock.state.items.get('gone').archivedAt, null);
});

test('a row is one link with its name first; the menu stays', async () => {
  mock.seed([item('a')]);
  await open(1);
  assert.equal(await q(`${row('a')}.querySelectorAll('a').length`), 1);
  assert.equal(await q(`${row('a')}.querySelector('.row-link').getAttribute('href')`), '/link.html?id=a');
  const { nodes } = await browser.send('Accessibility.getFullAXTree', {}, p.sessionId);
  assert.ok(nodes.some((n) => n.role?.value === 'link' && n.name?.value.startsWith('Link a')), 'the name comes first');
  assert.equal(await q(`${row('a')}.querySelector('.row-menu summary').getAttribute('aria-label')`), 'Actions for Link a');
  await q(`(() => { const r = ${row('a')}.querySelector('.row-card').getBoundingClientRect(); document.elementFromPoint(r.right - 60, r.bottom - 6).click(); })()`);
  await p.waitFor(`location.pathname === '/link.html'`, { what: 'the whole card opens the page' });
});

test('finds stand in their post; a tap or a key unfolds them and folds them again', async () => {
  mock.seed([item('one', { capturedAt: minutesAgo(1) }), item('five', { capturedAt: minutesAgo(3) }), item('twenty', { capturedAt: minutesAgo(4) })]);
  mock.seed([...finds('one', 1, 'book'), ...finds('five', 5), ...finds('twenty', 20)]);
  await open(3);
  const box = (id) => `${row(id)}.querySelector('.finds-box')`;
  assert.equal(await q(`${box('one')}.textContent`), '1 book Find one 0');
  assert.match(await q(`${box('five')}.textContent`), /^5 tools Find five 0, /);
  assert.match(await q(`${box('twenty')}.textContent`), /^20 tools .*…$/);
  await q(`${box('five')}.focus()`);
  await key('Enter', 13, '\r');
  await p.waitFor(`${row('five')}.querySelectorAll('.finds li').length === 5`, { what: 'unfolded' });
  assert.equal(await q(`${box('five')}.getAttribute('aria-expanded')`), 'true');
  assert.equal(await q(`${row('five')}.querySelector('.find-link').getAttribute('href')`), '/link.html?id=five-f0');
  await shots('unfolded');
  await q(`${box('five')}.focus()`);
  await key('Enter', 13, '\r');
  assert.equal(await q(`${row('five')}.querySelector('.finds').checkVisibility()`), false);
  await q(`${box('twenty')}.click()`);
  await p.waitFor(`${row('twenty')}.querySelectorAll('.finds li').length === 20`, { what: 'all twenty' });
});

test('a search shows a find by itself with where it was found', async () => {
  mock.seed([item('post')]);
  mock.seed(finds('post', 2));
  await open(1);
  assert.equal(await q(`document.querySelectorAll('.found-via').length`), 0);
  await open(1, '?q=Find+post+1');
  assert.equal(await q(`document.querySelector('#server-list .found-via').textContent`), 'found via Link post');
  await shots('search');
});

test('a link that is read says so with a small animation, and is ready by itself', async () => {
  mock.seed([item('live', { status: 'processing', summary: null })]);
  await open(1);
  assert.equal(await q(`${row('live')}.querySelector('.row-state').textContent`), 'Reading it…');
  await p.waitFor(`${row('live')}.querySelector('.row-state picture.squirrel-burying img') !== null`, { what: 'digging', timeout: 10000 });
  Object.assign(mock.state.items.get('live'), { status: 'summarised', steps: [{ step: 'fetch', status: 'done', runId: 'r1' }] });
  await p.waitFor(`${row('live')}.querySelector('.row-state') === null`, { what: 'ready', timeout: 20000 });
});

test('a blocked or failed link says in one warning line what to do', async () => {
  mock.seed([item('auth', { status: 'blocked-auth' }), item('bad', { status: 'failed', capturedAt: minutesAgo(2) })]);
  await open(2);
  assert.equal(await q(`${row('auth')}.querySelector('.row-problem').textContent`), 'Blocked. Open it to see what Squirrel needs.');
  assert.equal(await q(`${row('bad')}.querySelector('.row-problem').textContent`), 'Could not read it. Open it to try again.');
  await shots('blocked');
});

test('the days are headings without dates in the rows', async () => {
  mock.seed([item('today'), item('yesterday', { capturedAt: daysAgo(1) }), item('old', { capturedAt: '2020-03-05T12:00:00.000Z' })]);
  await open(3);
  assert.deepEqual(await q(`[...document.querySelectorAll('.day-head')].map((h) => h.textContent)`), ['Today', 'Yesterday', 'March 2020']);
});

test('archive takes the row and its heading away; unarchive brings it back', async () => {
  mock.seed([item('today'), item('old', { capturedAt: '2020-03-05T12:00:00.000Z' })]);
  await open(2);
  await q(`(() => { ${row('today')}.querySelector('.row-menu').open = true; [...${row('today')}.querySelectorAll('button')].find((b) => b.textContent === 'Archive').click(); })()`);
  await p.waitFor(`document.querySelectorAll('#server-list > li').length === 1`, { what: 'gone', timeout: 8000 });
  assert.deepEqual(await q(`[...document.querySelectorAll('.day-head')].map((h) => h.textContent)`), ['March 2020']);
  await open(1, '?archived=true');
  await q(`(() => { ${row('today')}.querySelector('.row-menu').open = true; [...${row('today')}.querySelectorAll('button')].find((b) => b.textContent === 'Unarchive').click(); })()`);
  await p.waitFor(`document.querySelector('#server-list > li') === null`, { what: 'restored', timeout: 8000 });
  assert.equal(mock.state.items.get('today').archivedAt, null);
});

test('an empty list and offline say so', async () => {
  await p.goto(`${base}/index.html`);
  await p.waitFor(`document.getElementById('server-status').textContent === 'Nothing here yet.'`, { what: 'empty' });
  mock.state.offline = true;
  await p.goto(`${base}/index.html`);
  await p.waitFor(`document.getElementById('server-status').textContent.startsWith('Offline')`, { what: 'offline' });
});

test('the filters hold the number of links and the links with tags to check', async () => {
  mock.seed([item('plain'), item('suggest', { title: 'Has suggestions', steps: [{ step: 'summarise', status: 'done', result: { suggestedTags: [{ tag: 'rust', kind: 'new' }] } }] })]);
  await open(2);
  assert.equal(await q(`document.querySelector('.filter-body #link-count').textContent`), '2 links');
  await q(`document.getElementById('filter-panel').open = true`);
  await p.waitFor(`!document.getElementById('tags-to-check').hidden`, { what: 'tags to check' });
  assert.equal(await q(`document.querySelector('#tags-to-check summary').textContent.replace(/\\s+/g, ' ').trim()`), 'Tags to check 1');
  assert.equal(await q(`document.querySelector('#tags-to-check a').getAttribute('href')`), '/link.html?id=suggest');
});

test('open step details follow a link while it is read', async () => {
  mock.seed([item('live', { status: 'processing', summary: null, steps: [] })]);
  await open(1);
  await q(`(() => { ${row('live')}.querySelector('.row-menu').open = true; [...${row('live')}.querySelectorAll('button')].find((b) => b.textContent === 'Details').click(); })()`);
  await p.waitFor(`${row('live')}.querySelector('.step-details').hidden === false`, { what: 'details' });
  assert.doesNotMatch(await q(`${row('live')}.querySelector('.step-details').textContent`), /fetch/);
  Object.assign(mock.state.items.get('live'), { status: 'summarised', steps: [{ step: 'fetch', status: 'done', runId: 'r1' }] });
  await p.waitFor(`/fetch/.test(${row('live')}.querySelector('.step-details').textContent)`, { what: 'the new step', timeout: 20000 });
});

test('a row from "More" gets its finds when it is read, and a running "More" is not dropped', async () => {
  mock.seed(Array.from({ length: 50 }, (_, i) => item(`n${i}`, { capturedAt: minutesAgo(i + 1) })));
  mock.seed([item('late', { status: 'processing', capturedAt: daysAgo(3) })]);
  await open(50);
  await q(`document.getElementById('more').click()`);
  await p.waitFor(`${row('late')} !== null`, { what: 'the second page' });
  mock.seed(finds('late', 2));
  Object.assign(mock.state.items.get('late'), { status: 'summarised' });
  await p.waitFor(`${row('late')}.querySelector('.finds-box') !== null`, { what: 'the finds', timeout: 20000 });
});

test('a row that is read keeps its animation when the list is merged', async () => {
  mock.seed([item('live', { status: 'processing' })]);
  await open(1);
  await p.waitFor(`${row('live')}.querySelector('.row-state picture.squirrel-burying') !== null`, { what: 'digging', timeout: 10000 });
  await q(`window.merged = 0; new MutationObserver(() => { if (${row('live')}.querySelector('.squirrel-holding')) window.merged++; }).observe(${row('live')}, { childList: true, subtree: true })`);
  const reads = mock.state.requests.length;
  mock.seed([item('other', { capturedAt: minutesAgo(0) })]);
  await q(`navigator.serviceWorker.dispatchEvent(new MessageEvent('message', { data: { type: 'sync-result', synced: 1 } }))`);
  await p.waitFor(`${row('other')} !== null`, { what: 'merged' });
  assert.ok(mock.state.requests.length > reads);
  assert.equal(await q('window.merged'), 0);
});

test('the tags to check are not read in a collapsed pane, and once after that', async () => {
  mock.seed([item('suggest', { steps: [{ step: 'summarise', status: 'done', result: { suggestedTags: [{ tag: 'rust', kind: 'new' }] } }] })]);
  const checks = () => mock.state.requests.filter((r) => r.query.includes("pageSize=100")).length;
  await q(`localStorage.setItem('squirrel.filterPane', 'collapsed')`);
  await view(1280, 800);
  const start = checks();
  await open(1);
  await new Promise((r) => setTimeout(r, 500));
  assert.equal(checks(), start);
  await q(`document.getElementById('filter-pane-toggle').click()`);
  await p.waitFor(`!document.getElementById('tags-to-check').hidden`, { what: 'tags to check' });
  await open(1);
  await p.waitFor(`!document.getElementById('tags-to-check').hidden`, { what: 'kept tags' });
  assert.equal(checks(), start + 1);
});

test('an added tag is said, has the focus and can be undone', async () => {
  const suggestedTags = [{ tag: 'rust', kind: 'new' }, { tag: 'go', kind: 'new' }];
  mock.seed([item('tagged', { steps: [{ step: 'summarise', status: 'done', result: { suggestedTags } }] })]);
  await p.goto(`${base}/link.html?id=tagged`);
  await p.waitFor(`document.querySelector('#link .item-suggestions button') !== null`, { what: 'the page' });
  await q(`document.querySelector('#link .item-suggestions button').click()`);
  await p.waitFor(`/^Added rust/.test(document.querySelector('#link .link-details [role=status]')?.textContent ?? '')`, { what: 'said' });
  assert.equal(await q(`document.activeElement.textContent`), '+ go (new)');
  await q(`document.activeElement.click()`);
  await p.waitFor(`/^Added go/.test(document.querySelector('#link .link-details [role=status]').textContent)`, { what: 'the second' });
  assert.equal(await q(`document.activeElement.textContent`), 'go');
  mock.state.offline = true;
  await q(`document.querySelector('#link .link-details [role=status] button').click()`);
  await p.waitFor(`/^(?!Added).+ · Undo$/.test(document.querySelector('#link .link-details [role=status]').textContent)`, { what: 'not undone' });
  mock.state.offline = false;
  await q(`document.querySelector('#link .link-details [role=status] button').click()`);
  await p.waitFor(`document.querySelector('#link .link-details [role=status]').textContent === 'Removed go.'`, { what: 'undone' });
  assert.deepEqual(mock.state.items.get('tagged').tags, ['secret-tag', 'rust']);
  assert.equal(await q(`document.activeElement.textContent`), '+ go (new)');
});

test('two quick taps on suggested tags keep the topics and lose no tag', async () => {
  const suggestedTags = [{ tag: 'rust', kind: 'new' }, { tag: 'go', kind: 'new' }];
  mock.seed([item('tagged', { steps: [{ step: 'summarise', status: 'done', result: { suggestedTags } }] })]);
  mock.state.learnings = [];
  await p.goto(`${base}/link.html?id=tagged`);
  await p.waitFor(`document.querySelector('#link .item-suggestions button') !== null`, { what: 'the page' });
  await q(`(async () => {
    const box = document.querySelector('#link .link-details');
    box.insertAdjacentHTML('beforeend', '<div class="chips item-topics">A topic</div>');
  })()`);
  await q(`document.querySelectorAll('#link .item-suggestions button').forEach((b) => b.click())`);
  await p.waitFor(`document.querySelectorAll('#link .item-tags a').length === 2`, { what: 'the first tag' });
  assert.equal(await q(`document.querySelector('#link .item-topics').textContent`), 'A topic');
  await q(`document.querySelector('#link .item-suggestions button').click()`);
  await p.waitFor(`document.querySelectorAll('#link .item-tags a').length === 3`, { what: 'the second tag' });
  assert.deepEqual(mock.state.items.get('tagged').tags, ['secret-tag', 'rust', 'go']);
  assert.equal(await q(`document.querySelector('#link .item-topics').textContent`), 'A topic');
});

// Holds the fetches that match, in the page, until window.release() is called.
const holdFetch = (condition) => q(`(() => {
  const real = window.fetch;
  const gate = new Promise((resolve) => { window.release = resolve; });
  window.held = 0;
  window.fetch = async (url, init = {}) => {
    if (${condition}) { window.held++; await gate; }
    return real(url, init);
  };
})()`);

async function addedRust() {
  const suggestedTags = [{ tag: 'rust', kind: 'new' }, { tag: 'go', kind: 'new' }];
  mock.seed([item('tagged', { steps: [{ step: 'summarise', status: 'done', result: { suggestedTags } }] })]);
  await p.goto(`${base}/link.html?id=tagged`);
  await p.waitFor(`document.querySelector('#link .item-suggestions button') !== null`, { what: 'the page' });
  await q(`document.querySelector('#link .item-suggestions button').click()`);
  await p.waitFor(`/^Added rust/.test(document.querySelector('#link .link-details [role=status]')?.textContent ?? '')`, { what: 'said' });
}

const said = `document.querySelector('#link .link-details [role=status]')`;

for (const [name, breakApi, message] of [
  ['offline', () => q(`window.fetch = async () => { throw new TypeError('offline'); }`), /offline/i],
  ['a server error', () => q(`window.fetch = async () => new Response('{}', { status: 500 })`), /500/],
]) {
  test(`a second suggested tag that fails with ${name} says so and drops the old Undo`, async () => {
    await addedRust();
    await breakApi();
    await q(`document.querySelector('#link .item-suggestions button').click()`);
    await p.waitFor(`document.querySelector('#link .item-suggestions button').disabled === false && ${said}.textContent !== ''`, { what: 'the message' });
    assert.match(await q(`${said}.textContent`), message);
    assert.equal(await q(`${said}.querySelector('button')`), null);
  });
}

test('a tap on another suggested tag during an undo sends nothing', async () => {
  await addedRust();
  await holdFetch(`init.method === 'PATCH'`);
  await q(`${said}.querySelector('button').click()`);
  await q(`document.querySelector('#link .item-suggestions button[aria-label$="tag go"]').click()`);
  assert.equal(await q('window.held'), 1);
  await q('window.release()');
  await p.waitFor(`${said}.textContent === 'Removed rust.'`, { what: 'undone' });
  assert.deepEqual(mock.state.items.get('tagged').tags, ['secret-tag']);
});

async function arrive(id) {
  for (let i = 0; i < 50 && !(await q(`${row(id)} !== null`)); i++) {
    mock.push({ type: 'created', id });
    await new Promise((r) => setTimeout(r, 100));
  }
  await p.waitFor(`${row(id)} !== null`, { what: `the row of ${id}` });
}

test('a link that arrives while More is loading does not drop the More page', async () => {
  mock.seed(Array.from({ length: 51 }, (_, i) => item(`n${i}`, { capturedAt: minutesAgo(i + 1) })));
  mock.state.live = true;
  await open(50);
  await holdFetch(`String(url).includes('continuationToken')`);
  await q(`document.getElementById('more').click()`);
  mock.seed([item('new', { capturedAt: minutesAgo(0) })]);
  await arrive('new');
  await q('window.release()');
  await p.waitFor(`${row('n50')} !== null`, { what: 'the second page' });
  assert.equal(await q(`${row('new')} !== null`), true);
});

test('a created link with an older time takes its place between the rows of a later page', async () => {
  mock.seed(Array.from({ length: 60 }, (_, i) => item(`n${i}`, { capturedAt: minutesAgo((i + 1) * 10) })));
  mock.state.live = true;
  await open(50);
  await q(`document.getElementById('more').click()`);
  await p.waitFor(`${row('n59')} !== null`, { what: 'the second page' });
  mock.seed([item('old', { capturedAt: minutesAgo(555) })]);
  await arrive('old');
  assert.equal(await q(`${row('old')}.previousElementSibling.dataset.id`), 'n54');
});

test('a tag added in the list forgets the kept tags to check', async () => {
  mock.seed([item('suggest', { steps: [{ step: 'summarise', status: 'done', result: { suggestedTags: [{ tag: 'rust', kind: 'new' }] } }] })]);
  await p.goto(`${base}/index.html?item=suggest`);
  await p.waitFor(`document.querySelector('#server-list .item-suggestions button') !== null`, { what: 'the card' });
  await q(`sessionStorage.setItem('squirrel.tagsToCheck', JSON.stringify({ links: [], at: Date.now() }))`);
  await q(`document.querySelector('#server-list .item-suggestions button').click()`);
  await p.waitFor(`document.querySelector('#server-list .undo-toast') !== null`, { what: 'added' });
  assert.equal(await q(`sessionStorage.getItem('squirrel.tagsToCheck')`), null);
});

test('each thing that left the row is on the page of the link', async () => {
  mock.seed([item('full', { title: 'Everything', note: 'my note', status: 'failed', links: [{ url: 'https://github.com/a/sure', title: 'Sure repo', status: 'confirmed' }, { url: 'https://example.org/maybe', title: 'Maybe page', status: 'guess' }], problem: { step: 'fetch', message: 'the page answered 403' }, archivedAt: '2026-01-02T00:00:00.000Z', foundVia: { id: 'other', title: 'The post' }, steps: [{ step: 'summarise', status: 'done', result: { suggestedTags: [{ tag: 'rust', kind: 'new' }] } }] }), item('other', { title: 'The post' })]);
  await p.goto(`${base}/link.html?id=full`);
  await p.waitFor(`document.querySelector('#link .link-details') !== null`, { what: 'the page' });
  const text = await q(`document.querySelector('#link').innerText`);
  for (const part of ['First sentence. Second sentence.', 'example.com/full', 'failed', 'secret-tag', '+ rust (new)', 'my note', 'archived', 'fetch: the page answered 403', 'The post', 'Link: Sure repo', 'Possible link (a guess): Maybe page']) assert.ok(text.includes(part), part);
  assert.equal(await q(`document.querySelector('#link time') !== null`), true);
  await q(`document.querySelector('#link .item-suggestions button').click()`);
  await p.waitFor(`[...document.querySelectorAll('#link .item-tags a')].some((a) => a.textContent === 'rust')`, { what: 'tag added' });
  assert.deepEqual(mock.state.items.get('full').tags, ['secret-tag', 'rust']);
  await q(`[...document.querySelectorAll('#link .link-problem button')].find((b) => b.textContent === 'Retry').click()`);
  await p.waitFor(`document.querySelector('#link .link-problem [role=status]').textContent.startsWith('Queued')`, { what: 'retried' });
});

test('from 900 px the tags to check show in the open filter pane', async () => {
  mock.seed([item('suggest', { steps: [{ step: 'summarise', status: 'done', result: { suggestedTags: [{ tag: 'rust', kind: 'new' }] } }] })]);
  await view(1280, 800);
  await open(1);
  await p.waitFor(`!document.getElementById('tags-to-check').hidden`, { what: 'tags to check' });
});

test('from 900 px one column of at most 820 px next to the filters, with the first sentence of the summary', async () => {
  mock.seed([item('a'), item('b', { capturedAt: minutesAgo(2) })]);
  await view(1280, 800);
  await open(2);
  assert.equal(await q(`${row('a')}.querySelector('.row-summary').textContent`), 'First sentence.');
  assert.equal(await q(`${row('a')}.querySelector('.row-summary').checkVisibility()`), true);
  assert.equal(await q(`/Second sentence/.test(${row('a')}.textContent)`), false);
  assert.ok(await q(`${row('a')}.getBoundingClientRect().width`) <= 820);
  await view(900, 800);
  assert.equal(await q(`getComputedStyle(document.getElementById('filter-panel')).position`), 'fixed');
  await view(899, 800);
  assert.equal(await q(`${row('a')}.querySelector('.row-summary').checkVisibility()`), false);
});

test('320 px and a large font do not scroll sideways', async () => {
  mock.seed([item('long', { title: 'x'.repeat(200) })]);
  mock.seed(finds('long', 3));
  await view(320, 700);
  await open(1);
  await q(`document.documentElement.style.fontSize = '24px'`);
  assert.equal(await q(`document.documentElement.scrollWidth <= window.innerWidth`), true);
});

test('proof shots of the rows (SHOT only)', async (t) => {
  if (!process.env.SHOT) return t.skip('SHOT not set');
  mock.seed(PROOF);
  mock.seedQueue([{ id: 'p-article', estimate: { seconds: 360 } }]);
  mock.state.learnings = ['a', 'b', 'c'].map((id) => ({ id, text: id, done: false, sources: [{ itemId: 'p-article' }] }));
  await open(PROOF.filter((i) => i.client !== 'squirrel/found').length);
  await shots('rows');
});

const PROOF = [
  item('p-reel', { title: 'Five tools for agents that you want to try', sourceType: 'instagram', url: 'https://instagram.com/reel/abc/', tags: ['ai', 'tools'] }),
  item('p-article', { title: 'How to do distributed locking', capturedAt: minutesAgo(30), tags: ['distributed'] }),
  item('p-video', { title: 'A talk about small events', sourceType: 'youtube', url: 'https://youtube.com/watch?v=1', capturedAt: daysAgo(1), status: 'processing' }),
  item('p-repo', { title: 'rust-lang/rust', sourceType: 'github', url: 'https://github.com/rust-lang/rust', capturedAt: daysAgo(1) }),
  item('p-paper', { title: 'Attention Is All You Need', sourceType: 'arxiv', url: 'https://arxiv.org/abs/1706.03762', capturedAt: daysAgo(10), status: 'blocked-auth' }),
  item('p-book', { title: 'Designing Data-Intensive Applications', url: 'https://www.goodreads.com/book/show/1', capturedAt: daysAgo(40) }),
  ...finds('p-reel', 5),
];

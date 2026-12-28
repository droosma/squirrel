// The page of one learning (learning.html, capture contract v23) in headless Chromium against the mock API, with the sample
// learnings of the design sketch. Run: cd web && npm run e2e. SHOT=<path prefix> also writes the page at 390 and 1280 px,
// by day and by night: with a question, and after a split.
import { after, before, beforeEach, test } from 'node:test';
import assert from 'node:assert/strict';
import { writeFile } from 'node:fs/promises';
import { launch } from './browser.mjs';
import { createMockApi } from './mock-api.mjs';

let mock;
let base;
let browser;
let p;

const LINKS = {
  blog: { url: 'https://claude.dev/best-practices', sourceType: 'web', creator: null },
  reel: { url: 'https://www.instagram.com/reel/reel1', sourceType: 'instagram', creator: 'Aiden Johnston', about: 'blog' },
  guard: { url: 'https://www.instagram.com/reel/guard1', sourceType: 'instagram', creator: 'Sample creator' },
  fresh: { url: 'https://www.instagram.com/reel/fresh1', sourceType: 'instagram', creator: 'Another sample creator' },
  dorm: { url: 'https://www.instagram.com/reel/dorm1', sourceType: 'instagram', creator: 'Aiden Johnston' },
};

const source = ([itemId, text], i, why = 'Why.') => ({
  itemId, title: itemId, url: LINKS[itemId].url, sourceType: LINKS[itemId].sourceType, creator: LINKS[itemId].creator,
  text, why, quote: null, original: i === 0, about: LINKS[itemId].about ?? null,
});

const learning = (id, text, why, by, more = {}) => ({ id, text, why, how: null, done: false, createdAt: '2026-12-22T10:00:00.000Z', asks: [], sources: by.map((b, i) => source(b, i, why)), ...more });

const asking = (l) => ({ id: l[0], text: l[1], why: l[2], differs: l[3] ?? null });
const UNDO = ['undo', 'Block what you cannot undo', 'Ask yourself if you could take a wrong action back.'];
const BOX = ['box', 'Run commands in a sandbox', 'A deny rule sees only the text of a command.'];
const UNDO_DIFFERS = 'One is about any rule that must hold, the other about actions that you cannot take back.';
const BLOG_SAYS = 'Rules that must never be broken should be deny rules, hooks or CI checks, not CLAUDE.md lines.';
const REEL_SAYS = 'You turn those rules into hard gates in the code.';

const sample = () => [
  learning('rules', 'Turn hard rules into deny rules, hooks or CI checks', '“Never” in a text is still up to the model. A gate is not.',
    [['blog', BLOG_SAYS], ['reel', REEL_SAYS]], { asks: [asking([...UNDO, UNDO_DIFFERS]), asking(BOX)] }),
  learning(...UNDO, [['guard', 'If you can’t undo it, the agent can’t do it.']]),
  learning(...BOX, [['fresh', 'Put it in a box first, then let it play.']]),
  learning('own', 'Run the tests on computers you already have', 'His GitHub bill of $20 a month went to zero.', [['dorm', 'That is how we got our $20 month GitHub bill down to zero.']]),
  learning('five', 'Let Claude pass tests that were there first', 'Then the checks decide if it is done.',
    ['blog', 'reel', 'guard', 'fresh', 'dorm'].map((l) => [l, `What ${l} says.`]), { how: 'Write the acceptance tests first, review them, and let Claude change only the code until each one of them passes in CI, also the slow ones.' }),
];

const view = (width, height = 844) => browser.send('Emulation.setDeviceMetricsOverride', { width, height, deviceScaleFactor: 1, mobile: width < 700 }, p.sessionId);
const emulate = (scheme) => browser.send('Emulation.setEmulatedMedia', { features: [{ name: 'prefers-color-scheme', value: scheme }, { name: 'prefers-reduced-motion', value: 'reduce' }] }, p.sessionId);
const block = (urls) => browser.send('Network.setBlockedURLs', { urls }, p.sessionId);
const text = (selector) => p.evaluate(`document.querySelector(${JSON.stringify(selector)})?.textContent ?? null`);
const texts = (selector) => p.evaluate(`[...document.querySelectorAll(${JSON.stringify(selector)})].map((n) => n.textContent)`);
const click = (selector) => p.evaluate(`document.querySelector(${JSON.stringify(selector)}).click()`);
const stored = (id) => mock.state.learnings.find((l) => l.id === id);
const changes = () => mock.state.requests.filter((r) => r.method !== 'GET' && r.path.startsWith('/api/learnings')).map((r) => `${r.method} ${r.path}`);
const focused = () => p.evaluate(`(() => { const a = document.activeElement; return a.id || a.className || a.tagName; })()`);
const noted = (words) => p.waitFor(`document.querySelector('#note-text').textContent === ${JSON.stringify(words)}`, { what: words });
const settled = (expression, what) => p.waitFor(expression, { what });
const press = async (name, code, extra = {}) => {
  await browser.send('Input.dispatchKeyEvent', { type: 'keyDown', key: name, code: name, windowsVirtualKeyCode: code, ...extra }, p.sessionId);
  await browser.send('Input.dispatchKeyEvent', { type: 'keyUp', key: name, code: name, windowsVirtualKeyCode: code }, p.sessionId);
};

/** The next "same" keeps the other learning: the request goes to the mock the other way round. */
const keepTheOther = () => p.evaluate(`(() => { const send = window.fetch; window.fetch = (url, init) => {
  const asked = url.endsWith('/answer') && JSON.parse(init.body);
  if (!asked?.same) return send(url, init);
  window.fetch = send;
  return send('/api/learnings/' + asked.otherId + '/answer', { ...init, body: JSON.stringify({ otherId: url.split('/')[3], same: true }) });
}; })()`);

async function open(id) {
  await p.goto(`${base}/learning.html${id === null ? '' : `?id=${id}`}`);
  await p.waitFor(`document.querySelector('#learning h1') !== null || !['', 'Loading...'].includes(document.querySelector('#learning-status').textContent)`, { what: `the page of ${id}` });
}

before(async () => {
  mock = createMockApi();
  base = await mock.listen();
  browser = await launch({ extraArgs: process.env.CI ? ['--no-sandbox'] : [] });
  p = await browser.newPage();
  await browser.send('Page.enable', {}, p.sessionId);
  await browser.send('Network.enable', {}, p.sessionId);
});

beforeEach(async () => {
  await block([]);
  await p.goto(`${base}/__mock/blank`);
  Object.assign(mock.state, { offline: false, auth: true, requests: [], learningFailures: 0 });
  mock.state.learnings = sample();
  await view(390);
  await emulate('light');
});

after(async () => {
  await browser?.close();
  await mock?.close();
});

test('each link has its own sentence, the original first, and one question at a time', async () => {
  await open('rules');
  assert.equal(await text('#learning h1'), 'Turn hard rules into deny rules, hooks or CI checks');
  assert.deepEqual(await texts('#learning h2'), ['2 of your links say it', 'Is this the same?']);
  assert.equal(await text('#learning > .quiet-text'), 'One real source: the reel talks about the article.');
  assert.deepEqual(await texts('.says .role'), ['The original', 'About the original']);
  assert.deepEqual(await texts('.says .sentence'), [BLOG_SAYS, REEL_SAYS]);
  assert.deepEqual(await texts('.says .byline'), ['article · claude.dev', 'reel · Aiden Johnston']);
  assert.deepEqual(await p.evaluate(`[...document.querySelectorAll('.says a')].map((a) => a.getAttribute('href'))`), ['/link.html?id=blog', '/link.html?id=reel']);
  assert.equal(await p.evaluate(`document.querySelectorAll('.says .not-same').length`), 1);
  assert.equal(await p.evaluate(`document.querySelector('.says li:first-child button')`), null);
  assert.deepEqual(await texts('.maybe b'), [UNDO[1]]);
  assert.equal(await p.evaluate(`document.activeElement === document.querySelector('#learning h1')`), true);
});

test('one link has no "Not the same" and no line about sources; five links have their lines and a folded "how"', async () => {
  await open('own');
  assert.deepEqual(await texts('#learning h2'), ['One link says it']);
  assert.equal(await p.evaluate(`document.querySelector('.not-same, .maybe, #learning details, #learning > .quiet-text')`), null);
  await open('five');
  assert.deepEqual(await texts('#learning h2'), ['5 of your links say it']);
  assert.equal(await text('#learning > .quiet-text'), '4 real sources: one reel only repeats the article.');
  assert.equal((await texts('.says li')).length, 5);
  assert.equal((await texts('.not-same')).length, 4);
  assert.equal(await p.evaluate(`document.querySelector('#learning details').open`), false);
  await click('#learning summary');
  await click('.not-same[data-item="guard"]');
  await noted('Taken out. Squirrel remembers that these two are different.');
  await settled(`document.querySelectorAll('.says li').length === 4`, 'the split');
  assert.equal(await p.evaluate(`document.querySelector('#learning details').open`), true);
});

test('tick and untick with the keyboard: the state is said and the focus stays', async () => {
  await open('rules');
  await press('Tab', 9);
  assert.equal(await text('#learning .tick'), 'I do this now');
  assert.equal(await p.evaluate(`document.activeElement.getAttribute('aria-pressed')`), 'false');
  for (const [words, pressed, label] of [['Ticked off.', 'true', '✓ I do this now'], ['Not ticked off anymore.', 'false', 'I do this now']]) {
    await press('Enter', 13, { text: '\r' });
    await noted(words);
    assert.equal(await p.evaluate(`document.activeElement.getAttribute('aria-pressed')`), pressed);
    assert.equal(await text('#learning .tick'), label);
    assert.equal(stored('rules').done, pressed === 'true');
  }
  assert.equal(await text('#learning .tick [aria-hidden]'), null);
});

test('Not the same takes a link out, and Undo brings it back with the tick', async () => {
  stored('rules').done = true;
  await open('rules');
  await click('.not-same');
  await noted('Taken out. Squirrel remembers that these two are different.');
  await settled(`document.querySelectorAll('.says li').length === 1`, 'the split');
  assert.equal(await focused(), 'undo');
  assert.equal(mock.state.learnings.length, 6);
  await click('#undo');
  await noted('Put back.');
  await settled(`document.querySelectorAll('.says li').length === 2`, 'the join');
  assert.deepEqual(await texts('.says .sentence'), [BLOG_SAYS, REEL_SAYS]);
  assert.equal(await p.evaluate(`document.querySelector('#undo').hidden`), true);
  await settled(`document.activeElement.dataset.item === 'reel'`, 'the focus on the link that came back');
  assert.equal(await text('#learning h1'), BLOG_SAYS, 'a join keeps the words of the link that stayed');
  assert.deepEqual(await texts('.maybe b'), [UNDO[1]]);
  assert.equal(await p.evaluate(`document.querySelector('.tick').getAttribute('aria-pressed')`), 'true');
  assert.equal(mock.state.learnings.length, 5);
});

test('an Undo that cannot set the tick again says so', async () => {
  stored('rules').done = true;
  await open('rules');
  await click('.not-same');
  await noted('Taken out. Squirrel remembers that these two are different.');
  await p.evaluate(`(() => { const send = window.fetch; window.fetch = (url, init) => (init?.method === 'PATCH' ? Promise.reject(new TypeError('offline')) : send(url, init)); })()`);
  await click('#undo');
  await noted('Put back, but not ticked off again.');
  assert.equal((await texts('.says li')).length, 2);
});

test('Different asks the next question; Same goes to the learning that is left', async () => {
  await open('rules');
  await click('.maybe .different');
  await noted('Kept apart. Squirrel will not ask this again.');
  await settled(`document.querySelector('.maybe b').textContent === ${JSON.stringify(BOX[1])}`, 'the next question');
  assert.equal(await focused(), 'secondary same');
  await click('.maybe .same');
  await noted('The two are one learning now.');
  await settled(`document.querySelectorAll('.says li').length === 3`, 'the join');
  assert.equal(await p.evaluate(`location.search`), '?id=rules');
  assert.equal(await p.evaluate(`document.querySelector('.maybe')`), null);
  assert.equal(await p.evaluate(`document.activeElement.textContent`), '3 of your links say it');
  assert.equal(stored('box'), undefined);
  assert.ok(stored('undo'));
  assert.deepEqual(changes(), ['POST /api/learnings/rules/answer', 'POST /api/learnings/rules/answer']);
});

test('after Same the page is that of the learning that is left, also when it is the other one', async () => {
  await open('rules');
  await keepTheOther();
  await click('.maybe .same');
  await noted('The two are one learning now.');
  assert.equal(await p.evaluate(`location.search`), '?id=undo');
  assert.equal(await text('#learning h1'), UNDO[1]);
  await click('.tick');
  await noted('Ticked off.');
  assert.deepEqual(changes(), ['POST /api/learnings/undo/answer', 'PATCH /api/learnings/undo']);
});

test('after Undo the page is that of the learning that is left, and it gets the tick', async () => {
  stored('rules').done = true;
  await open('rules');
  await click('.not-same');
  await noted('Taken out. Squirrel remembers that these two are different.');
  const made = mock.state.learnings.at(-1).id;
  await keepTheOther();
  await click('#undo');
  await noted('Put back.');
  assert.equal(await p.evaluate(`location.search`), `?id=${made}`);
  assert.equal(await text('#learning h1'), REEL_SAYS);
  assert.equal(stored(made).done, true);
  assert.equal(changes().at(-1), `PATCH /api/learnings/${made}`);
});

test('a second tap while the first one runs does nothing', async () => {
  await open('rules');
  await p.evaluate(`(() => { const t = document.querySelector('.tick'); t.click(); t.click(); document.querySelector('.not-same').click(); document.querySelector('.maybe .same').click(); })()`);
  await noted('Ticked off.');
  assert.deepEqual(changes(), ['PATCH /api/learnings/rules']);
  await p.evaluate(`(() => { const out = document.querySelector('.not-same'); out.click(); out.click(); })()`);
  await noted('Taken out. Squirrel remembers that these two are different.');
  assert.deepEqual(changes(), ['PATCH /api/learnings/rules', 'POST /api/learnings/rules/split']);
});

test('a change that fails says so, and the page stays', async () => {
  await open('rules');
  mock.state.learningFailures = 1;
  await click('.tick');
  await noted('Could not save that (HTTP 500).');
  await block(['*/api/learnings/*']);
  await click('.not-same');
  await noted('Offline. Nothing changed.');
  assert.equal((await texts('.says li')).length, 2);
  await block([]);
  await click('.not-same');
  await noted('Taken out. Squirrel remembers that these two are different.');
  await block(['*/answer']);
  await click('#undo');
  await noted('Offline. Nothing changed.');
  assert.equal(await p.evaluate(`document.querySelector('#undo').hidden`), false);
  await block([]);
  await click('#undo');
  await noted('Put back.');
  mock.state.auth = false;
  await click('.tick');
  await settled(`document.querySelector('#banner').checkVisibility()`, 'the sign-in banner');
});

test('a learning that changed elsewhere is read again; a gone one has a link to the list', async () => {
  await open('rules');
  stored('rules').sources.pop();
  stored('rules').sources.push(source(['guard', 'Another sentence.'], 1));
  await click('.not-same');
  await noted('This changed in the meantime.');
  await settled(`document.querySelectorAll('.says .sentence')[1].textContent === 'Another sentence.'`, 'the new links');
  stored('rules').sources.pop();
  await click('.not-same');
  await settled(`document.querySelectorAll('.says li').length === 1`, 'the one link');
  mock.state.learnings = [];
  await click('.tick');
  await settled(`document.querySelector('#learning').childElementCount === 0`, 'the gone learning');
  assert.equal(await text('#learning-status'), 'This learning does not exist anymore.');
  assert.equal(await p.evaluate(`document.querySelector('#to-list a').checkVisibility()`), true);
  assert.equal(await p.evaluate(`document.querySelector('#to-list a').getAttribute('href')`), '/index.html');
});

test('an unknown learning, no id, a server error, offline and signed out each say what happened', async () => {
  const status = () => text('#learning-status');
  for (const id of ['nope', null]) {
    await open(id);
    assert.equal(await status(), 'This learning does not exist anymore.');
    assert.equal(await p.evaluate(`document.querySelector('#to-list').checkVisibility()`), true);
  }
  mock.state.learningFailures = 1;
  await open('rules');
  assert.equal(await status(), 'Could not load the learning (HTTP 500).');
  mock.state.offline = true;
  await open('rules');
  assert.equal(await status(), 'Offline. The learning cannot be loaded.');
  Object.assign(mock.state, { offline: false, auth: false });
  await p.goto(`${base}/learning.html?id=rules`);
  await settled(`document.querySelector('#banner').checkVisibility()`, 'the sign-in banner');
});

test('no text of a model or page becomes HTML', async () => {
  const bad = '<img src=x onerror="window.pwned=1"><b>bold</b>';
  mock.state.learnings = [learning('x', bad, bad, [['blog', bad], ['reel', bad]], { how: bad, asks: [{ id: 'y', text: bad, why: bad, differs: bad }] })];
  Object.assign(mock.state.learnings[0].sources[0], { creator: bad, url: 'javascript:window.pwned=1' });
  await open('x');
  assert.equal(await text('#learning h1'), bad);
  assert.equal(await text('.maybe b'), bad);
  assert.equal(await text('.maybe p:nth-of-type(2)'), `Squirrel is not sure. ${bad}`);
  assert.equal(await p.evaluate(`document.querySelector('#learning img, #learning b b, #learning a[href^="javascript:"]')`), null);
  assert.equal(await p.evaluate(`window.pwned === undefined`), true);
});

test('by day and by night, at 390 and 1280 px, the page stays inside the window', async () => {
  const shoot = async (name, width, scheme) => {
    assert.equal(await p.evaluate(`document.documentElement.scrollWidth <= innerWidth`), true, `${name} ${width} ${scheme}`);
    if (!process.env.SHOT) return;
    await p.evaluate(`document.activeElement.blur()`);
    await view(width, await p.evaluate(`document.documentElement.scrollHeight`));
    const { data } = await browser.send('Page.captureScreenshot', {}, p.sessionId);
    await writeFile(`${process.env.SHOT}-${name}-${width}-${scheme}.png`, Buffer.from(data, 'base64'));
    await view(width);
  };
  for (const scheme of ['light', 'dark']) {
    await emulate(scheme);
    for (const width of [360, 390, 1280]) {
      mock.state.learnings = sample();
      await view(width);
      await open('rules');
      await shoot('question', width, scheme);
      await click('.not-same');
      await noted('Taken out. Squirrel remembers that these two are different.');
      await settled(`document.querySelectorAll('.says li').length === 1`, 'the split');
      await shoot('split', width, scheme);
    }
  }
});

// The page of one link (link.html, capture contract v23) in headless Chromium against the mock API, with the sample links of
// the design sketch. Run: cd web && npm run e2e. SHOT=<path prefix> also writes the pages at 390 and 1280 px, by day and by night.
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
  blog: { title: 'Rethinking Claude Code best practices', url: 'https://claude.dev/best-practices', sourceType: 'web', capturedAt: '2026-12-16T10:00:00.000Z', summary: 'Best practices moved from the prompt to your setup, because models now run for hours without you.' },
  reel: { title: 'Why bloated prompts and memory files hurt newer models', url: 'https://www.instagram.com/reel/reel1', sourceType: 'instagram', capturedAt: '2026-12-19T10:00:00.000Z', creatorName: 'Aiden Johnston', summary: 'Long prompts and memory files do more harm than good with newer models. Important rules belong in hard gates in the code.' },
  dorm: { title: 'Seven computers in a dorm room, shared by his agents', url: 'https://www.instagram.com/reel/dorm1', sourceType: 'instagram', capturedAt: '2026-12-06T10:00:00.000Z', creatorName: 'Aiden Johnston', summary: 'He and his roommate lend their idle computers to agents.' },
  guard: { title: 'Three guardrails before you let an agent loose', url: 'https://www.instagram.com/reel/guard1', sourceType: 'instagram', capturedAt: '2026-12-22T10:00:00.000Z', summary: 'A checklist: block what you cannot undo, run it in a box, and make the tests the judge.' },
  fresh: { title: 'Four habits that save me hours with Claude Code', url: 'https://www.instagram.com/reel/fresh1', sourceType: 'instagram', creatorName: 'Another creator', summary: 'Short memory file, rules as hooks, tests first, and a folder of its own for each agent.' },
};

// The learnings of the sketch, in its order, each with its links in the order in which they joined.
const LEARNINGS = [
  ['short', 'Keep CLAUDE.md to what Claude cannot see in the code', 'Shouted rules make newer models apply them too widely.', ['blog', 'reel', 'fresh']],
  ['rules', 'Turn hard rules into deny rules, hooks or CI checks', '“Never” in a text is still up to the model. A gate is not.', ['blog', 'reel', 'fresh']],
  ['auto', 'Let auto mode approve commands', 'In a test it caught 89% of the dangerous commands.', ['blog', 'reel']],
  ['undo', 'Block what you cannot undo', 'Ask yourself if you could take a wrong action back.', ['blog', 'guard']],
  ['box', 'Run commands in a sandbox', 'A deny rule sees only the text of a command.', ['blog', 'guard']],
  ['tests', 'Let Claude pass tests that were there first', 'Then the checks decide if it is done.', ['blog', 'guard', 'fresh']],
  ['review', 'Let a fresh Claude review every change', 'The one that wrote the code should not approve its own work.', ['blog']],
  ['lead', 'Let one main session start the others', 'Starting sessions is the last step that you still do by hand.', ['blog']],
  ['own', 'Run the tests on computers you already have', 'His GitHub bill of $20 a month went to zero.', ['dorm']],
  ['tree', 'Give each agent a folder of its own', 'Two agents in one folder overwrite each other’s work.', ['fresh']],
];

const source = (itemId, text, index) => ({
  itemId, title: LINKS[itemId].title, url: LINKS[itemId].url, sourceType: LINKS[itemId].sourceType, creator: LINKS[itemId].creatorName ?? null,
  text, why: '', quote: null, original: index === 0, about: itemId === 'reel' ? 'blog' : null,
});

const sample = () => LEARNINGS.map(([id, text, why, links]) => ({
  id, text, why, how: null, done: false, createdAt: '2026-12-22T10:00:00.000Z', asks: [], sources: links.map((l, i) => source(l, text, i)),
}));

const related = (id, relation, confirmedFacts = null) => ({ id, title: LINKS[id].title, url: LINKS[id].url, sourceType: LINKS[id].sourceType, relation, creator: LINKS[id].creatorName ?? null, capturedAt: LINKS[id].capturedAt, confirmedFacts });
const day = (id) => p.evaluate(`new Date(${JSON.stringify(LINKS[id].capturedAt)}).toLocaleDateString(undefined, { day: 'numeric', month: 'short' })`);

const view = (width, height = 844) => browser.send('Emulation.setDeviceMetricsOverride', { width, height, deviceScaleFactor: 1, mobile: width < 700 }, p.sessionId);
const emulate = (scheme) => browser.send('Emulation.setEmulatedMedia', { features: [{ name: 'prefers-color-scheme', value: scheme }, { name: 'prefers-reduced-motion', value: 'reduce' }] }, p.sessionId);
const text = (selector) => p.evaluate(`document.querySelector(${JSON.stringify(selector)})?.textContent ?? null`);
const texts = (selector) => p.evaluate(`[...document.querySelectorAll(${JSON.stringify(selector)})].map((n) => n.textContent)`);
const headings = () => texts('#link h2');
const noSideways = () => p.evaluate(`document.documentElement.scrollWidth <= innerWidth`);
const key = async (name, code) => {
  for (const type of ['keyDown', 'keyUp']) await browser.send('Input.dispatchKeyEvent', { type, key: name, code: name, windowsVirtualKeyCode: code }, p.sessionId);
};
const learning = (id, title, sources) => ({ id, text: title, why: 'Why.', how: null, done: false, createdAt: '2026-12-22T10:00:00.000Z', asks: [], sources });
const only = (id) => [{ itemId: id, original: true, about: null }];

async function open(id) {
  await p.goto(`${base}/link.html${id === null ? '' : `?id=${id}`}`);
  await p.waitFor(`document.querySelector('#link h1') !== null || !['', 'Loading...'].includes(document.querySelector('#link-status').textContent)`, { what: `the page of ${id}` });
}

/** Waits for the sources of the learnings, which come after the page itself. */
const shared = () => p.waitFor(`[...document.querySelectorAll('#link h2')].some((h) => h.textContent === 'Says the same')`, { what: 'Says the same' });

before(async () => {
  mock = createMockApi();
  base = await mock.listen();
  browser = await launch({ extraArgs: process.env.CI ? ['--no-sandbox'] : [] });
  p = await browser.newPage();
  await browser.send('Page.enable', {}, p.sessionId);
  await browser.send('Network.enable', {}, p.sessionId);
});

beforeEach(async () => {
  await browser.send('Network.setBlockedURLs', { urls: [] }, p.sessionId);
  await p.goto(`${base}/__mock/blank`);
  await p.evaluate(`localStorage.clear()`);
  Object.assign(mock.state, { offline: false, auth: true, requests: [], itemFailures: 0, itemTopicsServed: true });
  mock.state.items.clear();
  mock.state.topics = [];
  mock.seed(Object.entries(LINKS).map(([id, link]) => ({ id, ...link, status: 'summarised', tags: [], capturedAt: link.capturedAt ?? new Date().toISOString() })));
  mock.state.items.get('reel').related = [related('blog', 'mentions', 3)];
  mock.state.items.get('blog').related = [related('reel', 'mentioned-by')];
  mock.state.learnings = sample();
  await view(390);
  await emulate('light');
});

after(async () => {
  await browser?.close();
  await mock?.close();
});

test('the article: title, status, summary, learnings with their links, and the links beside it', async () => {
  await open('blog');
  await shared();
  assert.equal(await text('#link h1'), LINKS.blog.title);
  assert.deepEqual(await texts('#link .meta .gem-word'), ['summarised']);
  assert.equal(await text('#link .summary'), LINKS.blog.summary);
  assert.deepEqual(await headings(), ['8 things to learn from it', 'Found through', 'Says the same']);
  assert.deepEqual(await texts('.learn-row b'), LEARNINGS.slice(0, 8).map(([, title]) => title));
  assert.deepEqual(await texts('.learn-row .count'), ['3', '3', '2', '2', '2', '3', '1', '1']);
  assert.deepEqual(await texts('.learn-row .new'), [], 'on a first link nothing is marked as new');
  assert.equal(await p.evaluate(`document.querySelector('#link .score')`), null);
  assert.equal(await text('#link > .quiet-text'), '6 of them you also heard somewhere else.');
  assert.deepEqual(await texts('.link-part b'), [LINKS.reel.title, LINKS.fresh.title, LINKS.guard.title]);
  assert.deepEqual(await texts('.link-part .reason'), ['This reel talks about it', '3 of the same learnings', '3 of the same learnings']);
  assert.equal((await texts('.link-part small'))[0], `reel · Aiden Johnston · ${await day('reel')}`);
  assert.equal(await p.evaluate(`document.querySelector('#link a.key').href`), LINKS.blog.url);
});

test('a row has the number of links as text for a screen reader', async () => {
  await open('blog');
  const acorns = await p.evaluate(`[...document.querySelectorAll('.acorns')].map((a) => [...a.children].filter((c) => !c.hasAttribute('aria-hidden')).map((c) => c.textContent).join(''))`);
  assert.deepEqual(acorns.slice(0, 3), ['3 links', '3 links', '2 links']);
  assert.equal(acorns.at(-1), '1 link');
});

test('the reel is about the article, which is not a second voice, and has more from its creator', async () => {
  await open('reel');
  await shared();
  assert.equal(await text('#link .eyebrow'), 'This reel is about an article');
  assert.equal(await p.evaluate(`document.querySelector('#link .eyebrow + ul a').getAttribute('href')`), '/link.html?id=blog');
  assert.equal(await text('#link .eyebrow + ul small'), 'claude.dev · found by Squirrel, confirmed on 3 facts');
  assert.deepEqual(await headings(), ['3 things to learn from it', 'Says the same', 'More from Aiden Johnston']);
  assert.equal(await text('.link-part:last-child small'), `reel · Aiden Johnston · ${await day('dorm')}`);
  assert.deepEqual(await texts('.link-part:nth-of-type(1) b, .link-part b'), [LINKS.fresh.title, LINKS.dorm.title]);
  assert.deepEqual(await texts('.link-part .reason'), ['2 of the same learnings']);
});

test('a new reel says what was known, with the new learning on top; an article without a creator has no "More from"', async () => {
  await open('fresh');
  await shared();
  assert.equal(await text('#link .score .big'), 'You already knew 3 of these 4');
  assert.equal(await text('#link .score .quiet-text'), 'Green is new. The other 3 were already in your links.');
  assert.equal((await texts('.pips i')).length, 4);
  assert.equal(await text('.learn li:first-child b'), 'Give each agent a folder of its own');
  assert.deepEqual(await texts('.learn li:first-child .new'), ['New']);
  assert.equal((await texts('.learn .new')).length, 1);
  assert.equal(await p.evaluate(`document.querySelector('#link > .quiet-text')`), null);
  assert.equal((await headings()).some((h) => h.startsWith('More from')), false);
});

test('the score shows on the first opening or within a day of the save', async () => {
  mock.state.items.get('fresh').capturedAt = '2026-01-01T10:00:00.000Z';
  await open('fresh');
  assert.equal(await text('#link .score .big'), 'You already knew 3 of these 4');
  await open('fresh');
  assert.equal(await p.evaluate(`document.querySelector('#link .score')`), null);
  mock.state.items.get('fresh').capturedAt = new Date().toISOString();
  await open('fresh');
  assert.equal(await text('#link .score .big'), 'You already knew 3 of these 4');
});

test('12 learnings, one ticked, and no sideways scrolling at 360 px', async () => {
  mock.seed([{ id: 'long', url: `https://example.com/${'a-very-long-path-without-a-break'.repeat(6)}`, status: 'summarised', creatorName: 'Longname'.repeat(20) }]);
  mock.state.learnings = Array.from({ length: 12 }, (_, i) => ({ ...learning(`n${i}`, `${'Unbroken'.repeat(8)} ${i + 1}`, only('long')), done: i === 0 }));
  await view(360);
  await open('long');
  assert.equal((await texts('.learn li')).length, 12);
  assert.deepEqual(await headings(), ['12 things to learn from it']);
  assert.equal(await text('.learn li.done .n'), '✓You do this.');
  assert.equal(await noSideways(), true);
});

test('while the step has not run, and with nothing to learn', async () => {
  mock.seed([{ id: 'unread', url: 'https://example.com/unread', status: 'processing' }, { id: 'none', url: 'https://example.com/none', status: 'summarised', learnings: [] }]);
  await open('unread');
  assert.deepEqual(await texts('#link > .status'), ['Squirrel is still reading.']);
  assert.equal(await p.evaluate(`document.querySelector('.learn')`), null);
  await open('none');
  assert.deepEqual(await texts('#link > .status'), ['Nothing to learn from this one.']);
});

test('a link that Squirrel could not read does not say that it is still reading', async () => {
  mock.seed([{ id: 'broken', url: 'https://example.com/broken', status: 'failed' }]);
  await open('broken');
  assert.deepEqual(await texts('#link > .status'), ['Squirrel could not read this link.']);
});

test('an unknown link, offline, a server error, signed out and no id each say what happened', async () => {
  const status = () => text('#link-status');
  await open('nope');
  assert.equal(await status(), 'This item does not exist anymore.');
  await open(null);
  assert.equal(await status(), 'This item does not exist anymore.');
  mock.state.itemFailures = 1;
  await open('blog');
  assert.match(await status(), /^Could not load the item \(HTTP 5\d\d\)\.$/);
  mock.state.offline = true;
  await open('blog');
  assert.equal(await status(), 'Offline. The item cannot be loaded.');
  Object.assign(mock.state, { offline: false, auth: false });
  await p.goto(`${base}/link.html?id=blog`);
  await p.waitFor(`document.querySelector('#banner').checkVisibility()`, { what: 'the sign-in banner' });
  assert.equal(await p.evaluate(`document.querySelector('#link').childElementCount`), 0);
});

test('a learning that cannot be read leaves the rest of the page', async () => {
  await browser.send('Network.setBlockedURLs', { urls: ['*/api/learnings/short'] }, p.sessionId);
  await open('reel');
  await shared();
  assert.deepEqual(await texts('.link-part .reason'), ['Also says: Turn hard rules into deny rules, hooks or CI checks']);
  mock.state.learnings.find((l) => l.id === 'auto').sources = only('reel');
  await browser.send('Network.setBlockedURLs', { urls: ['*/api/learnings/*'] }, p.sessionId);
  await open('reel');
  assert.deepEqual(await headings(), ['3 things to learn from it', 'More from Aiden Johnston']);
});

const FACTS = {
  kind: 'facts',
  label: 'Facts and numbers',
  entries: [
    { text: 'Auto mode caught 89% of the dangerous commands.', detail: 'Measured in a test of the maker.', quote: 'it caught 89% of the dangerous commands' },
    { text: 'The guide was rewritten on 16 December 2026.', detail: null, quote: null },
    { text: 'A memory file of more than 200 lines is read less well.', detail: 'The page gives it as a rule of thumb.', quote: null },
  ],
};

test('each kind with entries shows under its label, after the learnings, in the order of the answer', async () => {
  // The page knows no kind by name: the second one exists only here.
  mock.state.items.get('blog').extracts = [FACTS, { kind: 'warnings', label: 'Warnings', entries: [{ text: 'Do not run it as root.', detail: null, quote: null }] }, { kind: 'empty', label: 'Empty', entries: [] }];
  await open('blog');
  await shared();
  assert.deepEqual(await headings(), ['8 things to learn from it', 'Facts and numbers', 'Warnings', 'Found through', 'Says the same']);
  assert.deepEqual(await texts('.extract .fact'), [...FACTS.entries.map((f) => f.text), 'Do not run it as root.']);
  assert.deepEqual(await texts('.extract li:first-child .quiet-text'), ['Measured in a test of the maker.', 'it caught 89% of the dangerous commands']);
  assert.equal(await p.evaluate(`document.querySelectorAll('.extract blockquote').length`), 1);
  for (const scheme of ['light', 'dark']) {
    await emulate(scheme);
    for (const width of [390, 1280]) {
      await view(width);
      await p.evaluate(`localStorage.clear()`);
      await open('blog');
      await shared();
      assert.equal(await noSideways(), true, `${width} ${scheme}`);
      if (process.env.SHOT) {
        await p.evaluate(`document.activeElement.blur()`);
        await view(width, await p.evaluate(`document.documentElement.scrollHeight`));
        const { data } = await browser.send('Page.captureScreenshot', {}, p.sessionId);
        await writeFile(`${process.env.SHOT}-facts-${width}-${scheme}.png`, Buffer.from(data, 'base64'));
        await view(width);
      }
    }
  }
});

test('no text of a model or page becomes HTML', async () => {
  const bad = '<img src=x onerror="window.pwned=1"><b>bold</b>';
  mock.seed([{ id: 'html', url: 'javascript:window.pwned=1', title: bad, summary: bad, creatorName: bad, status: 'summarised' }, { id: 'twin', url: 'javascript:window.pwned=1', title: bad, creatorName: bad, status: 'summarised' }]);
  mock.state.items.get('html').related = [{ ...related('blog', 'mentions'), title: bad }];
  mock.state.learnings = [{ ...learning('x', bad, [{ itemId: 'html', original: true, about: null }, { itemId: 'twin', title: bad, url: 'javascript:window.pwned=1', sourceType: bad, creator: bad, about: null }]), why: bad }];
  mock.state.items.get('html').extracts = [{ kind: 'facts', label: bad, entries: [{ text: bad, detail: bad, quote: bad }] }];
  await open('html');
  await shared();
  assert.deepEqual(await texts('.extract p, .extract blockquote'), [bad, bad, bad]);
  assert.equal(await text('#link h1'), bad);
  assert.equal(await text('.learn-row b'), bad);
  assert.equal(await text('.learn-row .why'), bad);
  assert.equal(await text('#link .summary'), bad);
  assert.equal(await p.evaluate(`document.querySelector('#link img, #link b b, #link a[href^="javascript:"]')`), null);
  assert.equal(await p.evaluate(`window.pwned === undefined`), true);
});

test('the keyboard reaches each learning with a visible focus, after the heading has it', async () => {
  await open('reel');
  await shared();
  assert.equal(await p.evaluate(`document.activeElement === document.querySelector('#link h1')`), true);
  const reached = [];
  for (let i = 0; i < 8; i++) {
    await key('Tab', 9);
    const at = await p.evaluate(`(() => { const a = document.activeElement; return a.matches('.learn-row') ? [a.getAttribute('href'), getComputedStyle(a).outlineStyle] : null; })()`);
    if (at) reached.push(at);
  }
  assert.deepEqual(reached, ['short', 'rules', 'auto'].map((id) => [`/learning.html?id=${id}`, 'solid']));
});

test('a row says what is new and opens the page of its link; Back returns to the same list', async () => {
  mock.seed([{ id: 'unread', url: 'https://example.com/unread', status: 'processing' }, { id: 'none', url: 'https://example.com/none', status: 'summarised', learnings: [] }]);
  await p.goto(`${base}/index.html?sourceType=instagram&sourceType=web`);
  await p.waitFor(`document.querySelectorAll('#server-list .row-link').length === 7`, { what: 'the rows' });
  const line = (id) => text(`#server-list li[data-id="${id}"] .row-line`);
  assert.match(await line('fresh'), / · 1 new to learn$/);
  assert.match(await line('blog'), / · 8 new to learn$/);
  assert.equal(await line('none'), 'Article');
  assert.equal(await line('unread'), 'Article');
  await p.evaluate(`document.querySelector('#server-list li[data-id="fresh"] .row-link').click()`);
  await p.waitFor(`location.search === '?id=fresh' && document.querySelector('#link h1') !== null`, { what: 'the page of the link' });
  await p.evaluate(`document.querySelector('#back').click()`);
  await p.waitFor(`location.pathname === '/index.html' && location.search === '?sourceType=instagram&sourceType=web'`, { what: 'the list' });
});

test('More opens the menu of the item', async () => {
  await open('blog');
  await p.evaluate(`document.querySelector('#link a.key.quiet').click()`);
  await p.waitFor(`document.querySelector('#server-list .row-menu')?.open === true`, { what: 'the menu' });
  assert.equal(await p.evaluate(`document.activeElement.matches('.row-menu summary')`), true);
});

test('by day and by night, at 390 and 1280 px, the pages stay inside the window', async () => {
  for (const scheme of ['light', 'dark']) {
    await emulate(scheme);
    for (const width of [390, 1280]) {
      await view(width);
      for (const id of ['blog', 'reel', 'fresh']) {
        await p.evaluate(`localStorage.clear()`);
        await open(id);
        await shared();
        assert.equal(await noSideways(), true, `${id} ${width} ${scheme}`);
        if (process.env.SHOT) {
          await p.evaluate(`document.activeElement.blur()`);
          const height = await p.evaluate(`document.documentElement.scrollHeight`);
          await view(width, height);
          const { data } = await browser.send('Page.captureScreenshot', {}, p.sessionId);
          await writeFile(`${process.env.SHOT}-${id}-${width}-${scheme}.png`, Buffer.from(data, 'base64'));
          await view(width);
        }
      }
    }
  }
});

const sentence = 'Best practices moved from the prompt to your setup, because models now run for hours without you. ';
const LONG = sentence.repeat(8).trim();
const folding = () => p.evaluate(`(() => {
  const s = document.querySelector('#link .summary');
  const b = document.querySelector('#link .read-more');
  return { lines: Math.round(s.getBoundingClientRect().height / parseFloat(getComputedStyle(s).lineHeight)), button: b && b.textContent, expanded: b && b.getAttribute('aria-expanded'), height: b && b.getBoundingClientRect().height };
})()`);
const whole = async () => {
  const { lines, button } = await folding();
  assert.equal(button, null);
  assert.equal(await p.evaluate(`document.querySelector('#link .summary').matches('.folded')`), false);
  return lines;
};
const settled = (button) => p.waitFor(`(document.querySelector('#link .read-more')?.textContent ?? null) === ${JSON.stringify(button)}`, { what: `the button ${button}` });
const press = () => p.evaluate(`document.querySelector('#link .read-more').click()`);
const summarise = (id, summary) => { mock.state.items.get(id).summary = summary; };

test('a long summary is folded to 4 lines, opens and closes, and the learnings are on the first screen', async () => {
  for (const id of ['blog', 'reel', 'fresh']) {
    summarise(id, LONG);
    await open(id);
    await settled('Read more');
    const folded = await folding();
    assert.deepEqual([folded.lines, folded.expanded], [4, 'false'], id);
    assert.ok(folded.height >= 44, `${folded.height}`);
    const bottom = await p.evaluate(`document.querySelector('#link h2').getBoundingClientRect().bottom`);
    assert.ok(bottom <= 844, `${id}: the heading of the learnings ends at ${bottom}`);
  }
  assert.equal(await text('#link .summary'), LONG);
  await press();
  const opened = await folding();
  assert.ok(opened.lines > 5, `${opened.lines}`);
  assert.deepEqual([opened.button, opened.expanded], ['Read less', 'true']);
  await press();
  assert.equal((await folding()).lines, 4);
  await open('fresh');
  assert.equal((await folding()).expanded, 'false', 'the choice is not kept');
});

test('a short summary and one of 5 lines have no button; 6 lines have one', async () => {
  const numbered = (count) => Array.from({ length: count }, (_, i) => `Line ${i + 1}.`).join('\n');
  for (const count of [3, 5]) {
    summarise('blog', numbered(count));
    await open('blog');
    assert.equal(await whole(), count);
  }
  summarise('blog', numbered(6));
  await open('blog');
  assert.equal((await folding()).lines, 4);
});

test('without learnings, and while Squirrel still reads, a long summary is whole', async () => {
  mock.seed([{ id: 'unread', url: 'https://example.com/unread', status: 'processing', summary: LONG }, { id: 'none', url: 'https://example.com/none', status: 'summarised', summary: LONG, learnings: [] }]);
  for (const id of ['unread', 'none']) {
    await open(id);
    assert.ok(await whole() > 5, id);
  }
});

test('a turn of the phone measures again, and the loaded fonts too', async () => {
  summarise('blog', sentence.repeat(3).trim());
  await open('blog');
  await settled('Read more');
  await view(1280);
  await settled(null);
  await whole();
  await view(390);
  await settled('Read more');
  await press();
  await view(1280);
  await settled(null);
  await view(390);
  await settled('Read less');
});

test('the summary is measured again when the fonts are loaded', async () => {
  summarise('blog', 'Models now run for hours without you.');
  const { identifier } = await browser.send('Page.addScriptToEvaluateOnNewDocument', { source: `Object.defineProperty(document.fonts, 'ready', { get: () => new Promise((resolve) => { window.fontsLoaded = resolve; }) });` }, p.sessionId);
  try {
    await open('blog');
    await whole();
    await p.evaluate(`(() => { document.querySelector('#link .summary').style.fontSize = '6rem'; window.fontsLoaded(); })()`);
    await settled('Read more');
  } finally {
    await browser.send('Page.removeScriptToEvaluateOnNewDocument', { identifier }, p.sessionId);
  }
});

test('the keyboard opens and closes a long summary, and 360 px has no sideways scrolling', async () => {
  summarise('blog', `${LONG} ${'Unbroken'.repeat(30)}`);
  await view(360);
  await open('blog');
  await p.evaluate(`document.querySelector('#link .read-more').focus()`);
  for (const [name, code, char, expanded] of [['Enter', 13, '\r', 'true'], [' ', 32, ' ', 'false']]) {
    await browser.send('Input.dispatchKeyEvent', { type: 'keyDown', key: name, windowsVirtualKeyCode: code, text: char }, p.sessionId);
    await browser.send('Input.dispatchKeyEvent', { type: 'keyUp', key: name, windowsVirtualKeyCode: code }, p.sessionId);
    assert.equal((await folding()).expanded, expanded);
    assert.equal(await p.evaluate(`document.activeElement.matches('.read-more')`), true);
    assert.equal(await noSideways(), true);
  }
});

const apiRequests = () => mock.state.requests.filter((r) => r.path.startsWith('/api/')).map((r) => `${r.method} ${r.path}`);
const topicsOfTheBlog = () => [
  { id: 't1', name: 'Agent setup', itemIds: ['blog', 'reel'] },
  { id: 't2', name: 'Home lab', itemIds: ['dorm'] },
  { id: 't3', name: 'Sandboxes & <safety>', itemIds: ['blog'] },
];

test('the chips come from the item: the page asks for no topic', async () => {
  mock.state.topics = topicsOfTheBlog();
  await open('blog');
  await shared();
  assert.deepEqual(await texts('.link-details .item-topics a'), ['Agent setup', 'Sandboxes & <safety>']);
  assert.deepEqual(await p.evaluate(`[...document.querySelectorAll('.item-topics a')].map((a) => a.getAttribute('href'))`), ['/topics.html?id=t1', '/topics.html?id=t3']);
  assert.equal(await p.evaluate(`document.querySelector('.item-topics').getAttribute('aria-label')`), 'Topics');
  const requests = apiRequests();
  assert.deepEqual(requests.filter((r) => r.includes('/api/topics')), []);
  // The item, one read for each learning that more links say, and the two of the account menu.
  const several = LEARNINGS.filter(([, , , links]) => links.includes('blog') && links.length > 1).map(([id]) => `GET /api/learnings/${id}`);
  assert.deepEqual([...requests].sort(), ['GET /api/captures/blog', 'GET /api/logins', 'GET /api/tokens', ...several].sort());
  assert.equal(await noSideways(), true);
  if (process.env.SHOT) {
    await p.evaluate(`document.querySelector('.item-topics').scrollIntoView({ block: 'center' })`);
    const { data } = await browser.send('Page.captureScreenshot', {}, p.sessionId);
    await writeFile(`${process.env.SHOT}-chips-390.png`, Buffer.from(data, 'base64'));
    console.log(requests.join('\n'));
  }
});

test('an older server sends no topics: no chips, and no request in their place', async () => {
  mock.state.topics = topicsOfTheBlog();
  mock.state.itemTopicsServed = false;
  await open('blog');
  await shared();
  assert.equal(await p.evaluate(`document.querySelector('.item-topics')`), null);
  assert.deepEqual(apiRequests().filter((r) => r.includes('/api/topics')), []);
});

test('the page of one item in the list shows the chips of the item and asks for no topic in full', async () => {
  mock.state.topics = topicsOfTheBlog();
  await p.goto(`${base}/index.html?item=blog`);
  await p.waitFor(`document.querySelectorAll('#server-list .item-topics a').length === 2`, { what: 'the chips' });
  assert.deepEqual(await texts('#server-list .item-topics a'), ['Agent setup', 'Sandboxes & <safety>']);
  assert.deepEqual(apiRequests().filter((r) => r.startsWith('GET /api/topics/')), []);
});

// Before the scripts of the page: records the signal of each read, and holds the reads of one learning for ever.
const watchReads = `(() => {
  const real = window.fetch;
  window.signals = {};
  window.fetch = (url, init = {}) => {
    const path = String(url);
    if (!/^\\/api\\/(captures|learnings)\\//.test(path)) return real(url, init);
    window.signals[path] = init.signal;
    if (path !== '/api/learnings/short' || sessionStorage.getItem('answer')) return real(url, init);
    return new Promise((resolve, reject) => init.signal?.addEventListener('abort', () => reject(init.signal.reason)));
  };
})()`;

test('the reads end when the user leaves, and a page that comes back with a cut read loads again', async () => {
  const { identifier } = await browser.send('Page.addScriptToEvaluateOnNewDocument', { source: watchReads }, p.sessionId);
  try {
    await p.evaluate(`sessionStorage.clear()`);
    await open('blog');
    await p.waitFor(`'/api/learnings/short' in window.signals`, { what: 'the held read' });
    const aborted = `Object.entries(window.signals).map(([path, s]) => [path, s?.aborted])`;
    assert.ok((await p.evaluate(aborted)).every(([, ended]) => ended === false));
    await p.evaluate(`dispatchEvent(new PageTransitionEvent('pagehide', { persisted: true }))`);
    assert.ok((await p.evaluate(aborted)).every(([, ended]) => ended === true));

    await p.evaluate(`sessionStorage.setItem('answer', '1'); window.old = true; dispatchEvent(new PageTransitionEvent('pageshow', { persisted: true }))`);
    await p.waitFor(`window.old === undefined`, { what: 'the reload' });
    await shared();
    await p.evaluate(`window.old = true; dispatchEvent(new PageTransitionEvent('pagehide', { persisted: true })); dispatchEvent(new PageTransitionEvent('pageshow', { persisted: true }))`);
    await new Promise((resolve) => setTimeout(resolve, 500));
    assert.equal(await p.evaluate(`window.old`), true, 'a page that had all its answers stays as it is');
  } finally {
    await browser.send('Page.removeScriptToEvaluateOnNewDocument', { identifier }, p.sessionId);
    await p.evaluate(`sessionStorage.clear()`);
  }
});

// The chat of a research topic (topics.html?id=<topic>&view=chat) in headless Chromium against the mock API.
// Run: cd web && npm run e2e. SHOT=<path prefix> also writes the chat at 390 and 1280 px, by day and by night.
import { after, before, beforeEach, test } from 'node:test';
import assert from 'node:assert/strict';
import { writeFile } from 'node:fs/promises';
import { launch } from './browser.mjs';
import { createMockApi } from './mock-api.mjs';

let mock;
let base;
let browser;
let p;

const SOURCES = [
  ['l1', 'Small models on a laptop'], ['l2', 'I built a quiet AI server for my cupboard'], ['l3', 'ollama/ollama'],
  ['l4', 'Why memory speed decides everything'], ['l5', 'Local or hosted: a year of both'],
].map(([id, title]) => ({ id, title, url: `https://example.com/${id}`, sourceType: 'web', capturedAt: '2026-12-20T10:00:00.000Z', summary: `About ${title}.` }));

const sample = () => ({
  id: 'res1', topicId: 'r1', name: 'AI at home', question: 'Can I run a useful AI model at home?', status: 'ready', stopped: false,
  answer: 'Yes, for small daily jobs [1].', citations: ['l1'],
  findings: [{ id: 'f1', text: 'A small model runs on an ordinary laptop [1]', citations: ['l1'], kind: 'one-source', origin: 'model' }],
  questions: ['What does it cost in electricity per month?', 'Which model writes good Dutch?', 'How loud is it?', 'A fourth question?']
    .map((text, i) => ({ id: `q${i}`, text, origin: 'model' })),
  sources: SOURCES, updatedAt: '2026-12-24T10:00:00.000Z', error: null,
});

// The three sample questions of the design sketch.
const BUY = 'What should I buy first?';
const CHEAP = 'Is it cheaper than a subscription?';
const EMAIL = 'Can it read my email?';
const ANSWERS = {
  [BUY]: { answer: 'Nothing yet. Start on the laptop you have: a small model runs with 16 GB of memory [1]. If that turns out too slow, look for fast memory before a fast processor [2].', citations: ['l1', 'l4'], answered: true },
  [CHEAP]: { answer: 'Your sources disagree. The builder counts only electricity and says yes [1]. The podcast counts the hardware too and says no, unless you use it all day [2].', citations: ['l2', 'l5'], answered: true },
  [EMAIL]: { answer: 'None of your five sources says anything about email.', citations: [], answered: false },
};

const view = (width, height = 844) => browser.send('Emulation.setDeviceMetricsOverride', { width, height, deviceScaleFactor: 1, mobile: width < 700 }, p.sessionId);
const emulate = (scheme, motion = 'reduce') => browser.send('Emulation.setEmulatedMedia', { features: [{ name: 'prefers-color-scheme', value: scheme }, { name: 'prefers-reduced-motion', value: motion }] }, p.sessionId);
const text = (selector) => p.evaluate(`document.querySelector(${JSON.stringify(selector)})?.textContent ?? null`);
const texts = (selector) => p.evaluate(`[...document.querySelectorAll(${JSON.stringify(selector)})].map((n) => n.textContent)`);
const click = (selector) => p.evaluate(`document.querySelector(${JSON.stringify(selector)}).click()`);
const press = (label) => p.evaluate(`[...document.querySelectorAll('#research-chat button')].find((b) => b.textContent === ${JSON.stringify(label)}).click()`);
const until = (expression, what) => p.waitFor(expression, { what });
const sent = (path) => mock.state.requests.filter((r) => r.method === 'POST' && r.path === path);
const value = () => p.evaluate(`document.querySelector('.chat-form textarea').value`);
const type = (words) => p.evaluate(`document.querySelector('.chat-form textarea').value = ${JSON.stringify(words)}`);
const key = async (modifiers = 0) => {
  for (const kind of ['keyDown', 'keyUp']) await browser.send('Input.dispatchKeyEvent', { type: kind, key: 'Enter', code: 'Enter', windowsVirtualKeyCode: 13, modifiers, text: kind === 'keyDown' ? '\r' : '' }, p.sessionId);
};

const turnCount = (n) => until(`document.querySelectorAll('.turn').length === ${n}`, `${n} turns`);

function answer(question, patch = ANSWERS[question]) {
  const message = mock.state.messages.findLast((m) => m.question === question);
  Object.assign(message, { status: 'answered', ...patch });
  mock.push({ type: 'research-message', researchId: 'res1', id: message.id, status: message.status });
}

const answered = (question, i) => ({ researchId: 'res1', id: `old${i}`, question, status: 'answered', keptFindingId: null, createdAt: '2026-12-24T10:00:00.000Z', error: null, ...ANSWERS[question] });

async function liveClients() {
  for (let i = 0; i < 100 && mock.liveClients() === 0; i++) await new Promise((r) => setTimeout(r, 50));
  assert.ok(mock.liveClients() > 0, 'the live socket');
}

async function open({ live = false } = {}) {
  mock.state.live = live;
  await p.goto(`${base}/topics.html?id=r1&view=chat`);
  await until(`document.querySelector('.turns[data-loaded]') !== null`, 'the conversation');
  if (live) await liveClients();
}

async function ask(question) {
  await type(question);
  await click('.chat-form button');
  await until(`[...document.querySelectorAll('.turn .me')].at(-1)?.textContent === ${JSON.stringify(question)}`, question);
}

before(async () => {
  mock = createMockApi();
  base = await mock.listen();
  browser = await launch({ extraArgs: process.env.CI ? ['--no-sandbox'] : [] });
  p = await browser.newPage();
  await browser.send('Page.enable', {}, p.sessionId);
});

beforeEach(async () => {
  await p.goto(`${base}/__mock/blank`);
  Object.assign(mock.state, { live: false, offline: false, auth: true, requests: [], messages: [], messageFailures: 0, messageReadFailures: 0, keepFailures: 0, keepDelay: 0, openListFailures: 0, researchFailures: 0 });
  mock.state.items.clear();
  mock.seed(SOURCES.map((s) => ({ id: s.id, url: s.url, title: s.title, status: 'summarised', tags: [], capturedAt: s.capturedAt, summary: s.summary })));
  mock.state.topics = [{ id: 'r1', name: 'AI at home', state: 'active', itemIds: SOURCES.map((s) => s.id), entities: {} }];
  mock.state.research = [sample()];
  await view(390);
  await emulate('light');
});

after(async () => {
  await browser?.close();
  await mock?.close();
});

test('the chat starts with up to three open questions, and one of them asks itself', async () => {
  await open();
  assert.equal(await text('#research-chat h1'), 'Chat with this topic');
  assert.equal(await text('.chat-note'), 'Answers come only from the 5 sources of this topic.');
  assert.deepEqual(await texts('.starters button'), ['What does it cost in electricity per month?', 'Which model writes good Dutch?', 'How loud is it?']);
  assert.equal(await p.evaluate(`document.getElementById('research').hidden && document.getElementById('ask-topic').hidden`), true);
  await press('Which model writes good Dutch?');
  await turnCount(1);
  assert.deepEqual(sent('/api/research/res1/messages').map((r) => r.body), [{ question: 'Which model writes good Dutch?' }]);
  assert.deepEqual(await texts('.starters button'), []);
  await until(`document.activeElement.matches('.turn .me')`, 'the focus on the question');
});

test('a topic with more sources than a chat turn reads says how many it reads', async () => {
  const ids = Array.from({ length: 31 }, (_, i) => `many${i}`);
  mock.seed(ids.map((id) => ({ id, url: `https://example.com/${id}`, title: id, status: 'summarised', tags: [], capturedAt: '2026-12-20T10:00:00.000Z' })));
  mock.state.topics[0].itemIds = ids;
  await open();
  assert.equal(await text('.chat-note'), 'Answers come only from the 30 newest sources of this topic.');
});

test('ask, wait, answer, keep: the finding is on the research page, and a second tap changes nothing', async () => {
  await p.goto(`${base}/topics.html?id=r1`);
  await until(`document.querySelector('.finds li') !== null`, 'the research');
  mock.state.live = true;
  await click('#ask-topic');
  await until(`document.querySelector('.turns[data-loaded]') !== null`, 'the chat');
  await liveClients();
  await ask(CHEAP);
  assert.equal(await value(), '');
  assert.equal(await text('.turn .voice'), 'Digging in your sources…');
  assert.equal(await p.evaluate(`document.querySelector('.turn .squirrel-burying') !== null`), true);
  assert.equal(await text('.heard'), '');
  answer(CHEAP);
  await until(`document.querySelector('.reply .said') !== null`, 'the answer');
  assert.equal(await p.evaluate(`document.querySelector('.heard').getAttribute('role')`), 'status');
  assert.match(await text('.heard'), /^Answer: Your sources disagree\. .*says yes\./);
  assert.deepEqual(await p.evaluate(`[...document.querySelectorAll('.reply button.number')].map((b) => [b.textContent, b.getAttribute('aria-label')])`),
    [['2', 'I built a quiet AI server for my cupboard'], ['5', 'Local or hosted: a year of both']]);
  await press('Keep as finding');
  await until(`document.querySelector('.reply button.secondary').textContent === 'Kept in the topic'`, 'kept');
  await press('Kept in the topic');
  await new Promise((r) => setTimeout(r, 200));
  assert.equal(sent('/api/research/res1/messages/m1/keep').length, 1);
  await click('.chat-back');
  await until(`document.querySelectorAll('.finds li').length === 2`, 'the kept finding on the research page');
  assert.deepEqual(await texts('.finds .kind'), ['One source', 'Kept from the chat']);
  assert.match(await text('.finds li:nth-child(2) .said'), /^Your sources disagree/);
  assert.equal(await p.evaluate(`location.search`), '?id=r1');
});

test('an answer that the sources do not hold offers only the open list', async () => {
  mock.state.messages = [answered(EMAIL, 1)];
  await open();
  assert.deepEqual(await texts('.reply button'), ['Put it on the open list']);
  await press('Put it on the open list');
  await until(`document.querySelector('.reply button').textContent === 'On the open list'`, 'on the list');
  await press('On the open list');
  assert.deepEqual(sent('/api/research/res1/questions').map((r) => r.body), [{ text: EMAIL }]);
  await open();
  assert.deepEqual(await texts('.reply button'), ['On the open list']);
});

test('the conversation is there again after a reload, and Back returns to the research page', async () => {
  mock.state.messages = [answered(BUY, 1), { ...answered(CHEAP, 2), keptFindingId: 'kept-old2' }];
  await open();
  assert.deepEqual(await texts('.turn .me'), [BUY, CHEAP]);
  assert.deepEqual(await texts('.reply button.secondary'), ['Keep as finding', 'Kept in the topic']);
  assert.equal(await text('.heard'), '');
  await click('.chat-back');
  await until(`document.querySelector('.finds li') !== null && document.getElementById('research-chat').hidden`, 'the research page');
  assert.equal(await p.evaluate(`location.search`), '?id=r1');
});

for (const reload of [false, true]) {
  test(`Back returns to the place on the research page${reload ? ', also after a reload of the chat' : ''}`, async () => {
    await view(390, 500);
    await p.goto(`${base}/topics.html?id=r1`);
    await until(`document.querySelector('li.source') !== null`, 'the research');
    await p.evaluate(`document.fonts.ready.then(() => true)`);
    await p.evaluate(`scrollTo(0, 400)`);
    await click('#ask-topic');
    await until(`document.querySelector('.turns[data-loaded]') !== null`, 'the chat');
    if (reload) {
      await p.evaluate(`window.old = true; location.reload()`);
      await until(`window.old === undefined && document.querySelector('.turns[data-loaded]') !== null`, 'the reload');
    }
    await p.evaluate(`history.back()`);
    await until(`location.search === '?id=r1' && document.querySelector('li.source') !== null && !document.getElementById('research').hidden && scrollY === 400`, 'the place');
  });
}

test('Enter sends, Shift and Enter makes a new line', async () => {
  await open();
  await p.evaluate(`document.querySelector('.chat-form textarea').focus()`);
  await type('first line');
  await key(8);
  assert.equal(await value(), 'first line\n');
  assert.equal(sent('/api/research/res1/messages').length, 0);
  await key();
  await turnCount(1);
  assert.equal(await value(), '');
});

test('sending that fails keeps the text and says why, and the question can be sent again', async () => {
  await open();
  for (const [break_, mend] of [[() => { mock.state.messageFailures = 1; }, () => {}], [() => { mock.state.offline = true; }, () => { mock.state.offline = false; }]]) {
    mock.state.messages = [];
    await break_();
    await type(BUY);
    await click('.chat-form button');
    await until(`document.querySelector('.chat-form .error').textContent === 'Could not send your question. Try again.'`, 'the failure');
    assert.equal(await value(), BUY);
    mend();
    await click('.chat-form button');
    await until(`document.querySelector('.chat-form textarea').value === ''`, 'sent');
    assert.equal(await text('.chat-form .error'), '');
  }
});

test('a connection that drops during an answer says so, and the question can be sent again', async () => {
  await open();
  await ask(BUY);
  mock.state.offline = true;
  await until(`document.querySelector('#research-chat > .status').textContent === 'Could not load the conversation. Trying again.'`, 'the drop');
  assert.deepEqual(await texts('.reply button'), ['Ask again']);
  mock.state.offline = false;
  await press('Ask again');
  await turnCount(2);
  assert.deepEqual(sent('/api/research/res1/messages').map((r) => r.body.question), [BUY, BUY]);
  answer(BUY);
  await until(`document.querySelector('.reply .said') !== null && document.querySelector('#research-chat > .status').textContent === ''`, 'the polled answer');
});

test('a failed answer says why and can be asked again; a wait for the limit says so', async () => {
  mock.state.messages = [{ ...answered(BUY, 1), status: 'failed', answer: null, citations: [], answered: null, error: 'The model did not answer.' },
    { ...answered(CHEAP, 2), status: 'waiting-quota', answer: null, citations: [], answered: null }];
  await open();
  assert.deepEqual(await texts('.reply .status'), ['Could not answer: The model did not answer.', 'Waiting for your Claude limit']);
  await press('Ask again');
  await turnCount(3);
  assert.equal(sent('/api/research/res1/messages')[0].body.question, BUY);
});

test('the chat of a stopped research shows the conversation and takes no question', async () => {
  mock.state.messages = [{ ...answered(BUY, 1), status: 'failed', answer: null, citations: [], answered: null, error: 'The model did not answer.' }];
  await p.goto(`${base}/topics.html?id=r1`);
  await until(`document.querySelector('.finds li') !== null`, 'the research');
  mock.state.research[0].stopped = true;
  await click('#ask-topic');
  await until(`document.querySelector('.turns[data-loaded]') !== null`, 'the chat');
  assert.equal(await p.evaluate(`document.querySelector('.chat-form').hidden`), true);
  assert.equal(await text('.chat-note'), 'This research is stopped. It takes no new questions.');
  assert.deepEqual(await texts('.reply .status'), ['Could not answer: The model did not answer.']);
  assert.deepEqual(await texts('.reply button'), []);
});

test('"keep" and the open list that fail say why under the answer, and a second tap succeeds', async () => {
  mock.state.messages = [answered(BUY, 1), answered(EMAIL, 2)];
  Object.assign(mock.state, { keepFailures: 1, openListFailures: 1 });
  await open();
  for (const [turn, label, reason, done] of [[1, 'Keep as finding', 'Could not keep the answer. Try again.', 'Kept in the topic'],
    [2, 'Put it on the open list', 'The open list is full.', 'On the open list']]) {
    const reply = `.turn:nth-child(${turn}) .reply`;
    await press(label);
    await until(`document.querySelector('${reply} .error[role=alert]') !== null`, 'the failure');
    assert.equal(await text(`${reply} .error`), reason);
    assert.equal(await text(`${reply} button.secondary`), label);
    await press(label);
    await until(`document.querySelector('${reply} button.secondary').textContent === '${done}'`, done);
    assert.equal(await text(`${reply} .error`), null);
  }
});

test('an answer whose "keep" ends after Back is on the research page', async () => {
  mock.state.messages = [answered(BUY, 1)];
  await p.goto(`${base}/topics.html?id=r1`);
  await until(`document.querySelector('.finds li') !== null`, 'the research');
  await click('#ask-topic');
  await until(`document.querySelector('.turns[data-loaded]') !== null`, 'the chat');
  mock.state.keepDelay = 1000;
  await press('Keep as finding');
  await click('.chat-back');
  await until(`!document.getElementById('research').hidden`, 'the research page');
  assert.equal((await texts('.finds li')).length, 1);
  await until(`document.querySelectorAll('.finds li').length === 2`, 'the kept finding');
});

test('a question sent after a failed read keeps the order, and old answers are not read out as new', async () => {
  mock.state.messages = [answered(BUY, 1), answered(CHEAP, 2)];
  mock.state.messageReadFailures = 1;
  await p.goto(`${base}/topics.html?id=r1&view=chat`);
  await until(`document.querySelector('#research-chat > .status').textContent === 'Could not load the conversation. Trying again.'`, 'the failed read');
  await type(EMAIL);
  await click('.chat-form button');
  await turnCount(3);
  assert.deepEqual(await texts('.turn .me'), [BUY, CHEAP, EMAIL]);
  assert.equal(await text('.heard'), '');
});

test('a question sent before the research is read causes no error', async () => {
  mock.state.researchFailures = 1;
  await p.goto(`${base}/topics.html?id=r1&view=chat`);
  await until(`document.querySelector('#research-chat > .status')?.textContent === 'Could not load the conversation. Trying again.'`, 'the failed read');
  await p.evaluate(`addEventListener('unhandledrejection', (event) => { window.rejected = String(event.reason); })`);
  await type(BUY);
  await click('.chat-form button');
  await turnCount(1);
  assert.equal(await p.evaluate(`window.rejected ?? null`), null);
});

test('an answer with markup shows as text', async () => {
  mock.state.messages = [{ ...answered(BUY, 1), answer: '<img src=x onerror="window.pwned=1"> [1]', citations: ['l1'] }];
  await open();
  assert.equal(await text('.reply .said'), '<img src=x onerror="window.pwned=1"> 1');
  assert.equal(await p.evaluate(`window.pwned === undefined && document.querySelector('.reply .said img') === null`), true);
});

test('a session that ended says so', async () => {
  mock.state.auth = false;
  await p.goto(`${base}/topics.html?id=r1`);
  mock.state.auth = true;
  await open({ live: true });
  mock.state.auth = false;
  mock.push({ type: 'research-message', researchId: 'res1', id: 'm1', status: 'answered' });
  await until(`document.querySelector('#research-chat > .status').textContent === 'You are not signed in.' && document.querySelector('.chat-form').hidden`, 'signed out');
});

for (const [motion, picture] of [['reduce', 'burying-still.webp'], ['no-preference', 'burying.webp']]) {
  test(`motion ${motion}: the writing squirrel is ${picture}`, async () => {
    await emulate('light', motion);
    mock.state.messages = [{ ...answered(BUY, 1), status: 'answering', answer: null, citations: [], answered: null }];
    await open();
    await until(`document.querySelector('.turn .squirrel img').currentSrc.endsWith('/${picture}')`, picture);
  });
}

test('with the keyboard of a phone open, the field and the last answer are visible', async () => {
  mock.state.messages = [answered(BUY, 1), answered(CHEAP, 2), answered(EMAIL, 3)];
  await open();
  await p.evaluate(`document.fonts.ready.then(() => true)`);
  await until(`scrollY > 0`, 'the end of the conversation');
  await p.evaluate(`document.querySelector('.chat-form textarea').focus()`);
  await view(390, 420);
  await until(`(() => {
    const field = document.querySelector('.chat-form textarea').getBoundingClientRect();
    const last = [...document.querySelectorAll('.reply')].at(-1).getBoundingClientRect();
    return field.bottom <= innerHeight && last.top >= 0 && last.bottom <= field.top;
  })()`, 'the field and the last answer');
  assert.equal(await p.evaluate(`document.documentElement.scrollWidth <= 390`), true);
});

test('screenshots', { skip: !process.env.SHOT }, async () => {
  for (const scheme of ['light', 'dark']) {
    for (const width of [390, 1280]) {
      await view(width, 1100);
      await emulate(scheme);
      mock.state.messages = [{ ...answered(CHEAP, 1), keptFindingId: 'kept-old1' }, answered(EMAIL, 2),
        { ...answered(BUY, 3), status: 'answering', answer: null, citations: [], answered: null }];
      await open();
      await p.evaluate(`document.fonts.ready.then(() => new Promise((r) => setTimeout(r, 700)))`);
      const { data } = await browser.send('Page.captureScreenshot', { format: 'png', captureBeyondViewport: true }, p.sessionId);
      await writeFile(`${process.env.SHOT}chat-${width}-${scheme}.png`, Buffer.from(data, 'base64'));
    }
  }
});

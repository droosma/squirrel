// Mock Squirrel host for E2E tests: serves web/ and a small in-memory version of the v2 API
// (docs/capture-contract.md). It records every /api request so tests can check the bodies.
// Tests change `state` directly. Helper pages live under /__mock/ (not part of the contract).
import { createServer } from 'node:http';
import { createHash } from 'node:crypto';
import { readFile } from 'node:fs/promises';
import { extname, join, normalize } from 'node:path';
import { fileURLToPath } from 'node:url';
import { hostOf, normalizeTag, normalizeTags } from '../lib/tags.js';

const ROOT = fileURLToPath(new URL('..', import.meta.url));
const TYPES = {
  '.html': 'text/html', '.js': 'text/javascript', '.css': 'text/css', '.svg': 'image/svg+xml',
  '.png': 'image/png', '.webp': 'image/webp', '.webmanifest': 'application/manifest+json', '.json': 'application/json',
};

/** GET /api/recall for "kleppmann": two items, one claim, one entity and one topic. */
export const RECALL_FIXTURE = {
  items: [
    { id: 'r1', title: 'Designing Data-Intensive Applications', sourceType: 'web', capturedAt: '2026-12-01T10:00:00.000Z', archived: false, score: 0.82, matchedIn: ['title', 'text'], excerpt: 'Martin Kleppmann on replication, partitioning and why retries need idempotence.', highlights: [{ start: 7, end: 16 }] },
    { id: 'r2', title: 'How to do distributed locking', sourceType: 'web', capturedAt: '2026-10-12T10:00:00.000Z', archived: true, score: 0.55, matchedIn: ['text'], excerpt: 'Kleppmann argues that a lock without a fencing token is <script>window.pwned=1</script> not safe.', highlights: [{ start: 0, end: 9 }] },
  ],
  claims: [{ itemId: 'r2', text: 'A lock with a timeout needs a fencing token to be safe.', score: 0.6 }],
  entities: [{ id: 'e1', name: 'Martin Kleppmann', type: 'person', itemIds: ['r1', 'r2'], score: 0.5 }],
  topics: [{ id: 't1', name: 'Distributed systems', itemCount: 2, score: 0.4 }],
};

/** A kept ask (contract v11): answered from RECALL_FIXTURE, with two citations. */
export const ASK_FIXTURE = {
  id: 'a1', question: 'What did kleppmann write about locks?', status: 'answered',
  answer: 'A lock with a timeout needs a fencing token [1]. Retries need idempotence [2].', citations: ['r2', 'r1'],
  evidence: RECALL_FIXTURE, createdAt: '2026-11-28T10:00:00.000Z', answeredAt: '2026-11-28T10:00:20.000Z', error: null,
};

/** Learnings (contract v23) for `state.learnings`: one idea that two links teach, and one open question "is this the same?". */
export const LEARNINGS_FIXTURE = [
  {
    id: 'l1', text: 'Turn hard rules into hooks', why: 'An instruction can be forgotten.', how: 'Add a deny rule or a CI check.', done: false, createdAt: '2026-12-27T10:00:00.000Z',
    sources: [
      { itemId: 'i1', title: 'Hooks for agents', url: 'https://example.com/hooks', sourceType: 'web', creator: 'Ada', text: 'Turn hard rules into hooks', why: 'An instruction can be forgotten.', quote: 'A hook runs every time.', original: true, about: null },
      { itemId: 'i2', title: null, url: 'https://instagram.com/reel/1', sourceType: 'instagram', creator: null, text: 'Put a rule in a hook', why: 'A prompt is a wish.', quote: null, original: false, about: 'i1' },
    ],
    asks: [{ id: 'l2', text: 'Never do what you cannot undo', why: 'A delete has no way back.', differs: 'One is about any rule that must hold, the other about actions that you cannot take back.' }],
  },
  {
    id: 'l2', text: 'Never do what you cannot undo', why: 'A delete has no way back.', how: null, done: false, createdAt: '2026-12-27T11:00:00.000Z',
    sources: [{ itemId: 'i3', title: 'Safe changes', url: 'https://example.com/safe', sourceType: 'web', creator: null, text: 'Never do what you cannot undo', why: 'A delete has no way back.', quote: null, original: true, about: null }],
    asks: [{ id: 'l1', text: 'Turn hard rules into hooks', why: 'An instruction can be forgotten.' }],
  },
];

const LATE_MS = Number(process.env.MOCK_DELAY_MS ?? 0);

const partEntry = (entry) => ({ ...entry, itemIds: entry.itemIds.length > 20 ? entry.itemIds.slice(-20).reverse() : entry.itemIds, itemCount: entry.itemIds.length });
const wholeEntry = (entry) => ({ ...entry, itemCount: entry.itemIds.length });

export function createMockApi() {
  // forbidden: /api answers 403 to a signed-in user (not on the allow-list). providers: the answer of /.auth/providers.
  // requireCookie: /api answers 401 unless the request carries the cookie that /__mock/login sets (like squirrel.auth).
  const state = { items: new Map(), requests: [], offline: false, auth: true, requireCookie: false, forbidden: false, postDelay: 0, textFailures: 0, tokens: [], tokensServed: true, listFailures: 0, live: false, providers: ['github'], clock: Date.UTC(2026, 10, 29, 12), topics: [], digestRun: null, digestMs: 600, recall: RECALL_FIXTURE, asks: [], queue: new Map(), queueFailures: 0, admin: false, users: [], userFailures: 0, githubLogins: {}, research: [], researchServed: true, webServed: true, itemTopicsServed: true, entityItemsServed: true, entityItemsFailures: 0, researchFailures: 0, sourceFailures: 0, lookRefusal: null, itemFailures: 0, answerFailure: 0, making: [], messages: [], messageFailures: 0, messageReadFailures: 0, keepFailures: 0, keepDelay: 0, openListFailures: 0, learnings: [], learningFailures: 0 };
  const now = () => new Date(state.clock += 1000).toISOString();
  Object.assign(state, {
    // Contract v29 logins of the signed-in user, of the providers in `providers`. `loginTicket`: the ticket of the last POST.
    // `addResult`: the result of the next sign-in that adds a login; `addName`: the name that its provider gives.
    // `loginOffer`: null, 'not-allowed' or { provider, name, items, learnings, sameAddress, expiresAt }. `mergeFails`: a merge answers 500. `offerFails`: the status of each read of the offer.
    // `staleSignIn`: the sign-in is older than 10 minutes. `nextUserId`: the user of the next sign-in. `otherItems`: the links that a merge brings. `loginsServed: false`: a host without the routes. `loginsFail`: the status of every answer.
    logins: [{ provider: 'github', name: 'tester', addedAt: '2026-11-01T12:00:00.000Z', current: true }],
    loginTicket: null, addResult: 'added', addName: 'tester@example.com', loginOffer: null, mergeFails: false, offerFails: 0,
    otherItems: [], loginsServed: true, loginsFail: 0, signedOut: false, staleSignIn: false, userId: '1', nextUserId: null,
    // Contract v28. `available: false`: no client id. `connection`: null or { account, folder, written, waiting, lastSyncedAt, trouble }.
    // `signIn`: the running sign-in. `answer`: what Microsoft says to the next GET of it: waiting, done, refused or expired.
    // `failWith`: the status of every answer, like 404 of a host
    // without the routes. `failure`: the code of a failed sign-in. `unreachable`: Microsoft does not start a sign-in. `syncs`: the queued runs. `failReads`: the next reads that fail.
    oneDrive: { available: true, connection: null, signIn: null, answer: 'waiting', failure: null, unreachable: false, syncs: 0, failWith: null, failReads: 0 },
    // Contract v15. `settingsFailure`: [status, body] for the next PUT. After a save /health answers 503 from
    // `restartDelayMs` for `restartMs`, like the host that stops and starts again.
    settings: {}, checks: null, checkStatus: 0, checkName: null, settingsFailure: null, restartDelayMs: 1200, restartMs: 2500, downFrom: 0, downUntil: 0,
    proxyChange: null, proxyWrong: false,
    // Contract v16. null: setup is closed, so every /setup path answers 404. Else { key, used, expired, wrong, unsaved, publicCheck, checkResult, claimDelay, checks, checkStatus }.
    setup: null,
    // Contract v21 export. `exportServed: false`: a host without the routes. `exported`: null or { state, size, message, readyAt, then }.
    // A new export runs for `exportMs` and then becomes `exportOutcome`.
    exportServed: true, exportFailure: 0, exported: null, exportMs: 1500, exportOutcome: { state: 'ready', size: 12_300_000, message: null },
    // /api/export and /setup/import drop the connection until this time, like a server that restarts.
    awayUntil: 0,
    // Contract v20 update. `update: null`: a host without the routes. Else the update shape. A POST runs for `updateMs`, then
    // ends as `updateOutcome`. From `updateDelayMs` after the POST, the server is away for `updateAwayMs`.
    update: null, updateMs: 1500, updateDelayMs: 0, updateAwayMs: 0, updateOutcome: { state: 'done', message: null },
    updateEndsAt: 0, updateAwayFrom: 0, updateAwayUntil: 0,
    updateFailure: null, // [method, status, body] for the next request of that method
  });

  function updateApi(req, res) {
    const update = state.update;
    if (!update) return send(res, 404);
    if (!state.admin) return send(res, 403);
    if (state.updateFailure?.[0] === req.method) {
      const [, status, failure] = state.updateFailure;
      state.updateFailure = null;
      return send(res, status, failure);
    }
    if (update.state === 'running' && state.updateEndsAt && Date.now() >= state.updateEndsAt) {
      Object.assign(update, state.updateOutcome);
      if (update.state === 'done') Object.assign(update, { current: update.to, available: false });
    }
    if (req.method === 'GET') return send(res, 200, update);
    if (update.state === 'running') return send(res, 409, { error: 'update-running', message: 'An update already runs.' });
    if (!update.available) return send(res, 409, { error: 'already-current', message: 'No newer release is known.' });
    Object.assign(update, { state: 'running', from: update.current, to: update.latest, message: null });
    state.updateEndsAt = Date.now() + state.updateMs;
    state.updateAwayFrom = Date.now() + state.updateDelayMs;
    state.updateAwayUntil = state.updateAwayFrom + state.updateAwayMs;
    return send(res, 202, update);
  }

  function exportApi(req, res, url, body) {
    if (!state.exportServed) return send(res, 404);
    if (!state.admin) return send(res, 403);
    if (state.exportFailure) return send(res, state.exportFailure, { error: 'test-failure', message: 'Test failure.' });
    const none = () => send(res, 404, { error: 'no-export', message: 'There is no export.' });
    if (state.exported?.state === 'running' && Date.now() >= state.exported.readyAt) state.exported = { ...state.exportOutcome };
    if (url.pathname === '/api/export/file') {
      if (state.exported?.state !== 'ready') return none();
      state.exported = null;
      return send(res, 200, 'the export', 'application/octet-stream', { 'content-disposition': 'attachment; filename="squirrel-mock.squirrel"' });
    }
    if (req.method === 'POST') {
      if (typeof body?.password !== 'string' || body.password.length < 12) return send(res, 400, { error: 'invalid-password', message: 'The password must have 12 to 1024 characters.' });
      if (state.exported?.state === 'running') return send(res, 409, { error: 'export-running', message: 'An export already runs.' });
      state.exported = { state: 'running', size: null, message: null, readyAt: Date.now() + state.exportMs };
      return send(res, 202, { id: 'x1', state: 'running' });
    }
    if (!state.exported) return none();
    const { state: phase, size, message } = state.exported;
    return send(res, 200, { id: 'x1', state: phase, size, message });
  }

  // Contract v21 "/setup/import". `setup.file`: the server has an upload. `setup.imports`: the running or last import,
  // which ends after `setup.importMs`. A good one ends the setup session, so only the import cookie reads its result.
  async function importApi(req, res, url, body) {
    const setup = state.setup;
    if (url.pathname === '/setup/import/file') {
      await setup.uploadGate; // a test can hold the answer back
      setup.file = { type: req.headers['content-type'], text: body };
      return send(res, 204);
    }
    if (req.method === 'POST') {
      if (!setup.file) return send(res, 409, { error: 'no-file', message: 'Upload the export first.' });
      const failure = body.password !== setup.password
        ? 'cannot open the file: the password is wrong or the file is damaged. Nothing was changed'
        : setup.importFailure;
      setup.imports = {
        endsAt: Date.now() + (setup.importMs ?? 1500),
        result: failure ? { state: 'failed', items: null, users: null, message: failure } : { state: 'done', items: 10, users: 1, message: null },
      };
      res.setHeader('set-cookie', 'squirrel.import=ok; Path=/setup/import; HttpOnly; SameSite=Strict');
      return send(res, 202, { state: 'running' });
    }
    if (!setup.imports) return send(res, 404, { error: 'no-import', message: 'No import was started.' });
    if (Date.now() < setup.imports.endsAt) return send(res, 200, { state: 'running', items: null, users: null, message: null });
    setup.sessionEnded ||= setup.imports.result.state === 'done';
    return send(res, 200, setup.imports.result);
  }

  const ONEDRIVE_TROUBLE = {
    'signed-out': 'Microsoft ended the sign-in. Connect OneDrive again.',
    refused: 'Microsoft refuses the request. Connect OneDrive again.',
    full: 'Your OneDrive is full. Make room; Squirrel tries again.',
    busy: 'Microsoft asks to wait. Squirrel tries again.',
    'out-of-reach': 'Microsoft cannot be reached. Squirrel tries again.',
    'sign-in-refused': 'The sign-in was refused at Microsoft. Connect again.',
    'sign-in-expired': 'The code ran out. Connect again.',
  };

  function oneDriveApi(req, res, url) {
    const drive = state.oneDrive;
    const reply = (status, body) => send(res, status, body, 'application/json', { 'cache-control': 'no-store' });
    const error = (status, code, message) => reply(status, { error: code, message });
    const shape = () => {
      const empty = { state: 'not-available', account: null, folder: null, notes: null, lastSyncedAt: null, trouble: null, signIn: null };
      if (!drive.available) return empty;
      if (drive.signIn) return { ...empty, state: 'signing-in', signIn: drive.signIn };
      const code = drive.failure ?? drive.connection?.trouble;
      const trouble = code ? { code, message: ONEDRIVE_TROUBLE[code] } : null;
      const connection = drive.connection;
      if (!connection) return { ...empty, state: 'not-connected', trouble };
      const { account, folder, written, waiting, lastSyncedAt, folderUrl = null, progress = null } = connection;
      return { ...empty, state: 'connected', account, folder, notes: { written, waiting }, lastSyncedAt, trouble, folderUrl, progress };
    };
    const route = `${req.method} ${url.pathname.slice('/api/settings/onedrive'.length)}`;
    if (drive.failWith) return error(drive.failWith, 'test-failure', 'Test failure.');
    if (route === 'GET ' && drive.failReads) {
      drive.failReads -= 1;
      return error(500, 'test-failure', 'Test failure.');
    }
    if (route === 'GET ') return reply(200, shape());
    if (!['POST /connect', 'GET /connect', 'DELETE ', 'POST /sync'].includes(route) || !drive.available) return error(404, 'not-found', 'No route.');
    if (route === 'POST /connect') {
      if (!drive.signIn) {
        if (drive.unreachable) return error(502, 'onedrive-unreachable', 'Microsoft cannot be reached. Try again later.');
        drive.failure = null;
        drive.signIn = { userCode: 'ABCD-EFGH', address: 'https://www.microsoft.com/link', expiresAt: new Date(state.clock + 900_000).toISOString() };
      }
      return reply(200, shape());
    }
    if (route === 'GET /connect') {
      if (drive.signIn && drive.answer !== 'waiting') {
        drive.signIn = null;
        if (drive.answer === 'done') {
          drive.connection = { account: 'name@example.com', folder: null, written: 0, waiting: 0, lastSyncedAt: null, trouble: null };
          drive.syncs += 1;
        } else {
          drive.failure = `sign-in-${drive.answer}`;
        }
      }
      return reply(200, shape());
    }
    if (route === 'DELETE ') {
      Object.assign(drive, { connection: null, signIn: null, failure: null });
      return reply(204);
    }
    if (!drive.connection) return error(409, 'not-connected', 'OneDrive is not connected.');
    if (['signed-out', 'refused'].includes(drive.connection.trouble)) return error(409, 'sign-in-needed', 'Connect OneDrive again first.');
    drive.syncs += 1;
    return reply(202, shape());
  }

  function settingsApi(req, res, url, body) {
    if (state.settingsServed === false) return send(res, 404);
    if (!state.admin) return send(res, 403);
    if (req.method === 'GET') return send(res, 200, { settings: state.settings, proxyChange: state.proxyChange, backfill: state.backfill ?? null, oneDriveClientId: state.oneDriveClientId ?? null });
    if (req.method === 'POST' && url.pathname.endsWith('/public-check')) return send(res, 200, { url: `http://${req.headers.host}/setup/public-check/admin` });
    if (req.method === 'POST' && url.pathname.endsWith('/check')) {
      const checks = {};
      for (const name of Object.keys(body.settings)) checks[name.startsWith('claude') ? 'claude' : name.split('.')[0]] = 'valid';
      for (const key of Object.keys(checks)) if (!['claude', 'github', 'microsoft'].includes(key)) delete checks[key];
      if (state.checkStatus) return send(res, state.checkStatus, { error: 'test-failure', message: 'Test failure.', ...(state.checkName ? { name: state.checkName } : {}) });
      // `state.checks`: the verdicts, or a function of the body that gives the whole answer.
      return send(res, 200, typeof state.checks === 'function' ? state.checks(body.settings) : { checks: state.checks ?? checks });
    }
    if (state.settingsFailure) {
      const [status, failure] = state.settingsFailure;
      state.settingsFailure = null;
      return send(res, status, failure);
    }
    // Like the host: a provider is on when it has its client id and secret, and a change keeps one login that works.
    const on = new Set(state.providers);
    for (const [provider, key] of [['github', 'github'], ['aad', 'microsoft']]) {
      const names = [`${key}.clientId`, `${key}.clientSecret`];
      if (!names.some((name) => name in body.settings)) continue;
      const set = (name) => (name in body.settings ? body.settings[name] !== null : state.settings[name]?.isSet);
      if (names.every(set)) on.add(provider);
      else on.delete(provider);
    }
    if (state.providers.some((p) => !on.has(p)) && !state.logins.some((l) => on.has(l.provider))) {
      return send(res, 409, { error: 'no-login-left', message: 'The change would leave no working login.' });
    }
    state.providers = [...on];
    const address = body.settings.proxyAddress;
    const previous = state.settings.proxyAddress?.value;
    store(body.settings);
    restart();
    if (!address) return send(res, 202, { restarting: true });
    state.proxyChange = { state: 'pending', address, previous, until: now() };
    if (state.proxyWrong) {
      state.settings.proxyAddress = { source: 'server', isSet: true, value: previous };
      state.proxyChange.state = 'reverted';
    }
    return send(res, 202, { restarting: true, proxyTrial: true });
  }

  function store(settings) {
    for (const [name, value] of Object.entries(settings)) {
      const secret = /Secret$|token$|\.key$/.test(name);
      state.settings[name] = value === null ? { source: 'server', isSet: false }
        : { source: 'stored', isSet: true, updatedAt: now(), ...(secret ? { last4: String(value).slice(-4) } : { value }) };
    }
  }

  function restart() {
    state.downFrom = Date.now() + state.restartDelayMs;
    state.downUntil = state.downFrom + state.restartMs;
  }

  // Contract v16 "Setup": the session cookie, five wrong keys lock the address, and apply restarts after a save.
  async function setupApi(req, res, url, body) {
    const setup = state.setup;
    if (url.pathname === '/setup/unlock') {
      if (setup.wrong >= 5) return send(res, 429, { error: 'locked', message: 'Too many wrong keys.' }, 'application/json', { 'retry-after': '900' });
      if (setup.used || String(body?.key).trim().toLowerCase() !== setup.key) {
        setup.wrong++;
        return send(res, 400, { error: 'wrong-key', message: 'The key is wrong or was already used.' });
      }
      if (setup.expired) return send(res, 410, { error: 'expired-key', message: 'The key is older than 24 hours.' });
      setup.used = true;
      res.setHeader('set-cookie', 'squirrel.setup=ok; Path=/setup; HttpOnly; SameSite=Strict');
      return send(res, 200);
    }
    const session = !setup.sessionEnded && /(^|;\s*)squirrel\.setup=ok(;|$)/.test(req.headers.cookie ?? '');
    const importing = req.method === 'GET' && url.pathname === '/setup/import' && /(^|;\s*)squirrel\.import=ok(;|$)/.test(req.headers.cookie ?? '');
    if (!session && !importing) return send(res, 401);
    if (url.pathname === '/setup/import' || url.pathname === '/setup/import/file') return importApi(req, res, url, body);
    const complete = (p) => state.settings[`${p}.clientId`]?.isSet && state.settings[`${p}.clientSecret`]?.isSet;
    switch (`${req.method} ${url.pathname}`) {
      case 'GET /setup/state': return send(res, 200, { settings: state.settings, publicCheck: setup.publicCheck });
      case 'POST /setup/check': return send(res, setup.checkStatus ?? 200, { checks: setup.checks ?? {} });
      case 'PUT /setup/settings':
        store(body.settings);
        setup.unsaved = true;
        return send(res, 200, { restarting: 'proxyAddress' in body.settings });
      case 'POST /setup/public-check':
        setup.publicCheck = { result: 'pending', detail: null };
        return send(res, 200, { url: `http://${req.headers.host}/setup/public-check/n1` });
      case 'GET /setup/public-check/n1':
        setup.publicCheck = setup.checkResult;
        return send(res, 200, '<!doctype html><title>Squirrel: public check</title><p>Go back to the setup page.</p>', 'text/html');
      case 'POST /setup/apply':
        if (!complete('github') && !complete('microsoft')) return send(res, 409, { error: 'no-login', message: 'Save a login first.' });
        if (setup.unsaved) restart();
        setup.unsaved = false;
        return send(res, 202, { restarting: true });
      case 'POST /setup/claim': {
        if (setup.claimDelay) await new Promise((r) => setTimeout(r, setup.claimDelay));
        if (setup.unsaved) return send(res, 409, { error: 'no-login', message: 'This login is not active yet.' });
        const address = state.settings.publicAddress.value;
        return send(res, 200, { url: `${address}/.auth/login/${body.provider}?setup=ticket-${body.provider}` });
      }
      default: return send(res, 404);
    }
  }

  function seed(items) {
    for (const item of items) {
      const at = item.capturedAt ?? now();
      state.items.set(item.id, {
        schemaVersion: 2, title: null, text: null, note: null, sourceType: 'web', status: 'captured', client: 'pwa/1',
        summary: null, steps: [], archivedAt: null, receivedAt: at, updatedAt: at, capturedAt: at, ...item, tags: normalizeTags(item.tags ?? []),
      });
    }
  }

  /** Reading queue fixture (contract v10): entries [{ id, queuedAt?, estimate? }] of seeded items. */
  function seedQueue(entries) {
    for (const { id, queuedAt, estimate = null } of entries) state.queue.set(id, { queuedAt: queuedAt ?? now(), estimate, done: false });
  }

  // GET /api/queue: unread and settled entries. The token is the last entry of the page (keyset), bound to sort, topic and tag.
  function queuePage(res, p) {
    const sort = p.get('sort') || 'newest';
    const tag = p.has('tag') ? normalizeTag(p.get('tag')) : null;
    const topic = p.get('topic') || null;
    if (!['newest', 'oldest'].includes(sort) || (p.has('tag') && !tag) || p.getAll('tag').length > 1) return send(res, 400, { error: 'invalid-filter', message: 'sort or tag is not valid.' });
    const size = p.has('pageSize') ? Number(p.get('pageSize')) : 50;
    if (!Number.isInteger(size) || size < 1) return send(res, 400, { error: 'invalid-page-size', message: 'pageSize must be a number of at least 1.' });
    const order = (a, b) => (a.queuedAt === b.queuedAt ? (a.id < b.id ? -1 : 1) : (a.queuedAt < b.queuedAt ? -1 : 1) * (sort === 'oldest' ? 1 : -1));
    let after = null;
    if (p.has('continuationToken')) {
      const [s, to, ta, queuedAt, id] = p.get('continuationToken').split('|');
      if (s !== sort || to !== (topic ?? '') || ta !== (tag ?? '') || !id) return send(res, 400, { error: 'invalid-continuation-token', message: 'The continuation token is not valid.' });
      after = { queuedAt, id };
    }
    const linked = topic === null ? null : new Set(state.topics.find((t) => t.id === topic)?.itemIds ?? []);
    const rows = [...state.queue]
      .filter(([id, e]) => !e.done && state.items.has(id) && !['captured', 'processing'].includes(state.items.get(id).status))
      .filter(([id]) => (!linked || linked.has(id)) && (!tag || state.items.get(id).tags.includes(tag)))
      .map(([id, { queuedAt, estimate }]) => {
        const { title, displayTitle = null, sourceType, summary, tags } = state.items.get(id);
        return { id, title, displayTitle, sourceType, summary, tags, queuedAt, estimate, hasText: hasText(state.items.get(id)) };
      })
      .sort(order)
      .filter((row) => !after || order(after, row) < 0);
    const items = rows.slice(0, Math.min(size, 100));
    const unreadCount = [...state.queue].filter(([id, e]) => !e.done && state.items.has(id) && !['captured', 'processing'].includes(state.items.get(id).status)).length;
    const last = items.at(-1);
    return send(res, 200, { items, continuationToken: rows.length > items.length ? [sort, topic ?? '', tag ?? '', last.queuedAt, last.id].join('|') : null, unreadCount });
  }

  function tally(items, key) {
    const counts = {};
    for (const i of items) counts[i[key]] = (counts[i[key]] ?? 0) + 1;
    return counts;
  }

  // Returns the matching list items, or { invalid: '<message>' } like the contract's 400 invalid-filter.
  function listItems(params) {
    const q = params.get('q') ?? '';
    const terms = q.trim().toLowerCase().split(/\s+/).filter(Boolean);
    const tags = params.getAll('tag').map(normalizeTag);
    const archived = params.get('archived') ?? 'false';
    const untagged = params.get('untagged');
    const bad = (message) => ({ invalid: message });
    if (q.length > 200) return bad('q is longer than 200 characters.');
    if (params.getAll('tag').length > 10 || tags.some((t) => !t)) return bad('tag is not valid.');
    if (untagged !== null && !['true', 'false', ''].includes(untagged)) return bad('untagged must be true or false.');
    if (!['false', 'true', 'all'].includes(archived)) return bad('archived must be false, true or all.');
    if (untagged === 'true' && tags.length > 0) return bad('untagged cannot be combined with tag.');
    return [...state.items.values()]
      .filter((i) => terms.every((t) => [i.note, i.title, i.displayTitle, i.url, i.summary, ...i.tags].some((f) => typeof f === 'string' && f.toLowerCase().includes(t))))
      .filter((i) => tags.every((t) => i.tags.includes(t)))
      .filter((i) => untagged !== 'true' || i.tags.length === 0)
      .filter((i) => archived === 'all' || (archived === 'true') === (i.archivedAt !== null))
      .sort((a, b) => b.capturedAt.localeCompare(a.capturedAt));
  }

  // Counts: total and sourceType ignore their own facet; a value with count 0 is absent (contract v4).
  const byFacet = (items, params, key) => items.filter((i) => !params.has(key) || params.getAll(key).includes(i[key]));

  // Contract v23 item fields. The sources of a learning are in the order in which they joined it. A seeded item with
  // `learnings: []` was read and taught nothing; `creatorName` is who made it.
  function itemLearnings({ id, sourceType, learnings }) {
    const found = state.learnings.filter((l) => l.sources.some((s) => s.itemId === id)).map((l) => {
      const at = l.sources.findIndex((s) => s.itemId === id);
      const known = l.sources.slice(0, at).some((s) => s.about !== id && l.sources[at].about !== s.itemId);
      return { id: l.id, text: l.text, why: l.why, how: l.how, links: l.sources.length, isNew: !known, done: l.done };
    });
    if (!found.length && !learnings && ['web', 'youtube', 'podcast', 'instagram'].includes(sourceType)) return null;
    return found.sort((a, b) => b.isNew - a.isNew);
  }

  function itemCreator({ id, creatorName }) {
    if (!creatorName) return null;
    const items = [...state.items.values()].filter((i) => i.id !== id && i.creatorName === creatorName)
      .sort((a, b) => b.capturedAt.localeCompare(a.capturedAt) || a.id.localeCompare(b.id)).slice(0, 10)
      .map((i) => ({ id: i.id, title: i.displayTitle ?? i.title, url: i.url, sourceType: i.sourceType, creator: creatorName, capturedAt: i.capturedAt }));
    return { name: creatorName, items };
  }

  // Contract v42: a seeded `article` is the reading version of a web item.
  const hasText = (item) => item.sourceType === 'web' && Boolean(item.article);

  function fullItem(item) {
    const { creatorName, article, ...rest } = item;
    const learnings = itemLearnings(item);
    // Contract v43. `itemTopicsServed: false` is an older server.
    const topics = state.topics.filter((t) => t.itemIds.includes(item.id)).map(({ id, name }) => ({ id, name }));
    return { ...rest, ...(state.itemTopicsServed ? { topics } : {}), hasText: hasText(item), learnings, knownLearnings: learnings && learnings.filter((l) => !l.isNew).length, creator: itemCreator(item) };
  }

  // Contract v3: list items and PATCH responses have no text and no steps (BUG-9), and (v17) no related.
  function listItem(item) {
    const { text, steps, related, learnings, creator, extracts, hasText: _, topics, ...rest } = fullItem(item);
    const suggested = steps.find((s) => s.step === 'summarise')?.result?.suggestedTags;
    return { ...rest, learningCount: learnings && learnings.length, suggestedTags: suggested ?? null };
  }

  // Contract v39 "The overview". A find is an item with `foundVia`; one that the worker made (`client` squirrel/found) stands with its post.
  const OVERVIEW_STATES = { captured: 'working', processing: 'working', 'blocked-auth': 'blocked', 'blocked-quota': 'blocked', failed: 'failed', 'needs-extractor': 'failed' };
  const findsOf = (id) => [...state.items.values()].filter((i) => i.foundVia?.id === id);

  function overviewEntry(item, folding) {
    const { learningCount, knownLearnings } = listItem(item);
    const entry = state.queue.get(item.id);
    const made = folding ? findsOf(item.id).filter((f) => f.client === 'squirrel/found' && f.archivedAt === null) : [];
    const kinds = new Set(made.map((f) => f.thingKind ?? (f.sourceType === 'github' ? 'tool' : 'article')));
    return {
      id: item.id, url: item.url, sourceType: item.sourceType, capturedAt: item.capturedAt, title: item.displayTitle ?? item.title, summary: item.summary,
      state: OVERVIEW_STATES[item.status] ?? null, minutes: entry?.estimate ? Math.max(1, Math.round(entry.estimate.seconds / 60)) : null,
      newLearnings: learningCount ? learningCount - (knownLearnings ?? learningCount) : 0, queued: Boolean(entry && !entry.done),
      made: made.length ? { count: made.length, kind: kinds.size === 1 ? [...kinds][0] : 'mixed', names: made.slice(0, 5).map((f) => f.title ?? f.url) } : null,
      via: item.foundVia ?? null,
    };
  }

  function tagList() {
    const byTag = new Map();
    for (const item of state.items.values()) {
      for (const tag of item.tags) {
        const t = byTag.get(tag) ?? { tag, count: 0, lastUsedAt: '', hosts: new Map() };
        t.count++;
        if (item.updatedAt > t.lastUsedAt) t.lastUsedAt = item.updatedAt;
        const host = hostOf(item.url);
        t.hosts.set(host, (t.hosts.get(host) ?? 0) + 1);
        byTag.set(tag, t);
      }
    }
    return [...byTag.values()]
      .map((t) => ({ ...t, hosts: [...t.hosts].map(([host, count]) => ({ host, count })).sort((a, b) => b.count - a.count || (a.host < b.host ? -1 : 1)) }))
      .sort((a, b) => b.count - a.count || (a.tag < b.tag ? -1 : 1));
  }

  // Contract v23 learnings. A topic has a learning when one of its `itemIds` is a source.
  const realSources = (l) => (l.sources.length ? Math.max(1, l.sources.filter((s) => s.about === null).length) : 0);
  const learningShape = ({ id, text, why, how, done, createdAt, sources }) => ({ id, text, why, how, links: sources.length, sources: realSources({ sources }), done, createdAt });
  const dropAsks = (a, b) => {
    for (const l of state.learnings) l.asks = l.asks.filter((q) => !(l.id === a && q.id === b) && !(l.id === b && q.id === a));
  };

  function learningList(res, p) {
    const sort = p.get('sort') || 'heard';
    const todo = p.get('todo') || 'false';
    const topicId = p.get('topicId') || null;
    if (!['heard', 'newest'].includes(sort) || !['true', 'false'].includes(todo)) return send(res, 400, { error: 'invalid-filter', message: 'sort or todo is not valid.' });
    const bound = JSON.stringify([sort, todo, topicId]);
    let start = 0;
    if (p.get('continuationToken')) {
      const [offset, of] = p.get('continuationToken').split('|');
      if (of !== bound) return send(res, 400, { error: 'invalid-continuation-token', message: 'The continuation token is not valid.' });
      start = Number(offset);
    }
    const linked = topicId === null ? null : new Set(state.topics.find((t) => t.id === topicId)?.itemIds ?? []);
    const all = state.learnings.filter((l) => !linked || l.sources.some((s) => linked.has(s.itemId)));
    const rows = all.filter((l) => todo === 'false' || !l.done).map(learningShape).sort((a, b) =>
      (sort === 'heard' ? b.sources - a.sources || b.links - a.links : 0) || b.createdAt.localeCompare(a.createdAt) || (a.id < b.id ? -1 : 1));
    return send(res, 200, {
      learnings: rows.slice(start, start + 50), total: all.length, done: all.filter((l) => l.done).length,
      links: new Set(all.flatMap((l) => l.sources.map((s) => s.itemId))).size,
      continuationToken: rows.length > start + 50 ? `${start + 50}|${bound}` : null,
    });
  }

  function learningsApi(req, res, url, body) {
    const [, , , id, action] = url.pathname.split('/');
    if (state.learningFailures > 0) { state.learningFailures--; return send(res, 500, { error: 'server-error', message: 'Test failure.' }); }
    if (req.method === 'GET' && !id) return learningList(res, url.searchParams);
    const invalid = () => send(res, 400, { error: 'invalid-body', message: 'The body is not valid.' });
    const notFound = () => send(res, 404, { error: 'not-found', message: 'No learning with this id.' });
    if (req.method === 'PATCH' && typeof body?.done !== 'boolean') return invalid();
    if (action === 'split' && typeof body?.itemId !== 'string') return invalid();
    if (action === 'answer' && (typeof body?.otherId !== 'string' || typeof body?.same !== 'boolean' || body.otherId === id)) return invalid();
    const learning = state.learnings.find((l) => l.id === id);
    if (!learning) return notFound();
    if (req.method === 'GET' && !action) {
      const { sources, links, ...shape } = learningShape(learning);
      return send(res, 200, { ...shape, links, sources: learning.sources.map(({ why, ...s }) => s), asks: learning.asks.slice(0, 5) });
    }
    if (req.method === 'PATCH' && !action) {
      learning.done = body.done;
      return send(res, 200, learningShape(learning));
    }
    if (req.method === 'POST' && action === 'split') {
      const source = learning.sources.find((s) => s.itemId === body.itemId);
      if (!source) return notFound();
      if (learning.sources.length === 1) return send(res, 409, { error: 'last-source', message: 'The item is the only source.' });
      learning.sources.splice(learning.sources.indexOf(source), 1);
      if (source.original) Object.assign(learning.sources[0], { original: true });
      Object.assign(learning, { text: learning.sources[0].text, why: learning.sources[0].why });
      const split = { id: `l${Date.parse(now())}`, text: source.text, why: source.why, how: null, done: false, createdAt: now(), sources: [{ ...source, original: true, about: null }], asks: [] };
      state.learnings.push(split);
      return send(res, 200, { id: split.id });
    }
    if (req.method === 'POST' && action === 'answer') {
      const other = state.learnings.find((l) => l.id === body.otherId);
      if (!other) return notFound();
      dropAsks(learning.id, other.id);
      if (body.same) {
        const had = new Set(learning.sources.map((s) => s.itemId));
        learning.sources.push(...other.sources.filter((s) => !had.has(s.itemId)).map((s) => ({ ...s, original: false })));
        learning.done &&= other.done;
        state.learnings.splice(state.learnings.indexOf(other), 1);
        for (const l of state.learnings) l.asks = l.asks.filter((q) => q.id !== other.id);
      }
      return send(res, 200, { id: learning.id });
    }
    return send(res, 404, { error: 'not-found', message: 'No route.' });
  }

  // Contract v11 asks, newest first. A new ask stays pending until a test changes it with `answerAsk`.
  function newAsk(res, question) {
    const ask = { id: `a${state.asks.length + 1}`, question, status: 'pending', answer: null, citations: [], evidence: null, createdAt: now(), answeredAt: null, error: null };
    state.asks.unshift(ask);
    return send(res, 202, ask);
  }

  function asksApi(req, res, url, body) {
    const [, , , id, action] = url.pathname.split('/');
    const ask = state.asks.find((a) => a.id === id);
    if (req.method === 'GET' && !id) return send(res, 200, { items: state.asks.slice(0, 20), continuationToken: null });
    if (req.method === 'POST' && !id) {
      const question = typeof body?.question === 'string' ? body.question.trim() : '';
      if (!question || question.length > 500) return send(res, 400, { error: 'invalid-question', message: 'question must be 1 to 500 characters.' });
      return newAsk(res, question);
    }
    if (!ask) return send(res, 404, { error: 'not-found', message: 'No such ask.' });
    if (req.method === 'GET' && !action) return send(res, 200, ask);
    if (req.method === 'POST' && action === 'rerun') return newAsk(res, ask.question);
    return send(res, 404, { error: 'not-found', message: 'No route.' });
  }

  /** Answers an ask of `state.asks`; `push` the `ask` message to tell the page. */
  function answerAsk(id, { answer, citations } = ASK_FIXTURE) {
    Object.assign(state.asks.find((a) => a.id === id), { status: 'answered', answer, citations, evidence: state.recall, answeredAt: now() });
  }

  // Contract v29, "Logins of a user".
  function loginsApi(req, res, url) {
    if (!state.loginsServed) return send(res, 404);
    if (state.loginsFail) return send(res, state.loginsFail, { error: 'test-failure', message: 'Test failure.' });
    const error = (status, code, message) => send(res, status, { error: code, message });
    const ok = (status, body) => send(res, status, body, 'application/json', { 'cache-control': 'no-store' });
    const name = url.pathname.slice('/api/logins/'.length);
    if (state.staleSignIn && req.method !== 'GET' && !(req.method === 'DELETE' && name === 'merge')) {
      return error(403, 'sign-in-again', 'To change how you sign in, first sign in again.');
    }
    if (req.method === 'GET' && url.pathname === '/api/logins') {
      const works = (other) => state.logins.some((l) => l !== other && state.providers.includes(l.provider));
      return ok(200, {
        logins: state.logins.map((l) => ({ ...l, removable: works(l) })),
        available: state.providers.filter((p) => !state.logins.some((l) => l.provider === p)).sort(),
      });
    }
    if (name === 'merge') {
      const offer = state.loginOffer;
      if (req.method === 'DELETE') {
        state.loginOffer = null;
        return ok(204);
      }
      if (offer === 'not-allowed') return error(409, 'not-allowed', 'That user cannot be merged.');
      if (!offer) return error(404, 'no-offer', 'There is no offer to merge.');
      if (req.method === 'GET') return state.offerFails ? send(res, state.offerFails) : ok(200, offer);
      if (state.mergeFails) return send(res, 500);
      state.loginOffer = null;
      // Like the host: the login of the other user is the caller's now, and their links are too.
      state.logins.push({ provider: offer.provider, name: offer.name, addedAt: now(), current: false });
      seed(state.otherItems);
      return ok(200, { items: offer.items });
    }
    if (req.method === 'POST') {
      if (!state.providers.includes(name)) return error(404, 'not-found', 'This provider is not on.');
      if (state.logins.some((l) => l.provider === name)) return error(409, 'has-provider', 'You have a login of this provider.');
      state.loginTicket = `ticket-${name}`;
      state.loginOffer = null;
      return ok(200, { url: `/.auth/login/${name}?add=${state.loginTicket}` });
    }
    const login = state.logins.find((l) => l.provider === name);
    if (!login) return error(404, 'not-found', 'You have no login of this provider.');
    if (!state.logins.some((l) => l !== login && state.providers.includes(l.provider))) return error(409, 'last-login', 'This is your last login that works.');
    state.logins.splice(state.logins.indexOf(login), 1);
    // Like the host: the next request of a removed login is refused.
    if (login.current) state.forbidden = true;
    return ok(204);
  }

  // The return of a sign-in that adds a login: it changes no session.
  function addLogin(res, url) {
    const provider = url.pathname.slice('/.auth/login/'.length);
    const ticket = url.searchParams.get('add');
    // A list of results is used one by one.
    const next = () => (Array.isArray(state.addResult) ? state.addResult.shift() : state.addResult);
    const result = state.auth && ticket && ticket === state.loginTicket && ticket === `ticket-${provider}` ? next() : 'expired';
    if (result !== 'expired') state.loginTicket = null;
    if (result === 'added') state.logins.push({ provider, name: state.addName, addedAt: now(), current: false });
    return send(res, 302, '', 'text/plain', { location: `/settings.html?login=${result}#logins` });
  }

  // Contract v14 users, for the signed-in admin (`state.admin`). `state.githubLogins`: login -> numeric id.
  function usersApi(req, res, url, body) {
    if (!state.admin) return send(res, 403);
    const [, , , provider, userId] = url.pathname.split('/').map(decodeURIComponent);
    if (req.method === 'GET' && !provider) return send(res, 200, { users: state.users });
    if (state.userFailures > 0) { state.userFailures--; return send(res, 500, { error: 'server-error', message: 'Test failure.' }); }
    if (req.method === 'POST' && !provider) {
      const id = Object.hasOwn(state.githubLogins, body?.login) ? state.githubLogins[body.login] : null;
      if (!id) return send(res, 404, { error: 'unknown-login', message: 'GitHub has no user with this login.' });
      const known = state.users.find((u) => u.provider === 'github' && u.userId === id);
      if (known) {
        if (['requested', 'declined'].includes(known.status)) known.status = 'active';
        return send(res, 200, known);
      }
      const user = { provider: 'github', userId: id, login: body.login, name: null, role: 'user', status: 'active', createdAt: now(), isMe: false };
      state.users.push(user);
      return send(res, 201, user);
    }
    const user = state.users.find((u) => u.provider === provider && u.userId === userId);
    if (!user) return send(res, 404, { error: 'not-found', message: 'No such user.' });
    const change = req.method === 'DELETE' ? { status: 'deleted' } : body;
    const admins = state.users.filter((u) => u.role === 'admin' && u.status === 'active');
    if (admins.length === 1 && admins[0] === user && (change.role === 'user' || (change.status && change.status !== 'active'))) {
      return send(res, 409, { error: 'last-admin', message: 'The last admin cannot be changed.' });
    }
    if (req.method === 'DELETE') {
      state.users.splice(state.users.indexOf(user), 1);
      return send(res, 204);
    }
    Object.assign(user, change);
    return send(res, 200, user);
  }

  async function api(req, res, url, body) {
    if (state.forbidden) return send(res, 403);
    if (state.signedOut || !state.auth || (state.requireCookie && !hasLoginCookie(req))) return send(res, 401);
    const id = decodeURIComponent(url.pathname.split('/')[3] ?? '');
    if (url.pathname === '/api/users' || url.pathname.startsWith('/api/users/')) return usersApi(req, res, url, body);
    if (['/api/settings', '/api/settings/check', '/api/settings/public-check'].includes(url.pathname)) return settingsApi(req, res, url, body);
    if (url.pathname === '/api/settings/onedrive' || url.pathname.startsWith('/api/settings/onedrive/')) return oneDriveApi(req, res, url);
    if (url.pathname === '/api/update') return updateApi(req, res);
    if (url.pathname === '/api/logins' || url.pathname.startsWith('/api/logins/')) {
      await state.loginsGate; // a test can hold the answer back
      return loginsApi(req, res, url);
    }
    if (url.pathname === '/api/export' || url.pathname === '/api/export/file') return exportApi(req, res, url, body);
    if (!state.tokensServed && url.pathname.startsWith('/api/tokens')) return send(res, 404, { error: 'not-found', message: 'No route.' }); // Cosmos/Functions host (D47)
    if (url.pathname === '/api/tokens' && req.method === 'GET') return send(res, 200, { tokens: state.tokens.map(({ secret, ...t }) => t) });
    if (url.pathname === '/api/tokens' && req.method === 'POST') {
      const at = now();
      const token = { id: `t${state.tokens.length + 1}`, name: body.name, createdAt: at, expiresAt: new Date(Date.parse(at) + 90 * 864e5).toISOString(), lastUsedAt: null, revokedAt: null };
      state.tokens.push({ ...token, secret: `sqp_mock${token.id}` });
      return send(res, 201, { ...token, lastUsedAt: undefined, revokedAt: undefined, token: `sqp_mock${token.id}` });
    }
    if (url.pathname.startsWith('/api/tokens/') && req.method === 'DELETE') {
      const token = state.tokens.find((t) => t.id === id);
      if (!token) return send(res, 404, { error: 'not-found', message: 'No token.' });
      token.revokedAt ??= now();
      return send(res, 204);
    }
    // Contract v7 topics. A topic is { id, name, kind, state, description, digest, pendingDigest, itemIds, entities }; a press of the button builds `pendingDigest` after `digestMs`.
    if (req.method === 'GET' && url.pathname === '/api/topics') {
      const topics = state.topics.map((t) => ({
        ...(state.researchServed ? researchIds(t.id) : {}),
        id: t.id, name: t.name, kind: t.kind ?? 'topic', state: t.state ?? 'active', itemCount: t.itemIds.length,
        lastItemAt: t.itemIds.map((i) => state.items.get(i)?.capturedAt).filter(Boolean).sort().at(-1) ?? null, digestPreview: t.digest?.slice(0, 200) ?? null,
      }));
      return send(res, 200, { topics, digestRun: state.digestRun && { id: state.digestRun.id, status: state.digestRun.status } });
    }
    // Contract v45. `entityItemsServed: false`: a server without the route. `entityItemsFailures`: how many of the next requests fail.
    const itemsOf = /^\/api\/topics\/([^/]+)\/entities\/([^/]+)\/items$/.exec(url.pathname);
    if (req.method === 'GET' && itemsOf) {
      if (!state.entityItemsServed) return send(res, 404, { error: 'not-found', message: 'No route.' });
      if (state.entityItemsFailures > 0) {
        state.entityItemsFailures--;
        return send(res, 500, { error: 'mock', message: 'Failed.' });
      }
      const [topicId, entityId] = itemsOf.slice(1).map(decodeURIComponent);
      const t = state.topics.find((x) => x.id === topicId);
      const entry = Object.values(t?.entities ?? {}).flat().find((x) => x.id === entityId);
      if (!entry) return send(res, 404, { error: 'not-found', message: 'No such topic or entity.' });
      const all = t.itemIds.filter((i) => state.items.has(i) && entry.itemIds.includes(i)).reverse();
      const from = Number(url.searchParams.get('continuationToken') ?? 0);
      const to = from + Number(url.searchParams.get('limit') ?? 20);
      const items = all.slice(from, to).map((i) => ({ id: i, title: state.items.get(i).title ?? state.items.get(i).url, url: state.items.get(i).url, capturedAt: state.items.get(i).capturedAt }));
      return send(res, 200, { items, itemCount: all.length, continuationToken: to < all.length ? String(to) : null });
    }
    const entitiesOf = /^\/api\/topics\/([^/]+)\/entities$/.exec(url.pathname);
    if (req.method === 'GET' && entitiesOf) {
      if (state.moreFails) return send(res, 500, { error: 'mock', message: 'Failed.' });
      const t = state.topics.find((x) => x.id === decodeURIComponent(entitiesOf[1]));
      if (!t) return send(res, 404, { error: 'not-found', message: 'No such topic.' });
      const all = [...(t.entities?.[url.searchParams.get('type')] ?? [])].sort((a, b) => (a.name.toLowerCase() < b.name.toLowerCase() ? -1 : 1));
      const from = Number(url.searchParams.get('continuationToken') ?? 0);
      const to = from + Number(url.searchParams.get('limit') ?? 50);
      return send(res, 200, { entities: all.slice(from, to).map(partEntry), entityCount: all.length, continuationToken: to < all.length ? String(to) : null });
    }
    if (req.method === 'GET' && url.pathname.startsWith('/api/topics/') && id !== 'digest') {
      const t = state.topics.find((x) => x.id === id);
      if (!t) return send(res, 404, { error: 'not-found', message: 'No such topic.' });
      const items = t.itemIds.filter((i) => state.items.has(i)).map((i) => ({ id: i, title: state.items.get(i).title ?? state.items.get(i).url, url: state.items.get(i).url, capturedAt: state.items.get(i).capturedAt }));
      const detail = { ...(state.researchServed ? researchIds(t.id) : {}), id: t.id, name: t.name, kind: t.kind ?? 'topic', state: t.state ?? 'active', description: t.description ?? null, digest: t.digest ?? null, items, entities: t.entities ?? {} };
      // Contract v44 parts. `topicParts: false` is a server of an earlier release, which ignores the query.
      const limit = Number(url.searchParams.get('limit'));
      if (!limit || state.topicParts === false) return send(res, 200, detail);
      const before = Number(url.searchParams.get('continuationToken') ?? items.length);
      const from = Math.max(0, before - limit);
      const first = !url.searchParams.has('continuationToken');
      if (!first && state.moreFails) return send(res, 500, { error: 'mock', message: 'Failed.' });
      const types = first ? Object.entries(detail.entities) : [];
      return send(res, 200, {
        ...detail, items: items.slice(from, before).reverse(), itemCount: items.length, continuationToken: from > 0 ? String(from) : null,
        entities: Object.fromEntries(types.map(([type, all]) => [type, (from > 0 && all.length > 20 ? [...all].sort((a, b) => b.itemIds.length - a.itemIds.length).slice(0, 20) : all).map(from > 0 ? partEntry : wholeEntry)])),
        entityCounts: Object.fromEntries(types.map(([type, all]) => [type, all.length])),
      });
    }
    if (req.method === 'POST' && url.pathname === '/api/topics/digest') {
      if (!['requested', 'running'].includes(state.digestRun?.status)) {
        const run = { id: `run${Date.now()}`, status: 'requested' };
        state.digestRun = run;
        setTimeout(() => {
          for (const t of state.topics) t.digest = t.pendingDigest ?? t.digest;
          run.status = 'done';
        }, state.digestMs);
      }
      return send(res, 202, { runId: state.digestRun.id, status: state.digestRun.status });
    }
    if (state.researchServed && (url.pathname === '/api/research' || url.pathname.startsWith('/api/research/'))) return researchApi(req, res, url, body);
    // Contract v9 recall: a query that names "kleppmann" finds the fixture, any other query finds nothing.
    if (req.method === 'GET' && url.pathname === '/api/recall') {
      const q = url.searchParams.get('q') ?? '';
      if (!q.trim() || q.length > 200) return send(res, 400, { error: 'invalid-query', message: 'q must be 1 to 200 characters.' });
      const hit = q.toLowerCase().includes('kleppmann');
      return send(res, 200, { query: q, ...(hit ? state.recall : { items: [], claims: [], entities: [], topics: [] }) });
    }
    if (url.pathname === '/api/asks' || url.pathname.startsWith('/api/asks/')) return asksApi(req, res, url, body);
    if (url.pathname === '/api/learnings' || url.pathname.startsWith('/api/learnings/')) return learningsApi(req, res, url, body);
    if (req.method === 'GET' && url.pathname === '/api/queue') return queuePage(res, url.searchParams);
    if (req.method === 'POST' && id && url.pathname.endsWith('/queue')) {
      if (!state.items.has(id)) return send(res, 404, { error: 'not-found', message: 'No such item.' });
      const entry = state.queue.get(id);
      if (entry) entry.done = false;
      else seedQueue([{ id }]);
      return send(res, 204);
    }
    if (req.method === 'POST' && id && url.pathname.endsWith('/done')) {
      if (state.queueFailures > 0) { state.queueFailures--; return send(res, 500, { error: 'server-error', message: 'Test failure.' }); }
      const entry = state.queue.get(id);
      if (!entry || entry.done) return send(res, 404, { error: 'not-found', message: 'No unread entry.' });
      entry.done = true;
      return send(res, 204);
    }
    if (req.method === 'GET' && url.pathname === '/api/tags') {
      await state.tagsGate; // a test can hold the tag list back
      return send(res, 200, { tags: tagList() });
    }
    if (req.method === 'GET' && url.pathname === '/api/captures/counts') {
      const items = listItems(url.searchParams);
      if (items.invalid) return send(res, 400, { error: 'invalid-filter', message: items.invalid });
      const p = url.searchParams;
      return send(res, 200, {
        total: byFacet(byFacet(items, p, 'status'), p, 'sourceType').length,
        status: tally(byFacet(items, p, 'sourceType'), 'status'),
        sourceType: tally(byFacet(items, p, 'status'), 'sourceType'),
      });
    }
    if (req.method === 'GET' && url.pathname === '/api/captures') {
      if (state.listFailures > 0) { state.listFailures--; return send(res, 500, { error: 'server-error', message: 'Test failure.' }); }
      const p = url.searchParams;
      const size = p.has('pageSize') ? Number(p.get('pageSize')) : 50;
      if (!Number.isInteger(size) || size < 1) return send(res, 400, { error: 'invalid-page-size', message: 'pageSize must be a number of at least 1.' });
      const token = p.get('continuationToken');
      const start = token === null ? 0 : /^offset:(\d+)$/.exec(token)?.[1];
      if (start === undefined) return send(res, 400, { error: 'invalid-continuation-token', message: 'The continuation token is not valid.' });
      const items = listItems(p);
      if (items.invalid) return send(res, 400, { error: 'invalid-filter', message: items.invalid });
      const via = p.get('via');
      const overview = via !== null || p.get('view') === 'overview';
      const folding = overview && !via && ['q', 'status', 'sourceType', 'tag', 'untagged', 'archived'].every((name) => !p.get(name) || p.get(name) === 'false');
      const posts = new Set([...state.items.values()].filter((i) => i.archivedAt === null).map((i) => i.id));
      const matches = byFacet(byFacet(items, p, 'status'), p, 'sourceType');
      const rows = (via ? findsOf(via).filter((f) => matches.includes(f)) : matches)
        .filter((i) => !folding || !(i.client === 'squirrel/found' && posts.has(i.foundVia?.id)));
      const end = Number(start) + Math.min(size, 100);
      return send(res, 200, { items: rows.slice(Number(start), end).map((i) => (overview ? overviewEntry(i, folding) : listItem(i))), continuationToken: end < rows.length ? `offset:${end}` : null });
    }
    if (req.method === 'POST' && url.pathname === '/api/captures') {
      if (state.items.has(body.id)) return send(res, 200, { id: body.id, status: 'captured' });
      const at = now();
      if (body.queue !== false) state.queue.set(body.id, { queuedAt: at, estimate: null, done: false });
      const { queue, ...fields } = body;
      seed([{ ...fields, url: body.url ?? /https?:\/\/\S+/.exec(`${body.text} ${body.title}`)?.[0], tags: body.schemaVersion === 2 ? body.tags ?? [] : [], receivedAt: at, updatedAt: at, capturedAt: body.capturedAt }]);
      return send(res, 201, { id: body.id, status: 'captured' });
    }
    const item = state.items.get(id);
    if (req.method === 'GET' && id && url.pathname.endsWith('/text')) {
      if (state.textFailures > 0) { state.textFailures--; return send(res, 500, { error: 'server-error', message: 'Test failure.' }); }
      if (!item) return send(res, 404, { error: 'not-found', message: 'No such item.' });
      return hasText(item) ? send(res, 200, item.article) : send(res, 404, { error: 'no-text', message: 'The item has no text.' });
    }
    if (req.method === 'GET' && id && url.pathname.split('/').length === 4) {
      if (state.itemFailures > 0) { state.itemFailures--; return send(res, 500, { error: 'server-error', message: 'Test failure.' }); }
      for (const made of [...state.making]) {
        if (--made.reads > 0) continue;
        state.making.splice(state.making.indexOf(made), 1);
        made.thing.itemId = `made-${made.thing.name.toLowerCase().replaceAll(' ', '-')}`;
        Object.assign(made.thing, { pending: false, waits: null });
        seed([{ id: made.thing.itemId, url: made.thing.url, title: made.thing.name, status: 'summarised' }]);
      }
      return item ? send(res, 200, fullItem(item)) : send(res, 404, { error: 'not-found', message: 'No such item.' });
    }
    if (req.method === 'POST' && id && url.pathname.endsWith('/things/answer')) {
      if (state.answerFailure) return send(res, state.answerFailure, { error: 'test-failure', message: 'Test failure.' });
      const thing = item?.things?.find((t) => t.status === 'guess' && t.url === body.url && t.kind === body.kind && t.name === body.name);
      if (!item) return send(res, 404, { error: 'not-found', message: 'No such item.' });
      if (!thing) return send(res, 409, { error: 'no-guess', message: 'The item has no such guess.' });
      if (body.answer === 'yes') {
        Object.assign(thing, { status: 'confirmed', pending: true, waits: null });
        state.making.push({ thing, reads: 2 });
      } else {
        Object.assign(thing, { status: 'none', url: null, title: null });
      }
      return send(res, 200, item);
    }
    if (req.method === 'POST' && id && url.pathname.endsWith('/reprocess')) {
      return item ? send(res, 202, { id, status: 'captured', fromStep: body.fromStep }) : send(res, 404, { error: 'not-found', message: 'No such item.' });
    }
    if (req.method === 'PATCH' && id) {
      if (!item) return send(res, 404, { error: 'not-found', message: 'No such item.' });
      if ('note' in body) item.note = body.note;
      if ('tags' in body) item.tags = normalizeTags(body.tags);
      if ('archived' in body) item.archivedAt = body.archived ? item.archivedAt ?? now() : null;
      if (body.archived && state.queue.has(id)) state.queue.get(id).done = true;
      item.updatedAt = now();
      return send(res, 200, listItem(item));
    }
    if (req.method === 'DELETE' && id) {
      if (!item) return send(res, 404, { error: 'not-found', message: 'No such item.' });
      state.items.delete(id);
      state.queue.delete(id);
      return send(res, 204);
    }
    return send(res, 404, { error: 'not-found', message: 'No route.' });
  }

  function researchIds(topicId) {
    const own = state.research.filter((r) => r.topicId === topicId);
    const running = own.find((r) => !r.stopped)?.id ?? null;
    return { researchId: running, stoppedResearchId: running ? null : own[0]?.id ?? null };
  }

  // Contract v18 research: start, read and change. A research has the research shape of the contract.
  function researchApi(req, res, url, body) {
    const refuse = (status, error) => send(res, status, { error, message: 'Refused by the mock.' });
    const [, , , id, part, messageId, verb] = url.pathname.split('/');
    if (part) return researchChatApi(req, res, { id, part, messageId, verb }, body, refuse);
    if (req.method === 'GET' && id) {
      if (state.researchFailures > 0) { state.researchFailures--; return refuse(500, 'server-error'); }
      const found = state.research.find((r) => r.id === id);
      return found ? send(res, 200, found) : refuse(404, 'not-found');
    }
    if (req.method === 'PATCH' && id) {
      const found = state.research.find((r) => r.id === id);
      if (!found) return refuse(404, 'not-found');
      if (body.question !== undefined && body.question !== found.question) Object.assign(found, { question: body.question.trim(), status: 'pending' });
      if (body.stopped === false && found.stopped && state.research.filter((r) => !r.stopped).length >= 10) return refuse(409, 'too-many-research');
      if (body.stopped !== undefined) Object.assign(found, { stopped: body.stopped, status: body.stopped ? 'ready' : 'pending' });
      if (body.web !== undefined && state.webServed) Object.assign(found, { web: body.web, nextLookAt: body.web ? now() : null });
      if (body.web === false || body.stopped) for (const open of found.questions) if (open.state === 'looking') open.state = 'open';
      return send(res, 200, found);
    }
    if (req.method !== 'POST' || id) return refuse(404, 'not-found');
    const question = typeof body?.question === 'string' ? body.question.replaceAll('\0', '').trim() : null;
    if (question === null) return refuse(400, 'invalid-body');
    if (!question || question.length > 500) return refuse(400, 'invalid-question');
    let topic = body.topicId ? state.topics.find((t) => t.id === body.topicId) : null;
    if (body.topicId && !topic) return refuse(404, 'not-found');
    const running = state.research.filter((r) => !r.stopped);
    if (topic && running.some((r) => r.topicId === topic.id)) return refuse(409, 'research-exists');
    if (running.length >= 10) return refuse(409, 'too-many-research');
    if (!topic) {
      topic = { id: `topic${state.topics.length + 1}`, name: question.replace(/\?+$/, ''), itemIds: [] };
      state.topics.push(topic);
    }
    topic.state = 'active';
    const web = body.web ?? true;
    const research = { id: `research${state.research.length + 1}`, topicId: topic.id, name: topic.name, question, status: 'pending', stopped: false, answer: null, citations: [], findings: [], questions: [], sources: [], updatedAt: null, error: null, ...(state.webServed ? { web, nextLookAt: web ? now() : null, suggestions: [] } : {}) };
    state.research.push(research);
    return send(res, 202, research);
  }

  // Contract v18 chat: the messages of a research, "keep" and the open list. A test answers a message by writing into
  // state.messages; `researchId` is internal to the mock.
  function researchChatApi(req, res, { id, part, messageId, verb }, body, refuse) {
    const research = state.research.find((r) => r.id === id);
    if (!research) return refuse(404, 'not-found');
    const shape = ({ researchId, ...message }) => message;
    const clean = (value) => (typeof value === 'string' ? value.replaceAll('\0', '').trim() : null);
    const invalid = (value) => (value === null ? 'invalid-body' : !value || value.length > 500 ? 'invalid-question' : null);
    if (part === 'messages' && !messageId) {
      const own = state.messages.filter((m) => m.researchId === id);
      if (req.method === 'GET') {
        if (state.messageReadFailures > 0) { state.messageReadFailures--; return refuse(500, 'server-error'); }
        return send(res, 200, { messages: own.slice(-200).map(shape) });
      }
      if (state.messageFailures > 0) { state.messageFailures--; return refuse(500, 'server-error'); }
      const question = clean(body?.question);
      if (invalid(question)) return refuse(400, invalid(question));
      if (research.stopped) return refuse(409, 'research-stopped');
      const message = { researchId: id, id: `m${state.messages.length + 1}`, question, status: 'pending', answer: null, citations: [], answered: null, keptFindingId: null, createdAt: now(), error: null };
      state.messages.push(message);
      return send(res, 202, shape(message));
    }
    if (part === 'messages' && verb === 'keep' && req.method === 'POST') {
      const message = state.messages.find((m) => m.researchId === id && m.id === messageId);
      if (!message) return refuse(404, 'not-found');
      if (state.keepFailures > 0) { state.keepFailures--; return refuse(500, 'server-error'); }
      if (message.status !== 'answered' || !message.answered) return refuse(409, 'nothing-to-keep');
      message.keptFindingId ??= `kept-${message.id}`;
      let finding = research.findings.find((f) => f.id === message.keptFindingId);
      if (!finding) {
        finding = { id: message.keptFindingId, text: message.answer, citations: message.citations, kind: message.citations.length > 1 ? 'agree' : 'one-source', origin: 'chat' };
        research.findings.push(finding);
      }
      if (state.keepDelay > 0) return void setTimeout(() => send(res, 200, finding), state.keepDelay);
      return send(res, 200, finding);
    }
    if (part === 'questions' && !messageId && req.method === 'POST') {
      const text = clean(body?.text);
      if (invalid(text)) return refuse(400, invalid(text));
      if (state.openListFailures > 0) { state.openListFailures--; return refuse(409, 'too-many-questions'); }
      if (research.questions.filter((q) => q.origin === 'user').length >= 20) return refuse(409, 'too-many-questions');
      const open = { id: `q-${research.questions.length + 1}`, text, origin: 'user', ...(state.webServed ? { state: 'open' } : {}) };
      research.questions.push(open);
      return send(res, 201, open);
    }
    // Contract v19: "Look" leaves the question in `looking`; a test ends the look by changing the research.
    if (part === 'questions' && verb === 'look' && req.method === 'POST' && state.webServed) {
      const open = research.questions.find((q) => q.id === messageId);
      if (!open) return refuse(404, 'not-found');
      if (state.lookRefusal) {
        const [status, error, extra] = state.lookRefusal;
        return send(res, status, { error, message: 'Refused by the mock.', ...extra });
      }
      open.state = 'looking';
      return send(res, 202, open);
    }
    if (part === 'suggestions' && (verb === 'keep' || verb === 'skip') && req.method === 'POST' && state.webServed) {
      if (state.sourceFailures > 0) { state.sourceFailures--; return refuse(500, 'server-error'); }
      const found = research.suggestions?.find((x) => x.id === messageId);
      if (!found) return refuse(404, 'not-found');
      research.suggestions = research.suggestions.filter((x) => x !== found);
      if (verb === 'skip') return send(res, 204);
      const item = { id: `kept-${found.id}`, url: found.url, title: found.title, status: 'captured', tags: [], capturedAt: now() };
      seed([item]);
      research.sources.push({ id: item.id, title: item.title, url: item.url, sourceType: 'web', capturedAt: item.capturedAt, summary: null });
      return send(res, 200, { itemId: item.id });
    }
    return refuse(404, 'not-found');
  }

  function control(res, url) {
    switch (url.pathname) {
      case '/__mock/blank': return send(res, 200, '<!doctype html><title>blank</title>', 'text/html');
      case '/__mock/login':
        res.setHeader('set-cookie', 'squirrel.auth=ok; Path=/; HttpOnly; Secure; SameSite=Lax');
        return send(res, 200, '<!doctype html><title>logged in</title>', 'text/html');
      case '/__mock/article': return send(res, 200, ARTICLE, 'text/html');
      default: return send(res, 404);
    }
  }

  async function staticFile(res, url) {
    const path = normalize(join(ROOT, url.pathname === '/' ? 'index.html' : url.pathname));
    if (!path.startsWith(ROOT)) return send(res, 403);
    try {
      const data = await readFile(path);
      res.writeHead(200, { 'content-type': TYPES[extname(path)] ?? 'application/octet-stream', 'cache-control': 'no-store' });
      return res.end(data);
    } catch {
      return send(res, 404);
    }
  }

  const server = createServer(async (req, res) => {
    const url = new URL(req.url, 'http://localhost');
    if (Date.now() < state.awayUntil && (url.pathname === '/api/export' || url.pathname === '/setup/import')) return req.socket.destroy();
    if (url.pathname === '/api/update' && Date.now() >= state.updateAwayFrom && Date.now() < state.updateAwayUntil) return req.socket.destroy();
    // An upload that stops on the way.
    if (state.setup?.uploadStops && url.pathname === '/setup/import/file') return void req.once('data', () => req.socket.destroy());
    const chunks = [];
    for await (const chunk of req) chunks.push(chunk);
    if (LATE_MS) await new Promise((resolve) => { setTimeout(resolve, LATE_MS); });
    const raw = Buffer.concat(chunks).toString('utf8');
    let body = null;
    try { body = raw ? JSON.parse(raw) : null; } catch { body = raw; }

    if (url.pathname.startsWith('/api/')) {
      // "Offline": the connection drops, so fetch() in the page rejects like it does without a network.
      if (state.offline) return req.socket.destroy();
      state.requests.push({ method: req.method, path: url.pathname, query: url.search, body, cookie: hasLoginCookie(req), origin: req.headers.origin ?? null });
      if (state.postDelay && req.method === 'POST' && url.pathname === '/api/captures') await new Promise((r) => setTimeout(r, state.postDelay)); // slow network
      return api(req, res, url, body);
    }
    if (url.pathname === '/setup/public-check/admin') {
      if (state.proxyChange?.state === 'pending') state.proxyChange.state = 'kept';
      return send(res, 200, '<!doctype html><title>Squirrel: public check</title>', 'text/html');
    }
    if (url.pathname === '/setup' || url.pathname.startsWith('/setup/')) {
      if (!state.setup) return send(res, 404);
      if (url.pathname === '/setup') return staticFile(res, new URL('/setup.html', url));
      state.requests.push({ method: req.method, path: url.pathname, query: url.search, body });
      return setupApi(req, res, url, body);
    }
    if (state.artDown && url.pathname.startsWith('/art/')) return req.socket.destroy();
    if (state.artDelayMs && url.pathname.endsWith('/holding.webp')) await new Promise((resolve) => { setTimeout(resolve, state.artDelayMs); });
    if (url.pathname === '/health') {
      const down = Date.now() >= state.downFrom && Date.now() < state.downUntil;
      return send(res, down ? 503 : 200, { status: down ? 'unhealthy' : 'healthy' });
    }
    if (url.pathname === '/.auth/me') {
      const signedIn = !state.signedOut && state.auth && (!state.requireCookie || hasLoginCookie(req));
      return send(res, 200, { clientPrincipal: signedIn ? { identityProvider: 'github', userId: state.userId, userDetails: 'tester', userRoles: state.admin ? ['authenticated', 'admin'] : ['authenticated'] } : null });
    }
    if (url.pathname === '/.auth/providers') return send(res, 200, { providers: state.providers });
    if (url.pathname.startsWith('/.auth/login/') && url.searchParams.has('add')) return addLogin(res, url);
    if (url.pathname === '/.auth/logout' && req.method === 'POST') {
      state.signedOut = true;
      return send(res, 302, '', 'text/plain', { location: '/' });
    }
    if (url.pathname.startsWith('/.auth/login/')) { // like the host: sign in, then go back to post_login_redirect_uri
      const provider = url.pathname.slice('/.auth/login/'.length);
      if (state.logins.some((l) => l.provider === provider)) {
        for (const l of state.logins) l.current = l.provider === provider;
        state.forbidden = false;
      }
      state.signedOut = false;
      state.staleSignIn = false;
      state.userId = state.nextUserId ?? state.userId;
      res.setHeader('set-cookie', 'squirrel.auth=ok; Path=/; HttpOnly; Secure; SameSite=Lax');
      return send(res, 302, '', 'text/plain', { location: url.searchParams.get('post_login_redirect_uri') ?? '/' });
    }
    if (url.pathname.startsWith('/__mock/')) return control(res, url);
    return staticFile(res, url);
  });

  // /api/live (contract: Live updates): a bare WebSocket server. `state.live` is false by default, so the poll watch runs at its fast delays; a test sets it to true to accept the upgrade.
  const sockets = new Set();
  server.on('upgrade', (req, socket) => {
    socket.on('error', () => {}); // a browser that ends can reset the connection, also after a rejected upgrade
    if (new URL(req.url, 'http://localhost').pathname !== '/api/live' || !state.live) return socket.end('HTTP/1.1 404 Not Found\r\n\r\n');
    const accept = createHash('sha1').update(`${req.headers['sec-websocket-key']}258EAFA5-E914-47DA-95CA-C5AB0DC85B11`).digest('base64');
    socket.write(`HTTP/1.1 101 Switching Protocols\r\nUpgrade: websocket\r\nConnection: Upgrade\r\nSec-WebSocket-Accept: ${accept}\r\n\r\n`);
    sockets.add(socket);
    socket.on('close', () => sockets.delete(socket));
  });
  function push(message) { // server to client text frame (payload under 64 KiB)
    const payload = Buffer.from(JSON.stringify(message));
    const head = payload.length < 126 ? Buffer.from([0x81, payload.length]) : Buffer.from([0x81, 126, payload.length >> 8, payload.length & 255]);
    for (const socket of sockets) socket.write(Buffer.concat([head, payload]));
  }

  return {
    state,
    seed,
    seedQueue,
    answerAsk,
    push,
    liveClients: () => sockets.size,
    async listen() {
      await new Promise((resolve) => server.listen(0, '127.0.0.1', resolve));
      return `http://127.0.0.1:${server.address().port}`;
    },
    close: () => new Promise((resolve) => { server.closeAllConnections(); server.close(resolve); }),
  };
}

const ARTICLE = `<!doctype html><html><head><title>Article tab title</title>
<meta property="og:title" content="An article about Rust">
<meta property="og:description" content="Why ownership matters.">
<meta property="og:image" content="/icons/icon-192.png">
<link rel="canonical" href="/__mock/article">
</head><body><p>Hello</p></body></html>`;

const hasLoginCookie = (req) => /(^|;\s*)squirrel\.auth=ok(;|$)/.test(req.headers.cookie ?? '');

function send(res, status, body, type = 'application/json', headers = {}) {
  if (body === undefined) {
    res.writeHead(status, headers);
    return res.end();
  }
  res.writeHead(status, { 'content-type': type, ...headers });
  return res.end(typeof body === 'string' ? body : JSON.stringify(body));
}

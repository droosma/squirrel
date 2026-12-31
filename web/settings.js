// Settings page: two lists of rows, one open at a time. Each row shows its state (lib/settings.js), and a row that needs
// the user comes first. The stored settings (capture contract v15) are one form per part; Check tests the values; Save checks, then waits for the restart.
// Row "Version" (capture contract v20): the release that runs, and the update to a newer one, followed over the restart.
// Row "People" (capture contract v14): requests on top, the list, add by GitHub name, role, block and
// delete. After every change the list is read again, so it shows what the server has. Text is set with textContent (D21).
// Row "Sign-in" (capture contract v29, v33): for every user. Add, merge and remove a login. An admin also sets up and
// changes the app of a provider there, in three steps (lib/app-panel.js).
// Row "Obsidian" (capture contract v28): for every user. An admin also sees that the server has no OneDrive.
// Row "Backup and move" (capture contract v21): one export of the whole server, followed until it is gone.
import { getPrincipal, getProviders, logoutForm, renderAuthLink, showAuthProblem, signInButtons, startServiceWorker } from './lib/page.js';
import { mountAir } from './lib/scene.js';
import {
  addUser, changeUser, deleteUser, displayName, failureText, isAdmin, isLastAdmin, LAST_ADMIN_REASON, listUsers,
  openRequests, setRequestCount,
} from './lib/users.js';
import {
  changedSettings, checkSettings, fieldValue, readSettings, saveSettings, SECRETS, STATUS_COMMAND,
  backfillText, stateText, tokenWarning, EXPORT_FILE_URL, passwordProblem, readExport, sentence, sizeText, startExport,
  followUpdate, readUpdate, startUpdate, versionView, followProxy, restartWait, updateOutcome, NO_ANSWER,
  addressState, claudeState, exportState as exportRow, mediaState, obsidianState, peopleState, signInState, versionState,
} from './lib/settings.js';
import { createStepList, failureSentences, progressLine, stepName, STILL_MS, whileAway } from './lib/update-steps.js';
import {
  canWrite, connectOneDrive, disconnectOneDrive, GUIDE_URL, needsSignIn, notesText, pollDelay, pollSignIn, readOneDrive,
  spelled, troubleAdvice, writeNotes, endText, followRun, heardText, leftText, SQUIRREL_NOTES,
} from './lib/onedrive.js';
import { squirrelArt } from './lib/squirrel.js';
import {
  acceptOffer, askAgainText, keepAdding, keepWanted, leaveOffer, markUsed, mergeFailure, offerGoneText, offerText, PROVIDER_NAMES, readLogins,
  readOffer, removeBlock, removeLogin, removeQuestion, returnText, SIGNED_IN_AGAIN, startLogin, takeAdding, takeWanted,
} from './lib/logins.js';
import { createAppPanel, emphasize } from './lib/app-panel.js';
import { keepFocus, WAITING_NOTE, whileRestarting } from './lib/restart-dialog.js';
import { accountsNote, ADDRESS_HINT, appExists } from './lib/signin.js';

const $ = (id) => document.getElementById(id);
const PROVIDERS = { github: 'GitHub', aad: 'Microsoft' };
const ADMIN_ONLY = 'Only an admin can open this';
const AGAIN_URL = '/settings.html?again=1#logins';
const UPDATING = 'squirrel.updating'; // sessionStorage: the version of the update that this tab follows
const UPDATE_VIEW = 'squirrel.updateView'; // sessionStorage: its last answer with a step
const RELOAD_MS = 2000; // long enough to read "Updated to"
const COPIED_MS = 2000;
const ICON = '<svg viewBox="0 0 24 24" width="20" height="20" fill="none" stroke="currentColor" stroke-width="2" stroke-linecap="round" stroke-linejoin="round" aria-hidden="true">';
const COPY_ICON = `${ICON}<rect x="9" y="9" width="11" height="11" rx="2"/><path d="M5 15V6a2 2 0 0 1 2-2h9"/></svg>`;
const CHECK_ICON = `${ICON}<path d="m4 12 5 5L20 6"/></svg>`;
let own = ''; // the name of this session
let hasLogins; // undefined until the server said
let settingsRead = false;
let noSettings = false; // a host without stored settings (D47)
let users = [];
let loadSeq = 0; // only the newest read of the list is shown
let settings = {}; // the last GET /api/settings
let proxyChange = null; // its last trial of the nginx address
let exportState = 'none';
let exportRead = false;
let exportRun = 0; // only the newest watch of the export goes on
let updateRun = 0; // only the newest watch of the update goes on
let admin = false;
let drive = null; // the last shape of GET /api/settings/onedrive
let driveLoaded; // the first read of OneDrive
let driveRun = 0; // only the newest answer about OneDrive is shown
let driveTimer;
let writing = null; // what the row shows of a writing
let logins = null; // the last answer of GET /api/logins
let loginsRead; // its first read
let loginsLoaded; // and what the return from a provider says after it
let me = ''; // provider:userId of this session
let oneDriveClientId = null;
let header; // the account menu, which can add a note to the page
let settingsDone;
const settingsReady = new Promise((resolve) => { settingsDone = resolve; });
const panels = new Map(); // provider -> its steps, made once so typed values stay
const openPanels = new Set();
const PROVIDER_ORDER = ['github', 'aad'];
const again = $('login-again'); // moves to the row of the pressed button
let asking = null; // { action, provider } while a new sign-in is asked for
let noted = null; // the provider, or 'offer', where `rowStatus` stands

const el = (tag, className, value) => {
  const node = document.createElement(tag);
  if (className) node.className = className;
  if (value !== undefined) node.textContent = value;
  return node;
};
const rowStatus = el('p', 'status');
rowStatus.id = 'login-row-result';
rowStatus.setAttribute('role', 'status');

// The state of a row is the name a screen reader hears after the name of the row.
const PROPER = /^(GitHub|Microsoft|OneDrive)/;

function setRow(id, { text = '', marked = false, act = false } = {}) {
  const row = $(id);
  const state = row.querySelector('.row-state');
  const name = row.querySelector('.row-name').textContent;
  state.textContent = text;
  state.classList.toggle('marked', marked);
  state.classList.toggle('act', act);
  row.toggleAttribute('data-marked', marked);
  const spoken = !text || PROPER.test(text) ? text : text[0].toLowerCase() + text.slice(1);
  row.querySelector('summary').setAttribute('aria-label', spoken ? `${name}, ${spoken}` : name);
  order(row.parentElement);
}

const places = new Map(); // the place of each row in the page as written

/** The rows that need the user come first. A list with an open row stays as it is, so nothing moves under the hand. */
function order(list) {
  const rows = [...list.children];
  if (rows.some((row) => row.open)) return;
  const sorted = [...rows].sort((a, b) => b.hasAttribute('data-marked') - a.hasAttribute('data-marked') || places.get(a) - places.get(b));
  if (sorted.every((row, i) => row === rows[i])) return;
  const focused = list.contains(document.activeElement) ? document.activeElement : null;
  list.append(...sorted);
  focused?.focus({ preventScroll: true });
}

function setUpRows() {
  for (const list of document.querySelectorAll('.group')) {
    [...list.children].forEach((row, i) => places.set(row, i));
    for (const row of list.children) row.addEventListener('toggle', () => order(list));
  }
  window.addEventListener('hashchange', openLinked);
}

/** `#<row>` and the return from a provider open their row and put the focus there. */
function openLinked() {
  const query = new URLSearchParams(location.search);
  const id = location.hash.slice(1) || (query.has('login') || query.has('again') ? 'logins' : '');
  const row = [...document.querySelectorAll('details.row')].find((r) => r.id === id);
  if (!row || row.closest('[hidden]')) return;
  row.open = true;
  row.querySelector('summary').focus();
}

function showRow(id, shown) {
  const row = $(id);
  row.hidden = !shown;
  const list = row.parentElement;
  list.parentElement.hidden = [...list.children].every((r) => r.hidden) || (list.parentElement.id === 'server' && !admin);
}

/** An icon that copies the text of `source`, to stand directly after it. */
function copyButton(name, source) {
  const button = el('button', 'secondary icon-button copy');
  button.type = 'button';
  button.setAttribute('aria-label', name);
  button.innerHTML = COPY_ICON; // a fixed string, not data (D21)
  const said = el('span', 'visually-hidden');
  said.setAttribute('role', 'status');
  let timer;
  button.addEventListener('click', async () => {
    clearTimeout(timer);
    try {
      await navigator.clipboard.writeText(source.textContent);
      button.innerHTML = CHECK_ICON;
      said.className = 'visually-hidden';
      said.textContent = 'Copied';
      timer = setTimeout(() => {
        button.innerHTML = COPY_ICON;
        said.textContent = '';
      }, COPIED_MS);
    } catch {
      getSelection().selectAllChildren(source);
      said.className = 'meta copy-failed';
      said.textContent = 'Select and copy it';
    }
  });
  return [button, said];
}

startServiceWorker();
mountAir(document.querySelector('header'));
start();

async function start() {
  header = renderAuthLink($('auth-link'));
  const principal = await getPrincipal();
  if (!principal) return showAuthProblem($('banner'));
  admin = isAdmin(principal);
  own = principal.userDetails ?? '';
  setUpRows();
  $('you').hidden = false;
  $('server').hidden = !admin;
  openLinked();
  setUpOneDrive();
  me = `${principal.identityProvider}:${principal.userId}`;
  setUpLogins();
  if (!admin) {
    settingsDone();
    return adminOnly();
  }
  await header; // its request count must not overwrite a newer one
  $('add-user').addEventListener('submit', add);
  setUpSettings();
  $('export-form').addEventListener('submit', makeExport);
  $('export-download').href = EXPORT_FILE_URL;
  watchExport();
  $('update-now').addEventListener('click', confirmUpdate);
  loadVersion();
  await Promise.all([load(), loadSettings()]);
}

async function adminOnly() {
  admin = false;
  $('server').hidden = true;
  if (hasLogins === false) showRow('logins', false);
  $('backfill').hidden = true;
  exportRun++;
  updateRun++;
  $('settings-status').textContent = '';
  if (drive) renderOneDrive();
  if (logins) renderLogins();
  await Promise.all([driveLoaded, loginsLoaded]);
  if (!$('onedrive').hidden || !$('logins').hidden) return setRequestCount(0);
  sayNothingForUser();
}

async function sayNothingForUser() {
  await loginsRead; // until then nobody knows whether this user has something here
  if (admin || !$('onedrive').hidden || !$('logins').hidden) return;
  $('settings-status').textContent = ADMIN_ONLY;
  $('settings-link')?.remove();
}

async function load() {
  const seq = ++loadSeq;
  const result = await listUsers();
  if (seq !== loadSeq) return;
  if (result.status === 403) return adminOnly(); // no admin any more, for example after a change of the own role
  if (result.status === 401) return showAuthProblem($('banner'));
  const read = result.status === 200 && Array.isArray(result.body?.users);
  if (read) users = result.body.users;
  $('settings-status').textContent = read ? '' : 'Could not load the users.';
  render();
  setRow('users', read ? peopleState(users) : { text: 'Could not load', marked: true });
}

function render() {
  const requests = openRequests(users);
  $('requests').hidden = requests.length === 0;
  $('request-list').replaceChildren(...requests.map(requestCard));
  $('user-list').replaceChildren(...users.filter((u) => u.status !== 'requested').map(userCard));
  setRequestCount(requests.length);
}

/** Runs one change: the card waits, a failure shows its reason, and the list is read again (also a role switch returns). */
async function run(card, send) {
  for (const control of card?.querySelectorAll('button, input') ?? []) control.disabled = true;
  $('users-status').textContent = '';
  const result = await send();
  const ok = result.status >= 200 && result.status < 300;
  if (!ok) {
    $('users-status').textContent = failureText(result);
    render(); // at once, also when the next read fails
  }
  await load();
  return ok;
}

function button(label, user, onClick, className = 'secondary') {
  const node = el('button', className, label);
  node.type = 'button';
  node.setAttribute('aria-label', `${label} ${displayName(user, own)}`);
  node.addEventListener('click', () => onClick(node.closest('li')));
  return node;
}

function card(user, facts) {
  const li = el('li', 'item');
  li.dataset.id = `${user.provider}:${user.userId}`;
  const parts = [PROVIDERS[user.provider] ?? user.provider];
  if (user.name && user.login) parts.push(user.login);
  li.append(el('h3', '', displayName(user, own)), el('p', 'meta', [...parts, ...facts].join(' · ')));
  return li;
}

const setStatus = (user, status) => (li) => run(li, () => changeUser(user, { status }));

function requestCard(user) {
  const li = card(user, []);
  const actions = el('div', 'actions');
  actions.append(button('Accept', user, setStatus(user, 'active'), ''), button('Decline', user, setStatus(user, 'declined')));
  li.append(actions);
  return li;
}

function userCard(user) {
  const facts = [user.role, user.status, user.isMe ? 'you' : null].filter(Boolean);
  const li = card(user, facts);
  if (isLastAdmin(user, users)) {
    // Somebody looks for the controls only next to other users who have them.
    if (users.length > 1) li.append(el('p', 'meta reason', LAST_ADMIN_REASON));
    return li;
  }
  const actions = el('div', 'actions');
  if (user.status === 'declined') {
    actions.append(button('Accept', user, setStatus(user, 'active'), ''));
  } else {
    const label = el('label', 'check');
    const box = el('input');
    box.type = 'checkbox';
    box.setAttribute('role', 'switch');
    box.setAttribute('aria-label', `Admin role for ${displayName(user, own)}`);
    box.checked = user.role === 'admin';
    box.addEventListener('change', () => run(li, () => changeUser(user, { role: box.checked ? 'admin' : 'user' })));
    label.append(box, ' Admin');
    actions.append(label, user.status === 'blocked'
      ? button('Unblock', user, setStatus(user, 'active'))
      : button('Block', user, setStatus(user, 'blocked')));
  }
  actions.append(button('Delete', user, () => confirmDelete(user, li), 'secondary danger'));
  li.append(actions);
  return li;
}

function confirmDelete(user, li) {
  const dialog = $('delete-dialog');
  $('delete-question').textContent = `Delete ${displayName(user, own)}? Their items go too. This cannot be undone.`;
  // On submit, not on close: the close event of an earlier question can arrive after this one opened.
  dialog.querySelector('form').onsubmit = (event) => {
    if (event.submitter.value === 'delete') run(li, () => deleteUser(user));
  };
  dialog.showModal();
}

async function add(event) {
  event.preventDefault();
  const form = event.target;
  const login = form.elements.login.value.trim();
  if (!login) return;
  const submit = form.querySelector('button');
  submit.disabled = true;
  if (await run(null, () => addUser(login))) form.reset();
  submit.disabled = false;
}

const forms = () => [...document.querySelectorAll('form[data-section]')];
const inputs = (form) => [...form.querySelectorAll('[data-setting]')];
const labelOf = (name) => document.querySelector(`[data-setting="${name}"]`)?.labels[0].textContent;

function setUpSettings() {
  for (const form of forms()) {
    form.addEventListener('submit', (event) => {
      event.preventDefault();
      save(form);
    });
    form.querySelector('[data-check]')?.addEventListener('click', () => check(form));
    const anyway = form.querySelector('[data-anyway]');
    anyway.addEventListener('click', () => save(form, true));
    form.addEventListener('input', () => { anyway.hidden = true; });
  }
}

/** Reads the settings and shows them. Only the fields of `filled` get the server values, so other input stays. */
async function loadSettings(filled = forms()) {
  try {
    return await showSettings(filled);
  } finally {
    settingsDone();
  }
}

async function showSettings(filled) {
  const { status, body } = await readSettings();
  if (status === 401) return showAuthProblem($('banner'));
  if (status === 404) return showSettingsRows(false); // a host without stored settings (D47)
  if (status !== 200 || !body?.settings) {
    if (status === 403) return;
    $('settings-status').textContent = 'Could not load the settings.';
    if (!settingsRead) for (const id of ['claude', 'address', 'media']) setRow(id, { text: 'Could not load', marked: true });
    return;
  }
  settingsRead = true;
  settings = body.settings;
  oneDriveClientId = body.oneDriveClientId ?? null;
  proxyChange = body.proxyChange ?? null;
  $('backfill').textContent = body.backfill ? backfillText(body.backfill) : '';
  $('backfill').hidden = !body.backfill;
  for (const input of filled.flatMap(inputs)) input.value = fieldValue(input.dataset.setting, settings[input.dataset.setting]);
  for (const line of document.querySelectorAll('[data-state]')) line.textContent = stateText(line.dataset.state, settings[line.dataset.state]);
  const warning = tokenWarning(settings['claude.token']);
  $('token-warning').textContent = warning;
  $('token-warning').hidden = !warning;
  for (const form of forms()) form.hidden = false;
  showSettingsRows(true);
  if (logins) renderLogins();
  setRow('claude', claudeState(settings['claude.token']));
  setRow('address', addressState(settings.publicAddress));
  setRow('media', mediaState(settings['media.enabled']));
  if (proxyChange?.state === 'pending' && !followsProxy) watchProxy(proxyChange.address);
  return true;
}

function showSettingsRows(shown) {
  noSettings = !shown;
  for (const id of ['claude', 'address', 'media']) showRow(id, shown);
  if (noSettings && logins) renderLogins();
}

let followsProxy = false;

/** `popUp`: the save of this page restarts the server now, so the pop-up waits with the user. */
async function watchProxy(address, earlier, { popUp = false } = {}) {
  const form = document.querySelector('[data-section="nginx"]');
  const out = form.querySelector('[data-result]');
  followsProxy = true;
  busy(true, form);
  setRow('address', { text: 'Checking nginx' });
  out.textContent = `Checking ${address}\u2026 When it does not work, the old address comes back within 10 minutes.`;
  const follow = () => followProxy(address, { earlier });
  const unknown = `The server did not answer. It puts the old address back when ${address} does not work.`;
  const outcome = await (popUp
    ? whileRestarting(follow, {
      note: `${out.textContent} Your links are safe.`,
      outcome: (end) => (end === 'unknown' ? 'lost' : 'back'),
      lost: () => ({ text: `${unknown} On the server, run: ${STATUS_COMMAND}.` }),
    })
    : follow());
  if (outcome !== 'unknown') await loadSettings([form]);
  busy(false, form);
  followsProxy = false;
  out.textContent = {
    kept: `${address} works.`,
    reverted: `${address} did not work. The old address is back.`,
    unknown,
  }[outcome];
  if (outcome !== 'kept') setRow('address', { text: outcome === 'reverted' ? 'Old address is back' : 'No answer', marked: true });
}

const changesOf = (form) => changedSettings(settings, Object.fromEntries(inputs(form).map((i) => [i.dataset.setting, i.value])));

function settingFailure(result) {
  const label = labelOf(result.body?.name);
  return label ? `${label}: ${failureText(result)}` : failureText(result);
}

function busy(value, form) {
  // A save restarts the server: no other section may send meanwhile.
  const apps = [...panels.values()].flatMap((panel) => [...panel.element.querySelectorAll('button.action')]);
  for (const button of [...document.querySelectorAll('form[data-section] .actions button'), ...apps]) button.disabled = value;
  for (const input of form.matches('[data-app]') ? form.querySelectorAll('input, select') : inputs(form)) input.disabled = value;
}

const CHECKED = { claude: 'Claude token' };
const VERDICTS = { valid: 'works', wrong: 'is wrong', unreachable: 'could not be checked: the provider did not answer' };

/** True when the save can go on. Else the form says why, and offers "Save anyway" when a service is out of reach. */
async function checked(form, changes) {
  const out = form.querySelector('[data-result]');
  out.textContent = 'Checking\u2026';
  const result = await checkSettings(changes);
  const verdicts = Object.entries(result.body?.checks ?? {}).filter(([, verdict]) => verdict !== 'valid');
  if (result.status === 200 && !verdicts.length) return true;
  const unreachable = result.status >= 500 || (result.status === 200 && verdicts.every(([, verdict]) => verdict === 'unreachable'));
  form.querySelector('[data-anyway]').hidden = !unreachable;
  if (result.status >= 500) out.textContent = 'The server could not check the values. Nothing was saved.';
  else if (result.status !== 200) out.textContent = settingFailure(result);
  else out.textContent = `${verdicts.map(([key, verdict]) => `${CHECKED[key] ?? key} ${VERDICTS[verdict] ?? verdict}.`).join(' ')} Nothing was saved.`;
  return false;
}

/** Tests the changed values and stores nothing. */
async function check(form) {
  const out = form.querySelector('[data-result]');
  const changes = changesOf(form);
  if (Object.keys(changes).length === 0) {
    out.textContent = 'Change a value first.';
    return;
  }
  busy(true, form);
  out.textContent = 'Checking\u2026';
  const result = await checkSettings(changes);
  busy(false, form);
  if (result.status !== 200) {
    out.textContent = settingFailure(result);
    return;
  }
  const lines = Object.entries(result.body?.checks ?? {}).map(([key, verdict]) => {
    if (key === 'claude' && verdict === 'valid') return 'The Claude token has the right format. It is not tried.';
    return `${CHECKED[key] ?? key} ${VERDICTS[verdict] ?? verdict}.`;
  });
  out.textContent = lines.join(' ') || 'The format is right.';
}

async function save(form, anyway = false) {
  const out = form.querySelector('[data-result]');
  const changes = changesOf(form);
  form.querySelector('[data-anyway]').hidden = true;
  if (Object.keys(changes).length === 0) {
    out.textContent = 'Nothing changed.';
    return;
  }
  const refocus = keepFocus();
  busy(true, form);
  if (!anyway && !await checked(form, changes)) {
    busy(false, form);
    return;
  }
  out.textContent = 'Saving\u2026';
  const result = await saveSettings(changes);
  if (result.status !== 202) {
    busy(false, form);
    out.textContent = settingFailure(result);
    return;
  }
  if (result.body?.proxyTrial) {
    await watchProxy(changes.proxyAddress, proxyChange?.until, { popUp: true });
    return refocus();
  }
  for (const input of inputs(form)) if (SECRETS.has(input.dataset.setting)) input.value = '';
  // After a new public address this page's own address can stop working.
  const moved = changes.publicAddress ? ` If this page does not come back, open ${changes.publicAddress}.` : '';
  out.textContent = '';
  const late = `Saved, but the restart is not done after 60 seconds. On the server, run: ${STATUS_COMMAND}.${moved}`;
  const back = await whileRestarting(restartWait(), { note: `${WAITING_NOTE}${moved}`, lost: () => ({ text: late }) });
  if (back) await loadSettings([form]);
  busy(false, form);
  refocus();
  out.textContent = back ? 'Saved and restarted. The worker uses the change after its current job.' : late;
}

function showVersion({ text, reason = '', offer = false }, notesUrl, row) {
  showRow('version', true);
  setRow('version', row);
  // The same words again would be announced again.
  if ($('version-state').textContent !== text) $('version-state').textContent = text;
  $('version-reason').textContent = reason;
  $('version-reason').hidden = !reason;
  if (!offer && $('version-offer').contains(document.activeElement)) $('version-heading').focus();
  $('version-offer').hidden = !offer;
  if (offer) $('version-notes').href = notesUrl;
}

const showUpdate = (body) => showVersion(versionView(body), body.notesUrl, versionState(body));

async function loadVersion() {
  const { status, body } = await readUpdate();
  if (status === 401) return showAuthProblem($('banner'));
  if (status === 403 || status === 404) return showRow('version', false); // no admin, or a host without updates (D47)
  if (status !== 200 || !body?.state) {
    showVersion(versionView({ state: 'idle' }), undefined, { text: 'Could not check' });
    // A reload while the web host restarts: this tab saw the update run, so it waits for the server again.
    if (sessionStorage.getItem(UPDATING) !== null) watchUpdate(sessionStorage.getItem(UPDATING), null, JSON.parse(sessionStorage.getItem(UPDATE_VIEW)));
    return;
  }
  if (!body.current) return showRow('version', false); // not installed from a release: nothing to say
  showUpdate(body);
  if (body.state === 'running') watchUpdate(body.to, body);
  else forgetUpdate();
}

function updateLost({ status, body }) {
  const run = `On the server, run: ${STATUS_COMMAND}.`;
  if (status === 0) return { text: `${NO_ANSWER} ${run}` };
  if (body.step) return { title: 'Squirrel was not updated', text: `${failureSentences(body)} ${run}`, retry: false };
  const { text, reason } = versionView(body);
  // The state stays 'failed' until a new update starts, so another wait would not help.
  return { title: 'Squirrel was not updated', text: [text, reason, run].filter(Boolean).join(' '), retry: false };
}

/** The pop-up of a done update that told its steps: the first lines of what is new, then the new page. */
function updateDone({ to, current, latest, news, notesUrl }) {
  const installed = to ?? current;
  return {
    title: `Squirrel ${installed} is here`,
    lines: installed === current ? news ?? [] : [],
    link: latest === installed && notesUrl ? { href: notesUrl, label: 'All news' } : null,
    label: 'Go on',
  };
}

function forgetUpdate() {
  sessionStorage.removeItem(UPDATING);
  sessionStorage.removeItem(UPDATE_VIEW);
}

/** `first`: the answer that showed the update runs. `last`: the one before a reload, while the server does not answer. */
async function watchUpdate(version, first, last) {
  const run = ++updateRun;
  sessionStorage.setItem(UPDATING, version ?? '');
  const reopen = $('version-progress');
  let list = null;
  let view = last ?? null;
  let changed = { to: '', at: Date.now() };
  const follow = (controls) => {
    const draw = (body) => {
      // No answer: the list stays, and after the database that is the restart.
      if (body?.step) {
        view = body;
        sessionStorage.setItem(UPDATE_VIEW, JSON.stringify(body));
      }
      if (!view) return;
      const now = body ? view : whileAway(view);
      list ??= createStepList();
      list.show(now);
      const mark = `${now.step} ${now.stepAt} ${now.progress}`;
      if (body && mark !== changed.to) changed = { to: mark, at: Date.now() };
      list.still(now.state === 'running' && Date.now() - changed.at >= STILL_MS);
      reopen.textContent = progressLine(now);
      controls.board(list.node, {
        title: now.to ? `Updating Squirrel to ${now.to}` : 'Updating Squirrel',
        line: stepName(now.step),
        onHide: () => {
          $('version').open = true;
          reopen.hidden = false;
          reopen.focus();
        },
      });
    };
    reopen.onclick = () => {
      reopen.hidden = true;
      controls.show();
    };
    if (last) draw(null);
    else if (!view && first) draw(first);
    return followUpdate({ first: first ?? last, seen: draw });
  };
  const { status, body } = await whileRestarting(follow, {
    title: 'Updating Squirrel',
    note: version ? `Version ${version}. ${WAITING_NOTE}` : WAITING_NOTE,
    outcome: (result) => (result.body?.state === 'done' && result.body.step ? updateDone(result.body) : updateOutcome(result)),
    lost: updateLost,
  });
  if (run !== updateRun) return;
  forgetUpdate();
  reopen.hidden = true;
  // "Go on" was pressed: the new page loads.
  if (body?.state === 'done' && body.step) return location.reload();
  if (status === 401) {
    showRow('version', false);
    return showAuthProblem($('banner'));
  }
  if (status === 403) return adminOnly();
  if (status === 0) return showVersion({ text: NO_ANSWER }, undefined, { text: 'No answer', marked: true });
  if (body.state !== 'done') return showUpdate(body);
  const installed = body.to ?? body.current;
  showVersion({ text: `Updated to ${installed}` }, undefined, { text: installed });
  setTimeout(() => location.reload(), RELOAD_MS);
}

function confirmUpdate() {
  const dialog = $('update-dialog');
  dialog.querySelector('form').onsubmit = (event) => {
    if (event.submitter.value === 'update') update();
  };
  dialog.showModal();
}

async function update() {
  const response = await startUpdate();
  if (response.status === 401) return showAuthProblem($('banner'));
  if (response.status === 403) return adminOnly();
  if (response.body?.error === 'already-current') return loadVersion();
  if (response.status !== 202 && response.body?.error !== 'update-running') {
    $('version-reason').textContent = failureText(response);
    $('version-reason').hidden = false;
    return;
  }
  showUpdate({ state: 'running' });
  $('version-heading').focus(); // the button is gone
  watchUpdate(response.body?.to);
}

function showExport(state, { size, message } = {}) {
  const before = exportState;
  exportState = state;
  showRow('move', true);
  setRow('move', exportRow(state));
  $('export-form').hidden = state === 'running' || state === 'ready';
  const link = $('export-download');
  link.hidden = state !== 'ready';
  if (state === 'ready') link.textContent = `Download (${sizeText(size)})`;
  if (state === before && exportRead) return; // the same words again would be announced again
  exportRead = true;
  $('export-result').textContent = {
    running: 'Making the file\u2026',
    ready: 'The file is ready. The server deletes it after the download, or after 1 hour.',
    failed: `The file was not made: ${sentence(message)} Solve this, then make the file again.`,
    none: before === 'ready' ? 'The file is no longer on the server.' : '',
  }[state];
}

/** Reads the export while it runs or waits for its download. A server that is away for a while is asked again. */
async function watchExport() {
  const run = ++exportRun;
  for (;;) {
    const { status, body } = await readExport();
    if (run !== exportRun) return;
    if (status === 401) return showAuthProblem($('banner'));
    if (status === 200 && body?.state) showExport(body.state, body);
    else if (status === 404 && body?.error === 'no-export') showExport('none');
    else if (status === 403 || status === 404) return showRow('move', false); // a host without export (D47)
    else if (!exportRead) exportFailed();
    if ((status === 200 || status === 404) && !['running', 'ready'].includes(exportState)) return;
    await new Promise((resolve) => { setTimeout(resolve, exportState === 'ready' ? 5000 : 1000); });
    if (run !== exportRun) return;
  }
}

function exportFailed() {
  setRow('move', { text: 'Could not load', marked: true });
  say('export-result', 'Could not load the state of the file. Squirrel asks again.');
}

function wrongPassword(problem) {
  for (const field of ['password', 'repeat']) {
    const input = $(`f-export-${field}`);
    const text = problem?.field === field ? problem.text : '';
    $(`f-export-${field}-wrong`).textContent = text;
    if (text) input.setAttribute('aria-invalid', 'true');
    else input.removeAttribute('aria-invalid');
  }
  if (problem) $(`f-export-${problem.field}`).focus();
}

async function makeExport(event) {
  event.preventDefault();
  const password = $('f-export-password').value;
  const problem = passwordProblem(password, $('f-export-repeat').value);
  wrongPassword(problem);
  if (problem) return;
  const submit = event.target.querySelector('button');
  submit.disabled = true;
  $('export-result').textContent = '';
  const response = await startExport(password);
  submit.disabled = false;
  if (response.status === 202 || response.body?.error === 'export-running') {
    event.target.reset();
    showExport('running');
    $('move-heading').focus(); // the form and its button are gone
    watchExport();
  } else if (response.body?.error === 'invalid-password') {
    wrongPassword({ field: 'password', text: response.body.message });
  } else {
    $('export-result').textContent = response.body?.error === 'not-supported'
      ? 'This server cannot make the file from the app. On the server, run: squirrel-export.'
      : failureText(response);
  }
}

function setUpOneDrive() {
  $('onedrive-guide').href = GUIDE_URL;
  $('onedrive-connect').addEventListener('click', () => changeOneDrive(connectOneDrive));
  $('onedrive-write').addEventListener('click', () => changeOneDrive(writeNotes, 'Squirrel writes your notes now.'));
  $('onedrive-disconnect').addEventListener('click', confirmDisconnect);
  $('onedrive-retry').addEventListener('click', () => changeOneDrive(readOneDrive));
  const [copy, said] = copyButton('Copy the code', $('onedrive-code'));
  copy.id = 'onedrive-copy';
  said.id = 'onedrive-copied';
  $('onedrive-code-spelled').after(copy, said);
  driveLoaded = loadOneDrive();
}

/** The same words again would be announced again. */
function say(id, words) {
  if ($(id).textContent !== words) $(id).textContent = words;
}

async function loadOneDrive(read = readOneDrive) {
  const run = ++driveRun;
  const response = await read();
  if (run === driveRun) showOneDrive(response);
}

function showOneDrive({ status, body }) {
  if (status === 401) return void showAuthProblem($('banner'));
  if (status === 404) { // a host without OneDrive (D47)
    showRow('onedrive', false);
    return sayNothingForUser();
  }
  if (!body?.state) return oneDriveFailed(status);
  drive = body;
  writing = followRun(writing, body, Date.now());
  say('onedrive-result', '');
  renderOneDrive();
  return true;
}

/** The server did not answer: what it showed last stays, and the page asks again while something runs. */
function oneDriveFailed(status) {
  showRow('onedrive', true);
  if (!drive) setRow('onedrive', { text: 'Could not load', marked: true });
  say('onedrive-result', status === 0 ? 'You are offline. Squirrel cannot ask for the state of OneDrive.' : 'Could not load the state of OneDrive. Try again later.');
  $('onedrive-retry').hidden = false;
  waitForOneDrive();
}

function waitForOneDrive() {
  clearTimeout(driveTimer);
  const delay = drive && pollDelay(drive);
  if (delay) driveTimer = setTimeout(() => loadOneDrive(drive.state === 'signing-in' ? pollSignIn : readOneDrive), delay);
}

function renderOneDrive() {
  const { state, signIn, account, folder, trouble } = drive;
  const available = state !== 'not-available';
  const connected = state === 'connected';
  const card = $('onedrive');
  const focused = card.contains(document.activeElement) ? document.activeElement : null;
  showRow('onedrive', available || admin);
  setRow('onedrive', obsidianState(drive));
  sayNothingForUser();
  $('onedrive-unavailable').hidden = available;
  $('onedrive-intro').hidden = state !== 'not-connected';
  $('onedrive-signin').hidden = state !== 'signing-in';
  if (signIn && $('onedrive-code').textContent !== signIn.userCode) {
    $('onedrive-code').textContent = signIn.userCode;
    $('onedrive-code-spelled').textContent = `Code: ${spelled(signIn.userCode)}`;
    $('onedrive-copied').textContent = '';
  }
  if (signIn?.address.startsWith('https://')) $('onedrive-open').href = signIn.address;
  else $('onedrive-open').removeAttribute('href');
  $('onedrive-connected').hidden = !connected;
  if (connected) {
    say('onedrive-account', account || 'your Microsoft account');
    $('onedrive-folder-line').hidden = !folder;
    say('onedrive-folder', folder ?? '');
    say('onedrive-notes', notesText(drive));
  }
  renderWriting();
  say('onedrive-waiting', state === 'signing-in' ? 'Waiting for Microsoft...' : '');
  say('onedrive-trouble', trouble?.message ?? '');
  say('onedrive-advice', trouble ? troubleAdvice(trouble.code) : '');
  $('onedrive-connect').hidden = !(state === 'not-connected' || (connected && needsSignIn(trouble?.code)));
  $('onedrive-connect').textContent = connected ? 'Connect again' : 'Connect OneDrive';
  $('onedrive-write').hidden = !(connected && canWrite(trouble?.code));
  $('onedrive-disconnect').hidden = !connected;
  $('onedrive-retry').hidden = true;
  $('onedrive-help').hidden = !available;
  if (focused && focused.closest('[hidden]')) $('onedrive-heading').focus();
  waitForOneDrive();
}

function renderWriting() {
  const run = writing;
  $('onedrive-run').hidden = !run;
  $('onedrive-notes').hidden = Boolean(run);
  const heard = heardText(run);
  if (!run) $('onedrive-heard').textContent = '';
  else if (heard && $('onedrive-heard').textContent !== heard) $('onedrive-heard').textContent = heard;
  if (!run) return showArt(null);
  const ended = run.kind === 'end';
  const big = run.most >= SQUIRREL_NOTES;
  showArt(big ? (ended ? 'stashed' : 'burying') : null, run.kind === 'stopped');
  const bar = $('onedrive-bar');
  bar.hidden = ended || !big;
  if (!ended) {
    bar.setAttribute('aria-valuemax', String(run.total));
    bar.setAttribute('aria-valuenow', String(Math.round(run.shown * run.total)));
    bar.setAttribute('aria-valuetext', `${run.done} of ${run.total} notes`);
    bar.firstElementChild.style.width = `${run.shown * 100}%`;
  }
  say('onedrive-count', ended ? endText(run.written) : `${run.done} of ${run.total} notes`);
  say('onedrive-current', run.current ?? '');
  say('onedrive-left', run.left ? leftText(run.left) : '');
  const link = $('onedrive-folder-open');
  const address = ended && run.folderUrl?.startsWith('https://') ? run.folderUrl : null;
  link.parentElement.hidden = !address;
  if (address) link.href = address;
  else link.removeAttribute('href');
}

function showArt(state, still = false) {
  const holder = $('onedrive-art');
  const key = state ? `${state} ${still}` : '';
  if (holder.dataset.shows === key) return;
  holder.dataset.shows = key;
  holder.replaceChildren(...(state ? [squirrelArt(document, state, 224, { still })] : []));
}

async function changeOneDrive(send, done = '') {
  const run = ++driveRun;
  clearTimeout(driveTimer);
  const buttons = [...$('onedrive').querySelectorAll('button')];
  const pressed = $('onedrive').contains(document.activeElement) ? document.activeElement : null;
  say('onedrive-result', '');
  for (const button of buttons) button.disabled = true;
  const response = await send();
  for (const button of buttons) button.disabled = false;
  if (run !== driveRun) return;
  if (response.status === 401) return showAuthProblem($('banner'));
  const refused = response.status !== 204 && (response.status < 200 || response.status >= 300);
  let answer = response;
  if (!response.body?.state && send !== readOneDrive) {
    answer = await readOneDrive();
    if (run !== driveRun) return;
  }
  if (showOneDrive(answer)) say('onedrive-result', refused ? failureText(response) : done);
  if (pressed?.checkVisibility()) pressed.focus();
  else $('onedrive-heading').focus();
}

function confirmDisconnect() {
  const dialog = $('disconnect-dialog');
  dialog.querySelector('form').onsubmit = (event) => {
    if (event.submitter.value === 'disconnect') changeOneDrive(disconnectOneDrive, 'OneDrive is disconnected. The notes stay there.');
  };
  dialog.showModal();
}

function setUpLogins() {
  $('login-merge').addEventListener('click', merge);
  $('login-leave').addEventListener('click', leave);
  window.addEventListener('pageshow', (event) => {
    if (!event.persisted) return;
    for (const button of $('login-list').querySelectorAll('button')) button.disabled = false;
    const adding = takeAdding(me);
    if (adding) backHalfway(adding);
  });
  loginsRead = loadLogins();
  loginsLoaded = loginsRead.then(afterReturn);
}

async function loadLogins() {
  const { status, body } = await readLogins();
  if (status === 401) return void showAuthProblem($('banner'));
  if (status === 403 || status === 404) { // no access, or a host without logins (D47)
    hasLogins = false;
    return showRow('logins', false);
  }
  hasLogins = true;
  showRow('logins', true);
  if (status !== 200 || !body?.logins) {
    setRow('logins', { text: 'Could not load', marked: true });
    say('logins-result', 'Could not load your logins. Load this page again.');
    return;
  }
  logins = body;
  for (const login of logins.logins) if (login.current) markUsed(login);
  renderLogins();
  return true;
}

/** Whether this user can set up and change the apps of the providers. */
const manages = () => admin && settingsRead && !noSettings;

const hasLogin = (provider) => logins?.logins.some((l) => l.provider === provider) ?? false;

function panelOf(provider) {
  if (!panels.has(provider)) {
    panels.set(provider, createAppPanel(provider, {
      settings: () => settings,
      oneDriveClientId: () => oneDriveClientId,
      read: () => loadSettings([]),
      reloadLogins: loadLogins,
      hasLogin,
      addLogin,
      busy: (value) => busy(value, panels.get(provider).element),
      confirmTurnOff,
      off: (words) => {
        openPanels.delete(provider);
        renderLogins();
        say('logins-result', words);
        $('logins-heading').focus();
      },
      copyButton,
    }));
  }
  return panels.get(provider);
}

function confirmTurnOff(provider) {
  const dialog = $('turn-off-dialog');
  $('turn-off-question').textContent = `Turn off ${provider}? Nobody can sign in with it until the app is set up again.`;
  return new Promise((resolve) => {
    dialog.querySelector('form').onsubmit = (event) => resolve(event.submitter.value === 'off');
    dialog.oncancel = () => resolve(false);
    dialog.showModal();
  });
}

function openPanel(provider) {
  openPanels.add(provider);
  panelOf(provider).fill();
  renderLogins();
  panels.get(provider).element.focus();
}

function closePanel(provider) {
  openPanels.delete(provider);
  renderLogins();
}

function changeButton(provider) {
  const button = el('button', 'link change-app', 'Change app');
  button.type = 'button';
  button.setAttribute('aria-label', `Change app of ${PROVIDER_NAMES[provider]}`);
  button.setAttribute('aria-expanded', String(openPanels.has(provider)));
  button.addEventListener('click', () => {
    if (!openPanels.has(provider)) return openPanel(provider);
    closePanel(provider);
    $('login-list').querySelector(`li[data-provider="${provider}"] .change-app`)?.focus();
  });
  return button;
}

/** The one main button of a row. It steps back while another button is the next thing to press. */
function mainButton(label, provider, next, onClick) {
  const main = el('button', next ? 'secondary' : '', label);
  main.type = 'button';
  main.setAttribute('aria-label', `${label} at ${PROVIDER_NAMES[provider] ?? provider}`);
  main.addEventListener('click', () => onClick(main));
  return main;
}

function connectButton(provider) {
  const elsewhere = openPanels.has(provider) || asking?.provider === provider || !$('login-offer').hidden;
  const connect = mainButton('Connect account', provider, elsewhere, (button) => addLogin(provider, { button }));
  connect.dataset.add = provider;
  return connect;
}

function setUpButton(provider) {
  const setUp = mainButton('Set up', provider, false, () => openPanel(provider));
  setUp.dataset.setup = provider;
  setUp.setAttribute('aria-expanded', 'false');
  return setUp;
}

/** One row per provider with one state. A user who is no admin sees only the providers that are on, and the own logins. */
function providerRow(provider) {
  const login = logins.logins.find((l) => l.provider === provider);
  const on = logins.available.includes(provider);
  if (!login && !on && !manages()) return null;
  const name = PROVIDER_NAMES[provider] ?? provider;
  const exists = manages() && (on || Boolean(login) || appExists(settings, provider));
  const open = manages() && openPanels.has(provider);
  const li = el('li', login ? 'item login' : 'item');
  li.dataset.provider = provider;
  const head = el('div', 'provider-head');
  const who = el('div');
  who.append(el('h3', '', name));
  if (login) {
    const facts = [login.name, login.current ? 'this session' : null].filter(Boolean);
    if (facts.length) who.append(el('p', 'meta', facts.join(' \u00b7 ')));
  } else {
    who.append(el('p', 'meta', on ? 'Ready. Your account is not connected yet.' : 'Not set up'));
  }
  const side = el('div', 'provider-side');
  if (!login) {
    if (on) side.append(connectButton(provider));
    else if (!open) side.append(setUpButton(provider));
  }
  if (exists) side.append(changeButton(provider));
  head.append(who, side);
  li.append(head);
  const asked = asking?.provider === provider && asking.action !== 'merge' ? asking.action : null;
  if (asked === 'add') li.append(again);
  if (login) removal(li, login, name);
  if (asked === 'remove') li.append(again);
  if (noted === provider) li.append(rowStatus);
  if (open) {
    panelOf(provider).sync();
    li.append(panels.get(provider).element);
  }
  return li;
}

function removal(li, login, provider) {
  const reason = removeBlock(login, logins.logins);
  if (reason) {
    // With one login there is nothing to remove, so nobody looks for it.
    if (logins.logins.length > 1) li.append(el('p', 'meta reason', reason));
    return;
  }
  const actions = el('div', 'actions');
  const remove = el('button', 'secondary danger', 'Remove');
  remove.type = 'button';
  remove.setAttribute('aria-label', `Remove ${provider}`);
  remove.dataset.remove = login.provider;
  remove.addEventListener('click', () => confirmRemove(login));
  actions.append(remove);
  li.append(actions);
}

function renderLogins() {
  const list = $('login-list');
  const focused = list.contains(document.activeElement) ? document.activeElement : null;
  const providers = [...PROVIDER_ORDER, ...logins.logins.map((l) => l.provider).filter((p) => !PROVIDER_ORDER.includes(p))];
  const held = [again, rowStatus].find((node) => node.contains(document.activeElement)) && document.activeElement;
  rowStatus.remove();
  list.replaceChildren(...providers.map(providerRow).filter(Boolean));
  if (asking?.action === 'merge') $('login-offer').append(again);
  else if (!list.contains(again)) list.before(again);
  again.hidden = !asking || !again.closest('#login-offer, #login-list li');
  if (noted === 'offer') $('login-offer').append(rowStatus);
  // The buttons are made again, for example when the settings arrive: the focus goes to the same one.
  const same = held || (focused?.isConnected ? focused : focused?.ariaLabel && list.querySelector(`[aria-label="${focused.ariaLabel}"]`));
  same?.focus({ preventScroll: true });
  setRow('logins', signInState(logins.logins, logins.available));
}

const inRow = (provider, selector) => $('login-list').querySelector(`li[data-provider="${provider}"] ${selector}`);

/** Says `words` at the pressed button: in the row of a provider, or in the offer. */
function sayAt(place, words) {
  noted = place;
  renderLogins();
  if (!rowStatus.isConnected) return say('logins-result', words);
  rowStatus.textContent = words;
  emphasize(rowStatus);
  rowStatus.scrollIntoView({ block: 'nearest' });
}

/** A press starts anew. A request to sign in again stays when the same button asked for it. */
function startPress(action, provider) {
  noted = null;
  rowStatus.textContent = '';
  rowStatus.remove();
  say('logins-result', '');
  if (asking && (asking.action !== action || asking.provider !== provider)) dropAskAgain();
}

/** The browser came back from the provider without an answer, for example from an error page of the provider. */
async function backHalfway({ provider }) {
  await settingsReady;
  if (hasLogin(provider)) return;
  const name = PROVIDER_NAMES[provider] ?? provider;
  $('logins').open = true;
  const words = `You are back without signing in with ${name}. Nothing was connected.`;
  if (!manages()) {
    say('logins-result', words);
    return $('logins-heading').focus();
  }
  openPanel(provider);
  say('logins-result', `${words} ${ADDRESS_HINT}`);
}

/** The app is for the other kind of accounts: sets that, says it, and goes to Microsoft once more. */
async function changeAccounts(value) {
  await Promise.all([settingsReady, header]);
  if (!manages()) return false;
  $('signin-refusal')?.remove();
  forgetReturn();
  const note = accountsNote(value);
  say('logins-result', note);
  $('logins-heading').focus();
  const result = await saveSettings({ 'microsoft.accounts': value });
  const late = `Saved, but the restart is not done after 60 seconds. On the server, run: ${STATUS_COMMAND}.`;
  if (result.status !== 202) {
    say('logins-result', failureText(result));
  } else if (!await whileRestarting(restartWait(), { note: `${note} ${WAITING_NOTE}`, lost: () => ({ text: late }), leaves: true })) {
    say('logins-result', late);
  } else {
    await loadSettings([]);
    await loadLogins();
    await addLogin('aad', { note, flipped: true });
  }
  return true;
}

/** The return from the provider (`?login=`): says what happened, or asks about the merge. */
async function afterReturn(loaded) {
  const query = new URLSearchParams(location.search);
  if (loaded && query.has('again')) return goOn();
  const result = query.get('login');
  if (!loaded) return;
  const adding = takeAdding(me);
  if (!result) {
    if (adding) await backHalfway(adding);
    return;
  }
  if (result === 'offer') return showOffer();
  const refusal = result === 'failed' && query.get('signin');
  const accounts = { 'microsoft-personal': 'personal', 'microsoft-all': 'all' }[refusal];
  if (accounts && adding?.provider === 'aad' && !adding.flipped && await changeAccounts(accounts)) return;
  const added = logins.logins.find((l) => !l.current);
  if (result === 'added' && added) {
    markUsed(added);
    renderLogins();
  }
  forgetReturn();
  const words = [returnText(result, added), result === 'added' ? adding?.note : null].filter(Boolean).join(' ');
  say('logins-result', words);
  $('logins-heading').focus();
  if (result === 'failed' && adding) await explainFailure(adding, accounts, words);
}

async function explainFailure({ provider }, accounts, words) {
  await settingsReady;
  if (!manages() || hasLogin(provider)) return;
  openPanel(provider);
  if (accounts) panels.get(provider).failAt(2, 'Microsoft still does not take this app. Check the client ID, or choose the kind of accounts.');
  else say('logins-result', `${words} ${ADDRESS_HINT}`);
}

/** The return from a new sign-in: points at what the user wanted, and does nothing by itself. */
async function goOn() {
  const wanted = takeWanted(me);
  forgetReturn();
  if (!wanted) return;
  if (wanted.action === 'merge') {
    history.replaceState({ offered: wanted.provider }, '', '?login=offer#logins');
    await showOffer();
    if ($('login-offer').hidden) return;
    sayAt('offer', SIGNED_IN_AGAIN);
    $('login-merge').focus();
    return;
  }
  const selector = wanted.action === 'add' ? 'button[data-add]' : 'button[data-remove]';
  if (!inRow(wanted.provider, selector)) {
    say('logins-result', 'You are signed in again.');
    return $('logins-heading').focus();
  }
  sayAt(wanted.provider, SIGNED_IN_AGAIN);
  inRow(wanted.provider, selector).focus({ preventScroll: true });
  const show = () => $('login-list').querySelector(`li[data-provider="${wanted.provider}"]`)?.scrollIntoView({ block: 'nearest' });
  show();
  await settingsReady; // the settings add to the rows above
  show();
}

/** The server refused a change of the logins: offers a new sign-in with each login of the user, at the pressed button. */
async function askAgain(action, provider) {
  const on = await getProviders();
  if (action === 'add' && !logins.available.includes(provider)) await loadLogins();
  const own = logins.logins.map((l) => l.provider).filter((p) => on.includes(p));
  const repeated = asking?.action === action && asking.provider === provider;
  const buttons = signInButtons(own, AGAIN_URL, true);
  buttons.addEventListener('click', (event) => {
    if (event.target.closest('a')) keepWanted({ user: me, action, provider });
  });
  $('login-again-buttons').replaceChildren(buttons);
  $('login-again-text').textContent = askAgainText(action, own);
  asking = { action, provider };
  if (action === 'add') openPanels.delete(provider); // a set-up goes on with Connect account
  again.classList.remove('pressed-again');
  again.blur(); // so that a screen reader reads it again
  renderLogins();
  if (repeated) emphasize(again);
  again.focus({ preventScroll: true });
  again.scrollIntoView({ block: 'nearest' });
}

/** A reload must not say it again. */
function forgetReturn() {
  history.replaceState(null, '', `${location.pathname}${location.hash}`);
}

async function showOffer() {
  const response = await readOffer();
  if (response.status === 0 || response.status >= 500) { // the offer can still be there, so `?login=offer` stays
    say('logins-result', 'Could not read the offer. Load this page again.');
    $('logins-heading').focus();
    return;
  }
  if (response.body?.error === 'no-offer') return offerGone(history.state?.offered);
  if (response.status !== 200) {
    forgetReturn();
    say('logins-result', mergeFailure(response));
    $('logins-heading').focus();
    return;
  }
  history.replaceState({ offered: response.body.provider }, ''); // a reload must know it after a lost merge answer
  $('login-offer-text').textContent = offerText(response.body);
  $('login-offer').dataset.provider = response.body.provider;
  $('login-offer').hidden = false;
  renderLogins();
  $('login-offer').focus();
}

function offerBusy(value) {
  $('login-merge').disabled = value;
  $('login-leave').disabled = value;
}

function endOffer(words) {
  $('login-offer').hidden = true;
  noted = null;
  dropAskAgain();
  renderLogins();
  forgetReturn();
  say('logins-result', words);
  $('logins-heading').focus();
}

/** A merge whose answer was lost can have used the offer, so the list says what happened. */
async function offerGone(provider) {
  const added = (await loadLogins()) && logins.logins.find((l) => l.provider === provider);
  if (added) {
    markUsed(added);
    renderLogins();
  }
  endOffer(offerGoneText(added));
}

function dropAskAgain() {
  if (!asking) return;
  asking = null;
  again.hidden = true;
  if (logins) renderLogins();
}

async function merge() {
  const { provider } = $('login-offer').dataset;
  startPress('merge', provider);
  offerBusy(true);
  sayAt('offer', 'Bringing together\u2026');
  const response = await acceptOffer();
  offerBusy(false);
  if (response.body?.error === 'sign-in-again') {
    startPress('merge', provider);
    return askAgain('merge', provider);
  }
  dropAskAgain();
  if (response.status !== 200) {
    if (response.body?.error === 'no-offer') return offerGone(provider);
    if (response.body?.error === 'not-allowed') return endOffer(mergeFailure(response));
    sayAt('offer', mergeFailure(response));
    $('login-merge').focus();
    return;
  }
  await loadLogins();
  const added = logins.logins.find((l) => l.provider === provider);
  if (added) markUsed(added);
  const { items } = response.body ?? {};
  endOffer(`Brought together. ${items} ${items === 1 ? 'link' : 'links'} came to yours. You can sign in with both.`);
}

async function leave() {
  startPress('leave');
  offerBusy(true);
  const response = await leaveOffer();
  if (response.status !== 204 && response.body?.error !== 'no-offer') {
    offerBusy(false);
    sayAt('offer', failureText(response));
    $('login-leave').focus();
    return;
  }
  // A merge whose answer was lost can be done, so only the list can say that nothing was moved.
  const { provider } = $('login-offer').dataset;
  const unmoved = response.status === 204 && await loadLogins() && !logins.logins.some((l) => l.provider === provider);
  if (unmoved) endOffer('Left as it is. Nothing was moved.');
  else await offerGone(provider);
  offerBusy(false);
}

/** Goes to the provider to add its account. `note` is said again after the return. */
async function addLogin(provider, { button, note = '', flipped = false } = {}) {
  startPress('add', provider);
  if (button) button.disabled = true;
  const response = await startLogin(provider);
  if (response.status === 200 && response.body?.url) {
    keepAdding({ user: me, provider, flipped, note });
    return location.assign(response.body.url);
  }
  if (button) button.disabled = false;
  if (response.body?.error === 'sign-in-again') {
    await askAgain('add', provider);
    if (note) sayAt(provider, note);
    return;
  }
  dropAskAgain();
  if (response.body?.error === 'has-provider') await loadLogins();
  sayAt(provider, failureText(response));
  (inRow(provider, 'button[data-add]') ?? inRow(provider, 'button[data-remove]') ?? $('logins-heading')).focus({ preventScroll: true });
}

function confirmRemove(login) {
  const dialog = $('remove-login-dialog');
  $('remove-login-question').textContent = removeQuestion(login, logins.logins);
  dialog.querySelector('form').onsubmit = (event) => {
    if (event.submitter.value === 'remove') remove(login);
  };
  dialog.showModal();
}

async function remove(login) {
  startPress('remove', login.provider);
  const response = await removeLogin(login.provider);
  if (response.body?.error === 'sign-in-again') return askAgain('remove', login.provider);
  dropAskAgain();
  if (response.status !== 204) {
    if (response.status) await loadLogins(); // offline, what the page shows stays
    sayAt(login.provider, failureText(response));
    (inRow(login.provider, 'button[data-remove]') ?? $('logins-heading')).focus({ preventScroll: true });
    return;
  }
  if (login.current) { // this session has no access now: sign out, to the page with the sign-in buttons
    const form = logoutForm('Log out');
    form.hidden = true;
    document.body.append(form);
    form.requestSubmit();
    return;
  }
  await loadLogins();
  say('logins-result', `${PROVIDER_NAMES[login.provider] ?? login.provider} removed. Your links stay.`);
  $('logins-heading').focus();
}

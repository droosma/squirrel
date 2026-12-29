// Settings page. The stored settings (capture contract v15) are one form per section; Save waits for the restart.
// Section "Version" (capture contract v20): the release that runs, and the update to a newer one, followed over the restart.
// Section Users (capture contract v14): requests on top, the list, add by GitHub name, role, block and
// delete. After every change the list is read again, so it shows what the server has. Text is set with textContent (D21).
// Section "How you sign in" (capture contract v29): for every user. Add, merge and remove a login.
// Card "Obsidian in OneDrive" (capture contract v28): for every user. An admin also sees that the server has no OneDrive.
// Section "Move or keep a copy" (capture contract v21): one export of the whole server, followed until it is gone.
import { getPrincipal, getProviders, logoutForm, renderAuthLink, showAuthProblem, signInButtons, startServiceWorker } from './lib/page.js';
import { mountAir } from './lib/scene.js';
import {
  addUser, changeUser, deleteUser, displayName, failureText, isAdmin, isLastAdmin, LAST_ADMIN_REASON, listUsers,
  openRequests, setRequestCount,
} from './lib/users.js';
import {
  callbackUrls, changedSettings, checkSettings, fieldValue, readSettings, saveSettings, SECRETS, STATUS_COMMAND,
  stateText, tokenWarning, waitForRestart, EXPORT_FILE_URL, passwordProblem, readExport, sentence, sizeText, startExport,
  followUpdate, readUpdate, startUpdate, versionView, followProxy,
} from './lib/settings.js';
import {
  canWrite, connectOneDrive, disconnectOneDrive, GUIDE_URL, needsSignIn, notesText, pollDelay, pollSignIn, readOneDrive,
  spelled, troubleAdvice, writeNotes,
} from './lib/onedrive.js';
import {
  acceptOffer, goOnText, keepWanted, leaveOffer, markUsed, mergeFailure, offerGoneText, offerText, PROVIDER_NAMES, readLogins, readOffer,
  removeBlock, removeLogin, removeQuestion, returnText, startLogin, takeWanted,
} from './lib/logins.js';

const $ = (id) => document.getElementById(id);
const PROVIDERS = { github: 'GitHub', aad: 'Microsoft' };
const ADMIN_ONLY = 'Only an admin can open this';
const AGAIN_URL = '/settings.html?again=1#logins';
const RELOAD_MS = 2000; // long enough to read "Updated to"
let users = [];
let loadSeq = 0; // only the newest read of the list is shown
let settings = {}; // the last GET /api/settings
let proxyChange = null; // its last trial of the nginx address
let exportState = 'none';
let exportRun = 0; // only the newest watch of the export goes on
let updateRun = 0; // only the newest watch of the update goes on
let admin = false;
let drive = null; // the last shape of GET /api/settings/onedrive
let driveLoaded; // the first read of OneDrive
let driveRun = 0; // only the newest answer about OneDrive is shown
let driveTimer;
let logins = null; // the last answer of GET /api/logins
let loginsRead; // its first read
let loginsLoaded; // and what the return from a provider says after it
let me = ''; // provider:userId of this session

const el = (tag, className, value) => {
  const node = document.createElement(tag);
  if (className) node.className = className;
  if (value !== undefined) node.textContent = value;
  return node;
};

startServiceWorker();
mountAir(document.querySelector('header'));
start();

async function start() {
  const header = renderAuthLink($('auth-link'));
  const principal = await getPrincipal();
  if (!principal) return showAuthProblem($('banner'));
  admin = isAdmin(principal);
  setUpOneDrive();
  me = `${principal.identityProvider}:${principal.userId}`;
  setUpLogins();
  if (!admin) return adminOnly();
  await header; // its request count must not overwrite a newer one
  $('users').hidden = false;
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
  $('users').hidden = true;
  $('config').hidden = true;
  $('move').hidden = true;
  $('version').hidden = true;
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
  node.setAttribute('aria-label', `${label} ${displayName(user)}`);
  node.addEventListener('click', () => onClick(node.closest('li')));
  return node;
}

function card(user, facts) {
  const li = el('li', 'item');
  li.dataset.id = `${user.provider}:${user.userId}`;
  const parts = [PROVIDERS[user.provider] ?? user.provider];
  if (user.name && user.login) parts.push(user.login);
  li.append(el('h3', '', displayName(user)), el('p', 'meta', [...parts, ...facts].join(' · ')));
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
  const actions = el('div', 'actions');
  if (user.status === 'declined') {
    actions.append(button('Accept', user, setStatus(user, 'active'), ''));
  } else {
    const label = el('label', 'check');
    const box = el('input');
    box.type = 'checkbox';
    box.setAttribute('role', 'switch');
    box.setAttribute('aria-label', `Admin role for ${displayName(user)}`);
    box.checked = user.role === 'admin';
    box.addEventListener('change', () => run(li, () => changeUser(user, { role: box.checked ? 'admin' : 'user' })));
    label.append(box, ' Admin');
    actions.append(label, user.status === 'blocked'
      ? button('Unblock', user, setStatus(user, 'active'))
      : button('Block', user, setStatus(user, 'blocked')));
  }
  actions.append(button('Delete', user, () => confirmDelete(user, li), 'secondary danger'));
  li.append(actions);
  if (isLastAdmin(user, users)) {
    const reason = el('p', 'meta reason', LAST_ADMIN_REASON);
    reason.id = 'last-admin-reason';
    for (const control of actions.querySelectorAll('button, input')) {
      control.disabled = true;
      control.setAttribute('aria-describedby', reason.id);
    }
    li.append(reason);
  }
  return li;
}

function confirmDelete(user, li) {
  const dialog = $('delete-dialog');
  $('delete-question').textContent = `Delete ${displayName(user)}? Their items go too. This cannot be undone.`;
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

const forms = () => [...document.querySelectorAll('#config form')];
const inputs = (form) => [...form.querySelectorAll('[data-setting]')];
const labelOf = (name) => document.querySelector(`[data-setting="${name}"]`)?.labels[0].textContent;

function setUpSettings() {
  for (const form of forms()) {
    form.addEventListener('submit', (event) => {
      event.preventDefault();
      save(form);
    });
    form.querySelector('[data-check]')?.addEventListener('click', () => check(form));
  }
}

/** Reads the settings and shows them. Only the fields of `filled` get the server values, so other input stays. */
async function loadSettings(filled = forms()) {
  const { status, body } = await readSettings();
  if (status === 401) return showAuthProblem($('banner'));
  if (status === 404) return; // a host without stored settings (D47)
  if (status !== 200 || !body?.settings) {
    if (status !== 403) $('settings-status').textContent = 'Could not load the settings.';
    return;
  }
  settings = body.settings;
  proxyChange = body.proxyChange ?? null;
  $('backfill').textContent = body.backfill ? `Older links get the new version: ${body.backfill.left} left` : '';
  $('backfill').hidden = !body.backfill;
  for (const input of filled.flatMap(inputs)) input.value = fieldValue(input.dataset.setting, settings[input.dataset.setting]);
  for (const line of document.querySelectorAll('[data-state]')) line.textContent = stateText(line.dataset.state, settings[line.dataset.state]);
  const warning = tokenWarning(settings['claude.token']);
  $('token-warning').textContent = warning;
  $('token-warning').hidden = !warning;
  renderCallbacks();
  $('config').hidden = false;
  if (proxyChange?.state === 'pending' && !followsProxy) watchProxy(proxyChange.address);
}

let followsProxy = false;

async function watchProxy(address, earlier) {
  const form = document.querySelector('[data-section="nginx"]');
  const out = form.querySelector('[data-result]');
  followsProxy = true;
  busy(true, form);
  out.textContent = `Checking ${address}\u2026 When it does not work, the old address comes back within 10 minutes.`;
  const outcome = await followProxy(address, { earlier });
  if (outcome !== 'unknown') await loadSettings([form]);
  busy(false, form);
  followsProxy = false;
  out.textContent = {
    kept: `${address} works.`,
    reverted: `${address} did not work. The old address is back.`,
    unknown: `The server did not answer. It puts the old address back when ${address} does not work.`,
  }[outcome];
}

function renderCallbacks() {
  const urls = callbackUrls(settings.publicAddress?.value);
  $('callbacks').hidden = urls.length === 0;
  $('callback-list').replaceChildren(...urls.map(([provider, url]) => {
    const li = el('li', 'callback');
    const copy = el('button', 'secondary small', 'Copy');
    copy.type = 'button';
    copy.setAttribute('aria-label', `Copy the ${provider} callback address`);
    copy.addEventListener('click', () => navigator.clipboard.writeText(url).then(
      () => { copy.textContent = 'Copied'; },
      () => { copy.textContent = 'Select and copy it'; },
    ));
    li.append(el('span', '', `${provider}: `), el('code', '', url), copy);
    return li;
  }));
}

const changesOf = (form) => changedSettings(settings, Object.fromEntries(inputs(form).map((i) => [i.dataset.setting, i.value])));

function settingFailure(result) {
  const label = labelOf(result.body?.name);
  return label ? `${label}: ${failureText(result)}` : failureText(result);
}

function busy(value, form) {
  // A save restarts the server: no other section may send meanwhile.
  for (const button of document.querySelectorAll('#config .actions button')) button.disabled = value;
  for (const input of inputs(form)) input.disabled = value;
}

const CHECKED = { github: 'GitHub', microsoft: 'Microsoft', claude: 'Claude token' };
const VERDICTS = { valid: 'works', wrong: 'is wrong', 'wrong-accounts': 'does not accept this app with this choice of accounts: check the client id, and choose the same as \u201cSupported account types\u201d', unreachable: 'could not be checked: the provider did not answer' };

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

async function save(form) {
  const out = form.querySelector('[data-result]');
  const changes = changesOf(form);
  if (Object.keys(changes).length === 0) {
    out.textContent = 'Nothing changed.';
    return;
  }
  busy(true, form);
  out.textContent = 'Saving\u2026';
  const result = await saveSettings(changes);
  if (result.status !== 202) {
    busy(false, form);
    out.textContent = settingFailure(result);
    return;
  }
  if (result.body?.proxyTrial) return watchProxy(changes.proxyAddress, proxyChange?.until);
  for (const input of inputs(form)) if (SECRETS.has(input.dataset.setting)) input.value = '';
  // After a new public address this page's own address can stop working.
  const moved = changes.publicAddress ? ` If this page does not come back, open ${changes.publicAddress}.` : '';
  out.textContent = `Restarting\u2026 this takes up to a minute.${moved}`;
  const back = await waitForRestart();
  if (back) await loadSettings([form]);
  busy(false, form);
  out.textContent = back
    ? 'Saved and restarted. The worker uses the change after its current job.'
    : `Saved, but the restart is not done after 60 seconds. On the server, run: ${STATUS_COMMAND}.${moved}`;
}

function showVersion({ text, reason = '', offer = false }, notesUrl) {
  $('version').hidden = false;
  // The same words again would be announced again.
  if ($('version-state').textContent !== text) $('version-state').textContent = text;
  $('version-reason').textContent = reason;
  $('version-reason').hidden = !reason;
  if (!offer && $('version-offer').contains(document.activeElement)) $('version-heading').focus();
  $('version-offer').hidden = !offer;
  if (offer) $('version-notes').href = notesUrl;
}

async function loadVersion() {
  const { status, body } = await readUpdate();
  if (status === 401) return showAuthProblem($('banner'));
  if (status === 403 || status === 404) return; // no admin, or a host without updates (D47)
  if (status !== 200 || !body?.state) return showVersion(versionView({ state: 'idle' }));
  if (!body.current) return; // not installed from a release: nothing to say
  showVersion(versionView(body), body.notesUrl);
  if (body.state === 'running') watchUpdate();
}

async function watchUpdate() {
  const run = ++updateRun;
  const { status, body } = await followUpdate();
  if (run !== updateRun) return;
  if (status === 401) {
    $('version').hidden = true;
    return showAuthProblem($('banner'));
  }
  if (status === 403) return adminOnly();
  if (status === 0) return showVersion({ text: 'The server has not answered for 5 minutes. Load this page again later.' });
  if (body.state !== 'done') return showVersion(versionView(body), body.notesUrl);
  showVersion({ text: `Updated to ${body.to ?? body.current}` });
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
  showVersion(versionView({ state: 'running' }));
  $('version-heading').focus(); // the button is gone
  watchUpdate();
}

function showExport(state, { size, message } = {}) {
  const before = exportState;
  exportState = state;
  $('move').hidden = false;
  $('export-form').hidden = state === 'running' || state === 'ready';
  const link = $('export-download');
  link.hidden = state !== 'ready';
  if (state === 'ready') link.textContent = `Download (${sizeText(size)})`;
  if (state === before) return; // the same words again would be announced again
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
    if (status === 200) showExport(body.state, body);
    else if (status === 404 && body?.error === 'no-export') showExport('none');
    else if (status === 403 || status === 404) return; // a host without export (D47)
    if ((status === 200 || status === 404) && !['running', 'ready'].includes(exportState)) return;
    await new Promise((resolve) => { setTimeout(resolve, exportState === 'ready' ? 5000 : 1000); });
    if (run !== exportRun) return;
  }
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
  $('onedrive-copy').addEventListener('click', copyCode);
  driveLoaded = loadOneDrive();
}

async function copyCode() {
  try {
    await navigator.clipboard.writeText($('onedrive-code').textContent);
    $('onedrive-copy').textContent = 'Copied';
  } catch {
    $('onedrive-copy').textContent = 'Select and copy it';
  }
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
    $('onedrive').hidden = true;
    return sayNothingForUser();
  }
  if (!body?.state) return oneDriveFailed(status);
  drive = body;
  say('onedrive-result', '');
  renderOneDrive();
  return true;
}

/** The server did not answer: what it showed last stays, and the page asks again while something runs. */
function oneDriveFailed(status) {
  $('onedrive').hidden = false;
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
  card.hidden = !available && !admin;
  sayNothingForUser();
  $('onedrive-unavailable').hidden = available;
  $('onedrive-intro').hidden = state !== 'not-connected';
  $('onedrive-signin').hidden = state !== 'signing-in';
  if (signIn && $('onedrive-code').textContent !== signIn.userCode) {
    $('onedrive-code').textContent = signIn.userCode;
    $('onedrive-code-spelled').textContent = `Code: ${spelled(signIn.userCode)}`;
    $('onedrive-copy').textContent = 'Copy';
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
    if (event.persisted) for (const button of $('login-add').querySelectorAll('button')) button.disabled = false;
  });
  loginsRead = loadLogins();
  loginsLoaded = loginsRead.then(afterReturn);
}

async function loadLogins() {
  const { status, body } = await readLogins();
  if (status === 401) return void showAuthProblem($('banner'));
  if (status === 403 || status === 404) return; // no access, or a host without logins (D47)
  $('logins').hidden = false;
  if (status !== 200 || !body?.logins) {
    say('logins-result', 'Could not load your logins. Load this page again.');
    return;
  }
  logins = body;
  for (const login of logins.logins) if (login.current) markUsed(login);
  renderLogins();
  return true;
}

function loginRow(login) {
  const provider = PROVIDER_NAMES[login.provider] ?? login.provider;
  const li = el('li', 'item');
  li.dataset.provider = login.provider;
  li.append(el('h3', '', provider));
  const facts = [login.name, login.current ? 'this session' : null].filter(Boolean);
  if (facts.length) li.append(el('p', 'meta', facts.join(' \u00b7 ')));
  const actions = el('div', 'actions');
  const remove = el('button', 'secondary danger', 'Remove');
  remove.type = 'button';
  remove.setAttribute('aria-label', `Remove ${provider}`);
  remove.addEventListener('click', () => confirmRemove(login));
  actions.append(remove);
  li.append(actions);
  const reason = removeBlock(login, logins.logins);
  if (reason) {
    const line = el('p', 'meta reason', reason);
    line.id = `login-reason-${login.provider}`;
    remove.disabled = true;
    remove.setAttribute('aria-describedby', line.id);
    li.append(line);
  }
  return li;
}

/** A button to add each provider that is on and missing. An admin also sees the providers that have no app yet. */
function addControls() {
  const have = new Set(logins.logins.map((l) => l.provider));
  return Object.entries(PROVIDER_NAMES).filter(([id]) => !have.has(id)).map(([id, provider]) => {
    if (logins.available.includes(id)) {
      const add = el('button', '', `Add ${provider}`);
      add.type = 'button';
      add.dataset.provider = id;
      add.addEventListener('click', () => addLogin(id, add));
      return add;
    }
    if (!admin) return null;
    const line = el('p', 'meta', `${provider}: `);
    const link = el('a', '', 'Set it up under Sign-in');
    link.href = '#signin-heading';
    link.setAttribute('aria-label', `Set it up under Sign-in: ${provider}`);
    line.append(link);
    return line;
  }).filter(Boolean);
}

function renderLogins() {
  $('login-list').replaceChildren(...logins.logins.map(loginRow));
  $('login-add').replaceChildren(...addControls());
}

/** The return from the provider (`?login=`): says what happened, or asks about the merge. */
async function afterReturn(loaded) {
  const query = new URLSearchParams(location.search);
  if (loaded && query.has('again')) return goOn();
  const result = query.get('login');
  if (!loaded || !result) return;
  if (result === 'offer') return showOffer();
  const added = logins.logins.find((l) => !l.current);
  if (result === 'added' && added) {
    markUsed(added);
    renderLogins();
  }
  forgetReturn();
  say('logins-result', returnText(result, added) ?? '');
  $('logins-heading').focus();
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
    say('logins-result', goOnText(wanted));
    $('login-merge').focus();
    return;
  }
  const button = wanted.action === 'add'
    ? $('login-add').querySelector(`button[data-provider="${wanted.provider}"]`)
    : $('login-list').querySelector(`li[data-provider="${wanted.provider}"] button:enabled`);
  say('logins-result', button ? goOnText(wanted) : 'You are signed in again.');
  (button ?? $('logins-heading')).focus();
}

/** The server refused a change of the logins: offers a new sign-in with each login of the user. */
async function askAgain(action, provider) {
  const on = await getProviders();
  const buttons = signInButtons(logins.logins.map((l) => l.provider).filter((p) => on.includes(p)), AGAIN_URL, true);
  buttons.addEventListener('click', (event) => {
    if (event.target.closest('a')) keepWanted({ user: me, action, provider });
  });
  $('login-again-buttons').replaceChildren(buttons);
  say('logins-result', '');
  $('login-again').hidden = false;
  $('login-again').focus();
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
  $('login-offer').focus();
}

function offerBusy(value) {
  $('login-merge').disabled = value;
  $('login-leave').disabled = value;
}

function endOffer(words) {
  $('login-offer').hidden = true;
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
  $('login-again').hidden = true;
}

async function merge() {
  dropAskAgain();
  offerBusy(true);
  say('logins-result', 'Bringing together\u2026');
  const response = await acceptOffer();
  offerBusy(false);
  if (response.body?.error === 'sign-in-again') return askAgain('merge', $('login-offer').dataset.provider);
  if (response.status !== 200) {
    if (response.body?.error === 'no-offer') return offerGone($('login-offer').dataset.provider);
    if (response.body?.error === 'not-allowed') return endOffer(mergeFailure(response));
    say('logins-result', mergeFailure(response));
    $('login-merge').focus();
    return;
  }
  const provider = $('login-offer').dataset.provider;
  await loadLogins();
  const added = logins.logins.find((l) => l.provider === provider);
  if (added) markUsed(added);
  renderLogins();
  const { items } = response.body ?? {};
  endOffer(`Brought together. ${items} ${items === 1 ? 'link' : 'links'} came to yours. You can sign in with both.`);
}

async function leave() {
  dropAskAgain();
  offerBusy(true);
  const response = await leaveOffer();
  if (response.status !== 204 && response.body?.error !== 'no-offer') {
    offerBusy(false);
    say('logins-result', failureText(response));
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

async function addLogin(provider, button) {
  dropAskAgain();
  button.disabled = true;
  say('logins-result', '');
  const response = await startLogin(provider);
  if (response.status === 200 && response.body?.url) return location.assign(response.body.url);
  button.disabled = false;
  if (response.body?.error === 'sign-in-again') return askAgain('add', provider);
  say('logins-result', failureText(response));
  if (response.body?.error === 'has-provider') await loadLogins();
  $('logins-heading').focus();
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
  dropAskAgain();
  say('logins-result', '');
  const response = await removeLogin(login.provider);
  if (response.body?.error === 'sign-in-again') return askAgain('remove', login.provider);
  if (response.status !== 204) {
    if (response.status) await loadLogins(); // offline, what the page shows stays
    say('logins-result', failureText(response));
    $('logins-heading').focus();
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

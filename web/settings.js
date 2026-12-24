// Settings page. The stored settings (capture contract v15) are one form per section; Save waits for the restart.
// Section Users (capture contract v14): requests on top, the list, add by GitHub name, role, block and
// delete. After every change the list is read again, so it shows what the server has. Text is set with textContent (D21).
import { getPrincipal, renderAuthLink, showAuthProblem, startServiceWorker } from './lib/page.js';
import { mountAir } from './lib/scene.js';
import {
  addUser, changeUser, deleteUser, displayName, failureText, isAdmin, isLastAdmin, LAST_ADMIN_REASON, listUsers,
  openRequests, setRequestCount,
} from './lib/users.js';
import {
  callbackUrls, changedSettings, checkSettings, fieldValue, readSettings, saveSettings, SECRETS, STATUS_COMMAND,
  stateText, tokenWarning, waitForRestart,
} from './lib/settings.js';

const $ = (id) => document.getElementById(id);
const PROVIDERS = { github: 'GitHub', aad: 'Microsoft' };
const ADMIN_ONLY = 'Only an admin can open this';
let users = [];
let loadSeq = 0; // only the newest read of the list is shown
let settings = {}; // the last GET /api/settings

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
  if (!isAdmin(principal)) return adminOnly();
  await header; // its request count must not overwrite a newer one
  $('users').hidden = false;
  $('add-user').addEventListener('submit', add);
  setUpSettings();
  await Promise.all([load(), loadSettings()]);
}

function adminOnly() {
  $('users').hidden = true;
  $('config').hidden = true;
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
    form.querySelector('[data-check]').addEventListener('click', () => check(form));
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
  for (const input of filled.flatMap(inputs)) input.value = fieldValue(input.dataset.setting, settings[input.dataset.setting]);
  for (const line of document.querySelectorAll('[data-state]')) line.textContent = stateText(line.dataset.state, settings[line.dataset.state]);
  const warning = tokenWarning(settings['claude.token']);
  $('token-warning').textContent = warning;
  $('token-warning').hidden = !warning;
  renderCallbacks();
  $('config').hidden = false;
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
const VERDICTS = { valid: 'works', wrong: 'is wrong', unreachable: 'could not be checked: the provider did not answer' };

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

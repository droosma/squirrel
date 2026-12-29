// Setup page of a new server (capture contract v16): the key, then one step at a time. The steps save to the server;
// this tab only remembers which steps were passed (no values). Text is set with textContent (D21).
// The first step can instead bring over another server from one file (capture contract v21).
import { failureText } from './lib/users.js';
import { callbackUrls, changedSettings, fieldValue, restartWait, SECRETS, sentence, STATUS_COMMAND, stateText } from './lib/settings.js';
import {
  APP_PAGES, applySettings, checkStep, claim, firstOpenStep, hasLogin, linkKey, nginxBlock, publicCheckText, readState, readyLogins,
  saveStep, startPublicCheck, STEPS, unlock, unlockFailure, wrongLogins, arrivedText, readImport, startImport, uploadExport, uploadFailure,
  waitForProxy,
} from './lib/setup.js';
import { keepFocus, whileRestarting } from './lib/restart-dialog.js';

const $ = (id) => document.getElementById(id);
const PASSED = 'squirrel.setup.passed';
const APPLIED = 'squirrel.setup.applied';

let settings = {};
let lastCheck = null;
let watching = 0; // only the newest public check is polled
let linking = 0; // only the newest run adds sign-in links
let opened; // the page load and then each link, one after the other
let sent = null; // the file of the last good upload
let kept = false; // the server has a file to import
const passed = new Set(JSON.parse(sessionStorage.getItem(PASSED) ?? '[]'));

const el = (tag, className, value) => {
  const node = document.createElement(tag);
  if (className) node.className = className;
  if (value !== undefined) node.textContent = value;
  return node;
};
const section = (step) => document.querySelector(`[data-step="${step}"]`);
const inputs = (form) => [...form.querySelectorAll('[data-setting]')];
const fields = (form) => Object.fromEntries(inputs(form).map((i) => [i.dataset.setting, i.value]));
const result = (step) => section(step).querySelector('[data-result]');
const shown = () => document.querySelector('[data-step]:not([hidden])')?.dataset.step;

function keep(step) {
  passed.add(step);
  sessionStorage.setItem(PASSED, JSON.stringify([...passed]));
}

function show(step) {
  watching++;
  for (const node of document.querySelectorAll('[data-step]')) node.hidden = node.dataset.step !== step;
  const number = STEPS.indexOf(step);
  $('progress').textContent = number < 0 ? '' : `Step ${number + 2} of ${STEPS.length + 1}`;
  if (step === 'key') return $('f-key').focus();
  if (step === 'closed') return;
  result(step).textContent = '';
  if (step === 'signin') clearWrong();
  if (step === 'check') renderCheck();
  if (step === 'finish') renderLinks();
  gate();
  section(step).querySelector('h2').focus();
}

/** Next is off while the step lacks what it needs. */
function gate() {
  const bring = document.querySelector('input[name="start"]:checked').value === 'bring';
  const start = section('start').querySelector('[type="submit"]');
  $('bring').hidden = !bring;
  start.textContent = bring ? 'Bring it over' : 'Next';
  $('bring-proxy').hidden = settings.proxyAddress?.isSet !== false;
  start.disabled = bring && (!$('f-export-password').value || !($('f-export').files.length || kept)
    || (!$('bring-proxy').hidden && !$('f-bring-proxy').value.trim()));
  const signin = section('signin').querySelector('form');
  signin.querySelector('[type="submit"]').disabled = !hasLogin(settings, fields(signin));
  section('address').querySelector('[type="submit"]').disabled = !$('f-publicAddress').value.trim() || !$('f-proxyAddress').value.trim();
  section('claude').querySelector('[type="submit"]').disabled = !$('f-claude-token').value.trim() && settings['claude.token']?.source !== 'stored';
}

/** Answers that end the step: the session or the setup is over. */
function ended(status) {
  if (status === 401) {
    show('key');
    $('key-result').textContent = 'The session ended. Run squirrel-setup on the server for a new key.';
    return true;
  }
  if (status === 404) {
    show('closed');
    return true;
  }
  return false;
}

/**
 * Reads the state and fills the fields. Secrets never come back, so their fields stay empty.
 * `first`: the read on page load, where 401 only says that the key is not entered yet.
 */
async function load({ first = false } = {}) {
  const { status, body } = await readState();
  if (status !== 200 || !body?.settings) {
    if (first && status === 401) show('key');
    else if (!ended(status)) $('banner').textContent = 'Could not reach the server. Reload the page.';
    $('banner').hidden = status === 401 || status === 404;
    return false;
  }
  settings = body.settings;
  lastCheck = body.publicCheck;
  for (const input of document.querySelectorAll('[data-setting]')) input.value = fieldValue(input.dataset.setting, settings[input.dataset.setting]);
  for (const line of document.querySelectorAll('[data-state]')) line.textContent = stateText(line.dataset.state, settings[line.dataset.state]);
  renderCallbacks();
  return true;
}

/** The step to go on with. An import that runs, or that failed before a step was chosen, comes first. */
async function resume() {
  const { status, body } = await readImport();
  const state = status === 200 ? body?.state : null;
  if (state === 'running') return watchImport();
  if (state === 'failed' && !passed.has('start')) return importFailed(body.message);
  show(firstOpenStep(settings, passed));
}

/** An import brings its own login keys: a reload has no session any more, only the cookie of the import. */
async function resumeImport() {
  const { status, body } = await readImport();
  if (status !== 200 || shown() !== 'key') return;
  if (body?.state === 'running') watchImport();
  else if (body?.state === 'done') arrived(body);
}

/** Sends the file, unless the server has it already, and then its password. */
async function bring() {
  const file = $('f-export').files[0];
  const out = result('start');
  const button = section('start').querySelector('[type="submit"]');
  const password = $('f-export-password').value;
  busy(true, 'start');
  if (!$('bring-proxy').hidden) {
    const saved = await saveProxy($('f-bring-proxy').value.trim(), 'start');
    if (!saved) return busy(false, 'start');
    busy(true, 'start');
  }
  if (file && file !== sent) {
    out.textContent = 'Sending the file\u2026';
    $('upload').hidden = false;
    const upload = await uploadExport(file, (percent) => {
      $('upload-progress').value = percent;
      $('upload-percent').textContent = `${percent}%`;
    });
    $('upload').hidden = true;
    out.textContent = '';
    if (upload.status !== 204) {
      busy(false, 'start');
      if (upload.body?.error === 'import-running') return watchImport();
      if (ended(upload.status)) return;
      out.textContent = uploadFailure(upload);
      return button.focus();
    }
    sent = file;
    kept = true;
  }
  const response = await startImport(password);
  if (response.status === 202 || response.body?.error === 'import-running') {
    busy(false, 'start');
    return watchImport();
  }
  if (response.body?.error === 'no-file') {
    sent = null;
    kept = false;
  }
  busy(false, 'start');
  if (ended(response.status)) return;
  out.textContent = response.body?.error === 'no-file'
    ? 'The server no longer has the file. Choose it and press \u201cBring it over\u201d again.'
    : failureText(response);
  button.focus();
}

/** Reads the import every second. The server restarts on the way, so no answer is no error. */
async function watchImport() {
  show('moving');
  const run = watching;
  let refusals = 0;
  while (run === watching) {
    await new Promise((resolve) => { setTimeout(resolve, 1000); });
    const { status, body } = await readImport();
    if (run !== watching) return;
    if (status === 200 && body?.state === 'done') return arrived(body);
    if (status === 200 && body?.state === 'failed') return importFailed(body.message);
    // The server is there and does not know this browser any more: waiting does not help.
    refusals = status === 401 || status === 404 ? refusals + 1 : 0;
    if (refusals === 5) return ended(status);
  }
}

function arrived({ items, users }) {
  $('moved-heading').textContent = arrivedText(items, users);
  $('moved-here').textContent = location.host;
  show('moved');
}

function importFailed(message) {
  kept = true;
  document.querySelector('input[name="start"][value="bring"]').checked = true;
  $('f-export-password').value = '';
  show('start');
  const again = $('f-export').files.length ? '' : ' The server still has the file: you do not have to choose it.';
  result('start').textContent = `The import did not work: ${sentence(message)} To try again, type the password.${again}`;
  $('f-export-password').focus();
}

function renderCallbacks() {
  $('callback-list').replaceChildren(...callbackUrls(settings.publicAddress?.value).map(([provider, url]) => {
    const li = el('li', 'callback');
    const app = el('a', '', `Make the ${provider} app`);
    app.href = APP_PAGES[provider];
    app.target = '_blank';
    app.rel = 'noreferrer';
    li.append(el('span', '', `${provider}: `), el('code', '', url), copyButton(`Copy the ${provider} callback address`, () => url), app);
    return li;
  }));
}

function copyButton(label, read) {
  const copy = el('button', 'secondary small', 'Copy');
  copy.type = 'button';
  copy.setAttribute('aria-label', label);
  // Setup runs over plain HTTP (D128), where a browser has no clipboard.
  copy.addEventListener('click', async () => {
    try {
      await navigator.clipboard.writeText(read());
      copy.textContent = 'Copied';
    } catch {
      copy.textContent = 'Select and copy it';
    }
  });
  return copy;
}

function renderCheck() {
  $('nginx').textContent = nginxBlock(settings.publicAddress?.value, location.host);
  // Back and Next keep the link of a running check. A reload has lost its address.
  $('open-check').hidden = lastCheck?.result !== 'pending' || !$('open-check').href;
  showCheck(lastCheck);
  pollCheck();
}

function showCheck(check) {
  lastCheck = check;
  $('use-proxy').hidden = !(check?.result === 'wrong-proxy' && check.detail);
  const { text, error } = publicCheckText(check);
  $('check-outcome').textContent = text;
  $('check-outcome').className = error ? 'error' : 'status';
}

async function runCheck() {
  // Opened before the request: a browser blocks a tab that opens later.
  const tab = window.open('', '_blank');
  if (tab) tab.opener = null;
  const { status, body } = await startPublicCheck();
  if (status !== 200) {
    tab?.close();
    if (!ended(status)) result('check').textContent = failureText({ status, body });
    return;
  }
  result('check').textContent = '';
  if (tab) tab.location = body.url;
  $('open-check').href = body.url;
  $('open-check').hidden = false;
  showCheck({ result: 'pending' });
  await pollCheck();
}

/** Reads the state every second while the last check is pending, until a newer run or another step takes over. */
async function pollCheck() {
  const run = ++watching;
  while (run === watching && lastCheck?.result === 'pending') {
    await new Promise((resolve) => { setTimeout(resolve, 1000); });
    const state = await readState();
    if (run !== watching) return;
    if (ended(state.status)) return;
    if (state.status === 200) showCheck(state.body.publicCheck);
  }
}

function busy(value, step) {
  for (const control of section(step).querySelectorAll('button, input, select')) control.disabled = value;
  if (!value) gate();
}

function clearWrong() {
  for (const node of section('signin').querySelectorAll('[data-wrong]')) node.textContent = '';
  for (const input of section('signin').querySelectorAll('[aria-invalid]')) input.removeAttribute('aria-invalid');
  $('go-on').hidden = true;
}

/** Says at the secret field which provider refuses its pair, and offers to go on with it. */
function showWrong(logins) {
  for (const { field, text } of logins) {
    const input = document.querySelector(`[data-setting="${field}"]`);
    input.setAttribute('aria-invalid', 'true');
    document.querySelector(`[data-wrong="${field}"]`).textContent = text;
  }
  $('go-on').hidden = false;
  document.querySelector(`[data-setting="${logins[0].field}"]`).focus();
}

async function proxyApplied(address, step) {
  const refocus = keepFocus();
  busy(true, step);
  result(step).textContent = '';
  const late = `The server does not use ${address} after 60 seconds. On the server, run: ${STATUS_COMMAND}.`;
  const back = await whileRestarting(() => waitForProxy(address), { lost: () => ({ text: late }) });
  busy(false, step);
  refocus();
  result(step).textContent = back ? '' : late;
  return back;
}

async function saveProxy(address, step) {
  const response = await saveStep({ proxyAddress: address });
  if (response.status !== 200) {
    refused(step, response);
    return false;
  }
  if (response.body?.restarting && !await proxyApplied(address, step)) return false;
  return load();
}

async function useProxy() {
  const address = lastCheck.detail;
  watching++;
  if (!await saveProxy(address, 'check')) return;
  renderCheck();
  result('check').textContent = `nginx is now ${address}. Check the public address again.`;
}

/** Says why a check or a save of a step was refused. */
function refused(step, response) {
  if (ended(response.status)) return;
  const label = document.querySelector(`[data-setting="${response.body?.name}"]`)?.labels[0].textContent;
  result(step).textContent = label ? `${label}: ${failureText(response)}` : failureText(response);
}

/** Saves what the step changed and opens the next one. The sign-in step asks the providers first, unless `anyway`. */
async function submit(form, step, { anyway = false } = {}) {
  const changes = changedSettings(settings, fields(form));
  if (Object.keys(changes).length > 0) {
    result(step).textContent = '';
    if (step === 'signin') clearWrong();
    busy(true, step);
    if (step === 'signin' && !anyway) {
      result(step).textContent = 'Checking\u2026';
      const check = await checkStep(changes);
      result(step).textContent = '';
      // A check that fails itself says nothing about the pair, like `unreachable`: the save goes on.
      if ([400, 401, 404].includes(check.status)) {
        busy(false, step);
        return refused(step, check);
      }
      const wrong = wrongLogins(check.body?.checks);
      if (wrong.length > 0) {
        busy(false, step);
        return showWrong(wrong);
      }
    }
    const response = await saveStep(changes);
    busy(false, step);
    if (response.status !== 200) return refused(step, response);
    sessionStorage.removeItem(APPLIED);
    if (response.body?.restarting && !await proxyApplied(changes.proxyAddress, step)) return;
    for (const input of inputs(form)) if (SECRETS.has(input.dataset.setting)) input.value = '';
    if (!await load()) return;
  }
  next(step);
}

function next(step) {
  keep(step);
  show(STEPS[STEPS.indexOf(step) + 1]);
}

/** Restarts the server with the saved values, when something was saved since the last restart. */
async function restart(step) {
  if (sessionStorage.getItem(APPLIED)) return true;
  const refocus = keepFocus();
  busy(true, step);
  result(step).textContent = '';
  const late = `The restart is not done after 60 seconds. On the server, run: ${STATUS_COMMAND}.`;
  let applied;
  let back;
  await whileRestarting(async () => {
    applied = applied ? { ...applied, ok: await back() } : await applySettings();
    back ??= restartWait({ down: applied.down });
    return applied;
  }, {
    outcome: ({ ok, status }) => {
      if (ok) return 'back';
      return status === 202 ? 'lost' : 'stop';
    },
    lost: () => ({ text: late }),
  });
  busy(false, step);
  refocus();
  if (applied.ok) {
    sessionStorage.setItem(APPLIED, '1');
    result(step).textContent = '';
    return true;
  }
  if (!ended(applied.status)) {
    result(step).textContent = applied.status === 202 ? late : failureText(applied);
  }
  return false;
}

/** One sign-in link per provider. Its ticket makes the person who signs in the admin (D127). */
async function renderLinks() {
  const run = ++linking;
  const links = $('sign-in-links');
  links.replaceChildren();
  let inactive = false;
  for (const { provider, label } of readyLogins(settings)) {
    let response = await claim(provider);
    if (run !== linking) return;
    // The saved login is not active yet, for example after a reload before the restart.
    if (response.status === 409 && !inactive) {
      inactive = true;
      sessionStorage.removeItem(APPLIED);
      if (!await restart('finish') || run !== linking) return;
      response = await claim(provider);
      if (run !== linking) return;
    }
    if (ended(response.status)) return;
    if (response.status !== 200) {
      result('finish').textContent = `${label}: ${failureText(response)}`;
      continue;
    }
    const link = el('a', `oauth${provider === 'github' ? ' oauth-github' : ''}`, `Sign in with ${label}`);
    link.href = response.body.url;
    links.append(link);
  }
}

/** Opens the session with a key, typed or from a link. */
async function enter(key) {
  $('key-result').textContent = '';
  const response = await unlock(key);
  if (response.status !== 200) {
    show('key');
    $('key-result').textContent = unlockFailure(response);
    return;
  }
  // A new key starts a new setup.
  passed.clear();
  sent = null;
  kept = false;
  sessionStorage.removeItem(PASSED);
  sessionStorage.removeItem(APPLIED);
  $('f-key').value = '';
  if (await load()) await resume();
}

/** Takes the key of a setup link out of the address bar and the history, before any request. */
function takeKey() {
  const key = linkKey(location.hash);
  if (key !== null) history.replaceState(history.state, '', location.pathname + location.search);
  return key;
}

/** A link does not end an open session: the page goes on where it was, and the key is not sent. */
async function follow(key) {
  const { status } = await readState();
  if (status !== 200) return enter(key);
  if ((shown() ?? 'key') === 'key' && await load()) await resume();
}

function setUp() {
  $('key-form').addEventListener('submit', async (event) => {
    event.preventDefault();
    const key = $('f-key').value.trim();
    if (!key) return $('f-key').focus();
    const button = event.target.querySelector('button');
    button.disabled = true;
    await enter(key);
    button.disabled = false;
  });
  const start = section('start').querySelector('form');
  start.addEventListener('submit', (event) => {
    event.preventDefault();
    if (document.querySelector('input[name="start"]:checked').value === 'bring') bring();
    else next('start');
  });
  start.addEventListener('input', gate);
  start.addEventListener('change', gate);
  for (const step of ['address', 'signin', 'claude', 'media']) {
    const form = section(step).querySelector('form');
    form.addEventListener('submit', (event) => {
      event.preventDefault();
      submit(form, step);
    });
    form.addEventListener('input', gate);
  }
  const signin = section('signin').querySelector('form');
  signin.addEventListener('input', clearWrong);
  $('go-on').addEventListener('click', () => submit(signin, 'signin', { anyway: true }));
  for (const button of document.querySelectorAll('[data-skip]')) {
    button.addEventListener('click', () => next(button.closest('[data-step]').dataset.step));
  }
  for (const button of document.querySelectorAll('[data-back]')) {
    button.addEventListener('click', () => show(STEPS[STEPS.indexOf(button.closest('[data-step]').dataset.step) - 1]));
  }
  $('run-check').addEventListener('click', runCheck);
  $('use-proxy').addEventListener('click', useProxy);
  section('check').querySelector('[data-next]').addEventListener('click', async () => {
    watching++;
    if (await restart('check')) next('check');
    else if (!section('check').hidden) pollCheck(); // the restart did not happen: the check can still answer
  });
  $('copy-nginx').append(copyButton('Copy the nginx block', () => $('nginx').textContent));
}

function start() {
  setUp();
  addEventListener('hashchange', () => {
    const key = takeKey();
    if (key) opened = opened.then(() => follow(key));
  });
  const key = takeKey();
  opened = key ? follow(key) : load({ first: true }).then((ok) => (ok ? resume() : resumeImport()));
}

start();

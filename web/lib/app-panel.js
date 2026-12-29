// The three steps of one login provider on the Settings page: a new app, and "Change app". All text is set with textContent (D21).
import { PROVIDER_NAMES } from './logins.js';
import { WAITING_NOTE, whileRestarting } from './restart-dialog.js';
import { changedSettings, checkSettings, restartWait, saveSettings, sentence, stateText, STATUS_COMMAND } from './settings.js';
import {
  accountsFor, accountsNote, appExists, callbackUrl, checkFailure, otherAccounts, PROVIDER_PAGES, SETTING_KEYS,
  turnOffNames, turnOffRefusal,
} from './signin.js';
import { failureText } from './users.js';

const el = (tag, className, value) => {
  const node = document.createElement(tag);
  if (className) node.className = className;
  if (value !== undefined) node.textContent = value;
  return node;
};

/** Shows that a press was heard, also when the words stay the same. */
export function emphasize(node) {
  node.classList.remove('pressed-again');
  void node.offsetWidth; // starts the animation anew
  node.classList.add('pressed-again');
}

const LATE = `Saved, but the restart is not done after 60 seconds. On the server, run: ${STATUS_COMMAND}.`;
const restarted = (options) => whileRestarting(restartWait(), { lost: () => ({ text: LATE }), ...options });

const SECRET_HINTS = { aad: 'Copy the Value, not the Secret ID.', github: '' };

/**
 * `deps`: settings() and oneDriveClientId() as last read; read() reads them again and says whether that worked;
 * reloadLogins(); hasLogin(provider); addLogin(provider, { note }); busy(value); confirmTurnOff(name); off(words);
 * copyButton(name, source).
 */
export function createAppPanel(provider, deps) {
  const name = PROVIDER_NAMES[provider];
  const key = SETTING_KEYS[provider];
  const id = `f-${key}`;
  let chosen = null; // the kind of accounts that the admin picked
  let target = null; // where the focus goes when the fields work again
  let firstSetUp = false; // the first set-up of this app goes on to the provider

  const form = el('form', 'app-panel');
  form.id = `app-${provider}`;
  form.dataset.app = provider;
  form.noValidate = true;
  form.tabIndex = -1;
  form.setAttribute('aria-label', `Set up ${name}`);
  const steps = el('ol', 'steps');
  form.append(steps);

  const step = () => {
    const li = el('li');
    const error = el('p', 'error');
    error.id = `${id}-step${steps.children.length + 1}`;
    error.setAttribute('role', 'alert');
    steps.append(li);
    return { li, error };
  };

  const first = step();
  const intro = el('p');
  const page = el('a', '', `your app at ${name}`);
  page.href = PROVIDER_PAGES[provider];
  page.target = '_blank';
  page.rel = 'noopener noreferrer';
  intro.append('In ', page, provider === 'aad' ? ', add this address, type Web:' : ', set this as the callback address:');
  const address = el('code');
  const copyLine = el('p', 'copy-line');
  copyLine.append(address, ...deps.copyButton('Copy the address', address));
  const noAddress = el('p', 'warning', 'Save the public address of this server first. ');
  const toAddress = el('a', '', 'Go to Address');
  toAddress.href = '#address';
  noAddress.append(toAddress);
  first.li.append(intro, copyLine, noAddress, first.error);

  const field = (part, label, type) => {
    const at = step();
    const input = el('input');
    input.type = type;
    input.id = `${id}-${part}`;
    input.autocomplete = type === 'password' ? 'new-password' : 'off';
    input.autocapitalize = 'none';
    input.spellcheck = false;
    const caption = el('label', '', label);
    caption.htmlFor = input.id;
    const state = el('p', 'meta');
    state.id = `${input.id}-state`;
    input.setAttribute('aria-describedby', `${state.id} ${at.error.id}`);
    at.li.append(caption, input, state, at.error);
    return { input, state, error: at.error };
  };
  const clientId = field('clientId', 'Client ID', 'text');
  const secret = field('clientSecret', 'Client secret', 'password');

  const accountsField = el('div', 'field');
  const accounts = el('select');
  accounts.id = `${id}-accounts`;
  accounts.append(new Option('Personal and work accounts', 'all'), new Option('Only personal accounts', 'personal'));
  const accountsLabel = el('label', '', 'Accounts that sign in with Microsoft');
  accountsLabel.htmlFor = accounts.id;
  accountsField.append(accountsLabel, accounts);
  if (provider === 'aad') form.append(accountsField);

  const status = el('p', 'status');
  status.setAttribute('role', 'status');
  status.dataset.result = '';
  const actions = el('div', 'actions');
  const action = (label, type, className = '') => {
    const button = el('button', `action ${className}`.trim(), label);
    button.type = type;
    actions.append(button);
    return button;
  };
  const submit = action('', 'submit');
  const anyway = action('Save anyway', 'button', 'secondary');
  const off = action('Turn off', 'button', 'secondary danger');
  anyway.hidden = true;
  form.append(status, actions);

  const say = (words) => { status.textContent = words; };

  function clearErrors() {
    for (const error of form.querySelectorAll('.steps .error')) error.textContent = '';
    for (const input of [clientId.input, secret.input]) input.removeAttribute('aria-invalid');
  }

  function fail(numbers, words, result = 'Nothing was saved.') {
    const fields = { 2: clientId, 3: secret };
    const last = numbers.at(-1);
    (last === 1 ? first.error : fields[last].error).textContent = words;
    for (const number of numbers) fields[number]?.input.setAttribute('aria-invalid', 'true');
    say(result);
    target = fields[numbers[0]]?.input ?? form;
    target.focus();
  }

  function refused(result) {
    const part = result.body?.name?.startsWith(`${key}.`) ? result.body.name.slice(key.length + 1) : null;
    if (part === 'clientId') return fail([2], failureText(result));
    if (part === 'clientSecret') return fail([3], failureText(result));
    say(failureText(result));
  }

  /** Shows what the server has now, and keeps what is typed. */
  function sync() {
    const settings = deps.settings();
    const url = callbackUrl(settings.publicAddress?.value, provider);
    address.textContent = url;
    copyLine.hidden = !url;
    noAddress.hidden = Boolean(url);
    const exists = appExists(settings, provider);
    accountsField.hidden = !exists && !chosen;
    if (!chosen) accounts.value = accountsFor({ clientId: clientId.input.value.trim(), settings, oneDriveClientId: deps.oneDriveClientId() });
    off.hidden = !exists;
    submit.textContent = firstSetUp ? 'Save and continue' : 'Save';
    const stored = settings[`${key}.clientSecret`];
    const kept = stored?.isSet ? 'Leave it empty to keep the saved one.' : '';
    secret.state.textContent = [SECRET_HINTS[provider], stored?.source === 'stored' ? `Saved: ${stateText(`${key}.clientSecret`, stored)}.` : '', kept].filter(Boolean).join(' ');
  }

  /** The values of the server in the fields; the secret is never one of them. */
  function fill() {
    chosen = null;
    firstSetUp = !appExists(deps.settings(), provider) && !deps.hasLogin(provider);
    clearErrors();
    say('');
    anyway.hidden = true;
    clientId.input.value = deps.settings()[`${key}.clientId`]?.value ?? '';
    secret.input.value = '';
    sync();
  }

  async function save(force) {
    clearErrors();
    anyway.hidden = true;
    say('Checking\u2026');
    if (!await deps.read()) return say('The server did not answer. Try again.');
    sync();
    const settings = deps.settings();
    const value = clientId.input.value.trim();
    if (!value) return fail([2], 'Type the client ID.');
    if (!secret.input.value.trim() && !settings[`${key}.clientSecret`]?.isSet) return fail([3], 'Type the client secret.');

    let kind = provider === 'aad' ? accountsFor({ clientId: value, settings, oneDriveClientId: deps.oneDriveClientId(), chosen }) : null;
    const changesFor = () => changedSettings(settings, {
      [`${key}.clientId`]: value,
      [`${key}.clientSecret`]: secret.input.value,
      ...(kind ? { 'microsoft.accounts': kind } : {}),
    });
    let changes = changesFor();
    let note = '';
    if (Object.keys(changes).length && !force) {
      let result = await checkSettings(changes);
      if (result.status === 200 && result.body?.checks?.[key] === 'wrong-accounts' && !chosen) {
        kind = otherAccounts(kind);
        note = accountsNote(kind);
        changes = changesFor();
        result = Object.keys(changes).length ? await checkSettings(changes) : { status: 200, body: { checks: {} } };
      }
      const verdict = result.body?.checks?.[key];
      if (result.status >= 500 || verdict === 'unreachable') {
        anyway.hidden = false;
        return say(result.status >= 500
          ? 'The server could not check the values. Nothing was saved.'
          : `${name} could not be checked: the provider did not answer. Nothing was saved.`);
      }
      if (result.status !== 200) return refused(result);
      if (verdict && verdict !== 'valid') {
        const { steps: at, text } = checkFailure(provider, verdict, result.body.wrongFields?.[key]);
        secret.input.value = '';
        return fail(at, text);
      }
    }

    const changed = Object.keys(changes).length > 0;
    if (changed) {
      say('Saving\u2026');
      const result = await saveSettings(changes);
      if (result.status !== 202) return refused(result);
      secret.input.value = '';
      say(note);
      const options = { note: [note, WAITING_NOTE].filter(Boolean).join(' '), leaves: firstSetUp && !deps.hasLogin(provider) };
      if (!await restarted(options)) return say(LATE);
      chosen = null;
      if (!await deps.read()) return say('Saved and restarted, but the server did not answer. Load this page again.');
      await deps.reloadLogins();
      sync();
    }
    secret.input.value = '';
    if (firstSetUp && !deps.hasLogin(provider)) {
      if (!changed) await deps.reloadLogins();
      say('');
      return deps.addLogin(provider, { note });
    }
    say(changed ? [note, 'Saved and restarted.'].filter(Boolean).join(' ') : 'Nothing changed.');
  }

  async function turnOff() {
    clearErrors();
    if (!await deps.confirmTurnOff(name)) return;
    if (!await deps.read()) return say('The server did not answer. Try again.');
    const names = turnOffNames(deps.settings(), provider);
    if (!names.length) return say(`This app comes from the files on the server. Remove it there to turn ${name} off.`);
    const result = await saveSettings(Object.fromEntries(names.map((n) => [n, null])));
    if (result.status !== 202) {
      return say(result.body?.error === 'no-login-left' ? turnOffRefusal(provider) : sentence(failureText(result)));
    }
    say('');
    if (!await restarted()) return say(LATE);
    if (!await deps.read()) return say('Saved and restarted, but the server did not answer. Load this page again.');
    await deps.reloadLogins();
    if (appExists(deps.settings(), provider)) {
      fill();
      return say('The app from the files on the server counts now.');
    }
    deps.off(`${name} is off.`);
  }

  const run = async (task) => {
    const pressed = form.contains(document.activeElement) ? document.activeElement : null;
    target = null;
    deps.busy(true);
    try {
      await task();
    } finally {
      deps.busy(false);
      if (status.textContent) emphasize(status);
      const lost = document.activeElement === document.body;
      if (target) target.focus();
      else if (lost && pressed?.checkVisibility()) pressed.focus();
    }
  };
  form.addEventListener('submit', (event) => {
    event.preventDefault();
    run(() => save(false));
  });
  anyway.addEventListener('click', () => run(() => save(true)));
  off.addEventListener('click', () => run(turnOff));
  form.addEventListener('input', () => {
    anyway.hidden = true;
    sync();
  });
  accounts.addEventListener('input', () => { chosen = accounts.value; });

  return {
    element: form,
    fill,
    sync,
    /** Tells at a step why a sign-in did not work. */
    failAt: (number, words) => fail([number], words, ''),
  };
}

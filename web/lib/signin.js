// The three steps that set up a login provider on the Settings page (capture contract v33). No DOM here.
import { PROVIDER_NAMES } from './logins.js';
import { callbackUrls, fieldValue } from './settings.js';

export const SETTING_KEYS = { aad: 'microsoft', github: 'github' };

export const PROVIDER_PAGES = {
  aad: 'https://entra.microsoft.com/#view/Microsoft_AAD_RegisteredApps/ApplicationsListBlade',
  github: 'https://github.com/settings/developers',
};

/** The address to register at the provider, or '' without a public address. */
export const callbackUrl = (publicAddress, provider) => callbackUrls(publicAddress).find(([name]) => name === PROVIDER_NAMES[provider])?.[1] ?? '';

/** The kind of accounts of a Microsoft app, without a question. `chosen`: what the admin picked under Change app. */
export function accountsFor({ clientId, settings, oneDriveClientId, chosen }) {
  if (chosen) return chosen;
  const saved = fieldValue('microsoft.clientId', settings['microsoft.clientId']);
  if (clientId === saved) return fieldValue('microsoft.accounts', settings['microsoft.accounts']);
  return oneDriveClientId && clientId.toLowerCase() === oneDriveClientId.toLowerCase() ? 'personal' : 'all';
}

export const otherAccounts = (accounts) => (accounts === 'personal' ? 'all' : 'personal');

export function accountsNote(accounts) {
  return accounts === 'personal'
    ? 'Your app is for personal accounts only, so Squirrel set that.'
    : 'Your app is for work and personal accounts, so Squirrel set that.';
}

/** Where a check that did not pass is told: { steps, text }. Step 2: client id. Step 3: client secret. */
export function checkFailure(provider, verdict, field) {
  const name = PROVIDER_NAMES[provider];
  if (verdict === 'wrong-accounts') {
    return { steps: [2], text: `${name} does not take this app with this kind of accounts. Check the client ID.` };
  }
  if (field === 'clientId') return { steps: [2], text: `${name} does not know this client ID.` };
  if (field === 'clientSecret') {
    const hint = provider === 'aad' ? ' Copy the Value, not the Secret ID.' : '';
    return { steps: [3], text: `${name} does not accept this client secret.${hint}` };
  }
  return { steps: [2, 3], text: `${name} does not accept this client ID with this client secret.` };
}

export const ADDRESS_HINT = 'When the provider said that the address does not match, look at step 1.';

export function turnOffRefusal(provider) {
  return `You can not turn off ${PROVIDER_NAMES[provider]}: then no admin could sign in. Connect another login first.`;
}

/** The stored names that turning a provider off removes. */
export function turnOffNames(settings, provider) {
  const key = SETTING_KEYS[provider];
  const stored = (name) => settings[name]?.source === 'stored';
  const app = [`${key}.clientId`, `${key}.clientSecret`].filter(stored);
  return provider === 'aad' && app.length && stored('microsoft.accounts') ? [...app, 'microsoft.accounts'] : app;
}

export const appExists = (settings, provider) => ['clientId', 'clientSecret']
  .every((part) => settings[`${SETTING_KEYS[provider]}.${part}`]?.isSet);

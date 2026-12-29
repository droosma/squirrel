// The setup of a new server (capture contract v16, "Setup"): the calls and the rules of the setup page.
// No DOM here. The fields and their rules are those of the Settings page (lib/settings.js).
import { healthy, RESTART_LIMIT_MS, waitForRestart } from './settings.js';
import { call } from './users.js';

/** The steps after the key, in their order. */
export const STEPS = ['start', 'address', 'signin', 'claude', 'media', 'check', 'finish'];

/** The page where the app for each provider is made. */
export const APP_PAGES = {
  Microsoft: 'https://entra.microsoft.com/#view/Microsoft_AAD_RegisteredApps/ApplicationsListBlade',
  GitHub: 'https://github.com/settings/applications/new',
};

export const LOGINS = [
  { provider: 'aad', label: 'Microsoft', id: 'microsoft.clientId', secret: 'microsoft.clientSecret' },
  { provider: 'github', label: 'GitHub', id: 'github.clientId', secret: 'github.clientSecret' },
];

export const readState = () => call('/setup/state');
export const saveStep = (settings) => call('/setup/settings', 'PUT', { settings });
export const checkStep = (settings) => call('/setup/check', 'POST', { settings });
export const startPublicCheck = () => call('/setup/public-check', 'POST');
export const claim = (provider) => call('/setup/claim', 'POST', { provider });
export const readImport = () => call('/setup/import');
export const startImport = (password) => call('/setup/import', 'POST', { password });

/**
 * Sends the export as it is on disk: the browser streams a File body, it does not read it first. XMLHttpRequest, because
 * fetch tells nothing about the progress of an upload. `onProgress` gets 0 to 100. Status 0: the upload stopped.
 */
export function uploadExport(file, onProgress) {
  return new Promise((resolve) => {
    const request = new XMLHttpRequest();
    request.open('PUT', '/setup/import/file');
    request.setRequestHeader('content-type', 'application/octet-stream');
    request.upload.onprogress = (event) => {
      if (event.lengthComputable) onProgress(Math.floor((event.loaded / event.total) * 100));
    };
    request.onload = () => {
      let body = null;
      try { body = JSON.parse(request.responseText); } catch { /* no body */ }
      resolve({ status: request.status, body });
    };
    request.onerror = request.onabort = () => resolve({ status: 0, body: null });
    request.send(file);
  });
}

/** What to do after an upload that the server did not take. */
export function uploadFailure({ status, body }) {
  if (status === 0) return 'The upload stopped. Check that this device reaches the server and that the server has enough free disk space, then press \u201cBring it over\u201d again.';
  if (status === 413) return 'The file is too large for this server. Give the server more disk space, then press \u201cBring it over\u201d again.';
  if (body?.error === 'empty-file') return 'The file is empty. Choose the file that the old server made.';
  if (body?.error === 'not-supported') return 'This server cannot take a file from the browser. On the server, run: squirrel-import.';
  return body?.message ?? `The server answered ${status}. Press \u201cBring it over\u201d again.`;
}

/** The heading after a good import. The numbers are null when the server could not count. */
export function arrivedText(items, users) {
  if (items === null || users === null) return 'Everything is here';
  return `${items} ${items === 1 ? 'link' : 'links'} and ${users} ${users === 1 ? 'person' : 'people'} are here`;
}

/**
 * The key of a setup link, `/setup#key=...`: it is in the fragment, which a browser never sends. null: the fragment has
 * no `key`.
 */
export const linkKey = (hash) => new URLSearchParams(hash.slice(1)).get('key')?.trim() ?? null;

/** Sends the key. Returns { status, body, retryAfter } (seconds, only when the address is locked). */
export async function unlock(key) {
  try {
    const res = await fetch('/setup/unlock', {
      method: 'POST', credentials: 'same-origin', headers: { 'content-type': 'application/json' }, body: JSON.stringify({ key }),
    });
    return { status: res.status, body: await res.json().catch(() => null), retryAfter: Number(res.headers.get('retry-after')) };
  } catch {
    return { status: 0, body: null, retryAfter: 0 };
  }
}

/** The message for a key that was not accepted. */
export function unlockFailure({ status, body, retryAfter }) {
  if (status === 429) {
    const minutes = Math.max(1, Math.ceil(retryAfter / 60));
    return `Too many wrong keys. Try again in ${minutes} ${minutes === 1 ? 'minute' : 'minutes'}.`;
  }
  if (status === 0) return 'The server cannot be reached.';
  if (status === 404) return 'Setup is not open. Run squirrel-setup on the server.';
  return body?.message ?? `The server answered ${status}.`;
}

/** Whether a login has a client id and a secret: typed in `fields`, or a secret that the server already has. */
export function hasLogin(settings, fields) {
  return LOGINS.some(({ id, secret }) => fields[id]?.trim() && (fields[secret]?.trim() || settings[secret]?.isSet === true));
}

/** The providers that have a client id and a secret on the server, stored or not. */
export const readyLogins = (settings) => LOGINS.filter(({ id, secret }) => settings[id]?.isSet && settings[secret]?.isSet);

/**
 * The logins that a check calls wrong, each with the setting to change (`field`) and the reason. `unreachable` is only a
 * warning of the Settings page: it does not hold a step.
 */
export const wrongLogins = (checks) => LOGINS.flatMap((login) => {
  const verdict = checks?.[login.id.split('.')[0]];
  if (verdict === 'wrong') return [{ ...login, field: login.secret, text: `${login.label} does not accept this client id and secret.` }];
  if (verdict !== 'wrong-accounts') return [];
  return [{ ...login, field: 'microsoft.accounts', text: 'Microsoft does not accept this app with this choice. Check the client id, and choose the same as \u201cSupported account types\u201d.' }];
});

/**
 * The first step that is not done. Done: passed in this tab (`passed`), or its values are saved. So a reload keeps the
 * finished steps, also in a new tab for everything that was saved.
 */
export function firstOpenStep(settings, passed) {
  const stored = (name) => settings[name]?.source === 'stored';
  const saved = {
    address: stored('publicAddress') && settings.proxyAddress?.isSet !== false,
    signin: LOGINS.some(({ id, secret }) => (stored(id) || stored(secret)) && settings[id]?.isSet && settings[secret]?.isSet),
    claude: stored('claude.token'),
    media: stored('media.enabled'),
  };
  saved.start = Object.values(saved).some(Boolean); // a server with saved values started fresh
  return STEPS.find((step) => !passed.has(step) && !saved[step]) ?? 'finish';
}

/** The nginx server block for this server. `upstream`: the address and port of the server on the local network. */
export function nginxBlock(publicAddress, upstream) {
  let host = 'squirrel.example.com';
  let port = '';
  try { ({ hostname: host, port } = new URL(publicAddress)); } catch { /* no address yet */ }
  // $host has no port, and the server compares the browser Origin with the host and the port.
  const forwardedHost = port ? '$http_host' : '$host';
  return `# Outside the server block (http context): the Connection header for /api/live (WebSocket).
map $http_upgrade $connection_upgrade {
    default upgrade;
    ''      close;
}

server {
    listen ${port || 443} ssl;
    server_name ${host};
    # ssl_certificate / ssl_certificate_key: your certificate files

    location / {
        proxy_pass http://${upstream};
        proxy_http_version 1.1;
        proxy_set_header Upgrade           $http_upgrade;
        proxy_set_header Connection        $connection_upgrade;
        proxy_set_header Host              ${forwardedHost};
        proxy_set_header X-Forwarded-For   $proxy_add_x_forwarded_for;
        proxy_set_header X-Forwarded-Proto $scheme;
        proxy_set_header X-Forwarded-Host  ${forwardedHost};
    }
}
`;
}

export async function waitForProxy(address, {
  read = readState, limit = RESTART_LIMIT_MS, now = Date.now,
  delay = () => new Promise((resolve) => { setTimeout(resolve, 1000); }),
} = {}) {
  const end = now() + limit;
  while (now() < end) {
    await delay();
    const { status, body } = await read();
    if (status === 200 && body?.settings?.proxyAddress?.value === address) return true;
  }
  return false;
}

/** What the last public check says, and whether it is an error. */
export function publicCheckText(check) {
  switch (check?.result) {
    case undefined: return { text: '', error: false };
    case 'pending': return { text: 'Waiting for the request from the new tab\u2026', error: false };
    case 'ok': return { text: 'The public address works: address, HTTPS and host name are right.', error: false };
    case 'expired': return { text: 'No request arrived in 2 minutes. Check the DNS name and nginx, then check again.', error: true };
    case 'wrong-proxy': return {
      text: check.detail
        ? `It came from ${check.detail}. Is that your nginx?`
        : 'The request came from a public address, not from nginx. Point the public address at your nginx, then check again.',
      error: true,
    };
    case 'no-https': return { text: `HTTPS is not reported. Add this line to nginx: ${check.detail}`, error: true };
    case 'wrong-host': return { text: `The request had the host name ${check.detail}, not the one of the public address.`, error: true };
    default: return { text: `The check answered ${check.result}.`, error: true };
  }
}

/**
 * Restarts the host with the saved settings. True when the next step can start: the host restarted, or it never stopped
 * because nothing changed since its last start. False when it refused or does not come back.
 */
export async function applySettings({ probe = healthy, ...options } = {}) {
  const { status, body } = await call('/setup/apply', 'POST');
  if (status !== 202) return { ok: false, status, body };
  let down = false;
  const back = await waitForRestart({
    ...options,
    probe: async () => {
      const up = await probe();
      down ||= !up;
      return up;
    },
  });
  return { ok: back || !down, down, status, body };
}

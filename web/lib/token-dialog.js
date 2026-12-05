// The access-token dialog of the account menu: list, create (secret shown once, Copy), revoke.
// All text from the API is set with textContent (D21).
import { createToken, listTokens, revokeToken, tokenStatus, TOKEN_NAME_MAX } from './tokens.js';

const el = (tag, className, label) => {
  const node = document.createElement(tag);
  if (className) node.className = className;
  if (label !== undefined) node.textContent = label;
  return node;
};

const day = (iso) => iso.slice(0, 10);

/** Opens the dialog. It removes itself from the page when it closes. */
export function openTokenDialog() {
  const dialog = el('dialog', 'token-dialog');
  dialog.setAttribute('aria-labelledby', 'token-title');
  const title = el('h2', '', 'Access tokens');
  title.id = 'token-title';
  const intro = el('p', 'token-intro', 'A token lets a tool read your collection on /mcp. It cannot write. Keep it secret.');
  const message = el('p', 'token-message');
  message.setAttribute('role', 'status');
  const secretBox = el('div', 'token-secret');
  secretBox.hidden = true;
  const list = el('ul', 'token-list');
  const form = el('form', 'token-form');
  const input = el('input');
  input.name = 'name';
  input.maxLength = TOKEN_NAME_MAX;
  input.required = true;
  input.placeholder = 'Name, for example laptop';
  input.setAttribute('aria-label', 'Token name');
  const create = el('button', '', 'Create token');
  create.type = 'submit';
  form.append(input, create);
  const close = el('button', 'secondary', 'Close');
  close.type = 'button';
  close.addEventListener('click', () => dialog.close());
  dialog.append(title, intro, form, secretBox, message, list, close);
  dialog.addEventListener('close', () => dialog.remove());

  const fail = (what) => { message.textContent = `${what} failed. Try again.`; };

  async function refresh() {
    try {
      const tokens = await listTokens();
      message.textContent = tokens.length ? '' : 'No tokens yet.';
      list.replaceChildren(...tokens.map(row));
    } catch { fail('Loading tokens'); }
  }

  function row(token) {
    const status = tokenStatus(token);
    const li = el('li', `token-row token-${status}`);
    const info = el('div', 'token-info');
    const detail = status === 'active' ? `expires ${day(token.expiresAt)}` : status === 'expired' ? `expired ${day(token.expiresAt)}` : `revoked ${day(token.revokedAt)}`;
    info.append(el('strong', '', token.name), el('span', 'token-meta', `${detail} · ${token.lastUsedAt ? `used ${day(token.lastUsedAt)}` : 'never used'}`));
    li.append(info);
    if (status === 'active') {
      const revoke = el('button', 'secondary danger small', 'Revoke');
      revoke.type = 'button';
      revoke.setAttribute('aria-label', `Revoke ${token.name}`);
      revoke.addEventListener('click', async () => {
        revoke.disabled = true;
        try { await revokeToken(token.id); await refresh(); } catch { revoke.disabled = false; fail('Revoking'); }
      });
      li.append(revoke);
    }
    return li;
  }

  function showSecret(created) {
    const label = el('p', '', `Token "${created.name}" is ready. Copy it now. It is shown only once.`);
    const code = el('code', 'token-value', created.token);
    const copy = el('button', 'small', 'Copy');
    copy.type = 'button';
    copy.addEventListener('click', async () => {
      try { await navigator.clipboard.writeText(created.token); copy.textContent = 'Copied'; } catch { copy.textContent = 'Select and copy'; }
    });
    const done = el('button', 'secondary small', 'I have copied it');
    done.type = 'button';
    done.addEventListener('click', () => { secretBox.replaceChildren(); secretBox.hidden = true; });
    secretBox.replaceChildren(label, code, el('div', 'token-actions'));
    secretBox.lastChild.append(copy, done);
    secretBox.hidden = false;
  }

  form.addEventListener('submit', async (event) => {
    event.preventDefault();
    create.disabled = true;
    try {
      showSecret(await createToken(input.value));
      input.value = '';
      await refresh();
    } catch { fail('Creating the token'); }
    create.disabled = false;
  });

  document.body.append(dialog);
  dialog.showModal();
  refresh();
  return dialog;
}

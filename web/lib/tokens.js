// Access tokens (docs/capture-contract.md v6, D68): the cookie-only routes /api/tokens and a pure status helper.
// The secret comes back once, in the create response. This module never stores it.
export const TOKEN_NAME_MAX = 80;

async function call(method, path, body) {
  const init = { method, credentials: 'include' };
  if (body !== undefined) {
    init.headers = { 'content-type': 'application/json' };
    init.body = JSON.stringify(body);
  }
  const response = await fetch(path, init);
  if (!response.ok) throw new Error(`HTTP ${response.status}`);
  return response.status === 204 ? null : response.json();
}

export const listTokens = async () => (await call('GET', '/api/tokens')).tokens;

/** Creates a token. Returns the entry with `token`, the secret. */
export const createToken = (name) => call('POST', '/api/tokens', { name: name.trim() });

export const revokeToken = (id) => call('DELETE', `/api/tokens/${encodeURIComponent(id)}`);

/** 'revoked' beats 'expired' beats 'active'. */
export function tokenStatus(token, now = Date.now()) {
  if (token.revokedAt) return 'revoked';
  return Date.parse(token.expiresAt) <= now ? 'expired' : 'active';
}

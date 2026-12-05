import { test } from 'node:test';
import assert from 'node:assert/strict';
import { createHash, createPublicKey } from 'node:crypto';
import { readFile } from 'node:fs/promises';
import { repoPath, SHARED } from '../tools/copy-shared.mjs';

for (const [from, to] of SHARED) {
  test(`${to} is an exact copy of ${from} (run npm run sync-shared)`, async () => {
    assert.ok((await readFile(repoPath(from))).equals(await readFile(repoPath(to))));
  });
}

test('manifest: MV3, popup shortcut, and host access only on request', async () => {
  const manifest = JSON.parse(await readFile(repoPath('extension/manifest.json'), 'utf8'));
  assert.equal(manifest.manifest_version, 3);
  assert.equal(manifest.action.default_popup, 'popup.html');
  assert.ok(manifest.commands._execute_action.suggested_key.default);
  assert.deepEqual(manifest.permissions.sort(), ['activeTab', 'scripting', 'storage']);
  assert.equal(manifest.host_permissions, undefined);
});

test('manifest: one file for Chromium and Firefox (no background worker, gecko id, data consent)', async () => {
  const manifest = JSON.parse(await readFile(repoPath('extension/manifest.json'), 'utf8'));
  assert.equal(manifest.background, undefined, 'Firefox MV3 has no service worker; Chromium has no event page');
  assert.ok(manifest.browser_specific_settings.gecko.id);
  assert.ok(manifest.browser_specific_settings.gecko.data_collection_permissions.required.length > 0);
});

// The extension id is the first 32 hex digits of the SHA-256 of the public key (DER), with 0-f written as a-p.
// The release zip and an unpacked load get this id, so Auth:ExtensionOrigins can list chrome-extension://<id>.
const EXTENSION_ID = 'meggmfccnnkhiioojonkdoehhjmikmfl';

test(`manifest: the public key gives the stable extension id ${EXTENSION_ID}`, async () => {
  const manifest = JSON.parse(await readFile(repoPath('extension/manifest.json'), 'utf8'));
  const der = Buffer.from(manifest.key, 'base64');
  const key = createPublicKey({ key: der, format: 'der', type: 'spki' });
  assert.equal(key.asymmetricKeyType, 'rsa');
  const id = [...createHash('sha256').update(der).digest('hex').slice(0, 32)]
    .map((digit) => String.fromCharCode(97 + parseInt(digit, 16))).join('');
  assert.equal(id, EXTENSION_ID);
});

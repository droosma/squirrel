// Copies the files the extension shares with the PWA from web/ into extension/.
// Run after you change one of them: npm run sync-shared. tests/shared.test.js fails while a copy is out of date.
import { copyFile, mkdir } from 'node:fs/promises';
import { dirname } from 'node:path';
import { fileURLToPath } from 'node:url';

export const SHARED = [
  ['web/lib/tags.js', 'extension/lib/shared/tags.js'],
  ['web/lib/tag-editor.js', 'extension/lib/shared/tag-editor.js'],
  ['web/app.css', 'extension/lib/shared/app.css'],
  ['web/fonts/fraunces-600.woff2', 'extension/lib/shared/fonts/fraunces-600.woff2'],
  ['web/fonts/fraunces-400-italic.woff2', 'extension/lib/shared/fonts/fraunces-400-italic.woff2'],
  ['web/art/1/dapple.webp', 'extension/lib/shared/art/1/dapple.webp'],
  ['web/art/1/wood.webp', 'extension/lib/shared/art/1/wood.webp'],
  ['web/art/1/paper.webp', 'extension/lib/shared/art/1/paper.webp'],
  ['web/icons/icon-192.png', 'extension/icons/icon-192.png'],
];

export const repoPath = (path) => fileURLToPath(new URL(`../../${path}`, import.meta.url));

if (process.argv[1] && fileURLToPath(import.meta.url) === process.argv[1]) {
  for (const [from, to] of SHARED) {
    await mkdir(dirname(repoPath(to)), { recursive: true });
    await copyFile(repoPath(from), repoPath(to));
    console.log(`${from} -> ${to}`);
  }
}

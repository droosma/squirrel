// The landing page (site/index.html) must name the newest released version of CHANGELOG.md (#357).
// It must also link only to files that exist. External links other than the repository's own are not fetched here.
import { test } from 'node:test';
import assert from 'node:assert/strict';
import { existsSync, readFileSync } from 'node:fs';
import { fileURLToPath } from 'node:url';

const root = fileURLToPath(new URL('../../', import.meta.url));
const read = (path) => readFileSync(root + path, 'utf8');

export const newestRelease = (changelog) => /^## \[(\d+\.\d+\.\d+)\]/m.exec(changelog)?.[1];
export const pageVersion = (html) => /id="version"[^>]*>v(\d+\.\d+\.\d+)</.exec(html)?.[1];

test('the check sees a page that lags the changelog', () => {
  const changelog = '## [Unreleased]\n\n## [0.2.0] - 2026-01-02\n\n## [0.1.0] - 2026-01-01\n';
  assert.equal(newestRelease(changelog), '0.2.0');
  assert.notEqual(pageVersion('<a id="version" href="x">v0.1.0</a>'), newestRelease(changelog));
  assert.equal(pageVersion('<a id="version" href="x">v0.2.0</a>'), newestRelease(changelog));
});

test('the page names the newest released version (update site/index.html with each release)', () => {
  const newest = newestRelease(read('CHANGELOG.md'));
  assert.ok(newest, 'CHANGELOG.md has a release section');
  assert.equal(pageVersion(read('site/index.html')), newest, `site/index.html must say "v${newest}" in the element with id="version"`);
});

test('every link and image on the page resolves', () => {
  const html = read('site/index.html');
  const refs = [...html.matchAll(/\b(?:href|src|srcset)="([^"]+)"/g)].map((m) => m[1]);
  assert.ok(refs.length > 10);
  const ids = new Set([...html.matchAll(/\bid="([^"]+)"/g)].map((m) => m[1]));
  const repo = /^https:\/\/github\.com\/droosma\/squirrel(?:\/(blob|tree)\/main\/(.+))?$/;
  for (const ref of refs) {
    if (ref.startsWith('#')) assert.ok(ids.has(ref.slice(1)), `anchor ${ref}`);
    else if (!/^https?:/.test(ref)) assert.ok(existsSync(`${root}site/${ref}`), `file site/${ref}`);
    else if (repo.test(ref)) {
      const file = repo.exec(ref)[2];
      if (file) assert.ok(existsSync(root + file), `repository file ${file}`);
    } else assert.match(ref, /^https:\/\/keepachangelog|^https:\/\/github\.com\/droosma\/squirrel\/releases/, `unchecked external link ${ref}`);
  }
});

// A theme-color meta without `media` always matches, so it would hide the dark one that follows it.
test('each theme-color meta of the page names its colour scheme', () => {
  const metas = read('site/index.html').match(/<meta name="theme-color"[^>]*>/g) ?? [];
  assert.deepEqual(metas.map((m) => /media="\(prefers-color-scheme: (\w+)\)"/.exec(m)?.[1]), ['light', 'dark']);
});

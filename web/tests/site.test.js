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

test('the install line of the page is the one of README.md', () => {
  const line = (text) => /bash -c "\$\(curl -fsSL [^"\n]*squirrel-lxc\.sh\)"/.exec(text.replaceAll('&quot;', '"'))?.[0];
  assert.ok(line(read('README.md')), 'README.md has the install line');
  assert.equal(line(read('site/index.html')), line(read('README.md')));
});

test('the memory and disk on the page are the defaults of the install script', () => {
  const script = read('deploy/proxmox/ct/squirrel.sh');
  const value = (name) => Number(new RegExp(`^${name}="\\$\\{${name}:-(\\d+)\\}"`, 'm').exec(script)?.[1]);
  const html = read('site/index.html');
  const stated = (pattern) => [...new Set([...html.matchAll(pattern)].map((m) => Number(m[1])))];
  assert.deepEqual(stated(/(\d+) GB of memory/g), [value('var_ram') / 1024]);
  assert.deepEqual(stated(/(\d+) GB disk/g), [value('var_disk')]);
});

const PAGES = ['index.html', 'privacystatement.html', 'termsofservice.html'];
const footerOf = (html) => /<footer>[\s\S]*<\/footer>/.exec(html)?.[0];

test('every link and image on each page resolves', () => {
  const repo = /^https:\/\/github\.com\/droosma\/squirrel(?:\/issues|\/(blob|tree)\/main\/(.+))?$/;
  for (const page of PAGES) {
    const html = read(`site/${page}`);
    const refs = [...html.matchAll(/\b(?:href|src|srcset)="([^"]+)"/g)].map((m) => m[1]);
    assert.ok(refs.length > 8, page);
    const idsOf = (source) => new Set([...source.matchAll(/\bid="([^"]+)"/g)].map((m) => m[1]));
    for (const ref of refs) {
      if (/^https?:/.test(ref)) {
        if (repo.test(ref)) {
          const file = repo.exec(ref)[2];
          if (file) assert.ok(existsSync(root + file), `${page}: repository file ${file}`);
        } else assert.match(ref, /^https:\/\/keepachangelog|^https:\/\/github\.com\/droosma\/squirrel\/releases/, `${page}: unchecked external link ${ref}`);
        continue;
      }
      const [path, anchor] = ref.split('#');
      const target = path === '' ? page : path === './' ? 'index.html' : path;
      assert.ok(existsSync(`${root}site/${target}`), `${page}: file site/${target}`);
      if (anchor) assert.ok(idsOf(read(`site/${target}`)).has(anchor), `${page}: anchor ${ref}`);
    }
  }
});

test('the privacy statement and the terms have a title and a date', () => {
  for (const [page, title] of [['privacystatement.html', 'Privacy statement'], ['termsofservice.html', 'Terms of service']]) {
    const html = read(`site/${page}`);
    assert.ok(html.includes(`<title>${title}: Squirrel</title>`), page);
    assert.ok(html.includes(`<h1>${title}</h1>`), page);
    assert.match(html, /Last changed: \d{1,2} [A-Z][a-z]+ \d{4}</, page);
  }
});

test('every page has the same footer, which links to the privacy statement and the terms', () => {
  const footer = footerOf(read('site/index.html'));
  for (const link of ['href="privacystatement.html"', 'href="termsofservice.html"']) assert.ok(footer?.includes(link), link);
  for (const page of PAGES) assert.equal(footerOf(read(`site/${page}`)), footer, page);
});

test('no page loads a script, font or image from elsewhere', () => {
  for (const page of PAGES) {
    const html = read(`site/${page}`);
    assert.doesNotMatch(html, /<(script|iframe)\b/i, page);
    assert.doesNotMatch(html, /(?:\bsrc|\bsrcset|<link\b[^>]*\bhref)="(?:https?:)?\/\//i, page);
  }
  assert.doesNotMatch(read('site/style.css'), /url\(|@import|@font-face/);
});

const luminance = (hex) => {
  const [r, g, b] = [1, 3, 5].map((i) => parseInt(hex.slice(i, i + 2), 16) / 255)
    .map((c) => (c <= 0.04045 ? c / 12.92 : ((c + 0.055) / 1.055) ** 2.4));
  return 0.2126 * r + 0.7152 * g + 0.0722 * b;
};
const contrast = (a, b) => {
  const [low, high] = [luminance(a), luminance(b)].sort((x, y) => x - y);
  return (high + 0.05) / (low + 0.05);
};

test('text colours of the site have a contrast of 4.5:1, light and dark', () => {
  const palettes = [...read('site/style.css').matchAll(/:root\s*\{([^}]*)\}/g)]
    .map((m) => Object.fromEntries([...m[1].matchAll(/--([\w-]+):\s*(#[0-9a-f]{6})/g)].map((c) => [c[1], c[2]])));
  assert.equal(palettes.length, 2);
  for (const palette of palettes) {
    for (const color of ['fg', 'muted', 'accent']) {
      const ratio = contrast(palette[color], palette.bg);
      assert.ok(ratio >= 4.5, `${color} on bg: ${ratio.toFixed(2)}`);
    }
  }
});

// A theme-color meta without `media` always matches, so it would hide the dark one that follows it.
test('each theme-color meta of each page names its colour scheme', () => {
  for (const page of PAGES) {
    const metas = read(`site/${page}`).match(/<meta name="theme-color"[^>]*>/g) ?? [];
    assert.deepEqual(metas.map((m) => /media="\(prefers-color-scheme: (\w+)\)"/.exec(m)?.[1]), ['light', 'dark'], page);
  }
});

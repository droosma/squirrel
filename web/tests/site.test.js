// The landing page (site/index.html) must name the newest released version of CHANGELOG.md (#357).
// It must also link only to files that exist. External links other than the repository's own are not fetched here.
import { test } from 'node:test';
import assert from 'node:assert/strict';
import { existsSync, readdirSync, readFileSync, statSync } from 'node:fs';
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

test('the skip link of the page goes to the title, in a named landmark', () => {
  const html = read('site/index.html');
  const id = /<a class="skip" href="#([\w-]+)"/.exec(html)?.[1];
  const target = new RegExp(`<(section|main)\\b[^>]*\\bid="${id}"[^>]*\\baria-labelledby="([\\w-]+)"[^>]*>([\\s\\S]*?)</\\1>`).exec(html);
  assert.ok(target, `#${id} is a named landmark`);
  assert.ok(target[3].includes(`<h1 id="${target[2]}">`), `#${id} holds the title`);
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
const cssUrls = (css) => [...css.matchAll(/url\("([^"]+)"\)/g)].map((m) => m[1]);
const size = (path) => statSync(`${root}site/${path}`).size;

// The width and height in pixels from the header of a WebP file.
function webpSize(path) {
  const b = readFileSync(`${root}site/${path}`);
  const chunk = b.toString('latin1', 12, 16);
  if (chunk === 'VP8X') return [b.readUIntLE(24, 3) + 1, b.readUIntLE(27, 3) + 1];
  if (chunk === 'VP8 ') return [b.readUInt16LE(26) & 0x3fff, b.readUInt16LE(28) & 0x3fff];
  assert.equal(chunk, 'VP8L', path);
  const bits = b.readUInt32LE(21);
  return [(bits & 0x3fff) + 1, ((bits >> 14) & 0x3fff) + 1];
}

/** Each <img> and <picture> <source> of a page: its file, its attributes and if it loads late. */
const pictures = (html) => [...html.matchAll(/<(img|source)\b[^>]*>/g)].map(([tag, name]) => ({
  name,
  tag,
  file: /\bsrc(?:set)?="([^"]+)"/.exec(tag)[1],
  width: Number(/\bwidth="(\d+)"/.exec(tag)?.[1]),
  height: Number(/\bheight="(\d+)"/.exec(tag)?.[1]),
  lazy: tag.includes('loading="lazy"'),
}));

test('every picture exists and has the size of its file', () => {
  for (const page of PAGES) {
    for (const { file, width, height, tag } of pictures(read(`site/${page}`))) {
      assert.ok(existsSync(`${root}site/${file}`), `${page}: ${file}`);
      assert.ok(width > 0 && height > 0, `${page}: ${tag} has no size`);
      if (!file.endsWith('.webp')) continue;
      const [w, h] = webpSize(file);
      assert.ok(Math.abs(width / height - w / h) < 0.01, `${page}: ${file} is ${w}x${h}, the page says ${width}x${height}`);
    }
  }
});

test('the pictures are WebP, no file is over 400 kB and no picture below the first screen loads at once', () => {
  for (const file of readdirSync(`${root}site/assets`)) {
    assert.doesNotMatch(file, /\.(png|jpe?g|gif)$/);
    assert.ok(size(`assets/${file}`) <= 400_000, `${file}: ${size(`assets/${file}`)}`);
  }
  const main = read('site/index.html').split('<main')[1];
  for (const { name, lazy, tag } of pictures(main)) if (name === 'img') assert.ok(lazy, tag);
});

test('both themes have their files', () => {
  const html = read('site/index.html');
  const files = new Set(pictures(html).map((p) => p.file));
  const pairs = [[/-light\.webp$/, '-dark.webp'], [/-day\.webp$/, '-night.webp']];
  for (const file of files) {
    for (const [day, night] of pairs) if (day.test(file)) assert.ok(files.has(file.replace(day, night)), `${file} has no ${night}`);
  }
  for (const [tag] of html.matchAll(/<picture[\s\S]*?<\/picture>/g)) {
    if (/-(light|day)\.webp/.test(tag)) assert.match(tag, /<source[^>]*-(dark|night)\.webp"[^>]*prefers-color-scheme: dark/);
  }
});

test('no picture names a version', () => {
  for (const page of PAGES) {
    for (const { file, tag } of pictures(read(`site/${page}`))) {
      assert.doesNotMatch(file + (/alt="([^"]*)"/.exec(tag)?.[1] ?? ''), /v?\d+\.\d+\.\d+(?!\.\d)/, `${page}: ${tag}`);
    }
  }
});

// Each visitor gets one file of each picture: by width, theme and motion. The largest of each counts.
test('the first screen is under 700 kB and the whole page under 2.5 MB', (t) => {
  const html = read('site/index.html');
  const groups = [...html.matchAll(/<picture[\s\S]*?<\/picture>/g)].map(([tag]) => ({
    largest: Math.max(...pictures(tag).map((p) => size(p.file))),
    lazy: tag.includes('loading="lazy"'),
  }));
  const shared = ['index.html', 'style.css', 'assets/icon.svg', ...cssUrls(read('site/style.css'))].reduce((sum, f) => sum + size(f), 0);
  const total = (list) => list.reduce((sum, g) => sum + g.largest, shared);
  t.diagnostic(`first screen ${total(groups.filter((g) => !g.lazy))} bytes, whole page ${total(groups)} bytes`);
  assert.ok(total(groups.filter((g) => !g.lazy)) < 700_000, `first screen: ${total(groups.filter((g) => !g.lazy))}`);
  assert.ok(total(groups) < 2_500_000, `whole page: ${total(groups)}`);
});

test('the privacy statement and the terms are in "Read more" and in the footer of every page', () => {
  const links = ['<a href="privacystatement.html">Privacy statement</a>', '<a href="termsofservice.html">Terms of service</a>'];
  const more = /id="more-title">[\s\S]*?<\/section>/.exec(read('site/index.html'))[0];
  for (const link of links) {
    assert.ok(more.includes(link), link);
    for (const page of PAGES) assert.ok(footerOf(read(`site/${page}`)).includes(link), `${page}: ${link}`);
  }
  assert.doesNotMatch(read('site/style.css'), /footer[^{]*\{[^}]*font-size/);
});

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
  const css = read('site/style.css');
  assert.doesNotMatch(css, /@import/);
  for (const url of cssUrls(css)) assert.ok(existsSync(`${root}site/${url}`) && url.startsWith('assets/'), url);
});

test('the fonts load from the site itself, with their license', () => {
  const css = read('site/style.css');
  const faces = css.match(/@font-face\s*\{[^}]*\}/g) ?? [];
  assert.ok(faces.length > 0);
  for (const face of faces) assert.match(face, /src: url\("assets\/[\w-]+\.woff2"\)/);
  assert.match(css, /h1, h2, h3,[^{]*\{ font-family: Fraunces/);
  assert.match(read('site/assets/OFL.txt'), /SIL Open Font License/);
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

import { test } from 'node:test';
import assert from 'node:assert/strict';
import { readFileSync } from 'node:fs';

const css = readFileSync(new URL('../app.css', import.meta.url), 'utf8');
const tokens = (block) => Object.fromEntries([...block.matchAll(/--([\w-]+):\s*(#[0-9a-f]{6})\b/gi)].map((m) => [m[1], m[2]]));
const light = tokens(/^:root \{[^}]*\}/m.exec(css)[0]);
const themes = { light, dark: { ...light, ...tokens(/prefers-color-scheme: dark\) \{\s*:root \{[^}]*\}/.exec(css)[0]) } };

// [text, background]. The dappled light is brighter than the day background, so it only adds contrast to dark text.
const PAIRS = [
  ...['fg', 'muted', 'accent', 'warn'].flatMap((text) => ['bg', 'bg2', 'card', 'card2'].map((back) => [text, back])),
  ['accent-fg', 'accent'], // primary button, chosen chip, avatar
  ['accent-fg', 'warn'], // danger button
  ['accent', 'info-bg'], // open row menu
  ...['fg', 'muted'].map((text) => [text, 'well']), // fields
  ...['card', 'card2'].map((back) => ['leaf', back]), // chips
  ...['wood1', 'wood2'].map((back) => ['wood-fg', back]), // wooden buttons
  ...['info', 'ok', 'attn', 'danger'].map((tone) => [`${tone}-fg`, `${tone}-bg`]),
];

function luminance(hex) {
  const [r, g, b] = [1, 3, 5].map((i) => parseInt(hex.slice(i, i + 2), 16) / 255)
    .map((c) => (c <= 0.04045 ? c / 12.92 : ((c + 0.055) / 1.055) ** 2.4));
  return 0.2126 * r + 0.7152 * g + 0.0722 * b;
}

function ratio(a, b) {
  const [high, low] = [luminance(a), luminance(b)].sort((x, y) => y - x);
  return (high + 0.05) / (low + 0.05);
}

for (const scope of ['button:disabled', 'button.danger', 'button.secondary.danger', ':focus-visible']) {
  // One rule for both themes: its colours are tokens, so it exists by day and by night.
  test(`${scope} has a rule outside the theme blocks`, () => {
    assert.ok(css.split('\n').some((line) => line.startsWith(`${scope} {`)));
  });
}

test('the focus ring is 3 px; the danger key keeps its red', () => {
  assert.match(css, /^:focus-visible \{ outline: 3px solid var\(--fill\);/m);
  assert.match(/^button\.danger \{[^}]*\}/m.exec(css)[0], /background: var\(--warn\);/);
});

for (const [name, theme] of Object.entries(themes)) {
  test(`${name}: every text and background pair is at least 4.5:1`, () => {
    const low = PAIRS.filter(([text, back]) => !(ratio(theme[text], theme[back]) >= 4.5))
      .map(([text, back]) => `--${text} on --${back}: ${ratio(theme[text], theme[back]).toFixed(2)}`);
    assert.deepEqual(low, []);
  });
}

import assert from 'node:assert/strict';
import { readFile } from 'node:fs/promises';
import { test } from 'node:test';

test('every page has the same header navigation', async () => {
  for (const page of ['index', 'queue', 'topics', 'ask', 'note', 'settings', 'link', 'learning', 'learned']) {
    const html = await readFile(new URL(`../${page}.html`, import.meta.url), 'utf8');
    const nav = /<nav class="site-nav[^"]*"[^>]*>(.*?)<\/nav>/s.exec(html)?.[1] ?? '';
    const links = [...nav.matchAll(/<a href="([^"]+)"/g)].map((m) => m[1]);
    assert.deepEqual(links, ['/queue.html', '/topics.html', '/ask.html'], page);
    const current = /<a href="([^"]+)" aria-current="page"/.exec(nav)?.[1];
    assert.equal(current, ['queue', 'topics', 'ask'].includes(page) ? `/${page}.html` : undefined, page);
  }
});

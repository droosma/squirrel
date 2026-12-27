// The demo items of the screenshots (site-shots.mjs, manifest-shots.mjs).
const done = (id, url, title, summary, tags, at, extra = {}) =>
  ({ id, url, displayTitle: title, title, summary, tags, status: 'summarised', capturedAt: at, ...extra });

export const DEMO_ITEMS = [
  done('a', 'https://github.com/modelcontextprotocol/typescript-sdk', 'MCP TypeScript SDK', 'The official SDK to build MCP servers and clients in TypeScript, with HTTP and stdio transports.', ['mcp', 'tools'], '2026-12-10T10:00:00.000Z'),
  done('b', 'https://www.instagram.com/reel/abc/', 'Build a personal assistant with Claude Code', 'A short reel that shows a Claude Code setup. The repository is linked from the page keywords.', ['claude', 'ai'], '2026-12-09T10:00:00.000Z', { sourceType: 'instagram', note: 'try this on the weekend' }),
  { id: 'c', url: 'https://example.com/postgres-indexes', title: 'How PostgreSQL indexes work', status: 'processing', progress: { step: 'summarise', index: 3, total: 4 }, tags: ['postgres'], capturedAt: '2026-12-09T09:00:00.000Z' },
  done('d', 'https://example.com/lxc-hardening', 'Hardening an unprivileged LXC container', 'Drop capabilities, use one user per service and close every port the app does not need.', ['linux', 'security'], '2026-12-08T10:00:00.000Z'),
  done('e', 'https://github.com/rust-lang/rust', 'rust-lang/rust', 'The Rust compiler, standard library and tools.', ['rust'], '2026-12-07T10:00:00.000Z'),
];

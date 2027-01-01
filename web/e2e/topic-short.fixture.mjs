// Sample data for the short page of a topic (#1278): 25 links, 18 findings, 45 skills, 5 books and 5 projects.
export const LINKS = Array.from({ length: 25 }, (_, i) => ({
  id: `l${i + 1}`,
  url: `https://example.com/l${i + 1}`,
  title: `Sample link ${i + 1}: what a small model can do on a computer at home`,
  sourceType: 'web',
  capturedAt: '2026-12-20T10:00:00.000Z',
  summary: 'A sample summary that belongs on the page of the link and not on the page of the topic.',
  status: 'summarised',
  tags: [],
}));

const ids = LINKS.map((link) => link.id);
const entries = (type, count, word) => Array.from({ length: count }, (_, i) => ({
  id: `${type}${i + 1}`, name: `${word} ${i + 1}`, url: i === 0 ? 'https://example.com/own' : null, status: i === 0 ? 'confirmed' : null, itemIds: ids.slice(0, Math.max(1, 14 - i)),
}));

export const topic = () => ({
  id: 'r1', name: 'AI at home', state: 'active', itemIds: ids, digest: 'A digest of the sample links.',
  entities: { book: entries('book', 5, 'Sample book'), skill: entries('skill', 45, 'Sample skill'), project: entries('project', 5, 'sample/repo') },
});

export const research = () => ({
  id: 'res1', topicId: 'r1', name: 'AI at home', question: 'Can I run a useful AI model at home?', status: 'ready', stopped: false,
  answer: 'Yes, for small daily jobs such as summaries and drafts [1]. For long documents a hosted model is still better [2].',
  citations: ['l1', 'l15'],
  findings: Array.from({ length: 18 }, (_, i) => ({
    id: `f${i + 1}`, text: `Finding ${i + 1}: a small model runs on an ordinary laptop with enough memory [1]`,
    why: 'You may not need to buy anything before you try it on the computer that you have.',
    citations: [ids[i]], kind: 'one-source', origin: 'model',
  })),
  questions: [{ id: 'q1', text: 'What does it cost in electricity per month?', origin: 'model', state: 'open' }],
  sources: LINKS.map(({ status, tags, ...source }) => source),
  updatedAt: '2026-12-20T10:00:00.000Z', error: null, web: true, nextLookAt: null, suggestions: [],
});

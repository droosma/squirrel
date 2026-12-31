// The short rows of the overview (capture contract v39). Data only; lib/overview-row.js draws them with textContent.
import { kindOf } from './learnings.js';

const WORDS = { reel: 'Reel', post: 'Post', article: 'Article', paper: 'Paper', video: 'Video', episode: 'Podcast', repository: 'Repository', link: 'Link' };
const STATES = { captured: 'working', processing: 'working', 'blocked-auth': 'blocked', 'blocked-quota': 'blocked', failed: 'failed', 'needs-extractor': 'failed' };
const PROBLEMS = {
  blocked: 'Blocked. Open it to see what Squirrel needs.',
  failed: 'Could not read it. Open it to try again.',
};
const MADE = { tool: ['tool', 'tools'], book: ['book', 'books'], article: ['article', 'articles'], mixed: ['find', 'finds'] };

export function kindWord(sourceType, url) {
  if (/^https:\/\/(www\.)?goodreads\.com\//.test(url ?? '')) return 'Book';
  return WORDS[kindOf(sourceType, url)];
}

export const problemWords = (state) => PROBLEMS[state] ?? null;

export function madeWords(made) {
  if (!made?.count) return null;
  const [one, more] = MADE[made.kind] ?? MADE.mixed;
  const names = Array.isArray(made.names) ? made.names : [];
  return { count: `${made.count} ${made.count === 1 ? one : more}`, names: `${names.join(', ')}${made.count > names.length ? '…' : ''}` };
}

export function firstSentence(text) {
  if (typeof text !== 'string') return '';
  const line = text.trim().split('\n')[0];
  return /^.*?[.!?](?=\s|$)/.exec(line)?.[0] ?? line;
}

function newOf(item) {
  if (Array.isArray(item.learnings)) return item.learnings.filter((l) => l?.isNew && !l.done).length;
  if (Number.isInteger(item.learningCount)) return Math.max(0, item.learningCount - (item.knownLearnings ?? item.learningCount));
  return null;
}

/** An entry as it is, or one made from a full item (a live change, a PATCH answer, or a host without the overview), which keeps what only the overview says. */
export function entryOf(item, previous = null) {
  if ('state' in item) return item;
  return {
    minutes: null,
    queued: false,
    made: null,
    ...previous,
    id: item.id,
    url: item.url,
    sourceType: item.sourceType,
    capturedAt: item.capturedAt,
    title: item.displayTitle || item.title || null,
    status: item.status,
    state: STATES[item.status] ?? null,
    newLearnings: newOf(item) ?? previous?.newLearnings ?? 0,
    via: item.foundVia ?? previous?.via ?? null,
    summary: item.summary ?? null,
    archived: Boolean(item.archivedAt),
  };
}

const midnight = (time) => new Date(time.getFullYear(), time.getMonth(), time.getDate());
const daysBetween = (from, to) => Math.round((to - from) / 86_400_000);

/** Today, Yesterday, This week, Last week (weeks start on Monday), then the month, with its year when that is another one. */
export function dayHeading(capturedAt, now = new Date()) {
  const when = new Date(capturedAt);
  if (Number.isNaN(when.getTime())) return null;
  const today = midnight(now);
  const ago = daysBetween(midnight(when), today);
  if (ago <= 0) return 'Today';
  if (ago === 1) return 'Yesterday';
  const sinceMonday = (today.getDay() + 6) % 7;
  if (ago <= sinceMonday) return 'This week';
  if (ago <= sinceMonday + 7) return 'Last week';
  return when.toLocaleDateString('en', when.getFullYear() === today.getFullYear() ? { month: 'long' } : { month: 'long', year: 'numeric' });
}

export const untilMidnight = (now = new Date()) => new Date(now.getFullYear(), now.getMonth(), now.getDate() + 1) - now;

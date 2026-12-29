import { isHttpUrl } from './capture.js';

export const SHOWN = 5;
const SITES = new Map([['github.com', 'GitHub'], ['goodreads.com', 'Goodreads'], ['youtube.com', 'YouTube']]);

const isObject = (value) => value !== null && typeof value === 'object';
const textOr = (value, fallback) => (typeof value === 'string' && value ? value : fallback);
const httpsUrl = (url) => (typeof url === 'string' && url.startsWith('https://') && isHttpUrl(url) ? url : null);
const list = (value) => (Array.isArray(value) ? value.filter(isObject) : []);

export function siteOf(url) {
  if (!isHttpUrl(url)) return null;
  const host = new URL(url).hostname.replace(/^www\./, '');
  return SITES.get(host) ?? host;
}

export function thingsOf(item) {
  return list(item?.things)
    .filter((t) => textOr(t.name, null) && textOr(t.kind, null))
    .map((t) => {
      const url = httpsUrl(t.url);
      const guess = t.status === 'guess' && url !== null;
      const maker = textOr(t.maker, null);
      return {
        kind: t.kind,
        label: textOr(t.label, t.kind),
        name: t.name,
        maker,
        said: textOr(t.said, null),
        rating: textOr(t.rating, null),
        itemId: textOr(t.itemId, null),
        status: t.status,
        url,
        title: textOr(t.title, null),
        guess,
        opens: url && openWords(t.status, t.name, siteOf(url)),
        answer: guess ? { kind: t.kind, name: t.name, maker, url } : null,
      };
    });
}

function openWords(status, name, site) {
  if (status === 'guess') return `Open the guess for ${name} at ${site}`;
  return status === 'none' ? `Search for ${name} at ${site}` : `Open ${name} at ${site}`;
}

export function groupsOf(things) {
  const groups = new Map();
  for (const thing of things) {
    if (!groups.has(thing.kind)) groups.set(thing.kind, { kind: thing.kind, label: thing.label, things: [] });
    groups.get(thing.kind).things.push(thing);
  }
  return [...groups.values()];
}

export function factsOf(thing) {
  if (!isObject(thing)) return [];
  const details = isObject(thing.details) ? thing.details : {};
  const text = (value) => (typeof value === 'number' ? String(value) : textOr(value, null));
  const by = text(details.author) ?? textOr(thing.maker, null);
  const series = text(details.series);
  const rating = text(details.rating);
  const source = details.openLibrary ? ', Open Library' : details.isbn ? ', Google Books' : '';
  return [by && `by ${by}`, text(details.year), series && `Series: ${series}`, rating && `${rating}${source}`].filter(Boolean);
}

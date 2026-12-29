// What belongs together (contract v17): the links of an item beside its things, its source and its related items.
// Data only; list.js draws it with textContent.
import { linksOf } from './capture.js';
import { siteOf, thingsOf } from './things.js';

const isObject = (value) => value !== null && typeof value === 'object';
const textOr = (value, fallback) => (typeof value === 'string' && value ? value : fallback);

/** The links of the item that no thing shows already; a confirmed repository also hides each guess. GitHub names ignore case, so the comparison does too. */
export function linksBesideThings(item) {
  const key = (url) => url.toLowerCase().replace(/\/+$/, '');
  const things = thingsOf(item).filter((t) => t.url);
  const shown = new Set(things.map((t) => key(t.url)));
  const confirmed = things.some((t) => t.status === 'confirmed' && siteOf(t.url) === 'GitHub');
  return linksOf(item).filter((l) => !shown.has(key(l.url)) && !(confirmed && l.status === 'guess'));
}

/** The page of one item. */
export const itemHref = (id) => `/index.html?item=${encodeURIComponent(id)}`;

/** The source of a found item as { href, label }, or null. */
export function foundViaOf(item) {
  const source = item?.foundVia;
  if (!isObject(source) || !source.id) return null;
  return { href: itemHref(source.id), label: `found via ${textOr(source.title, 'another item')}` };
}

/** `related` as rows { href, sourceType, label }. */
export function relatedOf(item) {
  if (!Array.isArray(item?.related)) return [];
  return item.related
    .filter((r) => isObject(r) && r.id)
    .map((r) => ({ href: itemHref(r.id), sourceType: textOr(r.sourceType, 'web'), label: textOr(r.title, textOr(r.url, r.id)) }));
}

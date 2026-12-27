// What a post presents and what belongs together (contract v17): the tools of an item, its source and its related items.
// Data only; list.js draws it with textContent.
import { isHttpUrl, linksOf } from './capture.js';

const isObject = (value) => value !== null && typeof value === 'object';
const textOr = (value, fallback) => (typeof value === 'string' && value ? value : fallback);
const httpsUrl = (url) => (typeof url === 'string' && url.startsWith('https://') && isHttpUrl(url) ? url : null);

/** `tools` as rows. A row without an https url, or with status `none`, is only the name. */
export function toolsOf(item) {
  if (!Array.isArray(item?.tools)) return [];
  return item.tools
    .filter((t) => isObject(t) && typeof t.name === 'string' && t.name)
    .map((t) => {
      const url = t.status === 'confirmed' || t.status === 'guess' ? httpsUrl(t.url) : null;
      return { name: t.name, url, title: url && textOr(t.title, url), guess: Boolean(url) && t.status === 'guess' };
    });
}

/** The links of the item that no tool shows already; a confirmed tool also hides each guess. GitHub names ignore case, so the comparison does too. */
export function linksBesideTools(item) {
  const key = (url) => url.toLowerCase().replace(/\/+$/, '');
  const tools = toolsOf(item).filter((t) => t.url);
  const shown = new Set(tools.map((t) => key(t.url)));
  const confirmed = tools.some((t) => !t.guess);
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

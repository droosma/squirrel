import { sayingWords } from './learnings.js';
import { anchor, el } from './page.js';

const ACORNS_SHOWN = 4;

export function learningRow(learning, { number = null, fresh = false } = {}) {
  const count = learning.links === 0 ? 0 : Number(learning.links) || 1;
  const words = learning.done ? '✓' : number;
  const mark = words === null ? null : el('span', 'n', String(words));
  if (learning.done) mark.append(el('span', 'visually-hidden', 'You do this.'));
  const badges = el('span', 'badges');
  if (fresh) badges.append(el('span', 'new', 'New'));
  if (count > 0 && (!fresh || count > 1)) badges.append(acorns(count));
  const row = anchor(`/learning.html?id=${encodeURIComponent(learning.id)}`, 'learn-row',
    mark, el('b', '', String(learning.text)), badges, el('span', 'why', String(learning.why ?? '')),
    ...(count === 0 ? [el('span', 'why gone', sayingWords(0))] : []));
  return el('li', [learning.done ? 'done' : '', mark ? '' : 'flat'].join(' ').trim(), row);
}

function acorns(count) {
  const icons = Array.from({ length: Math.min(count, ACORNS_SHOWN) }, () => {
    const acorn = el('i', '');
    acorn.setAttribute('aria-hidden', 'true');
    return acorn;
  });
  return el('span', 'acorns', ...icons, el('span', 'count', String(count)), el('span', 'visually-hidden', count === 1 ? ' link' : ' links'));
}

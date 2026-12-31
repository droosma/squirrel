import { anchor, el } from './page.js';
import { linkHref } from './learnings.js';
import { groupsOf, pendingWords, SHOWN } from './things.js';
import { linksBesideThings } from './found.js';

/** CaptureItem.links (D59): a confirmed link is shown as found, a guess is labeled as a guess. Text only; only https links become anchors. */
export function linksList(item) {
  const links = linksBesideThings(item);
  if (links.length === 0) return null;
  const items = links.map((link) => {
    const a = anchor(link.url, '', link.title);
    a.rel = 'noopener noreferrer';
    return el('li', `link-${link.status}`, el('span', 'link-label', link.status === 'confirmed' ? 'Link: ' : 'Possible link (a guess): '), a);
  });
  const ul = el('ul', 'links', ...items);
  ul.dataset.key = JSON.stringify(links);
  return ul;
}

export function thingsSection(things, { open, onAnswer }) {
  if (!things.length) return null;
  let index = 0;
  const groups = groupsOf(things).map((group) => {
    const rows = group.things.map((thing) => row(thing, index++, onAnswer));
    const items = el('ul', 'item things', ...rows);
    const heading = el('h3', '', group.label);
    heading.id = `things-${index}`;
    items.setAttribute('aria-labelledby', heading.id);
    const part = el('div', 'link-part', heading, items);
    if (rows.length > SHOWN && !open.has(group.kind)) {
      for (const hidden of rows.slice(SHOWN)) hidden.hidden = true;
      const all = el('button', 'link show-all', `Show all ${rows.length}`);
      all.type = 'button';
      all.setAttribute('aria-label', `Show all ${rows.length}, ${group.label}`);
      all.addEventListener('click', () => {
        open.add(group.kind);
        for (const hidden of rows) hidden.hidden = false;
        all.remove();
        focusRow(rows[SHOWN]);
      });
      part.append(all);
    }
    return part;
  });
  const section = el('section', 'link-part in-post', el('h2', '', 'In this post'), ...groups);
  return section;
}

export function focusRow(li) {
  const name = li?.querySelector('.thing-name');
  if (!name) return;
  if (name.tagName !== 'A') name.tabIndex = -1;
  name.focus();
}

function external(url, className, ...children) {
  const a = anchor(url, className, ...children);
  a.target = '_blank';
  a.rel = 'noopener noreferrer';
  return a;
}

function row(thing, index, onAnswer) {
  const name = thing.itemId ? anchor(linkHref(thing.itemId), 'thing-name', thing.name) : el('span', 'thing-name', thing.name);
  const head = el('div', 'thing-head', thing.guess ? el('span', 'badge maybe-badge', 'Maybe') : null, name);
  if (thing.url) {
    const arrow = el('span', '', '↗');
    arrow.setAttribute('aria-hidden', 'true');
    const icon = external(thing.url, 'thing-open', arrow);
    icon.setAttribute('aria-label', thing.opens);
    icon.title = thing.opens;
    head.append(icon);
  }
  const li = el('li', '', head,
    thing.maker ? el('p', 'quiet-text', thing.maker) : null,
    thing.said ? el('blockquote', '', thing.said) : null,
    thing.rating ? el('p', 'quiet-text', `Their rating: ${thing.rating}`) : null,
    thing.pending ? el('p', 'quiet-text thing-pending', pendingWords(thing)) : null);
  li.dataset.index = index;
  if (thing.guess) {
    const keys = [['yes', 'Yes, this is it', 'key'], ['no', 'No', 'key quiet']].map(([answer, words, className]) => {
      const button = el('button', className, words);
      button.type = 'button';
      button.setAttribute('aria-label', `${words}, ${thing.name}`);
      button.addEventListener('click', () => onAnswer(thing, answer, li));
      return button;
    });
    const problem = el('p', 'thing-problem');
    problem.setAttribute('role', 'alert');
    li.append(thing.title ? el('p', 'quiet-text', `It can be: ${thing.title}`) : '', el('div', 'pair', ...keys), problem);
  }
  return li;
}

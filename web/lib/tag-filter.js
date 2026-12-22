// The tag filter chips of the list page and the Queue view: chosen tags are removable chips,
// below them the most used tags are tap-to-add chips. Every tag is set with textContent (D21).

function chip(label, ariaLabel, className, onClick) {
  const b = document.createElement('button');
  b.type = 'button';
  b.className = className;
  b.textContent = label;
  b.setAttribute('aria-label', ariaLabel);
  b.addEventListener('click', onClick);
  return b;
}

/** tagList is the parsed GET /api/tags list (most used first). At most `limit` options show. */
export function renderTagChips({ chosenEl, optionsEl, chosen, tagList, limit = 12, onPick, onRemove }) {
  chosenEl.replaceChildren(...chosen.map((tag) => chip(`${tag} ×`, `Remove tag filter ${tag}`, 'chip chosen', () => onRemove(tag))));
  const options = tagList.filter((t) => !chosen.includes(t.tag)).slice(0, limit);
  optionsEl.replaceChildren(...options.map(({ tag }) => chip(tag, `Filter by tag ${tag}`, 'chip suggestion', () => onPick(tag))));
}

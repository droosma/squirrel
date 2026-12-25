// Tag chip editor, shared by the note page, the list and the browser extension
// (extension/tools/copy-shared.mjs copies this file into the extension).
//
// - Chosen tags are removable chips.
// - Suggestions (same site, recent, frequent) are tap-to-add chips, so no keyboard is needed.
// - A small input adds a new tag. It shows the normalized form and known tags that start with it.
// All text is set with textContent (D21).
import { matchTags, normalizeTag, suggestTags, TAGS_MAX } from './tags.js';

const GROUP_LABEL = { site: 'used on this site', recent: 'used recently', frequent: 'used often' };
const HELP_TEXT = 'Tap a suggestion to add it. Type a tag and press Enter or comma to add it. '
  + 'Tags are saved in lower case, spaces become dashes.';
let helpCount = 0; // unique ids: the list page can show more than one editor

/**
 * tagList: parseTagList() result. url: the capture URL (for same-site suggestions).
 * initialInput: text for the tag input (a restored draft). onChange: called after every change by the user.
 * Returns { element, getTags(), getDraft(), setTagList(list) }. getTags() also adds a tag that is still in the input,
 * so a fast "Save" does not lose it. getDraft() changes nothing: { tags, tagInput }.
 */
export function createTagEditor({ tagList = [], url = null, initial = [], initialInput = '', onChange = () => {} } = {}) {
  let known = tagList;
  let touched = false;
  const chosen = [...initial];

  const element = el('div', 'tag-editor');
  const chosenRow = el('div', 'chips chosen');
  chosenRow.setAttribute('aria-label', 'Tags');
  const suggestionRow = el('div', 'chips suggestions');
  suggestionRow.setAttribute('aria-label', 'Suggested tags');
  const input = el('input', 'tag-input');
  Object.assign(input, { type: 'text', placeholder: 'Add a tag', autocomplete: 'off', enterKeyHint: 'done' });
  input.setAttribute('autocapitalize', 'none');
  input.setAttribute('aria-label', 'Add a tag');
  const addButton = el('button', 'secondary small', 'Add');
  addButton.type = 'button';
  const helpButton = el('button', 'secondary small tag-help-toggle', 'i');
  helpButton.type = 'button';
  helpButton.setAttribute('aria-label', 'How to add tags');
  helpButton.setAttribute('aria-expanded', 'false');
  const help = el('p', 'hint tag-help', HELP_TEXT);
  help.id = `tag-help-${++helpCount}`;
  help.hidden = true;
  helpButton.setAttribute('aria-controls', help.id);
  helpButton.addEventListener('click', () => {
    help.hidden = !help.hidden;
    helpButton.setAttribute('aria-expanded', String(!help.hidden));
  });
  const inputRow = el('div', 'tag-input-row');
  inputRow.append(input, addButton, helpButton);
  const hint = el('p', 'hint tag-hint');
  const matchRow = el('div', 'chips matches');
  element.append(chosenRow, suggestionRow, inputRow, help, hint, matchRow);

  function add(tag) {
    touched = true;
    if (tag === null || chosen.includes(tag)) return true;
    if (chosen.length >= TAGS_MAX) {
      hint.textContent = `${TAGS_MAX} tags is the maximum.`;
      return false;
    }
    chosen.push(tag);
    render();
    onChange();
    return true;
  }

  function commitInput() {
    const value = input.value;
    if (value.trim() === '') return;
    if (add(normalizeTag(value))) {
      input.value = '';
      renderInput();
    }
  }

  function render() {
    chosenRow.replaceChildren(...chosen.map((tag) => chip(`${tag} ×`, `Remove tag ${tag}`, 'chip chosen', () => {
      touched = true;
      chosen.splice(chosen.indexOf(tag), 1);
      render();
      onChange();
    })));
    renderSuggestions();
    renderInput();
  }

  function renderSuggestions() {
    const full = chosen.length >= TAGS_MAX;
    suggestionRow.replaceChildren(...(full ? [] : suggestTags(known, { url, chosen })).map(({ tag, group }) => {
      const button = chip(`+ ${tag}`, `Add tag ${tag} (${GROUP_LABEL[group]})`, `chip suggestion ${group}`, () => add(tag));
      button.title = GROUP_LABEL[group];
      return button;
    }));
  }

  function renderInput() {
    const value = input.value;
    const normalized = normalizeTag(value);
    if (value.trim() === '') hint.textContent = '';
    else if (normalized === null) hint.textContent = 'Not a valid tag.';
    else hint.textContent = normalized === value ? '' : `Saved as: ${normalized}`;
    matchRow.replaceChildren(...matchTags(known, value, { chosen }).map((tag) => chip(tag, `Add tag ${tag}`, 'chip match', () => {
      input.value = '';
      add(tag);
    })));
  }

  input.addEventListener('input', () => {
    touched = true;
    // A comma ends a tag, like in most chip inputs.
    if (input.value.includes(',')) {
      const parts = input.value.split(',');
      input.value = parts.pop();
      for (const part of parts) add(normalizeTag(part));
    }
    renderInput();
    onChange();
  });
  input.addEventListener('keydown', (event) => {
    if (event.key !== 'Enter') return;
    event.preventDefault(); // Enter adds the tag. It must not submit the form.
    commitInput();
  });
  addButton.addEventListener('click', commitInput);
  input.value = initialInput;
  render();

  return {
    element,
    getTags() {
      commitInput();
      return [...chosen];
    },
    getDraft() {
      return { tags: [...chosen], tagInput: input.value };
    },
    /** A later tag list (cache or fresh GET /api/tags). Visible chips do not change after the user started. */
    setTagList(list) {
      known = list;
      if (!touched || suggestionRow.childElementCount === 0) renderSuggestions();
    },
  };
}

function el(tag, className, text) {
  const node = document.createElement(tag);
  if (className) node.className = className;
  if (text !== undefined) node.textContent = text;
  return node;
}

function chip(text, label, className, onClick) {
  const button = el('button', className, text);
  button.type = 'button';
  button.setAttribute('aria-label', label);
  button.addEventListener('click', onClick);
  return button;
}

// The research view of a topic (topics.html?id=<topic>) and the dialogs of research (capture contract v19).
// Every value from the API is set with textContent (D21): an answer with markup shows as text.
import { itemHref } from './lib/ask.js';
import { isHttpUrl } from './lib/capture.js';
import { connectLive } from './lib/live.js';
import { cardLink, foldRows, remember, unfolding } from './lib/overview-row.js';
import { link, showAuthProblem } from './lib/page.js';
import {
  changeResearch, citedParts, declineWeb, followResearch, isBusyResearch, isRead, itemStatusWords, keepSource, kindWords,
  kindTone, lookForSources, missingAnswer, numberSources, placeName, questionProblem, readSource, skipSource, stateLine,
  unlistedCitations, unreadable, updatedWords, webDeclined, WEB_NOTE,
} from './lib/research.js';
import { siteLine } from './lib/topics.js';

export const el = (tag, className, value) => {
  const node = document.createElement(tag);
  if (className) node.className = className;
  if (value !== undefined) node.textContent = value;
  return node;
};

export const button = (className, label, onClick) => {
  const node = el('button', className, label);
  node.type = 'button';
  if (onClick) node.addEventListener('click', onClick);
  return node;
};

/** A modal sheet with a title and a close button. `opener` finds the control again that gets the focus back. */
function openDialog(heading, opener) {
  const dialog = el('dialog', 'research-dialog');
  dialog.setAttribute('aria-labelledby', 'research-title');
  const form = el('form');
  form.noValidate = true;
  const title = el('h2', '', heading);
  title.id = 'research-title';
  const close = button('close', '×', () => dialog.close());
  close.setAttribute('aria-label', 'Close');
  form.append(title, close);
  dialog.append(form);
  dialog.addEventListener('close', () => { dialog.remove(); opener()?.focus(); });
  document.body.append(dialog);
  return { dialog, form };
}

/** The switch of the start dialog. It names the places before the research starts. */
function webSwitch() {
  const label = el('label', 'check web-switch');
  const box = el('input');
  Object.assign(box, { type: 'checkbox', name: 'web', checked: true });
  box.setAttribute('role', 'switch');
  box.setAttribute('aria-describedby', 'research-web-note');
  label.append(box, el('span', '', 'Also look for new sources on the web'));
  const note = el('p', 'meta', WEB_NOTE);
  note.id = 'research-web-note';
  return { box, nodes: [label, note] };
}

/**
 * Asks for a question. `send` returns { research } or { error }; `done` gets the research. With `web`, the dialog has the
 * switch for new sources, and `send` gets its value.
 */
export function openQuestionDialog({ opener, note, value = '', submit, web = false, send, done }) {
  const { dialog, form } = openDialog('What do you want to know?', opener);
  const label = el('label', '', 'Your question');
  const input = el('input');
  Object.assign(input, { type: 'text', name: 'question', autocomplete: 'off', value });
  input.setAttribute('aria-describedby', 'research-error');
  label.append(input);
  const error = el('p', 'error');
  error.id = 'research-error';
  error.setAttribute('role', 'alert');
  const start = el('button', '', submit);
  start.type = 'submit';
  if (note) form.append(el('p', 'meta', note));
  const search = web ? webSwitch() : null;
  form.append(label, ...(search?.nodes ?? []), error, start);

  const fail = (message) => {
    error.textContent = message;
    input.setAttribute('aria-invalid', 'true');
    input.focus();
  };
  form.addEventListener('submit', async (event) => {
    event.preventDefault();
    const problem = questionProblem(input.value);
    if (problem) return fail(problem);
    error.textContent = '';
    input.removeAttribute('aria-invalid');
    start.disabled = true;
    const result = await send(input.value, search?.box.checked);
    start.disabled = false;
    if (!result.research) return fail(result.error);
    done(result.research);
    dialog.close();
  });

  dialog.showModal();
  input.focus();
}

function openStopDialog({ opener, send, done }) {
  const { dialog, form } = openDialog('Stop research?', opener);
  const error = el('p', 'error');
  error.setAttribute('role', 'alert');
  const stop = el('button', '', 'Stop research');
  stop.type = 'submit';
  const keep = button('secondary', 'Keep going', () => dialog.close());
  form.append(el('p', '', 'The answer stays, and new links no longer renew it.'), error, stop, keep);
  form.addEventListener('submit', async (event) => {
    event.preventDefault();
    stop.disabled = true;
    const result = await send();
    stop.disabled = false;
    if (!result.research) {
      error.textContent = result.error;
      return;
    }
    done(result.research);
    dialog.close();
  });
  dialog.showModal();
  keep.focus();
}

const FIRST_FINDINGS = 5;
const FIRST_SOURCES = 10;

/**
 * The text of a statement with one button per marker. `numbers` is the map of `numberSources`. A marker opens the page of
 * its link, unless `go` takes it to another place.
 */
export function cited(text, citations, numbers, go = (id) => location.assign(itemHref(id))) {
  const p = el('p', 'said');
  p.append(...citedParts(text, citations).map((part) => {
    if (!part.id) return part.text;
    const { n, source } = numbers.get(part.id);
    if (!source) {
      const removed = el('span', 'removed-source');
      removed.append(el('span', 'number', String(n)), ' This link was removed');
      return removed;
    }
    const open = button('number', String(n), () => go(part.id, n));
    open.setAttribute('aria-label', source.title || `Source ${n}`);
    return open;
  }));
  return p;
}

/**
 * Shows the research `id` in `root` and keeps it up to date. `onShown` runs once, after the first text is on screen.
 * `onState` runs with each version whose status the page shows.
 * `reread` reads the research again after a change of the reader, so that its text shows at once.
 */
export function showResearch(root, id, { onShown, onState, unfolded = new Set() } = {}) {
  let research = null;
  let renders = 0;
  let onScreen = null; // the version whose text the page shows
  let waiting = null; // a new version that the reader did not ask to see yet
  let asked = false; // the reader changed the research on this page, so the next version renders at once
  const extras = new Map(); // the cited items that `sources` does not list: a source, or null when deleted

  const looks = new Map(); // the looks of this page that run: question id -> the suggestion ids from before
  const lookNotes = new Map(); // question id -> the words about the last look
  const decided = new Set(); // suggestions that this page kept or skipped
  const keptItems = new Map(); // item id -> its pipeline status
  const renewalItems = new Set(); // the kept items that the current renewal waits for
  const cards = new Map(); // suggestion id -> its card
  let renewFrom; // after "Keep": the `updatedAt` of the answer that a run has to replace
  let allCards = false;

  const waitingSuggestions = (next) => (next.suggestions ?? []).filter((suggestion) => !decided.has(suggestion.id));
  const asksForWeb = (next) => next.web === false && !next.stopped && !webDeclined(next.id);
  const isRenewing = (next) => renewFrom !== undefined && next.updatedAt === renewFrom;

  const own = (next) => {
    asked = true;
    follower.set(next);
  };

  const follower = followResearch({
    id,
    onResearch: async (next) => {
      research = next;
      const current = ++renders;
      await Promise.all(unlistedCitations(next).filter((item) => extras.get(item) !== null).map(async (item) => {
        const source = await readSource(item);
        if (source !== undefined) extras.set(item, source);
      }));
      await Promise.all([...keptItems].filter(([, status]) => !isRead(status)).map(async ([item]) => {
        const source = await readSource(item);
        if (source) keptItems.set(item, source.status);
        else if (source === null) keptItems.delete(item);
      }));
      if (current === renders) arrive(next);
    },
    onRetry: () => { status.textContent = 'Could not load the research. Trying again.'; },
    onError: (error) => {
      status.textContent = error.status === 404 ? 'This research is not there any more.' : 'You are not signed in.';
      if (error.status !== 404) showAuthProblem(document.getElementById('banner'));
    },
    hidden: () => document.hidden,
    pending: () => [...keptItems.values()].some((status) => !isRead(status) && !unreadable(status)),
  });

  const head = el('div', 'research-head');
  const question = el('h1');
  const menu = el('details', 'row-menu research-menu');
  const summary = el('summary', '', '⋮');
  summary.setAttribute('aria-label', 'Research menu');
  const panel = el('div', 'row-menu-panel');
  const actions = el('div', 'actions');
  const closeMenu = () => { menu.open = false; };
  actions.append(
    button('secondary', 'Change the question', () => {
      closeMenu();
      openQuestionDialog({
        opener: () => summary,
        value: research.question,
        submit: 'Change the question',
        send: (text) => changeResearch(id, { question: text }),
        done: own,
      });
    }),
    button('secondary', 'Stop research', () => {
      closeMenu();
      openStopDialog({ opener: () => (research.stopped ? heading.answer : summary), send: () => changeResearch(id, { stopped: true }), done: own });
    }),
  );
  const webError = el('p', 'error');
  webError.setAttribute('role', 'alert');
  const webHint = el('p', 'meta', WEB_NOTE);
  const webButton = button('secondary', '', async () => {
    if (await switchWeb(!research.web, webButton, webError)) {
      closeMenu();
      summary.focus();
    }
  });
  actions.append(webButton);
  panel.append(actions, webHint, webError);
  menu.append(summary, panel);
  menu.addEventListener('keydown', (event) => {
    if (event.key === 'Escape' && menu.open) {
      closeMenu();
      summary.focus();
    }
  });
  menu.hidden = true;
  head.append(question, menu);

  const state = el('p', 'research-state-line');
  state.setAttribute('role', 'status');
  const lamp = el('span', 'lamp');
  lamp.setAttribute('aria-hidden', 'true');
  const status = el('span', '', 'Loading...');
  state.append(lamp, status);

  const again = el('div', 'research-again');
  const againError = el('p', 'error');
  againError.setAttribute('role', 'alert');
  const startAgain = button('secondary', 'Start again', async () => {
    startAgain.disabled = true;
    againError.textContent = '';
    const result = await changeResearch(id, { stopped: false });
    startAgain.disabled = false;
    if (!result.research) {
      againError.textContent = result.error;
      return;
    }
    own(result.research);
    heading.answer.focus({ preventScroll: true });
  });
  again.append(startAgain, againError);
  again.hidden = true;

  // The headings stay in the page; only the content under a heading is replaced, and only when it changes.
  const heading = {};
  const body = {};
  const shown = {};
  const sections = [['answer', 'The answer so far'], ['found', 'What it found'], ['open', 'Still open'], ['sources', 'Sources']].map(([key, label]) => {
    const section = el('section');
    heading[key] = el('h2', '', label);
    heading[key].tabIndex = -1;
    body[key] = el('div');
    section.dataset.section = key;
    if (key === 'answer') section.className = 'item sheet';
    section.append(heading[key], body[key]);
    return section;
  });
  const fresh = el('section', 'fresh');
  fresh.dataset.section = 'new';
  const cardList = el('div', 'fresh-cards');
  const showAll = button('secondary', 'Show all', () => {
    allCards = true;
    renderCards(onScreen);
    cardList.children[2]?.focus();
  });
  const said = el('p', 'status said-skip');
  said.setAttribute('role', 'status');
  const askError = el('p', 'error');
  askError.setAttribute('role', 'alert');
  const switchOn = button('', 'Switch it on', async () => {
    if (await switchWeb(true, switchOn, askError)) heading.sources.focus({ preventScroll: true });
  });
  const notNow = button('secondary', 'Not now', () => {
    declineWeb(research.id, true);
    renderCards(onScreen);
    shown.new = contentOf(onScreen).signatures.new;
    heading.sources.focus({ preventScroll: true });
  });
  const askActions = el('div', 'actions');
  askActions.append(switchOn, notNow);
  const ask = el('article', 'item sheet web-ask');
  ask.append(el('h3', '', 'Look for new sources on the web?'), el('p', '', WEB_NOTE), askActions, askError);
  ask.hidden = true;
  fresh.append(ask, cardList, showAll, said);
  showAll.hidden = true;
  sections.splice(3, 0, fresh);

  // The bar is over the page, so that it moves nothing. It stays in the page, so that a screen reader hears its text.
  const bar = el('div', 'research-new');
  bar.setAttribute('role', 'status');
  const offer = el('span');
  const show = button('', 'Show it', () => {
    renderNow(waiting);
    heading.answer.scrollIntoView();
    heading.answer.focus({ preventScroll: true });
  });
  root.replaceChildren(head, state, again, ...sections, bar);
  root.hidden = false;

  function fill(key, signature, build) {
    if (shown[key] === signature) return;
    shown[key] = signature;
    body[key].replaceChildren(...build());
  }

  const sheet = (...children) => {
    const node = el('div', 'item sheet');
    node.append(...children);
    return node;
  };

  /** Switches the search on the web. The button keeps the focus while it waits. */
  async function switchWeb(web, control, error) {
    if (control.getAttribute('aria-disabled') === 'true') return false;
    control.setAttribute('aria-disabled', 'true');
    error.textContent = '';
    const result = await changeResearch(id, { web });
    control.removeAttribute('aria-disabled');
    if (!result.research) {
      error.textContent = result.error;
      return false;
    }
    declineWeb(id, !web);
    own(result.research);
    return true;
  }

  function suggestionCard(suggestion) {
    const card = el('article', 'item sheet found-card');
    card.tabIndex = -1;
    const title = el('h3');
    title.id = `suggestion-${suggestion.id}`;
    title.append(isHttpUrl(suggestion.url) ? link(suggestion.title, suggestion.url) : suggestion.title);
    card.setAttribute('aria-labelledby', title.id);
    const error = el('p', 'error');
    error.setAttribute('role', 'alert');
    const actions = el('div', 'actions');
    const keep = button('', 'Keep', () => decide(suggestion, card, error, keepSource));
    const skip = button('secondary', 'Skip', () => decide(suggestion, card, error, skipSource));
    for (const control of [keep, skip]) control.setAttribute('aria-describedby', title.id);
    actions.append(keep, skip);
    card.append(el('p', 'quiet-text eyebrow', 'Squirrel found a new one'), title, el('p', 'meta', placeName(suggestion.place)),
      el('p', 'reason', suggestion.reason), actions, error);
    return card;
  }

  async function decide(suggestion, card, error, send) {
    const controls = [...card.querySelectorAll('button')];
    if (controls[0].getAttribute('aria-disabled') === 'true') return;
    for (const control of controls) control.setAttribute('aria-disabled', 'true');
    error.textContent = '';
    said.textContent = '';
    const result = await send(id, suggestion.id);
    if (result.error) {
      for (const control of controls) control.removeAttribute('aria-disabled');
      error.textContent = result.error;
      follower.refresh();
      return;
    }
    const held = card.contains(document.activeElement) || document.activeElement === document.body;
    const place = [...cardList.children].indexOf(card);
    decided.add(suggestion.id);
    renderCards(onScreen);
    shown.new = contentOf(onScreen).signatures.new;
    if (held) (cardList.children[place] ?? heading.sources).focus();
    if (send === skipSource) said.textContent = 'Skipped. It will not be suggested again.';
    else {
      keptItems.set(result.body.itemId, 'captured');
      if (!research.stopped) {
        if (!isRenewing(research)) renewalItems.clear();
        renewalItems.add(result.body.itemId);
        renewFrom = research.updatedAt;
      }
      asked = true;
      renderState(research);
    }
    follower.refresh();
  }

  /** The cards of the new sources. A card keeps its node, so that it keeps the focus and its error. */
  function renderCards(next) {
    const waiting = waitingSuggestions(next);
    for (const [key, card] of cards) {
      if (waiting.some((suggestion) => suggestion.id === key)) continue;
      card.remove();
      cards.delete(key);
    }
    waiting.forEach((suggestion, i) => {
      if (!cards.has(suggestion.id)) cards.set(suggestion.id, suggestionCard(suggestion));
      const card = cards.get(suggestion.id);
      card.hidden = !allCards && i >= 2;
      if (cardList.children[i] !== card) cardList.insertBefore(card, cardList.children[i] ?? null);
    });
    showAll.hidden = allCards || waiting.length <= 2;
    ask.hidden = !asksForWeb(next);
  }

  /** "Look" at each open question. It changes at once, also while a new text waits. */
  function renderLooks(next) {
    for (const row of body.open.querySelectorAll('[data-question]')) {
      const open = next.questions.find((question) => question.id === row.dataset.question);
      if (!open) continue;
      let look = row.querySelector('.look');
      if (next.web !== true || next.stopped) {
        look?.remove();
        continue;
      }
      if (!look) {
        look = el('div', 'look');
        const control = button('secondary', 'Look', () => startLook(row.dataset.question, control));
        control.setAttribute('aria-describedby', row.firstElementChild.id);
        const note = el('p', 'quiet-text');
        note.setAttribute('role', 'status');
        look.append(control, note);
        row.append(look);
      }
      const [control, note] = look.children;
      const looking = open.state === 'looking';
      control.textContent = looking ? 'Looking...' : 'Look';
      if (looking) control.setAttribute('aria-disabled', 'true');
      else control.removeAttribute('aria-disabled');
      const words = looking ? '' : lookNotes.get(open.id) ?? '';
      if (note.textContent !== words) note.textContent = words;
    }
  }

  async function startLook(questionId, control) {
    if (control.getAttribute('aria-disabled') === 'true') return;
    control.setAttribute('aria-disabled', 'true');
    control.textContent = 'Looking...';
    lookNotes.delete(questionId);
    control.nextElementSibling.textContent = '';
    const known = new Set((research.suggestions ?? []).map((suggestion) => suggestion.id));
    const result = await lookForSources(id, questionId);
    if (result.error) {
      lookNotes.set(questionId, result.error);
      renderLooks(research);
      return;
    }
    looks.set(questionId, known);
    follower.set({ ...research, questions: research.questions.map((open) => (open.id === questionId ? { ...open, state: 'looking' } : open)) });
    follower.refresh();
  }

  /** Says what a look of this page found. New cards show at once, because the reader asked for them. */
  function settleLooks(next) {
    for (const [questionId, known] of looks) {
      const open = next.questions.find((question) => question.id === questionId);
      if (open?.state === 'looking') continue;
      looks.delete(questionId);
      if (next.web !== true || next.stopped) continue; // the look was cancelled
      const found = waitingSuggestions(next).some((suggestion) => !known.has(suggestion.id));
      if (found) asked = true;
      lookNotes.set(questionId, found ? 'Found something new. It is above the sources.' : 'Nothing new found');
    }
  }

  /** The status of each kept link, at its source. It changes at once, also while a new text waits. */
  function renderStatuses() {
    for (const node of body.sources.querySelectorAll('.read-status')) {
      const status = keptItems.get(node.dataset.item);
      node.hidden = !status;
      const words = status ? itemStatusWords(status) : '';
      if (node.textContent !== words) node.textContent = words;
    }
  }

  /** The status of the research. Its words may change at any time. */
  function renderState(next) {
    menu.hidden = next.stopped;
    again.hidden = !next.stopped;
    if (!next.stopped) againError.textContent = '';
    const noneToRead = () => [...renewalItems].every((item) => !keptItems.has(item) || unreadable(keptItems.get(item)));
    if (renewFrom !== undefined && (next.updatedAt !== renewFrom || noneToRead())) renewFrom = undefined;
    const renewing = isRenewing(next);
    state.classList.toggle('resting', !isBusyResearch(next) && !renewing);
    webButton.hidden = typeof next.web !== 'boolean';
    webButton.textContent = next.web ? 'Stop looking for new sources' : 'Look for new sources on the web';
    webHint.hidden = next.web !== false;
    renderLooks(next);
    renderStatuses();
    const line = stateLine(next, { renewing });
    if (status.textContent !== line) status.textContent = line;
    onState?.(next);
  }

  /** The line under the answer on screen. Its day words change as time passes. */
  function renderUpdated() {
    const line = body.answer.querySelector('.updated');
    if (!line) return;
    const words = updatedWords(onScreen.updatedAt, onScreen.sources.length);
    if (line.textContent !== words) line.textContent = words;
  }

  // The rows of the sources, and the function that unfolds the list of them.
  const sourceList = el('ul', 'items short');
  sourceList.id = 'research-sources';
  const allSources = button('secondary show-all', '');
  const drawSources = foldRows(allSources, sourceList, FIRST_SOURCES, unfolded, 'sources');
  const findList = el('ul', 'finds');
  findList.id = 'research-findings';
  const allFindings = button('secondary show-all', '');
  const drawFindings = foldRows(allFindings, findList, FIRST_FINDINGS, unfolded, 'findings');

  /** A marker takes the reader to the row of its source. */
  function goToSource(_, n) {
    const row = sourceList.querySelector(`[data-n="${n}"]`);
    if (row.hidden) allSources.click();
    row.scrollIntoView({ block: 'center' });
    row.querySelector('a').focus({ preventScroll: true });
  }

  function findingRow(finding, i, numbers) {
    const li = el('li');
    const marker = el('span', `gem ${kindTone(finding)}`);
    marker.setAttribute('aria-hidden', 'true');
    marker.append(el('i'));
    const words = el('div');
    words.append(cited(finding.text, finding.citations, numbers, goToSource));
    const kind = el('span', 'kind', kindWords(finding));
    if (!finding.why) words.append(el('p', 'quiet-text kind', kind.textContent));
    else {
      const why = el('p', 'why', finding.why);
      why.id = `why-${finding.id ?? i}`;
      const toggle = button('secondary finds-box', '');
      toggle.append(el('b', '', 'Why it matters'), ' ', kind);
      unfolding(toggle, why, unfolded.has(why.id), (open) => {
        remember(unfolded, why.id, open);
        why.hidden = !open;
      });
      words.append(toggle, why);
    }
    li.append(marker, words);
    return li;
  }

  function sourceRow({ n, source }) {
    const li = el('li', 'item row source');
    li.dataset.n = n;
    const line = el('span', 'row-line', siteLine(source, source.sourceType));
    const status = el('span', 'read-status');
    status.dataset.item = source.id;
    line.append(' ', status);
    const card = el('div', 'row-card');
    card.append(cardLink(itemHref(source.id), el('span', 'number', String(n)), source.title || `Source ${n}`, line));
    li.append(card);
    return li;
  }

  /** The text of the page as `next` gives it: the numbered sources and one signature per part. */
  function contentOf(next) {
    const numbers = numberSources(next, extras);
    const used = (citations) => citations.map((item) => {
      const { n, source } = numbers.get(item);
      return [item, n, source === null, source?.title ?? null];
    });
    // The day, not the words "today" and "yesterday": the passing of a day is no new version.
    const updated = next.updatedAt ? [new Date(next.updatedAt).toDateString(), next.sources.length] : null;
    const sources = [...numbers.values()].filter(({ source }) => source);
    const signatures = Object.fromEntries(Object.entries({
      question: next.question,
      answer: [next.answer, used(next.citations), next.answer ? updated : missingAnswer(next)],
      found: next.findings.map((finding) => [finding.text, finding.why, kindWords(finding), used(finding.citations)]),
      open: next.questions.map((open) => [open.id, open.text]),
      new: [waitingSuggestions(next).map((suggestion) => suggestion.id), asksForWeb(next)],
      sources,
    }).map(([key, data]) => [key, JSON.stringify(data)]));
    return { numbers, sources, signatures };
  }

  /**
   * Shows a version of the research. New text replaces the old one at once only when it cannot move the reader: on the first
   * load, after a change of the reader, and at the top of the page without focus in the view. Else the bar offers it.
   */
  function arrive(next) {
    settleLooks(next);
    const { signatures } = contentOf(next);
    const changed = Object.keys(signatures).some((key) => shown[key] !== signatures[key]);
    const reading = question.getBoundingClientRect().bottom <= 0 || root.contains(document.activeElement);
    if (!changed || asked || shown.answer === undefined || !reading) return renderNow(next);
    renderState(next);
    renderUpdated();
    waiting = next;
    const answerIsNew = next.answer && JSON.stringify([next.answer, next.citations]) !== JSON.stringify([onScreen.answer, onScreen.citations]);
    const words = answerIsNew ? 'A new answer is ready' : 'The research has changed';
    if (offer.textContent !== words) offer.textContent = words;
    if (!bar.hasChildNodes()) bar.append(offer, show);
  }

  function renderNow(next) {
    asked = false;
    waiting = null;
    bar.replaceChildren();
    renderState(next);
    render(next);
  }

  function render(next) {
    const first = !onScreen;
    onScreen = next;
    const { numbers, sources, signatures } = contentOf(next);
    document.title = `Squirrel: ${next.question}`;
    shown.question = signatures.question;
    if (question.textContent !== next.question) question.textContent = next.question;

    fill('answer', signatures.answer, () => {
      if (!next.answer) return [el('p', 'status', missingAnswer(next))];
      const content = [cited(next.answer, next.citations, numbers, goToSource)];
      if (next.updatedAt) content.push(el('p', 'quiet-text updated'));
      return content;
    });

    fill('found', signatures.found, () => {
      if (next.findings.length === 0) return [el('p', 'status', 'No findings yet.')];
      findList.replaceChildren(...next.findings.map((finding, i) => findingRow(finding, i, numbers)));
      drawFindings();
      return [sheet(findList, allFindings)];
    });

    fill('open', signatures.open, () => {
      if (next.questions.length === 0) return [el('p', 'status', 'No open questions.')];
      const list = el('ul', 'open-questions');
      list.append(...next.questions.map((open) => {
        const li = el('li');
        li.dataset.question = open.id;
        const words = el('span', '', open.text);
        words.id = `question-${open.id}`;
        li.append(words);
        return li;
      }));
      return [sheet(list)];
    });
    renderLooks(next);

    renderCards(next);
    shown.new = signatures.new;

    fill('sources', signatures.sources, () => {
      if (sources.length === 0) return [el('p', 'status', 'No sources yet.')];
      sourceList.replaceChildren(...sources.map(sourceRow));
      drawSources();
      return [sourceList, allSources];
    });
    renderStatuses();
    renderUpdated();
    if (first) onShown?.();
  }

  connectLive({ onResearch: follower.notify, onState: follower.setLive });
  follower.refresh();
  return {
    reread() {
      asked = true;
      follower.refresh();
    },
  };
}

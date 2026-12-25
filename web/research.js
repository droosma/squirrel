// The research view of a topic (topics.html?id=<topic>) and the dialogs of research (capture contract v18).
// Every value from the API is set with textContent (D21): an answer with markup shows as text.
import { itemHref } from './lib/ask.js';
import { isHttpUrl } from './lib/capture.js';
import { connectLive } from './lib/live.js';
import { link, showAuthProblem } from './lib/page.js';
import {
  changeResearch, citedParts, followResearch, isBusyResearch, kindWords, missingAnswer, numberSources, questionProblem,
  kindTone, readSource, stateLine, unlistedCitations, updatedWords,
} from './lib/research.js';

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

/** Asks for a question. `send` returns { research } or { error }; `done` gets the research. */
export function openQuestionDialog({ opener, note, value = '', submit, send, done }) {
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
  form.append(label, error, start);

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
    const result = await send(input.value);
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

/** The text of a statement with one button per marker. `numbers` is the map of `numberSources`. */
export function cited(text, citations, numbers) {
  const p = el('p', 'said');
  p.append(...citedParts(text, citations).map((part) => {
    if (!part.id) return part.text;
    const { n, source } = numbers.get(part.id);
    if (!source) {
      const removed = el('span', 'removed-source');
      removed.append(el('span', 'number', String(n)), ' This link was removed');
      return removed;
    }
    const open = button('number', String(n), () => location.assign(itemHref(part.id)));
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
export function showResearch(root, id, { onShown, onState } = {}) {
  let research = null;
  let renders = 0;
  let onScreen = null; // the version whose text the page shows
  let waiting = null; // a new version that the reader did not ask to see yet
  let asked = false; // the reader changed the research on this page, so the next version renders at once
  const extras = new Map(); // the cited items that `sources` does not list: a source, or null when deleted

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
      if (current === renders) arrive(next);
    },
    onRetry: () => { status.textContent = 'Could not load the research. Trying again.'; },
    onError: (error) => {
      status.textContent = error.status === 404 ? 'This research is not there any more.' : 'You are not signed in.';
      if (error.status !== 404) showAuthProblem(document.getElementById('banner'));
    },
    hidden: () => document.hidden,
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
  panel.append(actions);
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

  /** The status of the research. Its words may change at any time. */
  function renderState(next) {
    menu.hidden = next.stopped;
    again.hidden = !next.stopped;
    if (!next.stopped) againError.textContent = '';
    state.classList.toggle('resting', !isBusyResearch(next));
    const line = stateLine(next);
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
      found: next.findings.map((finding) => [finding.text, kindWords(finding), used(finding.citations)]),
      open: next.questions.map((open) => open.text),
      sources,
    }).map(([key, data]) => [key, JSON.stringify(data)]));
    return { numbers, sources, signatures };
  }

  /**
   * Shows a version of the research. New text replaces the old one at once only when it cannot move the reader: on the first
   * load, after a change of the reader, and at the top of the page without focus in the view. Else the bar offers it.
   */
  function arrive(next) {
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
      const content = [cited(next.answer, next.citations, numbers)];
      if (next.updatedAt) content.push(el('p', 'quiet-text updated'));
      return content;
    });

    fill('found', signatures.found, () => {
      if (next.findings.length === 0) return [el('p', 'status', 'No findings yet.')];
      const list = el('ul', 'finds');
      list.append(...next.findings.map((finding) => {
        const li = el('li');
        const marker = el('span', `gem ${kindTone(finding)}`);
        marker.setAttribute('aria-hidden', 'true');
        marker.append(el('i'));
        const words = el('div');
        words.append(cited(finding.text, finding.citations, numbers), el('p', 'quiet-text kind', kindWords(finding)));
        li.append(marker, words);
        return li;
      }));
      return [sheet(list)];
    });

    fill('open', signatures.open, () => {
      if (next.questions.length === 0) return [el('p', 'status', 'No open questions.')];
      const list = el('ul', 'open-questions');
      list.append(...next.questions.map((open) => el('li', '', open.text)));
      return [sheet(list)];
    });

    fill('sources', signatures.sources, () => {
      if (sources.length === 0) return [el('p', 'status', 'No sources yet.')];
      const list = el('ul', 'items');
      list.append(...sources.map(({ n, source }) => {
        const li = el('li', 'item source');
        const title = el('h3');
        const open = link(source.title || `Source ${n}`, itemHref(source.id));
        title.append(el('span', 'number', String(n)), open);
        li.append(title);
        const meta = el('p', 'meta', [source.sourceType, source.capturedAt && new Date(source.capturedAt).toLocaleDateString()].filter(Boolean).join(' · '));
        if (source.url && isHttpUrl(source.url)) meta.append(link('Original page', source.url));
        li.append(meta);
        if (source.summary) li.append(el('p', 'summary', source.summary));
        return li;
      }));
      return [list];
    });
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

// The research view of a topic (topics.html?id=<topic>) and the dialogs of research (capture contract v18).
// Every value from the API is set with textContent (D21): an answer with markup shows as text.
import { itemHref } from './lib/ask.js';
import { isHttpUrl } from './lib/capture.js';
import { connectLive } from './lib/live.js';
import { link, showAuthProblem } from './lib/page.js';
import {
  changeResearch, citedParts, followResearch, isBusyResearch, kindWords, missingAnswer, numberSources, questionProblem,
  readSource, stateLine, unlistedCitations,
} from './lib/research.js';

const el = (tag, className, value) => {
  const node = document.createElement(tag);
  if (className) node.className = className;
  if (value !== undefined) node.textContent = value;
  return node;
};

const button = (className, label, onClick) => {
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

/** Shows the research `id` in `root` and keeps it up to date. */
export function showResearch(root, id) {
  let research = null;
  let renders = 0;
  const extras = new Map(); // the cited items that `sources` does not list: a source, or null when deleted

  const follower = followResearch({
    id,
    onResearch: async (next) => {
      research = next;
      const current = ++renders;
      await Promise.all(unlistedCitations(next).filter((item) => extras.get(item) !== null).map(async (item) => {
        const source = await readSource(item);
        if (source !== undefined) extras.set(item, source);
      }));
      if (current === renders) keepPlace(() => render(next));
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
        done: follower.set,
      });
    }),
    button('secondary', 'Stop research', () => {
      closeMenu();
      openStopDialog({ opener: () => (research.stopped ? heading.answer : summary), send: () => changeResearch(id, { stopped: true }), done: follower.set });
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

  // The headings stay in the page; only the content under a heading is replaced, and only when it changes.
  const heading = {};
  const body = {};
  const shown = {};
  const sections = [['answer', 'The answer so far'], ['found', 'What it found'], ['open', 'Still open'], ['sources', 'Sources']].map(([key, label]) => {
    const section = el('section');
    heading[key] = el('h2', '', label);
    heading[key].tabIndex = -1;
    heading[key].dataset.place = key;
    body[key] = el('div');
    section.dataset.section = key;
    section.append(heading[key], body[key]);
    return section;
  });
  root.replaceChildren(head, state, ...sections);
  root.hidden = false;

  function fill(key, data, build) {
    const signature = JSON.stringify(data);
    if (shown[key] === signature) return;
    shown[key] = signature;
    body[key].replaceChildren(...build());
  }

  /** The text of a statement with one button per marker. */
  function cited(text, citations, numbers, scope) {
    const p = el('p', 'said');
    let marker = 0;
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
      open.dataset.place = `${scope}:${marker++}:${part.id}`;
      open.dataset.source = part.id;
      return open;
    }));
    return p;
  }

  const sheet = (...children) => {
    const node = el('div', 'item sheet');
    node.append(...children);
    return node;
  };

  function render(next) {
    const numbers = numberSources(next, extras);
    const used = (citations) => citations.map((item) => {
      const { n, source } = numbers.get(item);
      return [item, n, source === null, source?.title ?? null];
    });
    document.title = `Squirrel: ${next.question}`;
    if (question.textContent !== next.question) question.textContent = next.question;
    menu.hidden = next.stopped;
    state.classList.toggle('resting', !isBusyResearch(next));
    const line = stateLine(next);
    if (status.textContent !== line) status.textContent = line;

    const updated = next.updatedAt ? `Updated ${new Date(next.updatedAt).toLocaleDateString()}, from ${next.sources.length} ${next.sources.length === 1 ? 'source' : 'sources'}` : '';
    fill('answer', [next.answer, used(next.citations), next.answer ? updated : missingAnswer(next)], () => {
      if (!next.answer) return [el('p', 'status', missingAnswer(next))];
      const content = [cited(next.answer, next.citations, numbers, 'answer')];
      if (updated) content.push(el('p', 'quiet-text', updated));
      return [sheet(...content)];
    });

    fill('found', next.findings.map((finding) => [finding.text, kindWords(finding), used(finding.citations)]), () => {
      if (next.findings.length === 0) return [el('p', 'status', 'No findings yet.')];
      const list = el('ul', 'finds');
      list.append(...next.findings.map((finding, index) => {
        const li = el('li');
        li.dataset.place = `finding:${finding.id}`;
        li.dataset.row = `finding:${index}`;
        li.append(cited(finding.text, finding.citations, numbers, `finding:${finding.id}`), el('p', 'quiet-text kind', kindWords(finding)));
        return li;
      }));
      return [sheet(list)];
    });

    fill('open', next.questions.map((open) => open.text), () => {
      if (next.questions.length === 0) return [el('p', 'status', 'No open questions.')];
      const list = el('ul', 'open-questions');
      list.append(...next.questions.map((open, index) => {
        const li = el('li', '', open.text);
        li.dataset.place = `question:${open.id}`;
        li.dataset.row = `question:${index}`;
        return li;
      }));
      return [sheet(list)];
    });

    const sources = [...numbers.values()].filter(({ source }) => source);
    fill('sources', sources, () => {
      if (sources.length === 0) return [el('p', 'status', 'No sources yet.')];
      const list = el('ul', 'items');
      list.append(...sources.map(({ n, source }) => {
        const li = el('li', 'item source');
        li.dataset.place = `source:${source.id}`;
        const title = el('h3');
        const open = link(source.title || `Source ${n}`, itemHref(source.id));
        open.dataset.place = `title:${source.id}`;
        open.dataset.source = source.id;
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
  }

  /** Runs `change` so that what the user reads stays where it is on the screen, and the focus stays. */
  function keepPlace(change) {
    const focused = root.contains(document.activeElement) ? document.activeElement : null;
    const section = focused?.closest('[data-section]')?.dataset.section;
    const top = (node) => node.getBoundingClientRect().top;
    // The topic lists are below the research, so the marks come from the whole topic page.
    const page = root.parentElement;
    const find = (place) => page.querySelector(`[data-place="${CSS.escape(place)}"]`);
    const all = [focused, ...page.querySelectorAll('[data-place]')]
      .filter((node) => node?.dataset.place)
      .map((node) => {
        const row = node.closest('[data-row]');
        return { node, place: node.dataset.place, top: top(node), row: row?.dataset.row, rowTop: row && top(row) };
      });
    // The marks in view, the focused one first. When none starts in view, the nearest one above the screen leads.
    const inView = all.filter((mark) => mark.top >= 0 && mark.top < innerHeight);
    const marks = inView.length > 0 ? inView : all.filter((mark) => mark.top < 0).sort((a, b) => b.top - a.top);
    // At the top of the page only a focused mark is kept: a longer answer would push it down.
    const keep = scrollY > 0 || (focused !== null && marks[0]?.node === focused);

    change();

    if (focused && !focused.isConnected) {
      const again = (focused.dataset.place && find(focused.dataset.place))
        ?? (focused.dataset.source && root.querySelector(`[data-section="${section}"] [data-source="${CSS.escape(focused.dataset.source)}"]`))
        ?? heading[section];
      again?.focus({ preventScroll: true });
    }
    if (!keep) return;
    // A mark that stayed in the page is surer than one in replaced text: the text before it can have grown after it.
    const rank = ({ node }) => (node === focused ? 0 : node.isConnected ? 1 : 2);
    if (inView.length > 0) marks.sort((a, b) => rank(a) - rank(b));
    // A mark can leave the page, so the others stand in for it. A row can come back with a new id: then its place in
    // the list stands in.
    for (const mark of marks) {
      const same = mark.node.isConnected ? mark.node : find(mark.place);
      const node = same ?? (mark.row !== undefined && root.querySelector(`[data-row="${mark.row}"]`));
      if (!node) continue;
      scrollBy(0, top(node) - (same ? mark.top : mark.rowTop));
      return;
    }
  }

  connectLive({ onResearch: follower.notify, onState: follower.setLive });
  follower.refresh();
}

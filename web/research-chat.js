// The chat of a research topic (topics.html?id=<topic>&view=chat, capture contract v18).
// Every value from the API is set with textContent (D21): an answer with markup shows as text.
import { isFinalAsk } from './lib/ask.js';
import { connectLive } from './lib/live.js';
import { showAuthProblem } from './lib/page.js';
import {
  addOpenQuestion, followMessages, keepAnswer, MAX_TOPIC_SOURCES, numberSources, POLL_MS, questionProblem, readResearch, readSource,
  sendMessage, startingQuestions, stateWords, unlistedCitations,
} from './lib/research.js';
import { squirrelArt } from './lib/squirrel.js';
import { button, cited, el } from './research.js';

const NEAR_END = 48;

const isWriting = (message) => message.status === 'pending' || message.status === 'answering';

/**
 * Shows the chat of the research `id` in `root`. `sources` is the number of items of the topic, `back` the address of
 * the research page. `onKept` runs when an answer changed the research page. Returns { close }.
 */
export function showChat(root, { id, name, sources, back, onBack, onKept }) {
  let research = null;
  let messages = null;
  let closed = false;
  let lost = false; // the last read failed
  let sending = false;
  let atEnd = false; // the reader is at the end, so new text stays in view
  let renders = 0;
  let timer = null;
  const turns = new Map(); // message id -> { node, question, reply, signature, final }
  const extras = new Map(); // the cited items that `sources` does not list: a source, or null when deleted
  const failures = new Map(); // message id -> why "keep" or "put on the open list" failed
  const leaving = new AbortController();

  const backLink = el('a', 'chat-back', `‹ ${name}`);
  backLink.href = back;
  backLink.addEventListener('click', (event) => {
    if (event.button !== 0 || event.ctrlKey || event.metaKey || event.shiftKey || event.altKey) return;
    event.preventDefault();
    onBack();
  });
  const title = el('h1', '', 'Chat with this topic');
  const read = Math.min(sources, MAX_TOPIC_SOURCES);
  const newest = sources > read ? 'newest ' : '';
  const note = el('p', 'chat-note', `Answers come only from the ${read} ${newest}${read === 1 ? 'source' : 'sources'} of this topic.`);
  const list = el('ol', 'turns');
  const status = el('p', 'status', 'Loading...');
  status.setAttribute('role', 'status');
  const starters = el('div', 'starters');
  // It stays in the page, so that a screen reader hears its text.
  const heard = el('p', 'heard');
  heard.setAttribute('role', 'status');

  const form = el('form', 'chat-form');
  form.noValidate = true;
  const input = el('textarea');
  Object.assign(input, { name: 'question', rows: 1, placeholder: 'Your question', enterKeyHint: 'send' });
  input.setAttribute('aria-label', 'Your question');
  input.setAttribute('aria-describedby', 'chat-error');
  const ask = el('button', '', 'Ask');
  ask.type = 'submit';
  const error = el('p', 'error');
  error.id = 'chat-error';
  error.setAttribute('role', 'alert');
  form.append(error, input, ask);
  root.replaceChildren(backLink, title, note, list, status, starters, heard, form);

  const toEnd = () => scrollTo(0, document.documentElement.scrollHeight);
  addEventListener('scroll', () => { atEnd = scrollY + innerHeight >= document.documentElement.scrollHeight - NEAR_END; }, { passive: true, signal: leaving.signal });
  // The keyboard of a phone makes the window lower.
  addEventListener('resize', () => { if (atEnd) toEnd(); }, { signal: leaving.signal });

  const follower = followMessages({
    id,
    onMessages: async (next) => {
      messages = next;
      lost = false;
      if (!research) return;
      const current = ++renders;
      await readExtras();
      if (current === renders && !closed) render();
    },
    onRetry: () => {
      lost = true;
      status.textContent = 'Could not load the conversation. Trying again.';
      render();
    },
    onError: fail,
    hidden: () => document.hidden,
  });
  const live = connectLive({ onResearchMessage: follower.notify, onState: follower.setLive });

  function fail({ status: code }) {
    status.textContent = code === 404 ? 'This research is not there any more.' : 'You are not signed in.';
    form.hidden = true;
    starters.replaceChildren();
    if (code !== 404) showAuthProblem(document.getElementById('banner'));
  }

  const numbered = () => numberSources({ ...research, findings: [...research.findings, ...(messages ?? [])] }, extras);

  async function readExtras() {
    const all = { ...research, findings: [...research.findings, ...messages] };
    await Promise.all(unlistedCitations(all).filter((item) => extras.get(item) !== null).map(async (item) => {
      const source = await readSource(item);
      if (source !== undefined) extras.set(item, source);
    }));
  }

  /** A button under an answer. Once done it keeps the focus and ignores further taps. */
  function action(message, done, label, doneLabel, run) {
    const node = button('secondary', done ? doneLabel : label);
    if (done) node.setAttribute('aria-disabled', 'true');
    let busy = false;
    node.addEventListener('click', async () => {
      if (busy || node.getAttribute('aria-disabled')) return;
      busy = true;
      const problem = await run();
      busy = false;
      if (closed) return;
      if (problem) failures.set(message.id, problem);
      else failures.delete(message.id);
      render();
    });
    return node;
  }

  function keep(message) {
    return action(message, Boolean(message.keptFindingId), 'Keep as finding', 'Kept in the topic', async () => {
      const { body, error: problem } = await keepAnswer(id, message.id);
      if (!body) return problem;
      onKept();
      if (!closed) follower.change(message.id, { keptFindingId: body.id });
      return null;
    });
  }

  const onList = (message) => research.questions.some((open) => open.text === message.question);

  function putOnList(message) {
    return action(message, onList(message), 'Put it on the open list', 'On the open list', async () => {
      const { body, error: problem } = await addOpenQuestion(id, message.question);
      if (!body) return problem;
      onKept();
      research.questions.push(body);
      return null;
    });
  }

  const again = (message) => (research.stopped ? [] : [button('secondary', 'Ask again', () => start(message.question))]);

  function replyTo(message, numbers) {
    if (message.status === 'answered') {
      const sheet = el('div', 'item sheet');
      sheet.append(cited(message.answer, message.citations, numbers));
      if (message.answered && message.citations.length > 0) sheet.append(keep(message));
      else if (!message.answered) sheet.append(putOnList(message));
      return [sheet];
    }
    if (message.status === 'failed') return [el('p', 'status', `Could not answer: ${message.error ?? 'unknown error'}`), ...again(message)];
    const content = [];
    if (isWriting(message)) {
      const row = el('div', 'run-art');
      row.append(squirrelArt(document, 'burying', 104), el('p', 'voice', 'Digging in your sources…'));
      content.push(row);
    } else content.push(el('p', 'status', stateWords(message.status)));
    if (lost) content.push(...again(message));
    return content;
  }

  function turnOf(message) {
    let turn = turns.get(message.id);
    if (!turn) {
      const node = el('li', 'turn');
      const question = el('p', 'me', message.question);
      question.tabIndex = -1;
      const reply = el('div', 'reply');
      node.append(question, reply);
      turn = { node, question, reply };
      turns.set(message.id, turn);
    }
    return turn;
  }

  function render() {
    if (closed || !research || !messages) return;
    const first = list.dataset.loaded === undefined;
    list.dataset.loaded = '';
    const stick = first ? messages.length > 0 : atEnd;
    const numbers = numbered();
    if (!lost) status.textContent = '';
    for (const [index, message] of messages.entries()) {
      const isNew = !turns.has(message.id);
      const turn = turnOf(message);
      const signature = JSON.stringify([
        isWriting(message) ? 'writing' : message.status, message.answer, message.citations, message.answered, message.keptFindingId,
        message.error, message.status === 'answered' && onList(message), lost && !isFinalAsk(message), failures.get(message.id),
        message.citations.map((item) => { const { n, source } = numbers.get(item); return [n, source === null, source?.title]; }),
      ]);
      if (turn.signature !== signature) {
        const focus = [...turn.reply.querySelectorAll('button')].indexOf(document.activeElement);
        turn.signature = signature;
        const content = replyTo(message, numbers);
        const problem = failures.get(message.id);
        if (problem) {
          const text = el('p', 'error', problem);
          text.setAttribute('role', 'alert');
          content.push(text);
        }
        turn.reply.replaceChildren(...content);
        if (focus >= 0) turn.reply.querySelectorAll('button')[focus]?.focus({ preventScroll: true });
      }
      const arrived = isNew && !list.children[index];
      if (list.children[index] !== turn.node) list.insertBefore(turn.node, list.children[index] ?? null);
      if (!first && isFinalAsk(message) && (arrived || (!isNew && !turn.final))) {
        heard.textContent = message.status === 'answered' ? `Answer: ${message.answer.replace(/\s*\[\d+\]/g, '')}` : 'Could not answer.';
      }
      turn.final = isFinalAsk(message);
    }
    showStarters();
    if (stick) {
      atEnd = true;
      toEnd();
    }
  }

  function showStarters() {
    const open = research.stopped || messages.length > 0 ? [] : startingQuestions(research);
    if (starters.childElementCount !== open.length) starters.replaceChildren(...open.map((text) => button('secondary', text, () => start(text))));
  }

  /** A tap on a button that goes away with the send: the focus moves to the question in the conversation. */
  async function start(question) {
    const sent = await send(question);
    if (!sent) return;
    await sent.added;
    turns.get(sent.id)?.question.focus({ preventScroll: true });
  }

  /** Sends a question. When the server has it, returns its id and the read that follows, else null. */
  async function send(question) {
    const problem = questionProblem(question);
    error.textContent = problem ?? '';
    if (problem || sending) return null;
    sending = true;
    ask.disabled = true;
    const { body, error: failed } = await sendMessage(id, question);
    sending = false;
    ask.disabled = false;
    if (closed) return null;
    if (!body) {
      error.textContent = failed;
      return null;
    }
    atEnd = true;
    return { id: body.id, added: follower.add(body) };
  }

  form.addEventListener('submit', async (event) => {
    event.preventDefault();
    const question = input.value;
    if (await send(question)) {
      if (input.value === question) input.value = '';
      input.focus({ preventScroll: true });
    }
  });
  input.addEventListener('keydown', (event) => {
    if (event.key !== 'Enter' || event.shiftKey || event.isComposing) return;
    event.preventDefault();
    form.requestSubmit();
  });

  async function load() {
    try {
      research = await readResearch(id);
    } catch (failure) {
      if (closed) return;
      if ([401, 403, 404].includes(failure.status)) return fail(failure);
      status.textContent = 'Could not load the conversation. Trying again.';
      timer = setTimeout(load, POLL_MS);
      return;
    }
    if (closed) return;
    if (research.stopped) {
      form.hidden = true;
      note.textContent = 'This research is stopped. It takes no new questions.';
    }
    follower.refresh();
  }

  form.hidden = false;
  load();

  return {
    close() {
      closed = true;
      clearTimeout(timer);
      follower.stop();
      live.close();
      leaving.abort();
      root.replaceChildren();
    },
  };
}

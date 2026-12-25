// Topics page: the list with the "New research" and "Build digest" buttons, and (topics.html?id=<id>) one topic with its digest, items and lists.
// Every value from the API is set with textContent (D21): a digest with markup shows as text.
import { isHttpUrl } from './lib/capture.js';
import { link, renderAuthLink, showAuthProblem, startServiceWorker } from './lib/page.js';
import { getResearch, questionProblem, startResearch, stateWords } from './lib/research.js';
import { mountAir } from './lib/scene.js';
import { getTopic, hasResearch, isBusy, LIST_GROUPS, listTopics, orderTopics, requestDigest } from './lib/topics.js';

const $ = (id) => document.getElementById(id);
const POLL_MS = 2000;
const id = new URLSearchParams(location.search).get('id');

startServiceWorker();
mountAir(document.querySelector('header'));
renderAuthLink($('auth-link'));
if (id) showTopic(id);
else showList();

const el = (tag, className, value) => {
  const node = document.createElement(tag);
  if (className) node.className = className;
  if (value !== undefined) node.textContent = value;
  return node;
};

async function showList() {
  const button = $('build-digest');
  let timer = null;
  const load = async () => {
    const body = await listTopics();
    if (!body) {
      $('topics-status').textContent = 'Could not load the topics.';
      return;
    }
    const supported = hasResearch(body.topics);
    const topics = supported ? orderTopics(body.topics) : body.topics;
    const researches = await Promise.all(topics.map((topic) => (topic.researchId ? getResearch(topic.researchId) : null)));
    const busy = isBusy(body.digestRun);
    button.disabled = busy;
    $('topics-status').textContent = busy ? 'Building the digest...' : body.topics.length === 0 ? 'No topics yet.' : '';
    $('new-research').hidden = !supported;
    $('topics').replaceChildren(...topics.map((topic, i) => topicCard(topic, researches[i], supported)));
    clearTimeout(timer);
    if (busy) timer = setTimeout(load, POLL_MS);
  };
  button.addEventListener('click', async () => {
    button.disabled = true;
    $('topics-status').textContent = 'Building the digest...';
    if (await requestDigest()) load();
    else {
      button.disabled = false;
      $('topics-status').textContent = 'Could not start the digest.';
    }
  });
  $('new-research').addEventListener('click', () => openResearchDialog({ opener: () => $('new-research') }));
  await load();
}

function topicCard(topic, research, supported) {
  const li = el('li', 'item');
  const heading = el('h3');
  heading.id = `topic-${topic.id}`;
  heading.append(link(topic.name, `/topics.html?id=${encodeURIComponent(topic.id)}`));
  const last = topic.lastItemAt ? ` · last ${new Date(topic.lastItemAt).toLocaleDateString()}` : '';
  const suggestion = supported && !topic.researchId && topic.state === 'proposed';
  const kind = topic.researchId ? 'research' : suggestion ? 'suggestion' : topic.state;
  const meta = el('p', 'meta', `${kind} · ${topic.itemCount} ${topic.itemCount === 1 ? 'item' : 'items'}${last}`);
  li.append(heading, meta);
  if (topic.researchId) {
    const lamp = el('span', 'lamp');
    lamp.setAttribute('aria-hidden', 'true');
    meta.prepend(lamp);
    if (research) li.append(el('p', 'question', research.question), el('p', 'research-state', stateWords(research.status)));
  }
  if (topic.digestPreview && !topic.researchId) li.append(el('p', 'summary', topic.digestPreview));
  if (suggestion) {
    const button = el('button', 'research-this', 'Research this');
    button.type = 'button';
    button.dataset.topic = topic.id;
    button.setAttribute('aria-describedby', heading.id);
    const opener = () => document.querySelector(`[data-topic="${CSS.escape(topic.id)}"]`);
    button.addEventListener('click', () => openResearchDialog({ opener, topic }));
    li.append(button);
  }
  return li;
}

// `opener` finds the button again: the list can be drawn anew while the dialog is open.
function openResearchDialog({ opener, topic }) {
  const dialog = el('dialog', 'research-dialog');
  dialog.setAttribute('aria-labelledby', 'research-title');
  const form = el('form');
  form.noValidate = true;
  const title = el('h2', '', 'What do you want to know?');
  title.id = 'research-title';
  const close = el('button', 'close', '×');
  close.type = 'button';
  close.setAttribute('aria-label', 'Close');
  close.addEventListener('click', () => dialog.close());
  const label = el('label', '', 'Your question');
  const input = el('input');
  Object.assign(input, { type: 'text', name: 'question', autocomplete: 'off' });
  input.setAttribute('aria-describedby', 'research-error');
  label.append(input);
  const error = el('p', 'error');
  error.id = 'research-error';
  error.setAttribute('role', 'alert');
  const start = el('button', '', 'Start research');
  start.type = 'submit';
  form.append(title, close);
  if (topic) form.append(el('p', 'meta', `About the topic “${topic.name}”`));
  form.append(label, error, start);
  dialog.append(form);
  dialog.addEventListener('close', () => { dialog.remove(); opener()?.focus(); });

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
    const result = await startResearch({ question: input.value, topicId: topic?.id });
    if (result.research) return location.assign(`/topics.html?id=${encodeURIComponent(result.research.topicId)}`);
    start.disabled = false;
    fail(result.error);
  });

  document.body.append(dialog);
  dialog.showModal();
  input.focus();
}

async function showTopic(topicId) {
  $('topic-list').hidden = true;
  $('topic-page').hidden = false;
  const topic = await getTopic(topicId);
  if (!topic) {
    $('topic-name').textContent = 'Topic not found.';
    return;
  }
  $('topic-name').textContent = topic.name;
  $('topic-meta').textContent = `${topic.kind} · ${topic.state}`;
  $('topic-digest').textContent = topic.digest ?? 'No digest yet. Press Build digest on the topics page.';
  const titles = new Map(topic.items.map((item) => [item.id, item.title]));
  $('topic-items').replaceChildren(...topic.items.map((item) => {
    const li = el('li', 'item');
    li.id = `item-${item.id}`;
    const heading = el('h3');
    heading.append(isHttpUrl(item.url) ? link(item.title, item.url) : item.title);
    li.append(heading);
    return li;
  }));
  const lists = [];
  for (const [type, label] of LIST_GROUPS) {
    const entries = topic.entities?.[type] ?? [];
    if (entries.length === 0) continue;
    const section = el('section');
    section.append(el('h2', '', label));
    const ul = el('ul', 'items');
    ul.setAttribute('aria-label', label);
    ul.append(...entries.map((entry) => {
      const li = el('li', 'item');
      const heading = el('h3');
      heading.append(entry.url && isHttpUrl(entry.url) ? link(entry.name, entry.url) : entry.name);
      li.append(heading);
      if (entry.status) li.append(el('p', 'meta', entry.status));
      const items = el('p', 'meta', 'Items: ');
      entry.itemIds.forEach((itemId, i) => {
        if (i > 0) items.append(', ');
        items.append(link(titles.get(itemId) ?? itemId, `#item-${itemId}`));
      });
      li.append(items);
      return li;
    }));
    section.append(ul);
    lists.push(section);
  }
  $('topic-lists').replaceChildren(...lists);
}

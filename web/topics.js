// Topics page: the list with the "Build digest" button, and (topics.html?id=<id>) one topic with its digest, items and lists.
// Every value from the API is set with textContent (D21): a digest with markup shows as text.
import { isHttpUrl } from './lib/capture.js';
import { link, renderAuthLink, showAuthProblem, startServiceWorker } from './lib/page.js';
import { mountAir } from './lib/scene.js';
import { getTopic, isBusy, LIST_GROUPS, listTopics, requestDigest } from './lib/topics.js';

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
    const busy = isBusy(body.digestRun);
    button.disabled = busy;
    $('topics-status').textContent = busy ? 'Building the digest...' : body.topics.length === 0 ? 'No topics yet.' : '';
    $('topics').replaceChildren(...body.topics.map(topicCard));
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
  await load();
}

function topicCard(topic) {
  const li = el('li', 'item');
  const heading = el('h3');
  heading.append(link(topic.name, `/topics.html?id=${encodeURIComponent(topic.id)}`));
  const last = topic.lastItemAt ? ` · last ${new Date(topic.lastItemAt).toLocaleDateString()}` : '';
  li.append(heading, el('p', 'meta', `${topic.state} · ${topic.itemCount} ${topic.itemCount === 1 ? 'item' : 'items'}${last}`));
  if (topic.digestPreview) li.append(el('p', 'summary', topic.digestPreview));
  return li;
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

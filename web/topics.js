// Topics page: the list with the "New research" and "Build digest" buttons, and (topics.html?id=<id>) one topic with its digest, items and
// lists. A topic with research shows its research (research.js). Running research takes the place of the digest and the items; a stopped one
// shows them below it.
// Every value from the API is set with textContent (D21): a digest with markup shows as text.
import { itemHref } from './lib/ask.js';
import { isHttpUrl } from './lib/capture.js';
import { link, renderAuthLink, showAuthProblem, startServiceWorker } from './lib/page.js';
import { declineWeb, getResearch, hasWeb, startResearch, stateWords } from './lib/research.js';
import { mountAir } from './lib/scene.js';
import { getTopic, hasResearch, isBusy, LIST_GROUPS, listTopics, orderTopics, requestDigest } from './lib/topics.js';
import { showChat } from './research-chat.js';
import { openQuestionDialog, showResearch } from './research.js';

const $ = (id) => document.getElementById(id);
const POLL_MS = 2000;
const id = new URLSearchParams(location.search).get('id');
let webSearch = true; // false for a server that is older than the search for new sources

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
    webSearch = hasWeb(researches);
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
  $('new-research').addEventListener('click', () => openNewResearch({ opener: () => $('new-research') }));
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
  const offered = suggestion || (supported && !topic.researchId && topic.state === 'active');
  const meta = el('p', 'meta', `${kind} · ${topic.itemCount} ${topic.itemCount === 1 ? 'item' : 'items'}${last}`);
  li.append(heading, meta);
  if (topic.researchId) {
    const lamp = el('span', 'lamp');
    lamp.setAttribute('aria-hidden', 'true');
    meta.prepend(lamp);
    if (research) li.append(el('p', 'question', research.question), el('p', 'research-state', stateWords(research.status)));
  }
  if (topic.digestPreview && !topic.researchId) li.append(el('p', 'summary', topic.digestPreview));
  if (offered) {
    const button = el('button', 'research-this', 'Research this');
    button.type = 'button';
    button.dataset.topic = topic.id;
    button.setAttribute('aria-describedby', heading.id);
    const opener = () => document.querySelector(`[data-topic="${CSS.escape(topic.id)}"]`);
    button.addEventListener('click', () => openNewResearch({ opener, topic }));
    li.append(button);
  }
  return li;
}

function openNewResearch({ opener, topic }) {
  openQuestionDialog({
    opener,
    note: topic && `About the topic “${topic.name}”`,
    submit: 'Start research',
    web: webSearch,
    send: (question, web) => startResearch({ question, topicId: topic?.id, web }),
    done: (research) => {
      if (research.web === false) declineWeb(research.id, true);
      location.assign(`/topics.html?id=${encodeURIComponent(research.topicId)}`);
    },
  });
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
  $('topic-learned').firstElementChild.href = `/learned.html?topicId=${encodeURIComponent(topic.id)}`;
  $('topic-learned').hidden = false;
  const titles = new Map(topic.items.map((item) => [item.id, item.title]));
  $('topic-digest').textContent = topic.digest ?? 'No digest yet. Press Build digest on the topics page.';
  $('topic-items').replaceChildren(...topic.items.map((item) => {
    const li = el('li', 'item');
    li.id = `item-${item.id}`;
    const heading = el('h3');
    heading.append(isHttpUrl(item.url) ? link(item.title, item.url) : item.title);
    li.append(heading);
    return li;
  }));
  const researchId = topic.researchId ?? topic.stoppedResearchId;
  if (researchId) {
    for (const part of document.querySelectorAll('.topic-only')) part.hidden = true;
    showLists(topic, titles, (itemId) => itemHref(itemId));
    showResearchViews(topic, researchId);
    return;
  }
  $('topic-meta').textContent = `${topic.kind} · ${topic.state}`;
  showLists(topic, titles, (itemId) => `#item-${itemId}`);
}

/**
 * The research page of a topic and its chat (&view=chat), in one document: the research page stays as it is while the
 * chat shows, so Back returns to the same place on it.
 */
function showResearchViews(topic, researchId) {
  const page = `/topics.html?id=${encodeURIComponent(topic.id)}`;
  const dock = $('ask-topic');
  dock.href = `${page}&view=chat`;
  let research = null;
  let chat = null;
  let kept = false;
  let shown = false;
  let stopped = !topic.researchId;
  const showReading = () => {
    $('topic-reading').hidden = !stopped || !$('research-chat').hidden;
  };

  // The place that the reader left for the chat is in the history entry of the research page.
  const returnToPlace = () => {
    const place = history.state?.place;
    if (place === undefined) return;
    scrollTo(0, place);
    history.replaceState(null, '');
    history.scrollRestoration = 'auto';
  };

  function route() {
    const talk = new URLSearchParams(location.search).get('view') === 'chat';
    for (const part of [$('all-topics'), $('topic-learned'), $('research'), $('topic-lists'), dock]) part.hidden = talk;
    $('research-chat').hidden = !talk;
    showReading();
    if (talk) {
      chat ??= showChat($('research-chat'), {
        id: researchId,
        name: topic.name,
        sources: topic.items.length,
        back: page,
        onBack: () => {
          if (history.state?.fromResearch) return history.back();
          history.replaceState(null, '', page);
          route();
        },
        onKept: () => {
          if (chat) kept = true;
          else research?.reread();
        },
      });
      return;
    }
    chat?.close();
    chat = null;
    if (!research) {
      research = showResearch($('research'), researchId, {
        onShown: () => { shown = true; returnToPlace(); },
        onState: (next) => {
          stopped = next.stopped;
          showReading();
        },
      });
      return;
    }
    $('research').hidden = false;
    if (shown) returnToPlace();
    if (kept) research.reread();
    kept = false;
  }

  dock.addEventListener('click', (event) => {
    if (event.button !== 0 || event.ctrlKey || event.metaKey || event.shiftKey || event.altKey) return;
    event.preventDefault();
    history.scrollRestoration = 'manual';
    history.replaceState({ place: scrollY }, '');
    history.pushState({ fromResearch: true }, '', dock.href);
    scrollTo(0, 0);
    route();
  });
  window.addEventListener('popstate', route);
  route();
}

/** The lists of a topic. `href` gives the place of an item that an entry names. */
function showLists(topic, titles, href) {
  const lists = [];
  for (const [type, label] of LIST_GROUPS) {
    const entries = topic.entities?.[type] ?? [];
    if (entries.length === 0) continue;
    const section = el('section');
    const title = el('h2', '', label);
    section.append(title);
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
        items.append(link(titles.get(itemId) ?? itemId, href(itemId)));
      });
      li.append(items);
      return li;
    }));
    section.append(ul);
    lists.push(section);
  }
  $('topic-lists').replaceChildren(...lists);
}

// Topics page: the list with the "New research" and "Build digest" buttons, and (topics.html?id=<id>) one topic with its digest, items and
// lists. A topic with research shows its research (research.js). Running research takes the place of the digest and the items; a stopped one
// shows them below it.
// Every value from the API is set with textContent (D21): a digest with markup shows as text.
import { itemHref } from './lib/ask.js';
import { isHttpUrl } from './lib/capture.js';
import { link, renderAuthLink, showAuthProblem, startServiceWorker } from './lib/page.js';
import { declineWeb, getResearch, hasWeb, startResearch, stateWords } from './lib/research.js';
import { mountAir } from './lib/scene.js';
import { getTopicEntities, getTopicPart, hasResearch, isBusy, LIST_GROUPS, listTopics, orderTopics, requestDigest } from './lib/topics.js';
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
  const topic = await getTopicPart(topicId);
  if (!topic) {
    $('topic-name').textContent = 'Topic not found.';
    return;
  }
  $('topic-name').textContent = topic.name;
  $('topic-learned').firstElementChild.href = `/learned.html?topicId=${encodeURIComponent(topic.id)}`;
  $('topic-learned').hidden = false;
  $('topic-digest').textContent = topic.digest ?? 'No digest yet. Press Build digest on the topics page.';
  const researchId = topic.researchId ?? topic.stoppedResearchId;
  const parts = topicParts(topic, researchId ? (itemId) => itemHref(itemId) : (itemId) => `#item-${itemId}`);
  const saved = history.state?.saved;
  await parts.load(saved);
  const restore = () => {
    if (saved?.y === undefined || history.state?.saved === undefined) return;
    scrollTo(0, saved.y);
    const { saved: _, ...state } = history.state;
    history.replaceState(state, '');
    history.scrollRestoration = 'auto';
  };
  if (researchId) {
    for (const part of document.querySelectorAll('.topic-only')) part.hidden = true;
    showResearchViews(topic, researchId, parts.large, restore);
    return;
  }
  $('topic-meta').textContent = `${topic.kind} · ${topic.state}`;
  restore();
}

/** True when this click on a link replaces the page: not one that opens a new tab or window. */
const leavesPage = (event, a) => event.button === 0 && !event.ctrlKey && !event.metaKey && !event.shiftKey && !event.altKey && ['', '_self'].includes(a.target);

const ENTITY_WORDS = { book: 'books', skill: 'skills', project: 'repos and projects' };

/**
 * The items and lists of a topic, which come in parts (contract v44). `href` gives the place of an item that an entry names.
 * A topic that fits in one part shows its items in the order they joined it; a larger one shows the newest first.
 * A link that leaves the page keeps what was loaded and the place in the history entry, for the way back.
 */
function topicParts(topic, href) {
  const large = Boolean(topic.continuationToken);
  // A server of an earlier release gives no itemCount: it gave all items, in the order to show.
  const first = large || topic.itemCount === undefined ? topic.items : [...topic.items].reverse();
  const titles = new Map();
  let token = topic.continuationToken ?? null;
  let parts = 1;
  const lists = LIST_GROUPS.map(([type, label]) => {
    const entries = [...(topic.entities?.[type] ?? [])];
    const status = el('p', 'status');
    status.setAttribute('role', 'status');
    return { type, label, entries, total: topic.entityCounts?.[type] ?? entries.length, token: null, done: false, loading: false, status };
  }).filter((list) => list.entries.length > 0);

  const addItems = (items) => {
    const added = items.filter((item) => !titles.has(item.id)).map((item) => {
      titles.set(item.id, item.title);
      const li = el('li', 'item');
      li.id = `item-${item.id}`;
      const heading = el('h3');
      heading.append(isHttpUrl(item.url) ? link(item.title, item.url) : item.title);
      li.append(heading);
      return li;
    });
    $('topic-items').append(...added);
    $('topic-more').hidden = !token;
    return added;
  };

  const moreItems = async () => {
    const body = await getTopicPart(topic.id, { token });
    if (!body) return null;
    token = body.continuationToken ?? null;
    parts++;
    return addItems(body.items);
  };

  /** Loads the rest of the list, part by part. What came before a failed part stays. */
  const allEntries = async (list) => {
    const seen = new Set(list.entries.map((entry) => entry.id));
    while (!list.done) {
      const body = await getTopicEntities(topic.id, list.type, list.token);
      if (!body) return false;
      for (const entry of body.entities) {
        if (!seen.has(entry.id)) list.entries.push(entry);
        seen.add(entry.id);
      }
      list.total = body.entityCount;
      list.token = body.continuationToken;
      list.done = !list.token;
    }
    return true;
  };

  const entryRow = (entry) => {
    const li = el('li', 'item');
    const heading = el('h3');
    heading.append(entry.url && isHttpUrl(entry.url) ? link(entry.name, entry.url) : entry.name);
    li.append(heading);
    if (entry.status) li.append(el('p', 'meta', entry.status));
    // Only an item that the page has loaded has a title; the others are a number until "Show more" brings them.
    const known = entry.itemIds.filter((itemId) => titles.has(itemId));
    const rest = (entry.itemCount ?? entry.itemIds.length) - known.length;
    const items = el('p', 'meta', known.length > 0 ? 'Items: ' : `${rest} ${rest === 1 ? 'item' : 'items'}`);
    known.forEach((itemId, i) => {
      if (i > 0) items.append(', ');
      items.append(link(titles.get(itemId), href(itemId)));
    });
    if (known.length > 0 && rest > 0) items.append(` and ${rest} more`);
    li.append(items);
    return li;
  };

  const drawLists = () => {
    $('topic-lists').replaceChildren(...lists.map((list) => {
      const section = el('section');
      section.dataset.type = list.type;
      const ul = el('ul', 'items');
      ul.setAttribute('aria-label', list.label);
      ul.append(...list.entries.map(entryRow));
      section.append(el('h2', '', list.label), ul);
      if (!list.done && list.total > list.entries.length) {
        const button = el('button', 'secondary list-more', `All ${list.total} ${ENTITY_WORDS[list.type]}`);
        button.type = 'button';
        button.disabled = list.loading;
        button.addEventListener('click', async () => {
          list.loading = true;
          button.disabled = true;
          list.status.textContent = '';
          const shown = list.entries.length;
          const ok = await allEntries(list);
          list.loading = false;
          drawLists();
          list.status.textContent = ok ? '' : 'Could not load more. Try again.';
          if (!ok) return;
          const next = $('topic-lists').querySelector(`[data-type="${list.type}"]`).querySelectorAll('li')[shown];
          next?.querySelector('a')?.focus({ preventScroll: true });
        });
        section.append(button);
      }
      section.append(list.status);
      return section;
    }));
  };

  $('topic-more').addEventListener('click', async () => {
    $('topic-more').disabled = true;
    const added = await moreItems();
    $('topic-more').disabled = false;
    $('topic-status').textContent = added ? '' : 'Could not load more. Try again.';
    if (!added) return;
    drawLists();
    added[0]?.querySelector('a')?.focus({ preventScroll: true });
  });

  $('topic-page').addEventListener('click', (event) => {
    const target = event.target.closest('a');
    if (!target || target.id === 'ask-topic' || target.getAttribute('href').startsWith('#') || !leavesPage(event, target)) return;
    history.scrollRestoration = 'manual';
    const all = lists.filter((list) => list.done).map((list) => list.type);
    history.replaceState({ ...history.state, saved: { parts, all, y: scrollY } }, '');
  }, { capture: true });

  // A page that comes back from the back/forward cache is as the reader left it: nothing to restore.
  window.addEventListener('pageshow', (event) => {
    if (!event.persisted || history.state?.saved === undefined) return;
    const { saved: _, ...state } = history.state;
    history.replaceState(state, '');
    history.scrollRestoration = 'auto';
  });

  return {
    large,
    /** Shows the first part, and loads again what the reader had loaded before. */
    async load(saved) {
      addItems(first);
      while (token && parts < (saved?.parts ?? 1)) {
        if (!await moreItems()) break;
      }
      for (const list of lists) {
        if (saved?.all?.includes(list.type)) await allEntries(list);
      }
      drawLists();
    },
  };
}

/**
 * The research page of a topic and its chat (&view=chat), in one document: the research page stays as it is while the
 * chat shows, so Back returns to the same place on it.
 */
function showResearchViews(topic, researchId, large, restore) {
  const page = `/topics.html?id=${encodeURIComponent(topic.id)}`;
  const dock = $('ask-topic');
  dock.href = `${page}&view=chat`;
  let research = null;
  let chat = null;
  let kept = false;
  let shown = false;
  let stopped = !topic.researchId;
  // Running research has its own page; only a large topic also lists its items there, so that each one can be reached.
  const showReading = () => {
    $('topic-reading').hidden = !(stopped || large) || !$('research-chat').hidden;
    $('topic-digest-part').hidden = !stopped;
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
        sources: topic.itemCount ?? topic.items.length,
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
        onShown: () => { shown = true; returnToPlace(); restore(); },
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

// Topics page: the list with the "New research" and "Build digest" buttons, and (topics.html?id=<id>) one topic with its digest, items and
// lists. A topic with research shows its research (research.js). Running research takes the place of the digest and the items; a stopped one
// shows them below it.
// Every value from the API is set with textContent (D21): a digest with markup shows as text.
import { itemHref } from './lib/ask.js';
import { isHttpUrl } from './lib/capture.js';
import { cardLink, findRow, foldRows, remember, unfolding } from './lib/overview-row.js';
import { link, renderAuthLink, showAuthProblem, startServiceWorker } from './lib/page.js';
import { declineWeb, getResearch, hasWeb, startResearch, stateWords } from './lib/research.js';
import { mountAir } from './lib/scene.js';
import { byLinks, getEntityItems, getTopicEntities, getTopicPart, hasResearch, isBusy, linkCount, LIST_GROUPS, listTopics, orderTopics, requestDigest, siteLine } from './lib/topics.js';
import { showChat } from './research-chat.js';
import { openQuestionDialog, showResearch } from './research.js';

const $ = (id) => document.getElementById(id);
const POLL_MS = 2000;
const FIRST_ITEMS = 10;
const FIRST_CHIPS = 12;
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
  const saved = history.state?.saved;
  const unfolded = new Set(saved?.open);
  const parts = topicParts(topic, unfolded);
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
    showResearchViews(topic, researchId, parts.large, unfolded, restore);
    return;
  }
  $('topic-meta').textContent = `${topic.kind} · ${topic.state}`;
  restore();
}

/** True when this click on a link replaces the page: not one that opens a new tab or window. */
const leavesPage = (event, a) => event.button === 0 && !event.ctrlKey && !event.metaKey && !event.shiftKey && !event.altKey && ['', '_self'].includes(a.target);

const ENTITY_WORDS = { book: 'books', skill: 'skills', project: 'repos and projects' };

/**
 * The items and lists of a topic, which come in parts (contract v44). `unfolded` holds what the reader opened.
 * A topic that fits in one part shows its items in the order they joined it; a larger one shows the newest first.
 * A link that leaves the page keeps what was loaded, what is open and the place in the history entry, for the way back.
 */
function topicParts(topic, unfolded) {
  const large = Boolean(topic.continuationToken);
  // A server of an earlier release gives no itemCount: it gave all items, in the order to show.
  const first = large || topic.itemCount === undefined ? topic.items : [...topic.items].reverse();
  const known = new Map();
  let token = topic.continuationToken ?? null;
  let parts = 1;
  const lists = LIST_GROUPS.map(([type, label]) => {
    const entries = [...(topic.entities?.[type] ?? [])];
    const total = topic.entityCounts?.[type] ?? entries.length;
    return { type, label, entries, total, token: null, done: entries.length >= total, loading: false, chips: new Map() };
  }).filter((list) => list.entries.length > 0);

  const showMore = () => { $('topic-more').hidden = !token || (!unfolded.has('items') && known.size > FIRST_ITEMS); };
  const allItems = (count) => (token ? `Show ${count} of ${topic.itemCount}` : `Show all ${count}`);
  const foldItems = foldRows($('topic-all'), $('topic-items'), FIRST_ITEMS, unfolded, 'items', showMore, allItems);

  const addItems = (items) => {
    const added = items.filter((item) => !known.has(item.id)).map((item) => {
      known.set(item.id, item);
      const li = el('li', 'item row');
      li.id = `item-${item.id}`;
      const card = el('div', 'row-card');
      card.append(cardLink(itemHref(item.id), null, item.title || item.url || '(no title)', el('span', 'row-line', siteLine(item))));
      li.append(card);
      return li;
    });
    $('topic-items').append(...added);
    foldItems();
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

  /** What was asked for the links of each entry, kept for the life of the page. */
  const asked = new Map();
  const askedFor = (key) => {
    if (!asked.has(key)) asked.set(key, { items: new Map(), token: null, pages: 0, loading: false, failed: false, unserved: false });
    return asked.get(key);
  };

  /** True when the page does not have each link of the entry. */
  const lacksLinks = (entry) => entry.itemIds.some((itemId) => !known.has(itemId)) || linkCount(entry) > entry.itemIds.length;

  const linkRow = (item) => {
    const li = findRow(itemHref(item.id), null, item.title || item.url || '(no title)', el('span', 'row-line', siteLine(item)));
    li.dataset.item = item.id;
    return li;
  };

  /** What a chip unfolds: the status and own page of the entry, and the links that name it. */
  const fillPanel = (chip) => {
    const { entry, key, panel, rows, status, more } = chip;
    const own = entry.url && isHttpUrl(entry.url);
    const about = el('p', 'quiet-text about', entry.status ?? '');
    if (own) about.append(entry.status ? ' · ' : '', link('Its own page', entry.url));
    panel.querySelector('.about')?.remove();
    if (entry.status || own) panel.prepend(about);

    const state = askedFor(key);
    // The asked links come newest first; a loaded one that they do not hold yet is older.
    const links = new Map(state.items);
    for (const itemId of entry.itemIds) {
      if (known.has(itemId) && !links.has(itemId)) links.set(itemId, known.get(itemId));
    }
    // A row that stays where it is keeps the focus.
    const drawn = new Map([...rows.children].map((li) => [li.dataset.item, li]));
    [...links.values()].forEach((item, i) => {
      const li = drawn.get(item.id) ?? linkRow(item);
      if (rows.children[i] !== li) rows.insertBefore(li, rows.children[i] ?? null);
    });

    const lacks = state.pages > 0 ? Boolean(state.token) : lacksLinks(entry);
    let words = '';
    if (state.loading) words = 'Loading...';
    else if (lacks && state.failed) words = 'The links cannot be loaded now';
    else if (lacks && state.unserved) words = 'Show more items above to see the rest';
    status.textContent = words;
    const again = state.failed && lacks;
    more.hidden = !(again || (state.pages > 0 && lacks));
    more.textContent = again ? 'Try again' : 'Show more';
    if (state.loading) more.setAttribute('aria-disabled', 'true');
    else more.removeAttribute('aria-disabled');
  };

  /** Asks for the next part of the links of an entry. */
  const askLinks = async (chip) => {
    const state = askedFor(chip.key);
    if (state.loading) return false;
    state.loading = true;
    fillPanel(chip);
    const body = await getEntityItems(topic.id, chip.entry.id, state.token);
    state.loading = false;
    state.failed = !body;
    state.unserved = Boolean(body?.unserved);
    const ok = Boolean(body?.items);
    if (ok) {
      for (const item of body.items) state.items.set(item.id, item);
      state.token = body.continuationToken ?? null;
      state.pages++;
    }
    fillPanel(chip);
    return ok;
  };

  /** Asks when the chip is open and nothing was asked yet; a failure waits for "Try again". */
  const askWhenOpen = (chip) => {
    const state = askedFor(chip.key);
    if (!unfolded.has(chip.key) || state.pages > 0 || state.failed || state.unserved || !lacksLinks(chip.entry)) return null;
    return askLinks(chip);
  };

  const newChip = (list, entry) => {
    const key = `chip:${list.type}:${entry.id ?? entry.name}`;
    const li = el('li');
    const button = el('button', 'chip');
    const count = el('b');
    button.append(el('span', '', entry.name), ' ', count);
    const panel = el('div', 'chip-panel');
    panel.id = `chip-${list.type}-${list.chips.size}`;
    const rows = el('ul', 'finds');
    const status = el('p', 'quiet-text rest');
    status.setAttribute('role', 'status');
    const more = el('button', 'secondary links-more');
    more.type = 'button';
    panel.append(rows, status, more);
    li.append(button, panel);
    const chip = { li, chip: button, count, panel, rows, status, more, key, entry };
    more.addEventListener('click', async () => {
      const before = new Set([...rows.children].map((row) => row.dataset.item));
      if (more.getAttribute('aria-disabled') === 'true' || !await askLinks(chip)) return;
      // The button goes away with the last part: the focus goes to the first link that came.
      if (more.hidden && document.activeElement === document.body) [...rows.children].find((row) => !before.has(row.dataset.item))?.querySelector('a').focus({ preventScroll: true });
    });
    unfolding(button, panel, unfolded.has(key), (open) => {
      remember(unfolded, key, open);
      panel.hidden = !open;
    });
    button.addEventListener('click', () => askWhenOpen(chip));
    return chip;
  };

  const drawList = (list) => {
    const key = `list:${list.type}`;
    const open = unfolded.has(key);
    byLinks(list.entries).forEach((entry, i) => {
      let chip = list.chips.get(entry.id ?? entry.name);
      if (!chip) {
        chip = newChip(list, entry);
        list.chips.set(entry.id ?? entry.name, chip);
      }
      const links = linkCount(entry);
      chip.count.textContent = links.toLocaleString();
      chip.chip.setAttribute('aria-label', `${entry.name}, ${links.toLocaleString()} ${links === 1 ? 'link' : 'links'}`);
      chip.entry = entry;
      fillPanel(chip);
      chip.li.hidden = !open && i >= FIRST_CHIPS;
      // A node that moves loses the focus, so only one that is out of place moves.
      if (list.ul.children[i] !== chip.li) list.ul.insertBefore(chip.li, list.ul.children[i] ?? null);
    });
    const total = Math.max(list.total, list.entries.length);
    list.button.hidden = total <= FIRST_CHIPS && list.entries.length >= total;
    list.button.textContent = open ? 'Show fewer' : `All ${total}`;
    list.button.setAttribute('aria-expanded', String(open));
  };

  /** Shows all chips of a list, after it loaded those that the topic did not give. */
  const openList = async (list) => {
    list.loading = true;
    list.button.setAttribute('aria-disabled', 'true');
    list.status.textContent = '';
    const ok = await allEntries(list);
    list.loading = false;
    list.button.removeAttribute('aria-disabled');
    if (ok) unfolded.add(`list:${list.type}`);
    else list.status.textContent = 'Could not load more. Try again.';
    drawList(list);
  };

  const buildList = (list) => {
    const section = el('section');
    section.dataset.type = list.type;
    const box = el('div', 'row-card');
    list.ul = el('ul', 'entry-chips');
    list.ul.id = `entries-${list.type}`;
    list.ul.setAttribute('aria-label', list.label);
    list.button = el('button', 'secondary list-more');
    list.button.type = 'button';
    list.button.setAttribute('aria-controls', list.ul.id);
    list.button.addEventListener('click', () => {
      if (list.loading) return;
      const key = `list:${list.type}`;
      if (!unfolded.has(key)) return openList(list);
      unfolded.delete(key);
      drawList(list);
      list.button.scrollIntoView({ block: 'nearest' });
    });
    list.status = el('p', 'status');
    list.status.setAttribute('role', 'status');
    box.append(list.ul, list.button, list.status);
    section.append(el('h2', '', list.label), box);
    drawList(list);
    return section;
  };

  $('topic-more').addEventListener('click', async () => {
    $('topic-more').disabled = true;
    const added = await moreItems();
    $('topic-more').disabled = false;
    $('topic-status').textContent = added ? '' : 'Could not load more. Try again.';
    if (!added) return;
    lists.forEach(drawList);
    added[0]?.querySelector('a')?.focus({ preventScroll: true });
  });

  $('topic-page').addEventListener('click', (event) => {
    const target = event.target.closest('a');
    if (!target || target.id === 'ask-topic' || target.getAttribute('href').startsWith('#') || !leavesPage(event, target)) return;
    history.scrollRestoration = 'manual';
    const links = Object.fromEntries([...asked].filter(([key, state]) => unfolded.has(key) && state.pages > 0).map(([key, state]) => [key, state.pages]));
    history.replaceState({ ...history.state, saved: { parts, links, open: [...unfolded], y: scrollY } }, '');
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
        if (unfolded.has(`list:${list.type}`) && !await allEntries(list)) unfolded.delete(`list:${list.type}`);
      }
      $('topic-lists').replaceChildren(...lists.map(buildList));
      await Promise.all(lists.flatMap((list) => [...list.chips.values()]).map(async (chip) => {
        const pages = saved?.links?.[chip.key] ?? 0;
        if (pages === 0) return void askWhenOpen(chip);
        while (askedFor(chip.key).pages < pages && (askedFor(chip.key).pages === 0 || askedFor(chip.key).token)) {
          if (!await askLinks(chip)) break;
        }
      }));
    },
  };
}

/**
 * The research page of a topic and its chat (&view=chat), in one document: the research page stays as it is while the
 * chat shows, so Back returns to the same place on it.
 */
function showResearchViews(topic, researchId, large, unfolded, restore) {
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
        unfolded,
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

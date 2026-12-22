// Ask page: the search box is a GET form, so the query is in the page URL and Back returns to the results.
import { recall, renderEvidence } from './lib/ask.js';
import { renderAuthLink, showAuthProblem, startServiceWorker } from './lib/page.js';

const $ = (id) => document.getElementById(id);
const q = new URLSearchParams(location.search).get('q') ?? '';

startServiceWorker();
renderAuthLink($('auth-link'));
$('ask-form').elements.q.value = q;
if (q.trim()) search();
else if (q) $('ask-status').textContent = 'Type a word to search for.';

async function search() {
  $('ask-status').textContent = 'Searching...';
  const { result, error } = await recall(q);
  $('ask-status').textContent = error?.message ?? '';
  if (result) renderEvidence($('evidence'), result);
  if (error?.status === 401 || error?.status === 403) await showAuthProblem($('banner'));
}

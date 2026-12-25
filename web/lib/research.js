// Research (docs/capture-contract.md v18): POST /api/research and GET /api/research/{id}, and the words of each state.
export const MAX_QUESTION = 500;

const STATE_WORDS = {
  pending: 'Working on it',
  running: 'Working on it',
  'waiting-quota': 'Waiting for your Claude limit',
  failed: 'Stopped with an error',
  ready: 'Answer ready',
};

/** The words for the status of a research. An unknown value shows as it is. */
export const stateWords = (status) => STATE_WORDS[status] ?? status;

/** The text that says why the server would refuse this question, else null. The rules are those of the server. */
export function questionProblem(value) {
  const question = value.replaceAll('\0', '').trim();
  if (!question) return 'Write your question first.';
  return question.length > MAX_QUESTION ? `Keep the question to ${MAX_QUESTION} characters.` : null;
}

const REASONS = {
  'invalid-question': `Write a question of 1 to ${MAX_QUESTION} characters.`,
  'research-exists': 'This topic already has research.',
  'too-many-research': 'You have 10 research topics that are running. Stop one first.',
};
const FAILED = 'Could not start the research. Try again.';

async function reason(res, topicId) {
  if (res.status === 401 || res.status === 403) return 'You are not signed in. Sign in and try again.';
  if (res.status === 404) return topicId ? 'That topic is not there any more.' : 'This server cannot do research yet.';
  const body = await res.json().catch(() => null);
  return REASONS[body?.error] ?? FAILED;
}

/** POST /api/research. Returns { research }, or { error } with a text for the user. */
export async function startResearch({ question, topicId }, fetchFn = fetch) {
  try {
    const res = await fetchFn('/api/research', {
      method: 'POST', credentials: 'same-origin', redirect: 'manual',
      headers: { 'content-type': 'application/json' },
      body: JSON.stringify(topicId ? { question, topicId } : { question }),
    });
    return res.status === 202 ? { research: await res.json() } : { error: await reason(res, topicId) };
  } catch {
    return { error: FAILED };
  }
}

/** The research, or null on any error. */
export async function getResearch(id, fetchFn = fetch) {
  try {
    const res = await fetchFn(`/api/research/${encodeURIComponent(id)}`, { credentials: 'same-origin', redirect: 'manual' });
    return res.ok ? await res.json() : null;
  } catch {
    return null;
  }
}

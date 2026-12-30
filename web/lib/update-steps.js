// The steps of an update (capture contract v40): what the pop-up of Settings lists, and its texts. All text is set
// with textContent (D21): steps and news come from the server.

export const STEP_NAMES = {
  download: 'Downloading',
  verify: 'Checking that it is genuine',
  quiet: 'Waiting for running work to finish',
  backup: 'Making a backup',
  install: 'Installing',
  database: 'Updating your data',
  restart: 'Restarting',
  check: 'Checking that all is well',
  back: 'Going back to the old release',
};
export const UNKNOWN_STEP = 'Working on it';
/** The most that the update waits for running work, in seconds: QUIET_WAIT of deploy/proxmox/install/squirrel.sh. */
export const QUIET_WAIT_S = 500;
export const STILL_MS = 10 * 60_000;
export const LOG_COMMAND = 'tail -n 20 /var/log/squirrel/update.log';

export const stepName = (step) => (Object.hasOwn(STEP_NAMES, step) ? STEP_NAMES[step] : UNKNOWN_STEP);

/** The view while the server does not answer: after the database only the restart takes it away. */
export const whileAway = (view) => (view.step === 'database' ? { ...view, step: 'restart', stepAt: null } : view);

const seconds = (from, to) => Math.max(0, Math.round((Date.parse(to) - Date.parse(from)) / 1000));

/** One row for each step: { step, label, status: 'done' | 'now' | 'todo' | 'failed', seconds? }. */
export function stepRows({ step, state, steps }) {
  const started = steps ?? [];
  const ran = (name) => started.some((entry) => entry.step === name);
  // An update from a file has no download, and only a failed health check goes back.
  const names = Object.keys(STEP_NAMES)
    .filter((name) => name !== 'back' || step === 'back' || ran(name))
    .filter((name) => name !== 'download' || !started.length || ran(name) || step === name);
  if (step && !names.includes(step)) names.push(step);
  // On the way back the health check has already failed, also while the update still runs.
  const failed = step === 'back' ? 'check' : state === 'failed' ? step : null;
  const at = names.indexOf(step);
  return names.map((name, index) => {
    const i = started.findIndex((entry) => entry.step === name);
    const next = started[i + 1];
    let status = 'todo';
    if (name === failed) status = 'failed';
    else if (state === 'done' || (name !== step && (started.length ? ran(name) : index < at)) || (state === 'failed' && name === step)) status = 'done';
    else if (name === step) status = 'now';
    return { step: name, label: stepName(name), status, ...(status === 'done' && i >= 0 && next ? { seconds: seconds(started[i].at, next.at) } : {}) };
  });
}

/** The text of a row. The download says how far it is, the wait what it waits for and how long at most. */
export function rowText({ step, label, status }, { progress, size }) {
  if (status !== 'now') return label;
  if (step === 'download' && size > 0) {
    const mb = (bytes) => Math.round(bytes / 1e6);
    return `${label}, ${mb((progress ?? 0) * size)} of ${mb(size)} MB`;
  }
  return step === 'quiet' ? `${label}, at most ${Math.ceil(QUIET_WAIT_S / 60)} minutes` : label;
}

/** The line of the row Version while the pop-up is closed. */
export function progressLine({ step }) {
  const name = stepName(step);
  return `Updating: ${name[0].toLowerCase()}${name.slice(1)}`;
}

/**
 * Why it failed and what runs now. `back`: the health check failed and the old release runs again. `check` after `back`:
 * the old release is not healthy either.
 */
export function failureSentences({ step, steps, current, from, message }) {
  const reason = message ? `${message.replace(/[.\s]+$/, '')}.` : '';
  let runs = `Squirrel still runs ${current}.`;
  if (step === 'back' && current === from) runs = `Squirrel is back on ${current}. Nothing is lost.`;
  else if (step === 'check' && steps?.some((entry) => entry.step === 'back')) runs = `Squirrel went back to ${current}, but it is not healthy either.`;
  return [reason, runs].filter(Boolean).join(' ');
}

const el = (tag, className, value) => {
  const node = document.createElement(tag);
  if (className) node.className = className;
  if (value !== undefined) node.textContent = value;
  return node;
};

const SPOKEN = { done: 'done', now: 'running', todo: 'to come', failed: 'failed' };

/** The list of steps. `show(view)` draws it; `still(true)` says that nothing has changed for a long time. */
export function createStepList() {
  const node = el('div', 'update-board');
  const list = el('ol', 'update-steps');
  const note = el('p', 'meta update-still', `Nothing has changed for 10 minutes. On the server, run: ${LOG_COMMAND}`);
  note.hidden = true;
  node.append(list, note);
  const bar = el('progress');
  bar.max = 1;
  bar.setAttribute('aria-hidden', 'true');
  const rows = new Map();

  function show(view) {
    const wanted = stepRows(view).map((row) => {
      let item = rows.get(row.step);
      if (!item) {
        item = el('li');
        const mark = el('span', 'update-mark');
        mark.setAttribute('aria-hidden', 'true');
        item.append(mark, el('span', 'update-name'), el('span', 'update-time'), el('span', 'visually-hidden'));
        rows.set(row.step, item);
      }
      const [, name, time, spoken] = item.children;
      item.dataset.step = row.step;
      item.dataset.status = row.status;
      name.textContent = rowText(row, view);
      time.textContent = row.seconds === undefined ? '' : `${row.seconds} s`;
      spoken.textContent = `, ${SPOKEN[row.status]}`;
      if (row.step === 'download' && row.status === 'now' && view.progress !== null && view.progress !== undefined) {
        bar.value = view.progress;
        item.append(bar);
      } else if (item.contains(bar)) bar.remove();
      return item;
    });
    // Only a changed list is moved: a moved row would start its animation again.
    if (wanted.length !== list.children.length || wanted.some((item, i) => list.children[i] !== item)) list.replaceChildren(...wanted);
  }

  return { node, show, still: (on) => { note.hidden = !on; } };
}

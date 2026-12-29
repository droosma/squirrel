// What the e2e tests ask of the restart pop-up (lib/restart-dialog.js).
const POPUP = `document.querySelector('dialog.restart-dialog')`;

export const popup = (p) => ({
  /** The pop-up is open with this title and, when given, this part of its text. */
  says: (title, part = '', options = {}) => p.waitFor(
    `${POPUP}?.open && ${POPUP}.querySelector('h2').textContent === ${JSON.stringify(title)} && ${POPUP}.querySelector('#restart-text').textContent.includes(${JSON.stringify(part)})`,
    { what: `pop-up ${title} ${part}`, ...options },
  ),
  gone: (options = {}) => p.waitFor(`${POPUP} === null`, { what: 'pop-up closed', ...options }),
  press: (label) => p.evaluate(`[...${POPUP}.querySelectorAll('button')].find((b) => b.textContent === ${JSON.stringify(label)}).click()`),
});

export const WAITING = 'Waiting for Squirrel to be back';

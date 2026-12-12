// The squirrel mascot. Decoration only: the text next to it carries the meaning.
// The CSP blocks inline presentation rules, so the art uses attributes and classes only.
const NS = 'http://www.w3.org/2000/svg';

export const VOICE = {
  holding: 'Got it. Waiting its turn.',
  burying: 'Burying it for later…',
  stashed: 'Stashed. Dig it up any time.',
  stuck: 'Couldn’t crack this one.',
};

const STUCK = new Set(['failed', 'needs-extractor', 'blocked-auth', 'blocked-quota']);

export function squirrelFor(status) {
  if (status === 'captured') return 'holding';
  if (status === 'processing') return 'burying';
  return STUCK.has(status) ? 'stuck' : null;
}

const BROWN = '#8f4f22';
const FUR = '#b8692f';
const CREAM = '#f2c879';
const DARK = '#2b1d10';
const NUT = '#3e2412';
const SOIL = '#8a5a33';

const el = (tag, attrs, ...kids) => ({ tag, attrs, kids });
const g = (cls, ...kids) => el('g', cls ? { class: cls } : {}, ...kids);
const limb = (d, stroke = FUR) => el('path', { d, fill: 'none', stroke, 'stroke-width': 5, 'stroke-linecap': 'round' });
const nut = (cx, cy, rx, ry, cap, stem) => [
  el('ellipse', { cx, cy, rx, ry, fill: CREAM }),
  el('path', { d: cap, fill: NUT }),
  ...(stem ? [el('rect', { x: 103, y: 54, width: 2, height: 4, fill: NUT })] : []),
];

const tail = el('path', { d: 'M42 76C14 80 6 50 18 30C28 14 50 18 46 38', fill: 'none', stroke: BROWN, 'stroke-width': 15, 'stroke-linecap': 'round' });
const foot = el('ellipse', { cx: 50, cy: 84, rx: 9, ry: 4, fill: BROWN });
const body = [el('ellipse', { cx: 56, cy: 70, rx: 17, ry: 14, fill: FUR }), el('ellipse', { cx: 64, cy: 73, rx: 8, ry: 9, fill: CREAM })];
const ear = el('path', { d: 'M67 46L68 35L76 44Z', fill: BROWN });
const head = el('circle', { cx: 74, cy: 54, r: 11, fill: FUR });
const eye = el('circle', { cx: 78.5, cy: 52, r: 1.9, fill: DARK });
const nose = el('circle', { cx: 85, cy: 56, r: 1.6, fill: DARK });
const ground = el('rect', { x: 0, y: 88, width: 130, height: 12, rx: 6, fill: '#6b4423' });
const mound = el('path', { d: 'M82 88A22 12 0 0 1 126 88Z', fill: SOIL });
const dirt = (cls, cx, cy, r) => el('circle', { class: cls, cx, cy, r, fill: SOIL });
const sprout = el('path', { d: 'M104 77V67', stroke: '#5f7f3a', 'stroke-width': 2 });
const leaf = (d) => el('path', { d, fill: '#6f8f43' });

const ART = {
  holding: [
    g('sq-tail', tail), foot, body, ear, head, eye, nose,
    nut(88, 66, 5, 6, 'M82.5 63A5.5 4 0 0 1 93.5 63V64H82.5Z'),
    limb('M70 72Q80 70 86 68'), ground,
  ],
  burying: [
    g('sq-tail', tail), foot,
    g('sq-body', body, ear, head, eye, nose, g('sq-paw', limb('M72 70Q83 73 88 82'))),
    g('sq-acorn', nut(104, 66, 6, 7.5, 'M97 62A7 5 0 0 1 111 62V63H97Z', true)),
    mound, dirt('sq-dirt', 90, 84, 2), dirt('sq-dirt d2', 94, 82, 1.6), dirt('sq-dirt d3', 88, 80, 1.4), ground,
  ],
  stashed: [
    tail, foot, body, ear, head,
    el('path', { d: 'M76 52Q78.5 50 81 52', fill: 'none', stroke: DARK, 'stroke-width': 1.6, 'stroke-linecap': 'round' }),
    nose, limb('M72 72Q78 76 80 82'), mound, sprout,
    leaf('M104 69C98 66 97 61 99 60C103 61 105 65 104 69Z'), leaf('M104 69C110 66 111 61 109 60C105 61 103 65 104 69Z'), ground,
  ],
  stuck: [
    tail, foot, body, ear, head, eye, nose, limb('M70 66Q74 52 70 46'),
    el('text', { x: 88, y: 42, 'font-size': 18, 'font-weight': 700, fill: '#9b2c1c' }, '?'),
    g(null, nut(114, 82, 5, 6, 'M108.5 79A5.5 4 0 0 1 119.5 79V80H108.5Z')),
    ground,
  ],
};
// The rolled-away acorn gets its rotation here, so the table above stays plain.
ART.stuck[ART.stuck.length - 2].attrs.transform = 'rotate(70 114 82)';

function build(doc, { tag, attrs, kids }) {
  const node = doc.createElementNS(NS, tag);
  for (const [k, v] of Object.entries(attrs)) node.setAttribute(k, String(v));
  for (const kid of kids.flat(Infinity)) {
    if (typeof kid === 'string') node.textContent = kid;
    else node.appendChild(build(doc, kid));
  }
  return node;
}

export function squirrelArt(doc, state, width) {
  const parts = ART[state];
  if (!parts) throw new Error(`Unknown squirrel state: ${state}`);
  const svg = build(doc, el('svg', {
    class: `squirrel squirrel-${state}`, viewBox: '0 0 130 100', width, height: Math.round(width * 100 / 130),
    'aria-hidden': 'true', focusable: 'false',
  }));
  for (const part of parts.flat(Infinity)) svg.appendChild(build(doc, part));
  return svg;
}

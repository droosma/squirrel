// The forest scene above the list (#700) and, lower and without the squirrel, above the other pages (#703). The background picture is in scene.css, so the browser loads only the one of
// the theme. This module adds the lights in the air and the squirrel, which shows that work goes on.
import { squirrelArt } from './squirrel.js';

const LIGHTS = 9; // pollen by day, fireflies by night (scene.css)
const WIDTH = 140;
const HELLO_LIGHTS = 14;

/** True when an item of the list is processing: its status says so, or a live update shows its run already. */
function isBusy(list) {
  return list.querySelector('.run-progress[data-state="burying"], .row-state[data-key="working-burying"]') !== null
    || [...list.querySelectorAll('.meta .gem-word')].some((word) => word.textContent === 'processing');
}

function lights(doc, count) {
  const air = doc.createElement('div');
  air.className = 'air';
  air.setAttribute('aria-hidden', 'true');
  air.append(...Array.from({ length: count }, () => doc.createElement('i')));
  return air;
}

/** Adds the lights in the air to `header`. */
export function mountAir(header) {
  header.prepend(lights(header.ownerDocument, LIGHTS));
}

/** The picture of a first screen (#701): three light rays and 14 lights over it. scene.css shows the picture itself. */
export function helloPicture(doc) {
  const pic = doc.createElement('div');
  pic.className = 'pic';
  pic.setAttribute('aria-hidden', 'true');
  const rays = doc.createElement('div');
  rays.className = 'rays';
  rays.append(...Array.from({ length: 3 }, () => doc.createElement('i')));
  const air = lights(doc, HELLO_LIGHTS);
  // Set from script: the content security policy allows no style attribute in the HTML.
  [...air.children].forEach((light, i) => {
    light.style.setProperty('left', `${5 + (i * 91) / HELLO_LIGHTS + ((i * 37) % 9)}%`);
    light.style.setProperty('top', `${30 + ((i * 53) % 60)}%`);
    light.style.setProperty('--x', `${((i * 29) % 60) - 30}px`);
    light.style.setProperty('--t', `${5 + ((i * 7) % 6)}s`);
    light.style.setProperty('--d', `${-i * 1.7}s`);
  });
  pic.append(rays, air);
  return pic;
}

/** Builds the scene in `header`. The squirrel digs while an item of `list` is processing, else it holds its acorn. */
export function mountScene(header, list) {
  const doc = header.ownerDocument;
  mountAir(header);
  const mate = doc.createElement('div');
  mate.className = 'mate';
  header.append(mate);

  let shown = null;
  const update = () => {
    const state = isBusy(list) ? 'burying' : 'holding';
    if (state === shown) return; // a new picture would start the animation again
    shown = state;
    mate.replaceChildren(squirrelArt(doc, state, WIDTH));
  };
  new MutationObserver(update).observe(list, { childList: true, subtree: true, attributes: true, attributeFilter: ['data-state'] });
  update();

  // The filter pane and the search field of the desktop layout are fixed: they follow the lower edge of the scene.
  // Only that layout reads the value. A write on <html> restyles all of a long list, so a narrower window gets none.
  const wide = matchMedia('(min-width: 1024px)'); // as in scene.css
  const follow = () => {
    if (wide.matches) doc.documentElement.style.setProperty('--scene-shown', `${Math.max(0, header.getBoundingClientRect().bottom)}px`);
  };
  addEventListener('scroll', follow, { passive: true });
  wide.addEventListener('change', follow);
  new ResizeObserver(follow).observe(header);
}

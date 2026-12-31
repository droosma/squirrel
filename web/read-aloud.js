import { el } from './lib/page.js';
import {
  SKIPPED, clampRate, createSpeaker, hasDeviceVoice, languageName, languageOf, nextSpoken, pickVoice, previousSpoken,
  readAloudSettings, sentenceEnd, speakableFrom, voiceChoices, writeAloudSettings,
} from './lib/read-aloud.js';
import { sentenceStart } from './lib/speed-read.js';

const $ = (id) => document.getElementById(id);
const SENDS = 'Sends the text to the maker of your browser';
const STOPPED = 'The voice stopped. Press Play to go on.';

export function setUpAloud({ place, moved, entering, started, paused, spoken, ended, wordByWord }) {
  const synth = window.speechSynthesis;
  const settings = readAloudSettings(localStorage);
  const text = $('aloud-text');
  let reading = null;
  let language = null;
  let title = '';
  let speaker = null;
  let words = [];
  let marked = [];
  let current = null;
  let following = true;
  let autoTop = 0;
  let fitted = '';

  const open = () => !$('aloud').hidden;
  const playing = () => Boolean(speaker?.playing);
  const voices = () => synth?.getVoices() ?? [];
  const voice = () => pickVoice(voices(), language, settings.voices[languageOf(language) || 'und']);
  const available = () => Boolean(reading?.words) && hasDeviceVoice(voices());

  function offer() {
    $('read-aloud').hidden = open() || $('stage').hidden || !available();
    $('listen').hidden = !synth || !reading?.words;
    $('listen').classList.toggle('unheard', !available());
    if (open()) listVoices();
  }

  function listVoices() {
    const { local, remote, other } = voiceChoices(voices(), language);
    const chosen = voice();
    const group = (label, list) => {
      if (!list.length) return [];
      const node = document.createElement('optgroup');
      node.label = label;
      node.append(...list.map((item) => new Option(`${item.name} (${item.lang})`, item.voiceURI)));
      return [node];
    };
    const none = chosen ? [] : [new Option('Choose a voice', '')];
    $('aloud-voice').replaceChildren(...none, ...group('On this device', local), ...group(SENDS, remote), ...group('Other languages on this device', other));
    $('aloud-voice').value = chosen?.voiceURI ?? '';
    $('aloud-sends').hidden = !chosen || chosen.localService;
    const noVoice = `This device has no ${languageName(language)} voice. Choose another voice, or add one in the settings of your device.`;
    if (!chosen) say(noVoice);
    else if ($('aloud-status').textContent === noVoice) say('');
  }

  const say = (message) => { $('aloud-status').textContent = message; };

  function render() {
    words = [];
    const tags = { heading: 'h2', item: 'p', quote: 'blockquote' };
    const blocks = reading.blocks.map((block) => {
      if (Object.hasOwn(SKIPPED, block.kind)) {
        const node = el('div', 'skipped', el('p', 'status', SKIPPED[block.kind]), el('pre', '', block.text));
        words[block.from] = node;
        return node;
      }
      const spans = reading.tokens.slice(block.from, block.to).flatMap((token, i) => {
        const span = el('span', '', token.text);
        words[block.from + i] = span;
        return [span, ' '];
      });
      return el(tags[block.kind] ?? 'p', block.kind === 'item' ? 'item-line' : '', ...spans);
    });
    text.replaceChildren(el('h1', '', title), ...blocks);
    if (language) text.lang = language;
    marked = [];
    current = null;
  }

  function markSentence(from, to) {
    for (const node of marked) node.classList.remove('spoken');
    current?.removeAttribute('aria-current');
    current = null;
    marked = words.slice(from, to);
    for (const node of marked) node.classList.add('spoken');
  }

  function markWord(at) {
    current?.removeAttribute('aria-current');
    current = words[at];
    current.setAttribute('aria-current', 'true');
  }

  function stopFollowing() {
    following = false;
    $('to-voice').hidden = false;
  }

  function follow() {
    if (!following || !marked.length) return;
    if (Math.abs(text.scrollTop - autoTop) > 2) {
      stopFollowing();
      return;
    }
    const third = text.clientHeight / 3;
    let top = marked[0].offsetTop - third;
    if (current && current.offsetTop + current.offsetHeight > top + text.clientHeight) top = current.offsetTop - third;
    text.scrollTop = top;
    autoTop = text.scrollTop;
  }

  function followAgain() {
    following = true;
    $('to-voice').hidden = true;
    autoTop = text.scrollTop;
    follow();
  }

  const size = () => `${text.parentElement.clientWidth}x${text.parentElement.clientHeight}`;

  function fit() {
    fitted = size();
    const height = text.parentElement.clientHeight;
    text.style.paddingTop = `${height / 3}px`;
    text.style.paddingBottom = `${(height * 2) / 3}px`;
  }

  function label() {
    $('aloud-play').textContent = playing() ? 'Pause' : 'Play';
  }

  function show(from, to) {
    moved(from);
    markSentence(sentenceStart(reading.tokens, from), to);
    $('aloud-progress').value = String(from);
    follow();
  }

  function stand() {
    const at = speakableFrom(reading.tokens, place()) ?? place();
    show(at, sentenceEnd(reading.tokens, at));
  }

  function play() {
    if (!voice()) {
      listVoices();
      return;
    }
    say('');
    speaker.play(place());
    label();
    if (playing()) started();
  }

  function pause() {
    if (!playing()) return;
    speaker.pause();
    label();
    paused();
  }

  function seek(at) {
    const was = playing();
    moved(at);
    followAgain();
    if (was) speaker.play(at);
    else stand();
  }

  function begin() {
    entering();
    $('aloud').hidden = false;
    $('stage').hidden = true;
    $('settings-open').hidden = true;
    $('read-aloud').hidden = true;
    $('word-by-word').hidden = false;
    document.body.classList.add('aloud');
    say('');
    listVoices();
    fit();
    text.scrollTop = 0;
    autoTop = 0;
    following = true;
    $('to-voice').hidden = true;
    stand();
    play();
    $('aloud-play').focus({ preventScroll: true });
  }

  function close() {
    if (!open()) return;
    pause();
    $('aloud').hidden = true;
    $('word-by-word').hidden = true;
    $('settings-open').hidden = false;
    document.body.classList.remove('aloud');
  }

  function showRate() {
    $('aloud-rate').value = String(settings.rate);
    $('aloud-rate-value').textContent = `${settings.rate.toFixed(2)}×`;
    $('aloud-rate').setAttribute('aria-valuetext', `${settings.rate.toFixed(2)} times`);
  }

  function restart() {
    writeAloudSettings(localStorage, settings);
    if (playing()) speaker.play(place());
  }

  $('read-aloud').addEventListener('click', begin);
  $('listen').addEventListener('click', begin);
  $('word-by-word').addEventListener('click', () => {
    close();
    wordByWord();
  });
  $('aloud-play').addEventListener('click', () => (playing() ? pause() : play()));
  $('aloud-back').addEventListener('click', () => seek(previousSpoken(reading.tokens, place())));
  $('aloud-next').addEventListener('click', () => seek(nextSpoken(reading.tokens, place())));
  $('aloud-progress').addEventListener('input', () => {
    pause();
    seek(Number($('aloud-progress').value));
  });
  $('aloud-rate').addEventListener('input', () => {
    settings.rate = clampRate(Number($('aloud-rate').value));
    showRate();
  });
  $('aloud-rate').addEventListener('change', restart);
  $('aloud-voice').addEventListener('change', () => {
    settings.voices[languageOf(language) || 'und'] = $('aloud-voice').value;
    say('');
    listVoices();
    restart();
  });
  $('to-voice').addEventListener('click', () => {
    followAgain();
    $('aloud-play').focus({ preventScroll: true });
  });
  text.addEventListener('scroll', () => {
    if (following && size() === fitted && Math.abs(text.scrollTop - autoTop) > 2) stopFollowing();
  });
  document.addEventListener('keydown', (event) => {
    if (!open() || event.ctrlKey || event.metaKey || event.altKey) return;
    if (event.key === ' ' && !event.target.closest('button, a, input, select')) {
      event.preventDefault();
      if (playing()) pause();
      else play();
    } else if ((event.key === 'ArrowLeft' || event.key === 'ArrowRight') && !event.target.closest('input, select')) {
      event.preventDefault();
      seek((event.key === 'ArrowLeft' ? previousSpoken : nextSpoken)(reading.tokens, place()));
    }
  });
  document.addEventListener('visibilitychange', () => {
    if (document.visibilityState === 'hidden') pause();
  });
  navigator.mediaDevices?.addEventListener?.('devicechange', pause);
  addEventListener('pagehide', pause);
  new ResizeObserver(() => {
    if (!open()) return;
    fit();
    autoTop = text.scrollTop;
    follow();
  }).observe(text.parentElement);
  synth?.addEventListener?.('voiceschanged', offer);
  showRate();

  return {
    load(next) {
      ({ reading, language, title } = next);
      $('aloud-progress').max = String(reading.tokens.length - 1);
      speaker = synth && createSpeaker({
        tokens: reading.tokens,
        synth,
        Utterance: window.SpeechSynthesisUtterance,
        voice,
        rate: () => settings.rate,
        sentence: show,
        word: (at) => {
          moved(at);
          markWord(at);
          $('aloud-progress').value = String(at);
          follow();
        },
        spoken,
        end: () => {
          close();
          ended();
        },
        fail: () => {
          label();
          say(STOPPED);
          paused();
        },
      });
      render();
      offer();
    },
    offer,
    close,
    pause,
    get open() {
      return open();
    },
    get playing() {
      return playing();
    },
  };
}

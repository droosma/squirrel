import { previousSentence, sentenceStart } from './speed-read.js';

export const MIN_RATE = 0.75;
export const MAX_RATE = 2.5;
export const SKIPPED = { code: 'Example code, skipped', table: 'A table, skipped', caption: 'A caption, skipped' };
export const HEADING_PAUSE_MS = 700;
const WATCH_MS = 500;
const SETTINGS_KEY = 'squirrel.read.aloud';

export const clampRate = (rate) => (Number.isFinite(rate) ? Math.min(MAX_RATE, Math.max(MIN_RATE, Math.round(rate * 20) / 20)) : 1);

export const languageOf = (tag) => String(tag ?? '').toLowerCase().split(/[-_]/u)[0];

export function languageName(tag) {
  try {
    return new Intl.DisplayNames(['en'], { type: 'language' }).of(languageOf(tag)) ?? tag;
  } catch {
    return tag;
  }
}

export const hasDeviceVoice = (voices) => voices.some((voice) => voice.localService);

export function voiceChoices(voices, language) {
  const wanted = languageOf(language);
  const fits = (voice) => !wanted || languageOf(voice.lang) === wanted;
  const local = voices.filter((voice) => voice.localService && fits(voice));
  return {
    local,
    remote: voices.filter((voice) => !voice.localService && fits(voice)),
    other: local.length ? [] : voices.filter((voice) => voice.localService && !fits(voice)),
  };
}

export function pickVoice(voices, language, kept) {
  const { local, remote, other } = voiceChoices(voices, language);
  const chosen = [...local, ...remote, ...other].find((voice) => voice.voiceURI === kept);
  return chosen ?? local.find((voice) => voice.default) ?? local[0] ?? null;
}

export function readAloudSettings(storage) {
  let value = null;
  try {
    value = JSON.parse(storage.getItem(SETTINGS_KEY));
  } catch { /* not readable: the defaults */ }
  const voices = value?.voices;
  return { rate: clampRate(value?.rate), voices: voices && typeof voices === 'object' ? voices : {} };
}

export function writeAloudSettings(storage, settings) {
  try {
    storage.setItem(SETTINGS_KEY, JSON.stringify(settings));
  } catch { /* a full or closed storage: the settings last as long as the page */ }
}

export function speakableFrom(tokens, at) {
  for (let i = at; i < tokens.length; i++) if (!tokens[i].notice) return i;
  return null;
}

export function sentenceEnd(tokens, at) {
  let i = at + 1;
  while (i < tokens.length && !tokens[i].sentenceStart) i++;
  return i;
}

export function previousSpoken(tokens, at) {
  let i = previousSentence(tokens, at);
  while (i > 0 && tokens[i].notice) i = sentenceStart(tokens, i - 1);
  return i;
}

export function nextSpoken(tokens, at) {
  return speakableFrom(tokens, sentenceEnd(tokens, at)) ?? at;
}

export function utteranceOf(tokens, from, to) {
  const starts = [];
  let text = '';
  for (let i = from; i < to; i++) {
    if (text) text += ' ';
    starts.push(text.length);
    text += tokens[i].text;
  }
  return { text, starts };
}

export function tokenAt(starts, from, charIndex) {
  let i = 0;
  while (i + 1 < starts.length && starts[i + 1] <= charIndex) i++;
  return from + i;
}

export function createSpeaker({
  tokens, synth, Utterance, voice, rate, sentence, word, spoken, end, fail,
  later = (run, ms) => setTimeout(run, ms), cancel = (timer) => clearTimeout(timer),
}) {
  let playing = false;
  let run = 0;
  let wait = null;
  let watch = null;
  let current = null;

  function halt() {
    run++;
    playing = false;
    cancel(wait);
    cancel(watch);
    current = null;
    synth.cancel();
  }

  function stopped() {
    halt();
    fail();
  }

  function watchVoice(mine, silent = 0) {
    watch = later(() => {
      if (mine !== run) return;
      const quiet = synth.speaking || synth.pending ? 0 : silent + 1;
      if (quiet > 1) stopped();
      else watchVoice(mine, quiet);
    }, WATCH_MS);
  }

  function say(from, to) {
    const chosen = voice();
    if (!chosen) {
      stopped();
      return;
    }
    const mine = ++run;
    const { text, starts } = utteranceOf(tokens, from, to);
    current = new Utterance(text);
    current.voice = chosen;
    current.lang = chosen.lang;
    current.rate = rate();
    current.onboundary = (event) => {
      if (mine !== run || event.name !== 'word') return;
      const at = tokenAt(starts, from, event.charIndex);
      spoken(from, at);
      word(at);
    };
    current.onerror = () => {
      if (mine === run) stopped();
    };
    current.onend = () => {
      if (mine !== run) return;
      cancel(watch);
      spoken(from, to);
      next(from, to);
    };
    synth.speak(current);
    watchVoice(mine);
  }

  function next(from, to) {
    const at = speakableFrom(tokens, to);
    if (at === null) {
      halt();
      end();
      return;
    }
    const after = sentenceEnd(tokens, at);
    const pause = tokens[to - 1].headingEnd || tokens[at].headingStart;
    sentence(at, after);
    if (!pause) say(at, after);
    else wait = later(() => say(at, after), HEADING_PAUSE_MS / rate());
  }

  return {
    play(from) {
      halt();
      const at = speakableFrom(tokens, from);
      if (at === null) {
        end();
        return;
      }
      playing = true;
      const to = sentenceEnd(tokens, at);
      sentence(at, to);
      say(at, to);
    },
    pause: halt,
    get playing() {
      return playing;
    },
  };
}

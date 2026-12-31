import { readFileSync, writeFileSync } from 'node:fs';
import { pathToFileURL, fileURLToPath } from 'node:url';

export const CONTRACTS = ['pipeline', 'capture', 'vault'].map((name) => fileURLToPath(new URL(`../docs/${name}-contract.md`, import.meta.url)));

const PREFIX = /^(?:[ \t]*>[ \t]?)*[ \t]*(?:(?:[-*+]|\d{1,9}[.)])[ \t]+(?:\[[ xX]\][ \t]+)?)?/;
const FENCE = /^(?:[ \t]*>)*[ \t]*(?:(?:[-*+]|\d{1,9}[.)])[ \t]+)?(`{3,}|~{3,})(.*)$/;
const CODE_SPAN = /(`+)(?:(?!\1(?!`))[\s\S])+?\1(?!`)/g;
const PROTECTED = [/\[[^\]]*\]\([^()\s]*(?:\([^()\s]*\))?[^()]*\)/g, /<[^<>\s][^<>]*>/g];
const END = /[.!?][)\]"'”’*_]*( +)(?=\S)/g;
const ABBREVIATION = /(?:^|[^\p{L}])(?:e\.g|i\.e|vs|cf)\.$/iu;
const BLOCK_MARKER = /^(?:[-+*](?: |$)|#{1,6}(?: |$)|>|\||\d{1,9}[.)](?: |$)|[=_*-]{3,}|~{3,}|`{3,}|<)/;
const PLAIN_LOWER_WORD = /^\p{Ll}+(?=[,;:]|[.!?)]?(?:\s|$))/u;
const INLINE_NUMBER = /(?:^|[.!?:;] )\d{1,9}\.$/;
const CODE_THAT_ENDS_A_SENTENCE = /[\p{L}\p{N})\]"'”’>][.!?][)\]"'”’]*`+$/u;
const NEW_SENTENCE = /^[)\]"'”’*_]* +[(\["“*_]*\p{Lu}/u;
const ETC = /(?:^|[^\p{L}])etc\.$/iu;
const LIST_MARKER = /^[ \t]*(?:[-*+]|\d{1,9}[.)])[ \t]+/;
const LINE_END = /(?:[.!?:][)\]"'”’*_`]*|\\| {2})$/;
const NOT_PROSE = /^(?:\||#{1,6} |<|\[[^\]]+\]:)/;

function mask(body) {
  const code = body.replace(CODE_SPAN, (span, ticks, at) => {
    const ends = CODE_THAT_ENDS_A_SENTENCE.test(span) && NEW_SENTENCE.test(body.slice(at + span.length));
    return ends ? `${'x'.repeat(span.length - 1)}.` : 'x'.repeat(span.length);
  });
  return PROTECTED.reduce((text, pattern) => text.replace(pattern, (span) => 'x'.repeat(span.length)), code);
}

function sentences(body) {
  const masked = mask(body);
  const parts = [];
  let start = 0;
  let unsafe = false;
  for (const match of masked.matchAll(END)) {
    const next = match.index + match[0].length;
    const rest = body.slice(next);
    const head = masked.slice(0, match.index + 1);
    if (ABBREVIATION.test(head) || INLINE_NUMBER.test(head)) continue;
    if (BLOCK_MARKER.test(rest) || PLAIN_LOWER_WORD.test(rest)) {
      unsafe ||= !(ETC.test(head) && PLAIN_LOWER_WORD.test(rest));
      continue;
    }
    parts.push(body.slice(start, next - match[1].length));
    start = next;
  }
  parts.push(body.slice(start));
  return { parts, unsafe };
}

function splitLines(text) {
  let fence = null;
  let items = [];
  let afterBlank = true;
  let inIndentedCode = false;
  return text.split('\n').map((raw) => {
    const eol = raw.endsWith('\r') ? '\r' : '';
    const line = raw.slice(0, raw.length - eol.length);
    const kept = { parts: [line], eol };
    const marker = FENCE.exec(line);
    if (fence) {
      if (marker && marker[1].startsWith(fence) && !marker[2].trim()) fence = null;
      return kept;
    }
    const blank = !line.trim();
    const indent = /^[ \t]*/.exec(line)[0].replaceAll('\t', '    ').length;
    if (!blank && afterBlank) items = items.filter((content) => content <= indent);
    inIndentedCode = !blank && indent >= (items.at(-1) ?? 0) + 4 && (afterBlank || inIndentedCode);
    afterBlank = blank;
    if (marker) {
      fence = marker[1];
      return kept;
    }
    if (blank || inIndentedCode) return kept;
    const item = LIST_MARKER.exec(line);
    if (item) items = [...items.filter((content) => content <= indent), item[0].length];
    const prefix = PREFIX.exec(line)[0];
    const body = line.slice(prefix.length);
    if (NOT_PROSE.test(body)) return kept;
    const next = prefix.replace(/[^>\t]/g, ' ');
    const { parts, unsafe } = sentences(body);
    return { parts: parts.map((sentence, i) => (i === 0 ? prefix : next) + sentence), unsafe, eol, prose: { prefix, body } };
  });
}

const quoteDepth = (prefix) => prefix.split('>').length;

function continues(previous, current) {
  if (!previous?.prose || !current.prose) return false;
  const { prefix, body } = current.prose;
  return /^[ \t>]*$/.test(prefix) && !BLOCK_MARKER.test(body)
    && quoteDepth(prefix) === quoteDepth(previous.prose.prefix) && !LINE_END.test(previous.prose.body);
}

export function split(text) {
  const lines = [];
  let previous;
  for (const current of splitLines(text)) {
    const parts = current.parts.map((part) => ({ text: part, eol: current.eol }));
    if (continues(previous, current)) {
      const last = lines.at(-1);
      last.text = `${last.text.trimEnd()} ${parts.shift().text.slice(current.prose.prefix.length)}`;
      last.eol = current.eol;
    }
    lines.push(...parts);
    previous = current;
  }
  return lines.map((line) => line.text + line.eol).join('\n');
}

export function longLines(text) {
  return splitLines(text).flatMap(({ parts, unsafe }, i) => (parts.length > 1 || unsafe ? [i + 1] : []));
}

export function run(args, { log = console.log, error = console.error } = {}) {
  const check = args.includes('--check');
  const named = args.filter((arg) => arg !== '--check');
  let found = 0;
  for (const file of named.length ? named : CONTRACTS) {
    const text = readFileSync(file, 'utf8');
    if (check) {
      for (const line of longLines(text)) {
        error(`${file}:${line}: more than one sentence on this line`);
        found += 1;
      }
    } else if (split(text) !== text) {
      writeFileSync(file, split(text));
      log(`${file}: split`);
    }
  }
  if (found) error('Run: node tools/contract-lines.mjs. Where a line stays, start its next sentence with a capital letter.');
  return found ? 1 : 0;
}

if (process.argv[1] && import.meta.url === pathToFileURL(process.argv[1]).href) {
  process.exitCode = run(process.argv.slice(2));
}

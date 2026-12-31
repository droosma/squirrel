import { readFileSync, writeFileSync } from 'node:fs';
import { pathToFileURL, fileURLToPath } from 'node:url';

export const CONTRACTS = ['pipeline', 'capture', 'vault'].map((name) => fileURLToPath(new URL(`../docs/${name}-contract.md`, import.meta.url)));

const PREFIX = /^(?:[ \t]*>[ \t]?)*[ \t]*(?:(?:[-*+]|\d{1,9}[.)])[ \t]+(?:\[[ xX]\][ \t]+)?)?/;
const FENCE = /^(?:[ \t]*>)*[ \t]*(?:(?:[-*+]|\d{1,9}[.)])[ \t]+)?(`{3,}|~{3,})(.*)$/;
const PROTECTED = [/(`+)(?:(?!\1(?!`))[\s\S])+?\1(?!`)/g, /\[[^\]]*\]\([^()\s]*(?:\([^()\s]*\))?[^()]*\)/g, /<[^<>\s][^<>]*>/g];
const END = /[.!?][)\]"'”’*_]*( +)(?=\S)/g;
const ABBREVIATION = /(?:^|[^\p{L}])(?:e\.g|i\.e|vs|cf)\.$/iu;
const BLOCK_MARKER = /^(?:[-+*](?: |$)|#{1,6}(?: |$)|>|\||\d{1,9}[.)](?: |$)|[=_*-]{3,}|~{3,}|`{3,}|<)/;
const PLAIN_LOWER_WORD = /^\p{Ll}+(?=[,;:]|[.!?)]?(?:\s|$))/u;
const INLINE_NUMBER = /(?:^|[.!?:;] )\d{1,9}\.$/;

function sentences(body) {
  let masked = body;
  for (const pattern of PROTECTED) masked = masked.replace(pattern, (span) => 'x'.repeat(span.length));
  const parts = [];
  let start = 0;
  for (const match of masked.matchAll(END)) {
    const next = match.index + match[0].length;
    const rest = body.slice(next);
    const head = masked.slice(0, match.index + 1);
    if (ABBREVIATION.test(head) || INLINE_NUMBER.test(head) || BLOCK_MARKER.test(rest) || PLAIN_LOWER_WORD.test(rest)) continue;
    parts.push(body.slice(start, next - match[1].length));
    start = next;
  }
  parts.push(body.slice(start));
  return parts;
}

function splitLines(text) {
  let fence = null;
  let inList = false;
  let afterBlank = true;
  let inIndentedCode = false;
  return text.split('\n').map((line) => {
    const marker = FENCE.exec(line);
    if (fence) {
      if (marker && marker[1].startsWith(fence) && !marker[2].trim()) fence = null;
      return [line];
    }
    const blank = !line.trim();
    inIndentedCode = /^(?: {4}|\t)/.test(line) && !inList && (afterBlank || inIndentedCode);
    afterBlank = blank;
    if (marker) {
      fence = marker[1];
      return [line];
    }
    if (blank || inIndentedCode) return [line];
    if (/^[ \t]*(?:[-*+]|\d{1,9}[.)])[ \t]/.test(line)) inList = true;
    else if (/^[^ \t]/.test(line)) inList = false;
    const prefix = PREFIX.exec(line)[0];
    const body = line.slice(prefix.length);
    if (/^(?:\||#{1,6} )/.test(body)) return [line];
    const next = prefix.replace(/[^>\t]/g, ' ');
    return sentences(body).map((sentence, i) => (i === 0 ? prefix : next) + sentence);
  });
}

export function split(text) {
  return splitLines(text).flat().join('\n');
}

export function longLines(text) {
  return splitLines(text).flatMap((parts, i) => (parts.length > 1 ? [i + 1] : []));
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
  if (found) error('Run: node tools/contract-lines.mjs');
  return found ? 1 : 0;
}

if (process.argv[1] && import.meta.url === pathToFileURL(process.argv[1]).href) {
  process.exitCode = run(process.argv.slice(2));
}

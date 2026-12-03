// Pure rules for the list page watch: which statuses are final, when to poll next, when to stop.
// The page polls GET /api/captures/{id} for each item that is not final (no contract change).
export const FINAL_STATUSES = ['summarised', 'processed', 'needs-extractor', 'failed', 'blocked-auth', 'blocked-quota'];
export const DELAYS_MS = [2000, 5000, 15000, 30000]; // after the last one, the delay stays 30 s
export const LIMIT_MS = 15 * 60 * 1000;
export const MAX_PER_TICK = 5;

/** Round-robin batch of at most `max` ids starting at `cursor` (an index; wraps, so it survives ids dropping out). */
export function nextBatch(ids, cursor, max = MAX_PER_TICK) {
  const n = ids.length;
  if (n === 0) return { batch: [], cursor: 0 };
  const start = cursor % n;
  const size = Math.min(max, n);
  return { batch: Array.from({ length: size }, (_, i) => ids[(start + i) % n]), cursor: (start + size) % n };
}

export function isFinal(status) {
  return FINAL_STATUSES.includes(status);
}

/** Delay before poll number `tick` (0 = the first poll). */
export function delayFor(tick) {
  return DELAYS_MS[Math.min(tick, DELAYS_MS.length - 1)];
}

/** True when the watch has run for the whole time limit. */
export function isExpired(elapsedMs) {
  return elapsedMs >= LIMIT_MS;
}

/** True when the page should send a poll now: visible and inside the time limit. */
export function shouldPoll({ hidden, elapsedMs }) {
  return !hidden && !isExpired(elapsedMs);
}

/** What the pipeline wrote, as a string. A reprocess of a final item changes it while `status` stays the same. */
export function stepsSignature(item) {
  return JSON.stringify((item?.steps ?? []).map((s) => [s.step, s.status, s.runId ?? null, s.finishedAt ?? null]));
}

/** The item is done when its status is final and differs from what it was when the watch began (status or steps). */
export function isSettled(item, baseline) {
  return isFinal(item.status) && (item.status !== baseline.status || stepsSignature(item) !== baseline.signature);
}

/** The row text while an item is watched. A status that is not final and not `captured` shows as processing. */
export function liveLabel(status) {
  return status === 'processing' ? 'Processing…' : 'Queued…';
}

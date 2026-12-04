// Pure rules for the progress bar of a running row (issue #191). Holds every label rule.
/** The bar of an item: { value, max, label }; null for an item that is not queued or processing. A null value is an indeterminate bar. */
export function barFor(item) {
  if (item?.status === 'processing') {
    const p = item.progress;
    if (p && Number.isInteger(p.index) && Number.isInteger(p.total) && p.total > 0) {
      return { value: p.index - 1, max: p.total, label: `Step ${p.index} of ${p.total}: ${p.step}` };
    }
    return { value: null, max: null, label: 'Processing…' };
  }
  if (item?.status === 'captured') return { value: null, max: null, label: 'Queued…' };
  return null;
}

/** The segments of a bar from barFor: { count, done, now }. An indeterminate bar has 4 segments, none done and none current. */
export function segmentsFor(bar) {
  if (bar.value === null) return { count: 4, done: 0, now: null };
  return { count: bar.max, done: bar.value, now: bar.value };
}

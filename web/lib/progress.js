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

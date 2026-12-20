/** Where a scroller stands: what a scroll event can tell */
export interface ScrollMetrics {
  scrollTop: number;
  scrollHeight: number;
  clientHeight: number;
}

/** How close to the end still counts as the bottom: sub-pixel rounding and a zoomed page, not a line of text */
export const AT_BOTTOM_PX = 8;

export const isAtBottom = ({ scrollTop, scrollHeight, clientHeight }: ScrollMetrics) =>
  scrollHeight - scrollTop - clientHeight <= AT_BOTTOM_PX;

/**
 * Whether the transcript keeps to its latest item after a scroll. Reaching the bottom, by any means,
 * takes hold. Only the reader moving up lets go: output that follows and a row that grows move the
 * list down or not at all, so a tap, a late-measured row or a list correction never lets go of a
 * reader who is still at the bottom.
 */
export function followAfterScroll(following: boolean, previousTop: number, now: ScrollMetrics, byReader: boolean): boolean {
  if (isAtBottom(now)) return true;
  if (byReader && now.scrollTop < previousTop) return false;
  return following;
}

/** Items after the one the reader last had at the bottom; 0 when that item is no longer shown (the view was filtered) */
export function countNewItems(items: readonly { key: string }[], lastSeenKey: string | null): number {
  if (lastSeenKey === null) return 0;
  for (let i = items.length - 1; i >= 0; i--)
    if (items[i].key === lastSeenKey) return items.length - 1 - i;
  return 0;
}

/**
 * How many items were added above the ones before (#621's "Show earlier"): where the first of them still there is now.
 * Keys are stable, so the rows that were there are found by key.
 */
export function addedAbove(before: readonly { key: string }[], after: readonly { key: string }[]): number {
  if (before.length === 0 || after.length === 0 || before[0].key === after[0].key) return 0;
  const at = new Map(after.map((item, i) => [item.key, i]));
  for (const item of before) {
    const i = at.get(item.key);
    if (i !== undefined) return i;
  }
  return 0;
}

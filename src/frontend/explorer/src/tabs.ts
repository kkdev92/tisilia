/** The tab that a key moves the focus to from the tab at `index`, or undefined for a key that is no concern of a row of tabs. */
export function tabForKey(key: string, index: number, count: number): number | undefined {
  if (index < 0) {
    return undefined;
  }
  switch (key) {
    case "ArrowLeft":
      return (index + count - 1) % count;
    case "ArrowRight":
      return (index + 1) % count;
    case "Home":
      return 0;
    case "End":
      return count - 1;
    default:
      return undefined;
  }
}

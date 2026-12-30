/**
 * A short label in the member's language. The user layout writes the texts to `resgrid.screenText` (the "Js." keys of
 * ScreenText.resx); a page without that layout shows the English passed here. {0}, {1}... take the values.
 */
export function screenText(key: string, english: string, ...values: Array<string | number>): string {
  const page = window as Window & { resgrid?: { screenText?: Record<string, string> } };
  const text = page.resgrid?.screenText?.[`Js.${key}`] ?? english;
  return values.length === 0
    ? text
    : text.replace(/\{(\d+)\}/g, (match, index: string) => (Number(index) < values.length ? String(values[Number(index)]) : match));
}

// Department-local date and time helpers for the Shifts workspace pages (shifts plan §5.3, SM2; SF-17).
//
// Every shift time the server sends is a department wall-clock string ("2026-12-07T19:00:00", no offset). These helpers never read such a
// string with `new Date(string)` (which would treat it as device-local or UTC): dates are calendar arithmetic on yyyy-MM-dd keys, labels are
// formatted from the wall-clock fields in UTC so the device zone cannot move them, and the calendar gets "floating" Date objects whose
// browser-local fields equal the department's wall clock.
//
// No imports: this file runs as-is under `node --test --experimental-strip-types` (see __tests__/time.test.ts).

/** A department-local date, yyyy-MM-dd. */
export type LocalDate = string;

/** A department-local wall-clock time, yyyy-MM-ddTHH:mm[:ss]. */
export type LocalDateTime = string;

export type CalendarView = 'month' | 'week' | 'day' | 'agenda';

export interface LocalParts {
  year: number;
  month: number;
  day: number;
  hour: number;
  minute: number;
  second: number;
}

const LOCAL_PATTERN = /^(\d{4})-(\d{2})-(\d{2})(?:[T ](\d{2}):(\d{2})(?::(\d{2})(?:\.\d+)?)?)?/;

/** The fields of a wall-clock string (any trailing offset is ignored: the value is already department-local). */
export function parseLocal(value: string | null | undefined): LocalParts | null {
  const match = LOCAL_PATTERN.exec((value ?? '').trim());
  if (!match) {
    return null;
  }
  const parts: LocalParts = {
    year: Number(match[1]),
    month: Number(match[2]),
    day: Number(match[3]),
    hour: match[4] ? Number(match[4]) : 0,
    minute: match[5] ? Number(match[5]) : 0,
    second: match[6] ? Number(match[6]) : 0,
  };
  if (parts.month < 1 || parts.month > 12 || parts.day < 1 || parts.day > 31 || parts.hour > 23 || parts.minute > 59 || parts.second > 59) {
    return null;
  }
  return parts;
}

const pad = (value: number, length = 2): string => String(value).padStart(length, '0');

/** yyyy-MM-dd of a local value. */
export function dayOf(value: LocalDateTime | LocalDate): LocalDate {
  const parts = parseLocal(value);
  return parts ? `${pad(parts.year, 4)}-${pad(parts.month)}-${pad(parts.day)}` : '';
}

/** Minutes since the epoch of the wall-clock fields, as if they were UTC: a zone-free scale for ordering and differences. */
export function wallMinutes(value: LocalDateTime | LocalDate): number {
  const parts = parseLocal(value);
  if (!parts) {
    return Number.NaN;
  }
  return Date.UTC(parts.year, parts.month - 1, parts.day, parts.hour, parts.minute, parts.second) / 60000;
}

/** A wall-clock value back to text from the zone-free scale. */
export function fromWallMinutes(minutes: number): LocalDateTime {
  const date = new Date(minutes * 60000);
  return `${pad(date.getUTCFullYear(), 4)}-${pad(date.getUTCMonth() + 1)}-${pad(date.getUTCDate())}T${pad(date.getUTCHours())}:${pad(date.getUTCMinutes())}:${pad(date.getUTCSeconds())}`;
}

/** The day `count` days after `day` (calendar arithmetic, no zone, no daylight saving). */
export function addDays(day: LocalDate, count: number): LocalDate {
  const parts = parseLocal(day);
  if (!parts) {
    return '';
  }
  const date = new Date(Date.UTC(parts.year, parts.month - 1, parts.day + count));
  return `${pad(date.getUTCFullYear(), 4)}-${pad(date.getUTCMonth() + 1)}-${pad(date.getUTCDate())}`;
}

/** The same day of the month `count` months later, clamped to the month's last day. */
export function addMonths(day: LocalDate, count: number): LocalDate {
  const parts = parseLocal(day);
  if (!parts) {
    return '';
  }
  const target = new Date(Date.UTC(parts.year, parts.month - 1 + count, 1));
  const last = new Date(Date.UTC(target.getUTCFullYear(), target.getUTCMonth() + 1, 0)).getUTCDate();
  return `${pad(target.getUTCFullYear(), 4)}-${pad(target.getUTCMonth() + 1)}-${pad(Math.min(parts.day, last))}`;
}

/** Whole days from `from` to `to` (negative when `to` is earlier). */
export function daysBetween(from: LocalDate, to: LocalDate): number {
  return Math.round((wallMinutes(dayOf(to)) - wallMinutes(dayOf(from))) / 1440);
}

/** 0 Sunday … 6 Saturday. */
export function weekday(day: LocalDate): number {
  const parts = parseLocal(day);
  return parts ? new Date(Date.UTC(parts.year, parts.month - 1, parts.day)).getUTCDay() : 0;
}

export function startOfWeek(day: LocalDate, weekStartsOn: number): LocalDate {
  const back = (weekday(day) - weekStartsOn + 7) % 7;
  return addDays(day, -back);
}

export function startOfMonth(day: LocalDate): LocalDate {
  const parts = parseLocal(day);
  return parts ? `${pad(parts.year, 4)}-${pad(parts.month)}-01` : '';
}

export function endOfMonth(day: LocalDate): LocalDate {
  return addDays(addMonths(startOfMonth(day), 1), -1);
}

/** Every day from `from` to `to`, inclusive (at most `limit`). */
export function enumerateDays(from: LocalDate, to: LocalDate, limit = 400): LocalDate[] {
  const days: LocalDate[] = [];
  let day = dayOf(from);
  const last = dayOf(to);
  while (day && day <= last && days.length < limit) {
    days.push(day);
    day = addDays(day, 1);
  }
  return days;
}

/** The days a view shows around `anchor`: the month grid's whole weeks, the week, the day, or `agendaDays` from the anchor. */
export function visibleRange(view: CalendarView, anchor: LocalDate, weekStartsOn: number, agendaDays = 30): { from: LocalDate; to: LocalDate } {
  switch (view) {
    case 'month': {
      const from = startOfWeek(startOfMonth(anchor), weekStartsOn);
      const to = addDays(startOfWeek(endOfMonth(anchor), weekStartsOn), 6);
      return { from, to };
    }
    case 'week': {
      const from = startOfWeek(anchor, weekStartsOn);
      return { from, to: addDays(from, 6) };
    }
    case 'day':
      return { from: dayOf(anchor), to: dayOf(anchor) };
    case 'agenda':
    default:
      return { from: dayOf(anchor), to: addDays(anchor, Math.max(1, agendaDays) - 1) };
  }
}

/** The anchor after a toolbar step. */
export function navigate(view: CalendarView, anchor: LocalDate, action: 'PREV' | 'NEXT' | 'TODAY' | 'DATE', today: LocalDate, agendaDays = 30): LocalDate {
  if (action === 'TODAY') {
    return today;
  }
  if (action === 'DATE') {
    return anchor;
  }
  const sign = action === 'NEXT' ? 1 : -1;
  switch (view) {
    case 'month':
      return addMonths(anchor, sign);
    case 'week':
      return addDays(anchor, 7 * sign);
    case 'day':
      return addDays(anchor, sign);
    case 'agenda':
    default:
      return addDays(anchor, Math.max(1, agendaDays) * sign);
  }
}

/**
 * The department-local days a window touches: a night shift 19:00–07:00 touches its start day and the next; an end at exactly midnight does
 * not touch the day it starts; an empty or reversed window touches its start day only.
 */
export function touchedDays(start: LocalDateTime, end: LocalDateTime): LocalDate[] {
  const first = dayOf(start);
  if (!first) {
    return [];
  }
  const startMinutes = wallMinutes(start);
  const endMinutes = wallMinutes(end);
  if (!(endMinutes > startMinutes)) {
    return [first];
  }
  const lastMinute = fromWallMinutes(endMinutes - 1 / 60);
  return enumerateDays(first, dayOf(lastMinute), 62);
}

/** Hours between two wall-clock values (the UTC instants are preferred when a day crosses a daylight-saving change). */
export function wallHours(start: LocalDateTime, end: LocalDateTime): number {
  const minutes = wallMinutes(end) - wallMinutes(start);
  return Number.isFinite(minutes) && minutes > 0 ? minutes / 60 : 0;
}

/** Hours between two UTC instants (ISO text). */
export function instantHours(startUtc: string | null | undefined, endUtc: string | null | undefined): number {
  const start = Date.parse(ensureUtc(startUtc));
  const end = Date.parse(ensureUtc(endUtc));
  return Number.isFinite(start) && Number.isFinite(end) && end > start ? (end - start) / 3600000 : 0;
}

/** A UTC instant written without a zone (older API rows) gets its Z, so it is never read as device-local. */
export function ensureUtc(value: string | null | undefined): string {
  const text = (value ?? '').trim();
  if (!text) {
    return '';
  }
  return /([zZ]|[+-]\d{2}:?\d{2})$/.test(text) ? text : `${text}Z`;
}

/**
 * A UTC instant as department wall-clock text. Uses the IANA zone through Intl when it resolves; otherwise the fixed offset the server sent
 * (right for today, possibly an hour off across a daylight-saving change, never the device's zone).
 */
export function utcToLocal(valueUtc: string | null | undefined, ianaZone: string | null | undefined, fallbackOffsetMinutes = 0): LocalDateTime {
  const instant = Date.parse(ensureUtc(valueUtc));
  if (!Number.isFinite(instant)) {
    return '';
  }
  if (ianaZone) {
    try {
      const parts = new Intl.DateTimeFormat('en-US', {
        timeZone: ianaZone,
        hourCycle: 'h23',
        year: 'numeric',
        month: '2-digit',
        day: '2-digit',
        hour: '2-digit',
        minute: '2-digit',
        second: '2-digit',
      }).formatToParts(new Date(instant));
      const get = (type: string) => parts.find((part) => part.type === type)?.value ?? '00';
      const hour = get('hour') === '24' ? '00' : get('hour');
      return `${get('year')}-${get('month')}-${get('day')}T${hour}:${get('minute')}:${get('second')}`;
    } catch {
      // an unknown zone id falls through to the offset
    }
  }
  return fromWallMinutes(instant / 60000 + fallbackOffsetMinutes);
}

/**
 * A floating Date for the calendar library: its browser-local fields equal the department wall clock, so react-big-calendar draws the shift
 * where the department sees it whatever zone the browser is in. Never use it as an instant. (In the rare hour a browser zone skips for
 * daylight saving, that zone cannot show the wall time and the browser moves it forward an hour.)
 */
export function toFloating(value: LocalDateTime | LocalDate): Date {
  const parts = parseLocal(value);
  if (!parts) {
    return new Date(Number.NaN);
  }
  return new Date(parts.year, parts.month - 1, parts.day, parts.hour, parts.minute, parts.second, 0);
}

/** The wall-clock text of a floating Date (inverse of toFloating). */
export function fromFloating(date: Date): LocalDateTime {
  return `${pad(date.getFullYear(), 4)}-${pad(date.getMonth() + 1)}-${pad(date.getDate())}T${pad(date.getHours())}:${pad(date.getMinutes())}:${pad(date.getSeconds())}`;
}

/** The day key of a floating Date. */
export function floatingDay(date: Date): LocalDate {
  return dayOf(fromFloating(date));
}

/** A Date whose UTC fields are the wall clock: format it with timeZone 'UTC' and the device zone never shifts the label. */
export function wallDate(value: LocalDateTime | LocalDate): Date {
  return new Date(wallMinutes(value) * 60000);
}

export interface FormatOptions {
  locale?: string;
  hour12?: boolean;
}

function formatter(options: Intl.DateTimeFormatOptions, format: FormatOptions): Intl.DateTimeFormat {
  const locale = format.locale || undefined;
  try {
    return new Intl.DateTimeFormat(locale, { ...options, timeZone: 'UTC', ...(options.hour ? { hour12: format.hour12 } : {}) });
  } catch {
    return new Intl.DateTimeFormat('en-US', { ...options, timeZone: 'UTC' });
  }
}

export function formatDay(value: LocalDate | LocalDateTime, format: FormatOptions = {}, style: 'short' | 'long' = 'short'): string {
  if (!parseLocal(value)) {
    return '';
  }
  const options: Intl.DateTimeFormatOptions =
    style === 'long' ? { weekday: 'long', day: 'numeric', month: 'long', year: 'numeric' } : { weekday: 'short', day: 'numeric', month: 'short' };
  return formatter(options, format).format(wallDate(value));
}

export function formatTime(value: LocalDateTime, format: FormatOptions = {}): string {
  if (!parseLocal(value)) {
    return '';
  }
  return formatter({ hour: '2-digit', minute: '2-digit' }, format).format(wallDate(value));
}

/** "07:00 – 19:00", or with the end day when the window ends on a later day ("19:00 – Tue 8 Dec 07:00"). */
export function formatWindow(start: LocalDateTime, end: LocalDateTime, format: FormatOptions = {}, allDay = false, allDayText = 'All day'): string {
  if (allDay) {
    return allDayText;
  }
  const startText = formatTime(start, format);
  if (!parseLocal(end)) {
    return startText;
  }
  const endText = formatTime(end, format);
  const sameDay = dayOf(start) === dayOf(end) || (wallMinutes(end) - wallMinutes(dayOf(end)) === 0 && daysBetween(dayOf(start), dayOf(end)) === 1);
  return sameDay ? `${startText} – ${endText}` : `${startText} – ${formatDay(end, format)} ${endText}`;
}

/** Whether to say which zone the times are in: the department's offset now differs from the browser's. */
export function zoneDiffers(departmentOffsetMinutes: number, browserOffsetMinutes: number = -new Date().getTimezoneOffset()): boolean {
  return Number.isFinite(departmentOffsetMinutes) && Math.round(departmentOffsetMinutes) !== Math.round(browserOffsetMinutes);
}

/** "UTC−05:00" for an offset in minutes. */
export function offsetLabel(minutes: number): string {
  const sign = minutes < 0 ? '−' : '+';
  const value = Math.abs(Math.round(minutes));
  return `UTC${sign}${pad(Math.floor(value / 60))}:${pad(value % 60)}`;
}

// ---------------------------------------------------------------- colors

/** #rgb, #rrggbb or rgb(r, g, b) as [r, g, b] 0..255; null for anything else. */
export function parseColor(color: string | null | undefined): [number, number, number] | null {
  const text = (color ?? '').trim();
  let match = /^#?([0-9a-f]{3})$/i.exec(text);
  if (match) {
    const [r, g, b] = match[1].split('').map((c) => parseInt(c + c, 16));
    return [r, g, b];
  }
  match = /^#?([0-9a-f]{6})(?:[0-9a-f]{2})?$/i.exec(text);
  if (match) {
    return [parseInt(match[1].slice(0, 2), 16), parseInt(match[1].slice(2, 4), 16), parseInt(match[1].slice(4, 6), 16)];
  }
  match = /^rgba?\(\s*(\d{1,3})\s*,\s*(\d{1,3})\s*,\s*(\d{1,3})/i.exec(text);
  if (match) {
    return [Number(match[1]), Number(match[2]), Number(match[3])].map((v) => Math.min(255, v)) as [number, number, number];
  }
  return null;
}

/** WCAG relative luminance of an sRGB color. */
export function luminance([r, g, b]: [number, number, number]): number {
  const channel = (value: number) => {
    const c = value / 255;
    return c <= 0.03928 ? c / 12.92 : Math.pow((c + 0.055) / 1.055, 2.4);
  };
  return 0.2126 * channel(r) + 0.7152 * channel(g) + 0.0722 * channel(b);
}

export function contrastRatio(a: [number, number, number], b: [number, number, number]): number {
  const la = luminance(a);
  const lb = luminance(b);
  return (Math.max(la, lb) + 0.05) / (Math.min(la, lb) + 0.05);
}

export const DEFAULT_SHIFT_COLOR = '#1c84c6';

/** The shift color as #rrggbb (the default blue when it is missing or unreadable). */
export function normalizeColor(color: string | null | undefined, fallback = DEFAULT_SHIFT_COLOR): string {
  const rgb = parseColor(color) ?? parseColor(fallback) ?? [28, 132, 198];
  return `#${rgb.map((v) => v.toString(16).padStart(2, '0')).join('')}`;
}

/** Black or white text, whichever reads better on the shift color (WCAG contrast). */
export function contrastText(color: string | null | undefined): '#000000' | '#ffffff' {
  const rgb = parseColor(normalizeColor(color));
  if (!rgb) {
    return '#ffffff';
  }
  return contrastRatio(rgb, [0, 0, 0]) >= contrastRatio(rgb, [255, 255, 255]) ? '#000000' : '#ffffff';
}

// ---------------------------------------------------------------- urls

/** A route template from the page config with {id} filled (encoded). */
export function routeFor(template: string | null | undefined, id: string | number | null | undefined): string {
  if (!template || id === null || id === undefined || id === '') {
    return '';
  }
  return template.replace('{id}', encodeURIComponent(String(id)));
}

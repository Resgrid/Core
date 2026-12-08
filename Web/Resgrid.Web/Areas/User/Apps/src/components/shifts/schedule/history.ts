// My schedule history and removed days (shifts plan §5.3 "My schedule": history with paging; the classic Your shifts "removed" list).
// Pure: the server picks the days (MyHistory pages of 30 department-local days, MyRemoved by the shared RemovedShiftDays rule); this merges
// the pages the member loaded and orders what the page shows.

import type { RemovedDay, ScheduleDay } from './model';
import type { LocalDate } from './time';
import { wallHours } from './time';

export interface HistoryState {
  /** Every past day loaded so far, newest first. */
  days: ScheduleDay[];
  /** The oldest department-local date loaded (the From of the last page), or null before the first page. */
  oldest: LocalDate | null;
  /** The end to ask for next (the server's Older), or null when the oldest page kept is loaded. */
  older: LocalDate | null;
  /** How far back history reaches (days before today). */
  maxDaysBack: number;
}

export const EMPTY_HISTORY: HistoryState = { days: [], oldest: null, older: null, maxDaysBack: 0 };

const newestFirst = (a: ScheduleDay, b: ScheduleDay) =>
  a.Start < b.Start ? 1 : a.Start > b.Start ? -1 : a.Name.localeCompare(b.Name);

/**
 * Adds one page to the loaded history: a day already loaded is replaced by the page's copy (one entry per Key), the list stays newest
 * first, and the next end to ask for comes from the page (the oldest page has none).
 */
export function appendHistory(
  state: HistoryState,
  page: { From: LocalDate; Older: LocalDate | null; MaxDaysBack: number; Days: readonly ScheduleDay[] },
): HistoryState {
  const byKey = new Map<string, ScheduleDay>();
  for (const day of state.days) {
    byKey.set(day.Key, day);
  }
  for (const day of page.Days ?? []) {
    byKey.set(day.Key, day);
  }
  const oldest = state.oldest && state.oldest < page.From ? state.oldest : page.From;
  return {
    days: Array.from(byKey.values()).sort(newestFirst),
    oldest,
    older: page.Older ?? null,
    maxDaysBack: page.MaxDaysBack || state.maxDaysBack,
  };
}

/** The loaded history by department-local date, newest date first; within a date, the earliest start first. */
export function historyByDay(days: readonly ScheduleDay[]): Array<{ day: LocalDate; items: ScheduleDay[] }> {
  const map = new Map<LocalDate, ScheduleDay[]>();
  for (const item of days) {
    const list = map.get(item.LocalDay) ?? [];
    list.push(item);
    map.set(item.LocalDay, list);
  }
  return Array.from(map.entries())
    .sort(([a], [b]) => (a < b ? 1 : a > b ? -1 : 0))
    .map(([day, items]) => ({ day, items: items.slice().sort((a, b) => (a.Start < b.Start ? -1 : a.Start > b.Start ? 1 : 0)) }));
}

/** Hours on duty in the loaded history (on-duty days only; a day off on leave counts nothing), to one decimal. */
export function historyHours(days: readonly ScheduleDay[]): number {
  const total = days.filter((day) => day.MyState === 1).reduce((sum, day) => sum + Math.max(0, wallHours(day.Start, day.End)), 0);
  return Math.round(total * 10) / 10;
}

/**
 * How far back Upcoming reads so a tour that started on an earlier day and is still running is listed: a shift runs at most
 * 336 hours (14 days). The days feed selects by the day a shift starts, so without the look-back such a day is in neither
 * Upcoming (it started before today) nor History (it is not over).
 */
export const RUNNING_LOOKBACK_DAYS = 14;

/** Whether a shift day belongs in Upcoming: not over, and starting within the window or before it (still running). */
export function isUpcomingDay(day: Pick<ScheduleDay, 'IsOver' | 'LocalDay'>, to: LocalDate): boolean {
  return !day.IsOver && day.LocalDay <= to;
}

/** Removed and refused days in day order (past ones first, as the server sends them), one row per day. */
export function removedRows(days: readonly RemovedDay[]): RemovedDay[] {
  const seen = new Set<string>();
  return days
    .slice()
    .sort((a, b) => (a.Start < b.Start ? -1 : a.Start > b.Start ? 1 : a.Name.localeCompare(b.Name)))
    .filter((day) => {
      if (seen.has(day.Key)) {
        return false;
      }
      seen.add(day.Key);
      return true;
    });
}

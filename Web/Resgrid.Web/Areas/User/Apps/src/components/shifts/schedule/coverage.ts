// The coverage strip's model (shifts plan §5.3 Coverage, SM2): one cell per department-local day with how many shift days are filled, short or
// open, the people still needed, the caller's own days and the open coverage-alert shortfall (SM4). A shift day counts on the day it starts.
// Pure, so the board (agent W1) and the calendar share it and the tests run without a browser.

import type { FillState } from './model';
import { enumerateDays, type LocalDate } from './time';

/** The fields of a shift day the strip reads (ScheduleDay satisfies it). */
export interface CoverageSource {
  LocalDay: LocalDate;
  Fill: FillState;
  Needed: number;
  Mine?: boolean;
  AlertShortfall?: number;
  IsOver?: boolean;
}

export type CoverageLevel = 'none' | 'filled' | 'short' | 'open';

export interface CoverageDay {
  day: LocalDate;
  /** Shift days starting on the day. */
  total: number;
  filled: number;
  short: number;
  open: number;
  /** Days that ask for no roles (static shifts, shifts without minimums). */
  untracked: number;
  /** People still needed across the day's shift days. */
  needed: number;
  /** The caller's own shift days. */
  mine: number;
  /** Open coverage-alert shortfall (0 when the caller may not see coverage). */
  alerts: number;
  /** The worst state of the day: open beats short beats filled; none when nothing is tracked. */
  level: CoverageLevel;
}

export function emptyCoverageDay(day: LocalDate): CoverageDay {
  return { day, total: 0, filled: 0, short: 0, open: 0, untracked: 0, needed: 0, mine: 0, alerts: 0, level: 'none' };
}

/** One cell per day from `from` to `to` (inclusive), in order, whether or not a shift starts on it. */
export function summarizeCoverage(days: readonly CoverageSource[], from: LocalDate, to: LocalDate): CoverageDay[] {
  const cells = new Map<LocalDate, CoverageDay>();
  for (const day of enumerateDays(from, to, 120)) {
    cells.set(day, emptyCoverageDay(day));
  }

  for (const item of days) {
    const cell = cells.get(item.LocalDay);
    if (!cell) {
      continue;
    }
    cell.total += 1;
    cell.needed += Math.max(0, item.Needed || 0);
    cell.alerts += Math.max(0, item.AlertShortfall || 0);
    if (item.Mine) {
      cell.mine += 1;
    }
    switch (item.Fill) {
      case 'filled':
        cell.filled += 1;
        break;
      case 'short':
        cell.short += 1;
        break;
      case 'open':
        cell.open += 1;
        break;
      default:
        cell.untracked += 1;
        break;
    }
  }

  for (const cell of cells.values()) {
    cell.level = cell.open > 0 ? 'open' : cell.short > 0 ? 'short' : cell.filled > 0 ? 'filled' : 'none';
  }

  return Array.from(cells.values());
}

/** Totals over a strip (the summary line above it). */
export function coverageTotals(cells: readonly CoverageDay[]): { filled: number; short: number; open: number; needed: number; alerts: number } {
  return cells.reduce(
    (sum, cell) => ({
      filled: sum.filled + cell.filled,
      short: sum.short + cell.short,
      open: sum.open + cell.open,
      needed: sum.needed + cell.needed,
      alerts: sum.alerts + cell.alerts,
    }),
    { filled: 0, short: 0, open: 0, needed: 0, alerts: 0 },
  );
}

// Pure rules of the calendar filters and the sign-up board (shifts plan §5.3 Calendar and Sign-up board, SM2). No React, no fetch.

import type { ScheduleDay, ScheduleGroup } from './model';
import type { LocalDate } from './time';

export interface DayFilter {
  /** A shift id, "w:{WorkshiftId}" for a static shift, or '' for every shift. */
  shift: string;
  /** A group id, or '' for every group. */
  group: string;
  /** Only the caller's own days. */
  mineOnly: boolean;
}

export const NO_FILTER: DayFilter = { shift: '', group: '', mineOnly: false };

/** The calendar's filter: shift (or static shift), group, and the caller's own days. */
export function matchesFilter(day: ScheduleDay, filter: DayFilter): boolean {
  if (filter.shift) {
    if (filter.shift.startsWith('w:')) {
      if (day.Kind !== 2 || `w:${day.WorkshiftId}` !== filter.shift) {
        return false;
      }
    } else if (day.Kind === 2 || String(day.ShiftId) !== filter.shift) {
      return false;
    }
  }
  if (filter.group && !day.GroupIds.some((id) => String(id) === filter.group)) {
    return false;
  }
  if (filter.mineOnly && !day.Mine) {
    return false;
  }
  return true;
}

export type Eligibility = 'eligible' | 'role' | 'full' | 'none';

export interface GroupEligibility {
  group: ScheduleGroup;
  /** eligible: the group still needs a role the caller holds (or asks for no roles); role: it needs only roles the caller lacks; full: nothing needed. */
  state: Eligibility;
  /** The roles still needed that the caller lacks (for "Needs EMT"). */
  missingRoles: string[];
  /** The roles still needed that the caller holds. */
  matchingRoles: string[];
}

/** Whether the caller fits each group of a day: by role needs still open (the service re-checks on sign-up). */
export function groupEligibility(day: ScheduleDay, myRoleIds: readonly number[]): GroupEligibility[] {
  const mine = new Set(myRoleIds);
  return day.Groups.map((group) => {
    const open = group.Needs.filter((need) => need.Needed > 0);
    if (group.Required === 0 && open.length === 0) {
      return { group, state: 'eligible' as Eligibility, missingRoles: [], matchingRoles: [] };
    }
    if (open.length === 0) {
      return { group, state: 'full' as Eligibility, missingRoles: [], matchingRoles: [] };
    }
    const matching = open.filter((need) => mine.has(need.RoleId)).map((need) => need.Name);
    const missing = open.filter((need) => !mine.has(need.RoleId)).map((need) => need.Name);
    return { group, state: (matching.length > 0 ? 'eligible' : 'role') as Eligibility, missingRoles: missing, matchingRoles: matching };
  });
}

export interface BoardFilter {
  group: string;
  role: string;
  eligibleOnly: boolean;
  /** Keep days the caller is already on (to withdraw or see the state). */
  includeMine: boolean;
}

export const BOARD_DEFAULT: BoardFilter = { group: '', role: '', eligibleOnly: false, includeMine: true };

/**
 * Days for the sign-up board: shift days (not static) that are not over and either still need people, take sign-ups without minimums, have
 * a waitlist the caller could join, or are the caller's own; then the group, role and eligibility filters.
 */
export function boardDays(days: readonly ScheduleDay[], filter: BoardFilter, myRoleIds: readonly number[], waitlist: boolean): ScheduleDay[] {
  return days
    .filter((day) => day.Kind !== 2 && !day.IsOver)
    .filter((day) => {
      const mine = day.MyState === 1 || day.MyState === 2 || day.MyState === 4;
      if (mine) {
        return filter.includeMine;
      }
      if (!day.CanSignup) {
        return false;
      }
      return day.Needed > 0 || (day.Kind === 1 && day.Required === 0) || (waitlist && day.Required > 0);
    })
    .filter((day) => !filter.group || day.GroupIds.some((id) => String(id) === filter.group))
    .filter((day) => !filter.role || day.Groups.some((group) => group.Needs.some((need) => String(need.RoleId) === filter.role && need.Needed > 0)))
    .filter((day) => {
      if (!filter.eligibleOnly || day.Mine) {
        return true;
      }
      const groups = groupEligibility(day, myRoleIds);
      return groups.length === 0 ? day.Kind === 1 : groups.some((entry) => entry.state === 'eligible');
    })
    .slice()
    .sort((a, b) => (a.Start < b.Start ? -1 : a.Start > b.Start ? 1 : a.Name.localeCompare(b.Name)));
}

/** Days grouped by their department-local date, in order. */
export function byDay<T extends { LocalDay: LocalDate }>(days: readonly T[]): Array<{ day: LocalDate; items: T[] }> {
  const map = new Map<LocalDate, T[]>();
  for (const item of days) {
    const list = map.get(item.LocalDay) ?? [];
    list.push(item);
    map.set(item.LocalDay, list);
  }
  return Array.from(map.entries())
    .sort(([a], [b]) => (a < b ? -1 : a > b ? 1 : 0))
    .map(([day, items]) => ({ day, items }));
}

/** Roles that still have open seats on any of the days (the board's role filter). */
export function openRoles(days: readonly ScheduleDay[]): Array<{ id: string; name: string }> {
  const roles = new Map<string, string>();
  for (const day of days) {
    for (const group of day.Groups) {
      for (const need of group.Needs) {
        if (need.Needed > 0 && need.Name) {
          roles.set(String(need.RoleId), need.Name);
        }
      }
    }
  }
  return Array.from(roles.entries())
    .map(([id, name]) => ({ id, name }))
    .sort((a, b) => a.name.localeCompare(b.name));
}

/** The sign-up action a group offers the caller on a day. */
export type GroupAction = 'signup' | 'waitlist' | 'none';

export function groupAction(day: ScheduleDay, group: ScheduleGroup, waitlist: boolean): GroupAction {
  if (!day.CanSignup || day.Started) {
    return 'none';
  }
  if (group.Needed > 0 || group.Required === 0) {
    return 'signup';
  }
  return waitlist ? 'waitlist' : 'none';
}

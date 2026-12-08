// The coverage strip model and the sign-up board rules (shifts plan §5.3, SM2).
import assert from 'node:assert/strict';
import { test } from 'node:test';
import { coverageTotals, summarizeCoverage } from '../../src/components/shifts/schedule/coverage';
import { boardDays, BOARD_DEFAULT, byDay, groupAction, groupEligibility, matchesFilter, NO_FILTER, openRoles } from '../../src/components/shifts/schedule/board';
import type { ScheduleDay, ScheduleGroup } from '../../src/components/shifts/schedule/model';

const EMT = 7;
const MEDIC = 8;

function group(id: number, needs: Array<[number, string, number, number]>, waitlisted = 0): ScheduleGroup {
  const list = needs.map(([RoleId, Name, Required, Needed]) => ({ RoleId, Name, Required, Needed }));
  return {
    GroupId: id,
    Name: `Station ${id}`,
    Required: list.reduce((s, n) => s + n.Required, 0),
    Needed: list.reduce((s, n) => s + n.Needed, 0),
    Waitlisted: waitlisted,
    Needs: list,
  };
}

function day(overrides: Partial<ScheduleDay>): ScheduleDay {
  const groups = overrides.Groups ?? [];
  return {
    Key: `s:${overrides.ShiftDayId ?? 1}`,
    ShiftDayId: 1,
    ShiftId: 10,
    WorkshiftId: null,
    WorkshiftDayId: null,
    Name: 'A shift',
    Color: '#1c84c6',
    Kind: 1,
    LocalDay: '2026-12-07',
    Start: '2026-12-07T07:00:00',
    End: '2026-12-07T19:00:00',
    StartUtc: null,
    EndUtc: null,
    AllDay: false,
    Fill: 'none',
    Required: groups.reduce((s, g) => s + g.Required, 0),
    Needed: groups.reduce((s, g) => s + g.Needed, 0),
    OnDuty: 0,
    Waitlisted: 0,
    GroupIds: groups.map((g) => g.GroupId),
    Groups: groups,
    Mine: false,
    MyState: 0,
    MySignupId: null,
    MyWaitlistId: null,
    MyGroupId: null,
    MySource: null,
    RequireApproval: false,
    CanSignup: true,
    Started: false,
    IsOver: false,
    AlertShortfall: 0,
    ...overrides,
  };
}

test('the strip has one cell per day, counts a day where it starts, and takes the worst state', () => {
  const days = [
    day({ ShiftDayId: 1, LocalDay: '2026-12-07', Fill: 'filled' }),
    day({ ShiftDayId: 2, LocalDay: '2026-12-07', Fill: 'short', Needed: 2, Mine: true, AlertShortfall: 2 }),
    // A night shift starting on the 8th counts on the 8th only.
    day({ ShiftDayId: 3, LocalDay: '2026-12-08', Start: '2026-12-08T19:00:00', End: '2026-12-09T07:00:00', Fill: 'open', Needed: 4 }),
    day({ ShiftDayId: 4, LocalDay: '2026-12-09', Fill: 'none', Kind: 2 }),
    day({ ShiftDayId: 5, LocalDay: '2026-12-20', Fill: 'open', Needed: 1 }),
  ];
  const cells = summarizeCoverage(days, '2026-12-07', '2026-12-10');
  assert.deepEqual(cells.map((c) => c.day), ['2026-12-07', '2026-12-08', '2026-12-09', '2026-12-10']);
  assert.deepEqual(
    cells.map((c) => [c.level, c.total, c.filled, c.short, c.open, c.untracked, c.needed, c.mine, c.alerts]),
    [
      ['short', 2, 1, 1, 0, 0, 2, 1, 2],
      ['open', 1, 0, 0, 1, 0, 4, 0, 0],
      ['none', 1, 0, 0, 0, 1, 0, 0, 0],
      ['none', 0, 0, 0, 0, 0, 0, 0, 0],
    ],
  );
  assert.deepEqual(coverageTotals(cells), { filled: 1, short: 1, open: 1, needed: 6, alerts: 2 });
});

test('calendar filters: shift, static shift, group and my days', () => {
  const crew = day({ Kind: 2, ShiftId: null, WorkshiftId: 'abc', Key: 'w:1' });
  const signup = day({ ShiftId: 10, Groups: [group(3, [[EMT, 'EMT', 2, 1]])], Mine: true });
  assert.equal(matchesFilter(signup, NO_FILTER), true);
  assert.equal(matchesFilter(signup, { ...NO_FILTER, shift: '10' }), true);
  assert.equal(matchesFilter(signup, { ...NO_FILTER, shift: '11' }), false);
  assert.equal(matchesFilter(crew, { ...NO_FILTER, shift: 'w:abc' }), true);
  assert.equal(matchesFilter(signup, { ...NO_FILTER, shift: 'w:abc' }), false);
  assert.equal(matchesFilter(crew, { ...NO_FILTER, shift: '10' }), false);
  assert.equal(matchesFilter(signup, { ...NO_FILTER, group: '3' }), true);
  assert.equal(matchesFilter(signup, { ...NO_FILTER, group: '4' }), false);
  assert.equal(matchesFilter(crew, { ...NO_FILTER, mineOnly: true }), false);
  assert.equal(matchesFilter(signup, { ...NO_FILTER, mineOnly: true }), true);
});

test('eligibility explains itself by the roles still needed', () => {
  const d = day({
    Groups: [group(1, [[EMT, 'EMT', 2, 1], [MEDIC, 'Paramedic', 1, 1]]), group(2, [[MEDIC, 'Paramedic', 1, 1]]), group(3, [[EMT, 'EMT', 1, 0]]), group(4, [])],
  });
  const result = groupEligibility(d, [EMT]);
  assert.deepEqual(
    result.map((r) => [r.group.GroupId, r.state, r.matchingRoles, r.missingRoles]),
    [
      [1, 'eligible', ['EMT'], ['Paramedic']],
      [2, 'role', [], ['Paramedic']],
      [3, 'full', [], []],
      [4, 'eligible', [], []],
    ],
  );
});

test('the board lists open days and the caller’s own, never static or finished days', () => {
  const open = day({ ShiftDayId: 1, Start: '2026-12-08T07:00:00', LocalDay: '2026-12-08', Groups: [group(1, [[EMT, 'EMT', 2, 2]])], Fill: 'open' });
  const full = day({ ShiftDayId: 2, Groups: [group(1, [[EMT, 'EMT', 2, 0]])], Fill: 'filled' });
  const mine = day({ ShiftDayId: 3, Groups: [group(1, [[EMT, 'EMT', 2, 0]])], Fill: 'filled', Mine: true, MyState: 2, CanSignup: false });
  const over = day({ ShiftDayId: 4, IsOver: true, Groups: [group(1, [[EMT, 'EMT', 2, 2]])] });
  const crew = day({ ShiftDayId: 5, Kind: 2 });
  const freeSignup = day({ ShiftDayId: 6, Kind: 1, Groups: [], Start: '2026-12-06T07:00:00' });
  const assigned = day({ ShiftDayId: 7, Kind: 0, Groups: [] });
  const medicOnly = day({ ShiftDayId: 8, Groups: [group(2, [[MEDIC, 'Paramedic', 1, 1]])], Fill: 'open' });

  const all = [open, full, mine, over, crew, freeSignup, assigned, medicOnly];
  assert.deepEqual(boardDays(all, BOARD_DEFAULT, [EMT], false).map((d) => d.ShiftDayId), [6, 3, 8, 1]);
  // With a waitlist, a full day can be joined.
  assert.deepEqual(boardDays(all, BOARD_DEFAULT, [EMT], true).map((d) => d.ShiftDayId), [6, 2, 3, 8, 1]);
  assert.deepEqual(boardDays(all, { ...BOARD_DEFAULT, eligibleOnly: true }, [EMT], false).map((d) => d.ShiftDayId), [6, 3, 1]);
  assert.deepEqual(boardDays(all, { ...BOARD_DEFAULT, role: String(MEDIC) }, [EMT], false).map((d) => d.ShiftDayId), [8]);
  assert.deepEqual(boardDays(all, { ...BOARD_DEFAULT, includeMine: false }, [EMT], false).map((d) => d.ShiftDayId), [6, 8, 1]);
  assert.deepEqual(openRoles(all).map((r) => r.name), ['EMT', 'Paramedic']);
});

test('group actions: sign up while seats are open, waitlist when full, nothing once started', () => {
  const g = group(1, [[EMT, 'EMT', 2, 0]]);
  const openGroup = group(1, [[EMT, 'EMT', 2, 1]]);
  assert.equal(groupAction(day({ Groups: [openGroup] }), openGroup, false), 'signup');
  assert.equal(groupAction(day({ Groups: [g] }), g, true), 'waitlist');
  assert.equal(groupAction(day({ Groups: [g] }), g, false), 'none');
  assert.equal(groupAction(day({ Groups: [openGroup], Started: true }), openGroup, true), 'none');
  assert.equal(groupAction(day({ Groups: [openGroup], CanSignup: false }), openGroup, true), 'none');
});

test('days group by their department-local date in order', () => {
  const grouped = byDay([day({ LocalDay: '2026-12-09' }), day({ LocalDay: '2026-12-07' }), day({ LocalDay: '2026-12-09' })]);
  assert.deepEqual(grouped.map((g) => [g.day, g.items.length]), [['2026-12-07', 1], ['2026-12-09', 2]]);
});

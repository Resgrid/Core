// My schedule history pages and removed days (shifts plan §5.3 "My schedule": history with paging; the classic Your shifts removed list).
import assert from 'node:assert/strict';
import { test } from 'node:test';
import { appendHistory, EMPTY_HISTORY, historyByDay, historyHours, isUpcomingDay, removedRows, RUNNING_LOOKBACK_DAYS } from '../../src/components/shifts/schedule/history';
import type { RemovedDay, ScheduleDay } from '../../src/components/shifts/schedule/model';

function day(key: string, localDay: string, start: string, end: string, myState: ScheduleDay['MyState'] = 1, name = 'A shift'): ScheduleDay {
  return {
    Key: key,
    ShiftDayId: Number(key.slice(2)) || null,
    ShiftId: 10,
    WorkshiftId: null,
    WorkshiftDayId: null,
    Name: name,
    Color: '#1c84c6',
    Kind: 0,
    LocalDay: localDay,
    Start: start,
    End: end,
    StartUtc: null,
    EndUtc: null,
    AllDay: false,
    Fill: 'none',
    Required: 0,
    Needed: 0,
    OnDuty: 1,
    Waitlisted: 0,
    GroupIds: [],
    Groups: [],
    Mine: true,
    MyState: myState,
    MySignupId: null,
    MyWaitlistId: null,
    MyGroupId: null,
    MySource: 0,
    RequireApproval: false,
    CanSignup: false,
    Started: true,
    IsOver: true,
    AlertShortfall: 0,
  };
}

test('the first page starts the history and names the next older end', () => {
  const page = {
    From: '2026-11-09',
    To: '2026-12-08',
    Older: '2026-11-08',
    MaxDaysBack: 365,
    Days: [day('s:1', '2026-11-20', '2026-11-20T07:00:00', '2026-11-20T19:00:00'), day('s:2', '2026-12-05', '2026-12-05T07:00:00', '2026-12-05T19:00:00')],
  };
  const state = appendHistory(EMPTY_HISTORY, page);
  assert.equal(state.oldest, '2026-11-09');
  assert.equal(state.older, '2026-11-08');
  assert.equal(state.maxDaysBack, 365);
  assert.deepEqual(
    state.days.map((d) => d.Key),
    ['s:2', 's:1'],
    'newest first',
  );
});

test('an older page appends below, keeps one entry per day and stops at the oldest page', () => {
  let state = appendHistory(EMPTY_HISTORY, {
    From: '2026-11-09',
    To: '2026-12-08',
    Older: '2026-11-08',
    MaxDaysBack: 365,
    Days: [day('s:2', '2026-11-10', '2026-11-10T07:00:00', '2026-11-10T19:00:00')],
  });
  state = appendHistory(state, {
    From: '2026-10-10',
    To: '2026-11-08',
    Older: null,
    MaxDaysBack: 365,
    // A night shift of the 8th that ends on the 9th belongs to the 8th: it is on the older page only. A repeated key is kept once.
    Days: [
      day('s:3', '2026-11-08', '2026-11-08T19:00:00', '2026-11-09T07:00:00'),
      day('s:2', '2026-11-10', '2026-11-10T07:00:00', '2026-11-10T19:00:00', 5),
      day('s:4', '2026-10-10', '2026-10-10T07:00:00', '2026-10-10T19:00:00'),
    ],
  });
  assert.equal(state.oldest, '2026-10-10');
  assert.equal(state.older, null, 'no Older button after the oldest page');
  assert.deepEqual(
    state.days.map((d) => d.Key),
    ['s:2', 's:3', 's:4'],
  );
  assert.equal(state.days[0].MyState, 5, 'the later copy of a day wins');
});

test('a first page again (retry or reload) replaces what was loaded', () => {
  const loaded = appendHistory(EMPTY_HISTORY, { From: '2026-10-10', To: '2026-11-08', Older: null, MaxDaysBack: 365, Days: [day('s:9', '2026-10-12', '2026-10-12T07:00:00', '2026-10-12T19:00:00')] });
  const fresh = appendHistory(EMPTY_HISTORY, { From: '2026-11-09', To: '2026-12-08', Older: '2026-11-08', MaxDaysBack: 365, Days: [] });
  assert.equal(loaded.days.length, 1);
  assert.equal(fresh.days.length, 0);
  assert.equal(fresh.oldest, '2026-11-09');
});

test('history groups by department-local date, newest date first, earliest start first within a date', () => {
  const groups = historyByDay([
    day('s:1', '2026-12-01', '2026-12-01T19:00:00', '2026-12-02T07:00:00'),
    day('s:2', '2026-12-03', '2026-12-03T07:00:00', '2026-12-03T19:00:00'),
    day('s:3', '2026-12-01', '2026-12-01T07:00:00', '2026-12-01T19:00:00'),
  ]);
  assert.deepEqual(
    groups.map((g) => g.day),
    ['2026-12-03', '2026-12-01'],
  );
  assert.deepEqual(
    groups[1].items.map((d) => d.Key),
    ['s:3', 's:1'],
    'the night shift stays on the date it started',
  );
});

test('history hours count on-duty days only, on wall-clock time (a DST night is still 12 hours of wall clock)', () => {
  const hours = historyHours([
    day('s:1', '2026-11-01', '2026-11-01T19:00:00', '2026-11-02T07:00:00'),
    day('s:2', '2026-11-03', '2026-11-03T07:00:00', '2026-11-03T15:30:00'),
    day('s:3', '2026-11-04', '2026-11-04T07:00:00', '2026-11-04T19:00:00', 5),
  ]);
  assert.equal(hours, 20.5);
});

function removed(key: string, start: string, isRemoval: boolean, signupId = 1): RemovedDay {
  return {
    Key: key,
    ShiftDayId: Number(key.slice(2)),
    ShiftId: 10,
    ShiftSignupId: signupId,
    Name: 'Night medic',
    Color: null,
    LocalDay: start.slice(0, 10),
    Start: start,
    End: start,
    AllDay: false,
    GroupId: null,
    GroupName: '',
    Removed: isRemoval,
    Note: '',
    IsOver: false,
  };
}

test('removed days list in day order, one row per day', () => {
  const rows = removedRows([
    removed('s:5', '2026-12-20T07:00:00', true),
    removed('s:4', '2026-12-02T07:00:00', false),
    removed('s:5', '2026-12-20T07:00:00', true, 2),
  ]);
  assert.deepEqual(
    rows.map((r) => r.Key),
    ['s:4', 's:5'],
  );
  assert.equal(rows[1].Removed, true);
});

test('Upcoming keeps a tour that started on an earlier day and is still running, and drops ended days', () => {
  const to = '2026-12-21';
  const running = { ...day('s:6', '2026-12-07', '2026-12-07T07:00:00', '2026-12-09T07:00:00'), IsOver: false };
  const ended = day('s:7', '2026-12-07', '2026-12-07T07:00:00', '2026-12-07T19:00:00');
  const later = { ...day('s:8', '2026-12-10', '2026-12-10T07:00:00', '2026-12-10T19:00:00'), IsOver: false };
  const beyond = { ...day('s:9', '2026-12-22', '2026-12-22T07:00:00', '2026-12-22T19:00:00'), IsOver: false };
  assert.equal(isUpcomingDay(running, to), true);
  assert.equal(isUpcomingDay(ended, to), false);
  assert.equal(isUpcomingDay(later, to), true);
  assert.equal(isUpcomingDay(beyond, to), false);
  // A shift runs at most 336 hours, so the read reaches 14 days back.
  assert.equal(RUNNING_LOOKBACK_DAYS * 24, 336);
});

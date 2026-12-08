// Department-local date helpers of the Shifts workspace pages (SF-17: never device-local). Run:
//   node --test --experimental-strip-types --import ./tests/schedule/resolve-ts.mjs tests/schedule/*.test.ts   (from Apps)
// or through Tests/Resgrid.Tests/Web/shift-schedule-logic.test.cjs (BrowserScriptTests in dotnet test).
import assert from 'node:assert/strict';
import { test } from 'node:test';
import {
  addDays,
  addMonths,
  contrastText,
  dayOf,
  daysBetween,
  endOfMonth,
  ensureUtc,
  enumerateDays,
  formatDay,
  formatTime,
  formatWindow,
  fromFloating,
  instantHours,
  navigate,
  normalizeColor,
  offsetLabel,
  parseLocal,
  routeFor,
  startOfWeek,
  toFloating,
  touchedDays,
  utcToLocal,
  visibleRange,
  wallHours,
  weekday,
  zoneDiffers,
} from '../../src/components/shifts/schedule/time';

test('wall-clock strings parse without a zone and reject nonsense', () => {
  assert.deepEqual(parseLocal('2026-12-07T19:30:15'), { year: 2026, month: 12, day: 7, hour: 19, minute: 30, second: 15 });
  assert.deepEqual(parseLocal('2026-12-07'), { year: 2026, month: 12, day: 7, hour: 0, minute: 0, second: 0 });
  // A trailing offset is ignored: the value is already department-local.
  assert.equal(parseLocal('2026-12-07T19:30:00-05:00')?.hour, 19);
  assert.equal(parseLocal('2026-13-07'), null);
  assert.equal(parseLocal('12/07/2026'), null);
  assert.equal(parseLocal(''), null);
  assert.equal(parseLocal(null), null);
});

test('calendar arithmetic crosses months, years and daylight-saving days without drifting', () => {
  assert.equal(addDays('2026-12-31', 1), '2027-01-01');
  assert.equal(addDays('2026-03-01', -1), '2026-02-28');
  assert.equal(addDays('2028-03-01', -1), '2028-02-29');
  // US spring forward (8 Mar 2026) and EU fall back (25 Oct 2026): a day is a day whatever the device zone.
  assert.equal(addDays('2026-03-07', 2), '2026-03-09');
  assert.equal(addDays('2026-10-24', 2), '2026-10-26');
  assert.equal(addMonths('2026-01-31', 1), '2026-02-28');
  assert.equal(addMonths('2026-12-15', 1), '2027-01-15');
  assert.equal(endOfMonth('2026-02-10'), '2026-02-28');
  assert.equal(daysBetween('2026-12-07', '2027-01-06'), 30);
  assert.equal(weekday('2026-12-07'), 1); // a Monday
  assert.deepEqual(enumerateDays('2026-12-30', '2027-01-02'), ['2026-12-30', '2026-12-31', '2027-01-01', '2027-01-02']);
  assert.deepEqual(enumerateDays('2027-01-02', '2026-12-30'), []);
});

test('week start follows the locale (Sunday, Monday, Saturday)', () => {
  assert.equal(startOfWeek('2026-12-09', 0), '2026-12-06');
  assert.equal(startOfWeek('2026-12-09', 1), '2026-12-07');
  assert.equal(startOfWeek('2026-12-09', 6), '2026-12-05');
  assert.equal(startOfWeek('2026-12-06', 1), '2026-11-30');
});

test('visible ranges cover the month grid, the week, the day and the agenda', () => {
  // December 2026 starts on a Tuesday and ends on a Thursday.
  assert.deepEqual(visibleRange('month', '2026-12-15', 0), { from: '2026-11-29', to: '2027-01-02' });
  assert.deepEqual(visibleRange('month', '2026-12-15', 1), { from: '2026-11-30', to: '2027-01-03' });
  assert.deepEqual(visibleRange('week', '2026-12-10', 1), { from: '2026-12-07', to: '2026-12-13' });
  assert.deepEqual(visibleRange('day', '2026-12-10', 1), { from: '2026-12-10', to: '2026-12-10' });
  assert.deepEqual(visibleRange('agenda', '2026-12-10', 1, 30), { from: '2026-12-10', to: '2027-01-08' });
  // Every month view fits the feed's 62-day cap.
  for (let month = 0; month < 24; month++) {
    const { from, to } = visibleRange('month', addMonths('2026-01-15', month), 1);
    assert.ok(daysBetween(from, to) + 1 <= 42, `${from}..${to}`);
  }
});

test('toolbar steps move by the view', () => {
  assert.equal(navigate('month', '2026-12-15', 'NEXT', '2026-12-07'), '2027-01-15');
  assert.equal(navigate('week', '2026-12-15', 'PREV', '2026-12-07'), '2026-12-08');
  assert.equal(navigate('day', '2026-12-31', 'NEXT', '2026-12-07'), '2027-01-01');
  assert.equal(navigate('agenda', '2026-12-15', 'NEXT', '2026-12-07', 30), '2027-01-14');
  assert.equal(navigate('month', '2026-12-15', 'TODAY', '2026-12-07'), '2026-12-07');
});

test('a night shift touches its start day and the next; midnight ends touch only the start day', () => {
  assert.deepEqual(touchedDays('2026-12-07T19:00:00', '2026-12-08T07:00:00'), ['2026-12-07', '2026-12-08']);
  assert.deepEqual(touchedDays('2026-12-07T07:00:00', '2026-12-08T00:00:00'), ['2026-12-07']);
  assert.deepEqual(touchedDays('2026-12-07T08:00:00', '2026-12-10T08:00:00'), ['2026-12-07', '2026-12-08', '2026-12-09', '2026-12-10']);
  assert.deepEqual(touchedDays('2026-12-07T08:00:00', '2026-12-07T08:00:00'), ['2026-12-07']);
  assert.deepEqual(touchedDays('2026-12-31T22:00:00', '2027-01-01T06:00:00'), ['2026-12-31', '2027-01-01']);
  assert.equal(wallHours('2026-12-07T19:00:00', '2026-12-08T07:00:00'), 12);
});

test('UTC instants become department wall clock through the IANA zone, never the device zone', () => {
  // 00:30 UTC on 8 Dec is 19:30 on 7 Dec in New York and 01:30 on 8 Dec in Berlin.
  assert.equal(utcToLocal('2026-12-08T00:30:00Z', 'America/New_York'), '2026-12-07T19:30:00');
  assert.equal(utcToLocal('2026-12-08T00:30:00Z', 'Europe/Berlin'), '2026-12-08T01:30:00');
  // Zone-less instants from older API rows are UTC.
  assert.equal(ensureUtc('2026-12-08T00:30:00'), '2026-12-08T00:30:00Z');
  assert.equal(ensureUtc('2026-12-08T00:30:00+01:00'), '2026-12-08T00:30:00+01:00');
  assert.equal(utcToLocal('2026-12-08T00:30:00', 'America/New_York'), '2026-12-07T19:30:00');
  // Daylight saving: the same UTC hour is 08:00 in July and 07:00 in December in New York.
  assert.equal(utcToLocal('2026-07-01T12:00:00Z', 'America/New_York'), '2026-07-01T08:00:00');
  assert.equal(utcToLocal('2026-12-01T12:00:00Z', 'America/New_York'), '2026-12-01T07:00:00');
  // An unknown zone falls back to the department offset the server sent.
  assert.equal(utcToLocal('2026-12-08T00:30:00Z', 'Not/AZone', -300), '2026-12-07T19:30:00');
  assert.equal(utcToLocal('', 'America/New_York'), '');
  // Elapsed hours come from instants: the fall-back night is 13 hours long.
  assert.equal(instantHours('2026-11-01T23:00:00Z', '2026-11-02T12:00:00Z'), 13);
});

test('floating dates keep the wall clock in the browser fields', () => {
  const floating = toFloating('2026-03-08T19:00:00');
  assert.equal(floating.getHours(), 19);
  assert.equal(floating.getDate(), 8);
  assert.equal(fromFloating(floating), '2026-03-08T19:00:00');
  assert.equal(dayOf(fromFloating(toFloating('2026-12-31'))), '2026-12-31');
  assert.ok(Number.isNaN(toFloating('nope').getTime()));
});

test('labels are formatted from the wall clock, so the device zone cannot move them', () => {
  const original = process.env.TZ;
  try {
    for (const zone of ['UTC', 'America/Los_Angeles', 'Asia/Tokyo']) {
      process.env.TZ = zone;
      assert.equal(formatTime('2026-12-07T19:05:00', { locale: 'en-GB', hour12: false }), '19:05');
      assert.equal(formatDay('2026-12-07', { locale: 'en-GB' }), 'Mon 7 Dec');
    }
  } finally {
    process.env.TZ = original;
  }
  assert.equal(formatWindow('2026-12-07T07:00:00', '2026-12-07T19:00:00', { locale: 'en-GB', hour12: false }), '07:00 – 19:00');
  assert.equal(formatWindow('2026-12-07T07:00:00', '2026-12-08T00:00:00', { locale: 'en-GB', hour12: false }), '07:00 – 00:00');
  assert.equal(formatWindow('2026-12-07T19:00:00', '2026-12-08T07:00:00', { locale: 'en-GB', hour12: false }), '19:00 – Tue 8 Dec 07:00');
  assert.equal(formatWindow('2026-12-07', '2026-12-08', {}, true, 'All day'), 'All day');
});

test('the zone note shows only when the offsets differ', () => {
  assert.equal(zoneDiffers(-300, -300), false);
  assert.equal(zoneDiffers(-300, 60), true);
  assert.equal(offsetLabel(-300), 'UTC−05:00');
  assert.equal(offsetLabel(330), 'UTC+05:30');
});

test('shift colors get readable text and a safe fallback', () => {
  assert.equal(contrastText('#ffff00'), '#000000');
  assert.equal(contrastText('#000080'), '#ffffff');
  // Mid blue reads better with black (5.0:1) than with white (4.2:1).
  assert.equal(contrastText('#1c84c6'), '#000000');
  assert.equal(contrastText('#2f4050'), '#ffffff');
  assert.equal(contrastText('#f8ac59'), '#000000');
  assert.equal(normalizeColor('#abc'), '#aabbcc');
  assert.equal(normalizeColor('rgb(28, 132, 198)'), '#1c84c6');
  assert.equal(normalizeColor('not a color'), '#1c84c6');
  assert.equal(normalizeColor(null), '#1c84c6');
});

test('route templates fill and encode the id', () => {
  assert.equal(routeFor('/User/Shifts/ViewShift?shiftDayId={id}', 42), '/User/Shifts/ViewShift?shiftDayId=42');
  assert.equal(routeFor('/User/Workshifts/ViewDay?dayId={id}', 'a b/c'), '/User/Workshifts/ViewDay?dayId=a%20b%2Fc');
  assert.equal(routeFor('', 42), '');
  assert.equal(routeFor('/x/{id}', null), '');
});

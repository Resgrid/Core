// Scope by shift type (Omni contract check, handover-smOV): "From this day on" only on an assigned shift, on the board's
// assign / move / remove flows and in the bulk / template dialogs; roster-change error codes as board text.
// Run: node --test --experimental-strip-types tests/board/*.test.ts
import { test } from 'node:test';
import assert from 'node:assert/strict';
import {
  allowsFromThisDayOn,
  boardReducer,
  changeShiftId,
  initialBoardState,
  requestFor,
  scopesFor,
  type BoardAction,
  type BoardState,
  type PendingChange,
} from '../../src/components/shifts/board/boardReducer.ts';
import { RosterScopes, bulkRequest, defaultBulkForm, oneTimeOnly, permanentAllowed } from '../../src/components/shifts/roster-changes/rosterChanges.ts';
import { DEFAULT_STRINGS, errorText } from '../../src/components/shifts/board/strings.ts';
import { boardData } from './fixture.ts';

function run(state: BoardState, ...actions: BoardAction[]): BoardState {
  return actions.reduce(boardReducer, state);
}

/** The fixture board with its shift as a sign-up shift (AssignmentType 1). */
function signupData() {
  const data = boardData();
  data.Shifts[0].AssignmentType = 1;
  data.ShiftOptions = data.ShiftOptions.map((o) => ({ ...o, AssignmentType: 1 }));
  return data;
}

function loadedWith(data: ReturnType<typeof boardData>): BoardState {
  return run(initialBoardState('2026-12-07', 'day'), { type: 'loading' }, { type: 'loaded', data });
}

const assign: PendingChange = {
  kind: 'assign',
  name: 'Erin',
  status: 'scope',
  scope: 0,
  reason: '',
  groupId: 10,
  isUndo: false,
  assign: { ShiftDayId: 501, UserId: 'u5', GroupId: 10, Scope: 0 },
};

test('scopes: an assigned shift offers both, a sign-up shift and a seat this day only', () => {
  const assigned = boardData();
  assert.equal(changeShiftId(assigned, assign), 1);
  assert.equal(allowsFromThisDayOn(assigned, 1), true);
  assert.deepEqual(scopesFor(assigned, assign), [0, 1]);

  const signup = signupData();
  assert.equal(allowsFromThisDayOn(signup, 1), false);
  assert.deepEqual(scopesFor(signup, assign), [0]);

  const seat: PendingChange = { ...assign, kind: 'seat', assign: undefined, seat: { ShiftDayId: 501, ShiftPositionId: 900, UserId: 'u5' } };
  assert.deepEqual(scopesFor(assigned, seat), [0]);
});

test('scopes: an unknown shift or type is this day only (as Omni); the type falls back to the shift options', () => {
  const data = boardData();
  assert.equal(allowsFromThisDayOn(data, 0), false);
  assert.equal(allowsFromThisDayOn(data, 99), false);
  assert.equal(allowsFromThisDayOn(null, 1), false);
  assert.deepEqual(scopesFor(data, { ...assign, assign: { ...assign.assign!, ShiftDayId: 999 } }), [0]);

  // a shift with no days on the board: its option carries the type
  const options = { Shifts: [], ShiftOptions: [{ ShiftId: 7, Name: 'B', Color: null, AssignmentType: 0 }, { ShiftId: 8, Name: 'S', Color: null, AssignmentType: 1 }] };
  assert.equal(allowsFromThisDayOn(options, 7), true);
  assert.equal(allowsFromThisDayOn(options, 8), false);
  // an older server leaves the type out
  assert.equal(allowsFromThisDayOn({ Shifts: [], ShiftOptions: [{ ShiftId: 7, Name: 'B', Color: null }] }, 7), false);
});

test('scopeChosen: "From this day on" on a sign-up shift is sent as this day only (assign, move, remove)', () => {
  // assign from the pool
  let state = run(loadedWith(signupData()), { type: 'pick', userId: 'u5', shiftDayId: null, groupId: null }, { type: 'drop', row: 0, col: 0, item: 0 }, { type: 'scopeChosen', scope: 1 });
  assert.equal(state.pending?.kind, 'assign');
  assert.equal(state.pending?.scope, 0);
  assert.equal((requestFor(state.pending!).body as { Scope: number }).Scope, 0);

  // move to the other group
  state = run(loadedWith(signupData()), { type: 'focusCell', row: 0, col: 0, item: 2 }, { type: 'pickAtCursor' }, { type: 'drop', row: 0, col: 1, item: 0 }, { type: 'scopeChosen', scope: 1 });
  assert.equal(state.pending?.kind, 'move');
  assert.equal((requestFor(state.pending!).body as { Scope: number }).Scope, 0);

  // remove
  state = run(loadedWith(signupData()), { type: 'focusCell', row: 0, col: 0, item: 2 }, { type: 'requestRemove' }, { type: 'scopeChosen', scope: 1 });
  assert.equal(state.pending?.kind, 'remove');
  assert.equal((requestFor(state.pending!).body as { Scope: number }).Scope, 0);

  // an assigned shift keeps the choice
  state = run(loadedWith(boardData()), { type: 'focusCell', row: 0, col: 0, item: 2 }, { type: 'requestRemove' }, { type: 'scopeChosen', scope: 1 });
  assert.equal((requestFor(state.pending!).body as { Scope: number }).Scope, 1);
});

test('roster change dialogs: permanent only on an assigned shift; a permanent form becomes one-time', () => {
  assert.equal(permanentAllowed(boardData(), 1), true);
  assert.equal(permanentAllowed(signupData(), 1), false);
  assert.equal(permanentAllowed(boardData(), 0), false);
  assert.equal(permanentAllowed(boardData(), undefined), false);
  assert.equal(permanentAllowed(null, 1), false);

  const permanent = { ...defaultBulkForm('2026-12-07', 1), scope: RosterScopes.FromThisDayOn, to: '' };
  assert.equal(oneTimeOnly(permanent, true), permanent);
  const once = oneTimeOnly(permanent, false);
  assert.equal(once.scope, RosterScopes.DayOnly);
  assert.equal(once.to, '2026-12-07');
  assert.deepEqual(bulkRequest(once).Dates, ['2026-12-07']);
  assert.equal(bulkRequest(once).Scope, RosterScopes.DayOnly);
  // a valid end day is kept
  assert.equal(oneTimeOnly({ ...permanent, to: '2026-12-09' }, false).to, '2026-12-09');
  // already one-time: unchanged
  const oneTime = defaultBulkForm('2026-12-07', 1);
  assert.equal(oneTimeOnly(oneTime, false), oneTime);
});

test('errors: roster-change codes have board text, never the generic "could not be made (code)"', () => {
  for (const code of ['not_assigned_shift', 'already_on', 'not_on', 'not_member', 'no_shift_day', 'failed', 'too_many']) {
    const text = errorText(null, 'Board', code);
    assert.notEqual(text, DEFAULT_STRINGS['Board.ErrorGeneric'].replace('{0}', code), code);
    assert.ok(!text.includes(code), code);
  }
  assert.equal(errorText(null, 'Board', 'not_assigned_shift'), DEFAULT_STRINGS['Board.Error.not_assigned_shift']);
  // server strings win over the defaults
  assert.equal(errorText({ 'Board.Error.already_on': 'X' }, 'Board', 'already_on'), 'X');
  assert.equal(errorText({ 'Board.Rc.Reason.not_member': 'Y' }, 'Board', 'not_member'), 'Y');
  // an unknown code still says which
  assert.equal(errorText(null, 'Board', 'zzz'), DEFAULT_STRINGS['Board.ErrorGeneric'].replace('{0}', 'zzz'));
  // the editor does not borrow roster reasons
  assert.equal(errorText(null, 'Editor', 'not_member'), DEFAULT_STRINGS['Editor.ErrorGeneric'].replace('{0}', 'not_member'));
});

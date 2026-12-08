// Roster board reducer (Shifts SM2). Run: node --test --experimental-strip-types tests/board/*.test.ts
import { test } from 'node:test';
import assert from 'node:assert/strict';
import {
  addDays,
  boardReducer,
  buildGrid,
  cellAt,
  changeFor,
  clampCursor,
  filterPool,
  initialBoardState,
  inverseOf,
  memberMatchesTile,
  moveCursor,
  rangeFor,
  requestFor,
  statsFor,
  type BoardAction,
  type BoardState,
  type PendingChange,
} from '../../src/components/shifts/board/boardReducer.ts';
import { boardData, day501, member } from './fixture.ts';

function run(state: BoardState, ...actions: BoardAction[]): BoardState {
  return actions.reduce(boardReducer, state);
}

function loaded(view: 'day' | 'week' = 'day'): BoardState {
  return run(initialBoardState('2026-12-07', view), { type: 'loading' }, { type: 'loaded', data: boardData() });
}

test('load: data arrives, loading clears and the day grid has a cell per group', () => {
  const start = boardReducer(initialBoardState('2026-12-07', 'day'), { type: 'loading' });
  assert.equal(start.loading, true);
  const state = boardReducer(start, { type: 'loaded', data: boardData() });
  assert.equal(state.loading, false);
  assert.equal(state.error, null);
  const grid = buildGrid(state);
  assert.equal(grid.rows.length, 1);
  assert.deepEqual(
    grid.rows[0].cells.map((c) => c && `${c.shiftDayId}:${c.groupId}`),
    ['501:10', '501:20'],
  );
  // slot first, then the group's seat, then members
  assert.deepEqual(
    grid.rows[0].cells[0]!.items.map((i) => i.kind),
    ['slot', 'seat', 'member'],
  );
  assert.deepEqual(state.cursor, { row: 0, col: 0, item: 0 });
});

test('load failure keeps the error and never shows an empty board', () => {
  const state = run(initialBoardState('2026-12-07', 'day'), { type: 'loading' }, { type: 'loadFailed', error: 'load' });
  assert.equal(state.loading, false);
  assert.equal(state.error, 'load');
  assert.equal(state.data, null);
});

test('ranges: the view length sets the end; navigate moves by a view and 0 returns to the department today', () => {
  assert.deepEqual(rangeFor('day', '2026-12-07'), { start: '2026-12-07', end: '2026-12-07' });
  assert.deepEqual(rangeFor('week', '2026-12-07'), { start: '2026-12-07', end: '2026-12-13' });
  assert.deepEqual(rangeFor('2weeks', '2026-12-28'), { start: '2026-12-28', end: '2027-01-10' });
  assert.equal(addDays('2026-02-28', 1), '2026-03-01');
  let state = loaded('week');
  state = boardReducer(state, { type: 'navigate', step: 1 });
  assert.equal(state.anchor, '2026-12-14');
  state = boardReducer(state, { type: 'navigate', step: 0 });
  assert.equal(state.anchor, '2026-12-07');
});

test('cursor: clamps onto a real cell and moves without wrapping', () => {
  const state = loaded('week');
  const grid = buildGrid(state);
  assert.equal(grid.rows.length, 2);
  assert.equal(grid.dates.length, 7);
  // cells only on the two days that exist
  assert.equal(grid.rows[0].cells[2], null);

  // out of range: last row, nearest cell to the left, last item
  assert.deepEqual(clampCursor(grid, { row: 5, col: 5, item: 9 }), { row: 1, col: 1, item: 2 });
  assert.deepEqual(clampCursor(grid, { row: -3, col: -1, item: -2 }), { row: 0, col: 0, item: 0 });

  // left / right stop at the ends (no wrap)
  let cursor = { row: 0, col: 0, item: 0 };
  assert.deepEqual(moveCursor(grid, cursor, 'left'), cursor);
  cursor = moveCursor(grid, cursor, 'right');
  assert.equal(cursor.col, 1);
  assert.deepEqual(moveCursor(grid, cursor, 'right'), cursor);

  // home / end
  assert.equal(moveCursor(grid, cursor, 'home').col, 0);
  assert.equal(moveCursor(grid, { row: 0, col: 0, item: 1 }, 'end').col, 1);

  // down walks the items, then into the row below; up goes back to the last item above
  cursor = { row: 0, col: 0, item: 0 };
  cursor = moveCursor(grid, cursor, 'down');
  assert.deepEqual(cursor, { row: 0, col: 0, item: 1 });
  cursor = moveCursor(grid, moveCursor(grid, cursor, 'down'), 'down');
  assert.deepEqual(cursor, { row: 1, col: 0, item: 0 });
  assert.deepEqual(moveCursor(grid, cursor, 'up'), { row: 0, col: 0, item: 2 });
  // the bottom stays put
  const bottom = { row: 1, col: 0, item: 1 };
  assert.deepEqual(moveCursor(grid, bottom, 'down'), bottom);
});

test('moveCursor action announces the item, or the drop target while a member is picked', () => {
  let state = loaded();
  state = run(state, { type: 'moveCursor', direction: 'down' }, { type: 'moveCursor', direction: 'down' });
  assert.equal(state.announcement?.key, 'Board.AnnounceMember');
  assert.equal(state.announcement?.args[0], 'Alice');
  state = run(state, { type: 'pickAtCursor' }, { type: 'moveCursor', direction: 'right' });
  assert.equal(state.announcement?.key, 'Board.AnnounceDropTarget');
});

test('keyboard pick, move to another group and drop asks for a scope, then sends MoveMember', () => {
  let state = loaded();
  state = run(state, { type: 'focusCell', row: 0, col: 0, item: 2 }, { type: 'pickAtCursor' });
  assert.equal(state.picked?.userId, 'u1');
  assert.equal(state.picked?.fromGroupId, 10);
  assert.equal(state.picked?.shiftDayId, 501);
  state = run(state, { type: 'moveCursor', direction: 'right' }, { type: 'drop' });
  assert.equal(state.picked, null);
  assert.equal(state.pending?.kind, 'move');
  assert.equal(state.pending?.status, 'scope');
  assert.equal(state.announcement?.key, 'Board.AnnounceChooseScope');
  state = boardReducer(state, { type: 'scopeChosen', scope: 0 });
  assert.equal(state.pending?.status, 'sending');
  assert.equal(state.busy, true);
  assert.deepEqual(requestFor(state.pending!), {
    route: 'api/v4/ShiftBoard/MoveMember',
    body: { ShiftDayId: 501, UserId: 'u1', FromGroupId: 10, ToGroupId: 20, Scope: 0 },
  });
});

test('a pool member dropped on a group sends AssignMember with the chosen scope', () => {
  let state = loaded();
  state = run(
    state,
    { type: 'pick', userId: 'u5', shiftDayId: null, groupId: null },
    { type: 'drop', row: 0, col: 0, item: 0 },
    { type: 'scopeChosen', scope: 1 },
  );
  assert.equal(state.pending?.kind, 'assign');
  assert.deepEqual(requestFor(state.pending!), {
    route: 'api/v4/ShiftBoard/AssignMember',
    body: { ShiftDayId: 501, UserId: 'u5', GroupId: 10, Scope: 1 },
  });
});

test('a member dropped on another day is an assign to that day', () => {
  let state = loaded('week');
  state = run(state, { type: 'focusCell', row: 0, col: 0, item: 2 }, { type: 'pickAtCursor' }, { type: 'moveCursor', direction: 'right' }, { type: 'drop' });
  assert.equal(state.pending?.kind, 'assign');
  assert.equal(state.pending?.assign?.ShiftDayId, 502);
  assert.equal(state.pending?.assign?.GroupId, 10);
});

test('a member dropped on a seat sends AssignSeat (day only)', () => {
  let state = loaded();
  state = run(state, { type: 'pick', userId: 'u3', shiftDayId: null, groupId: null }, { type: 'drop', row: 0, col: 0, item: 1 });
  assert.equal(state.pending?.kind, 'seat');
  state = boardReducer(state, { type: 'scopeChosen', scope: 0 });
  assert.deepEqual(requestFor(state.pending!), {
    route: 'api/v4/ShiftBoard/AssignSeat',
    body: { ShiftDayId: 501, ShiftPositionId: 900, UserId: 'u3' },
  });
});

test('Escape cancels a pick and a pending change', () => {
  let state = run(loaded(), { type: 'focusCell', row: 0, col: 0, item: 2 }, { type: 'pickAtCursor' });
  state = boardReducer(state, { type: 'cancel' });
  assert.equal(state.picked, null);
  assert.equal(state.announcement?.key, 'Board.AnnounceCancelled');

  state = run(state, { type: 'requestRemove' }, { type: 'cancel' });
  assert.equal(state.pending, null);
  assert.equal(state.busy, false);
  // nothing to cancel: unchanged
  assert.equal(boardReducer(state, { type: 'cancel' }), state);
});

test('dropping on the same group of the same day changes nothing', () => {
  let state = run(loaded(), { type: 'focusCell', row: 0, col: 0, item: 2 }, { type: 'pickAtCursor' }, { type: 'drop', row: 0, col: 0, item: 0 });
  assert.equal(state.pending, null);
  assert.equal(state.picked, null);
  assert.equal(state.announcement?.key, 'Board.AnnounceNoChange');
});

test('refusals: a member already on the day, an ended day, a group not supervised', () => {
  const state = loaded();
  let next = run(state, { type: 'pick', userId: 'u2', shiftDayId: null, groupId: null }, { type: 'drop', row: 0, col: 1, item: 0 });
  assert.equal(next.error, 'Board.AlreadyOnDay');
  assert.equal(next.pending, null);

  const past = boardData();
  past.Days[0] = { ...past.Days[0], IsPast: true };
  next = run(initialBoardState('2026-12-07', 'day'), { type: 'loaded', data: past }, { type: 'pick', userId: 'u5', shiftDayId: null, groupId: null }, { type: 'drop', row: 0, col: 0, item: 0 });
  assert.equal(next.error, 'Board.DayIsPast');

  const locked = boardData();
  locked.Shifts[0].Groups[0].CanManage = false;
  const grid = buildGrid({ data: locked, view: 'day', anchor: '2026-12-07', filters: initialBoardState('', 'day').filters });
  const cell = cellAt(grid, { row: 0, col: 0, item: 0 })!;
  assert.equal(changeFor({ userId: 'u5', name: 'Erin', shiftDayId: null, fromGroupId: null, fromSource: null }, cell, cell.items[0]), 'Board.NotAllowed');
});

test('remove: Delete on a member asks for a scope and sends RemoveMember', () => {
  let state = run(loaded(), { type: 'focusCell', row: 0, col: 0, item: 2 }, { type: 'requestRemove' });
  assert.equal(state.pending?.kind, 'remove');
  assert.equal(state.pending?.groupId, 10);
  state = boardReducer(state, { type: 'scopeChosen', scope: 1 });
  assert.deepEqual(requestFor(state.pending!), {
    route: 'api/v4/ShiftBoard/RemoveMember',
    body: { ShiftDayId: 501, UserId: 'u1', GroupId: 10, Scope: 1 },
  });
  // by id (a chip's remove button)
  const byId = boardReducer(loaded(), { type: 'requestRemove', userId: 'u2', shiftDayId: 501 });
  assert.equal(byId.pending?.remove?.UserId, 'u2');
  assert.equal(byId.pending?.groupId, 20);
  // not on a member: nothing
  const onSlot = boardReducer(loaded(), { type: 'requestRemove' });
  assert.equal(onSlot.pending, null);
});

test('dayReplaced and a successful reply replace the day from Data', () => {
  let state = run(loaded(), { type: 'focusCell', row: 0, col: 0, item: 2 }, { type: 'pickAtCursor' }, { type: 'moveCursor', direction: 'right' }, { type: 'drop' }, { type: 'scopeChosen', scope: 0 });
  const after = day501([]);
  after.Groups[1].Members.push(member('u1', 'Alice', 20));
  state = boardReducer(state, { type: 'sent', errorCode: '', requiresReason: false, day: after });
  assert.equal(state.pending, null);
  assert.equal(state.busy, false);
  assert.equal(state.lastChange?.kind, 'move');
  assert.equal(state.announcement?.key, 'Board.AnnounceSaved');
  const day = state.data!.Days.find((d) => d.ShiftDayId === 501)!;
  assert.equal(day.Groups[0].Members.length, 0);
  assert.deepEqual(
    day.Groups[1].Members.map((m) => m.UserId),
    ['u2', 'u1'],
  );
  // the other day is untouched
  assert.equal(state.data!.Days.length, 2);
  assert.equal(state.data!.Days[1].ShiftDayId, 502);
  assert.equal(state.data!.Days[1].Groups[1].Members.length, 2);

  // dayReplaced on its own, cursor kept on a real item
  const replaced = boardReducer(loaded(), { type: 'dayReplaced', day: day501([]) });
  assert.equal(buildGrid(replaced).rows[0].cells[0]!.members.length, 0);
});

test('undo sends the inverse change and does not leave itself undoable', () => {
  let state = run(loaded(), { type: 'focusCell', row: 0, col: 0, item: 2 }, { type: 'pickAtCursor' }, { type: 'moveCursor', direction: 'right' }, { type: 'drop' }, { type: 'scopeChosen', scope: 0 });
  state = boardReducer(state, { type: 'sent', errorCode: '', requiresReason: false, day: null });
  state = boardReducer(state, { type: 'undo' });
  assert.equal(state.pending?.isUndo, true);
  assert.equal(state.pending?.status, 'sending');
  assert.deepEqual(requestFor(state.pending!).body, { ShiftDayId: 501, UserId: 'u1', FromGroupId: 20, ToGroupId: 10, Scope: 0 });
  state = boardReducer(state, { type: 'sent', errorCode: '', requiresReason: false, day: null });
  assert.equal(state.lastChange, null);
  assert.equal(state.announcement?.key, 'Board.AnnounceUndone');
  assert.equal(boardReducer(state, { type: 'undo' }), state);
});

test('inverseOf: assign and remove swap, a move reverses, a seat cannot be undone', () => {
  const base = { name: 'Alice', status: 'sending' as const, scope: 1, reason: 'x', isUndo: false };
  const assign: PendingChange = { ...base, kind: 'assign', groupId: 10, assign: { ShiftDayId: 501, UserId: 'u1', GroupId: 10, Scope: 1 } };
  const undoAssign = inverseOf(assign)!;
  assert.equal(undoAssign.kind, 'remove');
  assert.deepEqual(undoAssign.remove, { ShiftDayId: 501, UserId: 'u1', GroupId: 10, Scope: 1 });
  assert.equal(undoAssign.reason, '');

  const remove: PendingChange = { ...base, kind: 'remove', groupId: 20, remove: { ShiftDayId: 501, UserId: 'u2', Scope: 0 } };
  assert.deepEqual(inverseOf(remove)!.assign, { ShiftDayId: 501, UserId: 'u2', GroupId: 20, Scope: 1 });

  const move: PendingChange = { ...base, kind: 'move', groupId: 10, move: { ShiftDayId: 501, UserId: 'u1', FromGroupId: 10, ToGroupId: null, Scope: 1 } };
  const undoMove = inverseOf(move)!;
  assert.equal(undoMove.move?.FromGroupId, null);
  assert.equal(undoMove.move?.ToGroupId, 10);

  const seat: PendingChange = { ...base, kind: 'seat', groupId: 10, seat: { ShiftDayId: 501, ShiftPositionId: 900, UserId: 'u1' } };
  assert.equal(inverseOf(seat), null);
});

test('a labor rule asking for a reason re-sends with LaborRuleReason; a block shows the findings', () => {
  let state = run(loaded(), { type: 'pick', userId: 'u5', shiftDayId: null, groupId: null }, { type: 'drop', row: 0, col: 0, item: 0 }, { type: 'scopeChosen', scope: 0 });
  const findings = [{ LaborRuleId: 7, Message: '24 h max' }];
  state = boardReducer(state, { type: 'sent', errorCode: 'requires_reason', requiresReason: true, day: null, findings });
  assert.equal(state.pending?.status, 'reason');
  assert.deepEqual(state.findings, findings);
  assert.equal(boardReducer(state, { type: 'reasonGiven', reason: '   ' }), state);
  state = boardReducer(state, { type: 'reasonGiven', reason: '  storm cover  ' });
  assert.equal(state.pending?.status, 'sending');
  assert.deepEqual(requestFor(state.pending!).body, { ShiftDayId: 501, UserId: 'u5', GroupId: 10, Scope: 0, LaborRuleReason: 'storm cover' });

  state = boardReducer(state, { type: 'sent', errorCode: 'labor_rule_blocked', requiresReason: false, day: null, findings });
  assert.equal(state.pending, null);
  assert.equal(state.error, 'labor_rule_blocked');
  assert.equal(state.announcement?.key, 'Board.AnnounceFailed');
  state = boardReducer(state, { type: 'dismissError' });
  assert.equal(state.error, null);
  assert.deepEqual(state.findings, []);
});

test('filters: pool search, role, group, only-not-on-this-day; tiles and stats', () => {
  const state = loaded();
  const names = (s: BoardState) => filterPool(s).map((m) => m.Name);
  assert.deepEqual(names(boardReducer(state, { type: 'filterChanged', filters: { text: 'car' } })), ['Carol']);
  assert.deepEqual(names(boardReducer(state, { type: 'filterChanged', filters: { roleId: 200 } })), ['Bob', 'Carol']);
  assert.deepEqual(names(boardReducer(state, { type: 'filterChanged', filters: { groupId: 10 } })), ['Alice', 'Erin']);
  assert.deepEqual(names(boardReducer(state, { type: 'filterChanged', filters: { onlyAvailable: true } })), ['Carol', 'Erin']);

  // the group filter narrows the grid too
  const grouped = boardReducer(state, { type: 'filterChanged', filters: { groupId: 20 } });
  assert.deepEqual(
    buildGrid(grouped).rows[0].cells.map((c) => c?.groupId),
    [20],
  );

  const week = loaded('week');
  const stats = statsFor(buildGrid(week));
  assert.deepEqual(stats, { required: 5, filled: 2, open: 3, off: 1, warnings: 1, pending: 1 });

  const dan = week.data!.Days[1].Groups[1].Members[1];
  const carol = week.data!.Days[1].Groups[1].Members[0];
  assert.equal(memberMatchesTile(dan, 'off'), true);
  assert.equal(memberMatchesTile(dan, 'warnings'), true);
  assert.equal(memberMatchesTile(carol, 'off'), false);
  assert.equal(memberMatchesTile(carol, 'pending'), true);
  assert.equal(memberMatchesTile(carol, null), true);
});

test('view and table toggles reset what they should', () => {
  let state = run(loaded(), { type: 'focusCell', row: 0, col: 1, item: 1 }, { type: 'pickAtCursor' });
  state = boardReducer(state, { type: 'setView', view: 'week' });
  assert.equal(state.picked, null);
  assert.deepEqual(state.cursor, { row: 0, col: 0, item: 0 });
  state = boardReducer(state, { type: 'toggleTable' });
  assert.equal(state.tableView, true);
});

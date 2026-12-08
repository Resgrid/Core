/*
 * Roster board state (Shifts SM2, shifts plan §5.3). PURE: no runtime imports (it runs under `node --experimental-strip-types` in
 * Apps/tests), no enums, no parameter properties. The component renders `buildGrid(state)` and sends `requestFor(state.pending)`.
 *
 * The grid is a matrix of cells; a cell is one group on one shift day. Day view: one row, a cell per shift day and group. Week and period
 * views: a row per shift and group, a column per date. Inside a cell the items are a drop slot (index 0), the group's seats, then the
 * members. The keyboard path moves a cursor over that matrix; with a member picked up the same cursor is the drop target.
 */
import type {
  AssignMemberInput,
  AssignSeatInput,
  BoardDay,
  BoardMember,
  BoardPoolMember,
  BoardPosition,
  MoveMemberInput,
  RemoveMemberInput,
  ShiftBoardData,
} from './boardTypes';

export type BoardView = 'day' | 'week' | '2weeks' | '4weeks';

export type TileFilter = 'open' | 'off' | 'warnings' | 'pending' | null;

export interface BoardFilters {
  roleId: number;
  groupId: number;
  shiftId: number;
  text: string;
  onlyAvailable: boolean;
  tile: TileFilter;
}

export interface Cursor {
  row: number;
  col: number;
  item: number;
}

export interface Picked {
  userId: string;
  name: string;
  /** null when picked from the pool. */
  shiftDayId: number | null;
  fromGroupId: number | null;
  fromSource: number | null;
}

export type ChangeKind = 'assign' | 'move' | 'remove' | 'seat';

export type PendingStatus = 'scope' | 'sending' | 'reason';

export interface PendingChange {
  kind: ChangeKind;
  name: string;
  status: PendingStatus;
  scope: number;
  reason: string;
  /** For undo of a removal: the group the member was in. */
  groupId: number | null;
  assign?: AssignMemberInput;
  move?: MoveMemberInput;
  remove?: RemoveMemberInput;
  seat?: AssignSeatInput;
  /** An undo goes straight to sending. */
  isUndo: boolean;
}

export interface Announcement {
  key: string;
  args: string[];
}

export interface BoardState {
  data: ShiftBoardData | null;
  view: BoardView;
  anchor: string;
  filters: BoardFilters;
  cursor: Cursor;
  picked: Picked | null;
  pending: PendingChange | null;
  lastChange: PendingChange | null;
  busy: boolean;
  loading: boolean;
  error: string | null;
  findings: unknown[];
  announcement: Announcement | null;
  tableView: boolean;
}

export type Direction = 'up' | 'down' | 'left' | 'right' | 'home' | 'end';

export type BoardAction =
  | { type: 'loading' }
  | { type: 'loaded'; data: ShiftBoardData }
  | { type: 'loadFailed'; error: string }
  | { type: 'setView'; view: BoardView }
  | { type: 'setAnchor'; anchor: string }
  | { type: 'navigate'; step: -1 | 0 | 1 }
  | { type: 'dayReplaced'; day: BoardDay }
  | { type: 'moveCursor'; direction: Direction }
  | { type: 'focusCell'; row: number; col: number; item?: number }
  | { type: 'pick'; userId: string; shiftDayId: number | null; groupId: number | null }
  | { type: 'pickAtCursor' }
  | { type: 'drop'; row?: number; col?: number; item?: number }
  | { type: 'requestRemove'; userId?: string; shiftDayId?: number }
  | { type: 'cancel' }
  | { type: 'scopeChosen'; scope: number }
  | { type: 'reasonGiven'; reason: string }
  | { type: 'sent'; errorCode: string; requiresReason: boolean; day: BoardDay | null; findings?: unknown[] }
  | { type: 'undo' }
  | { type: 'filterChanged'; filters: Partial<BoardFilters> }
  | { type: 'toggleTable' }
  | { type: 'dismissError' };

export interface GridItem {
  kind: 'slot' | 'seat' | 'member';
  key: string;
  positionId: number;
  userId: string;
}

export interface GridCell {
  key: string;
  shiftDayId: number;
  shiftId: number;
  groupId: number;
  date: string;
  canManage: boolean;
  isPast: boolean;
  day: BoardDay;
  members: BoardMember[];
  positions: BoardPosition[];
  needs: { RoleId: number; Needed: number }[];
  items: GridItem[];
}

export interface GridRow {
  key: string;
  shiftId: number;
  groupId: number;
  cells: (GridCell | null)[];
}

export interface Grid {
  dates: string[];
  rows: GridRow[];
}

export const emptyFilters: BoardFilters = { roleId: 0, groupId: 0, shiftId: 0, text: '', onlyAvailable: false, tile: null };

export function initialBoardState(anchor: string, view: BoardView, filters?: Partial<BoardFilters>): BoardState {
  return {
    data: null,
    view,
    anchor,
    filters: { ...emptyFilters, ...(filters ?? {}) },
    cursor: { row: 0, col: 0, item: 0 },
    picked: null,
    pending: null,
    lastChange: null,
    busy: false,
    loading: false,
    error: null,
    findings: [],
    announcement: null,
    tableView: false,
  };
}

// ---------- Dates (yyyy-MM-dd, no zone) ----------

export function addDays(day: string, count: number): string {
  const [y, m, d] = day.split('-').map((x) => Number(x));
  const date = new Date(Date.UTC(y, (m || 1) - 1, d || 1));
  date.setUTCDate(date.getUTCDate() + count);
  return date.toISOString().slice(0, 10);
}

export function enumerateDays(from: string, to: string, limit = 62): string[] {
  const days: string[] = [];
  let current = from;
  while (current <= to && days.length < limit) {
    days.push(current);
    current = addDays(current, 1);
  }
  return days;
}

export function viewLength(view: BoardView): number {
  return view === 'day' ? 1 : view === 'week' ? 7 : view === '2weeks' ? 14 : 28;
}

/** The department-local range a view of `anchor` reads (end inclusive). */
export function rangeFor(view: BoardView, anchor: string): { start: string; end: string } {
  return { start: anchor, end: addDays(anchor, viewLength(view) - 1) };
}

// ---------- Grid ----------

function sameUser(a: string | null | undefined, b: string | null | undefined): boolean {
  return (a ?? '').toLowerCase() === (b ?? '').toLowerCase() && !!a;
}

function canManageGroup(data: ShiftBoardData, shiftId: number, groupId: number): boolean {
  const shift = data.Shifts.find((x) => x.ShiftId === shiftId);
  if (!shift) {
    return false;
  }
  if (groupId === 0) {
    return shift.CanManage;
  }
  const group = shift.Groups.find((x) => x.GroupId === groupId);
  return group ? group.CanManage : shift.CanManage;
}

function shiftName(data: ShiftBoardData, shiftId: number): string {
  return data.Shifts.find((x) => x.ShiftId === shiftId)?.Name ?? '';
}

function groupName(data: ShiftBoardData, groupId: number): string {
  return data.Groups.find((x) => x.GroupId === groupId)?.Name ?? '';
}

function makeCell(data: ShiftBoardData, day: BoardDay, groupId: number, firstOfDay: boolean): GridCell {
  const group = day.Groups.find((x) => x.GroupId === groupId);
  const members = group ? group.Members : [];
  const positions = day.Positions.filter((p) => p.GroupId === groupId || (p.GroupId === 0 && firstOfDay && groupId !== 0) || (p.GroupId === 0 && groupId === 0));
  const items: GridItem[] = [{ kind: 'slot', key: `slot:${day.ShiftDayId}:${groupId}`, positionId: 0, userId: '' }];
  for (const position of positions) {
    items.push({ kind: 'seat', key: `seat:${day.ShiftDayId}:${position.ShiftPositionId}`, positionId: position.ShiftPositionId, userId: '' });
  }
  for (const member of members) {
    items.push({ kind: 'member', key: `member:${day.ShiftDayId}:${groupId}:${member.UserId}`, positionId: 0, userId: member.UserId });
  }
  return {
    key: `${day.ShiftDayId}:${groupId}`,
    shiftDayId: day.ShiftDayId,
    shiftId: day.ShiftId,
    groupId,
    date: day.Date,
    canManage: canManageGroup(data, day.ShiftId, groupId) && !day.IsPast,
    isPast: day.IsPast,
    day,
    members,
    positions,
    needs: group ? group.Needs : [],
    items,
  };
}

function groupsOfDay(data: ShiftBoardData, day: BoardDay, filters: BoardFilters): number[] {
  const ids = day.Groups.map((g) => g.GroupId);
  const shift = data.Shifts.find((x) => x.ShiftId === day.ShiftId);
  for (const group of shift?.Groups ?? []) {
    if (!ids.includes(group.GroupId)) {
      ids.push(group.GroupId);
    }
  }
  return ids.filter((id) => !filters.groupId || id === filters.groupId);
}

export function buildGrid(state: Pick<BoardState, 'data' | 'view' | 'anchor' | 'filters'>): Grid {
  const data = state.data;
  if (!data) {
    return { dates: [], rows: [] };
  }
  const days = data.Days.filter((d) => !state.filters.shiftId || d.ShiftId === state.filters.shiftId);

  if (state.view === 'day') {
    const date = state.anchor || data.Start;
    const cells: GridCell[] = [];
    for (const day of days.filter((d) => d.Date === date)) {
      groupsOfDay(data, day, state.filters).forEach((groupId, index) => cells.push(makeCell(data, day, groupId, index === 0)));
    }
    return { dates: [date], rows: cells.length ? [{ key: 'day', shiftId: 0, groupId: 0, cells }] : [] };
  }

  const dates = enumerateDays(data.Start, data.End);
  const rowKeys: { key: string; shiftId: number; groupId: number }[] = [];
  for (const day of days) {
    for (const groupId of groupsOfDay(data, day, state.filters)) {
      const key = `${day.ShiftId}:${groupId}`;
      if (!rowKeys.some((x) => x.key === key)) {
        rowKeys.push({ key, shiftId: day.ShiftId, groupId });
      }
    }
  }
  rowKeys.sort(
    (a, b) =>
      shiftName(data, a.shiftId).localeCompare(shiftName(data, b.shiftId)) ||
      a.shiftId - b.shiftId ||
      groupName(data, a.groupId).localeCompare(groupName(data, b.groupId)) ||
      a.groupId - b.groupId,
  );

  const rows: GridRow[] = rowKeys.map((row) => ({
    key: row.key,
    shiftId: row.shiftId,
    groupId: row.groupId,
    cells: dates.map((date) => {
      const day = days.find((d) => d.Date === date && d.ShiftId === row.shiftId);
      if (!day) {
        return null;
      }
      const first = groupsOfDay(data, day, state.filters)[0] === row.groupId;
      return makeCell(data, day, row.groupId, first);
    }),
  }));

  return { dates, rows };
}

export function cellAt(grid: Grid, cursor: Cursor): GridCell | null {
  return grid.rows[cursor.row]?.cells[cursor.col] ?? null;
}

function firstCellCol(row: GridRow | undefined, from: number, step: 1 | -1): number {
  if (!row) {
    return -1;
  }
  for (let c = from; c >= 0 && c < row.cells.length; c += step) {
    if (row.cells[c]) {
      return c;
    }
  }
  return -1;
}

/** Puts the cursor on a real cell (the nearest one in its row, else the first cell of any row). */
export function clampCursor(grid: Grid, cursor: Cursor): Cursor {
  if (grid.rows.length === 0) {
    return { row: 0, col: 0, item: 0 };
  }
  let row = Math.min(Math.max(cursor.row, 0), grid.rows.length - 1);
  let col = Math.min(Math.max(cursor.col, 0), Math.max(grid.rows[row].cells.length - 1, 0));
  if (!grid.rows[row].cells[col]) {
    const right = firstCellCol(grid.rows[row], col, 1);
    const left = firstCellCol(grid.rows[row], col, -1);
    col = right >= 0 ? right : left;
    if (col < 0) {
      for (let r = 0; r < grid.rows.length; r += 1) {
        const c = firstCellCol(grid.rows[r], 0, 1);
        if (c >= 0) {
          row = r;
          col = c;
          break;
        }
      }
      if (col < 0) {
        return { row: 0, col: 0, item: 0 };
      }
    }
  }
  const cell = grid.rows[row].cells[col];
  const item = Math.min(Math.max(cursor.item, 0), Math.max((cell?.items.length ?? 1) - 1, 0));
  return { row, col, item };
}

/** Arrow keys: left/right between cells of a row (clamped), up/down through a cell's items and on into the cell above or below. */
export function moveCursor(grid: Grid, cursor: Cursor, direction: Direction): Cursor {
  const at = clampCursor(grid, cursor);
  const row = grid.rows[at.row];
  if (!row) {
    return at;
  }
  const cell = row.cells[at.col];
  switch (direction) {
    case 'left': {
      const col = firstCellCol(row, at.col - 1, -1);
      return col >= 0 ? clampCursor(grid, { row: at.row, col, item: at.item }) : at;
    }
    case 'right': {
      const col = firstCellCol(row, at.col + 1, 1);
      return col >= 0 ? clampCursor(grid, { row: at.row, col, item: at.item }) : at;
    }
    case 'home': {
      const col = firstCellCol(row, 0, 1);
      return col >= 0 ? { row: at.row, col, item: 0 } : at;
    }
    case 'end': {
      const col = firstCellCol(row, row.cells.length - 1, -1);
      return col >= 0 ? { row: at.row, col, item: 0 } : at;
    }
    case 'up': {
      if (at.item > 0) {
        return { ...at, item: at.item - 1 };
      }
      for (let r = at.row - 1; r >= 0; r -= 1) {
        const above = grid.rows[r].cells[at.col];
        if (above) {
          return { row: r, col: at.col, item: Math.max(above.items.length - 1, 0) };
        }
      }
      return at;
    }
    case 'down': {
      if (cell && at.item < cell.items.length - 1) {
        return { ...at, item: at.item + 1 };
      }
      for (let r = at.row + 1; r < grid.rows.length; r += 1) {
        if (grid.rows[r].cells[at.col]) {
          return { row: r, col: at.col, item: 0 };
        }
      }
      return at;
    }
    default:
      return at;
  }
}

// ---------- Changes ----------

function findMember(data: ShiftBoardData | null, shiftDayId: number | null, userId: string): { member: BoardMember; groupId: number } | null {
  if (!data || shiftDayId === null) {
    return null;
  }
  const day = data.Days.find((d) => d.ShiftDayId === shiftDayId);
  for (const group of day?.Groups ?? []) {
    const member = group.Members.find((m) => sameUser(m.UserId, userId));
    if (member) {
      return { member, groupId: group.GroupId };
    }
  }
  return null;
}

function nameOf(data: ShiftBoardData | null, userId: string): string {
  if (!data) {
    return userId;
  }
  const pool = data.Members.find((m) => sameUser(m.UserId, userId));
  if (pool) {
    return pool.Name;
  }
  for (const day of data.Days) {
    for (const group of day.Groups) {
      const member = group.Members.find((m) => sameUser(m.UserId, userId));
      if (member) {
        return member.Name;
      }
    }
  }
  return userId;
}

function onDay(day: BoardDay, userId: string, groupId: number | null): boolean {
  return day.Groups.some((g) => (groupId === null || g.GroupId === groupId) && g.Members.some((m) => sameUser(m.UserId, userId) && !m.OnLeave));
}

/** What dropping the picked member on a cell item asks for; null when it changes nothing. A string is a refusal key. */
export function changeFor(picked: Picked, cell: GridCell, item: GridItem | undefined): PendingChange | string | null {
  if (!cell.canManage) {
    return cell.isPast ? 'Board.DayIsPast' : 'Board.NotAllowed';
  }
  const base = { name: picked.name, status: 'scope' as PendingStatus, scope: 0, reason: '', groupId: null, isUndo: false };
  const target = cell.groupId || null;

  if (item && item.kind === 'seat') {
    return {
      ...base,
      kind: 'seat',
      groupId: target,
      seat: { ShiftDayId: cell.shiftDayId, ShiftPositionId: item.positionId, UserId: picked.userId },
    };
  }

  if (picked.shiftDayId === cell.shiftDayId) {
    if ((picked.fromGroupId ?? null) === target) {
      return null;
    }
    return {
      ...base,
      kind: 'move',
      groupId: picked.fromGroupId,
      move: { ShiftDayId: cell.shiftDayId, UserId: picked.userId, FromGroupId: picked.fromGroupId, ToGroupId: target, Scope: 0 },
    };
  }

  if (onDay(cell.day, picked.userId, cell.groupId)) {
    return 'Board.AlreadyOnDay';
  }

  return {
    ...base,
    kind: 'assign',
    groupId: target,
    assign: { ShiftDayId: cell.shiftDayId, UserId: picked.userId, GroupId: target, Scope: 0 },
  };
}

/** The route and body of a pending change (scope and reason applied). */
export function requestFor(change: PendingChange): { route: string; body: AssignMemberInput | MoveMemberInput | RemoveMemberInput | AssignSeatInput } {
  const reason = change.reason ? { LaborRuleReason: change.reason } : {};
  switch (change.kind) {
    case 'assign':
      return { route: 'api/v4/ShiftBoard/AssignMember', body: { ...(change.assign as AssignMemberInput), Scope: change.scope, ...reason } };
    case 'move':
      return { route: 'api/v4/ShiftBoard/MoveMember', body: { ...(change.move as MoveMemberInput), Scope: change.scope, ...reason } };
    case 'remove':
      return { route: 'api/v4/ShiftBoard/RemoveMember', body: { ...(change.remove as RemoveMemberInput), Scope: change.scope } };
    default:
      return { route: 'api/v4/ShiftBoard/AssignSeat', body: { ...(change.seat as AssignSeatInput), ...reason } };
  }
}

/** The change that takes back `change` (same scope); null when it cannot be undone (a seat). */
export function inverseOf(change: PendingChange): PendingChange | null {
  const base = { name: change.name, status: 'sending' as PendingStatus, scope: change.scope, reason: '', isUndo: true };
  if (change.kind === 'assign' && change.assign) {
    return { ...base, kind: 'remove', groupId: change.assign.GroupId, remove: { ShiftDayId: change.assign.ShiftDayId, UserId: change.assign.UserId, GroupId: change.assign.GroupId, Scope: change.scope } };
  }
  if (change.kind === 'remove' && change.remove) {
    return {
      ...base,
      kind: 'assign',
      groupId: change.groupId,
      assign: { ShiftDayId: change.remove.ShiftDayId, UserId: change.remove.UserId, GroupId: change.groupId, Scope: change.scope },
    };
  }
  if (change.kind === 'move' && change.move) {
    return {
      ...base,
      kind: 'move',
      groupId: change.move.ToGroupId,
      move: { ...change.move, FromGroupId: change.move.ToGroupId, ToGroupId: change.move.FromGroupId, Scope: change.scope },
    };
  }
  return null;
}

// ---------- Scopes ----------

/** The shift a pending change is on (0 when its day is not on the board). */
export function changeShiftId(data: Pick<ShiftBoardData, 'Days'> | null, change: PendingChange): number {
  const shiftDayId = change.assign?.ShiftDayId ?? change.move?.ShiftDayId ?? change.remove?.ShiftDayId ?? change.seat?.ShiftDayId ?? 0;
  return data?.Days.find((d) => d.ShiftDayId === shiftDayId)?.ShiftId ?? 0;
}

/**
 * "From this day on" changes a shift's standing roster, and only an assigned shift (AssignmentType 0) has one: Core refuses that scope
 * on a sign-up shift (`not_assigned_shift`). An unknown shift or type gets "This day only" (Omni's `boardScopes()` does the same).
 */
export function allowsFromThisDayOn(data: Pick<ShiftBoardData, 'Shifts' | 'ShiftOptions'> | null, shiftId: number): boolean {
  if (!data || !shiftId) {
    return false;
  }
  const shift = data.Shifts.find((s) => s.ShiftId === shiftId);
  const type = shift ? shift.AssignmentType : data.ShiftOptions?.find((s) => s.ShiftId === shiftId)?.AssignmentType;
  return type === 0;
}

/** The scopes a pending change may use: 0 This day only, 1 From this day on (assigned shifts, never a seat). */
export function scopesFor(data: Pick<ShiftBoardData, 'Days' | 'Shifts' | 'ShiftOptions'> | null, change: PendingChange): number[] {
  return change.kind === 'seat' || !allowsFromThisDayOn(data, changeShiftId(data, change)) ? [0] : [0, 1];
}

// ---------- Pool and tiles ----------

export function memberMatchesTile(member: BoardMember, tile: TileFilter): boolean {
  switch (tile) {
    case 'off':
      return member.OnLeave;
    case 'pending':
      return member.Pending;
    case 'warnings':
      return member.CertificationWarnings.length > 0 || member.Conflicts.length > 0;
    default:
      return true;
  }
}

/** The pool shown in the left rail: search, role, group and "only not on the day" filters. */
export function filterPool(state: Pick<BoardState, 'data' | 'filters' | 'anchor'>): BoardPoolMember[] {
  const data = state.data;
  if (!data) {
    return [];
  }
  const text = state.filters.text.trim().toLowerCase();
  const daysOnDate = data.Days.filter((d) => d.Date === state.anchor);
  return data.Members.filter((m) => {
    if (text && !m.Name.toLowerCase().includes(text)) {
      return false;
    }
    if (state.filters.roleId && !m.RoleIds.includes(state.filters.roleId)) {
      return false;
    }
    if (state.filters.groupId && m.GroupId !== state.filters.groupId) {
      return false;
    }
    if (state.filters.onlyAvailable && daysOnDate.some((d) => onDay(d, m.UserId, null))) {
      return false;
    }
    return true;
  });
}

export interface BoardStats {
  required: number;
  filled: number;
  open: number;
  off: number;
  warnings: number;
  pending: number;
}

/** The stat tiles over the days shown. */
export function statsFor(grid: Grid): BoardStats {
  const stats: BoardStats = { required: 0, filled: 0, open: 0, off: 0, warnings: 0, pending: 0 };
  const seenDays = new Set<number>();
  for (const row of grid.rows) {
    for (const cell of row.cells) {
      if (!cell) {
        continue;
      }
      if (!seenDays.has(cell.shiftDayId)) {
        seenDays.add(cell.shiftDayId);
        stats.open += cell.day.OpenSlots;
      }
      for (const member of cell.members) {
        if (member.OnLeave) {
          stats.off += 1;
        } else if (member.Pending) {
          stats.pending += 1;
        } else {
          stats.filled += 1;
        }
        if (member.CertificationWarnings.length > 0 || member.Conflicts.length > 0) {
          stats.warnings += 1;
        }
      }
    }
  }
  stats.required = stats.filled + stats.open;
  return stats;
}

// ---------- Reducer ----------

function withCursor(state: BoardState, cursor: Cursor): BoardState {
  return { ...state, cursor: clampCursor(buildGrid(state), cursor) };
}

function announce(key: string, ...args: (string | number)[]): Announcement {
  return { key, args: args.map((x) => String(x)) };
}

function describeCell(state: BoardState, cell: GridCell | null, item: GridItem | undefined): Announcement {
  if (!cell || !state.data) {
    return announce('Board.AnnounceEmpty');
  }
  const where = `${shiftName(state.data, cell.shiftId)} ${groupName(state.data, cell.groupId)}`.trim();
  if (item?.kind === 'member') {
    return announce('Board.AnnounceMember', nameOf(state.data, item.userId), where, cell.date);
  }
  if (item?.kind === 'seat') {
    const position = cell.positions.find((p) => p.ShiftPositionId === item.positionId);
    return announce('Board.AnnounceSeat', position?.Name ?? '', where, cell.date);
  }
  return announce('Board.AnnounceCell', where, cell.date);
}

export function boardReducer(state: BoardState, action: BoardAction): BoardState {
  switch (action.type) {
    case 'loading':
      return { ...state, loading: true };
    case 'loaded': {
      const next = { ...state, data: action.data, loading: false, error: null };
      return withCursor(next, state.cursor);
    }
    case 'loadFailed':
      return { ...state, loading: false, error: action.error };
    case 'setView':
      return { ...state, view: action.view, cursor: { row: 0, col: 0, item: 0 }, picked: null, pending: null };
    case 'setAnchor':
      return { ...state, anchor: action.anchor, cursor: { row: 0, col: 0, item: 0 }, picked: null, pending: null };
    case 'navigate': {
      const today = state.data?.Today ?? state.anchor;
      const anchor = action.step === 0 ? today : addDays(state.anchor, action.step * viewLength(state.view));
      return { ...state, anchor, cursor: { row: 0, col: 0, item: 0 }, picked: null, pending: null };
    }
    case 'dayReplaced': {
      if (!state.data) {
        return state;
      }
      const days = state.data.Days.map((d) => (d.ShiftDayId === action.day.ShiftDayId ? action.day : d));
      return withCursor({ ...state, data: { ...state.data, Days: days } }, state.cursor);
    }
    case 'moveCursor': {
      const grid = buildGrid(state);
      const cursor = moveCursor(grid, state.cursor, action.direction);
      const cell = cellAt(grid, cursor);
      const item = cell?.items[cursor.item];
      const description = describeCell(state, cell, item);
      return {
        ...state,
        cursor,
        announcement: state.picked ? announce('Board.AnnounceDropTarget', ...description.args) : description,
      };
    }
    case 'focusCell':
      return withCursor(state, { row: action.row, col: action.col, item: action.item ?? 0 });
    case 'pick': {
      const found = findMember(state.data, action.shiftDayId, action.userId);
      const picked: Picked = {
        userId: action.userId,
        name: nameOf(state.data, action.userId),
        shiftDayId: action.shiftDayId,
        fromGroupId: action.shiftDayId === null ? null : action.groupId ?? (found ? found.groupId || null : null),
        fromSource: found ? found.member.Source : null,
      };
      return { ...state, picked, pending: null, error: null, announcement: announce('Board.AnnouncePicked', picked.name) };
    }
    case 'pickAtCursor': {
      const grid = buildGrid(state);
      const cell = cellAt(grid, state.cursor);
      const item = cell?.items[state.cursor.item];
      if (!cell || !item || item.kind !== 'member') {
        return state;
      }
      if (!cell.canManage) {
        return { ...state, announcement: announce(cell.isPast ? 'Board.DayIsPast' : 'Board.NotAllowed') };
      }
      return boardReducer(state, { type: 'pick', userId: item.userId, shiftDayId: cell.shiftDayId, groupId: cell.groupId || null });
    }
    case 'drop': {
      if (!state.picked) {
        return state;
      }
      const grid = buildGrid(state);
      const cursor =
        action.row !== undefined && action.col !== undefined
          ? clampCursor(grid, { row: action.row, col: action.col, item: action.item ?? 0 })
          : state.cursor;
      const cell = cellAt(grid, cursor);
      if (!cell) {
        return { ...state, picked: null, announcement: announce('Board.AnnounceCancelled') };
      }
      const change = changeFor(state.picked, cell, cell.items[cursor.item]);
      if (change === null) {
        return { ...state, cursor, picked: null, announcement: announce('Board.AnnounceNoChange', state.picked.name) };
      }
      if (typeof change === 'string') {
        return { ...state, cursor, picked: null, announcement: announce(change), error: change };
      }
      return { ...state, cursor, picked: null, pending: change, announcement: announce('Board.AnnounceChooseScope', change.name) };
    }
    case 'requestRemove': {
      let userId = action.userId;
      let shiftDayId = action.shiftDayId;
      let groupId: number | null = null;
      let canManage = true;
      if (!userId || !shiftDayId) {
        const grid = buildGrid(state);
        const cell = cellAt(grid, state.cursor);
        const item = cell?.items[state.cursor.item];
        if (!cell || !item || item.kind !== 'member') {
          return state;
        }
        userId = item.userId;
        shiftDayId = cell.shiftDayId;
        groupId = cell.groupId || null;
        canManage = cell.canManage;
      } else {
        const found = findMember(state.data, shiftDayId, userId);
        groupId = found ? found.groupId || null : null;
      }
      if (!canManage) {
        return { ...state, announcement: announce('Board.NotAllowed') };
      }
      const name = nameOf(state.data, userId);
      return {
        ...state,
        picked: null,
        pending: {
          kind: 'remove',
          name,
          status: 'scope',
          scope: 0,
          reason: '',
          groupId,
          isUndo: false,
          remove: { ShiftDayId: shiftDayId, UserId: userId, GroupId: groupId, Scope: 0 },
        },
        announcement: announce('Board.AnnounceChooseScope', name),
      };
    }
    case 'cancel':
      if (!state.picked && !state.pending) {
        return state;
      }
      return { ...state, picked: null, pending: null, busy: false, announcement: announce('Board.AnnounceCancelled') };
    case 'scopeChosen':
      if (!state.pending) {
        return state;
      }
      {
        // A scope the change cannot use (From this day on, on a sign-up shift or a seat) falls back to This day only.
        const scope = scopesFor(state.data, state.pending).includes(action.scope) ? action.scope : 0;
        return { ...state, pending: { ...state.pending, scope, status: 'sending' }, busy: true };
      }
    case 'reasonGiven':
      if (!state.pending || !action.reason.trim()) {
        return state;
      }
      return { ...state, pending: { ...state.pending, reason: action.reason.trim(), status: 'sending' }, busy: true };
    case 'sent': {
      const pending = state.pending;
      if (!pending) {
        return { ...state, busy: false };
      }
      let next: BoardState = state;
      if (action.day) {
        next = boardReducer(state, { type: 'dayReplaced', day: action.day });
      }
      if (!action.errorCode) {
        return {
          ...next,
          busy: false,
          pending: null,
          error: null,
          findings: action.findings ?? [],
          lastChange: pending.isUndo ? null : pending,
          announcement: announce(pending.isUndo ? 'Board.AnnounceUndone' : 'Board.AnnounceSaved', pending.name),
        };
      }
      if (action.requiresReason || action.errorCode === 'requires_reason') {
        return { ...next, busy: false, pending: { ...pending, status: 'reason' }, findings: action.findings ?? [], announcement: announce('Board.AnnounceReason') };
      }
      return {
        ...next,
        busy: false,
        pending: null,
        error: action.errorCode,
        findings: action.findings ?? [],
        announcement: announce('Board.AnnounceFailed', pending.name),
      };
    }
    case 'undo': {
      if (!state.lastChange || state.busy) {
        return state;
      }
      const inverse = inverseOf(state.lastChange);
      if (!inverse) {
        return { ...state, lastChange: null };
      }
      return { ...state, pending: inverse, busy: true, lastChange: null };
    }
    case 'filterChanged':
      return withCursor({ ...state, filters: { ...state.filters, ...action.filters } }, state.cursor);
    case 'toggleTable':
      return { ...state, tableView: !state.tableView };
    case 'dismissError':
      return { ...state, error: null, findings: [] };
    default:
      return state;
  }
}

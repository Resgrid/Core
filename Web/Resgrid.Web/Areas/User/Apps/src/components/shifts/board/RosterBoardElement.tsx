import { useCallback, useEffect, useId, useMemo, useReducer, useRef, useState, type CSSProperties, type Dispatch, type HTMLAttributes, type KeyboardEvent, type ReactNode } from 'react';
import {
  DndContext,
  DragOverlay,
  KeyboardSensor,
  PointerSensor,
  TouchSensor,
  pointerWithin,
  rectIntersection,
  useDraggable,
  useDroppable,
  useSensor,
  useSensors,
  type CollisionDetection,
  type DragEndEvent,
  type DragStartEvent,
} from '@dnd-kit/core';
import { subscribeShiftRosterUpdates } from '../../../runtime/shiftRosterEvents';
import { useAnnouncer } from '../../shared/LiveRegion';
import { RosterChangeDialogs, type RosterDialogKind } from '../roster-changes/RosterChangeDialogs';
import { loadBoard } from './api';
import {
  boardReducer,
  buildGrid,
  clampCursor,
  filterPool,
  initialBoardState,
  memberMatchesTile,
  rangeFor,
  statsFor,
  type BoardAction,
  type BoardState,
  type BoardView,
  type Cursor,
  type Grid,
  type GridCell,
  type TileFilter,
} from './boardReducer';
import { keyToAction } from './boardKeyboard';
import type { BoardMember, BoardPoolMember, BoardPosition, ShiftBoardData } from './boardTypes';
import {
  BoardError,
  ChangeDialogs,
  MemberBadges,
  announcementText,
  fillUrl,
  groupNameOf,
  memberBadges,
  memberNameOf,
  roleNameOf,
  todayLocal,
  useChangeSender,
  validDay,
} from './boardParts';
import { contrastOn, formatLocalDate, formatTime } from './format';
import { t, type Strings } from './strings';
import './board.css';

/*
 * rg-shift-roster-board (Shifts SM2, plan §5.3): the supervisor's roster board. Keyboard first (a roving-tabindex grid: arrows move,
 * Enter picks up and places, Escape cancels, Delete removes, Ctrl+Z undoes), drag-and-drop as the accelerator, a scope chooser on
 * every change, the reason dialog when a labor rule asks for one, and a table view that is also what prints.
 */

export interface RosterBoardElementProps {
  hostElement?: HTMLElement;
  strings?: Strings | null;
  /** yyyy-MM-dd, department-local; default today. */
  date?: string;
  /** day | week | period (2 weeks) | 4weeks. */
  view?: string;
  shiftId?: number;
  groupId?: number;
  /** The signed-in member's department (realtime refresh). */
  departmentId?: number;
  /** The day view; `{0}` or a shiftDayId query parameter. */
  dayUrl?: string;
  culture?: string;
}

const POOL_PAGE = 200;

const VIEWS: { view: BoardView; key: string }[] = [
  { view: 'day', key: 'Board.ViewDay' },
  { view: 'week', key: 'Board.ViewWeek' },
  { view: '2weeks', key: 'Board.View2Weeks' },
  { view: '4weeks', key: 'Board.View4Weeks' },
];

function mapView(view: string | undefined): BoardView {
  switch ((view ?? '').toLowerCase()) {
    case 'week':
      return 'week';
    case 'period':
    case '2weeks':
      return '2weeks';
    case '4weeks':
    case 'month':
      return '4weeks';
    default:
      return 'day';
  }
}

/** Seats first, then members dropping onto a cell: a seat inside a cell wins over the cell. */
const collision: CollisionDetection = (args) => {
  const hits = pointerWithin(args);
  const found = hits.length > 0 ? hits : rectIntersection(args);
  const seat = found.find((hit) => String(hit.id).startsWith('s:'));
  return seat ? [seat] : found;
};

interface DragInfo {
  userId: string;
  shiftDayId: number | null;
  groupId: number | null;
  name: string;
}

interface DropInfo {
  row: number;
  col: number;
  item: number;
}

function needsText(cell: GridCell, data: ShiftBoardData | null, strings: Strings | null): string {
  return cell.needs
    .filter((need) => need.Needed > 0)
    .map((need) => t(strings, 'Board.NeedLine', roleNameOf(data, need.RoleId) || t(strings, 'Board.Group'), need.Needed))
    .join(', ');
}

function cellIsOpen(cell: GridCell): boolean {
  return cell.needs.some((n) => n.Needed > 0) || cell.positions.some((p) => p.IsRequired && p.Shortfall > 0) || cell.day.OpenSlots > 0;
}

// ---------- Draggable / droppable pieces ----------

function DroppableCell({ id, drop, disabled, className, children, label }: { id: string; drop: DropInfo; disabled: boolean; className: string; children: ReactNode; label: string }) {
  const { setNodeRef, isOver } = useDroppable({ id, data: drop, disabled });
  return (
    <div ref={setNodeRef} role="gridcell" aria-label={label} className={`${className}${isOver ? ' rg-sb-over' : ''}`}>
      {children}
    </div>
  );
}

function SeatItem({
  id,
  drop,
  disabled,
  position,
  data,
  strings,
  focus,
}: {
  id: string;
  drop: DropInfo;
  disabled: boolean;
  position: BoardPosition;
  data: ShiftBoardData | null;
  strings: Strings | null;
  focus: ItemFocus;
}) {
  const { setNodeRef, isOver } = useDroppable({ id, data: drop, disabled });
  const holders = position.Seats.map((seat) => ({ seat, name: memberNameOf(data, seat.UserId) || seat.UserId }));
  const short = position.Shortfall > 0;
  return (
    <div
      ref={setNodeRef}
      className={`rg-sb-seat${short ? ' rg-sb-seat-short' : ''}${position.IsRequired ? ' rg-sb-seat-required' : ''}${isOver ? ' rg-sb-over' : ''}${focus.isCursor ? ' rg-sb-cursor' : ''}`}
      {...focus.props}
    >
      <span className="rg-sb-seat-name">
        <i className="fa fa-user-circle-o" aria-hidden="true" /> {position.Name}
        {position.IsRequired ? <span className="rg-sr-only"> ({t(strings, 'Editor.SeatRequired')})</span> : null}
      </span>
      {holders.length > 0 ? (
        <span className="rg-sb-seat-holders">
          {holders.map(({ seat, name }) => (
            <span key={seat.UserId} className="rg-sb-seat-holder">
              {name}
              {seat.Acting ? (
                <span className="rg-sb-badge rg-sb-badge-info">
                  <i className="fa fa-star-half-o" aria-hidden="true" /> {t(strings, 'Board.Acting')}
                </span>
              ) : null}
              {seat.QualificationWarning ? (
                <span className="rg-sb-badge rg-sb-badge-warning">
                  <i className="fa fa-certificate" aria-hidden="true" /> {t(strings, 'Board.CertWarning')}
                </span>
              ) : null}
            </span>
          ))}
        </span>
      ) : (
        <span className="rg-sb-seat-open">{t(strings, 'Board.SeatOpen')}</span>
      )}
      {short ? (
        <span className="rg-sb-badge rg-sb-badge-danger">
          <i className="fa fa-exclamation" aria-hidden="true" /> {t(strings, 'Board.SeatShort', position.Shortfall)}
        </span>
      ) : null}
    </div>
  );
}

interface ItemFocus {
  isCursor: boolean;
  props: {
    tabIndex: number;
    'data-cursor'?: 'true';
    onFocus: () => void;
    onClick: () => void;
    'aria-label'?: string;
  };
}

function MemberChip({
  member,
  shiftDayId,
  groupId,
  canManage,
  dimmed,
  picked,
  data,
  strings,
  focus,
  onRemove,
}: {
  member: BoardMember;
  shiftDayId: number;
  groupId: number;
  canManage: boolean;
  dimmed: boolean;
  picked: boolean;
  data: ShiftBoardData | null;
  strings: Strings | null;
  focus: ItemFocus;
  onRemove: () => void;
}) {
  const info: DragInfo = { userId: member.UserId, shiftDayId, groupId: groupId || null, name: member.Name };
  const { setNodeRef, listeners, attributes, isDragging } = useDraggable({ id: `m:${shiftDayId}:${groupId}:${member.UserId}`, data: info, disabled: !canManage });
  const badges = memberBadges(member, strings, data);
  // The grid owns the keyboard (keyToAction); only pointer and touch start a drag here.
  const pointer: Pick<HTMLAttributes<HTMLDivElement>, 'onPointerDown' | 'onTouchStart'> =
    canManage && listeners
      ? {
          onPointerDown: listeners.onPointerDown as HTMLAttributes<HTMLDivElement>['onPointerDown'],
          onTouchStart: listeners.onTouchStart as HTMLAttributes<HTMLDivElement>['onTouchStart'],
        }
      : {};
  return (
    <div
      ref={setNodeRef}
      {...pointer}
      aria-roledescription={attributes['aria-roledescription']}
      className={`rg-sb-chip${member.OnLeave ? ' rg-sb-chip-off' : ''}${member.Pending ? ' rg-sb-chip-pending' : ''}${dimmed ? ' rg-sb-dim' : ''}${
        isDragging || picked ? ' rg-sb-chip-picked' : ''
      }${focus.isCursor ? ' rg-sb-cursor' : ''}`}
      {...focus.props}
      aria-label={[member.Name, ...badges.map((b) => b.text)].join(', ')}
    >
      <span className="rg-sb-chip-name">{member.Name}</span>
      <MemberBadges member={member} strings={strings} data={data} />
      {canManage ? (
        <button
          type="button"
          className="rg-sb-chip-remove"
          tabIndex={-1}
          aria-label={`${t(strings, 'Board.Remove')} ${member.Name}`}
          title={t(strings, 'Board.Remove')}
          onPointerDown={(e) => e.stopPropagation()}
          onClick={(e) => {
            e.stopPropagation();
            onRemove();
          }}
        >
          <i className="fa fa-times" aria-hidden="true" />
        </button>
      ) : null}
    </div>
  );
}

function PoolItem({
  member,
  groupName,
  picked,
  dragActive,
  onPick,
}: {
  member: BoardPoolMember;
  groupName: string;
  picked: boolean;
  dragActive: boolean;
  onPick: (viaKeyboard: boolean) => void;
}) {
  const info: DragInfo = { userId: member.UserId, shiftDayId: null, groupId: null, name: member.Name };
  const { setNodeRef, listeners, attributes, isDragging } = useDraggable({ id: `p:${member.UserId}`, data: info });
  return (
    <li>
      <button
        type="button"
        ref={setNodeRef}
        {...listeners}
        {...attributes}
        className={`rg-sb-pool-item${picked || isDragging ? ' rg-sb-chip-picked' : ''}`}
        aria-pressed={picked}
        onClick={() => onPick(false)}
        onKeyDown={(event) => {
          // Enter is the board's own pick (then the grid's arrows place it); Space starts a dnd-kit keyboard drag.
          if (event.key === 'Enter' && !dragActive) {
            event.preventDefault();
            onPick(true);
            return;
          }
          listeners?.onKeyDown?.(event);
        }}
      >
        <span className="rg-sb-chip-name">{member.Name}</span>
        {groupName ? <small>{groupName}</small> : null}
      </button>
    </li>
  );
}

// ---------- Cells ----------

interface CellViewProps {
  cell: GridCell;
  row: number;
  col: number;
  cursor: Cursor;
  compact: boolean;
  state: BoardState;
  strings: Strings | null;
  culture?: string;
  dayUrl?: string;
  dispatch: Dispatch<BoardAction>;
}

function CellView({ cell, row, col, cursor, compact, state, strings, culture, dayUrl, dispatch }: CellViewProps) {
  const data = state.data;
  const tile: TileFilter = state.filters.tile;
  const shift = data?.Shifts.find((s) => s.ShiftId === cell.shiftId);
  const groupName = groupNameOf(data, cell.shiftId, cell.groupId || null) || t(strings, 'Board.NoGroup');
  const where = `${shift?.Name ?? ''} ${cell.groupId ? groupName : ''}`.trim();
  const dateText = formatLocalDate(cell.date, culture, 'long');
  const needs = needsText(cell, data, strings);
  const running = cell.day.IsActive && !cell.isPast;
  const open = cellIsOpen(cell);
  const highlight = tile === 'open' && open;
  const dimCell = tile === 'open' && !open;
  const link = fillUrl(dayUrl, 'shiftDayId', cell.shiftDayId);

  const focusFor = (index: number, label?: string): ItemFocus => {
    const isCursor = cursor.row === row && cursor.col === col && cursor.item === index;
    return {
      isCursor,
      props: {
        tabIndex: isCursor ? 0 : -1,
        'data-cursor': isCursor ? 'true' : undefined,
        onFocus: () => {
          if (!isCursor) {
            dispatch({ type: 'focusCell', row, col, item: index });
          }
        },
        onClick: () => {
          if (state.picked) {
            dispatch({ type: 'drop', row, col, item: index });
          } else if (!isCursor) {
            dispatch({ type: 'focusCell', row, col, item: index });
          }
        },
        'aria-label': label,
      },
    };
  };

  return (
    <DroppableCell
      id={`c:${row}:${col}`}
      drop={{ row, col, item: 0 }}
      disabled={!cell.canManage}
      label={`${where}, ${dateText}`}
      className={`rg-sb-cell${compact ? ' rg-sb-cell-compact' : ''}${cell.isPast ? ' rg-sb-cell-past' : ''}${highlight ? ' rg-sb-cell-open' : ''}${
        dimCell ? ' rg-sb-dim' : ''
      }${state.picked && cell.canManage ? ' rg-sb-cell-target' : ''}`}
    >
      {!compact ? (
        <div className="rg-sb-cell-head">
          <span className="rg-sb-swatch" style={{ background: shift?.Color || '#1c84c6' }} aria-hidden="true" />
          <span className="rg-sb-cell-title">
            <strong>{shift?.Name}</strong>
            {cell.groupId ? <span> · {groupName}</span> : null}
          </span>
          <span className="rg-sb-cell-time">
            {formatTime(cell.day.StartsOnUtc, data?.TimeZone, culture)}–{formatTime(cell.day.EndsOnUtc, data?.TimeZone, culture)}
          </span>
          {cell.isPast ? <span className="rg-sb-badge rg-sb-badge-muted">{t(strings, 'Board.Past')}</span> : null}
          {running ? (
            <span className="rg-sb-badge rg-sb-badge-success">
              <i className="fa fa-play" aria-hidden="true" /> {t(strings, 'Board.Running')}
            </span>
          ) : null}
          {link ? (
            <a className="rg-sb-open-day" href={link} title={t(strings, 'Board.OpenDay')}>
              <i className="fa fa-external-link" aria-hidden="true" />
              <span className="rg-sr-only">{t(strings, 'Board.OpenDay')}</span>
            </a>
          ) : null}
        </div>
      ) : null}
      <div className="rg-sb-items">
        {cell.items.map((item, index) => {
          if (item.kind === 'slot') {
            const focus = focusFor(index, `${where}, ${dateText}${needs ? `. ${t(strings, 'Board.Needs')}: ${needs}` : ''}`);
            return (
              <div key={item.key} className={`rg-sb-slot${focus.isCursor ? ' rg-sb-cursor' : ''}`} {...focus.props}>
                {state.picked && cell.canManage ? (
                  <span className="rg-sb-slot-drop">
                    <i className="fa fa-plus" aria-hidden="true" /> {t(strings, 'Board.AddHere')}
                  </span>
                ) : needs ? (
                  <span className="rg-sb-needs">
                    <i className="fa fa-user-plus" aria-hidden="true" /> {needs}
                  </span>
                ) : (
                  <span className="rg-sb-filled">
                    <i className="fa fa-check" aria-hidden="true" /> {compact ? `${cell.members.length}` : t(strings, 'Board.Filled')}
                  </span>
                )}
                {compact && link ? (
                  <a className="rg-sb-open-day" href={link} tabIndex={-1} title={t(strings, 'Board.OpenDay')} onClick={(e) => e.stopPropagation()}>
                    <i className="fa fa-external-link" aria-hidden="true" />
                    <span className="rg-sr-only">{t(strings, 'Board.OpenDay')}</span>
                  </a>
                ) : null}
              </div>
            );
          }
          if (item.kind === 'seat') {
            const position = cell.positions.find((p) => p.ShiftPositionId === item.positionId);
            if (!position) {
              return null;
            }
            const focus = focusFor(index, `${t(strings, 'Board.Seats')}: ${position.Name}`);
            return (
              <SeatItem
                key={item.key}
                id={`s:${row}:${col}:${index}`}
                drop={{ row, col, item: index }}
                disabled={!cell.canManage}
                position={position}
                data={data}
                strings={strings}
                focus={focus}
              />
            );
          }
          const member = cell.members.find((m) => m.UserId === item.userId);
          if (!member) {
            return null;
          }
          const focus = focusFor(index);
          const dimmed = tile !== null && tile !== 'open' ? !memberMatchesTile(member, tile) : tile === 'open';
          return (
            <MemberChip
              key={item.key}
              member={member}
              shiftDayId={cell.shiftDayId}
              groupId={cell.groupId}
              canManage={cell.canManage}
              dimmed={dimmed}
              picked={!!state.picked && state.picked.shiftDayId === cell.shiftDayId && state.picked.userId === member.UserId}
              data={data}
              strings={strings}
              focus={focus}
              onRemove={() => dispatch({ type: 'requestRemove', userId: member.UserId, shiftDayId: cell.shiftDayId })}
            />
          );
        })}
      </div>
    </DroppableCell>
  );
}

// ---------- Table view (also the print layout) ----------

function BoardTable({ grid, data, strings, culture }: { grid: Grid; data: ShiftBoardData | null; strings: Strings | null; culture?: string }) {
  const rows: { key: string; date: string; shift: string; group: string; member: string; status: string; needs: string }[] = [];
  const cells: GridCell[] = [];
  for (const row of grid.rows) {
    for (const cell of row.cells) {
      if (cell) {
        cells.push(cell);
      }
    }
  }
  cells.sort((a, b) => a.date.localeCompare(b.date));
  for (const cell of cells) {
    const shift = data?.Shifts.find((s) => s.ShiftId === cell.shiftId)?.Name ?? '';
    const group = cell.groupId ? groupNameOf(data, cell.shiftId, cell.groupId) : t(strings, 'Board.NoGroup');
    const needs = needsText(cell, data, strings);
    const date = formatLocalDate(cell.date, culture);
    if (cell.members.length === 0) {
      rows.push({ key: `${cell.key}:none`, date, shift, group, member: '—', status: '', needs });
    }
    cell.members.forEach((member, index) => {
      const badges = memberBadges(member, strings, data).map((b) => b.text);
      rows.push({
        key: `${cell.key}:${member.UserId}`,
        date,
        shift,
        group,
        member: member.Name,
        status: badges.length ? badges.join(', ') : t(strings, 'Board.StatusOnDuty'),
        needs: index === 0 ? needs : '',
      });
    });
  }
  return (
    <div className="table-responsive rg-sb-table-wrap">
      <table className="table table-striped table-condensed rg-sb-table">
        <caption>{t(strings, 'Board.TableCaption')}</caption>
        <thead>
          <tr>
            <th scope="col">{t(strings, 'Board.ColDate')}</th>
            <th scope="col">{t(strings, 'Board.ColShift')}</th>
            <th scope="col">{t(strings, 'Board.ColGroup')}</th>
            <th scope="col">{t(strings, 'Board.ColMember')}</th>
            <th scope="col">{t(strings, 'Board.ColStatus')}</th>
            <th scope="col">{t(strings, 'Board.ColNeeds')}</th>
          </tr>
        </thead>
        <tbody>
          {rows.map((row) => (
            <tr key={row.key}>
              <td>{row.date}</td>
              <td>{row.shift}</td>
              <td>{row.group}</td>
              <td>{row.member}</td>
              <td>{row.status}</td>
              <td>{row.needs}</td>
            </tr>
          ))}
        </tbody>
      </table>
    </div>
  );
}

// ---------- The element ----------

export default function RosterBoardElement(props: RosterBoardElementProps) {
  const strings = props.strings ?? null;
  const culture = props.culture || undefined;
  const ids = useId();
  const [state, dispatch] = useReducer(boardReducer, undefined, () =>
    initialBoardState(validDay(props.date) ?? todayLocal(), mapView(props.view), { shiftId: props.shiftId || 0, groupId: props.groupId || 0 }),
  );
  const [reloadToken, setReloadToken] = useState(0);
  const [poolLimit, setPoolLimit] = useState(POOL_PAGE);
  const [dragging, setDragging] = useState<DragInfo | null>(null);
  const [rosterDialog, setRosterDialog] = useState<RosterDialogKind | null>(null);
  const [announce, liveRegion] = useAnnouncer();
  const gridRef = useRef<HTMLDivElement | null>(null);
  const refocusGrid = useRef(false);
  const dragEndedAt = useRef(0);
  const anchoredToServerToday = useRef(!!validDay(props.date));

  const { view, anchor, data } = state;
  const { shiftId, groupId } = state.filters;
  const reload = useCallback(() => setReloadToken((value) => value + 1), []);

  // Load the range the view shows.
  useEffect(() => {
    let live = true;
    const range = rangeFor(view, anchor);
    dispatch({ type: 'loading' });
    loadBoard(range.start, range.end, shiftId, groupId)
      .then((result) => {
        if (live) {
          dispatch(result?.Data ? { type: 'loaded', data: result.Data } : { type: 'loadFailed', error: 'load' });
        }
      })
      .catch(() => {
        if (live) {
          dispatch({ type: 'loadFailed', error: 'load' });
        }
      });
    return () => {
      live = false;
    };
  }, [view, anchor, shiftId, groupId, reloadToken]);

  // Without a date attribute "today" is the department's today, not the browser's.
  useEffect(() => {
    if (!anchoredToServerToday.current && data?.Today) {
      anchoredToServerToday.current = true;
      if (data.Today !== anchor) {
        dispatch({ type: 'setAnchor', anchor: data.Today });
      }
    }
  }, [data, anchor]);

  // Realtime: another supervisor (or this one, in another tab) changed a roster.
  useEffect(() => {
    if (!props.departmentId) {
      return undefined;
    }
    return subscribeShiftRosterUpdates(props.departmentId, () => reload(), { shiftId: shiftId || undefined });
  }, [props.departmentId, shiftId, reload]);

  useChangeSender(state.pending, dispatch, reload);

  // Screen reader announcements.
  useEffect(() => {
    if (state.announcement) {
      announce(announcementText(strings, state.announcement.key, state.announcement.args, culture));
    }
  }, [state.announcement, announce, strings, culture]);

  const grid = useMemo(() => buildGrid(state), [state.data, state.view, state.anchor, state.filters]); // eslint-disable-line react-hooks/exhaustive-deps
  const cursor = useMemo(() => clampCursor(grid, state.cursor), [grid, state.cursor]);
  const stats = useMemo(() => statsFor(grid), [grid]);
  const pool = useMemo(() => filterPool(state), [state.data, state.filters, state.anchor]); // eslint-disable-line react-hooks/exhaustive-deps
  const cursorCell = grid.rows[cursor.row]?.cells[cursor.col] ?? null;
  const cursorItem = cursorCell?.items[cursor.item];

  // Keep keyboard focus on the cursor item while the grid has focus, and bring it back after a dialog or a pick from the pool.
  useEffect(() => {
    if (state.pending) {
      refocusGrid.current = true;
      return;
    }
    const container = gridRef.current;
    if (!container) {
      return;
    }
    const inGrid = container.contains(document.activeElement);
    if (inGrid || refocusGrid.current) {
      refocusGrid.current = false;
      const target = container.querySelector<HTMLElement>('[data-cursor="true"]');
      if (target && document.activeElement !== target) {
        target.focus();
      }
    }
  }, [cursor, state.pending, state.picked, grid]);

  const onGridKeyDown = (event: KeyboardEvent<HTMLDivElement>) => {
    const action = keyToAction(event, {
      picking: !!state.picked,
      onMember: cursorItem?.kind === 'member',
      dialogOpen: !!state.pending,
      canUndo: !!state.lastChange && !state.busy,
    });
    if (action) {
      event.preventDefault();
      event.stopPropagation();
      dispatch(action);
    }
  };

  const onRootKeyDown = (event: KeyboardEvent<HTMLDivElement>) => {
    if ((event.key === 'Escape' || event.key === 'Esc') && state.picked && !state.pending) {
      event.preventDefault();
      dispatch({ type: 'cancel' });
    }
  };

  const pickFromPool = (member: BoardPoolMember, viaKeyboard: boolean) => {
    // A keyboard drag ends on a key press whose click can land on the pool button: ignore it.
    if (dragging || Date.now() - dragEndedAt.current < 500) {
      return;
    }
    if (state.picked && state.picked.userId === member.UserId && state.picked.shiftDayId === null) {
      dispatch({ type: 'cancel' });
      return;
    }
    dispatch({ type: 'pick', userId: member.UserId, shiftDayId: null, groupId: null });
    if (viaKeyboard) {
      refocusGrid.current = true;
    }
  };

  // Drag and drop: a drag is a pick, a drop is a drop at the cell or seat under the pointer.
  const sensors = useSensors(
    useSensor(PointerSensor, { activationConstraint: { distance: 6 } }),
    useSensor(TouchSensor, { activationConstraint: { delay: 200, tolerance: 6 } }),
    useSensor(KeyboardSensor, { keyboardCodes: { start: ['Space'], cancel: ['Escape'], end: ['Space', 'Enter'] } }),
  );

  const onDragStart = (event: DragStartEvent) => {
    const info = event.active.data.current as DragInfo | undefined;
    if (!info) {
      return;
    }
    setDragging(info);
    dispatch({ type: 'pick', userId: info.userId, shiftDayId: info.shiftDayId, groupId: info.groupId });
  };

  const onDragEnd = (event: DragEndEvent) => {
    setDragging(null);
    dragEndedAt.current = Date.now();
    const drop = event.over?.data.current as DropInfo | undefined;
    if (drop) {
      dispatch({ type: 'drop', row: drop.row, col: drop.col, item: drop.item });
    } else {
      dispatch({ type: 'cancel' });
    }
  };

  const onDragCancel = () => {
    setDragging(null);
    dragEndedAt.current = Date.now();
    dispatch({ type: 'cancel' });
  };

  const setTile = (tile: TileFilter) => dispatch({ type: 'filterChanged', filters: { tile: state.filters.tile === tile ? null : tile } });

  const leaveUnavailable = !!data?.Days.some((d) => d.LeaveUnavailable);
  const compact = view !== 'day';
  const rangeEnd = rangeFor(view, anchor).end;
  const rangeLabel =
    view === 'day' ? formatLocalDate(anchor, culture, 'long') : `${formatLocalDate(anchor, culture)} – ${formatLocalDate(rangeEnd, culture)}`;

  const tiles: { tile: TileFilter; key: string; value: string; icon: string; tone: string }[] = [
    { tile: null, key: 'Board.StatFilled', value: `${stats.filled} / ${stats.required}`, icon: 'fa-users', tone: 'primary' },
    { tile: 'open', key: 'Board.StatOpen', value: String(stats.open), icon: 'fa-user-plus', tone: stats.open > 0 ? 'danger' : 'primary' },
    { tile: 'off', key: 'Board.StatOff', value: String(stats.off), icon: 'fa-plane', tone: 'muted' },
    { tile: 'warnings', key: 'Board.StatWarnings', value: String(stats.warnings), icon: 'fa-exclamation-triangle', tone: stats.warnings > 0 ? 'warning' : 'muted' },
    { tile: 'pending', key: 'Board.StatPending', value: String(stats.pending), icon: 'fa-clock-o', tone: stats.pending > 0 ? 'info' : 'muted' },
  ];

  const renderGrid = () => {
    if (!data) {
      return null;
    }
    if (grid.rows.length === 0) {
      return <p className="rg-sb-empty">{t(strings, 'Board.NoDays')}</p>;
    }
    if (view === 'day') {
      const row = grid.rows[0];
      return (
        <div className="rg-sb-grid rg-sb-grid-day" role="grid" aria-label={t(strings, 'Board.GridLabel')} ref={gridRef} onKeyDown={onGridKeyDown}>
          <div role="row" className="rg-sb-dayrow">
            {row.cells.map((cell, col) =>
              cell ? (
                <CellView
                  key={cell.key}
                  cell={cell}
                  row={0}
                  col={col}
                  cursor={cursor}
                  compact={false}
                  state={state}
                  strings={strings}
                  culture={culture}
                  dayUrl={props.dayUrl}
                  dispatch={dispatch}
                />
              ) : null,
            )}
          </div>
        </div>
      );
    }
    return (
      <div className="rg-sb-scroll">
        <div
          className="rg-sb-grid rg-sb-grid-period"
          role="grid"
          aria-label={t(strings, 'Board.GridLabel')}
          ref={gridRef}
          onKeyDown={onGridKeyDown}
          style={{ '--rg-sb-cols': String(grid.dates.length) } as CSSProperties}
        >
          <div role="row" className="rg-sb-row rg-sb-headrow">
            <div role="columnheader" className="rg-sb-corner">
              {t(strings, 'Board.Shift')} / {t(strings, 'Board.Group')}
            </div>
            {grid.dates.map((date) => (
              <div role="columnheader" key={date} className={`rg-sb-colhead${date === data.Today ? ' rg-sb-today' : ''}`}>
                {formatLocalDate(date, culture)}
              </div>
            ))}
          </div>
          {grid.rows.map((row, r) => {
            const shift = data.Shifts.find((s) => s.ShiftId === row.shiftId);
            const color = shift?.Color || '#1c84c6';
            return (
              <div role="row" key={row.key} className="rg-sb-row">
                <div role="rowheader" className="rg-sb-rowhead">
                  <span className="rg-sb-swatch" style={{ background: color, color: contrastOn(color).text }} aria-hidden="true">
                    {shift?.Code ?? ''}
                  </span>
                  <span>
                    <strong>{shift?.Name}</strong>
                    <small>{row.groupId ? groupNameOf(data, row.shiftId, row.groupId) : t(strings, 'Board.NoGroup')}</small>
                  </span>
                </div>
                {row.cells.map((cell, c) =>
                  cell ? (
                    <CellView
                      key={cell.key}
                      cell={cell}
                      row={r}
                      col={c}
                      cursor={cursor}
                      compact
                      state={state}
                      strings={strings}
                      culture={culture}
                      dayUrl={props.dayUrl}
                      dispatch={dispatch}
                    />
                  ) : (
                    <div role="gridcell" key={`none-${c}`} className="rg-sb-cell rg-sb-cell-none" aria-hidden="true" />
                  ),
                )}
              </div>
            );
          })}
        </div>
      </div>
    );
  };

  const visiblePool = pool.slice(0, poolLimit);
  const rosterToolsBusy = !!state.picked || !!state.pending || state.busy;
  const rosterTools: { kind: RosterDialogKind; key: string; icon: string }[] = [
    { kind: 'copyDay', key: 'Board.Copy.DayButton', icon: 'fa-files-o' },
    { kind: 'copyWeek', key: 'Board.Copy.WeekButton', icon: 'fa-calendar-plus-o' },
    { kind: 'bulk', key: 'Board.Bulk.Button', icon: 'fa-list-ul' },
    { kind: 'template', key: 'Board.Tpl.Button', icon: 'fa-clone' },
  ];

  return (
    <div className={`rg-sb${compact ? ' rg-sb-period' : ' rg-sb-day'}${state.tableView ? ' rg-sb-tablemode' : ''}`} onKeyDown={onRootKeyDown}>
      {liveRegion}
      <div className="rg-sb-toolbar" role="group" aria-label={t(strings, 'Board.Toolbar')}>
        <div className="btn-group rg-sb-nav">
          <button type="button" className="btn btn-default btn-sm" onClick={() => dispatch({ type: 'navigate', step: -1 })} aria-label={t(strings, 'Board.Previous')} title={t(strings, 'Board.Previous')}>
            <i className="fa fa-chevron-left" aria-hidden="true" />
          </button>
          <button type="button" className="btn btn-default btn-sm" onClick={() => dispatch({ type: 'navigate', step: 0 })}>
            {t(strings, 'Board.Today')}
          </button>
          <button type="button" className="btn btn-default btn-sm" onClick={() => dispatch({ type: 'navigate', step: 1 })} aria-label={t(strings, 'Board.Next')} title={t(strings, 'Board.Next')}>
            <i className="fa fa-chevron-right" aria-hidden="true" />
          </button>
        </div>
        <span className="rg-sb-field">
          <label htmlFor={`${ids}-date`}>{t(strings, 'Board.Date')}</label>
          <input
            id={`${ids}-date`}
            type="date"
            className="form-control input-sm"
            value={anchor}
            onChange={(e) => {
              if (validDay(e.target.value)) {
                dispatch({ type: 'setAnchor', anchor: e.target.value });
              }
            }}
          />
        </span>
        <div className="btn-group rg-sb-views" role="group" aria-label={t(strings, 'Board.View')}>
          {VIEWS.map((option) => (
            <button
              key={option.view}
              type="button"
              className={`btn btn-sm ${view === option.view ? 'btn-primary' : 'btn-default'}`}
              aria-pressed={view === option.view}
              onClick={() => dispatch({ type: 'setView', view: option.view })}
            >
              {t(strings, option.key)}
            </button>
          ))}
        </div>
        <span className="rg-sb-field">
          <label htmlFor={`${ids}-shift`}>{t(strings, 'Board.Shift')}</label>
          <select
            id={`${ids}-shift`}
            className="form-control input-sm"
            value={shiftId}
            onChange={(e) => dispatch({ type: 'filterChanged', filters: { shiftId: Number(e.target.value) || 0 } })}
          >
            <option value={0}>{t(strings, 'Board.AllShifts')}</option>
            {(data?.ShiftOptions ?? []).map((option) => (
              <option key={option.ShiftId} value={option.ShiftId}>
                {option.Name}
              </option>
            ))}
          </select>
        </span>
        <span className="rg-sb-field">
          <label htmlFor={`${ids}-group`}>{t(strings, 'Board.Group')}</label>
          <select
            id={`${ids}-group`}
            className="form-control input-sm"
            value={groupId}
            onChange={(e) => dispatch({ type: 'filterChanged', filters: { groupId: Number(e.target.value) || 0 } })}
          >
            <option value={0}>{t(strings, 'Board.AllGroups')}</option>
            {(data?.Groups ?? []).map((group) => (
              <option key={group.GroupId} value={group.GroupId}>
                {group.Name}
              </option>
            ))}
          </select>
        </span>
        <span className="rg-sb-actions">
          <button
            type="button"
            className="btn btn-default btn-sm"
            disabled={!state.lastChange || state.busy}
            onClick={() => dispatch({ type: 'undo' })}
            title={state.lastChange ? `${t(strings, 'Board.Undo')} (Ctrl+Z)` : t(strings, 'Board.Undo')}
          >
            <i className="fa fa-undo" aria-hidden="true" /> {t(strings, 'Board.Undo')}
          </button>
          <button type="button" className="btn btn-default btn-sm" aria-pressed={state.tableView} onClick={() => dispatch({ type: 'toggleTable' })}>
            <i className={`fa ${state.tableView ? 'fa-th' : 'fa-table'}`} aria-hidden="true" />{' '}
            {t(strings, state.tableView ? 'Board.BoardView' : 'Board.TableView')}
          </button>
          <button type="button" className="btn btn-default btn-sm" onClick={() => window.print()}>
            <i className="fa fa-print" aria-hidden="true" /> {t(strings, 'Board.Print')}
          </button>
        </span>
        {data?.CanManage ? (
          <span className="rg-sb-actions rg-sb-rc-tools" role="group" aria-label={t(strings, 'Board.Rc.ToolsLabel')}>
            {rosterTools.map((tool) => (
              <button key={tool.kind} type="button" className="btn btn-default btn-sm" disabled={rosterToolsBusy} onClick={() => setRosterDialog(tool.kind)}>
                <i className={`fa ${tool.icon}`} aria-hidden="true" /> {t(strings, tool.key)}
              </button>
            ))}
          </span>
        ) : null}
      </div>

      <h3 className="rg-sb-range">
        {rangeLabel}
        {state.loading && data ? (
          <span className="rg-sb-busy">
            <i className="fa fa-spinner fa-spin" aria-hidden="true" />
            <span className="rg-sr-only">{t(strings, 'Board.Loading')}</span>
          </span>
        ) : null}
        {state.busy ? (
          <span className="rg-sb-busy">
            <i className="fa fa-spinner fa-spin" aria-hidden="true" /> {t(strings, 'Board.Saving')}
          </span>
        ) : null}
      </h3>

      {state.error === 'load' && data ? (
        <BoardError error="load" findings={[]} strings={strings} onDismiss={() => dispatch({ type: 'dismissError' })} onRetry={reload} />
      ) : state.error && state.error !== 'load' ? (
        <BoardError error={state.error} findings={state.findings} strings={strings} onDismiss={() => dispatch({ type: 'dismissError' })} />
      ) : null}

      {leaveUnavailable ? (
        <div className="alert alert-warning rg-sb-alert" role="status">
          <i className="fa fa-exclamation-triangle" aria-hidden="true" /> {t(strings, 'Board.LeaveUnavailable')}
        </div>
      ) : null}

      {state.picked ? (
        <div className="rg-sb-picked" role="status">
          <span>
            <i className="fa fa-hand-grab-o" aria-hidden="true" /> {t(strings, 'Board.AnnouncePicked', state.picked.name)}
          </span>
          <button type="button" className="btn btn-default btn-xs" onClick={() => dispatch({ type: 'cancel' })}>
            {t(strings, 'Board.Cancel')}
          </button>
        </div>
      ) : null}

      {!data && state.loading ? (
        <p className="rg-sb-loading" role="status">
          <i className="fa fa-spinner fa-spin" aria-hidden="true" /> {t(strings, 'Board.Loading')}
        </p>
      ) : null}

      {!data && !state.loading && state.error ? (
        <div className="alert alert-danger rg-sb-alert" role="alert">
          <span>{t(strings, 'Board.LoadFailed')}</span>
          <button type="button" className="btn btn-default btn-xs" onClick={reload}>
            {t(strings, 'Board.Retry')}
          </button>
        </div>
      ) : null}

      {data ? (
        <>
          <div className="rg-sb-stats">
            {tiles.map((tile) => (
              <button
                key={tile.key}
                type="button"
                className={`rg-sb-stat rg-sb-stat-${tile.tone}${state.filters.tile === tile.tile && tile.tile !== null ? ' rg-sb-stat-on' : ''}`}
                aria-pressed={tile.tile === null ? state.filters.tile === null : state.filters.tile === tile.tile}
                onClick={() => (tile.tile === null ? dispatch({ type: 'filterChanged', filters: { tile: null } }) : setTile(tile.tile))}
                title={tile.tile === null ? t(strings, 'Board.ClearFilter') : undefined}
              >
                <i className={`fa ${tile.icon}`} aria-hidden="true" />
                <span className="rg-sb-stat-value">{tile.value}</span>
                <span className="rg-sb-stat-label">{t(strings, tile.key)}</span>
              </button>
            ))}
          </div>

          <DndContext sensors={sensors} collisionDetection={collision} onDragStart={onDragStart} onDragEnd={onDragEnd} onDragCancel={onDragCancel}>
            <div className="rg-sb-body">
              {data.CanManage ? (
                <aside className="rg-sb-pool" aria-labelledby={`${ids}-pool`}>
                  <h4 id={`${ids}-pool`}>{t(strings, 'Board.Pool')}</h4>
                  <label htmlFor={`${ids}-search`} className="rg-sr-only">
                    {t(strings, 'Board.PoolSearch')}
                  </label>
                  <input
                    id={`${ids}-search`}
                    type="search"
                    className="form-control input-sm"
                    placeholder={t(strings, 'Board.PoolSearch')}
                    value={state.filters.text}
                    onChange={(e) => {
                      setPoolLimit(POOL_PAGE);
                      dispatch({ type: 'filterChanged', filters: { text: e.target.value } });
                    }}
                  />
                  <label htmlFor={`${ids}-role`}>{t(strings, 'Board.PoolRole')}</label>
                  <select
                    id={`${ids}-role`}
                    className="form-control input-sm"
                    value={state.filters.roleId}
                    onChange={(e) => dispatch({ type: 'filterChanged', filters: { roleId: Number(e.target.value) || 0 } })}
                  >
                    <option value={0}>{t(strings, 'Board.AllRoles')}</option>
                    {data.Roles.map((role) => (
                      <option key={role.RoleId} value={role.RoleId}>
                        {role.Name}
                      </option>
                    ))}
                  </select>
                  <div className="checkbox rg-sb-check">
                    <input
                      id={`${ids}-avail`}
                      type="checkbox"
                      checked={state.filters.onlyAvailable}
                      onChange={(e) => dispatch({ type: 'filterChanged', filters: { onlyAvailable: e.target.checked } })}
                    />
                    <label htmlFor={`${ids}-avail`}>{t(strings, 'Board.PoolOnlyAvailable')}</label>
                  </div>
                  <p className="rg-sb-hint">{t(strings, 'Board.PoolHint')}</p>
                  {visiblePool.length === 0 ? (
                    <p className="rg-sb-empty">{t(strings, 'Board.PoolEmpty')}</p>
                  ) : (
                    <ul className="rg-sb-pool-list">
                      {visiblePool.map((member) => (
                        <PoolItem
                          key={member.UserId}
                          member={member}
                          groupName={member.GroupId ? groupNameOf(data, 0, member.GroupId) : ''}
                          picked={!!state.picked && state.picked.shiftDayId === null && state.picked.userId === member.UserId}
                          dragActive={!!dragging}
                          onPick={(viaKeyboard) => pickFromPool(member, viaKeyboard)}
                        />
                      ))}
                    </ul>
                  )}
                  {pool.length > visiblePool.length ? (
                    <button type="button" className="btn btn-link btn-sm" onClick={() => setPoolLimit((limit) => limit + POOL_PAGE)}>
                      {t(strings, 'Board.PoolMore', Math.min(POOL_PAGE, pool.length - visiblePool.length))}
                    </button>
                  ) : null}
                </aside>
              ) : null}
              <div className="rg-sb-main">
                {state.tableView ? <BoardTable grid={grid} data={data} strings={strings} culture={culture} /> : renderGrid()}
              </div>
            </div>
            <DragOverlay dropAnimation={null}>
              {dragging ? (
                <div className="rg-sb-chip rg-sb-chip-overlay">
                  <span className="rg-sb-chip-name">{dragging.name}</span>
                </div>
              ) : null}
            </DragOverlay>
          </DndContext>

          {!state.tableView ? (
            <div className="rg-sb-print-only">
              <BoardTable grid={grid} data={data} strings={strings} culture={culture} />
            </div>
          ) : null}
        </>
      ) : null}

      <ChangeDialogs pending={state.pending} findings={state.findings} data={data} strings={strings} culture={culture} dispatch={dispatch} />

      {data && rosterDialog ? (
        <RosterChangeDialogs
          open={rosterDialog}
          data={data}
          anchor={anchor}
          shiftId={shiftId}
          groupId={groupId}
          strings={strings}
          culture={culture}
          onClose={() => setRosterDialog(null)}
          onApplied={(announcement) => {
            setRosterDialog(null);
            reload();
            announce(announcement);
          }}
        />
      ) : null}
    </div>
  );
}

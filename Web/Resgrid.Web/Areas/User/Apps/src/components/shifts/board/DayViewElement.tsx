import { useCallback, useEffect, useId, useMemo, useReducer, useRef, useState, type Dispatch } from 'react';
import { subscribeShiftRosterUpdates } from '../../../runtime/shiftRosterEvents';
import { useAnnouncer } from '../../shared/LiveRegion';
import { loadBoardDay } from './api';
import { boardReducer, buildGrid, initialBoardState, type BoardAction, type GridCell } from './boardReducer';
import { SegmentSources, type BoardDay, type BoardMember, type ShiftBoardData } from './boardTypes';
import { BoardError, ChangeDialogs, MemberBadges, announcementText, fillUrl, groupNameOf, memberNameOf, roleNameOf, useChangeSender } from './boardParts';
import { formatDateTime, formatLocalDate, formatTime, ianaZone } from './format';
import { t, type Strings } from './strings';
import './board.css';

/*
 * rg-shift-day-view (Shifts SM2): one shift day. Group sections with the needs still open, the seats and who is on, a timeline of who is
 * on duty across the day in the department's zone (partial, holdover, early relief, off and pending shown with icon and text), the
 * open-seats callout, and supervisor add / remove through the same scope chooser as the board.
 */

export interface DayViewElementProps {
  hostElement?: HTMLElement;
  strings?: Strings | null;
  shiftDayId?: number;
  departmentId?: number;
  /** The roster board; `{0}` or a date query parameter gets the day's date. */
  boardUrl?: string;
  culture?: string;
}

const HOUR = 3600000;

function segmentLabel(source: number, strings: Strings | null): string {
  switch (source) {
    case SegmentSources.Partial:
      return t(strings, 'Board.Partial');
    case SegmentSources.Holdover:
      return t(strings, 'Board.Holdover');
    case SegmentSources.EarlyRelief:
      return t(strings, 'Board.EarlyRelief');
    default:
      return '';
  }
}

function segmentClass(source: number): string {
  switch (source) {
    case SegmentSources.Partial:
      return ' rg-sb-seg-partial';
    case SegmentSources.Holdover:
      return ' rg-sb-seg-holdover';
    case SegmentSources.EarlyRelief:
      return ' rg-sb-seg-early';
    default:
      return '';
  }
}

function Timeline({ day, data, strings, culture }: { day: BoardDay; data: ShiftBoardData; strings: Strings | null; culture?: string }) {
  const zone = data.TimeZone;
  const windowStart = Date.parse(day.StartsOnUtc);
  const windowEnd = Date.parse(day.EndsOnUtc);
  const members = day.Groups.flatMap((g) => g.Members.map((m) => ({ member: m, groupId: g.GroupId })));
  let from = windowStart;
  let to = windowEnd;
  for (const { member } of members) {
    for (const segment of member.Segments) {
      from = Math.min(from, Date.parse(segment.StartsOnUtc));
      to = Math.max(to, Date.parse(segment.EndsOnUtc));
    }
  }
  const span = Math.max(to - from, HOUR);
  const pct = (value: number) => `${(((value - from) / span) * 100).toFixed(3)}%`;
  const width = (start: number, end: number) => `${((Math.max(end - start, 0) / span) * 100).toFixed(3)}%`;
  const hours = span / HOUR;
  const step = (hours <= 8 ? 1 : hours <= 16 ? 2 : hours <= 26 ? 3 : hours <= 50 ? 6 : 12) * HOUR;
  const ticks: number[] = [];
  for (let tick = Math.ceil(from / HOUR) * HOUR; tick <= to && ticks.length < 40; tick += step) {
    ticks.push(tick);
  }

  if (members.length === 0) {
    return null;
  }

  return (
    <section className="rg-sb-timeline" aria-labelledby={`tl-${day.ShiftDayId}`}>
      <h4 id={`tl-${day.ShiftDayId}`}>{t(strings, 'Day.Timeline')}</h4>
      <div className="rg-sb-tl-axis" aria-hidden="true">
        <span className="rg-sb-tl-name" />
        <span className="rg-sb-tl-track">
          {ticks.map((tick) => (
            <span key={tick} className="rg-sb-tl-tick" style={{ insetInlineStart: pct(tick) }}>
              {formatTime(new Date(tick).toISOString(), zone, culture)}
            </span>
          ))}
        </span>
      </div>
      <ol className="rg-sb-tl-rows" aria-label={t(strings, 'Day.TimelineLabel')}>
        {members.map(({ member, groupId }) => {
          const segments =
            member.Segments.length > 0
              ? member.Segments.map((s) => ({ start: Date.parse(s.StartsOnUtc), end: Date.parse(s.EndsOnUtc), source: s.Source }))
              : [{ start: windowStart, end: windowEnd, source: -1 }];
          const state = member.OnLeave ? ' rg-sb-seg-off' : member.Pending ? ' rg-sb-seg-pending' : '';
          const statusText = member.OnLeave ? t(strings, 'Board.Off') : member.Pending ? t(strings, 'Board.Pending') : '';
          return (
            <li key={`${groupId}:${member.UserId}`} className="rg-sb-tl-row">
              <span className="rg-sb-tl-name">
                {member.Name}
                {member.OnLeave ? (
                  <span className="rg-sb-badge rg-sb-badge-muted">
                    <i className="fa fa-plane" aria-hidden="true" /> {statusText}
                  </span>
                ) : member.Pending ? (
                  <span className="rg-sb-badge rg-sb-badge-warning">
                    <i className="fa fa-clock-o" aria-hidden="true" /> {statusText}
                  </span>
                ) : null}
              </span>
              <span className="rg-sb-tl-track">
                <span className="rg-sb-tl-window" style={{ insetInlineStart: pct(windowStart), width: width(windowStart, windowEnd) }} aria-hidden="true" />
                {segments.map((segment, index) => {
                  const label = segmentLabel(segment.source, strings);
                  const text = `${formatTime(new Date(segment.start).toISOString(), zone, culture)}–${formatTime(new Date(segment.end).toISOString(), zone, culture)}`;
                  return (
                    <span
                      key={index}
                      className={`rg-sb-seg${segmentClass(segment.source)}${state}`}
                      style={{ insetInlineStart: pct(segment.start), width: width(segment.start, segment.end) }}
                      title={[text, label, statusText].filter(Boolean).join(' · ')}
                    >
                      {label ? <i className={`fa ${segment.source === SegmentSources.Holdover ? 'fa-history' : segment.source === SegmentSources.EarlyRelief ? 'fa-fast-forward' : 'fa-adjust'}`} aria-hidden="true" /> : null}
                      <span className="rg-sr-only">{[text, label, statusText].filter(Boolean).join(', ')}</span>
                    </span>
                  );
                })}
              </span>
            </li>
          );
        })}
      </ol>
    </section>
  );
}

function GroupSection({
  cell,
  col,
  data,
  strings,
  dispatch,
  busy,
}: {
  cell: GridCell;
  col: number;
  data: ShiftBoardData;
  strings: Strings | null;
  dispatch: Dispatch<BoardAction>;
  busy: boolean;
}) {
  const id = useId();
  const [choice, setChoice] = useState('');
  const groupName = groupNameOf(data, cell.shiftId, cell.groupId || null) || t(strings, 'Board.NoGroup');
  const needs = cell.needs.filter((n) => n.Needed > 0);
  const onDay = new Set(cell.day.Groups.flatMap((g) => g.Members.filter((m) => !m.OnLeave).map((m) => m.UserId.toLowerCase())));
  const candidates = data.Members.filter((m) => !onDay.has(m.UserId.toLowerCase()) && (!cell.groupId || m.GroupId === cell.groupId || m.GroupId === 0));
  const others = data.Members.filter((m) => !onDay.has(m.UserId.toLowerCase()) && !candidates.includes(m));

  const add = () => {
    if (!choice) {
      return;
    }
    dispatch({ type: 'pick', userId: choice, shiftDayId: null, groupId: null });
    dispatch({ type: 'drop', row: 0, col, item: 0 });
    setChoice('');
  };

  return (
    <section className="rg-sb-daygroup" aria-labelledby={`${id}-h`}>
      <h4 id={`${id}-h`}>{groupName}</h4>
      <div className="rg-sb-daygroup-needs">
        <strong>{t(strings, 'Day.NeedsRemaining')}:</strong>{' '}
        {needs.length === 0 ? (
          <span className="rg-sb-filled">
            <i className="fa fa-check" aria-hidden="true" /> {t(strings, 'Day.AllFilled')}
          </span>
        ) : (
          needs.map((need) => (
            <span key={need.RoleId} className="rg-sb-badge rg-sb-badge-danger">
              <i className="fa fa-user-plus" aria-hidden="true" /> {t(strings, 'Board.NeedLine', roleNameOf(data, need.RoleId), need.Needed)}
            </span>
          ))
        )}
      </div>
      {cell.positions.length > 0 ? (
        <div className="rg-sb-dayseats">
          <strong>{t(strings, 'Board.Seats')}</strong>
          <ul>
            {cell.positions.map((position) => (
              <li key={position.ShiftPositionId} className={position.Shortfall > 0 ? 'rg-sb-seat-short' : ''}>
                <i className="fa fa-user-circle-o" aria-hidden="true" /> {position.Name}:{' '}
                {position.Seats.length > 0
                  ? position.Seats.map((seat) => memberNameOf(data, seat.UserId) + (seat.Acting ? ` (${t(strings, 'Board.Acting')})` : '')).join(', ')
                  : t(strings, 'Board.SeatOpen')}
                {position.Shortfall > 0 ? (
                  <span className="rg-sb-badge rg-sb-badge-danger">
                    <i className="fa fa-exclamation" aria-hidden="true" /> {t(strings, 'Board.SeatShort', position.Shortfall)}
                  </span>
                ) : null}
              </li>
            ))}
          </ul>
        </div>
      ) : null}
      {cell.members.length === 0 ? (
        <p className="rg-sb-empty">{t(strings, 'Day.NoMembers')}</p>
      ) : (
        <ul className="rg-sb-daymembers">
          {cell.members.map((member: BoardMember) => (
            <li key={member.UserId} className={member.OnLeave ? 'rg-sb-chip-off' : ''}>
              <span className="rg-sb-chip-name">{member.Name}</span>
              <MemberBadges member={member} strings={strings} data={data} />
              {member.Conflicts.length > 0 || member.CertificationWarnings.length > 0 ? (
                <ul className="rg-sb-warnlist">
                  {member.CertificationWarnings.map((w, i) => (
                    <li key={`c${i}`}>{t(strings, 'Day.CertLine', roleNameOf(data, w.RoleId), w.Reason ?? '')}</li>
                  ))}
                  {member.Conflicts.map((c, i) => (
                    <li key={`x${i}`}>
                      {t(strings, 'Day.ConflictLine', c.Label ?? '', formatDateTime(c.StartsOnUtc, data.TimeZone), formatDateTime(c.EndsOnUtc, data.TimeZone))}
                    </li>
                  ))}
                </ul>
              ) : null}
              {cell.canManage ? (
                <button
                  type="button"
                  className="btn btn-default btn-xs rg-sb-dayremove"
                  disabled={busy}
                  onClick={() => dispatch({ type: 'requestRemove', userId: member.UserId, shiftDayId: cell.shiftDayId })}
                >
                  <i className="fa fa-times" aria-hidden="true" /> {t(strings, 'Day.Remove')}
                  <span className="rg-sr-only"> {member.Name}</span>
                </button>
              ) : null}
            </li>
          ))}
        </ul>
      )}
      {cell.canManage ? (
        <div className="rg-sb-dayadd">
          <label htmlFor={`${id}-add`}>
            {t(strings, 'Day.AddMember')} ({t(strings, 'Day.AddTo')} {groupName})
          </label>
          <span className="rg-sb-dayadd-row">
            <select id={`${id}-add`} className="form-control input-sm" value={choice} onChange={(e) => setChoice(e.target.value)}>
              <option value="">{t(strings, 'Day.ChooseMember')}</option>
              {candidates.map((m) => (
                <option key={m.UserId} value={m.UserId}>
                  {m.Name}
                </option>
              ))}
              {others.length > 0 ? (
                <optgroup label={t(strings, 'Board.AllGroups')}>
                  {others.map((m) => (
                    <option key={m.UserId} value={m.UserId}>
                      {m.Name}
                    </option>
                  ))}
                </optgroup>
              ) : null}
            </select>
            <button type="button" className="btn btn-primary btn-sm" disabled={!choice || busy} onClick={add}>
              <i className="fa fa-plus" aria-hidden="true" /> {t(strings, 'Day.Add')}
            </button>
          </span>
        </div>
      ) : null}
    </section>
  );
}

export default function DayViewElement(props: DayViewElementProps) {
  const strings = props.strings ?? null;
  const culture = props.culture || undefined;
  const shiftDayId = props.shiftDayId || 0;
  const [state, dispatch] = useReducer(boardReducer, undefined, () => initialBoardState('', 'day'));
  const [reloadToken, setReloadToken] = useState(0);
  const [notFound, setNotFound] = useState(false);
  const [announce, liveRegion] = useAnnouncer();
  const reload = useCallback(() => setReloadToken((value) => value + 1), []);
  const anchorRef = useRef('');

  useEffect(() => {
    if (!shiftDayId) {
      setNotFound(true);
      return undefined;
    }
    let live = true;
    dispatch({ type: 'loading' });
    loadBoardDay(shiftDayId)
      .then((result) => {
        if (!live) {
          return;
        }
        const day = result?.Data?.Days?.find((d) => d.ShiftDayId === shiftDayId);
        if (!result?.Data || !day) {
          setNotFound((result?.Status ?? '').toLowerCase() === 'not_found' || !!result?.Data);
          dispatch({ type: 'loadFailed', error: 'load' });
          return;
        }
        setNotFound(false);
        dispatch({ type: 'loaded', data: result.Data });
        // setAnchor clears a pick or an open dialog: only on the first load (a realtime refresh keeps them).
        if (anchorRef.current !== day.Date) {
          anchorRef.current = day.Date;
          dispatch({ type: 'setAnchor', anchor: day.Date });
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
  }, [shiftDayId, reloadToken]);

  useEffect(() => {
    if (!props.departmentId || !shiftDayId) {
      return undefined;
    }
    return subscribeShiftRosterUpdates(props.departmentId, () => reload(), { shiftDayId });
  }, [props.departmentId, shiftDayId, reload]);

  useChangeSender(state.pending, dispatch, reload);

  useEffect(() => {
    if (state.announcement) {
      announce(announcementText(strings, state.announcement.key, state.announcement.args, culture));
    }
  }, [state.announcement, announce, strings, culture]);

  const grid = useMemo(() => buildGrid(state), [state.data, state.anchor, state.filters]); // eslint-disable-line react-hooks/exhaustive-deps
  const data = state.data;
  const day = data?.Days.find((d) => d.ShiftDayId === shiftDayId) ?? null;
  const shift = day ? data?.Shifts.find((s) => s.ShiftId === day.ShiftId) : undefined;
  const cells = (grid.rows[0]?.cells ?? []).filter((c): c is GridCell => !!c);
  const back = day ? fillUrl(props.boardUrl, 'date', day.Date) : props.boardUrl || '';
  const zone = data?.TimeZone ?? null;
  const zoneShown = ianaZone(zone) ?? Intl.DateTimeFormat().resolvedOptions().timeZone;
  const openSeats = day ? day.Positions.filter((p) => p.IsRequired && p.Shortfall > 0).reduce((sum, p) => sum + p.Shortfall, 0) : 0;

  return (
    <div className="rg-sb rg-sb-dayview">
      {liveRegion}
      {back ? (
        <a className="rg-sb-back" href={back}>
          <i className="fa fa-arrow-left" aria-hidden="true" /> {t(strings, 'Day.Back')}
        </a>
      ) : null}

      {!data && state.loading ? (
        <p className="rg-sb-loading" role="status">
          <i className="fa fa-spinner fa-spin" aria-hidden="true" /> {t(strings, 'Day.Loading')}
        </p>
      ) : null}

      {!day && !state.loading && (state.error || notFound) ? (
        <div className={`alert ${notFound ? 'alert-warning' : 'alert-danger'} rg-sb-alert`} role="alert">
          <span>{t(strings, notFound ? 'Day.NotFound' : 'Board.LoadFailed')}</span>
          {!notFound ? (
            <button type="button" className="btn btn-default btn-xs" onClick={reload}>
              {t(strings, 'Board.Retry')}
            </button>
          ) : null}
        </div>
      ) : null}

      {data && day ? (
        <>
          <header className="rg-sb-dayhead">
            <span className="rg-sb-swatch" style={{ background: shift?.Color || '#1c84c6' }} aria-hidden="true" />
            <div>
              <h3>
                {shift?.Name} <small>{formatLocalDate(day.Date, culture, 'long')}</small>
              </h3>
              <p>
                {t(strings, 'Day.Window', formatDateTime(day.StartsOnUtc, zone, culture), formatDateTime(day.EndsOnUtc, zone, culture))}{' '}
                {day.IsPast ? <span className="rg-sb-badge rg-sb-badge-muted">{t(strings, 'Board.Past')}</span> : null}
                {day.IsActive && !day.IsPast ? (
                  <span className="rg-sb-badge rg-sb-badge-success">
                    <i className="fa fa-play" aria-hidden="true" /> {t(strings, 'Board.Running')}
                  </span>
                ) : null}
                {state.busy ? (
                  <span className="rg-sb-busy">
                    <i className="fa fa-spinner fa-spin" aria-hidden="true" /> {t(strings, 'Board.Saving')}
                  </span>
                ) : null}
              </p>
              <p className="rg-sb-hint">{t(strings, 'Day.ZoneNote', zoneShown)}</p>
            </div>
          </header>

          <BoardError
            error={state.error === 'load' ? null : state.error}
            findings={state.findings}
            strings={strings}
            onDismiss={() => dispatch({ type: 'dismissError' })}
          />

          {day.LeaveUnavailable ? (
            <div className="alert alert-warning rg-sb-alert" role="status">
              <i className="fa fa-exclamation-triangle" aria-hidden="true" /> {t(strings, 'Board.LeaveUnavailable')}
            </div>
          ) : null}

          {openSeats > 0 || day.OpenSlots > 0 ? (
            <div className="alert alert-warning rg-sb-alert rg-sb-callout" role="status">
              <i className="fa fa-user-plus" aria-hidden="true" />
              <span>
                {openSeats > 0 ? t(strings, 'Day.SeatsOpen', openSeats) : null} {day.OpenSlots > 0 ? t(strings, 'Day.OpenSlots', day.OpenSlots) : null}
              </span>
            </div>
          ) : null}

          <Timeline day={day} data={data} strings={strings} culture={culture} />

          <div className="rg-sb-daygroups">
            {cells.map((cell) => (
              <GroupSection
                key={cell.key}
                cell={cell}
                col={(grid.rows[0]?.cells ?? []).indexOf(cell)}
                data={data}
                strings={strings}
                dispatch={dispatch}
                busy={state.busy}
              />
            ))}
          </div>
        </>
      ) : null}

      <ChangeDialogs pending={state.pending} findings={state.findings} data={data} strings={strings} culture={culture} dispatch={dispatch} />
    </div>
  );
}

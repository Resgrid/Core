import { useId, useMemo, useRef, useState, type KeyboardEvent } from 'react';
import { ConfirmDialog } from '../../shared/overlays';
import { deletePosition, savePosition, shiftWrite, type ShiftWriteResult } from './api';
import { addDays } from './boardReducer';
import { fillUrl, todayLocal, validDay } from './boardParts';
import { contrastOn, formatLocalDate, formatMinute } from './format';
import { errorText, t, type Strings } from './strings';
import './board.css';

/*
 * rg-shift-editor (Shifts SM2): one page for a shift. Basics, times (start + length, StartMinuteOfDay / DurationMinutes), type, groups
 * and role needs, standing roster, seats (when rotations are on) and days (a month grid; days that started are locked, removing days
 * asks first). Save = CreateShift or UpdateShift, SetShiftGroups, the AddShiftDays / RemoveShiftDays diff, then the seat diff.
 */

export interface EditorRoleNeed {
  RoleId: number;
  Required: number;
}

export interface EditorGroup {
  GroupId: number;
  Roles: EditorRoleNeed[];
}

export interface EditorPerson {
  UserId: string;
  GroupId: number;
}

export interface EditorPosition {
  ShiftPositionId: number;
  DepartmentGroupId: number | null;
  Name: string;
  RequiredRoleId: number | null;
  UnitId: number | null;
  MinimumCount: number;
  IsRequired: boolean;
  QualificationMode: number;
  ActiveFromMinute: number | null;
  ActiveToMinute: number | null;
  SortOrder: number;
}

export interface EditorInitial {
  ShiftId: number;
  Name: string;
  Code: string | null;
  Color: string | null;
  AssignmentType: number;
  RequireApproval: boolean;
  StartMinuteOfDay: number | null;
  DurationMinutes: number | null;
  SignupOnly: boolean;
  Groups: EditorGroup[];
  Personnel: EditorPerson[];
  Days: string[];
  LockedDays: string[];
  Positions: EditorPosition[];
  PositionsEnabled: boolean;
  Today: string;
  TimeZone: string | null;
  Lookups: {
    Groups: { GroupId: number; Name: string }[];
    Roles: { RoleId: number; Name: string }[];
    Members: { UserId: string; Name: string; GroupId: number }[];
    Units: { UnitId: number; Name: string; GroupId: number }[];
  };
  DetailsUrl: string | null;
}

export interface ShiftEditorElementProps {
  hostElement?: HTMLElement;
  strings?: Strings | null;
  initial?: Partial<EditorInitial> | null;
  returnUrl?: string;
  culture?: string;
}

const ASSIGNED = 0;
const SIGNUP = 1;
const MAX_MINUTES = 336 * 60;

interface Baseline {
  days: string[];
  groups: string;
  personnel: string;
  positions: EditorPosition[];
}

function normalize(initial: Partial<EditorInitial> | null | undefined): EditorInitial {
  const value = initial ?? {};
  return {
    ShiftId: value.ShiftId ?? 0,
    Name: value.Name ?? '',
    Code: value.Code ?? '',
    Color: value.Color || '#1c84c6',
    AssignmentType: value.SignupOnly ? SIGNUP : value.AssignmentType ?? ASSIGNED,
    RequireApproval: !!value.RequireApproval,
    StartMinuteOfDay: value.StartMinuteOfDay ?? (value.ShiftId ? null : 7 * 60),
    DurationMinutes: value.DurationMinutes ?? (value.ShiftId ? null : 12 * 60),
    SignupOnly: !!value.SignupOnly,
    Groups: (value.Groups ?? []).map((g) => ({ GroupId: g.GroupId, Roles: (g.Roles ?? []).map((r) => ({ RoleId: r.RoleId, Required: r.Required })) })),
    Personnel: (value.Personnel ?? []).map((p) => ({ UserId: p.UserId, GroupId: p.GroupId ?? 0 })),
    Days: [...(value.Days ?? [])].map((d) => d.slice(0, 10)).sort(),
    LockedDays: (value.LockedDays ?? []).map((d) => d.slice(0, 10)),
    Positions: (value.Positions ?? []).map((p, index) => ({ ...p, SortOrder: p.SortOrder ?? index })),
    PositionsEnabled: !!value.PositionsEnabled,
    Today: validDay(value.Today ?? '') ?? todayLocal(),
    TimeZone: value.TimeZone ?? null,
    Lookups: {
      Groups: value.Lookups?.Groups ?? [],
      Roles: value.Lookups?.Roles ?? [],
      Members: value.Lookups?.Members ?? [],
      Units: value.Lookups?.Units ?? [],
    },
    DetailsUrl: value.DetailsUrl ?? null,
  };
}

function minuteToTime(minute: number | null): string {
  if (minute === null || minute < 0) {
    return '';
  }
  return `${String(Math.floor(minute / 60) % 24).padStart(2, '0')}:${String(minute % 60).padStart(2, '0')}`;
}

function timeToMinute(value: string): number | null {
  const match = /^(\d{1,2}):(\d{2})/.exec(value);
  if (!match) {
    return null;
  }
  return Number(match[1]) * 60 + Number(match[2]);
}

function cleanGroups(groups: EditorGroup[]): EditorGroup[] {
  return groups
    .filter((g) => g.GroupId > 0)
    .map((g) => ({ GroupId: g.GroupId, Roles: g.Roles.filter((r) => r.RoleId > 0 && r.Required > 0) }));
}

function cleanPersonnel(personnel: EditorPerson[], groups: EditorGroup[]): EditorPerson[] {
  const groupIds = new Set(groups.map((g) => g.GroupId));
  const seen = new Set<string>();
  return personnel
    .filter((p) => p.UserId)
    .filter((p) => {
      const key = p.UserId.toLowerCase();
      if (seen.has(key)) {
        return false;
      }
      seen.add(key);
      return true;
    })
    .map((p) => ({ UserId: p.UserId, GroupId: groupIds.has(p.GroupId) ? p.GroupId : 0 }));
}

function samePosition(a: EditorPosition, b: EditorPosition): boolean {
  return JSON.stringify(a) === JSON.stringify(b);
}

function monthOf(day: string): string {
  return day.slice(0, 7);
}

function shiftMonth(month: string, step: number): string {
  const [y, m] = month.split('-').map((x) => Number(x));
  const date = new Date(Date.UTC(y, m - 1 + step, 1));
  return date.toISOString().slice(0, 7);
}

function monthDays(month: string): { leading: number; days: string[] } {
  const [y, m] = month.split('-').map((x) => Number(x));
  const first = new Date(Date.UTC(y, m - 1, 1));
  const count = new Date(Date.UTC(y, m, 0)).getUTCDate();
  const days: string[] = [];
  for (let d = 1; d <= count; d += 1) {
    days.push(`${month}-${String(d).padStart(2, '0')}`);
  }
  return { leading: first.getUTCDay(), days };
}

function weekdayNames(culture?: string): string[] {
  const format = new Intl.DateTimeFormat(culture || undefined, { weekday: 'short', timeZone: 'UTC' });
  // 2023-01-01 was a Sunday.
  return Array.from({ length: 7 }, (_, i) => format.format(new Date(Date.UTC(2023, 0, 1 + i))));
}

function monthTitle(month: string, culture?: string): string {
  const [y, m] = month.split('-').map((x) => Number(x));
  return new Intl.DateTimeFormat(culture || undefined, { month: 'long', year: 'numeric', timeZone: 'UTC' }).format(new Date(Date.UTC(y, m - 1, 15)));
}

type ConfirmKind = { kind: 'removeDays'; count: number } | { kind: 'removeAll' };

export default function ShiftEditorElement(props: ShiftEditorElementProps) {
  const strings = props.strings ?? null;
  const culture = props.culture || undefined;
  const id = useId();
  const start = useMemo(() => normalize(props.initial), []); // eslint-disable-line react-hooks/exhaustive-deps

  const [shiftId, setShiftId] = useState(start.ShiftId);
  const [name, setName] = useState(start.Name);
  const [code, setCode] = useState(start.Code ?? '');
  const [color, setColor] = useState(start.Color ?? '#1c84c6');
  const [assignmentType, setAssignmentType] = useState(start.AssignmentType);
  const [requireApproval, setRequireApproval] = useState(start.RequireApproval);
  const [startTime, setStartTime] = useState(minuteToTime(start.StartMinuteOfDay));
  const [lengthHours, setLengthHours] = useState(start.DurationMinutes !== null ? String(Math.floor(start.DurationMinutes / 60)) : '');
  const [lengthMinutes, setLengthMinutes] = useState(start.DurationMinutes !== null ? String(start.DurationMinutes % 60) : '0');
  // SF-18: started days keep the times they ran with unless the editor ticks this (UpdateShift ApplyTimesToPastDays; audited).
  const [applyToPast, setApplyToPast] = useState(false);
  const [groups, setGroups] = useState<EditorGroup[]>(start.Groups);
  const [personnel, setPersonnel] = useState<EditorPerson[]>(start.Personnel);
  const [positions, setPositions] = useState<EditorPosition[]>(start.Positions);
  const [days, setDays] = useState<string[]>(start.Days);
  const [baseline, setBaseline] = useState<Baseline>({
    days: start.Days,
    groups: JSON.stringify(cleanGroups(start.Groups)),
    personnel: JSON.stringify(cleanPersonnel(start.Personnel, start.Groups)),
    positions: start.Positions,
  });
  const [month, setMonth] = useState(monthOf(start.Days.find((d) => d >= start.Today) ?? start.Today));
  const [focusDay, setFocusDay] = useState(start.Today);
  const [saving, setSaving] = useState(false);
  const [error, setError] = useState<string | null>(null);
  const [saved, setSaved] = useState<string | null>(null);
  const [confirm, setConfirm] = useState<ConfirmKind | null>(null);
  const confirmResolve = useRef<((ok: boolean) => void) | null>(null);
  const calendarRef = useRef<HTMLDivElement | null>(null);

  const isNew = shiftId === 0;
  const locked = useMemo(() => new Set(start.LockedDays), [start.LockedDays]);
  const isLocked = (day: string) => locked.has(day) || day < start.Today;
  const daySet = useMemo(() => new Set(days), [days]);
  const contrast = contrastOn(color);

  const startMinute = timeToMinute(startTime);
  const duration = (Number(lengthHours) || 0) * 60 + (Number(lengthMinutes) || 0);
  const durationValid = duration >= 1 && duration <= MAX_MINUTES;
  const preview = (() => {
    if (startMinute === null || !durationValid) {
      return '';
    }
    const end = startMinute + duration;
    const offset = Math.floor(end / 1440);
    const suffix = offset === 0 ? '' : offset === 1 ? t(strings, 'Editor.NextDay') : t(strings, 'Editor.LaterDay', offset);
    return t(strings, 'Editor.WindowPreview', formatMinute(startMinute, culture), formatMinute(end % 1440, culture), suffix);
  })();

  const lookupGroupName = (groupId: number) => start.Lookups.Groups.find((g) => g.GroupId === groupId)?.Name ?? '';
  const chosenGroups = groups.filter((g) => g.GroupId > 0);

  const askConfirm = (kind: ConfirmKind) =>
    new Promise<boolean>((resolve) => {
      confirmResolve.current = resolve;
      setConfirm(kind);
    });

  const closeConfirm = (ok: boolean) => {
    const resolve = confirmResolve.current;
    confirmResolve.current = null;
    setConfirm(null);
    resolve?.(ok);
  };

  // ---------- Days ----------

  const toggleDay = (day: string) => {
    if (isLocked(day)) {
      return;
    }
    setDays((current) => (current.includes(day) ? current.filter((d) => d !== day) : [...current, day].sort()));
  };

  const onCalendarKey = (event: KeyboardEvent<HTMLDivElement>) => {
    const moves: Record<string, number> = { ArrowLeft: -1, ArrowRight: 1, ArrowUp: -7, ArrowDown: 7 };
    const step = moves[event.key];
    if (step === undefined) {
      return;
    }
    event.preventDefault();
    const next = addDays(focusDay, step);
    setFocusDay(next);
    if (monthOf(next) !== month) {
      setMonth(monthOf(next));
    }
    requestAnimationFrame(() => calendarRef.current?.querySelector<HTMLElement>(`[data-day="${next}"]`)?.focus());
  };

  // ---------- Save ----------

  const fail = (code: string) => {
    setError(errorText(strings, 'Editor', code));
    setSaving(false);
  };

  const save = async () => {
    setError(null);
    setSaved(null);
    if (!name.trim()) {
      setError(t(strings, 'Editor.NameRequired'));
      return;
    }
    if (startTime && startMinute === null) {
      setError(errorText(strings, 'Editor', 'start_time_invalid'));
      return;
    }
    if (startMinute !== null && !durationValid) {
      setError(errorText(strings, 'Editor', 'duration_out_of_range'));
      return;
    }

    const groupsOut = cleanGroups(groups);
    const personnelOut = assignmentType === ASSIGNED ? cleanPersonnel(personnel, groupsOut) : [];
    const added = days.filter((d) => !baseline.days.includes(d));
    const removed = baseline.days.filter((d) => !daySet.has(d) && !isLocked(d));

    if (!isNew && removed.length > 0) {
      const ok = await askConfirm({ kind: 'removeDays', count: removed.length });
      if (!ok) {
        return;
      }
    }

    setSaving(true);
    const times = { StartMinuteOfDay: startMinute, DurationMinutes: startMinute !== null ? duration : null };
    let currentId = shiftId;
    const totals = { added: 0, removed: 0, kept: 0 };
    const count = (result: ShiftWriteResult) => {
      totals.added += result.DaysAdded ?? 0;
      totals.removed += result.DaysRemoved ?? 0;
      totals.kept = result.DaysKept ?? totals.kept;
    };

    try {
      if (isNew) {
        const created = await shiftWrite('CreateShift', {
          Name: name.trim(),
          Code: code.trim(),
          Color: color,
          AssignmentType: assignmentType,
          RequireApproval: requireApproval,
          ...times,
          Days: days,
          Groups: groupsOut,
          Personnel: personnelOut,
        });
        if (created.ErrorCode) {
          return fail(created.ErrorCode);
        }
        currentId = Number(created.Id) || 0;
        if (!currentId) {
          return fail('invalid_request');
        }
        count(created);
        setShiftId(currentId);
      } else {
        const personnelChanged = JSON.stringify(personnelOut) !== baseline.personnel;
        const updated = await shiftWrite('UpdateShift', {
          ShiftId: currentId,
          Name: name.trim(),
          Code: code.trim(),
          Color: color,
          RequireApproval: requireApproval,
          ...times,
          ApplyTimesToPastDays: applyToPast,
          Personnel: personnelChanged ? personnelOut : null,
        });
        if (updated.ErrorCode) {
          return fail(updated.ErrorCode);
        }

        if (JSON.stringify(groupsOut) !== baseline.groups) {
          const grouped = await shiftWrite('SetShiftGroups', { ShiftId: currentId, Groups: groupsOut });
          if (grouped.ErrorCode) {
            return fail(grouped.ErrorCode);
          }
        }

        if (added.length > 0) {
          const result = await shiftWrite('AddShiftDays', { ShiftId: currentId, Days: added });
          if (result.ErrorCode) {
            return fail(result.ErrorCode);
          }
          count(result);
        }

        if (removed.length > 0) {
          let result = await shiftWrite('RemoveShiftDays', { ShiftId: currentId, Days: removed, ConfirmRemoveAll: false });
          if (result.ErrorCode === 'remove_all_confirm_required') {
            const ok = await askConfirm({ kind: 'removeAll' });
            if (!ok) {
              setSaving(false);
              setDays((current) => [...current, ...removed.filter((d) => !current.includes(d))].sort());
              return;
            }
            result = await shiftWrite('RemoveShiftDays', { ShiftId: currentId, Days: removed, ConfirmRemoveAll: true });
          }
          if (result.ErrorCode) {
            return fail(result.ErrorCode);
          }
          count(result);
        }
      }

      // Seats (SM3): save new and changed, delete the ones taken out.
      let nextPositions = positions;
      if (start.PositionsEnabled) {
        const keptIds = new Set(positions.map((p) => p.ShiftPositionId).filter((x) => x > 0));
        for (const old of baseline.positions) {
          if (old.ShiftPositionId > 0 && !keptIds.has(old.ShiftPositionId)) {
            const deleted = await deletePosition(old.ShiftPositionId);
            if (!deleted?.Data?.Success) {
              setError(t(strings, 'Editor.SeatError', deleted?.Data?.Error || old.Name));
            }
          }
        }
        nextPositions = [];
        for (const [index, position] of positions.entries()) {
          const before = baseline.positions.find((p) => p.ShiftPositionId === position.ShiftPositionId && p.ShiftPositionId > 0);
          const value = { ...position, SortOrder: index };
          if (!position.Name.trim()) {
            continue;
          }
          if (before && samePosition(before, value)) {
            nextPositions.push(value);
            continue;
          }
          const result = await savePosition({ ...value, Name: value.Name.trim(), ShiftId: currentId });
          if (result?.Data?.Success) {
            nextPositions.push({ ...value, ShiftPositionId: result.Data.Id || value.ShiftPositionId });
          } else {
            nextPositions.push(value);
            setError(t(strings, 'Editor.SeatError', result?.Data?.Error || result?.Data?.GridError || value.Name));
          }
        }
        setPositions(nextPositions);
      }

      setBaseline({
        days: [...days],
        groups: JSON.stringify(groupsOut),
        personnel: JSON.stringify(personnelOut),
        positions: nextPositions,
      });
      setSaved(
        totals.added || totals.removed || totals.kept
          ? t(strings, 'Editor.SavedWithDays', totals.added, totals.removed, totals.kept)
          : t(strings, 'Editor.Saved'),
      );
      setSaving(false);
    } catch {
      fail('network');
    }
  };

  // ---------- Render ----------

  const { leading, days: monthList } = monthDays(month);
  const names = weekdayNames(culture);
  const detailsLink = !isNew ? fillUrl(start.DetailsUrl, 'shiftId', shiftId) : '';
  const signupLocked = start.SignupOnly || !isNew;

  return (
    <form
      className="rg-sb rg-sb-editor"
      onSubmit={(e) => {
        e.preventDefault();
        void save();
      }}
      noValidate
    >
      <h2 className="rg-sb-editor-title">{t(strings, isNew ? 'Editor.TitleNew' : 'Editor.TitleEdit')}</h2>

      {error ? (
        <div className="alert alert-danger rg-sb-alert" role="alert">
          <i className="fa fa-exclamation-circle" aria-hidden="true" /> {error}
        </div>
      ) : null}
      {saved ? (
        <div className="alert alert-success rg-sb-alert" role="status">
          <span>
            <i className="fa fa-check" aria-hidden="true" /> {saved}
          </span>
          <span className="rg-sb-alert-actions">
            {detailsLink ? (
              <a href={detailsLink} className="btn btn-default btn-xs">
                {t(strings, 'Editor.OpenDetails')}
              </a>
            ) : null}
            {props.returnUrl ? (
              <a href={props.returnUrl} className="btn btn-default btn-xs">
                {t(strings, 'Editor.BackToShifts')}
              </a>
            ) : null}
          </span>
        </div>
      ) : null}

      <fieldset className="rg-sb-section">
        <legend>{t(strings, 'Editor.Basics')}</legend>
        <div className="rg-sb-fields">
          <div className="form-group">
            <label htmlFor={`${id}-name`}>{t(strings, 'Editor.Name')}</label>
            <input id={`${id}-name`} className="form-control" value={name} maxLength={100} required onChange={(e) => setName(e.target.value)} />
          </div>
          <div className="form-group">
            <label htmlFor={`${id}-code`}>{t(strings, 'Editor.Code')}</label>
            <input
              id={`${id}-code`}
              className="form-control"
              value={code}
              maxLength={10}
              aria-describedby={`${id}-code-hint`}
              onChange={(e) => setCode(e.target.value)}
            />
            <span id={`${id}-code-hint`} className="help-block">
              {t(strings, 'Editor.CodeHint')}
            </span>
          </div>
          <div className="form-group">
            <label htmlFor={`${id}-color`}>{t(strings, 'Editor.Color')}</label>
            <span className="rg-sb-color-row">
              <input id={`${id}-color`} type="color" className="rg-sb-color" value={color} aria-describedby={`${id}-contrast`} onChange={(e) => setColor(e.target.value)} />
              <span className="rg-sb-color-sample" style={{ background: color, color: contrast.text }}>
                {code || name || 'Aa'}
              </span>
            </span>
            <span id={`${id}-contrast`} className={`help-block ${contrast.ok ? '' : 'text-warning'}`}>
              <i className={`fa ${contrast.ok ? 'fa-check' : 'fa-exclamation-triangle'}`} aria-hidden="true" />{' '}
              {t(strings, contrast.ok ? 'Editor.ContrastOk' : 'Editor.ContrastLow')}
            </span>
          </div>
        </div>
      </fieldset>

      <fieldset className="rg-sb-section">
        <legend>{t(strings, 'Editor.Times')}</legend>
        <div className="rg-sb-fields">
          <div className="form-group">
            <label htmlFor={`${id}-start`}>{t(strings, 'Editor.Start')}</label>
            <input id={`${id}-start`} type="time" className="form-control" value={startTime} onChange={(e) => setStartTime(e.target.value)} />
          </div>
          <div className="form-group">
            <label htmlFor={`${id}-hours`}>{t(strings, 'Editor.LengthHours')}</label>
            <input id={`${id}-hours`} type="number" min={0} max={336} className="form-control" value={lengthHours} onChange={(e) => setLengthHours(e.target.value)} />
          </div>
          <div className="form-group">
            <label htmlFor={`${id}-minutes`}>{t(strings, 'Editor.LengthMinutes')}</label>
            <input
              id={`${id}-minutes`}
              type="number"
              min={0}
              max={59}
              step={5}
              className="form-control"
              value={lengthMinutes}
              onChange={(e) => setLengthMinutes(e.target.value)}
            />
          </div>
        </div>
        <p className="rg-sb-preview" aria-live="polite">
          {preview ? (
            <>
              <i className="fa fa-clock-o" aria-hidden="true" /> {preview}
            </>
          ) : null}
        </p>
        <p className="help-block">{t(strings, 'Editor.DstNote')}</p>
        {!isNew ? (
          <div className="checkbox">
            <label htmlFor={`${id}-past`}>
              <input id={`${id}-past`} type="checkbox" checked={applyToPast} onChange={(e) => setApplyToPast(e.target.checked)} aria-describedby={`${id}-past-help`} />{' '}
              {t(strings, 'Editor.ApplyToPast')}
            </label>
            <p id={`${id}-past-help`} className="help-block">
              {t(strings, 'Editor.ApplyToPastHelp')}
            </p>
          </div>
        ) : null}
      </fieldset>

      <fieldset className="rg-sb-section">
        <legend>{t(strings, 'Editor.Type')}</legend>
        <div className="rg-sb-fields">
          <label className="rg-sh-choice" htmlFor={`${id}-assigned`}>
            <input
              id={`${id}-assigned`}
              type="radio"
              name={`${id}-type`}
              checked={assignmentType === ASSIGNED}
              disabled={signupLocked}
              onChange={() => setAssignmentType(ASSIGNED)}
            />
            <span>{t(strings, 'Editor.Assigned')}</span>
          </label>
          <label className="rg-sh-choice" htmlFor={`${id}-signup`}>
            <input
              id={`${id}-signup`}
              type="radio"
              name={`${id}-type`}
              checked={assignmentType === SIGNUP}
              disabled={!isNew}
              onChange={() => setAssignmentType(SIGNUP)}
            />
            <span>{t(strings, 'Editor.Signup')}</span>
          </label>
        </div>
        {start.SignupOnly ? <p className="help-block">{t(strings, 'Editor.SignupOnly')}</p> : null}
        {/* The input sits inside its label: Bootstrap's .checkbox pulls a bare input 20px left, outside the section. */}
        <div className="checkbox">
          <label htmlFor={`${id}-approval`}>
            <input id={`${id}-approval`} type="checkbox" checked={requireApproval} onChange={(e) => setRequireApproval(e.target.checked)} />{' '}
            {t(strings, 'Editor.RequireApproval')}
          </label>
        </div>
      </fieldset>

      <fieldset className="rg-sb-section">
        <legend>{t(strings, 'Editor.Groups')}</legend>
        {groups.length === 0 ? <p className="rg-sb-empty">{t(strings, 'Editor.NoGroups')}</p> : null}
        {groups.map((group, gi) => {
          const taken = new Set(groups.filter((_, i) => i !== gi).map((g) => g.GroupId));
          return (
            <div key={gi} className="rg-sb-editgroup">
              <div className="rg-sb-fields">
                <div className="form-group">
                  <label htmlFor={`${id}-g${gi}`}>{t(strings, 'Board.Group')}</label>
                  <select
                    id={`${id}-g${gi}`}
                    className="form-control"
                    value={group.GroupId}
                    onChange={(e) => setGroups((current) => current.map((g, i) => (i === gi ? { ...g, GroupId: Number(e.target.value) || 0 } : g)))}
                  >
                    <option value={0}>{t(strings, 'Editor.ChooseGroup')}</option>
                    {start.Lookups.Groups.filter((g) => !taken.has(g.GroupId)).map((g) => (
                      <option key={g.GroupId} value={g.GroupId}>
                        {g.Name}
                      </option>
                    ))}
                  </select>
                </div>
                <button type="button" className="btn btn-default btn-sm rg-sb-inline-btn" onClick={() => setGroups((current) => current.filter((_, i) => i !== gi))}>
                  <i className="fa fa-trash" aria-hidden="true" /> {t(strings, 'Editor.RemoveGroup')}
                </button>
              </div>
              {group.Roles.map((role, ri) => (
                <div key={ri} className="rg-sb-fields rg-sb-editrole">
                  <div className="form-group">
                    <label htmlFor={`${id}-g${gi}-r${ri}`}>{t(strings, 'Editor.Role')}</label>
                    <select
                      id={`${id}-g${gi}-r${ri}`}
                      className="form-control"
                      value={role.RoleId}
                      onChange={(e) =>
                        setGroups((current) =>
                          current.map((g, i) =>
                            i === gi ? { ...g, Roles: g.Roles.map((r, j) => (j === ri ? { ...r, RoleId: Number(e.target.value) || 0 } : r)) } : g,
                          ),
                        )
                      }
                    >
                      <option value={0}>{t(strings, 'Editor.ChooseRole')}</option>
                      {start.Lookups.Roles.map((r) => (
                        <option key={r.RoleId} value={r.RoleId}>
                          {r.Name}
                        </option>
                      ))}
                    </select>
                  </div>
                  <div className="form-group rg-sb-narrow">
                    <label htmlFor={`${id}-g${gi}-n${ri}`}>{t(strings, 'Editor.Required')}</label>
                    <input
                      id={`${id}-g${gi}-n${ri}`}
                      type="number"
                      min={1}
                      max={99}
                      className="form-control"
                      value={role.Required}
                      onChange={(e) =>
                        setGroups((current) =>
                          current.map((g, i) =>
                            i === gi ? { ...g, Roles: g.Roles.map((r, j) => (j === ri ? { ...r, Required: Math.max(0, Number(e.target.value) || 0) } : r)) } : g,
                          ),
                        )
                      }
                    />
                  </div>
                  <button
                    type="button"
                    className="btn btn-default btn-sm rg-sb-inline-btn"
                    onClick={() => setGroups((current) => current.map((g, i) => (i === gi ? { ...g, Roles: g.Roles.filter((_, j) => j !== ri) } : g)))}
                  >
                    <i className="fa fa-times" aria-hidden="true" /> {t(strings, 'Editor.RemoveRole')}
                  </button>
                </div>
              ))}
              <button
                type="button"
                className="btn btn-link btn-sm"
                onClick={() => setGroups((current) => current.map((g, i) => (i === gi ? { ...g, Roles: [...g.Roles, { RoleId: 0, Required: 1 }] } : g)))}
              >
                <i className="fa fa-plus" aria-hidden="true" /> {t(strings, 'Editor.AddRole')}
              </button>
            </div>
          );
        })}
        <button type="button" className="btn btn-default btn-sm" onClick={() => setGroups((current) => [...current, { GroupId: 0, Roles: [] }])}>
          <i className="fa fa-plus" aria-hidden="true" /> {t(strings, 'Editor.AddGroup')}
        </button>
      </fieldset>

      {assignmentType === ASSIGNED ? (
        <fieldset className="rg-sb-section">
          <legend>{t(strings, 'Editor.Roster')}</legend>
          <p className="help-block">{t(strings, 'Editor.RosterHint')}</p>
          {personnel.length === 0 ? <p className="rg-sb-empty">{t(strings, 'Editor.NoMembers')}</p> : null}
          {personnel.map((person, pi) => {
            const taken = new Set(personnel.filter((_, i) => i !== pi).map((p) => p.UserId.toLowerCase()));
            return (
              <div key={pi} className="rg-sb-fields rg-sb-editperson">
                <div className="form-group">
                  <label htmlFor={`${id}-p${pi}`}>{t(strings, 'Board.ColMember')}</label>
                  <select
                    id={`${id}-p${pi}`}
                    className="form-control"
                    value={person.UserId}
                    onChange={(e) => {
                      const userId = e.target.value;
                      const member = start.Lookups.Members.find((m) => m.UserId === userId);
                      setPersonnel((current) =>
                        current.map((p, i) =>
                          i === pi ? { UserId: userId, GroupId: p.GroupId || (member && chosenGroups.some((g) => g.GroupId === member.GroupId) ? member.GroupId : 0) } : p,
                        ),
                      );
                    }}
                  >
                    <option value="">{t(strings, 'Editor.ChooseMember')}</option>
                    {start.Lookups.Members.filter((m) => !taken.has(m.UserId.toLowerCase())).map((m) => (
                      <option key={m.UserId} value={m.UserId}>
                        {m.Name}
                      </option>
                    ))}
                  </select>
                </div>
                <div className="form-group">
                  <label htmlFor={`${id}-pg${pi}`}>{t(strings, 'Board.Group')}</label>
                  <select
                    id={`${id}-pg${pi}`}
                    className="form-control"
                    value={person.GroupId}
                    onChange={(e) => setPersonnel((current) => current.map((p, i) => (i === pi ? { ...p, GroupId: Number(e.target.value) || 0 } : p)))}
                  >
                    <option value={0}>{t(strings, 'Board.NoGroup')}</option>
                    {chosenGroups.map((g) => (
                      <option key={g.GroupId} value={g.GroupId}>
                        {lookupGroupName(g.GroupId)}
                      </option>
                    ))}
                  </select>
                </div>
                <button type="button" className="btn btn-default btn-sm rg-sb-inline-btn" onClick={() => setPersonnel((current) => current.filter((_, i) => i !== pi))}>
                  <i className="fa fa-times" aria-hidden="true" /> {t(strings, 'Editor.RemoveMember')}
                </button>
              </div>
            );
          })}
          <button type="button" className="btn btn-default btn-sm" onClick={() => setPersonnel((current) => [...current, { UserId: '', GroupId: 0 }])}>
            <i className="fa fa-plus" aria-hidden="true" /> {t(strings, 'Editor.AddMember')}
          </button>
        </fieldset>
      ) : null}

      {start.PositionsEnabled ? (
        <fieldset className="rg-sb-section">
          <legend>{t(strings, 'Editor.Seats')}</legend>
          <p className="help-block">{t(strings, 'Editor.SeatsHint')}</p>
          {positions.map((position, si) => {
            const update = (change: Partial<EditorPosition>) => setPositions((current) => current.map((p, i) => (i === si ? { ...p, ...change } : p)));
            const units = start.Lookups.Units.filter((u) => !position.DepartmentGroupId || u.GroupId === position.DepartmentGroupId || u.GroupId === 0);
            return (
              <div key={position.ShiftPositionId || `new-${si}`} className="rg-sb-fields rg-sb-editseat">
                <div className="form-group">
                  <label htmlFor={`${id}-s${si}-name`}>{t(strings, 'Editor.SeatName')}</label>
                  <input id={`${id}-s${si}-name`} className="form-control" value={position.Name} maxLength={100} onChange={(e) => update({ Name: e.target.value })} />
                </div>
                <div className="form-group">
                  <label htmlFor={`${id}-s${si}-group`}>{t(strings, 'Editor.SeatGroup')}</label>
                  <select
                    id={`${id}-s${si}-group`}
                    className="form-control"
                    value={position.DepartmentGroupId ?? 0}
                    onChange={(e) => update({ DepartmentGroupId: Number(e.target.value) || null })}
                  >
                    <option value={0}>{t(strings, 'Editor.SeatAnyGroup')}</option>
                    {chosenGroups.map((g) => (
                      <option key={g.GroupId} value={g.GroupId}>
                        {lookupGroupName(g.GroupId)}
                      </option>
                    ))}
                  </select>
                </div>
                <div className="form-group">
                  <label htmlFor={`${id}-s${si}-role`}>{t(strings, 'Editor.SeatRole')}</label>
                  <select
                    id={`${id}-s${si}-role`}
                    className="form-control"
                    value={position.RequiredRoleId ?? 0}
                    onChange={(e) => update({ RequiredRoleId: Number(e.target.value) || null })}
                  >
                    <option value={0}>{t(strings, 'Editor.SeatAnyRole')}</option>
                    {start.Lookups.Roles.map((r) => (
                      <option key={r.RoleId} value={r.RoleId}>
                        {r.Name}
                      </option>
                    ))}
                  </select>
                </div>
                <div className="form-group">
                  <label htmlFor={`${id}-s${si}-unit`}>{t(strings, 'Editor.SeatUnit')}</label>
                  <select id={`${id}-s${si}-unit`} className="form-control" value={position.UnitId ?? 0} onChange={(e) => update({ UnitId: Number(e.target.value) || null })}>
                    <option value={0}>{t(strings, 'Editor.SeatNoUnit')}</option>
                    {units.map((u) => (
                      <option key={u.UnitId} value={u.UnitId}>
                        {u.Name}
                      </option>
                    ))}
                  </select>
                </div>
                <div className="form-group rg-sb-narrow">
                  <label htmlFor={`${id}-s${si}-min`}>{t(strings, 'Editor.SeatMinimum')}</label>
                  <input
                    id={`${id}-s${si}-min`}
                    type="number"
                    min={1}
                    max={20}
                    className="form-control"
                    value={position.MinimumCount}
                    onChange={(e) => update({ MinimumCount: Math.max(1, Number(e.target.value) || 1) })}
                  />
                </div>
                <div className="checkbox rg-sb-inline-check">
                  <input id={`${id}-s${si}-req`} type="checkbox" checked={position.IsRequired} onChange={(e) => update({ IsRequired: e.target.checked })} />
                  <label htmlFor={`${id}-s${si}-req`}>{t(strings, 'Editor.SeatRequired')}</label>
                </div>
                <button type="button" className="btn btn-default btn-sm rg-sb-inline-btn" onClick={() => setPositions((current) => current.filter((_, i) => i !== si))}>
                  <i className="fa fa-trash" aria-hidden="true" /> {t(strings, 'Editor.RemoveSeat')}
                </button>
              </div>
            );
          })}
          <button
            type="button"
            className="btn btn-default btn-sm"
            onClick={() =>
              setPositions((current) => [
                ...current,
                {
                  ShiftPositionId: 0,
                  DepartmentGroupId: null,
                  Name: '',
                  RequiredRoleId: null,
                  UnitId: null,
                  MinimumCount: 1,
                  IsRequired: true,
                  QualificationMode: 0,
                  ActiveFromMinute: null,
                  ActiveToMinute: null,
                  SortOrder: current.length,
                },
              ])
            }
          >
            <i className="fa fa-plus" aria-hidden="true" /> {t(strings, 'Editor.AddSeat')}
          </button>
        </fieldset>
      ) : null}

      <fieldset className="rg-sb-section">
        <legend>{t(strings, 'Editor.Days')}</legend>
        <p className="help-block">{t(strings, 'Editor.DaysHint')}</p>
        <div className="rg-sb-month-nav">
          <button type="button" className="btn btn-default btn-sm" onClick={() => setMonth(shiftMonth(month, -1))} aria-label={t(strings, 'Editor.PrevMonth')}>
            <i className="fa fa-chevron-left" aria-hidden="true" />
          </button>
          <strong id={`${id}-month`} aria-live="polite">
            {monthTitle(month, culture)}
          </strong>
          <button type="button" className="btn btn-default btn-sm" onClick={() => setMonth(shiftMonth(month, 1))} aria-label={t(strings, 'Editor.NextMonth')}>
            <i className="fa fa-chevron-right" aria-hidden="true" />
          </button>
          <span className="rg-sb-hint">{t(strings, 'Editor.DaysSelected', days.length)}</span>
        </div>
        <div className="rg-sb-month" role="group" aria-labelledby={`${id}-month`} ref={calendarRef} onKeyDown={onCalendarKey}>
          {names.map((dayName) => (
            <span key={dayName} className="rg-sb-month-head" aria-hidden="true">
              {dayName}
            </span>
          ))}
          {Array.from({ length: leading }, (_, i) => (
            <span key={`lead-${i}`} aria-hidden="true" />
          ))}
          {monthList.map((day) => {
            const selected = daySet.has(day);
            const dayLocked = isLocked(day);
            const tabStop = monthList.includes(focusDay) ? day === focusDay : day === monthList[0];
            return (
              <button
                key={day}
                type="button"
                data-day={day}
                className={`rg-sb-month-day${selected ? ' rg-sb-month-on' : ''}${dayLocked ? ' rg-sb-month-locked' : ''}${day === start.Today ? ' rg-sb-today' : ''}`}
                aria-pressed={selected}
                aria-disabled={dayLocked}
                aria-label={`${formatLocalDate(day, culture, 'long')}${dayLocked ? `, ${t(strings, 'Editor.Locked')}` : ''}`}
                tabIndex={tabStop ? 0 : -1}
                onFocus={() => setFocusDay(day)}
                onClick={() => toggleDay(day)}
              >
                {Number(day.slice(8))}
                {dayLocked && selected ? <i className="fa fa-lock" aria-hidden="true" /> : null}
              </button>
            );
          })}
        </div>
      </fieldset>

      <div className="rg-sb-editor-actions">
        <button type="submit" className="btn btn-primary" disabled={saving}>
          {saving ? (
            <>
              <i className="fa fa-spinner fa-spin" aria-hidden="true" /> {t(strings, 'Editor.Saving')}
            </>
          ) : (
            t(strings, 'Editor.Save')
          )}
        </button>
        {props.returnUrl ? (
          <a href={props.returnUrl} className="btn btn-default">
            {t(strings, 'Editor.Cancel')}
          </a>
        ) : null}
      </div>

      {confirm?.kind === 'removeDays' ? (
        <ConfirmDialog
          title={t(strings, 'Editor.RemoveDaysTitle')}
          message={t(strings, 'Editor.RemoveDaysMessage', confirm.count)}
          confirmLabel={t(strings, 'Editor.RemoveDaysConfirm', confirm.count)}
          cancelLabel={t(strings, 'Editor.Cancel')}
          danger
          onConfirm={() => closeConfirm(true)}
          onClose={() => closeConfirm(false)}
        />
      ) : null}
      {confirm?.kind === 'removeAll' ? (
        <ConfirmDialog
          title={t(strings, 'Editor.RemoveAllTitle')}
          message={t(strings, 'Editor.RemoveAllMessage')}
          confirmLabel={t(strings, 'Editor.RemoveAllConfirm')}
          cancelLabel={t(strings, 'Editor.Cancel')}
          danger
          onConfirm={() => closeConfirm(true)}
          onClose={() => closeConfirm(false)}
        />
      ) : null}
    </form>
  );
}

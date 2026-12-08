import { useEffect, useId, useRef, useState, type Dispatch } from 'react';
import { ApiError } from '../../../runtime/api';
import { Dialog } from '../../shared/overlays';
import { isOk, sendBoardChange } from './api';
import { requestFor, scopesFor, type BoardAction, type PendingChange } from './boardReducer';
import { ChangeScopes, MemberSources, SegmentSources, type BoardMember, type LaborRuleFinding, type ShiftBoardData } from './boardTypes';
import { formatLocalDate } from './format';
import { errorText, t, type Strings } from './strings';

/*
 * Pieces shared by the roster board and the day view: member badges, labor-rule findings, the change dialogs (scope, reason) and the
 * hook that sends a pending change. Both elements run the same boardReducer, so a change from either goes through one path.
 */

export function todayLocal(): string {
  const now = new Date();
  const pad = (value: number) => String(value).padStart(2, '0');
  return `${now.getFullYear()}-${pad(now.getMonth() + 1)}-${pad(now.getDate())}`;
}

export function validDay(value: string | null | undefined): string | null {
  return value && /^\d{4}-\d{2}-\d{2}$/.test(value) ? value : null;
}

/** `url` with `{0}` replaced by `value`, or `value` appended as the `param` query parameter. Empty when there is no url. */
export function fillUrl(url: string | null | undefined, param: string, value: string | number): string {
  if (!url) {
    return '';
  }
  const encoded = encodeURIComponent(String(value));
  if (url.includes('{0}')) {
    return url.split('{0}').join(encoded);
  }
  return `${url}${url.includes('?') ? '&' : '?'}${param}=${encoded}`;
}

/** A refusal key (Board.*) or a server error code as text. */
export function boardErrorText(strings: Strings | null | undefined, error: string): string {
  if (error === 'load') {
    return t(strings, 'Board.LoadFailed');
  }
  return error.startsWith('Board.') ? t(strings, error) : errorText(strings, 'Board', error);
}

export function groupNameOf(data: ShiftBoardData | null, shiftId: number, groupId: number | null): string {
  if (!data) {
    return '';
  }
  if (!groupId) {
    return data.Shifts.find((s) => s.ShiftId === shiftId)?.Name ?? '';
  }
  return (
    data.Groups.find((g) => g.GroupId === groupId)?.Name ??
    data.Shifts.find((s) => s.ShiftId === shiftId)?.Groups.find((g) => g.GroupId === groupId)?.Name ??
    ''
  );
}

export function roleNameOf(data: ShiftBoardData | null, roleId: number): string {
  return data?.Roles.find((r) => r.RoleId === roleId)?.Name ?? '';
}

export function memberNameOf(data: ShiftBoardData | null, userId: string): string {
  const id = userId.toLowerCase();
  const pool = data?.Members.find((m) => m.UserId.toLowerCase() === id);
  if (pool) {
    return pool.Name;
  }
  for (const day of data?.Days ?? []) {
    for (const group of day.Groups) {
      const member = group.Members.find((m) => m.UserId.toLowerCase() === id);
      if (member) {
        return member.Name;
      }
    }
  }
  return '';
}

interface Badge {
  key: string;
  icon: string;
  text: string;
  tone: 'muted' | 'warning' | 'info' | 'danger' | 'success';
  title?: string;
}

/** Icon + text badges for a member (never color alone). */
export function memberBadges(member: BoardMember, strings: Strings | null | undefined, data: ShiftBoardData | null): Badge[] {
  const badges: Badge[] = [];
  if (member.OnLeave) {
    badges.push({ key: 'off', icon: 'fa-plane', text: t(strings, 'Board.Off'), tone: 'muted' });
  }
  if (member.Pending) {
    badges.push({ key: 'pending', icon: 'fa-clock-o', text: t(strings, 'Board.Pending'), tone: 'warning' });
  }
  if (member.Source === MemberSources.Trade || member.TradedFromUserId) {
    badges.push({ key: 'trade', icon: 'fa-exchange', text: t(strings, 'Board.Trade'), tone: 'info' });
  }
  const sources = new Set(member.Segments.map((s) => s.Source));
  if (sources.has(SegmentSources.Partial)) {
    badges.push({ key: 'partial', icon: 'fa-adjust', text: t(strings, 'Board.Partial'), tone: 'info' });
  }
  if (sources.has(SegmentSources.Holdover)) {
    badges.push({ key: 'holdover', icon: 'fa-history', text: t(strings, 'Board.Holdover'), tone: 'info' });
  }
  if (sources.has(SegmentSources.EarlyRelief)) {
    badges.push({ key: 'early', icon: 'fa-fast-forward', text: t(strings, 'Board.EarlyRelief'), tone: 'info' });
  }
  if (member.CertificationWarnings.length > 0) {
    badges.push({
      key: 'cert',
      icon: 'fa-certificate',
      text: t(strings, 'Board.CertWarning'),
      tone: 'warning',
      title: member.CertificationWarnings.map((w) => [roleNameOf(data, w.RoleId), w.Reason].filter(Boolean).join(': ')).join('; '),
    });
  }
  if (member.Conflicts.length > 0) {
    badges.push({
      key: 'conflict',
      icon: 'fa-exclamation-triangle',
      text: t(strings, 'Board.Conflict'),
      tone: 'danger',
      title: member.Conflicts.map((c) => c.Label ?? '').filter(Boolean).join('; '),
    });
  }
  if (member.Hidden) {
    badges.push({ key: 'hidden', icon: 'fa-eye-slash', text: t(strings, 'Board.Hidden'), tone: 'muted' });
  }
  return badges;
}

export function MemberBadges({ member, strings, data }: { member: BoardMember; strings?: Strings | null; data: ShiftBoardData | null }) {
  const badges = memberBadges(member, strings, data);
  if (badges.length === 0) {
    return null;
  }
  return (
    <span className="rg-sb-badges">
      {badges.map((badge) => (
        <span key={badge.key} className={`rg-sb-badge rg-sb-badge-${badge.tone}`} title={badge.title || undefined}>
          <i className={`fa ${badge.icon}`} aria-hidden="true" /> {badge.text}
        </span>
      ))}
    </span>
  );
}

export function FindingsList({ findings, strings }: { findings: unknown[]; strings?: Strings | null }) {
  const items = (findings as LaborRuleFinding[]).filter((f) => f && typeof f === 'object');
  if (items.length === 0) {
    return null;
  }
  return (
    <div className="rg-sb-findings">
      <strong>{t(strings, 'Board.Findings')}</strong>
      <ul>
        {items.map((finding, index) => (
          <li key={`${finding.LaborRuleId}-${index}`}>
            <i className="fa fa-exclamation-circle" aria-hidden="true" />{' '}
            {finding.SeverityName ? <strong>{finding.SeverityName}: </strong> : null}
            {finding.Message || `${finding.KindName ?? ''} ${finding.Measured} / ${finding.Limit}`.trim()}
          </li>
        ))}
      </ul>
    </div>
  );
}

/** The sentence a scope or reason dialog shows for a change. */
export function describeChange(change: PendingChange, data: ShiftBoardData | null, strings: Strings | null | undefined, culture?: string): string {
  const shiftDayId = change.assign?.ShiftDayId ?? change.move?.ShiftDayId ?? change.remove?.ShiftDayId ?? change.seat?.ShiftDayId ?? 0;
  const day = data?.Days.find((d) => d.ShiftDayId === shiftDayId);
  const shiftId = day?.ShiftId ?? 0;
  const date = day ? formatLocalDate(day.Date, culture, 'long') : '';
  switch (change.kind) {
    case 'assign':
      return t(strings, 'Board.ChangeAssign', change.name, groupNameOf(data, shiftId, change.assign?.GroupId ?? null), date);
    case 'move':
      return t(strings, 'Board.ChangeMove', change.name, groupNameOf(data, shiftId, change.move?.ToGroupId ?? null), date);
    case 'remove':
      return t(strings, 'Board.ChangeRemove', change.name, groupNameOf(data, shiftId, change.groupId), date);
    default: {
      const position = day?.Positions.find((p) => p.ShiftPositionId === change.seat?.ShiftPositionId);
      return t(strings, 'Board.ChangeSeat', change.name, position?.Name ?? '', date);
    }
  }
}

/**
 * Sends the pending change when the reducer marks it `sending` and reports the reply with `sent`. `onWideChange` runs after a
 * "from this day on" change worked (it touches more days than the reply carries, so the caller reloads).
 */
export function useChangeSender(pending: PendingChange | null, dispatch: Dispatch<BoardAction>, onWideChange: () => void): void {
  const sentRef = useRef<PendingChange | null>(null);
  const wideRef = useRef(onWideChange);
  wideRef.current = onWideChange;

  useEffect(() => {
    if (!pending || pending.status !== 'sending' || sentRef.current === pending) {
      return;
    }
    sentRef.current = pending;
    const { route, body } = requestFor(pending);
    sendBoardChange(route, body)
      .then((result) => {
        const code = result?.ErrorCode || (result && result.Status && !isOk(result.Status) ? 'invalid_request' : '');
        dispatch({
          type: 'sent',
          errorCode: code,
          requiresReason: !!result?.RequiresReason,
          day: result?.Data ?? null,
          findings: result?.LaborRuleFindings ?? [],
        });
        if (!code && pending.scope === ChangeScopes.FromThisDayOn) {
          wideRef.current();
        }
      })
      .catch((error: unknown) => {
        const code = error instanceof ApiError && error.status >= 400 && error.status < 500 ? 'invalid_request' : 'network';
        dispatch({ type: 'sent', errorCode: code, requiresReason: false, day: null });
      });
  }, [pending, dispatch]);
}

function ScopeDialog({
  change,
  data,
  description,
  strings,
  onApply,
  onCancel,
}: {
  change: PendingChange;
  data: ShiftBoardData | null;
  description: string;
  strings?: Strings | null;
  onApply: (scope: number) => void;
  onCancel: () => void;
}) {
  const seatOnly = change.kind === 'seat';
  // A sign-up shift has no standing roster: only "This day only" is offered (Core refuses the other scope there).
  const dayOnly = !seatOnly && !scopesFor(data, change).includes(ChangeScopes.FromThisDayOn);
  const [scope, setScope] = useState<number>(ChangeScopes.DayOnly);
  const id = useId();
  return (
    <Dialog
      title={t(strings, 'Board.ScopeTitle')}
      onClose={onCancel}
      closeLabel={t(strings, 'Board.Close')}
      footer={
        <>
          <button type="button" className="btn btn-default btn-sm" onClick={onCancel}>
            {t(strings, 'Board.Cancel')}
          </button>
          <button type="button" className="btn btn-primary btn-sm" onClick={() => onApply(seatOnly || dayOnly ? ChangeScopes.DayOnly : scope)}>
            {t(strings, 'Board.Apply')}
          </button>
        </>
      }
    >
      <p className="rg-sb-change">{description}</p>
      <fieldset className="rg-sb-scope">
        <legend className="rg-sr-only">{t(strings, 'Board.ScopeTitle')}</legend>
        <label className="rg-sh-choice" htmlFor={`${id}-day`}>
          <input
            type="radio"
            id={`${id}-day`}
            name={`${id}-scope`}
            checked={seatOnly || scope === ChangeScopes.DayOnly}
            onChange={() => setScope(ChangeScopes.DayOnly)}
            data-autofocus
          />
          <span>
            <strong>{t(strings, 'Board.ScopeDayOnly')}</strong>
            <small>{t(strings, dayOnly ? 'Board.ScopeSignupOnly' : 'Board.ScopeDayOnlyHint')}</small>
          </span>
        </label>
        {dayOnly ? null : (
          <label className={`rg-sh-choice${seatOnly ? ' rg-sb-disabled' : ''}`} htmlFor={`${id}-on`}>
            <input
              type="radio"
              id={`${id}-on`}
              name={`${id}-scope`}
              checked={!seatOnly && scope === ChangeScopes.FromThisDayOn}
              disabled={seatOnly}
              onChange={() => setScope(ChangeScopes.FromThisDayOn)}
            />
            <span>
              <strong>{t(strings, 'Board.ScopeFromThisDayOn')}</strong>
              <small>{t(strings, seatOnly ? 'Board.ScopeSeatOnly' : 'Board.ScopeFromThisDayOnHint')}</small>
            </span>
          </label>
        )}
      </fieldset>
    </Dialog>
  );
}

function ReasonDialog({
  description,
  findings,
  strings,
  onApply,
  onCancel,
}: {
  description: string;
  findings: unknown[];
  strings?: Strings | null;
  onApply: (reason: string) => void;
  onCancel: () => void;
}) {
  const [reason, setReason] = useState('');
  const id = useId();
  return (
    <Dialog
      title={t(strings, 'Board.ReasonTitle')}
      onClose={onCancel}
      closeLabel={t(strings, 'Board.Close')}
      wide
      footer={
        <>
          <button type="button" className="btn btn-default btn-sm" onClick={onCancel}>
            {t(strings, 'Board.Cancel')}
          </button>
          <button type="button" className="btn btn-primary btn-sm" disabled={!reason.trim()} onClick={() => onApply(reason)}>
            {t(strings, 'Board.Apply')}
          </button>
        </>
      }
    >
      <p className="rg-sb-change">{description}</p>
      <p className="help-block">{t(strings, 'Board.ReasonHint')}</p>
      <FindingsList findings={findings} strings={strings} />
      <label htmlFor={`${id}-reason`}>{t(strings, 'Board.ReasonLabel')}</label>
      <textarea id={`${id}-reason`} className="form-control" rows={3} maxLength={500} value={reason} onChange={(e) => setReason(e.target.value)} data-autofocus />
    </Dialog>
  );
}

/** The scope chooser (every change) and the reason dialog (a labor rule asks for one); a "saving" note while a change is sent. */
export function ChangeDialogs({
  pending,
  findings,
  data,
  strings,
  culture,
  dispatch,
}: {
  pending: PendingChange | null;
  findings: unknown[];
  data: ShiftBoardData | null;
  strings?: Strings | null;
  culture?: string;
  dispatch: Dispatch<BoardAction>;
}) {
  if (!pending) {
    return null;
  }
  const description = describeChange(pending, data, strings, culture);
  if (pending.status === 'scope') {
    return (
      <ScopeDialog
        change={pending}
        data={data}
        description={description}
        strings={strings}
        onApply={(scope) => dispatch({ type: 'scopeChosen', scope })}
        onCancel={() => dispatch({ type: 'cancel' })}
      />
    );
  }
  if (pending.status === 'reason') {
    return (
      <ReasonDialog
        description={description}
        findings={findings}
        strings={strings}
        onApply={(reason) => dispatch({ type: 'reasonGiven', reason })}
        onCancel={() => dispatch({ type: 'cancel' })}
      />
    );
  }
  return null;
}

/** An error (refusal or server code) with labor-rule findings and a dismiss button. */
export function BoardError({
  error,
  findings,
  strings,
  onDismiss,
  onRetry,
}: {
  error: string | null;
  findings: unknown[];
  strings?: Strings | null;
  onDismiss: () => void;
  onRetry?: () => void;
}) {
  if (!error) {
    return null;
  }
  return (
    <div className="alert alert-danger rg-sb-alert" role="alert">
      <span>
        <i className="fa fa-exclamation-circle" aria-hidden="true" /> {boardErrorText(strings, error)}
      </span>
      {error === 'labor_rule_blocked' ? <FindingsList findings={findings} strings={strings} /> : null}
      <span className="rg-sb-alert-actions">
        {onRetry ? (
          <button type="button" className="btn btn-default btn-xs" onClick={onRetry}>
            {t(strings, 'Board.Retry')}
          </button>
        ) : null}
        <button type="button" className="btn btn-default btn-xs" onClick={onDismiss}>
          {t(strings, 'Board.Dismiss')}
        </button>
      </span>
    </div>
  );
}

/** Announcement args that are dates (yyyy-MM-dd) read as long dates. */
export function announcementText(strings: Strings | null | undefined, key: string, args: string[], culture?: string): string {
  return t(strings, key, ...args.map((arg) => (validDay(arg) ? formatLocalDate(arg, culture, 'long') : arg)));
}

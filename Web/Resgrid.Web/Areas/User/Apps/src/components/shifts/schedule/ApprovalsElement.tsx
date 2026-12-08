// <rg-shift-approvals>: one inbox for what waits on the member (shifts plan §5.3, SM2) — pending sign-ups, trades and time off — approved
// or denied through the existing v4 review routes (ReviewShiftSignup, ReviewShiftTrade, DecideTimeOff), with the labor rule findings (SM4)
// for the member who would work the day before an approval.

import { useEffect, useMemo, useRef, useState } from 'react';
import LoadingIndicator from '../../shared/LoadingIndicator';
import { useAnnouncer } from '../../shared/LiveRegion';
import { checkLaborRules, decideTimeOff, failureCode, loadPendingApprovals, loadTimeOffQueue, reviewSignup, reviewTrade } from './api';
import type { LaborCheck, LaborFinding, ScheduleConfig, V4PendingSignup, V4TimeOffRow, V4Trade } from './model';
import type { Translate } from './i18n';
import { errorText, failed, LaborConfirmDialog, useRosterRefresh, useSchedulePage, type ScheduleElementProps } from './parts';
import { ensureUtc, formatDay, formatWindow, utcToLocal, type FormatOptions } from './time';
import './schedule.css';

export type ApprovalsElementProps = ScheduleElementProps;

export type ApprovalKind = 'signup' | 'trade' | 'timeoff';
type FilterKind = 'all' | ApprovalKind;

export interface ApprovalRow {
  key: string;
  kind: ApprovalKind;
  id: number;
  member: string;
  what: string;
  when: string;
  sort: string;
  waiting: string;
  shiftDayId: number | null;
  /** The member who would work the day (labor rule check). */
  workerId: string | null;
}

const KIND_ICON: Record<ApprovalKind, string> = { signup: 'fa-user-plus', trade: 'fa-exchange', timeoff: 'fa-plane' };
const KIND_KEY: Record<ApprovalKind, string> = { signup: 'Approvals.Signups', trade: 'Approvals.Trades', timeoff: 'Approvals.TimeOff' };

function waitingText(utc: string | null | undefined, zone: string, offset: number, fmt: FormatOptions): string {
  if (!utc) return '';
  const local = utcToLocal(ensureUtc(utc), zone, offset);
  return local ? formatDay(local, fmt) : '';
}

/** One list from the three queues, soonest day first (exported for tests). */
export function buildRows(
  signups: readonly V4PendingSignup[],
  trades: readonly V4Trade[],
  timeOff: readonly V4TimeOffRow[],
  config: ScheduleConfig,
  t: Translate,
  fmt: FormatOptions,
): ApprovalRow[] {
  const zone = config.IanaTimeZone;
  const offset = config.OffsetMinutes;
  const rows: ApprovalRow[] = [];

  for (const signup of signups) {
    rows.push({
      key: `s:${signup.ShiftSignupId}`,
      kind: 'signup',
      id: Number(signup.ShiftSignupId),
      member: signup.UserName || '?',
      what: [signup.ShiftName, signup.GroupName, (signup.Roles ?? []).join(', ')].filter(Boolean).join(' · '),
      when: `${formatDay(signup.Start, fmt)}, ${formatWindow(signup.Start, signup.End, fmt)}`,
      sort: signup.Start,
      waiting: waitingText(signup.SignupTimestamp, zone, offset, fmt),
      shiftDayId: Number(signup.ShiftDayId) || null,
      workerId: signup.UserId || null,
    });
  }

  for (const trade of trades) {
    if (!trade.CanReview) continue;
    rows.push({
      key: `x:${trade.ShiftSignupTradeId}`,
      kind: 'trade',
      id: Number(trade.ShiftSignupTradeId),
      member: t('Approvals.TradeTo', trade.SourceUserName || '?', trade.AcceptedUserName || '?'),
      what: [trade.ShiftName, trade.GroupName, trade.ApplicantCount > 1 ? t('Approvals.Applicants', trade.ApplicantCount) : ''].filter(Boolean).join(' · '),
      when: trade.Start ? `${formatDay(trade.Start, fmt)}, ${formatWindow(trade.Start, trade.End, fmt)}` : formatDay(trade.ShiftDay, fmt),
      sort: trade.Start || trade.ShiftDay,
      waiting: waitingText(trade.RequestedOn, zone, offset, fmt),
      shiftDayId: Number(trade.ShiftDayId) || null,
      workerId: trade.AcceptedUserId || null,
    });
  }

  for (const request of timeOff) {
    if (request.State !== 1) continue;
    const first = request.FirstLocalDate?.slice(0, 10) ?? '';
    const last = request.LastLocalDate?.slice(0, 10) ?? first;
    const start = utcToLocal(request.StartsOnUtc, zone, offset);
    const end = utcToLocal(request.EndsOnUtc, zone, offset);
    rows.push({
      key: `t:${request.TimeOffRequestId}`,
      kind: 'timeoff',
      id: request.TimeOffRequestId,
      member: request.MemberName || '?',
      what: request.TypeName || t('Approvals.TimeOff'),
      when:
        request.IsPartial && start && end
          ? `${formatDay(start, fmt)}, ${formatWindow(start, end, fmt)}`
          : first === last
            ? formatDay(first, fmt)
            : `${formatDay(first, fmt)} – ${formatDay(last, fmt)}`,
      sort: start || `${first}T00:00:00`,
      waiting: waitingText(request.SubmittedOn, zone, offset, fmt),
      shiftDayId: null,
      workerId: null,
    });
  }

  return rows.sort((a, b) => (a.sort < b.sort ? -1 : a.sort > b.sort ? 1 : a.member.localeCompare(b.member)));
}

interface Decision {
  row: ApprovalRow;
  approve: boolean;
}

export default function ApprovalsElement({ strings, config: rawConfig }: ApprovalsElementProps) {
  const { t, config, format: fmt } = useSchedulePage(strings, rawConfig);
  const [announce, liveRegion] = useAnnouncer();
  const [rows, setRows] = useState<ApprovalRow[] | null>(null);
  const [failures, setFailures] = useState<string[]>([]);
  const [loading, setLoading] = useState(true);
  const [filter, setFilter] = useState<FilterKind>('all');
  const [reload, setReload] = useState(0);
  const quietReload = useRef(false);

  const [decision, setDecision] = useState<Decision | null>(null);
  const [check, setCheck] = useState<LaborCheck | null>(null);
  const [checking, setChecking] = useState(false);
  const [busy, setBusy] = useState(false);
  const [actionError, setActionError] = useState<string | null>(null);
  const [forceReason, setForceReason] = useState(false);
  const [returnedFindings, setReturnedFindings] = useState<LaborFinding[] | null>(null);

  const wantsShifts = config.HasShiftApprovals || config.IsSupervisor;
  const wantsTimeOff = config.HasTimeOffApprovals || config.TimeOff;

  useEffect(() => {
    let cancelled = false;
    setLoading(true);
    Promise.allSettled([
      wantsShifts ? loadPendingApprovals() : Promise.resolve({ IsSupervisor: false, Signups: [], Trades: [] }),
      wantsTimeOff ? loadTimeOffQueue() : Promise.resolve([] as V4TimeOffRow[]),
    ]).then(([shifts, timeOff]) => {
      if (cancelled) return;
      const missing: string[] = [];
      if (shifts.status === 'rejected') missing.push(`${t('Approvals.Signups')} / ${t('Approvals.Trades')}`);
      if (timeOff.status === 'rejected') missing.push(t('Approvals.TimeOff'));
      setFailures(missing);
      setRows(
        buildRows(
          shifts.status === 'fulfilled' ? shifts.value.Signups : [],
          shifts.status === 'fulfilled' ? shifts.value.Trades : [],
          timeOff.status === 'fulfilled' ? timeOff.value : [],
          config,
          t,
          fmt,
        ),
      );
      setLoading(false);
      if (quietReload.current) {
        quietReload.current = false;
        announce(t('Schedule.Updated'));
      }
    });
    return () => {
      cancelled = true;
    };
    // eslint-disable-next-line react-hooks/exhaustive-deps
  }, [wantsShifts, wantsTimeOff, reload]);

  useRosterRefresh(config.DepartmentId, () => {
    if (!decision) {
      quietReload.current = true;
      setReload((n) => n + 1);
    }
  });

  const counts = useMemo(() => {
    const list = rows ?? [];
    return {
      all: list.length,
      signup: list.filter((r) => r.kind === 'signup').length,
      trade: list.filter((r) => r.kind === 'trade').length,
      timeoff: list.filter((r) => r.kind === 'timeoff').length,
    };
  }, [rows]);
  const shown = useMemo(() => (rows ?? []).filter((row) => filter === 'all' || row.kind === filter), [rows, filter]);

  const begin = (row: ApprovalRow, approve: boolean) => {
    setDecision({ row, approve });
    setCheck(null);
    setBusy(false);
    setActionError(null);
    setForceReason(false);
    setReturnedFindings(null);
    if (approve && config.LaborRules && row.kind !== 'timeoff' && row.shiftDayId && row.workerId) {
      setChecking(true);
      checkLaborRules(row.shiftDayId, row.workerId)
        .then((result) => setCheck(result))
        .catch(() => setCheck(null))
        .finally(() => setChecking(false));
    } else {
      setChecking(false);
    }
  };

  const confirm = async ({ reason, note }: { reason: string; note: string }) => {
    if (!decision) return;
    const { row, approve } = decision;
    setBusy(true);
    setActionError(null);
    try {
      if (row.kind === 'timeoff') {
        const outcome = await decideTimeOff(row.id, approve, note);
        if (!outcome.Success) {
          setActionError(t('Approvals.Refused', outcome.RefusalName || String(outcome.Refusal)));
          setBusy(false);
          return;
        }
      } else {
        const result = row.kind === 'signup' ? await reviewSignup(row.id, approve, note, reason) : await reviewTrade(row.id, approve, note, reason);
        if (failed(result)) {
          if (result?.ErrorCode === 'requires_reason') setForceReason(true);
          if (result?.LaborRuleFindings && result.LaborRuleFindings.length > 0) setReturnedFindings(result.LaborRuleFindings);
          setActionError(errorText(t, result?.ErrorCode));
          setBusy(false);
          return;
        }
      }
      setBusy(false);
      setDecision(null);
      setRows((current) => (current ?? []).filter((r) => r.key !== row.key));
      announce(approve ? t('Approvals.Approved') : t('Approvals.Denied'));
      setReload((n) => n + 1);
    } catch (reason2) {
      setActionError(errorText(t, failureCode(reason2)));
      setBusy(false);
    }
  };

  if (!rows && loading) {
    return <LoadingIndicator label={t('Schedule.Loading')} />;
  }

  const filters: FilterKind[] = ['all', 'signup', 'trade', 'timeoff'];

  return (
    <div className="rg-ss rg-ss-approvals" dir={config.Rtl ? 'rtl' : undefined}>
      {liveRegion}
      <div className="rg-ss-filters">
        <div className="btn-group" role="group" aria-label={t('Approvals.Filter')}>
          {filters.map((key) => (
            <button
              key={key}
              type="button"
              className={`btn btn-sm ${filter === key ? 'btn-primary' : 'btn-default'}`}
              aria-pressed={filter === key}
              onClick={() => setFilter(key)}
            >
              {key === 'all' ? t('Approvals.All') : t(KIND_KEY[key])} <span className="badge">{counts[key]}</span>
            </button>
          ))}
        </div>
        {loading ? <i className="fa fa-spinner fa-spin rg-ss-busy" aria-hidden="true" /> : null}
      </div>

      {failures.length > 0 ? (
        <div className="rg-ss-alert rg-ss-alert-danger" role="alert">
          <i className="fa fa-exclamation-circle" aria-hidden="true" /> {t('Schedule.PartError', failures.join(', '))}{' '}
          <button type="button" className="btn btn-default btn-xs" onClick={() => setReload((n) => n + 1)}>
            {t('Schedule.Retry')}
          </button>
        </div>
      ) : null}

      {shown.length === 0 && !loading ? (
        <p className="rg-ss-empty">
          <i className="fa fa-check-circle-o" aria-hidden="true" /> {t('Approvals.Empty')}
        </p>
      ) : (
        <div className="table-responsive">
          <table className="table table-hover rg-ss-table">
            <caption className="rg-sr-only">{t('Approvals.Count', shown.length)}</caption>
            <thead>
              <tr>
                <th scope="col">{t('Approvals.Type')}</th>
                <th scope="col">{t('Approvals.Member')}</th>
                <th scope="col">{t('Approvals.What')}</th>
                <th scope="col">{t('Approvals.When')}</th>
                <th scope="col">{t('Approvals.Waiting')}</th>
                <th scope="col">
                  <span className="rg-sr-only">{t('Approvals.Actions')}</span>
                </th>
              </tr>
            </thead>
            <tbody>
              {shown.map((row) => (
                <tr key={row.key}>
                  <td data-label={t('Approvals.Type')}>
                    <i className={`fa ${KIND_ICON[row.kind]}`} aria-hidden="true" /> {t(KIND_KEY[row.kind])}
                  </td>
                  <td data-label={t('Approvals.Member')}>{row.member}</td>
                  <td data-label={t('Approvals.What')}>{row.what}</td>
                  <td data-label={t('Approvals.When')}>{row.when}</td>
                  <td data-label={t('Approvals.Waiting')}>{row.waiting}</td>
                  <td className="rg-ss-rowactions">
                    <button type="button" className="btn btn-primary btn-xs" onClick={() => begin(row, true)}>
                      <i className="fa fa-check" aria-hidden="true" /> {t('Approvals.Approve')}
                      <span className="rg-sr-only">
                        : {row.member}, {row.when}
                      </span>
                    </button>{' '}
                    <button type="button" className="btn btn-default btn-xs" onClick={() => begin(row, false)}>
                      <i className="fa fa-times" aria-hidden="true" /> {t('Approvals.Deny')}
                      <span className="rg-sr-only">
                        : {row.member}, {row.when}
                      </span>
                    </button>
                  </td>
                </tr>
              ))}
            </tbody>
          </table>
        </div>
      )}

      {decision ? (
        <LaborConfirmDialog
          t={t}
          title={decision.approve ? t('Approvals.ApproveTitle', decision.row.member) : t('Approvals.DenyTitle', decision.row.member)}
          summary={
            <>
              <p>
                <i className={`fa ${KIND_ICON[decision.row.kind]}`} aria-hidden="true" /> <strong>{t(KIND_KEY[decision.row.kind])}</strong> · {decision.row.what}
              </p>
              <p>{decision.row.when}</p>
              {decision.approve && config.LaborRules && decision.row.kind !== 'timeoff' && !checking && check && check.Findings.length === 0 ? (
                <p className="rg-ss-muted">
                  <i className="fa fa-check" aria-hidden="true" /> {t('Approvals.NoFindings')}
                </p>
              ) : null}
            </>
          }
          check={decision.approve ? check : null}
          checking={checking}
          forceReason={forceReason}
          returnedFindings={returnedFindings}
          error={actionError}
          confirmLabel={decision.approve ? t('Approvals.Approve') : t('Approvals.Deny')}
          danger={!decision.approve}
          withNote
          busy={busy}
          onConfirm={confirm}
          onClose={() => {
            if (!busy) setDecision(null);
          }}
        />
      ) : null}
    </div>
  );
}

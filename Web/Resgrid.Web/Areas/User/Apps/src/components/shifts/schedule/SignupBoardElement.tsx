// <rg-shift-signup-board>: open shift days with what each group still needs by role, sign up / withdraw and join / leave the waitlist, with
// the labor rule findings (SM4) shown before the member confirms and the approval-pending state after (shifts plan §5.3, SM2).

import { useEffect, useId, useMemo, useRef, useState } from 'react';
import LoadingIndicator from '../../shared/LoadingIndicator';
import { useAnnouncer } from '../../shared/LiveRegion';
import { checkLaborRules, failureCode, joinWaitlist, leaveWaitlist, loadScheduleDays, signupForDay, withdrawFromDay } from './api';
import { BOARD_DEFAULT, boardDays, byDay, groupAction, groupEligibility, openRoles, type BoardFilter } from './board';
import CoverageStrip from './CoverageStrip';
import { summarizeCoverage } from './coverage';
import type { DaysResponse, LaborCheck, LaborFinding, ScheduleDay, ScheduleGroup } from './model';
import {
  errorText,
  failed,
  FillBadge,
  LaborConfirmDialog,
  provisionalToday,
  StateBadge,
  useRosterRefresh,
  useSchedulePage,
  type ScheduleElementProps,
} from './parts';
import { addDays, contrastText, daysBetween, formatDay, formatWindow, normalizeColor, routeFor, type LocalDate } from './time';
import './schedule.css';

export type SignupBoardElementProps = ScheduleElementProps;

type ActionKind = 'signup' | 'withdraw' | 'waitlist' | 'leave';

interface PendingAction {
  kind: ActionKind;
  day: ScheduleDay;
  group: ScheduleGroup | null;
}

const DEFAULT_DAYS = 14;
const MAX_DAYS = 62;
const DATE_PATTERN = /^\d{4}-\d{2}-\d{2}$/;

export default function SignupBoardElement({ strings, config: rawConfig }: SignupBoardElementProps) {
  const { t, config, format: fmt } = useSchedulePage(strings, rawConfig);
  const [announce, liveRegion] = useAnnouncer();
  const baseId = useId();
  const firstToday = config.TodayLocal || provisionalToday();

  const [from, setFrom] = useState<LocalDate>(firstToday);
  const [to, setTo] = useState<LocalDate>(addDays(firstToday, DEFAULT_DAYS - 1));
  const [filter, setFilter] = useState<BoardFilter>(BOARD_DEFAULT);
  const [data, setData] = useState<DaysResponse | null>(null);
  const [loading, setLoading] = useState(true);
  const [error, setError] = useState<string | null>(null);
  const [reload, setReload] = useState(0);
  const quietReload = useRef(false);

  const [action, setAction] = useState<PendingAction | null>(null);
  const [check, setCheck] = useState<LaborCheck | null>(null);
  const [checking, setChecking] = useState(false);
  const [busy, setBusy] = useState(false);
  const [actionError, setActionError] = useState<string | null>(null);
  const [forceReason, setForceReason] = useState(false);
  const [returnedFindings, setReturnedFindings] = useState<LaborFinding[] | null>(null);

  const span = DATE_PATTERN.test(from) && DATE_PATTERN.test(to) ? daysBetween(from, to) + 1 : 0;
  const rangeValid = span >= 1 && span <= MAX_DAYS;

  useEffect(() => {
    if (!rangeValid) {
      setLoading(false);
      return undefined;
    }
    const controller = new AbortController();
    setLoading(true);
    loadScheduleDays(config.DaysUrl, from, to, config.ShiftId > 0 ? config.ShiftId : undefined, controller.signal)
      .then((response) => {
        setData(response);
        setError(null);
        if (quietReload.current) {
          quietReload.current = false;
          announce(t('Schedule.Updated'));
        }
      })
      .catch((reason) => {
        if (!controller.signal.aborted) setError(failureCode(reason));
      })
      .finally(() => {
        if (!controller.signal.aborted) setLoading(false);
      });
    return () => controller.abort();
    // eslint-disable-next-line react-hooks/exhaustive-deps
  }, [config.DaysUrl, config.ShiftId, from, to, rangeValid, reload]);

  useRosterRefresh(config.DepartmentId, () => {
    if (!action) {
      quietReload.current = true;
      setReload((n) => n + 1);
    }
  });

  const myRoleIds = data?.MyRoleIds ?? [];
  const list = useMemo(() => boardDays(data?.Days ?? [], filter, myRoleIds, config.Waitlist), [data, filter, myRoleIds, config.Waitlist]);
  const grouped = useMemo(() => byDay(list), [list]);
  const roles = useMemo(() => openRoles(data?.Days ?? []), [data]);
  const cells = useMemo(
    () => (rangeValid ? summarizeCoverage((data?.Days ?? []).filter((day) => day.Kind !== 2), from, to) : []),
    [data, from, to, rangeValid],
  );

  const begin = (kind: ActionKind, day: ScheduleDay, group: ScheduleGroup | null) => {
    setAction({ kind, day, group });
    setCheck(null);
    setActionError(null);
    setForceReason(false);
    setReturnedFindings(null);
    setBusy(false);
    if (kind === 'signup' && config.LaborRules && day.ShiftDayId) {
      setChecking(true);
      checkLaborRules(day.ShiftDayId)
        .then((result) => setCheck(result))
        .catch(() => setCheck(null)) // the server checks again on sign-up; a failed preview never blocks
        .finally(() => setChecking(false));
    } else {
      setChecking(false);
    }
  };

  const close = () => {
    if (!busy) setAction(null);
  };

  const confirm = async ({ reason }: { reason: string; note: string }) => {
    if (!action || !action.day.ShiftDayId) return;
    const { kind, day, group } = action;
    setBusy(true);
    setActionError(null);
    try {
      let result;
      if (kind === 'signup') {
        result = await signupForDay(day.ShiftDayId!, group?.GroupId ?? 0, reason);
      } else if (kind === 'withdraw') {
        result = await withdrawFromDay(day.MySignupId ?? 0);
      } else if (kind === 'waitlist') {
        result = await joinWaitlist(day.ShiftDayId!, group?.GroupId ?? 0);
      } else {
        result = await leaveWaitlist(day.ShiftDayId!, day.MyGroupId);
      }
      if (failed(result)) {
        if (result?.ErrorCode === 'requires_reason') {
          setForceReason(true);
        }
        if (result?.LaborRuleFindings && result.LaborRuleFindings.length > 0) {
          setReturnedFindings(result.LaborRuleFindings);
        }
        setActionError(errorText(t, result?.ErrorCode));
        setBusy(false);
        return;
      }
      const done =
        kind === 'signup'
          ? result?.ApprovalPending
            ? t('Schedule.DoneSignupPending')
            : t('Schedule.DoneSignup')
          : kind === 'withdraw'
            ? t('Schedule.DoneWithdraw')
            : kind === 'waitlist'
              ? t('Schedule.DoneWaitlistJoin')
              : t('Schedule.DoneWaitlistLeave');
      setBusy(false);
      setAction(null);
      announce(done);
      setReload((n) => n + 1);
    } catch (reason2) {
      setActionError(errorText(t, failureCode(reason2) === 'network' ? 'network' : failureCode(reason2)));
      setBusy(false);
    }
  };

  const focusDay = (day: LocalDate) => {
    const heading = document.getElementById(`${baseId}-${day}`);
    if (heading) {
      heading.scrollIntoView({ block: 'start', behavior: 'smooth' });
      heading.focus({ preventScroll: true });
    }
  };

  if (!data && loading) {
    return <LoadingIndicator label={t('Schedule.Loading')} />;
  }

  const actionTitle = (kind: ActionKind) =>
    kind === 'signup'
      ? t('Signups.SignUp')
      : kind === 'withdraw'
        ? t('Signups.WithdrawTitle')
        : kind === 'waitlist'
          ? t('Signups.JoinWaitlist')
          : t('Signups.LeaveWaitlistTitle');

  return (
    <div className="rg-ss rg-ss-board" dir={config.Rtl ? 'rtl' : undefined}>
      {liveRegion}
      <div className="rg-ss-filters" role="group" aria-label={t('Signups.Filters')}>
        <div className="rg-ss-field">
          <label htmlFor={`${baseId}-from`}>{t('Signups.From')}</label>
          <input id={`${baseId}-from`} type="date" className="form-control input-sm" value={from} onChange={(event) => setFrom(event.target.value)} />
        </div>
        <div className="rg-ss-field">
          <label htmlFor={`${baseId}-to`}>{t('Signups.To')}</label>
          <input id={`${baseId}-to`} type="date" className="form-control input-sm" value={to} min={from} onChange={(event) => setTo(event.target.value)} />
        </div>
        {(data?.Groups.length ?? 0) > 1 ? (
          <div className="rg-ss-field">
            <label htmlFor={`${baseId}-group`}>{t('Signups.Group')}</label>
            <select id={`${baseId}-group`} className="form-control input-sm" value={filter.group} onChange={(event) => setFilter({ ...filter, group: event.target.value })}>
              <option value="">{t('Signups.AllGroups')}</option>
              {data?.Groups.map((option) => (
                <option key={option.Id} value={option.Id}>
                  {option.Name}
                </option>
              ))}
            </select>
          </div>
        ) : null}
        {roles.length > 0 ? (
          <div className="rg-ss-field">
            <label htmlFor={`${baseId}-role`}>{t('Signups.Role')}</label>
            <select id={`${baseId}-role`} className="form-control input-sm" value={filter.role} onChange={(event) => setFilter({ ...filter, role: event.target.value })}>
              <option value="">{t('Signups.AllRoles')}</option>
              {roles.map((role) => (
                <option key={role.id} value={role.id}>
                  {role.name}
                </option>
              ))}
            </select>
          </div>
        ) : null}
        <div className="checkbox rg-ss-check">
          <label>
            <input type="checkbox" checked={filter.eligibleOnly} onChange={(event) => setFilter({ ...filter, eligibleOnly: event.target.checked })} /> {t('Signups.EligibleOnly')}
          </label>
        </div>
        <div className="checkbox rg-ss-check">
          <label>
            <input type="checkbox" checked={filter.includeMine} onChange={(event) => setFilter({ ...filter, includeMine: event.target.checked })} /> {t('Signups.ShowMine')}
          </label>
        </div>
        {loading ? <i className="fa fa-spinner fa-spin rg-ss-busy" aria-hidden="true" /> : null}
      </div>

      {!rangeValid ? (
        <p className="rg-ss-alert rg-ss-alert-warning" role="alert">
          <i className="fa fa-exclamation-triangle" aria-hidden="true" /> {t('Signups.RangeTooLong')}
        </p>
      ) : null}

      {error ? (
        <div className="rg-ss-alert rg-ss-alert-danger" role="alert">
          <i className="fa fa-exclamation-circle" aria-hidden="true" /> {t('Schedule.LoadError')} ({errorText(t, error)}){' '}
          <button type="button" className="btn btn-default btn-xs" onClick={() => setReload((n) => n + 1)}>
            {t('Schedule.Retry')}
          </button>
        </div>
      ) : null}

      <CoverageStrip days={cells} t={t} format={fmt} onSelectDay={focusDay} />

      {rangeValid && grouped.length === 0 && !loading && !error ? (
        <p className="rg-ss-empty">
          <i className="fa fa-calendar-o" aria-hidden="true" /> {t('Signups.Empty')}
        </p>
      ) : null}

      {grouped.map(({ day, items }) => (
        <section key={day} className="rg-ss-dayblock" aria-labelledby={`${baseId}-${day}`}>
          <h3 id={`${baseId}-${day}`} className="rg-ss-dayhead" tabIndex={-1}>
            {formatDay(day, fmt, 'long')}
          </h3>
          <ul className="rg-ss-cards">
            {items.map((item) => (
              <BoardCard key={item.Key} day={item} myRoleIds={myRoleIds} onAction={begin} pageT={t} fmt={fmt} config={config} />
            ))}
          </ul>
        </section>
      ))}

      {action ? (
        <LaborConfirmDialog
          t={t}
          title={actionTitle(action.kind)}
          summary={
            <>
              <p>
                <strong>{action.day.Name}</strong>
                {action.group ? ` · ${action.group.Name}` : ''}
              </p>
              <p>
                {formatDay(action.day.Start, fmt, 'long')}, {formatWindow(action.day.Start, action.day.End, fmt, action.day.AllDay, t('Schedule.AllDay'))}
              </p>
              {action.kind === 'withdraw' ? <p>{t('Signups.WithdrawText', action.day.Name, formatDay(action.day.Start, fmt))}</p> : null}
              {action.kind === 'signup' && action.day.RequireApproval ? (
                <p className="rg-ss-muted">
                  <i className="fa fa-check-square-o" aria-hidden="true" /> {t('Signups.ApprovalRequired')}
                </p>
              ) : null}
            </>
          }
          check={action.kind === 'signup' ? check : null}
          checking={checking}
          forceReason={forceReason}
          returnedFindings={returnedFindings}
          error={actionError}
          confirmLabel={
            action.kind === 'signup'
              ? t('Signups.SignUp')
              : action.kind === 'withdraw'
                ? t('Signups.Withdraw')
                : action.kind === 'waitlist'
                  ? t('Signups.JoinWaitlist')
                  : t('Signups.LeaveWaitlist')
          }
          danger={action.kind === 'withdraw' || action.kind === 'leave'}
          busy={busy}
          onConfirm={confirm}
          onClose={close}
        />
      ) : null}
    </div>
  );
}

interface BoardCardProps {
  day: ScheduleDay;
  myRoleIds: readonly number[];
  onAction: (kind: ActionKind, day: ScheduleDay, group: ScheduleGroup | null) => void;
  pageT: ReturnType<typeof useSchedulePage>['t'];
  fmt: ReturnType<typeof useSchedulePage>['format'];
  config: ReturnType<typeof useSchedulePage>['config'];
}

function BoardCard({ day, myRoleIds, onAction, pageT: t, fmt, config }: BoardCardProps) {
  const headingId = useId();
  const color = normalizeColor(day.Color);
  const eligibility = groupEligibility(day, myRoleIds);
  const context = `${day.Name}, ${formatDay(day.Start, fmt)}`;
  const canWithdraw = !day.Started && !!day.MySignupId && (day.MyState === 1 || day.MyState === 2);
  const onWaitlist = day.MyState === 4 && !day.Started;
  const href = routeFor(config.DayUrl, day.ShiftDayId);

  return (
    <li className={`rg-ss-card${day.Mine ? ' rg-ss-card-mine' : ''}`}>
      <article aria-labelledby={headingId}>
        <header className="rg-ss-card-head">
          <span className="rg-ss-swatch" style={{ backgroundColor: color, color: contrastText(color) }} aria-hidden="true">
            <i className="fa fa-calendar" />
          </span>
          <div className="rg-ss-card-title">
            <h4 id={headingId}>{day.Name}</h4>
            <span className="rg-ss-when">{formatWindow(day.Start, day.End, fmt, day.AllDay, t('Schedule.AllDay'))}</span>
          </div>
          <div className="rg-ss-badges">
            <FillBadge t={t} fill={day.Fill} needed={day.Needed} />
            <StateBadge t={t} state={day.MyState} />
            {day.RequireApproval ? (
              <span className="rg-ss-badge rg-ss-badge-muted">
                <i className="fa fa-check-square-o" aria-hidden="true" /> {t('Signups.ApprovalRequired')}
              </span>
            ) : null}
          </div>
        </header>

        {day.Started ? (
          <p className="rg-ss-muted">
            <i className="fa fa-clock-o" aria-hidden="true" /> {t('Signups.Started')}
          </p>
        ) : null}

        {day.Groups.length === 0 ? (
          <div className="rg-ss-grouprow">
            <span className="rg-ss-groupname">{t('Signups.NoNeeds')}</span>
            {day.CanSignup && !day.Started ? (
              <button type="button" className="btn btn-primary btn-sm" onClick={() => onAction('signup', day, null)}>
                <i className="fa fa-plus" aria-hidden="true" /> {t('Signups.SignUp')}
                <span className="rg-sr-only">, {context}</span>
              </button>
            ) : null}
          </div>
        ) : (
          <ul className="rg-ss-groups">
            {eligibility.map(({ group, state, matchingRoles, missingRoles }) => {
              const verb = groupAction(day, group, config.Waitlist);
              const mineHere = day.MyGroupId === group.GroupId;
              return (
                <li key={group.GroupId} className={`rg-ss-grouprow rg-ss-elig-${state}`}>
                  <div className="rg-ss-groupinfo">
                    <span className="rg-ss-groupname">{group.Name}</span>
                    <span className="rg-ss-needs">
                      {group.Needs.length === 0
                        ? t('Signups.NoNeeds')
                        : group.Needs.map((need) => `${need.Name}: ${need.Needed > 0 ? t('Schedule.Needed', need.Needed) : t('Schedule.FillFilled')}`).join(' · ')}
                    </span>
                    <span className="rg-ss-elig">
                      {state === 'full' ? (
                        <>
                          <i className="fa fa-lock" aria-hidden="true" /> {t('Signups.GroupFull')}
                        </>
                      ) : state === 'role' ? (
                        <>
                          <i className="fa fa-id-badge" aria-hidden="true" /> {t('Signups.NeedsRole', missingRoles.join(', '))}
                        </>
                      ) : matchingRoles.length > 0 ? (
                        <>
                          <i className="fa fa-check" aria-hidden="true" /> {t('Signups.Eligible', matchingRoles.join(', '))}
                        </>
                      ) : null}
                      {group.Needed > 0 ? ` · ${t('Schedule.Needed', group.Needed)}` : ''}
                      {group.Waitlisted > 0 ? ` · ${t('Schedule.Waitlisted', group.Waitlisted)}` : ''}
                    </span>
                  </div>
                  <div className="rg-ss-groupactions">
                    {verb === 'signup' && state !== 'role' ? (
                      <button type="button" className="btn btn-primary btn-sm" onClick={() => onAction('signup', day, group)}>
                        <i className="fa fa-plus" aria-hidden="true" /> {t('Signups.SignUp')}
                        <span className="rg-sr-only">
                          , {context}, {group.Name}
                        </span>
                      </button>
                    ) : null}
                    {verb === 'waitlist' && state !== 'role' ? (
                      <button type="button" className="btn btn-default btn-sm" onClick={() => onAction('waitlist', day, group)}>
                        <i className="fa fa-list-ol" aria-hidden="true" /> {t('Signups.JoinWaitlist')}
                        <span className="rg-sr-only">
                          , {context}, {group.Name}
                        </span>
                      </button>
                    ) : null}
                    {mineHere && canWithdraw ? (
                      <button type="button" className="btn btn-default btn-sm" onClick={() => onAction('withdraw', day, group)}>
                        <i className="fa fa-sign-out" aria-hidden="true" /> {t('Signups.Withdraw')}
                        <span className="rg-sr-only">, {context}</span>
                      </button>
                    ) : null}
                    {mineHere && onWaitlist ? (
                      <button type="button" className="btn btn-default btn-sm" onClick={() => onAction('leave', day, group)}>
                        <i className="fa fa-times" aria-hidden="true" /> {t('Signups.LeaveWaitlist')}
                        <span className="rg-sr-only">, {context}</span>
                      </button>
                    ) : null}
                  </div>
                </li>
              );
            })}
          </ul>
        )}

        {day.Groups.length === 0 && (canWithdraw || onWaitlist) ? (
          <div className="rg-ss-grouprow">
            {canWithdraw ? (
              <button type="button" className="btn btn-default btn-sm" onClick={() => onAction('withdraw', day, null)}>
                <i className="fa fa-sign-out" aria-hidden="true" /> {t('Signups.Withdraw')}
                <span className="rg-sr-only">, {context}</span>
              </button>
            ) : (
              <button type="button" className="btn btn-default btn-sm" onClick={() => onAction('leave', day, null)}>
                <i className="fa fa-times" aria-hidden="true" /> {t('Signups.LeaveWaitlist')}
                <span className="rg-sr-only">, {context}</span>
              </button>
            )}
          </div>
        ) : null}

        {href ? (
          <a className="rg-ss-cardlink" href={href}>
            {t('Schedule.Open')}
            <span className="rg-sr-only">: {context}</span>
          </a>
        ) : null}
      </article>
    </li>
  );
}

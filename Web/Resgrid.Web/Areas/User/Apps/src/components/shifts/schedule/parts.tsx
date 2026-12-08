// Pieces shared by the Shifts workspace elements: the page setup (strings, config, formats), fill and state badges (icon + text, never
// color alone), the labor rule confirmation dialog (SM4 findings before an action) and the realtime refresh.

import { useEffect, useId, useMemo, useRef, useState, type ReactNode } from 'react';
import { Dialog } from '../../shared/overlays';
import { subscribeShiftRosterUpdates } from '../../../runtime/shiftRosterEvents';
import { ENGLISH, makeT, type Strings, type Translate } from './i18n';
import { intlLocale } from './locale';
import { DEFAULT_CONFIG, type FillState, type LaborCheck, type LaborFinding, type MyState, type OperationResult, type ScheduleConfig } from './model';
import type { FormatOptions } from './time';

export interface ScheduleElementProps {
  strings?: Strings | null;
  config?: Partial<ScheduleConfig> | null;
  hostElement?: HTMLElement;
}

export interface SchedulePage {
  t: Translate;
  config: ScheduleConfig;
  format: FormatOptions;
}

/** Strings, config (defaults filled in) and the Intl options every label uses. */
export function useSchedulePage(strings: Strings | null | undefined, config: Partial<ScheduleConfig> | null | undefined): SchedulePage {
  return useMemo(() => {
    const merged: ScheduleConfig = { ...DEFAULT_CONFIG, ...(config ?? {}) };
    return {
      t: makeT(strings),
      config: merged,
      format: { locale: intlLocale(merged.Culture), hour12: merged.Use24HourTime ? false : undefined },
    };
  }, [strings, config]);
}

/** The error line for a v4 ErrorCode (snake_case) or a transport failure. */
export function errorText(t: Translate, code: string | null | undefined): string {
  const value = (code ?? '').trim();
  if (!value) {
    return t('Schedule.ErrorGeneric', '?');
  }
  const key = `Schedule.Error.${value}`;
  return ENGLISH[key] !== undefined ? t(key) : t('Schedule.ErrorGeneric', value);
}

/** Whether a v4 operation result is a refusal. */
export function failed(result: OperationResult | null | undefined): boolean {
  return !result || (result.Status ?? '').toLowerCase() === 'failure' || !!(result.ErrorCode && result.ErrorCode.length > 0);
}

const FILL_ICON: Record<FillState, string> = {
  filled: 'fa-check-circle',
  short: 'fa-exclamation-triangle',
  open: 'fa-circle-o',
  none: 'fa-minus-circle',
};

export function fillText(t: Translate, fill: FillState, needed: number): string {
  switch (fill) {
    case 'filled':
      return t('Schedule.FillFilled');
    case 'short':
      return t('Schedule.FillShort', needed);
    case 'open':
      return t('Schedule.FillOpen', needed);
    default:
      return t('Schedule.FillNone');
  }
}

export function FillBadge({ t, fill, needed, compact }: { t: Translate; fill: FillState; needed: number; compact?: boolean }) {
  if (fill === 'none' && compact) {
    return null;
  }
  return (
    <span className={`rg-ss-badge rg-ss-fill-${fill}`}>
      <i className={`fa ${FILL_ICON[fill]}`} aria-hidden="true" /> {fillText(t, fill, needed)}
    </span>
  );
}

const STATE_ICON: Record<number, string> = {
  1: 'fa-user',
  2: 'fa-hourglass-half',
  3: 'fa-ban',
  4: 'fa-list-ol',
  5: 'fa-plane',
};

export function stateText(t: Translate, state: MyState): string {
  return state > 0 ? t(`Schedule.State${state}`) : '';
}

export function StateBadge({ t, state }: { t: Translate; state: MyState }) {
  if (!state) {
    return null;
  }
  return (
    <span className={`rg-ss-badge rg-ss-state-${state}`}>
      <i className={`fa ${STATE_ICON[state] ?? 'fa-user'}`} aria-hidden="true" /> {stateText(t, state)}
    </span>
  );
}

// ---------------------------------------------------------------- labor rules

const SEVERITY_ICON: Record<number, string> = { 0: 'fa-info-circle', 1: 'fa-exclamation-triangle', 2: 'fa-ban', 3: 'fa-pencil-square-o' };

export function LaborFindings({ t, findings }: { t: Translate; findings: readonly LaborFinding[] }) {
  if (findings.length === 0) {
    return null;
  }
  const version = findings.find((f) => (f.RuleSetVersion ?? 0) > 0)?.RuleSetVersion;
  return (
    <div className="rg-ss-findings">
      <ul>
        {findings.map((finding, index) => (
          <li key={index} className={`rg-ss-finding rg-ss-sev-${finding.Severity}`}>
            <i className={`fa ${SEVERITY_ICON[finding.Severity] ?? 'fa-info-circle'}`} aria-hidden="true" />{' '}
            {finding.SeverityName ? <strong>{finding.SeverityName}: </strong> : null}
            {finding.Message || finding.KindName || ''}
          </li>
        ))}
      </ul>
      {version ? <p className="rg-ss-muted">{t('Schedule.LaborVersion', version)}</p> : null}
    </div>
  );
}

export interface LaborConfirmProps {
  t: Translate;
  title: string;
  summary: ReactNode;
  /** Findings from the check (null while loading or when labor rules are off). */
  check: LaborCheck | null;
  checking: boolean;
  /** The server answered requires_reason: ask for a reason even when the check did not. */
  forceReason?: boolean;
  /** Findings returned with a refused action (shown in place of the check's). */
  returnedFindings?: LaborFinding[] | null;
  error?: string | null;
  confirmLabel: string;
  danger?: boolean;
  withNote?: boolean;
  busy: boolean;
  onConfirm: (input: { reason: string; note: string }) => void;
  onClose: () => void;
}

/** An action's confirmation with its labor rule findings: blocked → no confirm; a reason when a rule asks for one. */
export function LaborConfirmDialog(props: LaborConfirmProps) {
  const { t } = props;
  const [reason, setReason] = useState('');
  const [note, setNote] = useState('');
  const reasonId = useId();
  const noteId = useId();
  const helpId = useId();

  const findings = props.returnedFindings && props.returnedFindings.length > 0 ? props.returnedFindings : (props.check?.Findings ?? []);
  const blocked = !!props.check?.IsBlocked && !props.check.CanOverride;
  const needsReason = !!props.forceReason || !!props.check?.NeedsReason || (!!props.check?.IsBlocked && !!props.check.CanOverride);
  const canConfirm = !props.busy && !props.checking && !blocked && (!needsReason || reason.trim().length > 0);

  return (
    <Dialog
      title={props.title}
      onClose={props.onClose}
      closeLabel={t('Schedule.Close')}
      wide={findings.length > 0}
      footer={
        <>
          <button type="button" className="btn btn-default btn-sm" onClick={props.onClose} data-autofocus>
            {t('Schedule.Cancel')}
          </button>
          <button
            type="button"
            className={`btn btn-sm ${props.danger ? 'btn-danger' : 'btn-primary'}`}
            disabled={!canConfirm}
            aria-busy={props.busy || undefined}
            onClick={() => props.onConfirm({ reason: reason.trim(), note: note.trim() })}
          >
            {props.busy ? <i className="fa fa-spinner fa-spin" aria-hidden="true" /> : null} {props.confirmLabel}
          </button>
        </>
      }
    >
      <div className="rg-ss-dialog">
        <div className="rg-ss-dialog-summary">{props.summary}</div>
        {props.checking ? (
          <p className="rg-ss-muted" role="status">
            <i className="fa fa-spinner fa-spin" aria-hidden="true" /> {t('Schedule.LaborTitle')}
          </p>
        ) : null}
        {findings.length > 0 ? (
          <section aria-label={t('Schedule.LaborTitle')}>
            <h3 className="rg-ss-dialog-heading">{t('Schedule.LaborTitle')}</h3>
            <p className="rg-ss-muted">{t('Schedule.LaborIntro')}</p>
            <LaborFindings t={t} findings={findings} />
          </section>
        ) : null}
        {blocked ? (
          <p className="rg-ss-alert rg-ss-alert-danger" role="alert">
            <i className="fa fa-ban" aria-hidden="true" /> {t('Schedule.LaborBlocked')}
          </p>
        ) : null}
        {!blocked && props.check?.IsBlocked && props.check.CanOverride ? (
          <p className="rg-ss-alert rg-ss-alert-warning">
            <i className="fa fa-exclamation-triangle" aria-hidden="true" /> {t('Schedule.LaborBlockedOverride')}
          </p>
        ) : null}
        {needsReason && !blocked ? (
          <div className="form-group">
            <label htmlFor={reasonId}>{t('Schedule.LaborReason')}</label>
            <textarea
              id={reasonId}
              className="form-control"
              rows={2}
              maxLength={500}
              required
              aria-required="true"
              aria-describedby={helpId}
              value={reason}
              onChange={(event) => setReason(event.target.value)}
            />
            <p id={helpId} className="help-block">
              {t('Schedule.LaborReasonHelp')}
            </p>
          </div>
        ) : null}
        {props.withNote ? (
          <div className="form-group">
            <label htmlFor={noteId}>{t('Approvals.Note')}</label>
            <textarea id={noteId} className="form-control" rows={2} maxLength={1000} value={note} onChange={(event) => setNote(event.target.value)} />
          </div>
        ) : null}
        {props.error ? (
          <p className="rg-ss-alert rg-ss-alert-danger" role="alert">
            <i className="fa fa-exclamation-circle" aria-hidden="true" /> {props.error}
          </p>
        ) : null}
      </div>
    </Dialog>
  );
}

// ---------------------------------------------------------------- realtime

/**
 * Refetches when a roster changes (P's shiftRosterUpdated through the eventing hub). Needs the department id; nothing happens without it
 * (the classic pages that host the calendar without a config).
 */
export function useRosterRefresh(departmentId: number, onUpdate: () => void, shiftId?: number): void {
  const callback = useRef(onUpdate);
  callback.current = onUpdate;

  useEffect(() => {
    if (!departmentId || departmentId <= 0) {
      return undefined;
    }
    let unsubscribe: (() => void) | null = null;
    try {
      unsubscribe = subscribeShiftRosterUpdates(departmentId, () => callback.current(), shiftId && shiftId > 0 ? { shiftId } : undefined);
    } catch {
      // the hub is optional: the page still works with manual refreshes
    }
    return () => {
      unsubscribe?.();
    };
  }, [departmentId, shiftId]);
}

/** The device's own date, only as a placeholder until the server's department-local today arrives. */
export function provisionalToday(): string {
  const now = new Date();
  const pad = (n: number) => String(n).padStart(2, '0');
  return `${now.getFullYear()}-${pad(now.getMonth() + 1)}-${pad(now.getDate())}`;
}

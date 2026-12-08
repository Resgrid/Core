import { useId } from 'react';
import { t, type Strings } from '../board/strings';
import { ApplyModes, RosterScopes, dayCount, isDay } from './rosterChanges';

/*
 * Form pieces shared by the roster change dialogs: how long a change lasts (one-time on the chosen days, or permanent from one day on)
 * with its dates, the merge / replace choice and the labor-rule reason field.
 */

export interface ScopeValue {
  scope: number;
  from: string;
  to: string;
}

export function ScopeChoice({
  value,
  strings,
  onChange,
  disabled,
  allowPermanent = true,
}: {
  value: ScopeValue;
  strings: Strings | null;
  onChange: (next: ScopeValue) => void;
  disabled?: boolean;
  /** false on a sign-up shift: it has no standing roster, so only the one-time choice is offered. */
  allowPermanent?: boolean;
}) {
  const id = useId();
  const permanent = allowPermanent && value.scope === RosterScopes.FromThisDayOn;
  const days = permanent ? 0 : dayCount(value.from, value.to);
  return (
    <>
      <fieldset className="rg-sb-scope rg-rc-fieldset" disabled={disabled}>
        <legend className="rg-rc-legend">{t(strings, 'Board.Rc.Scope')}</legend>
        <label className="rg-sh-choice" htmlFor={`${id}-once`}>
          <input
            type="radio"
            id={`${id}-once`}
            name={`${id}-scope`}
            checked={!permanent}
            onChange={() => onChange({ ...value, scope: RosterScopes.DayOnly, to: isDay(value.to) && value.to >= value.from ? value.to : value.from })}
          />
          <span>
            <strong>{t(strings, 'Board.Rc.ScopeOneTime')}</strong>
            <small>{t(strings, allowPermanent ? 'Board.Rc.ScopeOneTimeHint' : 'Board.ScopeSignupOnly')}</small>
          </span>
        </label>
        {allowPermanent ? (
          <label className="rg-sh-choice" htmlFor={`${id}-on`}>
            <input
              type="radio"
              id={`${id}-on`}
              name={`${id}-scope`}
              checked={permanent}
              onChange={() => onChange({ ...value, scope: RosterScopes.FromThisDayOn })}
            />
            <span>
              <strong>{t(strings, 'Board.Rc.ScopePermanent')}</strong>
              <small>{t(strings, 'Board.Rc.ScopePermanentHint')}</small>
            </span>
          </label>
        ) : null}
      </fieldset>
      <div className="rg-rc-row">
        <label htmlFor={`${id}-from`}>
          {t(strings, permanent ? 'Board.Rc.StartDay' : 'Board.Rc.From')}
          <input
            id={`${id}-from`}
            type="date"
            className="form-control input-sm"
            value={value.from}
            disabled={disabled}
            onChange={(e) => onChange({ ...value, from: e.target.value })}
          />
        </label>
        {!permanent ? (
          <label htmlFor={`${id}-to`}>
            {t(strings, 'Board.Rc.To')}
            <input
              id={`${id}-to`}
              type="date"
              className="form-control input-sm"
              value={value.to}
              min={isDay(value.from) ? value.from : undefined}
              disabled={disabled}
              onChange={(e) => onChange({ ...value, to: e.target.value })}
            />
          </label>
        ) : null}
        {days > 0 ? (
          <span className="rg-rc-days" aria-live="polite">
            {t(strings, 'Board.Rc.DaysChosen', days)}
          </span>
        ) : null}
      </div>
    </>
  );
}

export function ModeChoice({ mode, strings, onChange, disabled }: { mode: number; strings: Strings | null; onChange: (mode: number) => void; disabled?: boolean }) {
  const id = useId();
  return (
    <fieldset className="rg-sb-scope rg-rc-fieldset" disabled={disabled}>
      <legend className="rg-rc-legend">{t(strings, 'Board.Rc.Mode')}</legend>
      <label className="rg-sh-choice" htmlFor={`${id}-merge`}>
        <input type="radio" id={`${id}-merge`} name={`${id}-mode`} checked={mode !== ApplyModes.Replace} onChange={() => onChange(ApplyModes.Merge)} />
        <span>
          <strong>{t(strings, 'Board.Rc.ModeMerge')}</strong>
        </span>
      </label>
      <label className="rg-sh-choice" htmlFor={`${id}-replace`}>
        <input type="radio" id={`${id}-replace`} name={`${id}-mode`} checked={mode === ApplyModes.Replace} onChange={() => onChange(ApplyModes.Replace)} />
        <span>
          <strong>{t(strings, 'Board.Rc.ModeReplace')}</strong>
          <small>{t(strings, 'Board.Rc.ModeReplaceHint')}</small>
        </span>
      </label>
    </fieldset>
  );
}

export function NoteField({ note, strings, onChange, disabled }: { note: string; strings: Strings | null; onChange: (note: string) => void; disabled?: boolean }) {
  const id = useId();
  return (
    <label htmlFor={`${id}-note`}>
      {t(strings, 'Board.Rc.Note')}
      <input id={`${id}-note`} type="text" className="form-control input-sm" maxLength={500} value={note} disabled={disabled} onChange={(e) => onChange(e.target.value)} aria-describedby={`${id}-note-hint`} />
      <small id={`${id}-note-hint`} className="rg-rc-hint">
        {t(strings, 'Board.Rc.NoteHint')}
      </small>
    </label>
  );
}

/** The labor-rule reason (shown when a rule asks for one); it goes with the apply as LaborRuleReason. */
export function ReasonField({ reason, strings, onChange }: { reason: string; strings: Strings | null; onChange: (reason: string) => void }) {
  const id = useId();
  return (
    <label htmlFor={`${id}-reason`}>
      {t(strings, 'Board.ReasonLabel')}
      <textarea
        id={`${id}-reason`}
        className="form-control"
        rows={3}
        maxLength={500}
        value={reason}
        required
        aria-required="true"
        onChange={(e) => onChange(e.target.value)}
      />
    </label>
  );
}

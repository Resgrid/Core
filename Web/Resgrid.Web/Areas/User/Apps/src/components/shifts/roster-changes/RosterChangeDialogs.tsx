import { useEffect, useId, useMemo, useRef, useState, type ReactNode } from 'react';
import { ApiError } from '../../../runtime/api';
import { Dialog } from '../../shared/overlays';
import type { ShiftBoardData } from '../board/boardTypes';
import { formatLocalDate } from '../board/format';
import { t, type Strings } from '../board/strings';
import { applyBulk, applyCopy, applyTemplate, getTemplates, previewApplyTemplate, previewBulk, previewCopy } from './api';
import { RosterChangePreview, rosterErrorText } from './RosterChangePreview';
import { ModeChoice, NoteField, ScopeChoice, type ScopeValue } from './ScopeChoice';
import {
  ChangeKinds,
  MAX_BULK_ROWS,
  TemplateKinds,
  appliedAnnouncement,
  applyEnabled,
  bulkRequest,
  copyEnd,
  copyRequest,
  defaultBulkForm,
  defaultCopyForm,
  defaultTemplateForm,
  newBulkRow,
  oneTimeOnly,
  outcomeError,
  permanentAllowed,
  rosterTemplates,
  summarizeOutcome,
  templateRequest,
  validateBulk,
  validateCopy,
  validateTemplate,
  type BulkForm,
  type BulkRow,
  type CopyForm,
  type CopySpan,
  type OutcomeSummary,
  type RosterChangeResult,
  type ShiftTemplateInfo,
  type TemplateForm,
  type TextRef,
} from './rosterChanges';

/*
 * The board's roster change dialogs (Shifts SM2): Copy day / Copy week, Bulk change (one-time on chosen days, or permanent from a day
 * on) and Apply template. Each is form -> preview (nothing saved; labor rules checked) -> apply. A labor rule that asks for a reason
 * shows the reason field and the apply sends it; a blocking rule disables apply. After an apply the board reloads and announces.
 */

export interface RosterDialogProps {
  data: ShiftBoardData;
  /** The board's anchor day (department-local yyyy-MM-dd). */
  anchor: string;
  /** The board's shift and group filters (0 = all). */
  shiftId: number;
  groupId: number;
  strings: Strings | null;
  culture?: string;
  onClose: () => void;
  /** The apply worked: `announcement` is the sentence for the live region. */
  onApplied: (announcement: string) => void;
}

interface Option {
  id: number;
  name: string;
}

/** Shifts the caller manages on the board first, then the other shifts of the department. */
function shiftOptions(data: ShiftBoardData): Option[] {
  const managed = data.Shifts.filter((s) => s.CanManage).map((s) => ({ id: s.ShiftId, name: s.Name }));
  const seen = new Set(data.Shifts.map((s) => s.ShiftId));
  const others = data.ShiftOptions.filter((s) => !seen.has(s.ShiftId)).map((s) => ({ id: s.ShiftId, name: s.Name }));
  return [...managed, ...others];
}

/** The shift's groups when the board has the shift, else the department's groups (`known` false: the shift's groups are not loaded). */
function groupsOf(data: ShiftBoardData, shiftId: number): { groups: Option[]; known: boolean } {
  const shift = data.Shifts.find((s) => s.ShiftId === shiftId);
  if (shift) {
    return { groups: shift.Groups.map((g) => ({ id: g.GroupId, name: g.Name })), known: true };
  }
  return { groups: data.Groups.map((g) => ({ id: g.GroupId, name: g.Name })), known: false };
}

function defaultShift(data: ShiftBoardData, shiftId: number): number {
  const options = shiftOptions(data);
  if (shiftId > 0 && options.some((o) => o.id === shiftId)) {
    return shiftId;
  }
  return options[0]?.id ?? 0;
}

function errorCodeOf(error: unknown): string {
  return error instanceof ApiError && error.status >= 400 && error.status < 500 ? 'invalid_request' : 'network';
}

function textOf(strings: Strings | null, ref: TextRef): string {
  return t(strings, ref.key, ...ref.args);
}

// ---------- The preview -> apply flow shared by the three dialogs ----------

interface Flow {
  step: 'form' | 'preview';
  busy: 'preview' | 'apply' | null;
  summary: OutcomeSummary | null;
  error: string;
  invalid: TextRef | null;
  reason: string;
}

function useRosterFlow<TBody>(
  send: { preview: (body: TBody) => Promise<RosterChangeResult>; apply: (body: TBody) => Promise<RosterChangeResult> },
  strings: Strings | null,
  onApplied: (announcement: string) => void,
) {
  const [flow, setFlow] = useState<Flow>({ step: 'form', busy: null, summary: null, error: '', invalid: null, reason: '' });
  const live = useRef(true);
  useEffect(() => {
    live.current = true;
    return () => {
      live.current = false;
    };
  }, []);

  const preview = (invalid: TextRef | null, body: () => TBody) => {
    if (flow.busy) {
      return;
    }
    if (invalid) {
      setFlow((f) => ({ ...f, invalid, error: '' }));
      return;
    }
    setFlow((f) => ({ ...f, busy: 'preview', invalid: null, error: '' }));
    send
      .preview(body())
      .then((result) => {
        if (!live.current) {
          return;
        }
        const summary = summarizeOutcome(result, 'preview');
        const refused = summary.errorCode !== '' && summary.errorCode !== 'requires_reason' && summary.rows.length === 0;
        setFlow((f) =>
          refused
            ? { ...f, busy: null, error: summary.errorCode }
            : { ...f, busy: null, step: 'preview', summary, reason: '', error: outcomeError(summary) },
        );
      })
      .catch((error: unknown) => {
        if (live.current) {
          setFlow((f) => ({ ...f, busy: null, error: errorCodeOf(error) }));
        }
      });
  };

  const apply = (body: (reason: string) => TBody) => {
    if (!applyEnabled(flow.summary, flow.reason) || flow.busy) {
      return;
    }
    setFlow((f) => ({ ...f, busy: 'apply', error: '' }));
    send
      .apply(body(flow.summary?.needsReason ? flow.reason : ''))
      .then((result) => {
        if (!live.current) {
          return;
        }
        const summary = summarizeOutcome(result, 'apply');
        if (summary.applied) {
          setFlow((f) => ({ ...f, busy: null }));
          onApplied(textOf(strings, appliedAnnouncement(summary)));
          return;
        }
        // A labor gate (requires_reason / labor_rule_blocked) or a refusal: stay on the preview, refreshed when the reply has items.
        setFlow((f) => ({
          ...f,
          busy: null,
          summary: summary.rows.length > 0 ? summary : f.summary,
          error: summary.rows.length > 0 ? outcomeError(summary) : summary.errorCode,
        }));
      })
      .catch((error: unknown) => {
        if (live.current) {
          setFlow((f) => ({ ...f, busy: null, error: errorCodeOf(error) }));
        }
      });
  };

  const back = () => setFlow((f) => ({ ...f, step: 'form', summary: null, error: '', reason: '' }));
  const setReason = (reason: string) => setFlow((f) => ({ ...f, reason }));
  const clearInvalid = () => setFlow((f) => (f.invalid || f.error ? { ...f, invalid: null, error: f.step === 'form' ? '' : f.error } : f));

  return { flow, preview, apply, back, setReason, clearInvalid };
}

function FlowDialog({
  title,
  flow,
  strings,
  culture,
  data,
  intro,
  onClose,
  onPreview,
  onApply,
  onBack,
  onReason,
  children,
}: {
  title: string;
  flow: Flow;
  strings: Strings | null;
  culture?: string;
  data: ShiftBoardData;
  intro: string;
  onClose: () => void;
  onPreview: () => void;
  onApply: () => void;
  onBack: () => void;
  onReason: (reason: string) => void;
  children: ReactNode;
}) {
  const busy = flow.busy !== null;
  const footer =
    flow.step === 'form' ? (
      <>
        <button type="button" className="btn btn-default btn-sm" onClick={onClose}>
          {t(strings, 'Board.Cancel')}
        </button>
        <button type="button" className="btn btn-primary btn-sm" onClick={onPreview} aria-disabled={busy} aria-busy={flow.busy === 'preview'}>
          {flow.busy === 'preview' ? (
            <>
              <i className="fa fa-spinner fa-spin" aria-hidden="true" /> {t(strings, 'Board.Rc.Previewing')}
            </>
          ) : (
            t(strings, 'Board.Rc.Preview')
          )}
        </button>
      </>
    ) : (
      <>
        <button type="button" className="btn btn-default btn-sm" onClick={() => (busy ? undefined : onBack())} aria-disabled={busy}>
          {t(strings, 'Board.Rc.Back')}
        </button>
        <button
          type="button"
          className="btn btn-primary btn-sm"
          onClick={onApply}
          disabled={!applyEnabled(flow.summary, flow.reason)}
          aria-disabled={busy}
          aria-busy={flow.busy === 'apply'}
        >
          {flow.busy === 'apply' ? (
            <>
              <i className="fa fa-spinner fa-spin" aria-hidden="true" /> {t(strings, 'Board.Rc.Applying')}
            </>
          ) : (
            t(strings, 'Board.Rc.Apply')
          )}
        </button>
      </>
    );

  return (
    <Dialog title={title} onClose={busy ? () => undefined : onClose} closeLabel={t(strings, 'Board.Close')} wide footer={footer}>
      <div className="rg-rc" aria-busy={busy}>
        {flow.error ? (
          <div className="alert alert-danger rg-rc-alert" role="alert">
            <i className="fa fa-exclamation-circle" aria-hidden="true" /> {rosterErrorText(strings, flow.error)}
          </div>
        ) : null}
        {flow.step === 'form' ? (
          <>
            <p className="rg-rc-intro">{intro}</p>
            {flow.invalid ? (
              <div className="alert alert-warning rg-rc-alert" role="alert">
                <i className="fa fa-exclamation-triangle" aria-hidden="true" /> {textOf(strings, flow.invalid)}
              </div>
            ) : null}
            {children}
          </>
        ) : flow.summary ? (
          <RosterChangePreview summary={flow.summary} data={data} strings={strings} culture={culture} reason={flow.reason} onReason={onReason} />
        ) : null}
      </div>
    </Dialog>
  );
}

function ShiftSelect({
  label,
  value,
  options,
  strings,
  emptyLabel,
  onChange,
  autoFocus,
}: {
  label: string;
  value: number;
  options: Option[];
  strings: Strings | null;
  emptyLabel?: string;
  onChange: (value: number) => void;
  autoFocus?: boolean;
}) {
  const id = useId();
  return (
    <label htmlFor={id}>
      {label}
      <select id={id} className="form-control input-sm" value={value} onChange={(e) => onChange(Number(e.target.value) || 0)} data-autofocus={autoFocus ? true : undefined}>
        {emptyLabel ? <option value={0}>{emptyLabel}</option> : value ? null : <option value={0}>{t(strings, 'Board.Shift')}</option>}
        {options.map((option) => (
          <option key={option.id} value={option.id}>
            {option.name}
          </option>
        ))}
      </select>
    </label>
  );
}

// ---------- Copy day / Copy week ----------

export function CopyDialog(props: RosterDialogProps & { span: CopySpan }) {
  const { data, strings, culture, span } = props;
  const ids = useId();
  const [form, setForm] = useState<CopyForm>(() => {
    const shiftId = defaultShift(data, props.shiftId);
    const groupId = groupsOf(data, shiftId).groups.some((g) => g.id === props.groupId) ? props.groupId : 0;
    return defaultCopyForm(span, props.anchor, shiftId, groupId);
  });
  const { flow, preview, apply, back, setReason, clearInvalid } = useRosterFlow({ preview: previewCopy, apply: applyCopy }, strings, props.onApplied);
  const shifts = useMemo(() => shiftOptions(data), [data]);
  const targetShift = form.targetShiftId > 0 ? form.targetShiftId : form.sourceShiftId;
  const groups = groupsOf(data, targetShift).groups;
  const week = span === 'week';

  const update = (patch: Partial<CopyForm>) => {
    clearInvalid();
    setForm((f) => ({ ...f, ...patch }));
  };

  return (
    <FlowDialog
      title={t(strings, week ? 'Board.Copy.WeekTitle' : 'Board.Copy.DayTitle')}
      intro={t(strings, 'Board.Copy.Intro')}
      flow={flow}
      strings={strings}
      culture={culture}
      data={data}
      onClose={props.onClose}
      onPreview={() => preview(validateCopy(form), () => copyRequest(form))}
      onApply={() => apply((reason) => copyRequest(form, reason))}
      onBack={back}
      onReason={setReason}
    >
      <div className="rg-rc-row">
        <ShiftSelect label={t(strings, 'Board.Copy.SourceShift')} value={form.sourceShiftId} options={shifts} strings={strings} onChange={(v) => update({ sourceShiftId: v, targetShiftId: v === form.targetShiftId ? 0 : form.targetShiftId, groupId: 0 })} autoFocus />
        <label htmlFor={`${ids}-from`}>
          {t(strings, week ? 'Board.Copy.SourceWeek' : 'Board.Copy.SourceDay')}
          <input id={`${ids}-from`} type="date" className="form-control input-sm" value={form.sourceStart} onChange={(e) => update({ sourceStart: e.target.value })} />
        </label>
        {week && form.sourceStart ? <span className="rg-rc-days">{t(strings, 'Board.Copy.Through', formatLocalDate(copyEnd(form.sourceStart, span), culture))}</span> : null}
      </div>
      <div className="rg-rc-row">
        <ShiftSelect
          label={t(strings, 'Board.Copy.TargetShift')}
          value={form.targetShiftId}
          options={shifts.filter((s) => s.id !== form.sourceShiftId)}
          strings={strings}
          emptyLabel={t(strings, 'Board.Copy.SameShift')}
          onChange={(v) => update({ targetShiftId: v, groupId: 0 })}
        />
        <label htmlFor={`${ids}-to`}>
          {t(strings, week ? 'Board.Copy.TargetWeek' : 'Board.Copy.TargetDay')}
          <input id={`${ids}-to`} type="date" className="form-control input-sm" value={form.targetStart} onChange={(e) => update({ targetStart: e.target.value })} />
        </label>
        {week && form.targetStart ? <span className="rg-rc-days">{t(strings, 'Board.Copy.Through', formatLocalDate(copyEnd(form.targetStart, span), culture))}</span> : null}
      </div>
      {groups.length > 0 ? (
        <label htmlFor={`${ids}-group`}>
          {t(strings, 'Board.Group')}
          <select id={`${ids}-group`} className="form-control input-sm" value={form.groupId} onChange={(e) => update({ groupId: Number(e.target.value) || 0 })}>
            <option value={0}>{t(strings, 'Board.AllGroups')}</option>
            {groups.map((g) => (
              <option key={g.id} value={g.id}>
                {g.name}
              </option>
            ))}
          </select>
        </label>
      ) : null}
      <ModeChoice mode={form.mode} strings={strings} onChange={(mode) => update({ mode })} />
      <NoteField note={form.note} strings={strings} onChange={(note) => update({ note })} />
    </FlowDialog>
  );
}

// ---------- Bulk one-time / permanent changes ----------

function firstGroup(groups: Option[], preferred: number): number {
  if (preferred > 0 && groups.some((g) => g.id === preferred)) {
    return preferred;
  }
  return groups[0]?.id ?? 0;
}

export function BulkChangeDialog(props: RosterDialogProps) {
  const { data, strings, culture } = props;
  const ids = useId();
  const shifts = useMemo(() => shiftOptions(data), [data]);
  const [form, setForm] = useState<BulkForm>(() => {
    const shiftId = defaultShift(data, props.shiftId);
    return defaultBulkForm(props.anchor, shiftId, firstGroup(groupsOf(data, shiftId).groups, props.groupId));
  });
  const nextRow = useRef(2);
  const { flow, preview, apply, back, setReason, clearInvalid } = useRosterFlow({ preview: previewBulk, apply: applyBulk }, strings, props.onApplied);
  const { groups, known } = groupsOf(data, form.shiftId);
  const shiftHasGroups = known && groups.length > 0;
  const members = useMemo(() => [...data.Members].sort((a, b) => a.Name.localeCompare(b.Name)), [data]);

  const update = (patch: Partial<BulkForm>) => {
    clearInvalid();
    setForm((f) => ({ ...f, ...patch }));
  };

  const updateRow = (id: number, patch: Partial<BulkRow>) => {
    clearInvalid();
    setForm((f) => ({ ...f, rows: f.rows.map((row) => (row.id === id ? { ...row, ...patch } : row)) }));
  };

  const changeShift = (shiftId: number) => {
    const group = firstGroup(groupsOf(data, shiftId).groups, props.groupId);
    const dates = oneTimeOnly({ scope: form.scope, from: form.from, to: form.to }, permanentAllowed(data, shiftId));
    update({ shiftId, ...dates, rows: form.rows.map((row) => ({ ...row, fromGroupId: 0, toGroupId: row.kind === ChangeKinds.Remove ? 0 : group })) });
  };

  const addRow = () => {
    if (form.rows.length >= MAX_BULK_ROWS) {
      return;
    }
    update({ rows: [...form.rows, newBulkRow(nextRow.current++, firstGroup(groups, props.groupId))] });
  };

  const groupSelect = (row: BulkRow, which: 'from' | 'to') => {
    const id = `${ids}-${which}-${row.id}`;
    const value = which === 'from' ? row.fromGroupId : row.toGroupId;
    return (
      <label htmlFor={id}>
        {t(strings, which === 'from' ? 'Board.Bulk.FromGroup' : 'Board.Bulk.ToGroup')}
        <select
          id={id}
          className="form-control input-sm"
          value={value}
          onChange={(e) => updateRow(row.id, which === 'from' ? { fromGroupId: Number(e.target.value) || 0 } : { toGroupId: Number(e.target.value) || 0 })}
        >
          {which === 'from' && row.kind === ChangeKinds.Remove ? (
            <option value={0}>{t(strings, 'Board.Bulk.AnyGroup')}</option>
          ) : !shiftHasGroups || !value ? (
            <option value={0}>{shiftHasGroups ? t(strings, 'Board.Bulk.ChooseGroup') : t(strings, 'Board.NoGroup')}</option>
          ) : null}
          {groups.map((g) => (
            <option key={g.id} value={g.id}>
              {g.name}
            </option>
          ))}
        </select>
      </label>
    );
  };

  // A sign-up shift has no standing roster: one-time changes only (Core refuses a permanent one there).
  const allowPermanent = permanentAllowed(data, form.shiftId);
  const scopeValue: ScopeValue = oneTimeOnly({ scope: form.scope, from: form.from, to: form.to }, allowPermanent);
  const sendForm = oneTimeOnly(form, allowPermanent);

  return (
    <FlowDialog
      title={t(strings, 'Board.Bulk.Title')}
      intro={t(strings, 'Board.Bulk.Intro')}
      flow={flow}
      strings={strings}
      culture={culture}
      data={data}
      onClose={props.onClose}
      onPreview={() => preview(validateBulk(sendForm, shiftHasGroups), () => bulkRequest(sendForm))}
      onApply={() => apply((reason) => bulkRequest(sendForm, reason))}
      onBack={back}
      onReason={setReason}
    >
      <ShiftSelect label={t(strings, 'Board.Shift')} value={form.shiftId} options={shifts} strings={strings} onChange={changeShift} autoFocus />
      <ScopeChoice value={scopeValue} strings={strings} allowPermanent={allowPermanent} onChange={(next) => update(next)} />
      <div className="rg-rc-changes">
        <h4 className="rg-rc-subhead">{t(strings, 'Board.Bulk.Changes')}</h4>
        {form.rows.map((row, index) => (
          <fieldset key={row.id} className="rg-rc-change">
            <legend className="rg-rc-legend">
              {t(strings, 'Board.Bulk.RowLabel', index + 1)}
            </legend>
            <label htmlFor={`${ids}-kind-${row.id}`}>
              {t(strings, 'Board.Bulk.Kind')}
              <select
                id={`${ids}-kind-${row.id}`}
                className="form-control input-sm"
                value={row.kind}
                onChange={(e) => {
                  const kind = Number(e.target.value);
                  updateRow(row.id, {
                    kind,
                    fromGroupId: kind === ChangeKinds.Add ? 0 : row.fromGroupId,
                    toGroupId: kind === ChangeKinds.Remove ? 0 : row.toGroupId || firstGroup(groups, props.groupId),
                  });
                }}
              >
                <option value={ChangeKinds.Add}>{t(strings, 'Board.Bulk.KindAdd')}</option>
                <option value={ChangeKinds.Remove}>{t(strings, 'Board.Bulk.KindRemove')}</option>
                <option value={ChangeKinds.Move}>{t(strings, 'Board.Bulk.KindMove')}</option>
              </select>
            </label>
            <label htmlFor={`${ids}-member-${row.id}`}>
              {t(strings, 'Board.Bulk.Member')}
              <select id={`${ids}-member-${row.id}`} className="form-control input-sm" value={row.userId} onChange={(e) => updateRow(row.id, { userId: e.target.value })}>
                <option value="">{t(strings, 'Board.Bulk.ChooseMember')}</option>
                {members.map((m) => (
                  <option key={m.UserId} value={m.UserId}>
                    {m.Name}
                  </option>
                ))}
              </select>
            </label>
            {row.kind !== ChangeKinds.Add ? groupSelect(row, 'from') : null}
            {row.kind !== ChangeKinds.Remove ? groupSelect(row, 'to') : null}
            <button
              type="button"
              className="btn btn-default btn-sm rg-rc-remove-row"
              aria-label={`${t(strings, 'Board.Bulk.RemoveRow')} (${t(strings, 'Board.Bulk.RowLabel', index + 1)})`}
              title={t(strings, 'Board.Bulk.RemoveRow')}
              disabled={form.rows.length <= 1}
              onClick={() => update({ rows: form.rows.filter((r) => r.id !== row.id) })}
            >
              <i className="fa fa-trash" aria-hidden="true" />
            </button>
          </fieldset>
        ))}
        <button type="button" className="btn btn-default btn-sm" onClick={addRow} disabled={form.rows.length >= MAX_BULK_ROWS}>
          <i className="fa fa-plus" aria-hidden="true" /> {t(strings, 'Board.Bulk.AddRow')}
        </button>
      </div>
      <NoteField note={form.note} strings={strings} onChange={(note) => update({ note })} />
    </FlowDialog>
  );
}

// ---------- Apply template ----------

export function ApplyTemplateDialog(props: RosterDialogProps) {
  const { data, strings, culture } = props;
  const ids = useId();
  const shifts = useMemo(() => shiftOptions(data), [data]);
  const [templates, setTemplates] = useState<ShiftTemplateInfo[] | null>(null);
  const [loadFailed, setLoadFailed] = useState(false);
  const [form, setForm] = useState<TemplateForm>(() => defaultTemplateForm(props.anchor));
  const templateRef = useRef<HTMLSelectElement | null>(null);
  const { flow, preview, apply, back, setReason, clearInvalid } = useRosterFlow({ preview: previewApplyTemplate, apply: applyTemplate }, strings, props.onApplied);

  useEffect(() => {
    let live = true;
    getTemplates(TemplateKinds.DayRoster)
      .then((result) => {
        if (!live) {
          return;
        }
        const list = rosterTemplates(result?.Data);
        setTemplates(list);
        setLoadFailed(!result?.Data);
        if (list.length === 1) {
          setForm((f) => ({ ...f, templateId: list[0].ShiftTemplateId }));
        }
      })
      .catch(() => {
        if (live) {
          setTemplates([]);
          setLoadFailed(true);
        }
      });
    return () => {
      live = false;
    };
  }, []);

  // The list arrives after the dialog opened (focus went to its first control): move focus to the template choice.
  const listed = !!templates && templates.length > 0;
  useEffect(() => {
    if (listed) {
      templateRef.current?.focus();
    }
  }, [listed]);

  const template = templates?.find((x) => x.ShiftTemplateId === form.templateId) ?? null;
  // The shift the template lands on (the chosen one, else the template's own): permanent only on an assigned shift.
  const allowPermanent = permanentAllowed(data, form.shiftId > 0 ? form.shiftId : template?.ShiftId);
  const sendForm = oneTimeOnly(form, allowPermanent);

  const update = (patch: Partial<TemplateForm>) => {
    clearInvalid();
    setForm((f) => ({ ...f, ...patch }));
  };

  let body: ReactNode;
  if (templates === null) {
    body = (
      <p className="rg-rc-note" role="status">
        <i className="fa fa-spinner fa-spin" aria-hidden="true" /> {t(strings, 'Board.Tpl.Loading')}
      </p>
    );
  } else if (loadFailed) {
    body = (
      <div className="alert alert-danger rg-rc-alert" role="alert">
        {t(strings, 'Board.Tpl.LoadFailed')}
      </div>
    );
  } else if (templates.length === 0) {
    body = <p className="rg-rc-note">{t(strings, 'Board.Tpl.None')}</p>;
  } else {
    body = (
      <>
        <label htmlFor={`${ids}-tpl`}>
          {t(strings, 'Board.Tpl.Template')}
          <select
            id={`${ids}-tpl`}
            ref={templateRef}
            className="form-control input-sm"
            value={form.templateId}
            onChange={(e) => update({ templateId: Number(e.target.value) || 0 })}
            aria-describedby={template ? `${ids}-tpl-info` : undefined}
          >
            <option value={0}>{t(strings, 'Board.Tpl.ChooseTemplate')}</option>
            {templates.map((x) => (
              <option key={x.ShiftTemplateId} value={x.ShiftTemplateId}>
                {t(strings, 'Board.Tpl.Option', x.Name, x.EntryCount)}
              </option>
            ))}
          </select>
          {template ? (
            <small id={`${ids}-tpl-info`} className="rg-rc-hint">
              {[template.ShiftName, template.GroupName ? t(strings, 'Board.Tpl.ForGroup', template.GroupName) : ''].filter(Boolean).join(' · ')}
            </small>
          ) : null}
        </label>
        <ShiftSelect
          label={t(strings, 'Board.Tpl.Shift')}
          value={form.shiftId}
          options={shifts.filter((s) => s.id !== template?.ShiftId)}
          strings={strings}
          emptyLabel={template?.ShiftId ? t(strings, 'Board.Tpl.TemplateShift', template.ShiftName ?? '') : t(strings, 'Board.Shift')}
          onChange={(v) => update({ shiftId: v })}
        />
        <ScopeChoice value={{ scope: sendForm.scope, from: sendForm.from, to: sendForm.to }} strings={strings} allowPermanent={allowPermanent} onChange={(next) => update(next)} />
        <ModeChoice mode={form.mode} strings={strings} onChange={(mode) => update({ mode })} />
        <NoteField note={form.note} strings={strings} onChange={(note) => update({ note })} />
      </>
    );
  }

  return (
    <FlowDialog
      title={t(strings, 'Board.Tpl.Title')}
      intro={t(strings, 'Board.Tpl.Intro')}
      flow={flow}
      strings={strings}
      culture={culture}
      data={data}
      onClose={props.onClose}
      onPreview={() => preview(validateTemplate(sendForm, template), () => templateRequest(sendForm))}
      onApply={() => apply((reason) => templateRequest(sendForm, reason))}
      onBack={back}
      onReason={setReason}
    >
      {body}
    </FlowDialog>
  );
}

export type RosterDialogKind = 'copyDay' | 'copyWeek' | 'bulk' | 'template';

/** The open roster change dialog, if any. */
export function RosterChangeDialogs({ open, ...props }: RosterDialogProps & { open: RosterDialogKind | null }) {
  switch (open) {
    case 'copyDay':
      return <CopyDialog {...props} span="day" />;
    case 'copyWeek':
      return <CopyDialog {...props} span="week" />;
    case 'bulk':
      return <BulkChangeDialog {...props} />;
    case 'template':
      return <ApplyTemplateDialog {...props} />;
    default:
      return null;
  }
}

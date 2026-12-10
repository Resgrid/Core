import type { LaborRuleFinding, ShiftBoardData } from '../board/boardTypes';

/*
 * Roster changes on the board (Shifts SM2; agent B's v4 api/v4/ShiftRosterChanges): copy a day or a week, bulk one-time / permanent
 * changes and applying a day roster template. Pure (the node tests import it): request builders, department-local date ranges,
 * validation and the preview / apply outcome summary. Dates are department-local yyyy-MM-dd strings and are never parsed in the
 * device zone. Text is returned as string keys plus arguments; the dialogs turn them into words.
 */

/** RosterChangeScopes: 0 the chosen days only (one-time), 1 the standing roster from one day on (permanent). */
export const RosterScopes = { DayOnly: 0, FromThisDayOn: 1 } as const;
/** RosterApplyModes. */
export const ApplyModes = { Merge: 0, Replace: 1 } as const;
/** RosterChangeKinds. */
export const ChangeKinds = { Add: 1, Remove: 2, Move: 3 } as const;
/** RosterChangeItemStates. */
export const ItemStates = { Apply: 0, NoChange: 1, Skipped: 2, Blocked: 3, Applied: 4, Failed: 5 } as const;
/** ShiftTemplateKinds. */
export const TemplateKinds = { DayRoster: 1, ShiftDefinition: 2 } as const;

/** ShiftRosterChangesService limits (DateLimit, OperationLimit, CopyDayLimit). */
export const DATE_LIMIT = 62;
export const OPERATION_LIMIT = 500;
export const COPY_DAY_LIMIT = 14;
/** Rows a bulk change form takes (a UI limit; the server limit is OPERATION_LIMIT over days x changes). */
export const MAX_BULK_ROWS = 20;

// ---------- v4 contract (Web/Resgrid.Web.Services/Models/v4/ShiftRosterChanges/ShiftRosterChangesModels.cs) ----------

export interface RosterChangeInput {
  Kind: number;
  UserId: string;
  FromGroupId: number | null;
  ToGroupId: number | null;
}

export interface RosterBulkInput {
  ShiftId: number;
  Scope: number;
  Dates: string[];
  Changes: RosterChangeInput[];
  LaborRuleReason?: string;
  Note?: string;
}

export interface RosterCopyInput {
  SourceShiftId: number;
  SourceStart: string;
  Days: number;
  TargetShiftId: number | null;
  TargetStart: string;
  Mode: number;
  GroupId: number | null;
  LaborRuleReason?: string;
  Note?: string;
}

export interface ApplyTemplateInput {
  ShiftTemplateId: number;
  ShiftId: number | null;
  Dates: string[];
  Scope: number;
  Mode: number;
  LaborRuleReason?: string;
  Note?: string;
}

export interface RosterChangeCounts {
  Apply: number;
  NoChange: number;
  Skipped: number;
  Blocked: number;
  Applied: number;
  Failed: number;
  Added: number;
  Removed: number;
  Moved: number;
}

export interface RosterChangeItem {
  ShiftId: number;
  ShiftDayId: number | null;
  Date: string;
  Scope: number;
  Kind: number;
  UserId: string;
  Name: string;
  FromGroupId: number | null;
  ToGroupId: number | null;
  State: number;
  Reason: string;
  Warnings: string[];
}

export interface RosterChangeOutcomeData {
  Applied: boolean;
  RequiresReason: boolean;
  Blocked: boolean;
  Counts: RosterChangeCounts | null;
  Items: RosterChangeItem[] | null;
}

export interface RosterChangeResult {
  Status?: string;
  Id?: string;
  ErrorCode?: string;
  RequiresReason?: boolean;
  LaborRuleFindings?: LaborRuleFinding[] | null;
  Data?: RosterChangeOutcomeData | null;
}

export interface ShiftTemplateInfo {
  ShiftTemplateId: number;
  Kind: number;
  Name: string;
  ShiftId: number | null;
  ShiftName: string | null;
  GroupId: number | null;
  GroupName: string | null;
  EntryCount: number;
  GroupCount: number;
  CreatedOnUtc: string | null;
  UpdatedOnUtc: string | null;
  CanManage: boolean;
}

export interface ShiftTemplatesResult {
  Status?: string;
  Data?: ShiftTemplateInfo[] | null;
}

/** A string key and its {0}, {1} … arguments. */
export interface TextRef {
  key: string;
  args: (string | number)[];
}

function text(key: string, ...args: (string | number)[]): TextRef {
  return { key, args };
}

// ---------- Dates (department-local yyyy-MM-dd, no zone) ----------

/** A real calendar date in yyyy-MM-dd form (2026-02-30 is not). */
export function isDay(value: string | null | undefined): value is string {
  if (!value || !/^\d{4}-\d{2}-\d{2}$/.test(value)) {
    return false;
  }
  const [y, m, d] = value.split('-').map((x) => Number(x));
  const date = new Date(Date.UTC(y, m - 1, d));
  return date.getUTCFullYear() === y && date.getUTCMonth() === m - 1 && date.getUTCDate() === d;
}

export function addDays(day: string, count: number): string {
  const [y, m, d] = day.split('-').map((x) => Number(x));
  const date = new Date(Date.UTC(y, (m || 1) - 1, d || 1));
  date.setUTCDate(date.getUTCDate() + count);
  return date.toISOString().slice(0, 10);
}

/** Days from `from` to `to`, both counted; 0 when either is not a date or `to` is before `from`. */
export function dayCount(from: string, to: string): number {
  if (!isDay(from) || !isDay(to) || to < from) {
    return 0;
  }
  const ms = Date.UTC(+to.slice(0, 4), +to.slice(5, 7) - 1, +to.slice(8, 10)) - Date.UTC(+from.slice(0, 4), +from.slice(5, 7) - 1, +from.slice(8, 10));
  return Math.round(ms / 86400000) + 1;
}

/** Every date from `from` to `to` (both included), at most `limit`. */
export function dateRange(from: string, to: string, limit = DATE_LIMIT): string[] {
  const days: string[] = [];
  if (!isDay(from) || !isDay(to)) {
    return days;
  }
  let current = from;
  while (current <= to && days.length < limit) {
    days.push(current);
    current = addDays(current, 1);
  }
  return days;
}

/** The Dates a request sends: the range for the chosen days, exactly the start day for "from this day on". */
export function datesForScope(scope: number, from: string, to: string): string[] {
  if (scope === RosterScopes.FromThisDayOn) {
    return isDay(from) ? [from] : [];
  }
  return dateRange(from, to);
}

function dateRangeError(scope: number, from: string, to: string): TextRef | null {
  if (!isDay(from) || (scope === RosterScopes.DayOnly && !isDay(to))) {
    return text('Board.Rc.Err.DateInvalid');
  }
  if (scope === RosterScopes.DayOnly) {
    if (to < from) {
      return text('Board.Rc.Err.RangeBackwards');
    }
    if (dayCount(from, to) > DATE_LIMIT) {
      return text('Board.Rc.Err.TooManyDays', DATE_LIMIT);
    }
  }
  return null;
}

function cleanText(value: string | null | undefined): string | undefined {
  const trimmed = (value ?? '').trim();
  return trimmed ? trimmed : undefined;
}

// ---------- Scope by shift type ----------

/**
 * A permanent change edits the shift's standing roster, and only an assigned shift (AssignmentType 0) has one: Core refuses
 * "From this day on" on a sign-up shift (`not_assigned_shift`). An unknown shift or type allows the one-time scope only, as Omni's
 * `boardScopes()` does. Mirrors `allowsFromThisDayOn` in board/boardReducer.ts (kept separate: both files stay import-free).
 */
export function permanentAllowed(data: Pick<ShiftBoardData, 'Shifts' | 'ShiftOptions'> | null | undefined, shiftId: number | null | undefined): boolean {
  if (!data || !shiftId || !(shiftId > 0)) {
    return false;
  }
  const shift = data.Shifts.find((s) => s.ShiftId === shiftId);
  const type = shift ? shift.AssignmentType : data.ShiftOptions?.find((s) => s.ShiftId === shiftId)?.AssignmentType;
  return type === 0;
}

/** A form's scope and dates once a permanent change is not allowed: one-time, ending on the start day when the end is not a day. */
export function oneTimeOnly<T extends { scope: number; from: string; to: string }>(form: T, permanent: boolean): T {
  if (permanent || form.scope !== RosterScopes.FromThisDayOn) {
    return form;
  }
  return { ...form, scope: RosterScopes.DayOnly, to: isDay(form.to) && form.to >= form.from ? form.to : form.from };
}

// ---------- Copy a day / a week ----------

export type CopySpan = 'day' | 'week';

export interface CopyForm {
  span: CopySpan;
  sourceShiftId: number;
  sourceStart: string;
  /** 0 = the same shift. */
  targetShiftId: number;
  targetStart: string;
  mode: number;
  /** 0 = every group. */
  groupId: number;
  note: string;
}

export function copyDays(span: CopySpan): number {
  return span === 'week' ? 7 : 1;
}

/** Copy the board's day (or the week starting on it) onto the next day (or the next week). */
export function defaultCopyForm(span: CopySpan, anchor: string, shiftId: number, groupId = 0): CopyForm {
  return {
    span,
    sourceShiftId: shiftId,
    sourceStart: anchor,
    targetShiftId: 0,
    targetStart: isDay(anchor) ? addDays(anchor, copyDays(span)) : anchor,
    mode: ApplyModes.Merge,
    groupId,
    note: '',
  };
}

/** The last day a copy reads (source) or writes (target). */
export function copyEnd(start: string, span: CopySpan): string {
  return isDay(start) ? addDays(start, copyDays(span) - 1) : start;
}

export function copyRequest(form: CopyForm, reason?: string): RosterCopyInput {
  const target = form.targetShiftId > 0 && form.targetShiftId !== form.sourceShiftId ? form.targetShiftId : null;
  return {
    SourceShiftId: form.sourceShiftId,
    SourceStart: form.sourceStart,
    Days: copyDays(form.span),
    TargetShiftId: target,
    TargetStart: form.targetStart,
    Mode: form.mode,
    GroupId: form.groupId > 0 ? form.groupId : null,
    LaborRuleReason: cleanText(reason),
    Note: cleanText(form.note),
  };
}

export function validateCopy(form: CopyForm): TextRef | null {
  if (!(form.sourceShiftId > 0)) {
    return text('Board.Rc.Err.ShiftRequired');
  }
  if (!isDay(form.sourceStart) || !isDay(form.targetStart)) {
    return text('Board.Rc.Err.DateInvalid');
  }
  const sameShift = !(form.targetShiftId > 0) || form.targetShiftId === form.sourceShiftId;
  if (sameShift && form.sourceStart === form.targetStart) {
    return text('Board.Rc.Err.SameDay');
  }
  return null;
}

// ---------- Bulk one-time / permanent changes ----------

export interface BulkRow {
  id: number;
  kind: number;
  userId: string;
  /** 0 = any group (remove) / none. */
  fromGroupId: number;
  /** 0 = none. */
  toGroupId: number;
}

export interface BulkForm {
  shiftId: number;
  scope: number;
  from: string;
  /** Last day of a one-time change (ignored for "from this day on"). */
  to: string;
  rows: BulkRow[];
  note: string;
}

export function newBulkRow(id: number, groupId = 0): BulkRow {
  return { id, kind: ChangeKinds.Add, userId: '', fromGroupId: 0, toGroupId: groupId };
}

export function defaultBulkForm(anchor: string, shiftId: number, groupId = 0): BulkForm {
  return { shiftId, scope: RosterScopes.DayOnly, from: anchor, to: anchor, rows: [newBulkRow(1, groupId)], note: '' };
}

export function bulkDates(form: BulkForm): string[] {
  return datesForScope(form.scope, form.from, form.to);
}

export function bulkChanges(rows: BulkRow[]): RosterChangeInput[] {
  return rows.map((row) => ({
    Kind: row.kind,
    UserId: row.userId,
    FromGroupId: row.kind === ChangeKinds.Add || !(row.fromGroupId > 0) ? null : row.fromGroupId,
    ToGroupId: row.kind === ChangeKinds.Remove || !(row.toGroupId > 0) ? null : row.toGroupId,
  }));
}

export function bulkRequest(form: BulkForm, reason?: string): RosterBulkInput {
  return {
    ShiftId: form.shiftId,
    Scope: form.scope,
    Dates: bulkDates(form),
    Changes: bulkChanges(form.rows),
    LaborRuleReason: cleanText(reason),
    Note: cleanText(form.note),
  };
}

/** `shiftHasGroups`: the shift seats members in groups, so an add or a move needs one (the server skips it as invalid_group otherwise). */
export function validateBulk(form: BulkForm, shiftHasGroups: boolean): TextRef | null {
  if (!(form.shiftId > 0)) {
    return text('Board.Rc.Err.ShiftRequired');
  }
  const range = dateRangeError(form.scope, form.from, form.to);
  if (range) {
    return range;
  }
  if (form.rows.length === 0) {
    return text('Board.Rc.Err.NoChanges');
  }
  for (const row of form.rows) {
    if (!row.userId.trim()) {
      return text('Board.Rc.Err.MemberRequired');
    }
    if (shiftHasGroups && row.kind !== ChangeKinds.Remove && !(row.toGroupId > 0)) {
      return text('Board.Rc.Err.GroupRequired');
    }
    if (row.kind === ChangeKinds.Move) {
      if (shiftHasGroups && !(row.fromGroupId > 0)) {
        return text('Board.Rc.Err.GroupRequired');
      }
      if ((row.fromGroupId || 0) === (row.toGroupId || 0)) {
        return text('Board.Rc.Err.MoveSameGroup');
      }
    }
  }
  if (bulkDates(form).length * form.rows.length > OPERATION_LIMIT) {
    return text('Board.Rc.Err.TooMany', OPERATION_LIMIT);
  }
  return null;
}

// ---------- Apply a day roster template ----------

export interface TemplateForm {
  templateId: number;
  /** 0 = the template's own shift. */
  shiftId: number;
  scope: number;
  from: string;
  to: string;
  mode: number;
  note: string;
}

export function defaultTemplateForm(anchor: string, shiftId = 0): TemplateForm {
  return { templateId: 0, shiftId, scope: RosterScopes.DayOnly, from: anchor, to: anchor, mode: ApplyModes.Merge, note: '' };
}

/** Day roster templates only (a shift definition template creates a shift; it is not applied to days), by name. */
export function rosterTemplates(list: ShiftTemplateInfo[] | null | undefined): ShiftTemplateInfo[] {
  return (list ?? []).filter((x) => x && x.Kind === TemplateKinds.DayRoster).sort((a, b) => (a.Name ?? '').localeCompare(b.Name ?? ''));
}

export function templateDates(form: TemplateForm): string[] {
  return datesForScope(form.scope, form.from, form.to);
}

export function templateRequest(form: TemplateForm, reason?: string): ApplyTemplateInput {
  return {
    ShiftTemplateId: form.templateId,
    ShiftId: form.shiftId > 0 ? form.shiftId : null,
    Dates: templateDates(form),
    Scope: form.scope,
    Mode: form.mode,
    LaborRuleReason: cleanText(reason),
    Note: cleanText(form.note),
  };
}

export function validateTemplate(form: TemplateForm, template: ShiftTemplateInfo | null | undefined): TextRef | null {
  if (!(form.templateId > 0) || !template) {
    return text('Board.Rc.Err.TemplateRequired');
  }
  if (!(form.shiftId > 0) && !(template.ShiftId && template.ShiftId > 0)) {
    return text('Board.Rc.Err.ShiftRequired');
  }
  const range = dateRangeError(form.scope, form.from, form.to);
  if (range) {
    return range;
  }
  if (templateDates(form).length * Math.max(1, template.EntryCount) > OPERATION_LIMIT) {
    return text('Board.Rc.Err.TooMany', OPERATION_LIMIT);
  }
  return null;
}

// ---------- Outcome (preview and apply) ----------

export type RosterPhase = 'preview' | 'apply';

export interface SummaryRow {
  key: string;
  shiftId: number;
  shiftDayId: number | null;
  date: string;
  scope: number;
  kind: number;
  userId: string;
  name: string;
  fromGroupId: number | null;
  toGroupId: number | null;
  state: number;
  reason: string;
  reasonRequired: boolean;
  warnings: string[];
  /** Not changed: Blocked, Skipped or Failed. */
  conflict: boolean;
}

export interface OutcomeSummary {
  phase: RosterPhase;
  /** The refusal or gate code ('' when the call worked). */
  errorCode: string;
  /** The apply wrote the changes. */
  applied: boolean;
  /** A labor rule asks for a reason: show the reason field and send it with the apply. */
  needsReason: boolean;
  /** A labor rule blocks the change: it cannot be applied. */
  blocked: boolean;
  /** The preview can be applied (with a reason when needsReason). */
  canApply: boolean;
  /** The preview worked and nothing would change. */
  nothingToDo: boolean;
  counts: RosterChangeCounts;
  rows: SummaryRow[];
  conflicts: SummaryRow[];
  warningCount: number;
  findings: LaborRuleFinding[];
}

const EMPTY_COUNTS: RosterChangeCounts = { Apply: 0, NoChange: 0, Skipped: 0, Blocked: 0, Applied: 0, Failed: 0, Added: 0, Removed: 0, Moved: 0 };

function statusOk(status: string | undefined): boolean {
  const value = (status ?? '').toLowerCase();
  return value === '' || value === 'success' || value === 'created' || value === 'updated' || value === 'deleted';
}

export function isConflictState(state: number): boolean {
  return state === ItemStates.Skipped || state === ItemStates.Blocked || state === ItemStates.Failed;
}

/** Conflicts first, then by date and name. */
function rowOrder(a: SummaryRow, b: SummaryRow): number {
  if (a.conflict !== b.conflict) {
    return a.conflict ? -1 : 1;
  }
  return a.date.localeCompare(b.date) || a.name.localeCompare(b.name) || a.kind - b.kind;
}

/** What a preview or apply reply means for the dialog. A missing reply (network) is summarized as `network`. */
export function summarizeOutcome(result: RosterChangeResult | null | undefined, phase: RosterPhase): OutcomeSummary {
  const data = result?.Data ?? null;
  const errorCode = !result ? 'network' : result.ErrorCode || (statusOk(result.Status) ? '' : 'invalid_request');
  const counts: RosterChangeCounts = { ...EMPTY_COUNTS, ...(data?.Counts ?? {}) };
  const rows = (data?.Items ?? [])
    .filter((item) => item && typeof item === 'object')
    .map((item, index): SummaryRow => ({
      key: `${item.ShiftDayId ?? item.Date}:${item.UserId}:${item.Kind}:${index}`,
      shiftId: item.ShiftId,
      shiftDayId: item.ShiftDayId ?? null,
      date: item.Date ?? '',
      scope: item.Scope ?? RosterScopes.DayOnly,
      kind: item.Kind,
      userId: item.UserId ?? '',
      name: item.Name || item.UserId || '',
      fromGroupId: item.FromGroupId ?? null,
      toGroupId: item.ToGroupId ?? null,
      state: item.State,
      reason: item.Reason ?? '',
      reasonRequired: item.State === ItemStates.Blocked && item.Reason === 'requires_reason',
      warnings: (item.Warnings ?? []).filter(Boolean),
      conflict: isConflictState(item.State),
    }))
    .sort(rowOrder);
  const blocked = errorCode === 'labor_rule_blocked' || !!data?.Blocked;
  const needsReason = !blocked && (errorCode === 'requires_reason' || !!data?.RequiresReason || !!result?.RequiresReason);
  const gateOnly = errorCode === '' || errorCode === 'requires_reason';
  const applied = phase === 'apply' && errorCode === '' && !!data?.Applied;
  const reasonRequiredCount = rows.filter((row) => row.reasonRequired).length;
  counts.Apply += reasonRequiredCount;
  counts.Blocked = Math.max(0, counts.Blocked - reasonRequiredCount);
  const hasChanges = counts.Apply > 0;
  return {
    phase,
    errorCode,
    applied,
    needsReason,
    blocked,
    canApply: !applied && gateOnly && !blocked && hasChanges,
    nothingToDo: errorCode === '' && !applied && !blocked && !hasChanges,
    counts,
    rows,
    conflicts: rows.filter((row) => row.conflict),
    warningCount: rows.filter((row) => row.warnings.length > 0).length,
    findings: (result?.LaborRuleFindings ?? []).filter((f) => f && typeof f === 'object'),
  };
}

/** The apply button: a preview that can be applied, with a reason when a labor rule asks for one. */
export function applyEnabled(summary: OutcomeSummary | null, reason: string): boolean {
  return !!summary && summary.canApply && (!summary.needsReason || reason.trim().length > 0);
}

/** An error banner for a refusal; none for the labor gate (the preview shows the reason field or the blocked note instead). */
export function outcomeError(summary: OutcomeSummary | null): string {
  if (!summary || !summary.errorCode) {
    return '';
  }
  if (summary.errorCode === 'requires_reason' || (summary.errorCode === 'labor_rule_blocked' && summary.rows.length > 0)) {
    return '';
  }
  return summary.errorCode;
}

/** The counts line of a preview. */
export function previewCounts(summary: OutcomeSummary): TextRef {
  const c = summary.counts;
  return text('Board.Rc.Counts', c.Apply, c.NoChange, c.Skipped, c.Blocked);
}

/** The live-region sentence after an apply. */
export function appliedAnnouncement(summary: OutcomeSummary): TextRef {
  const c = summary.counts;
  return c.Failed > 0
    ? text('Board.Rc.AnnounceAppliedFailed', c.Added, c.Removed, c.Moved, c.Failed)
    : text('Board.Rc.AnnounceApplied', c.Added, c.Removed, c.Moved);
}

export function stateKey(state: number, reasonRequired = false): string {
  if (reasonRequired) {
    return 'Board.Error.requires_reason';
  }
  switch (state) {
    case ItemStates.Apply:
      return 'Board.Rc.State.Apply';
    case ItemStates.NoChange:
      return 'Board.Rc.State.NoChange';
    case ItemStates.Skipped:
      return 'Board.Rc.State.Skipped';
    case ItemStates.Blocked:
      return 'Board.Rc.State.Blocked';
    case ItemStates.Applied:
      return 'Board.Rc.State.Applied';
    default:
      return 'Board.Rc.State.Failed';
  }
}

/** A reason or warning code (RosterChangeReasons) as a key. */
export function reasonKey(code: string): string {
  return `Board.Rc.Reason.${code}`;
}

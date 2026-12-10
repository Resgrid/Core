// Roster change dialogs (copy day / week, bulk, apply template): pure request builders, dates and outcome summary.
// Run: node --test --experimental-strip-types tests/board/*.test.ts
import { test } from 'node:test';
import assert from 'node:assert/strict';
import {
  ApplyModes,
  ChangeKinds,
  DATE_LIMIT,
  ItemStates,
  OPERATION_LIMIT,
  RosterScopes,
  TemplateKinds,
  addDays,
  appliedAnnouncement,
  applyEnabled,
  bulkRequest,
  copyEnd,
  copyRequest,
  dateRange,
  datesForScope,
  dayCount,
  defaultBulkForm,
  defaultCopyForm,
  defaultTemplateForm,
  isDay,
  newBulkRow,
  outcomeError,
  previewCounts,
  rosterTemplates,
  stateKey,
  summarizeOutcome,
  templateRequest,
  validateBulk,
  validateCopy,
  validateTemplate,
  type BulkForm,
  type RosterChangeItem,
  type RosterChangeResult,
  type ShiftTemplateInfo,
} from '../../src/components/shifts/roster-changes/rosterChanges.ts';

function item(extra: Partial<RosterChangeItem>): RosterChangeItem {
  return {
    ShiftId: 1,
    ShiftDayId: 501,
    Date: '2026-12-07',
    Scope: 0,
    Kind: ChangeKinds.Add,
    UserId: 'u1',
    Name: 'Alice',
    FromGroupId: null,
    ToGroupId: 10,
    State: ItemStates.Apply,
    Reason: '',
    Warnings: [],
    ...extra,
  };
}

function counts(extra: Partial<Record<string, number>> = {}) {
  return { Apply: 0, NoChange: 0, Skipped: 0, Blocked: 0, Applied: 0, Failed: 0, Added: 0, Removed: 0, Moved: 0, ...extra };
}

function template(extra: Partial<ShiftTemplateInfo> = {}): ShiftTemplateInfo {
  return {
    ShiftTemplateId: 7,
    Kind: TemplateKinds.DayRoster,
    Name: 'Weekend crew',
    ShiftId: 1,
    ShiftName: 'A Shift',
    GroupId: null,
    GroupName: null,
    EntryCount: 4,
    GroupCount: 2,
    CreatedOnUtc: null,
    UpdatedOnUtc: null,
    CanManage: true,
    ...extra,
  };
}

// ---------- Dates ----------

test('dates: yyyy-MM-dd only, real calendar days, ranges across month and year ends', () => {
  assert.equal(isDay('2026-02-28'), true);
  assert.equal(isDay('2026-02-29'), false);
  assert.equal(isDay('2028-02-29'), true);
  assert.equal(isDay('2026-13-01'), false);
  assert.equal(isDay('2026-1-5'), false);
  assert.equal(isDay(''), false);

  assert.equal(addDays('2026-01-31', 1), '2026-02-01');
  assert.equal(addDays('2026-12-31', 1), '2027-01-01');
  assert.equal(addDays('2026-03-01', -1), '2026-02-28');

  assert.deepEqual(dateRange('2026-01-30', '2026-02-02'), ['2026-01-30', '2026-01-31', '2026-02-01', '2026-02-02']);
  assert.deepEqual(dateRange('2028-02-28', '2028-03-01'), ['2028-02-28', '2028-02-29', '2028-03-01']);
  assert.deepEqual(dateRange('2026-12-30', '2027-01-02'), ['2026-12-30', '2026-12-31', '2027-01-01', '2027-01-02']);
  assert.deepEqual(dateRange('2026-02-02', '2026-02-01'), []);
  assert.equal(dateRange('2026-01-01', '2026-12-31').length, DATE_LIMIT);

  assert.equal(dayCount('2026-01-30', '2026-02-02'), 4);
  assert.equal(dayCount('2026-03-28', '2026-03-30'), 3, 'whole days across a DST change (UTC arithmetic)');
  assert.equal(dayCount('2026-02-02', '2026-02-01'), 0);
  assert.equal(dayCount('x', '2026-02-01'), 0);
});

test('dates: a one-time change sends the range, a permanent change exactly the start day', () => {
  assert.deepEqual(datesForScope(RosterScopes.DayOnly, '2026-04-29', '2026-05-02'), ['2026-04-29', '2026-04-30', '2026-05-01', '2026-05-02']);
  assert.deepEqual(datesForScope(RosterScopes.FromThisDayOn, '2026-04-29', '2026-05-02'), ['2026-04-29']);
  assert.deepEqual(datesForScope(RosterScopes.FromThisDayOn, 'bad', '2026-05-02'), []);
});

// ---------- Copy ----------

test('copy day: next day by default, same shift sent as null, groups and note optional', () => {
  const form = defaultCopyForm('day', '2026-12-31', 5);
  assert.equal(form.targetStart, '2027-01-01');
  assert.equal(form.mode, ApplyModes.Merge);
  const body = copyRequest(form);
  assert.deepEqual(body, {
    SourceShiftId: 5,
    SourceStart: '2026-12-31',
    Days: 1,
    TargetShiftId: null,
    TargetStart: '2027-01-01',
    Mode: ApplyModes.Merge,
    GroupId: null,
    LaborRuleReason: undefined,
    Note: undefined,
  });
  assert.equal(validateCopy(form), null);
});

test('copy week: seven days onto the next week, through the week end; target shift, group, mode, reason', () => {
  const form = { ...defaultCopyForm('week', '2026-12-28', 5, 10), targetShiftId: 6, mode: ApplyModes.Replace, note: '  holiday swap ' };
  assert.equal(form.targetStart, '2027-01-04');
  assert.equal(copyEnd(form.sourceStart, 'week'), '2027-01-03');
  assert.equal(copyEnd(form.targetStart, 'week'), '2027-01-10');
  assert.equal(copyEnd('2026-12-28', 'day'), '2026-12-28');
  const body = copyRequest(form, ' over 60 hours approved ');
  assert.equal(body.Days, 7);
  assert.equal(body.TargetShiftId, 6);
  assert.equal(body.GroupId, 10);
  assert.equal(body.Mode, ApplyModes.Replace);
  assert.equal(body.Note, 'holiday swap');
  assert.equal(body.LaborRuleReason, 'over 60 hours approved');
  // Target = source shift is the same shift.
  assert.equal(copyRequest({ ...form, targetShiftId: 5 }).TargetShiftId, null);
});

test('copy: validation (shift, dates, not onto itself)', () => {
  const form = defaultCopyForm('day', '2026-12-07', 5);
  assert.equal(validateCopy({ ...form, sourceShiftId: 0 })?.key, 'Board.Rc.Err.ShiftRequired');
  assert.equal(validateCopy({ ...form, targetStart: '2026-02-30' })?.key, 'Board.Rc.Err.DateInvalid');
  assert.equal(validateCopy({ ...form, targetStart: '2026-12-07' })?.key, 'Board.Rc.Err.SameDay');
  assert.equal(validateCopy({ ...form, targetStart: '2026-12-07', targetShiftId: 5 })?.key, 'Board.Rc.Err.SameDay');
  assert.equal(validateCopy({ ...form, targetStart: '2026-12-07', targetShiftId: 6 }), null, 'same day onto another shift is fine');
});

// ---------- Bulk ----------

function bulk(extra: Partial<BulkForm> = {}): BulkForm {
  return { ...defaultBulkForm('2026-01-30', 1, 10), ...extra };
}

test('bulk: one-time over a range vs permanent from a single date', () => {
  const rows = [
    { ...newBulkRow(1, 10), userId: 'u1' },
    { id: 2, kind: ChangeKinds.Remove, userId: 'u2', fromGroupId: 0, toGroupId: 10 },
    { id: 3, kind: ChangeKinds.Move, userId: 'u3', fromGroupId: 10, toGroupId: 20 },
  ];
  const once = bulkRequest(bulk({ to: '2026-02-02', rows }));
  assert.equal(once.ShiftId, 1);
  assert.equal(once.Scope, RosterScopes.DayOnly);
  assert.deepEqual(once.Dates, ['2026-01-30', '2026-01-31', '2026-02-01', '2026-02-02']);
  assert.deepEqual(once.Changes, [
    { Kind: ChangeKinds.Add, UserId: 'u1', FromGroupId: null, ToGroupId: 10 },
    { Kind: ChangeKinds.Remove, UserId: 'u2', FromGroupId: null, ToGroupId: null },
    { Kind: ChangeKinds.Move, UserId: 'u3', FromGroupId: 10, ToGroupId: 20 },
  ]);

  const permanent = bulkRequest(bulk({ scope: RosterScopes.FromThisDayOn, to: '2026-03-31', rows }), 'covering leave');
  assert.equal(permanent.Scope, RosterScopes.FromThisDayOn);
  assert.deepEqual(permanent.Dates, ['2026-01-30'], 'exactly one date, the end day is ignored');
  assert.equal(permanent.LaborRuleReason, 'covering leave');
  assert.equal(validateBulk(bulk({ scope: RosterScopes.FromThisDayOn, to: 'not a day', rows }), true), null);
});

test('bulk: validation', () => {
  const row = { ...newBulkRow(1, 10), userId: 'u1' };
  assert.equal(validateBulk(bulk({ rows: [row] }), true), null);
  assert.equal(validateBulk(bulk({ shiftId: 0, rows: [row] }), true)?.key, 'Board.Rc.Err.ShiftRequired');
  assert.equal(validateBulk(bulk({ from: '2026-02-30', rows: [row] }), true)?.key, 'Board.Rc.Err.DateInvalid');
  assert.equal(validateBulk(bulk({ to: '2026-01-29', rows: [row] }), true)?.key, 'Board.Rc.Err.RangeBackwards');
  const tooLong = validateBulk(bulk({ to: '2026-04-30', rows: [row] }), true);
  assert.deepEqual(tooLong, { key: 'Board.Rc.Err.TooManyDays', args: [DATE_LIMIT] });
  assert.equal(validateBulk(bulk({ rows: [] }), true)?.key, 'Board.Rc.Err.NoChanges');
  assert.equal(validateBulk(bulk({ rows: [{ ...row, userId: ' ' }] }), true)?.key, 'Board.Rc.Err.MemberRequired');
  assert.equal(validateBulk(bulk({ rows: [{ ...row, toGroupId: 0 }] }), true)?.key, 'Board.Rc.Err.GroupRequired');
  assert.equal(validateBulk(bulk({ rows: [{ ...row, toGroupId: 0 }] }), false), null, 'a shift without groups adds with no group');
  assert.equal(validateBulk(bulk({ rows: [{ ...row, kind: ChangeKinds.Move, fromGroupId: 0, toGroupId: 10 }] }), true)?.key, 'Board.Rc.Err.GroupRequired');
  assert.equal(validateBulk(bulk({ rows: [{ ...row, kind: ChangeKinds.Move, fromGroupId: 10, toGroupId: 10 }] }), true)?.key, 'Board.Rc.Err.MoveSameGroup');
  assert.equal(validateBulk(bulk({ rows: [{ ...row, kind: ChangeKinds.Remove, toGroupId: 0 }] }), true), null, 'a remove needs no group');
  // 62 days x 9 changes = 558 operations > 500.
  const many = Array.from({ length: 9 }, (_, i) => ({ ...row, id: i + 1, userId: `u${i}` }));
  assert.deepEqual(validateBulk(bulk({ from: '2026-01-01', to: '2026-03-03', rows: many }), true), { key: 'Board.Rc.Err.TooMany', args: [OPERATION_LIMIT] });
});

// ---------- Template ----------

test('template: day roster templates only, by name; request uses the template shift unless one is picked', () => {
  const list = rosterTemplates([
    template({ ShiftTemplateId: 1, Name: 'Zulu' }),
    template({ ShiftTemplateId: 2, Name: 'Alpha' }),
    template({ ShiftTemplateId: 3, Name: 'Definition', Kind: TemplateKinds.ShiftDefinition }),
  ]);
  assert.deepEqual(list.map((x) => x.ShiftTemplateId), [2, 1]);
  assert.deepEqual(rosterTemplates(null), []);

  const form = { ...defaultTemplateForm('2026-12-07'), templateId: 7, to: '2026-12-09', mode: ApplyModes.Replace };
  assert.deepEqual(templateRequest(form), {
    ShiftTemplateId: 7,
    ShiftId: null,
    Dates: ['2026-12-07', '2026-12-08', '2026-12-09'],
    Scope: RosterScopes.DayOnly,
    Mode: ApplyModes.Replace,
    LaborRuleReason: undefined,
    Note: undefined,
  });
  const permanent = templateRequest({ ...form, shiftId: 3, scope: RosterScopes.FromThisDayOn }, 'approved');
  assert.equal(permanent.ShiftId, 3);
  assert.deepEqual(permanent.Dates, ['2026-12-07']);
  assert.equal(permanent.LaborRuleReason, 'approved');
});

test('template: validation', () => {
  const form = { ...defaultTemplateForm('2026-12-07'), templateId: 7 };
  assert.equal(validateTemplate(form, template()), null);
  assert.equal(validateTemplate({ ...form, templateId: 0 }, null)?.key, 'Board.Rc.Err.TemplateRequired');
  assert.equal(validateTemplate(form, template({ ShiftId: null }))?.key, 'Board.Rc.Err.ShiftRequired');
  assert.equal(validateTemplate({ ...form, shiftId: 2 }, template({ ShiftId: null })), null);
  assert.equal(validateTemplate({ ...form, to: '2026-12-06' }, template())?.key, 'Board.Rc.Err.RangeBackwards');
  assert.equal(validateTemplate({ ...form, to: '2027-01-31' }, template({ EntryCount: 10 }))?.key, 'Board.Rc.Err.TooMany');
});

// ---------- Outcome ----------

test('outcome: a preview counts, puts conflicts first and can be applied', () => {
  const result: RosterChangeResult = {
    Status: 'Success',
    ErrorCode: '',
    Data: {
      Applied: false,
      RequiresReason: false,
      Blocked: false,
      Counts: counts({ Apply: 2, NoChange: 1, Skipped: 1 }),
      Items: [
        item({ Date: '2026-12-08', Name: 'Bob', UserId: 'u2' }),
        item({ Date: '2026-12-07', Name: 'Alice', Warnings: ['qualification_missing'] }),
        item({ Date: '2026-12-09', Name: 'Cara', UserId: 'u3', State: ItemStates.Skipped, Reason: 'on_leave' }),
        item({ Date: '2026-12-07', Name: 'Dan', UserId: 'u4', State: ItemStates.NoChange, Reason: 'already_on' }),
      ],
    },
  };
  const summary = summarizeOutcome(result, 'preview');
  assert.equal(summary.errorCode, '');
  assert.equal(summary.canApply, true);
  assert.equal(summary.needsReason, false);
  assert.equal(summary.blocked, false);
  assert.equal(summary.nothingToDo, false);
  assert.deepEqual(summary.rows.map((r) => r.name), ['Cara', 'Alice', 'Dan', 'Bob']);
  assert.deepEqual(summary.conflicts.map((r) => r.name), ['Cara']);
  assert.equal(summary.warningCount, 1);
  assert.deepEqual(previewCounts(summary), { key: 'Board.Rc.Counts', args: [2, 1, 1, 0] });
  assert.equal(applyEnabled(summary, ''), true);
  assert.equal(outcomeError(summary), '');
  assert.equal(stateKey(ItemStates.Skipped), 'Board.Rc.State.Skipped');
});

test('outcome: requires_reason asks for a reason before apply is enabled', () => {
  const preview = summarizeOutcome(
    {
      Status: 'Success',
      ErrorCode: '',
      RequiresReason: true,
      LaborRuleFindings: [{ UserId: 'u1', LaborRuleSetId: 1, RuleSetVersion: 1, LaborRuleId: 9, Kind: 1, KindName: 'MaxHours', Severity: 2, SeverityName: 'Requires reason', Measured: 60, Limit: 48, Message: 'Over 48 hours' }],
      Data: { Applied: false, RequiresReason: true, Blocked: false, Counts: counts({ Apply: 1 }), Items: [item({})] },
    },
    'preview',
  );
  assert.equal(preview.needsReason, true);
  assert.equal(preview.canApply, true);
  assert.equal(preview.findings.length, 1);
  assert.equal(applyEnabled(preview, ''), false);
  assert.equal(applyEnabled(preview, '   '), false);
  assert.equal(applyEnabled(preview, 'Approved by the chief'), true);

  // The apply without a reason is refused with requires_reason and the items: the dialog stays on the preview with the reason field.
  const refused = summarizeOutcome(
    {
      Status: 'Failure',
      ErrorCode: 'requires_reason',
      RequiresReason: true,
      Data: {
        Applied: false, RequiresReason: true, Blocked: false,
        Counts: counts({ Blocked: 1, Applied: 1 }),
        Items: [item({ State: ItemStates.Blocked, Reason: 'requires_reason' }), item({ UserId: 'u2', State: ItemStates.Applied })],
      },
    },
    'apply',
  );
  assert.equal(refused.applied, false);
  assert.equal(refused.needsReason, true);
  assert.equal(refused.canApply, true);
  assert.equal(refused.counts.Applied, 1);
  assert.deepEqual(previewCounts(refused), { key: 'Board.Rc.Counts', args: [1, 0, 0, 0] });
  const waiting = refused.rows.find((row) => row.reasonRequired)!;
  assert.equal(stateKey(waiting.state, waiting.reasonRequired), 'Board.Error.requires_reason');
  assert.equal(applyEnabled(refused, ''), false);
  assert.equal(applyEnabled(refused, 'Approved by the chief'), true);
  assert.equal(outcomeError(refused), '', 'the gate shows the reason field, not an error banner');
});

test('outcome: blocked disables apply, with or without a reason', () => {
  const blocked = summarizeOutcome(
    { Status: 'Success', ErrorCode: '', Data: { Applied: false, RequiresReason: true, Blocked: true, Counts: counts({ Apply: 1, Blocked: 1 }), Items: [item({ State: ItemStates.Blocked, Reason: 'labor_rule_blocked' }), item({ UserId: 'u2', Name: 'Bob' })] } },
    'preview',
  );
  assert.equal(blocked.blocked, true);
  assert.equal(blocked.needsReason, false, 'a block wins over a reason');
  assert.equal(blocked.canApply, false);
  assert.equal(blocked.nothingToDo, false);
  assert.equal(applyEnabled(blocked, 'any reason'), false);
  assert.equal(blocked.conflicts.length, 1);

  const applyBlocked = summarizeOutcome({ Status: 'Failure', ErrorCode: 'labor_rule_blocked', Data: { Applied: false, RequiresReason: false, Blocked: true, Counts: counts(), Items: [item({ State: ItemStates.Blocked })] } }, 'apply');
  assert.equal(applyBlocked.blocked, true);
  assert.equal(applyBlocked.canApply, false);
  assert.equal(outcomeError(applyBlocked), '', 'the preview shows the blocked note and findings');
  assert.equal(outcomeError(summarizeOutcome({ Status: 'Failure', ErrorCode: 'labor_rule_blocked' }, 'apply')), 'labor_rule_blocked');
});

test('outcome: applied, refusals, failures and nothing to do', () => {
  const applied = summarizeOutcome({ Status: 'Success', Data: { Applied: true, RequiresReason: false, Blocked: false, Counts: counts({ Applied: 3, Added: 2, Removed: 1 }), Items: [] } }, 'apply');
  assert.equal(applied.applied, true);
  assert.equal(applied.canApply, false);
  assert.deepEqual(appliedAnnouncement(applied), { key: 'Board.Rc.AnnounceApplied', args: [2, 1, 0] });
  const partly = summarizeOutcome({ Status: 'Success', Data: { Applied: true, RequiresReason: false, Blocked: false, Counts: counts({ Added: 2, Failed: 1 }), Items: [] } }, 'apply');
  assert.deepEqual(appliedAnnouncement(partly), { key: 'Board.Rc.AnnounceAppliedFailed', args: [2, 0, 0, 1] });

  const notAllowed = summarizeOutcome({ Status: 'Failure', ErrorCode: 'not_allowed', Data: null }, 'preview');
  assert.equal(notAllowed.errorCode, 'not_allowed');
  assert.equal(notAllowed.canApply, false);
  assert.equal(outcomeError(notAllowed), 'not_allowed');
  assert.equal(summarizeOutcome({ Status: 'Failure' }, 'preview').errorCode, 'invalid_request');
  assert.equal(summarizeOutcome(null, 'apply').errorCode, 'network');

  const none = summarizeOutcome({ Status: 'Success', Data: { Applied: false, RequiresReason: false, Blocked: false, Counts: counts({ NoChange: 2 }), Items: [item({ State: ItemStates.NoChange }), item({ UserId: 'u2', State: ItemStates.NoChange })] } }, 'preview');
  assert.equal(none.nothingToDo, true);
  assert.equal(none.canApply, false);
  assert.equal(applyEnabled(none, ''), false);
  assert.equal(applyEnabled(null, 'x'), false);
});

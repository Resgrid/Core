import { apiFetchJson } from '../../../runtime/api';
import { postJson } from '../board/api';
import type { ApplyTemplateInput, RosterBulkInput, RosterChangeResult, RosterCopyInput, ShiftTemplatesResult } from './rosterChanges';

/*
 * v4 ShiftRosterChanges (agent B) through the web BFF. Every write has a preview (nothing saved, labor rules checked) and an apply
 * with the same body; refusals come back as HTTP 200 with Status "Failure" and an ErrorCode.
 */

const BASE = 'api/v4/ShiftRosterChanges';

export function previewBulk(input: RosterBulkInput): Promise<RosterChangeResult> {
  return postJson<RosterChangeResult>(`${BASE}/PreviewBulk`, input);
}

export function applyBulk(input: RosterBulkInput): Promise<RosterChangeResult> {
  return postJson<RosterChangeResult>(`${BASE}/ApplyBulk`, input);
}

export function previewCopy(input: RosterCopyInput): Promise<RosterChangeResult> {
  return postJson<RosterChangeResult>(`${BASE}/PreviewCopy`, input);
}

export function applyCopy(input: RosterCopyInput): Promise<RosterChangeResult> {
  return postJson<RosterChangeResult>(`${BASE}/ApplyCopy`, input);
}

/** Templates the department has; `kind` 1 = day roster, 2 = shift definition. */
export function getTemplates(kind?: number, shiftId?: number): Promise<ShiftTemplatesResult> {
  return apiFetchJson<ShiftTemplatesResult>(`${BASE}/GetTemplates`, undefined, { kind: kind || undefined, shiftId: shiftId || undefined });
}

export function previewApplyTemplate(input: ApplyTemplateInput): Promise<RosterChangeResult> {
  return postJson<RosterChangeResult>(`${BASE}/PreviewApplyTemplate`, input);
}

export function applyTemplate(input: ApplyTemplateInput): Promise<RosterChangeResult> {
  return postJson<RosterChangeResult>(`${BASE}/ApplyTemplate`, input);
}

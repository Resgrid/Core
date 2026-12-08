// Server calls of the Shifts workspace pages. The day feed is MVC JSON (/User/ShiftSchedule/Days); everything else is v4 through the web BFF
// (api/v4/... on /api/web-bff, allowlisted by W1). Writes carry the antiforgery header (apiFetchJson adds it for non-GET calls).

import { ApiError, apiFetchJson, siteFetchJson } from '../../../runtime/api';
import type {
  DaysResponse,
  HistoryResponse,
  LaborCheck,
  OperationResult,
  RemovedResponse,
  V4Offer,
  V4PendingApprovals,
  V4TimeOffAction,
  V4TimeOffRow,
  V4Trade,
} from './model';
import type { LocalDate } from './time';

interface V4Envelope<T> {
  Data?: T;
  Status?: string;
}

/** Waitlist routes (agent B, SM2: v4 ShiftRosterChanges, Shift_View). Called only when the page config says the waitlist is on. */
export const WAITLIST_JOIN_ROUTE = 'api/v4/ShiftRosterChanges/JoinWaitlist';
export const WAITLIST_LEAVE_ROUTE = 'api/v4/ShiftRosterChanges/LeaveWaitlist';

function post<T>(route: string, body: unknown): Promise<T> {
  return apiFetchJson<T>(route, {
    method: 'POST',
    headers: { 'Content-Type': 'application/json' },
    body: JSON.stringify(body),
  });
}

/** The day feed for an inclusive department-local range (the server caps it at 62 days). */
export function loadScheduleDays(daysUrl: string, start: LocalDate, end: LocalDate, shiftId?: number, signal?: AbortSignal): Promise<DaysResponse> {
  const query = new URLSearchParams({ start, end });
  if (shiftId && shiftId > 0) {
    query.set('shiftId', String(shiftId));
  }
  const separator = daysUrl.includes('?') ? '&' : '?';
  return siteFetchJson<DaysResponse>(`${daysUrl || '/User/ShiftSchedule/Days'}${separator}${query.toString()}`, { signal });
}

/** One page of the member's past days (My schedule history): 30 department-local days ending on `end` (default today). */
export function loadMyHistory(historyUrl: string, end?: LocalDate | null, signal?: AbortSignal): Promise<HistoryResponse> {
  const base = historyUrl || '/User/ShiftSchedule/MyHistory';
  const query = end ? `${base.includes('?') ? '&' : '?'}${new URLSearchParams({ end }).toString()}` : '';
  return siteFetchJson<HistoryResponse>(`${base}${query}`, { signal });
}

/** The days the member was taken off or turned down for (a week back to 90 days ahead). */
export function loadMyRemoved(removedUrl: string, signal?: AbortSignal): Promise<RemovedResponse> {
  return siteFetchJson<RemovedResponse>(removedUrl || '/User/ShiftSchedule/MyRemoved', { signal });
}

export function signupForDay(shiftDayId: number, groupId: number, laborRuleReason?: string): Promise<OperationResult> {
  return post<OperationResult>('api/v4/Shifts/SignupForShiftDay', { ShiftDayId: shiftDayId, GroupId: groupId, LaborRuleReason: laborRuleReason || null });
}

export function withdrawFromDay(shiftSignupId: number): Promise<OperationResult> {
  return post<OperationResult>('api/v4/Shifts/WithdrawFromShiftDay', { ShiftSignupId: shiftSignupId });
}

/** Joins the waitlist of a full group (a waitlist row is not on the roster, so no labor rule check). `seat_available` = sign up instead. */
export function joinWaitlist(shiftDayId: number, groupId: number): Promise<OperationResult & { Data?: { Position?: number } }> {
  return post(WAITLIST_JOIN_ROUTE, { ShiftDayId: shiftDayId, GroupId: groupId > 0 ? groupId : null });
}

export function leaveWaitlist(shiftDayId: number, groupId: number | null): Promise<OperationResult> {
  return post<OperationResult>(WAITLIST_LEAVE_ROUTE, { ShiftDayId: shiftDayId, GroupId: groupId && groupId > 0 ? groupId : null });
}

/**
 * Labor rule findings for a member on a shift day before the action (SM4). Null when labor rules are off for the department (the route answers
 * 404), so the caller goes straight on; any other failure is thrown.
 */
export async function checkLaborRules(shiftDayId: number, userId?: string): Promise<LaborCheck | null> {
  try {
    const response = await apiFetchJson<V4Envelope<LaborCheck>>('api/v4/LaborRules/CheckShiftDay', undefined, { shiftDayId, userId: userId || undefined });
    const data = response.Data;
    return data ? { IsBlocked: !!data.IsBlocked, NeedsReason: !!data.NeedsReason, CanOverride: !!data.CanOverride, Findings: data.Findings ?? [] } : null;
  } catch (error) {
    if (error instanceof ApiError && error.status === 404) {
      return null;
    }
    throw error;
  }
}

export async function loadMyTrades(): Promise<V4Trade[]> {
  const response = await apiFetchJson<V4Envelope<V4Trade[]>>('api/v4/Shifts/GetShiftTrades');
  return response.Data ?? [];
}

export async function loadPendingApprovals(): Promise<V4PendingApprovals> {
  const response = await apiFetchJson<V4Envelope<V4PendingApprovals>>('api/v4/Shifts/GetPendingApprovals');
  return { IsSupervisor: !!response.Data?.IsSupervisor, Signups: response.Data?.Signups ?? [], Trades: response.Data?.Trades ?? [] };
}

export function reviewSignup(shiftSignupId: number, approve: boolean, note?: string, laborRuleReason?: string): Promise<OperationResult> {
  return post<OperationResult>('api/v4/Shifts/ReviewShiftSignup', {
    ShiftSignupId: shiftSignupId,
    Approve: approve,
    Note: note || null,
    LaborRuleReason: laborRuleReason || null,
  });
}

export function reviewTrade(shiftSignupTradeId: number, approve: boolean, note?: string, laborRuleReason?: string): Promise<OperationResult> {
  return post<OperationResult>('api/v4/Shifts/ReviewShiftTrade', {
    ShiftSignupTradeId: shiftSignupTradeId,
    Approve: approve,
    Note: note || null,
    LaborRuleReason: laborRuleReason || null,
  });
}

/** The member's own time off in a department-local range; empty when the module is off (404). */
export async function loadMyTimeOff(from: LocalDate, to: LocalDate): Promise<V4TimeOffRow[]> {
  try {
    const response = await apiFetchJson<V4Envelope<V4TimeOffRow[]>>('api/v4/TimeOff/GetMyTimeOff', undefined, { from, to });
    return response.Data ?? [];
  } catch (error) {
    if (error instanceof ApiError && error.status === 404) {
      return [];
    }
    throw error;
  }
}

export async function loadTimeOffQueue(): Promise<V4TimeOffRow[]> {
  try {
    const response = await apiFetchJson<V4Envelope<V4TimeOffRow[]>>('api/v4/TimeOff/GetTimeOffApprovalQueue');
    return response.Data ?? [];
  } catch (error) {
    if (error instanceof ApiError && error.status === 404) {
      return [];
    }
    throw error;
  }
}

export async function decideTimeOff(timeOffRequestId: number, approve: boolean, note?: string): Promise<V4TimeOffAction> {
  const response = await post<V4Envelope<V4TimeOffAction>>('api/v4/TimeOff/DecideTimeOff', { TimeOffRequestId: timeOffRequestId, Approve: approve, Note: note || null });
  return response.Data ?? { Success: false, Refusal: -1 };
}

/** Open callback offers sent to the member; empty when vacancies are off (404). */
export async function loadMyOffers(): Promise<V4Offer[]> {
  try {
    const response = await apiFetchJson<V4Envelope<V4Offer[]>>('api/v4/Vacancies/GetMyOffers');
    return response.Data ?? [];
  } catch (error) {
    if (error instanceof ApiError && error.status === 404) {
      return [];
    }
    throw error;
  }
}

/** A short, safe description of a failed call for the error line (never the response body). */
export function failureCode(error: unknown): string {
  if (error instanceof ApiError) {
    return String(error.status);
  }
  if (error instanceof DOMException && error.name === 'AbortError') {
    return 'aborted';
  }
  return 'network';
}

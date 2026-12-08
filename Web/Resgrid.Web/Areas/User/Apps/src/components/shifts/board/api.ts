import { apiFetchJson } from '../../../runtime/api';
import type { ShiftBoardActionResult, ShiftBoardResult } from './boardTypes';

/** v4 ShiftBoard (through the web BFF). */
export function loadBoard(start: string, end: string, shiftId?: number, groupId?: number): Promise<ShiftBoardResult> {
  return apiFetchJson<ShiftBoardResult>('api/v4/ShiftBoard/GetBoard', undefined, {
    start,
    end,
    shiftId: shiftId || undefined,
    groupId: groupId || undefined,
  });
}

export function loadBoardDay(shiftDayId: number): Promise<ShiftBoardResult> {
  return apiFetchJson<ShiftBoardResult>('api/v4/ShiftBoard/GetBoardDay', undefined, { shiftDayId });
}

export function postJson<TResult>(route: string, body: unknown): Promise<TResult> {
  return apiFetchJson<TResult>(route, {
    method: 'POST',
    headers: { 'Content-Type': 'application/json' },
    body: JSON.stringify(body),
  });
}

export function sendBoardChange(route: string, body: unknown): Promise<ShiftBoardActionResult> {
  return postJson<ShiftBoardActionResult>(route, body);
}

// ---------- Shift editor (SM1 writes, agent P; SM3 seats) ----------

export interface ShiftWriteResult {
  Status?: string;
  Id: string;
  ErrorCode: string;
  DaysAdded?: number;
  DaysRemoved?: number;
  DaysKept?: number;
  TimesChanged?: boolean;
}

export interface RotationActionResult {
  Status?: string;
  Data?: { Success: boolean; Error?: string | null; GridError?: string | null; Id?: number | null } | null;
}

export function shiftWrite(action: 'CreateShift' | 'UpdateShift' | 'AddShiftDays' | 'RemoveShiftDays' | 'SetShiftGroups', body: unknown): Promise<ShiftWriteResult> {
  return postJson<ShiftWriteResult>(`api/v4/Shifts/${action}`, body);
}

export function savePosition(body: unknown): Promise<RotationActionResult> {
  return postJson<RotationActionResult>('api/v4/Rotations/SaveShiftPosition', body);
}

export function deletePosition(shiftPositionId: number): Promise<RotationActionResult> {
  return apiFetchJson<RotationActionResult>(
    'api/v4/Rotations/DeleteShiftPosition',
    { method: 'POST', headers: { 'Content-Type': 'application/json' }, body: '{}' },
    { shiftPositionId },
  );
}

/** A v4 reply that worked (ResponseHelper: success, created, updated, deleted; compared without case). */
export function isOk(status: string | undefined): boolean {
  const value = (status ?? '').toLowerCase();
  return value === 'success' || value === 'created' || value === 'updated' || value === 'deleted';
}

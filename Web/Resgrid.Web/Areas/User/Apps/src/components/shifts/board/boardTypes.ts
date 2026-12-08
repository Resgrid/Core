/*
 * The v4 ShiftBoard contract (Web/Resgrid.Web.Services/Models/v4/ShiftBoard/ShiftBoardModels.cs), PascalCase as the API sends it.
 * Instants are UTC ISO 8601; dates are department-local yyyy-MM-dd.
 */

export interface ApiEnvelope {
  Status?: string;
  PageSize?: number;
  Timestamp?: string;
  Version?: string;
  Node?: string;
  Environment?: string;
}

export interface ShiftBoardResult extends ApiEnvelope {
  Data: ShiftBoardData;
}

export interface ShiftBoardData {
  Start: string;
  End: string;
  TimeZone: string | null;
  Today: string;
  GeneratedOnUtc: string;
  CanManage: boolean;
  StaticCrewsOnDuty: boolean;
  PositionsIncluded: boolean;
  Shifts: BoardShift[];
  ShiftOptions: BoardShiftOption[];
  Roles: BoardRole[];
  Groups: BoardGroup[];
  Members: BoardPoolMember[];
  Days: BoardDay[];
  StaticCrews: BoardStaticCrewDay[];
}

export interface BoardShiftOption {
  ShiftId: number;
  Name: string;
  Color: string | null;
  /** 0 Assigned, 1 Signup (older servers leave it out). */
  AssignmentType?: number;
}

export interface BoardShift {
  ShiftId: number;
  Name: string;
  Code: string | null;
  Color: string | null;
  StartMinuteOfDay: number | null;
  DurationMinutes: number | null;
  AssignmentType: number;
  CanManage: boolean;
  Groups: BoardShiftGroup[];
}

export interface BoardShiftGroup {
  GroupId: number;
  Name: string;
  CanManage: boolean;
  Roles: BoardGroupRole[];
}

export interface BoardGroupRole {
  RoleId: number;
  Required: number;
}

export interface BoardRole {
  RoleId: number;
  Name: string;
}

export interface BoardGroup {
  GroupId: number;
  Name: string;
}

export interface BoardPoolMember {
  UserId: string;
  Name: string;
  GroupId: number;
  RoleIds: number[];
  Hidden: boolean;
}

export interface BoardDay {
  ShiftDayId: number;
  ShiftId: number;
  Date: string;
  StartsOnUtc: string;
  EndsOnUtc: string;
  IsActive: boolean;
  IsPast: boolean;
  LeaveUnavailable: boolean;
  OpenSlots: number;
  RequiredShortfall: number;
  Groups: BoardDayGroup[];
  Positions: BoardPosition[];
}

export interface BoardDayGroup {
  GroupId: number;
  Needs: BoardNeed[];
  Members: BoardMember[];
}

export interface BoardNeed {
  RoleId: number;
  Needed: number;
}

/** ShiftRosterSources: 0 standing, 1 sign-up, 2 supervisor assigned, 3 trade. */
export const MemberSources = { Standing: 0, Signup: 1, Assigned: 2, Trade: 3 } as const;

/** RosterSegmentSources. */
export const SegmentSources = {
  Standing: 0,
  Signup: 1,
  SupervisorAssigned: 2,
  Trade: 3,
  Static: 4,
  Dispatcher: 5,
  Callback: 6,
  Holdover: 7,
  EarlyRelief: 8,
  Partial: 9,
} as const;

export interface BoardMember {
  UserId: string;
  Name: string;
  GroupId: number;
  Source: number;
  ShiftSignupId: number | null;
  Pending: boolean;
  OnLeave: boolean;
  Hidden: boolean;
  TradedFromUserId: string | null;
  RoleIds: number[];
  Segments: BoardSegment[];
  CertificationWarnings: BoardCertificationWarning[];
  Conflicts: BoardConflict[];
}

export interface BoardSegment {
  StartsOnUtc: string;
  EndsOnUtc: string;
  Source: number;
}

export interface BoardCertificationWarning {
  RoleId: number;
  Reason: string | null;
}

export interface BoardConflict {
  Kind: number;
  Label: string | null;
  StartsOnUtc: string;
  EndsOnUtc: string;
}

export interface BoardPosition {
  ShiftPositionId: number;
  Name: string;
  GroupId: number;
  RoleId: number;
  UnitId: number;
  MinimumCount: number;
  IsRequired: boolean;
  Active: boolean;
  Shortfall: number;
  Seats: BoardSeat[];
  BlockedUserIds: string[];
}

export interface BoardSeat {
  UserId: string;
  ViaRoleId: number;
  Acting: boolean;
  QualificationWarning: boolean;
}

export interface BoardStaticCrewDay {
  WorkshiftId: string;
  WorkshiftDayId: string;
  Name: string | null;
  Color: string | null;
  Date: string;
  StartsOnUtc: string;
  EndsOnUtc: string;
  Units: BoardStaticUnit[];
}

export interface BoardStaticUnit {
  UnitId: number;
  Name: string | null;
  Members: BoardStaticMember[];
}

export interface BoardStaticMember {
  UserId: string;
  Name: string;
  OnLeave: boolean;
}

/** BoardChangeScopes. */
export const ChangeScopes = { DayOnly: 0, FromThisDayOn: 1 } as const;

export interface AssignMemberInput {
  ShiftDayId: number;
  UserId: string;
  GroupId: number | null;
  Scope: number;
  LaborRuleReason?: string;
}

export interface MoveMemberInput {
  ShiftDayId: number;
  UserId: string;
  FromGroupId: number | null;
  ToGroupId: number | null;
  Scope: number;
  LaborRuleReason?: string;
  Note?: string;
}

export interface RemoveMemberInput {
  ShiftDayId: number;
  UserId: string;
  /** The group the member leaves; null removes every entry of the member on the day. */
  GroupId?: number | null;
  Scope: number;
  Note?: string;
}

export interface AssignSeatInput {
  ShiftDayId: number;
  ShiftPositionId: number;
  UserId: string;
  LaborRuleReason?: string;
}

export interface LaborRuleFinding {
  UserId: string | null;
  LaborRuleSetId: number;
  RuleSetVersion: number;
  LaborRuleId: number;
  Kind: number;
  KindName: string | null;
  Severity: number;
  SeverityName: string | null;
  Measured: number;
  Limit: number;
  Message: string | null;
}

export interface ShiftBoardActionResult extends ApiEnvelope {
  Id: string;
  ErrorCode: string;
  RequiresReason: boolean;
  LaborRuleFindings: LaborRuleFinding[];
  Data: BoardDay | null;
}

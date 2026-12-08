// Shapes the Shifts workspace pages read (shifts plan §5.3, SM2). The day feed is GET /User/ShiftSchedule/Days (ShiftScheduleDaysJson on the
// server); the v4 rows come through the web BFF (/api/web-bff/api/v4/...). Every *Utc field is an instant; every other time is a department
// wall-clock string.

import type { LocalDate, LocalDateTime } from './time';

export type FillState = 'filled' | 'short' | 'open' | 'none';

/** 0 none, 1 on duty, 2 pending approval, 3 denied, 4 waitlisted, 5 on leave. */
export type MyState = 0 | 1 | 2 | 3 | 4 | 5;

export interface ScheduleNeed {
  RoleId: number;
  Name: string;
  Required: number;
  Needed: number;
}

export interface ScheduleGroup {
  GroupId: number;
  Name: string;
  Required: number;
  Needed: number;
  Waitlisted: number;
  Needs: ScheduleNeed[];
}

export interface ScheduleDay {
  Key: string;
  ShiftDayId: number | null;
  ShiftId: number | null;
  WorkshiftId: string | null;
  WorkshiftDayId: string | null;
  Name: string;
  Color: string | null;
  /** 0 assigned, 1 sign-up, 2 static shift. */
  Kind: 0 | 1 | 2;
  LocalDay: LocalDate;
  Start: LocalDateTime;
  End: LocalDateTime;
  StartUtc: string | null;
  EndUtc: string | null;
  AllDay: boolean;
  Fill: FillState;
  Required: number;
  Needed: number;
  OnDuty: number;
  Waitlisted: number;
  GroupIds: number[];
  Groups: ScheduleGroup[];
  Mine: boolean;
  MyState: MyState;
  MySignupId: number | null;
  MyWaitlistId: number | null;
  MyGroupId: number | null;
  MySource: number | null;
  RequireApproval: boolean;
  CanSignup: boolean;
  Started: boolean;
  IsOver: boolean;
  AlertShortfall: number;
}

export interface ScheduleOption {
  Id: string;
  Name: string;
  Color?: string | null;
}

export interface DaysResponse {
  TimeZone: string;
  IanaTimeZone: string;
  OffsetMinutes: number;
  /** The department's clock setting (hosts without a config read it here). */
  Use24HourTime?: boolean;
  TodayLocal: LocalDate;
  NowLocal: LocalDateTime;
  From: LocalDate;
  To: LocalDate;
  MyRoleIds: number[];
  Shifts: ScheduleOption[];
  Groups: ScheduleOption[];
  CoverageVisible: boolean;
  Days: ScheduleDay[];
}

/** GET /User/ShiftSchedule/MyHistory?end=yyyy-MM-dd: one page of the member's past days, newest first (ShiftScheduleHistoryJson). */
export interface HistoryResponse {
  TodayLocal: LocalDate;
  From: LocalDate;
  To: LocalDate;
  /** The end of the next older page; null when this page reaches the oldest day kept. */
  Older: LocalDate | null;
  MaxDaysBack: number;
  Days: ScheduleDay[];
}

/** One day the member was taken off (Removed) or turned down for (ShiftScheduleRemovedDayJson). */
export interface RemovedDay {
  Key: string;
  ShiftDayId: number;
  ShiftId: number;
  ShiftSignupId: number;
  Name: string;
  Color: string | null;
  LocalDay: LocalDate;
  Start: LocalDateTime;
  End: LocalDateTime;
  AllDay: boolean;
  GroupId: number | null;
  GroupName: string;
  Removed: boolean;
  Note: string;
  IsOver: boolean;
}

/** GET /User/ShiftSchedule/MyRemoved (ShiftScheduleRemovedJson). */
export interface RemovedResponse {
  TodayLocal: LocalDate;
  From: LocalDate;
  To: LocalDate;
  DaysAhead: number;
  Days: RemovedDay[];
}

/** The element's config attribute (ShiftScheduleClientConfig on the server). */
export interface ScheduleConfig {
  DepartmentId: number;
  DaysUrl: string;
  HistoryUrl: string;
  RemovedUrl: string;
  DayUrl: string;
  StaticDayUrl: string;
  SignupDayUrl: string;
  SubscribeUrl: string;
  NotificationsUrl: string;
  TimeOffNewUrl: string;
  TimeOffDetailUrl: string;
  TradeUrl: string;
  FinishTradeUrl: string;
  OffersUrl: string;
  SignupsUrl: string;
  MyScheduleUrl: string;
  CalendarUrl: string;
  Culture: string;
  Rtl: boolean;
  TimeZone: string;
  IanaTimeZone: string;
  OffsetMinutes: number;
  Use24HourTime: boolean;
  TodayLocal: LocalDate;
  NowLocal: LocalDateTime;
  ShiftId: number;
  LaborRules: boolean;
  TimeOff: boolean;
  Vacancies: boolean;
  Coverage: boolean;
  Waitlist: boolean;
  IsSupervisor: boolean;
  HasShiftApprovals: boolean;
  HasTimeOffApprovals: boolean;
}

export const DEFAULT_CONFIG: ScheduleConfig = {
  DepartmentId: 0,
  DaysUrl: '/User/ShiftSchedule/Days',
  HistoryUrl: '/User/ShiftSchedule/MyHistory',
  RemovedUrl: '/User/ShiftSchedule/MyRemoved',
  DayUrl: '/User/ShiftWorkspace/Day?shiftDayId={id}',
  StaticDayUrl: '/User/Workshifts/ViewDay?dayId={id}',
  SignupDayUrl: '/User/ShiftWorkspace/Day?shiftDayId={id}',
  SubscribeUrl: '',
  NotificationsUrl: '',
  TimeOffNewUrl: '',
  TimeOffDetailUrl: '',
  TradeUrl: '/User/Shifts/ProcessTrade?shiftSignupTradeId={id}',
  FinishTradeUrl: '/User/Shifts/FinishTrade?shiftSignupTradeId={id}',
  OffersUrl: '',
  SignupsUrl: '/User/ShiftSchedule/Signups',
  MyScheduleUrl: '/User/ShiftSchedule/MySchedule',
  CalendarUrl: '/User/ShiftSchedule/Calendar',
  Culture: 'en-US',
  Rtl: false,
  TimeZone: '',
  IanaTimeZone: '',
  OffsetMinutes: 0,
  Use24HourTime: false,
  TodayLocal: '',
  NowLocal: '',
  ShiftId: 0,
  LaborRules: false,
  TimeOff: false,
  Vacancies: false,
  Coverage: false,
  Waitlist: false,
  IsSupervisor: false,
  HasShiftApprovals: false,
  HasTimeOffApprovals: false,
};

// ---------------------------------------------------------------- v4 rows (PascalCase, through the BFF)

export interface LaborFinding {
  UserId?: string;
  Kind: number;
  KindName?: string | null;
  Severity: number;
  SeverityName?: string | null;
  Measured?: number;
  Limit?: number;
  Message?: string | null;
  RuleSetVersion?: number;
}

export interface LaborCheck {
  IsBlocked: boolean;
  NeedsReason: boolean;
  CanOverride: boolean;
  Findings: LaborFinding[];
}

export interface OperationResult {
  Id?: string;
  ApprovalPending?: boolean;
  ErrorCode?: string | null;
  RequiresReason?: boolean;
  LaborRuleFindings?: LaborFinding[];
  Status?: string;
}

export interface V4ShiftDay {
  ShiftDayId: string;
  ShiftId: string;
  ShiftName: string;
  ShiftDay: string;
  Start: string;
  End: string;
  StartUtc?: string | null;
  EndUtc?: string | null;
  ShiftType: number;
  Color?: string | null;
  RequireApproval?: boolean;
  SignedUp?: boolean;
  MyStatus?: number;
  MySignupId?: string;
  MyGroupId?: string;
  MyTradeId?: string;
  CanTrade?: boolean;
  WorkshiftId?: string;
  WorkshiftDayId?: string;
}

export interface V4Trade {
  ShiftSignupTradeId: string;
  Direction: number;
  Status: number;
  MyState: number;
  SourceUserId: string;
  SourceUserName: string;
  ShiftId: string;
  ShiftName: string;
  ShiftDayId: string;
  ShiftDay: string;
  Start: string;
  End: string;
  GroupId: string;
  GroupName: string;
  Note: string;
  AcceptedUserId: string;
  AcceptedUserName: string;
  RequireApproval: boolean;
  CanReview: boolean;
  IsOpen: boolean;
  ShiftType: number;
  WorkshiftDayId: string;
  RequestedOn?: string | null;
  ApplicantCount: number;
  CanPick: boolean;
  PickIsApproval: boolean;
  CanCancel: boolean;
  IsOver: boolean;
}

export interface V4PendingSignup {
  ShiftSignupId: string;
  UserId: string;
  UserName: string;
  ShiftId: string;
  ShiftName: string;
  ShiftDayId: string;
  ShiftDay: string;
  Start: string;
  End: string;
  GroupId: string;
  GroupName: string;
  SignupTimestamp: string;
  Roles: string[];
}

export interface V4PendingApprovals {
  IsSupervisor: boolean;
  Signups: V4PendingSignup[];
  Trades: V4Trade[];
}

export interface V4TimeOffRow {
  TimeOffRequestId: number;
  TypeName?: string | null;
  TypeColor?: string | null;
  StartsOnUtc: string;
  EndsOnUtc: string;
  FirstLocalDate: string;
  LastLocalDate: string;
  IsPartial: boolean;
  Hours: number;
  ShiftDays: number;
  State: number;
  StateName?: string | null;
  SubmittedOn: string;
  UserId?: string;
  MemberName?: string;
  CanWithdraw?: boolean;
}

export interface V4TimeOffAction {
  Success: boolean;
  Refusal: number;
  RefusalName?: string | null;
  State?: number | null;
}

export interface V4Offer {
  VacancyOfferId: number;
  StaffingVacancyId: number;
  SentOn?: string | null;
  ExpiresOn?: string | null;
  ShiftId?: number | null;
  ShiftName?: string | null;
  ShiftDayId?: number | null;
  RoleName?: string | null;
  GroupName?: string | null;
  StartsOnUtc: string;
  EndsOnUtc: string;
}

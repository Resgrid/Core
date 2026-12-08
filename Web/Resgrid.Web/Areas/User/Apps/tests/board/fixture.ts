// Shared fixture for the roster board tests: one shift (A Shift) with two groups over two days, a seat and a pool of three members.
import type { BoardDay, BoardMember, ShiftBoardData } from '../../src/components/shifts/board/boardTypes.ts';

export function member(userId: string, name: string, groupId: number, extra: Partial<BoardMember> = {}): BoardMember {
  return {
    UserId: userId,
    Name: name,
    GroupId: groupId,
    Source: 0,
    ShiftSignupId: null,
    Pending: false,
    OnLeave: false,
    Hidden: false,
    TradedFromUserId: null,
    RoleIds: [],
    Segments: [],
    CertificationWarnings: [],
    Conflicts: [],
    ...extra,
  };
}

export function day501(members10: BoardMember[] = [member('u1', 'Alice', 10, { RoleIds: [100] })]): BoardDay {
  return {
    ShiftDayId: 501,
    ShiftId: 1,
    Date: '2026-12-07',
    StartsOnUtc: '2026-12-07T07:00:00Z',
    EndsOnUtc: '2026-12-07T19:00:00Z',
    IsActive: true,
    IsPast: false,
    LeaveUnavailable: false,
    OpenSlots: 1,
    RequiredShortfall: 1,
    Groups: [
      { GroupId: 10, Needs: [{ RoleId: 100, Needed: 1 }], Members: members10 },
      { GroupId: 20, Needs: [], Members: [member('u2', 'Bob', 20, { Source: 2, RoleIds: [200] })] },
    ],
    Positions: [
      {
        ShiftPositionId: 900,
        Name: 'Driver',
        GroupId: 10,
        RoleId: 200,
        UnitId: 0,
        MinimumCount: 1,
        IsRequired: true,
        Active: true,
        Shortfall: 1,
        Seats: [],
        BlockedUserIds: [],
      },
    ],
  };
}

export function day502(): BoardDay {
  return {
    ShiftDayId: 502,
    ShiftId: 1,
    Date: '2026-12-08',
    StartsOnUtc: '2026-12-08T07:00:00Z',
    EndsOnUtc: '2026-12-08T19:00:00Z',
    IsActive: false,
    IsPast: false,
    LeaveUnavailable: false,
    OpenSlots: 2,
    RequiredShortfall: 2,
    Groups: [
      { GroupId: 10, Needs: [{ RoleId: 100, Needed: 2 }], Members: [] },
      {
        GroupId: 20,
        Needs: [],
        Members: [
          member('u3', 'Carol', 20, { Source: 1, Pending: true, RoleIds: [100, 200] }),
          member('u4', 'Dan', 20, { OnLeave: true, CertificationWarnings: [{ RoleId: 200, Reason: 'expired' }] }),
        ],
      },
    ],
    Positions: [],
  };
}

export function boardData(): ShiftBoardData {
  return {
    Start: '2026-12-07',
    End: '2026-12-13',
    TimeZone: 'UTC',
    Today: '2026-12-07',
    GeneratedOnUtc: '2026-12-07T06:00:00Z',
    CanManage: true,
    StaticCrewsOnDuty: true,
    PositionsIncluded: true,
    Shifts: [
      {
        ShiftId: 1,
        Name: 'A Shift',
        Code: 'A',
        Color: '#1ab394',
        StartMinuteOfDay: 420,
        DurationMinutes: 720,
        AssignmentType: 0,
        CanManage: true,
        Groups: [
          { GroupId: 10, Name: 'Station 1', CanManage: true, Roles: [{ RoleId: 100, Required: 2 }] },
          { GroupId: 20, Name: 'Station 2', CanManage: true, Roles: [] },
        ],
      },
    ],
    ShiftOptions: [{ ShiftId: 1, Name: 'A Shift', Color: '#1ab394' }],
    Roles: [
      { RoleId: 100, Name: 'Firefighter' },
      { RoleId: 200, Name: 'Engineer' },
    ],
    Groups: [
      { GroupId: 10, Name: 'Station 1' },
      { GroupId: 20, Name: 'Station 2' },
    ],
    Members: [
      { UserId: 'u1', Name: 'Alice', GroupId: 10, RoleIds: [100], Hidden: false },
      { UserId: 'u2', Name: 'Bob', GroupId: 20, RoleIds: [200], Hidden: false },
      { UserId: 'u3', Name: 'Carol', GroupId: 20, RoleIds: [100, 200], Hidden: false },
      { UserId: 'u5', Name: 'Erin', GroupId: 10, RoleIds: [100], Hidden: false },
    ],
    Days: [day501(), day502()],
    StaticCrews: [],
  };
}

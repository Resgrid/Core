using System;
using System.Collections.Generic;
using System.Linq;
using FluentAssertions;
using NUnit.Framework;
using Resgrid.Model;
using Resgrid.Model.Roster;
using Resgrid.Model.ShiftPacks;
using Resgrid.Services;

namespace Resgrid.Tests.ShiftPacks
{
	/// <summary>
	/// Shifts SM9 ECC pack: CTO/trainee pairing. A trainee on a shift day with no CTO (another member) that day is a finding; with "same position"
	/// the CTO must sit the trainee's seat; the shift filter narrows the check; pairing off or without both role lists finds nothing. The roster's
	/// on-duty, non-static segments become the pairing days.
	/// </summary>
	[TestFixture]
	public class EccPairingTests
	{
		private const int TraineeRole = 10, CtoRole = 20, OtherRole = 30;
		private static readonly DateTime Day1 = new DateTime(2026, 12, 9);

		private static EccPackSettings Settings(bool samePosition = false, params int[] shiftIds) => new EccPackSettings
		{
			PairingEnabled = true, TraineeRoleIds = new List<int> { TraineeRole }, CtoRoleIds = new List<int> { CtoRole }, SamePosition = samePosition,
			ShiftIds = shiftIds.ToList()
		};

		private static PairingDayMember M(string userId, int? position, params int[] roles) =>
			new PairingDayMember { UserId = userId, Name = userId.ToUpperInvariant(), PositionId = position, RoleIds = new HashSet<int>(roles) };

		private static PairingDay D(int shiftDayId, int shiftId, DateTime day, params PairingDayMember[] members) =>
			new PairingDay { ShiftDayId = shiftDayId, ShiftId = shiftId, ShiftName = "Shift " + shiftId, Day = day, Members = members.ToList() };

		[Test]
		public void A_trainee_without_a_cto_that_day_is_a_finding()
		{
			var days = new[]
			{
				D(1, 1, Day1, M("t1", null, TraineeRole), M("c1", null, CtoRole)),
				D(2, 1, Day1.AddDays(1), M("t1", null, TraineeRole), M("x1", null, OtherRole))
			};

			var findings = EccPairingChecker.Check(Settings(), days);

			findings.Should().ContainSingle();
			findings[0].ShiftDayId.Should().Be(2);
			findings[0].TraineeUserId.Should().Be("t1");
			findings[0].CtosOnDay.Should().Be(0);
		}

		[Test]
		public void A_member_holding_both_roles_is_not_their_own_cto()
		{
			var findings = EccPairingChecker.Check(Settings(), new[] { D(1, 1, Day1, M("both", null, TraineeRole, CtoRole)) });
			findings.Should().ContainSingle().Which.TraineeUserId.Should().Be("both");
		}

		[Test]
		public void Same_position_needs_the_cto_on_the_trainees_seat()
		{
			var days = new[]
			{
				D(1, 1, Day1, M("t1", 100, TraineeRole), M("c1", 200, CtoRole)),
				D(2, 1, Day1.AddDays(1), M("t1", 100, TraineeRole), M("c1", 100, CtoRole))
			};

			EccPairingChecker.Check(Settings(), days).Should().BeEmpty();
			var findings = EccPairingChecker.Check(Settings(samePosition: true), days);
			findings.Should().ContainSingle();
			findings[0].ShiftDayId.Should().Be(1);
			findings[0].CtosOnDay.Should().Be(1);
		}

		[Test]
		public void The_shift_filter_narrows_the_check()
		{
			var days = new[] { D(1, 1, Day1, M("t1", null, TraineeRole)), D(2, 2, Day1, M("t2", null, TraineeRole)) };
			EccPairingChecker.Check(Settings(false, 2), days).Select(f => f.ShiftId).Should().Equal(2);
		}

		[Test]
		public void Pairing_off_or_without_roles_finds_nothing()
		{
			var days = new[] { D(1, 1, Day1, M("t1", null, TraineeRole)) };
			var off = Settings();
			off.PairingEnabled = false;
			EccPairingChecker.Check(off, days).Should().BeEmpty();

			var noCto = Settings();
			noCto.CtoRoleIds.Clear();
			EccPairingChecker.Check(noCto, days).Should().BeEmpty();
			EccPairingChecker.Check(null, days).Should().BeEmpty();
		}

		[Test]
		public void Findings_are_ordered_by_day()
		{
			var days = new[] { D(2, 1, Day1.AddDays(2), M("t1", null, TraineeRole)), D(1, 1, Day1, M("t2", null, TraineeRole)) };
			EccPairingChecker.Check(Settings(), days).Select(f => f.ShiftDayId).Should().Equal(1, 2);
		}

		[Test]
		public void Roster_segments_become_pairing_days()
		{
			var window = new RosterWindow
			{
				Schedules = new List<ShiftDaySchedule>
				{
					new ShiftDaySchedule { Day = new ShiftDay { ShiftDayId = 1, ShiftId = 7, Day = Day1 }, Shift = new Shift { ShiftId = 7, Name = "A" } },
					new ShiftDaySchedule { Day = new ShiftDay { ShiftDayId = 2, ShiftId = 8, Day = Day1 }, Shift = new Shift { ShiftId = 8, Name = "B" } }
				},
				Segments = new List<RosterSegment>
				{
					new RosterSegment { ShiftDayId = 1, UserId = "t1", Source = RosterSegmentSources.Standing, State = RosterSegmentStates.Confirmed },
					new RosterSegment { ShiftDayId = 1, UserId = "t1", Source = RosterSegmentSources.Signup, State = RosterSegmentStates.Confirmed },
					new RosterSegment { ShiftDayId = 1, UserId = "c1", Source = RosterSegmentSources.Static, State = RosterSegmentStates.Confirmed },
					new RosterSegment { ShiftDayId = 2, UserId = "c2", Source = RosterSegmentSources.Standing, State = RosterSegmentStates.Confirmed }
				}
			};
			var roles = new Dictionary<string, HashSet<int>> { ["t1"] = new HashSet<int> { TraineeRole }, ["c1"] = new HashSet<int> { CtoRole } };

			var days = EccPackService.BuildDays(window, roles, new Dictionary<string, string> { ["t1"] = "Trainee One" }, null);

			days.Should().HaveCount(2);
			days[0].Members.Should().ContainSingle().Which.Name.Should().Be("Trainee One");
			days[0].Members[0].RoleIds.Should().Contain(TraineeRole);
			EccPairingChecker.Check(Settings(), days).Should().ContainSingle().Which.TraineeUserId.Should().Be("t1");

			EccPackService.BuildDays(window, roles, null, new[] { 8 }).Select(d => d.ShiftId).Should().Equal(8);
		}

		[Test]
		public void Pairing_days_are_clamped()
		{
			EccPackService.ClampDays(0).Should().Be(EccPackService.DefaultPairingDays);
			EccPackService.ClampDays(99).Should().Be(EccPackService.MaxPairingDays);
			EccPackService.ClampDays(3).Should().Be(3);
		}
	}
}

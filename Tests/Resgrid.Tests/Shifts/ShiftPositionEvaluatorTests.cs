using System.Collections.Generic;
using System.Linq;
using FluentAssertions;
using NUnit.Framework;
using Resgrid.Model;
using Resgrid.Model.Rotations;

namespace Resgrid.Tests.Shifts
{
	/// <summary>
	/// Shifts SM3 positions (pure): holders sit first, the coverage hierarchy fills the rest (transitively, acting when any link is acting),
	/// scarce seats fill first, each member sits once, Block keeps an unqualified member out and Warn seats them with a warning.
	/// </summary>
	[TestFixture]
	public class ShiftPositionEvaluatorTests
	{
		private const int Captain = 1, Lieutenant = 2, Engineer = 3, Firefighter = 4, Medic = 5;

		private static ShiftPosition Seat(int id, string name, int? role, int count = 1, int sort = 0, int? group = null, bool required = true,
			SeatQualificationModes mode = SeatQualificationModes.Warn) =>
			new ShiftPosition { ShiftPositionId = id, Name = name, RequiredRoleId = role, MinimumCount = count, SortOrder = sort, DepartmentGroupId = group,
				IsRequired = required, QualificationMode = (int)mode };

		private static SeatCandidate Person(string id, int? group, params int[] roles) => new SeatCandidate { UserId = id, GroupId = group, RoleIds = roles.ToList() };

		private static readonly List<PersonnelRoleCoverage> Ladder = new List<PersonnelRoleCoverage>
		{
			new PersonnelRoleCoverage { RoleId = Lieutenant, CoversRoleId = Captain, IsActing = true, PayCode = "ACT-CPT" },
			new PersonnelRoleCoverage { RoleId = Engineer, CoversRoleId = Lieutenant, IsActing = true, PayCode = "ACT-LT" },
			new PersonnelRoleCoverage { RoleId = Captain, CoversRoleId = Lieutenant },
			new PersonnelRoleCoverage { RoleId = Lieutenant, CoversRoleId = Firefighter },
			new PersonnelRoleCoverage { RoleId = Engineer, CoversRoleId = Firefighter }
		};

		[Test]
		public void Holders_sit_first_and_a_lieutenant_acts_up_for_a_missing_captain()
		{
			var fills = ShiftPositionEvaluator.Evaluate(
				new[] { Seat(1, "Officer", Captain, sort: 0), Seat(2, "Driver", Engineer, sort: 1), Seat(3, "Crew", Firefighter, 2, sort: 2) },
				new[] { Person("lt", null, Lieutenant), Person("eng", null, Engineer), Person("ff1", null, Firefighter), Person("ff2", null, Firefighter) },
				Ladder);

			var officer = fills[0].Seats.Should().ContainSingle().Subject;
			officer.UserId.Should().Be("lt");
			officer.Acting.Should().BeTrue();
			officer.PayCode.Should().Be("ACT-CPT");
			fills[1].Seats.Single().UserId.Should().Be("eng");
			fills[1].Seats.Single().Acting.Should().BeFalse();
			fills[2].Seats.Select(s => s.UserId).Should().BeEquivalentTo("ff1", "ff2");
			ShiftPositionEvaluator.RequiredShortfall(fills).Should().Be(0);
		}

		[Test]
		public void Coverage_is_transitive_and_acting_carries_along_the_chain()
		{
			// Engineer covers Lieutenant (acting) who covers Captain (acting): an engineer can act as captain.
			var fills = ShiftPositionEvaluator.Evaluate(new[] { Seat(1, "Officer", Captain) }, new[] { Person("eng", null, Engineer) }, Ladder);
			var seat = fills.Single().Seats.Single();
			seat.UserId.Should().Be("eng");
			seat.Acting.Should().BeTrue();
		}

		[Test]
		public void A_scarce_seat_is_filled_before_an_easy_one_and_each_member_sits_once()
		{
			// The medic seat has one candidate (the paramedic who is also a firefighter); the crew seat has two. Filling the crew seat first
			// would spend the paramedic there and leave the medic seat short.
			var fills = ShiftPositionEvaluator.Evaluate(
				new[] { Seat(1, "Crew", Firefighter, sort: 0), Seat(2, "Medic", Medic, sort: 1) },
				new[] { Person("pm", null, Firefighter, Medic), Person("ff", null, Firefighter) },
				Ladder);

			fills.Single(f => f.Position.Name == "Medic").Seats.Single().UserId.Should().Be("pm");
			fills.Single(f => f.Position.Name == "Crew").Seats.Single().UserId.Should().Be("ff");
		}

		[Test]
		public void Shortfall_counts_required_seats_only_and_group_seats_take_their_group()
		{
			var fills = ShiftPositionEvaluator.Evaluate(
				new[] { Seat(1, "Station 1 crew", Firefighter, 2, group: 10), Seat(2, "Optional", Firefighter, 1, required: false, sort: 1) },
				new[] { Person("a", 10, Firefighter), Person("b", 20, Firefighter) },
				Ladder);

			fills[0].Seats.Select(s => s.UserId).Should().Equal("a");
			fills[0].Shortfall.Should().Be(1);
			fills[1].Seats.Select(s => s.UserId).Should().Equal("b");
			ShiftPositionEvaluator.RequiredShortfall(fills).Should().Be(1);
		}

		[Test]
		public void Block_keeps_an_unqualified_member_out_and_warn_seats_them_with_a_warning()
		{
			SeatQualification Lapsed(string user, int role) => user == "lapsed" ? SeatQualification.Unqualified : SeatQualification.Qualified;
			var people = new[] { Person("lapsed", null, Medic) };

			var blocked = ShiftPositionEvaluator.Evaluate(new[] { Seat(1, "Medic", Medic, mode: SeatQualificationModes.Block) }, people, Ladder, Lapsed).Single();
			blocked.Seats.Should().BeEmpty();
			blocked.BlockedUserIds.Should().Equal("lapsed");
			blocked.Shortfall.Should().Be(1);

			var warned = ShiftPositionEvaluator.Evaluate(new[] { Seat(1, "Medic", Medic) }, people, Ladder, Lapsed).Single();
			warned.Seats.Single().QualificationWarning.Should().BeTrue();
			warned.Shortfall.Should().Be(0);
		}

		[Test]
		public void A_seat_outside_its_time_window_does_not_count()
		{
			var night = Seat(1, "Night medic", Medic);
			night.ActiveFromMinute = 720;
			night.ActiveToMinute = 0;
			var fills = ShiftPositionEvaluator.Evaluate(new[] { night }, new SeatCandidate[0], Ladder, null, 60);
			fills.Single().Active.Should().BeFalse();
			fills.Single().Shortfall.Should().Be(0);

			ShiftPositionEvaluator.Evaluate(new[] { night }, new SeatCandidate[0], Ladder, null, 800).Single().Shortfall.Should().Be(1);
		}

		[Test]
		public void A_minimum_complement_without_a_role_takes_anyone_on_duty()
		{
			var fills = ShiftPositionEvaluator.Evaluate(new[] { Seat(1, "Minimum complement", null, 3) }, new[] { Person("a", null), Person("b", null, Medic) }, Ladder);
			fills.Single().Seats.Should().HaveCount(2);
			fills.Single().Shortfall.Should().Be(1);
		}
	}
}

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

		// ---------------------------------------------------------------- SM3 leftovers: overrides and suggestions (§4.5)

		private static SeatQualification Lapsed(string user, int role) => user.StartsWith("lapsed") ? SeatQualification.Unqualified : SeatQualification.Qualified;

		[Test]
		public void A_seat_override_seats_a_blocked_member_for_that_seat_only_with_a_warning_and_the_overridden_badge()
		{
			var people = new[] { Person("lapsed", null, Medic) };
			var overrides = new[] { new ShiftSeatOverride { ShiftSeatOverrideId = 9, ShiftPositionId = 1, UserId = "LAPSED" } };

			var fill = ShiftPositionEvaluator.Evaluate(new[] { Seat(1, "Medic", Medic, mode: SeatQualificationModes.Block) }, people, Ladder, Lapsed, null, overrides).Single();

			var seat = fill.Seats.Should().ContainSingle().Subject;
			seat.UserId.Should().Be("lapsed");
			seat.Overridden.Should().BeTrue();
			seat.ShiftSeatOverrideId.Should().Be(9);
			seat.QualificationWarning.Should().BeTrue();
			fill.BlockedUserIds.Should().BeEmpty();
			fill.Shortfall.Should().Be(0);

			// An override names one seat: another Block seat still keeps the member out.
			var other = ShiftPositionEvaluator.Evaluate(new[] { Seat(2, "Second medic", Medic, mode: SeatQualificationModes.Block) }, people, Ladder, Lapsed, null, overrides).Single();
			other.Seats.Should().BeEmpty();
			other.BlockedUserIds.Should().Equal("lapsed");
		}

		[Test]
		public void A_short_seat_suggests_moving_up_a_seated_member_with_a_backfill_and_calling_in_off_duty_members_stand_by_first()
		{
			// The driver seat fills first (sort order) with the only engineer, leaving the officer seat short; the engineer can act up. The
			// unseated firefighter cannot drive, so the driver seat's backfill is the off-duty engineer.
			var positions = new[] { Seat(1, "Officer", Captain, sort: 1), Seat(2, "Driver", Engineer, sort: 0) };
			var onDuty = new[] { Person("eng", null, Engineer), Person("ff", null, Firefighter) };
			var fills = ShiftPositionEvaluator.Evaluate(positions, onDuty, Ladder);
			var officer = fills.Single(f => f.Position.ShiftPositionId == 1);
			officer.Shortfall.Should().Be(1);

			var offDuty = new[] { Person("cpt-off", null, Captain), Person("lt-off", null, Lieutenant), Person("eng-off", null, Engineer), Person("ff-off", null, Firefighter) };
			var suggestions = ShiftPositionEvaluator.Suggest(fills, onDuty, offDuty, Ladder, standBy: new HashSet<string> { "lt-off" });

			suggestions.Should().OnlyContain(x => x.ShiftPositionId == 1);
			var moveUp = suggestions.Should().ContainSingle(x => x.Kind == SeatSuggestionKinds.MoveUp).Subject;
			moveUp.UserId.Should().Be("eng");
			moveUp.Acting.Should().BeTrue();
			moveUp.FromShiftPositionId.Should().Be(2);
			moveUp.BackfillUserId.Should().Be("eng-off");
			moveUp.BackfillOnDuty.Should().BeFalse();

			var backfills = suggestions.Where(x => x.Kind == SeatSuggestionKinds.Backfill).ToList();
			backfills.Select(x => x.UserId).Should().Equal("lt-off", "cpt-off", "eng-off");
			backfills[0].StandBy.Should().BeTrue("stand-by members come first even when acting");
			backfills[0].Acting.Should().BeTrue();
			backfills[1].Acting.Should().BeFalse();
			officer.Suggestions.Should().HaveCount(4);
		}

		[Test]
		public void A_move_up_names_an_on_duty_backfill_and_block_mode_never_suggests_an_unqualified_member()
		{
			// Lieutenants act up for captain and can drive. "a-m" (engineer and lieutenant) takes the wheel first, the lapsed captain is kept out
			// of the officer seat, and the engineer left unseated can drive if a-m moves up.
			var coverages = new List<PersonnelRoleCoverage>
			{
				new PersonnelRoleCoverage { RoleId = Lieutenant, CoversRoleId = Captain, IsActing = true, PayCode = "ACT-CPT" },
				new PersonnelRoleCoverage { RoleId = Lieutenant, CoversRoleId = Engineer }
			};
			var positions = new[] { Seat(1, "Officer", Captain, sort: 1, mode: SeatQualificationModes.Block), Seat(2, "Driver", Engineer, sort: 0) };
			var onDuty = new[] { Person("a-m", null, Engineer, Lieutenant), Person("eng-b", null, Engineer), Person("lapsed-x", null, Captain) };
			var fills = ShiftPositionEvaluator.Evaluate(positions, onDuty, coverages, Lapsed);
			var officer = fills.Single(f => f.Position.ShiftPositionId == 1);
			officer.Shortfall.Should().Be(1);
			officer.BlockedUserIds.Should().Equal("lapsed-x");
			fills.Single(f => f.Position.ShiftPositionId == 2).Seats.Single().UserId.Should().Be("a-m");

			var suggestions = ShiftPositionEvaluator.Suggest(fills, onDuty, new[] { Person("lapsed-cpt", null, Captain), Person("cpt", null, Captain) }, coverages, Lapsed);

			var moveUp = suggestions.Should().ContainSingle(x => x.Kind == SeatSuggestionKinds.MoveUp).Subject;
			moveUp.UserId.Should().Be("a-m");
			moveUp.Acting.Should().BeTrue();
			moveUp.PayCode.Should().Be("ACT-CPT");
			moveUp.BackfillUserId.Should().Be("eng-b");
			moveUp.BackfillOnDuty.Should().BeTrue();
			suggestions.Where(x => x.Kind == SeatSuggestionKinds.Backfill).Select(x => x.UserId).Should().Equal("cpt");
		}

		[Test]
		public void No_suggestions_for_a_filled_or_inactive_seat_and_the_per_seat_cap_holds()
		{
			var night = Seat(2, "Night crew", Firefighter);
			night.ActiveFromMinute = 720;
			night.ActiveToMinute = 0;
			var positions = new[] { Seat(1, "Crew", Firefighter, 1), night };
			var fills = ShiftPositionEvaluator.Evaluate(positions, new[] { Person("ff", null, Firefighter) }, Ladder, null, 60);
			var offDuty = Enumerable.Range(1, 9).Select(i => Person("off-" + i, null, Firefighter)).ToList();

			ShiftPositionEvaluator.Suggest(fills, new[] { Person("ff", null, Firefighter) }, offDuty, Ladder).Should().BeEmpty();

			var shortFills = ShiftPositionEvaluator.Evaluate(new[] { Seat(1, "Crew", Firefighter, 3) }, new[] { Person("ff", null, Firefighter) }, Ladder);
			ShiftPositionEvaluator.Suggest(shortFills, new[] { Person("ff", null, Firefighter) }, offDuty, Ladder).Should().HaveCount(ShiftPositionEvaluator.MaxSuggestionsPerSeat);
		}
	}
}

using System;
using System.Collections.Generic;
using System.Linq;
using FluentAssertions;
using NUnit.Framework;
using Resgrid.Model;
using Resgrid.Model.Coverage;
using Resgrid.Model.Roster;
using Resgrid.Model.Rotations;
using Resgrid.Model.Services;

namespace Resgrid.Tests.Shifts
{
	/// <summary>
	/// Shifts SM4 coverage analyzer (pure; shifts plan SF-11, VS17, VS18): group role shortfalls are the roster resolver's own open needs (pending
	/// sign-ups and members on leave never fill them), SM3 seats short become position or minimum complement needs, the available count leaves
	/// out everyone already on the day, and the alert plan inserts, refreshes, reopens and resolves without touching started or uncertain days.
	/// </summary>
	[TestFixture]
	public class ShiftCoverageAnalyzerTests
	{
		private const int DepartmentId = 7;
		private const int ShiftId = 10;
		private const int ShiftDayId = 55;
		private const int Station1 = 100;
		private const int Station1East = 101;
		private const int Station2 = 200;
		private const int Captain = 1, Engineer = 3, Firefighter = 4;
		private static readonly DateTime Date = new DateTime(2026, 6, 3);
		private static readonly DateTime Now = new DateTime(2026, 6, 1, 8, 0, 0, DateTimeKind.Utc);
		private static readonly Department Utc = new Department { DepartmentId = DepartmentId, TimeZone = "UTC" };

		private static readonly Dictionary<int, string> RoleNames = new Dictionary<int, string>
		{
			[Captain] = "Captain", [Engineer] = "Engineer", [Firefighter] = "Firefighter"
		};

		private static Shift MakeShift() => new Shift
		{
			ShiftId = ShiftId,
			DepartmentId = DepartmentId,
			Name = "A Shift",
			StartMinuteOfDay = 420,
			DurationMinutes = 1440,
			RequireApproval = true,
			Personnel = new List<ShiftPerson>
			{
				new ShiftPerson { UserId = "eng", GroupId = Station1 },
				new ShiftPerson { UserId = "ff1", GroupId = Station1 },
				new ShiftPerson { UserId = "sick", GroupId = Station1 }
			},
			Groups = new List<ShiftGroup>
			{
				new ShiftGroup
				{
					DepartmentGroupId = Station1,
					DepartmentGroup = new DepartmentGroup { DepartmentGroupId = Station1, Name = "Station 1" },
					Roles = new List<ShiftGroupRole>
					{
						new ShiftGroupRole { PersonnelRoleId = Engineer, Required = 1 },
						new ShiftGroupRole { PersonnelRoleId = Firefighter, Required = 2 }
					}
				}
			}
		};

		/// <summary>
		/// Station 1 needs an engineer and two firefighters. The engineer and one firefighter are on duty; a second firefighter is on leave and a
		/// third signed up but waits for approval: one firefighter is still needed.
		/// </summary>
		private static ShiftDaySchedule Schedule(DateTime? nowUtc = null)
		{
			var signups = new List<ShiftSignup>
			{
				new ShiftSignup { ShiftSignupId = 1, ShiftId = ShiftId, ShiftDay = Date, UserId = "waiting", DepartmentGroupId = Station1, ApprovalPending = true }
			};
			var roles = new Dictionary<string, List<PersonnelRole>>
			{
				["eng"] = new List<PersonnelRole> { new PersonnelRole { PersonnelRoleId = Engineer } },
				["ff1"] = new List<PersonnelRole> { new PersonnelRole { PersonnelRoleId = Firefighter } },
				["sick"] = new List<PersonnelRole> { new PersonnelRole { PersonnelRoleId = Firefighter } },
				["waiting"] = new List<PersonnelRole> { new PersonnelRole { PersonnelRoleId = Firefighter } }
			};
			var leave = new List<MemberLeavePeriod>
			{
				new MemberLeavePeriod { DepartmentId = DepartmentId, UserId = "sick", StartsOn = Date.AddDays(-1), EndsOn = Date.AddDays(2), OffDuty = true }
			};

			return RosterResolver.BuildDay(MakeShift(), new ShiftDay { ShiftDayId = ShiftDayId, ShiftId = ShiftId, Day = Date }, signups, null, roles, leave, Utc,
				nowUtc ?? Now, null);
		}

		private static ShiftPosition Seat(int id, string name, int? role, int count = 1, bool required = true, int? group = null, bool deleted = false) =>
			new ShiftPosition { ShiftPositionId = id, ShiftId = ShiftId, Name = name, RequiredRoleId = role, MinimumCount = count, IsRequired = required,
				DepartmentGroupId = group, IsDeleted = deleted };

		private static PositionFill Fill(ShiftPosition position, int shortfall, bool active = true) =>
			new PositionFill { Position = position, Shortfall = shortfall, Active = active };

		private static ShiftCoverageNeed Need(int shiftDayId, int required, int filled, int? groupId = Station1, int? roleId = Firefighter, DateTime? startsOnUtc = null) =>
			new ShiftCoverageNeed
			{
				ShiftId = ShiftId,
				ShiftDayId = shiftDayId,
				Day = Date,
				StartsOnUtc = startsOnUtc ?? new DateTime(2026, 6, 3, 7, 0, 0, DateTimeKind.Utc),
				EndsOnUtc = (startsOnUtc ?? new DateTime(2026, 6, 3, 7, 0, 0, DateTimeKind.Utc)).AddDays(1),
				Kind = (int)ShiftCoverageAlertKinds.GroupRole,
				GroupId = groupId,
				RoleId = roleId,
				Required = required,
				Filled = filled
			};

		private static ShiftCoverageAlert Alert(ShiftCoverageNeed need, int id, bool resolved = false)
		{
			var alert = ShiftCoverageAnalyzer.NewAlert(DepartmentId, need, Now.AddHours(-3));
			alert.ShiftCoverageAlertId = id;
			if (resolved)
				alert.ResolvedOn = Now.AddHours(-1);
			return alert;
		}

		[Test]
		public void A_group_role_short_counts_only_members_on_duty()
		{
			var schedule = Schedule();

			var needs = ShiftCoverageAnalyzer.GroupRoleNeeds(schedule, RoleNames);

			var need = needs.Should().ContainSingle("the engineer is filled; the firefighter on leave and the one awaiting approval do not fill").Subject;
			need.Kind.Should().Be((int)ShiftCoverageAlertKinds.GroupRole);
			need.ShiftId.Should().Be(ShiftId);
			need.ShiftName.Should().Be("A Shift");
			need.ShiftDayId.Should().Be(ShiftDayId);
			need.Day.Should().Be(Date);
			need.StartsOnUtc.Should().Be(new DateTime(2026, 6, 3, 7, 0, 0, DateTimeKind.Utc));
			need.GroupId.Should().Be(Station1);
			need.GroupName.Should().Be("Station 1");
			need.RoleId.Should().Be(Firefighter);
			need.RoleName.Should().Be("Firefighter");
			need.Required.Should().Be(2);
			need.Filled.Should().Be(1);
			need.Shortfall.Should().Be(1);
			need.Fingerprint.Should().Be($"{ShiftDayId}:0:{Station1}:{Firefighter}:0");
		}

		[Test]
		public void An_approved_signup_fills_the_open_role()
		{
			var schedule = Schedule();
			schedule.Roster.Single(r => r.UserId == "waiting").ApprovalPending = false;
			schedule.Needs = ShiftRosterBuilder.CalculateNeeds(schedule.Shift, schedule.Roster, new Dictionary<string, List<PersonnelRole>>
			{
				["eng"] = new List<PersonnelRole> { new PersonnelRole { PersonnelRoleId = Engineer } },
				["ff1"] = new List<PersonnelRole> { new PersonnelRole { PersonnelRoleId = Firefighter } },
				["waiting"] = new List<PersonnelRole> { new PersonnelRole { PersonnelRoleId = Firefighter } }
			});

			ShiftCoverageAnalyzer.GroupRoleNeeds(schedule, RoleNames).Should().BeEmpty();
		}

		[Test]
		public void Required_seats_short_become_position_and_complement_needs()
		{
			var schedule = Schedule();
			var fills = new[]
			{
				Fill(Seat(1, "Officer", Captain), 1),
				Fill(Seat(2, "Minimum complement", null, 4, group: Station1), 1),
				Fill(Seat(3, "Optional rider", Firefighter, required: false), 1),
				Fill(Seat(4, "Night medic", Firefighter), 1, active: false),
				Fill(Seat(5, "Driver", Engineer), 0),
				Fill(Seat(6, "Removed", Firefighter, deleted: true), 1)
			};

			var needs = ShiftCoverageAnalyzer.PositionNeeds(schedule, fills, RoleNames);

			needs.Should().HaveCount(2, "optional, inactive, filled and deleted seats are not short");
			var officer = needs.Single(n => n.ShiftPositionId == 1);
			officer.Kind.Should().Be((int)ShiftCoverageAlertKinds.Position);
			officer.RoleId.Should().Be(Captain);
			officer.RoleName.Should().Be("Captain");
			officer.PositionName.Should().Be("Officer");
			officer.GroupId.Should().BeNull();
			officer.Required.Should().Be(1);
			officer.Filled.Should().Be(0);
			officer.Fingerprint.Should().Be($"{ShiftDayId}:1:0:{Captain}:1");

			var complement = needs.Single(n => n.ShiftPositionId == 2);
			complement.Kind.Should().Be((int)ShiftCoverageAlertKinds.Complement);
			complement.RoleId.Should().BeNull();
			complement.GroupId.Should().Be(Station1);
			complement.GroupName.Should().Be("Station 1");
			complement.Required.Should().Be(4);
			complement.Filled.Should().Be(3);
			complement.Shortfall.Should().Be(1);
		}

		[Test]
		public void Seats_from_the_evaluator_count_the_on_duty_roster_only()
		{
			var schedule = Schedule();
			// Seats are filled from the members on duty: the engineer and one firefighter. Pending and on-leave members are not candidates.
			var candidates = schedule.Roster.Where(r => r.IsOnDuty()).Select(r => new SeatCandidate
			{
				UserId = r.UserId, GroupId = r.DepartmentGroupId, RoleIds = r.UserId == "eng" ? new List<int> { Engineer } : new List<int> { Firefighter }
			}).ToList();
			var fills = ShiftPositionEvaluator.Evaluate(new[] { Seat(1, "Driver", Engineer), Seat(2, "Crew", Firefighter, 2) }, candidates,
				new List<PersonnelRoleCoverage>());

			var need = ShiftCoverageAnalyzer.PositionNeeds(schedule, fills, RoleNames).Should().ContainSingle().Subject;
			need.ShiftPositionId.Should().Be(2);
			need.Required.Should().Be(2);
			need.Filled.Should().Be(1);
		}

		[Test]
		public void Analyze_lists_group_roles_then_seats_with_the_available_count()
		{
			var schedule = Schedule();

			var needs = ShiftCoverageAnalyzer.Analyze(schedule, new[] { Fill(Seat(1, "Officer", Captain), 1) }, RoleNames, null, 3);

			needs.Select(n => n.Kind).Should().Equal((int)ShiftCoverageAlertKinds.GroupRole, (int)ShiftCoverageAlertKinds.Position);
			needs.Should().OnlyContain(n => n.AvailableCount == 3);
			ShiftCoverageAnalyzer.Analyze(schedule, null, RoleNames, null, -2).Should().OnlyContain(n => n.AvailableCount == 0);
		}

		[Test]
		public void Available_count_leaves_out_everyone_listed_on_the_day_and_counts_each_member_once()
		{
			var schedule = Schedule();

			ShiftCoverageAnalyzer.AvailableCount(new[] { "a", "A", "b", "", " ", null, "eng", "SICK", "waiting" }, schedule)
				.Should().Be(2, "members on the roster (on duty, on leave or pending) are already counted for the day");
			ShiftCoverageAnalyzer.AvailableCount(null, schedule).Should().Be(0);
			ShiftCoverageAnalyzer.AvailableCount(new[] { "a" }, null).Should().Be(1);
		}

		[Test]
		public void A_started_day_is_never_analyzed()
		{
			var schedule = Schedule();

			ShiftCoverageAnalyzer.IsAhead(schedule, Now).Should().BeTrue();
			ShiftCoverageAnalyzer.IsAhead(schedule, schedule.StartsOnUtc).Should().BeFalse();
			ShiftCoverageAnalyzer.IsAhead(schedule, schedule.StartsOnUtc.AddHours(2)).Should().BeFalse();
			ShiftCoverageAnalyzer.IsAhead(null, Now).Should().BeFalse();
		}

		[Test]
		public void Plan_inserts_refreshes_reopens_and_resolves()
		{
			var refreshed = Need(1, 2, 1);
			var reopened = Need(2, 2, 0);
			var inserted = Need(3, 3, 1);
			var filled = Need(4, 2, 2);
			var existing = new List<ShiftCoverageAlert>
			{
				Alert(Need(1, 2, 0), 11),
				Alert(Need(2, 2, 0), 12, resolved: true),
				Alert(Need(5, 1, 0), 15),
				Alert(Need(6, 1, 0), 16, resolved: true)
			};

			var plan = ShiftCoverageAnalyzer.Plan(existing, new[] { refreshed, reopened, inserted, inserted, filled }, new HashSet<int>(), Now);

			plan.Inserts.Should().ContainSingle().Which.Should().BeSameAs(inserted);
			plan.Updates.Should().ContainSingle().Which.Alert.ShiftCoverageAlertId.Should().Be(11);
			plan.Reopens.Should().ContainSingle().Which.Alert.ShiftCoverageAlertId.Should().Be(12);
			plan.Resolves.Select(a => a.ShiftCoverageAlertId).Should().Equal(new[] { 15 }, "a resolved alert stays resolved and a filled need writes nothing");
		}

		[Test]
		public void Plan_leaves_started_and_uncertain_days_alone()
		{
			var started = Alert(Need(7, 1, 0, startsOnUtc: Now.AddHours(-2)), 17);
			var uncertain = Alert(Need(8, 1, 0), 18);
			var ahead = Alert(Need(9, 1, 0), 19);

			var plan = ShiftCoverageAnalyzer.Plan(new[] { started, uncertain, ahead }, Array.Empty<ShiftCoverageNeed>(), new HashSet<int> { 8 }, Now);

			plan.Resolves.Select(a => a.ShiftCoverageAlertId).Should().Equal(19);
			plan.Inserts.Should().BeEmpty();
			plan.Updates.Should().BeEmpty();
			plan.Reopens.Should().BeEmpty();
		}

		[Test]
		public void Plan_decides_started_on_the_days_current_start_when_the_read_has_it()
		{
			// 7: stored start ahead, but the day moved earlier and is running. 8: stored start past, but the day moved later. 9: not read (removed).
			var movedEarlier = Alert(Need(7, 1, 0), 17);
			var movedLater = Alert(Need(8, 1, 0, startsOnUtc: Now.AddHours(-2)), 18);
			var removed = Alert(Need(9, 1, 0), 19);
			var starts = new Dictionary<int, DateTime> { [7] = Now.AddMinutes(-30), [8] = Now.AddHours(5) };

			var plan = ShiftCoverageAnalyzer.Plan(new[] { movedEarlier, movedLater, removed }, Array.Empty<ShiftCoverageNeed>(), new HashSet<int>(), Now, starts);

			plan.Resolves.Select(a => a.ShiftCoverageAlertId).Should().BeEquivalentTo(new[] { 18, 19 });
		}

		[Test]
		public void Apply_reports_a_change_only_when_the_counts_or_the_instants_move()
		{
			var need = Need(1, 2, 1);
			var alert = ShiftCoverageAnalyzer.NewAlert(DepartmentId, need, Now.AddHours(-1));
			alert.DepartmentId.Should().Be(DepartmentId);
			alert.FirstSeenOn.Should().Be(Now.AddHours(-1));
			alert.Fingerprint.Should().Be(need.Fingerprint);
			alert.Shortfall.Should().Be(1);

			ShiftCoverageAnalyzer.Apply(alert, need, Now).Should().BeFalse();
			alert.LastSeenOn.Should().Be(Now);
			alert.FirstSeenOn.Should().Be(Now.AddHours(-1));

			ShiftCoverageAnalyzer.Apply(alert, Need(1, 2, 0), Now.AddHours(1)).Should().BeTrue();
			alert.Filled.Should().Be(0);
			ShiftCoverageAnalyzer.Apply(alert, Need(1, 2, 0, startsOnUtc: new DateTime(2026, 6, 3, 8, 0, 0, DateTimeKind.Utc)), Now.AddHours(1)).Should().BeTrue();
		}

		[Test]
		public void Department_admins_get_every_alert_and_group_admins_their_groups_and_their_shifts_wide_needs()
		{
			ShiftCoverageAlert A(int id, int shiftId, int? groupId) => new ShiftCoverageAlert
			{
				ShiftCoverageAlertId = id, ShiftId = shiftId, DepartmentGroupId = groupId, Fingerprint = "f" + id, StartsOnUtc = Now.AddDays(id)
			};

			var alerts = new[] { A(1, 10, Station1), A(2, 10, Station2), A(3, 10, null), A(4, 20, null), A(5, 10, Station1East) };
			var groups = new[]
			{
				new DepartmentGroup { DepartmentGroupId = Station1, DepartmentId = DepartmentId, Name = "Station 1" },
				new DepartmentGroup { DepartmentGroupId = Station1East, DepartmentId = DepartmentId, Name = "Station 1 East", ParentDepartmentGroupId = Station1 },
				new DepartmentGroup { DepartmentGroupId = Station2, DepartmentId = DepartmentId, Name = "Station 2" },
				new DepartmentGroup { DepartmentGroupId = 300, DepartmentId = DepartmentId, Name = "Station 3" }
			};
			var groupAdmins = new[]
			{
				new DepartmentGroupMember { DepartmentGroupId = Station1, UserId = "gadm", IsAdmin = true },
				new DepartmentGroupMember { DepartmentGroupId = Station2, UserId = "member", IsAdmin = false },
				new DepartmentGroupMember { DepartmentGroupId = 300, UserId = "admin", IsAdmin = true }
			};
			var shiftGroups = new Dictionary<int, List<int>> { [10] = new List<int> { Station1, Station2 }, [20] = new List<int> { 300 } };

			var readers = ShiftCoverageAnalyzer.Recipients(alerts, new[] { "admin" }, groupAdmins, groups, shiftGroups);

			readers.Keys.Should().BeEquivalentTo("admin", "gadm");
			readers["admin"].Select(a => a.ShiftCoverageAlertId).Should().Equal(1, 2, 3, 4, 5);
			readers["gadm"].Select(a => a.ShiftCoverageAlertId).Should().Equal(new[] { 1, 3, 5 },
				"their group, its child group and the shift-wide need of a shift with their group");
			ShiftCoverageAnalyzer.Recipients(Array.Empty<ShiftCoverageAlert>(), new[] { "admin" }, groupAdmins, groups, shiftGroups).Should().BeEmpty();
		}

		[Test]
		public void Access_sees_its_groups_and_the_shift_wide_needs_of_shifts_with_one()
		{
			var groupAdmin = new ShiftCoverageAccess { Enabled = true, GroupIds = new HashSet<int> { Station1 } };
			groupAdmin.CanView.Should().BeTrue();
			groupAdmin.Sees(Station1, null).Should().BeTrue();
			groupAdmin.Sees(Station2, new[] { Station1, Station2 }).Should().BeFalse();
			groupAdmin.Sees(null, new[] { Station1, Station2 }).Should().BeTrue();
			groupAdmin.Sees(null, new[] { Station2 }).Should().BeFalse();

			new ShiftCoverageAccess { Enabled = true }.CanView.Should().BeFalse("a member who supervises no shifts sees nothing");
			new ShiftCoverageAccess { Enabled = false, AllGroups = true }.CanView.Should().BeFalse();
			new ShiftCoverageAccess { Enabled = true, AllGroups = true }.Sees(Station2, null).Should().BeTrue();
		}

		[Test]
		public void Hours_ahead_is_whole_hours_and_never_negative()
		{
			ShiftCoverageAnalyzer.HoursAhead(Now.AddHours(5).AddMinutes(59), Now).Should().Be(5);
			ShiftCoverageAnalyzer.HoursAhead(Now.AddHours(-1), Now).Should().Be(0);
		}
	}
}

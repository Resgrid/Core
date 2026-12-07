using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using FluentAssertions;
using Moq;
using NUnit.Framework;
using Resgrid.Model;
using Resgrid.Model.Events;
using Resgrid.Model.Providers;
using Resgrid.Model.Repositories;
using Resgrid.Model.Roster;
using Resgrid.Model.Rotations;
using Resgrid.Model.Services;
using Resgrid.Services;

namespace Resgrid.Tests.Shifts
{
	/// <summary>
	/// Shifts SM3 rotation service: binding a shift adds the crew's days to the horizon and nothing before today, re-running adds nothing,
	/// off-pattern days go only when nobody signed up, relief days are written once and a cancelled one stays cancelled, and only managers
	/// write.
	/// </summary>
	[TestFixture]
	public class ShiftRotationServiceTests
	{
		private const int Dept = 7;
		private const int ShiftId = 40;
		private const string Admin = "admin";
		private const string Member = "member";

		private sealed class Fixture
		{
			public readonly List<RotationPattern> Patterns = new List<RotationPattern>();
			public readonly List<ShiftRotation> Rotations = new List<ShiftRotation>();
			public readonly List<ShiftDayException> Exceptions = new List<ShiftDayException>();
			public readonly List<ReliefRule> Rules = new List<ReliefRule>();
			public readonly List<ReliefRuleMember> RuleMembers = new List<ReliefRuleMember>();
			public readonly List<ShiftReliefDay> ReliefDays = new List<ShiftReliefDay>();
			public readonly List<MemberLeavePeriod> Leave = new List<MemberLeavePeriod>();
			public readonly Dictionary<int, List<ShiftSignup>> SignupsByDay = new Dictionary<int, List<ShiftSignup>>();
			public readonly List<RotationWorkflowEvent> Published = new List<RotationWorkflowEvent>();
			public readonly Shift Shift;
			public readonly Department Department = new Department { DepartmentId = Dept, ManagingUserId = Admin, TimeZone = "UTC" };
			public readonly Mock<IShiftsService> Shifts = new Mock<IShiftsService>();
			public readonly Mock<IMemberLeaveService> LeaveService = new Mock<IMemberLeaveService>();
			public readonly Mock<IEventAggregator> Events = new Mock<IEventAggregator>();
			public readonly ShiftRotationService Service;
			public bool Enabled = true;

			public Fixture()
			{
				Shift = new Shift
				{
					ShiftId = ShiftId, DepartmentId = Dept, Name = "A platoon", StartTime = "07:00", EndTime = "07:00", StartMinuteOfDay = 420, DurationMinutes = 1440,
					Days = new List<ShiftDay>(), Groups = new List<ShiftGroup>(),
					Personnel = Enumerable.Range(1, 7).Select(i => new ShiftPerson { ShiftId = ShiftId, UserId = "m" + i }).ToList()
				};

				var patterns = Wire(new Mock<IRotationPatternsRepository>(), Patterns, (p, id) => p.RotationPatternId = id);
				patterns.Setup(r => r.GetForDepartmentAsync(Dept)).ReturnsAsync(() => Patterns.Where(p => !p.IsDeleted).ToList());
				patterns.Setup(r => r.GetByIdForDepartmentAsync(Dept, It.IsAny<int>())).ReturnsAsync((int _, int id) => Patterns.FirstOrDefault(p => p.RotationPatternId == id));

				var rotations = Wire(new Mock<IShiftRotationsRepository>(), Rotations, (r, id) => r.ShiftRotationId = id);
				rotations.Setup(r => r.GetForShiftAsync(Dept, It.IsAny<int>())).ReturnsAsync((int _, int id) => Rotations.FirstOrDefault(r => r.ShiftId == id));
				rotations.Setup(r => r.GetForDepartmentAsync(Dept)).ReturnsAsync(() => Rotations.ToList());
				rotations.Setup(r => r.GetForPatternAsync(Dept, It.IsAny<int>())).ReturnsAsync((int _, int id) => Rotations.Where(r => r.RotationPatternId == id).ToList());
				rotations.Setup(r => r.GetActiveAsync(It.IsAny<CancellationToken>())).ReturnsAsync(() => Rotations.Where(r => r.IsActive).ToList());

				var exceptions = Wire(new Mock<IShiftDayExceptionsRepository>(), Exceptions, (e, id) => e.ShiftDayExceptionId = id);
				exceptions.Setup(r => r.GetForShiftAsync(Dept, It.IsAny<int>(), It.IsAny<DateTime>(), It.IsAny<DateTime>()))
					.ReturnsAsync((int _, int shiftId, DateTime from, DateTime to) => Exceptions.Where(e => e.ShiftId == shiftId && e.Day >= from.Date && e.Day <= to.Date).ToList());

				var rules = Wire(new Mock<IReliefRulesRepository>(), Rules, (r, id) => r.ReliefRuleId = id);
				rules.Setup(r => r.GetForShiftAsync(Dept, It.IsAny<int>())).ReturnsAsync((int _, int id) => Rules.Where(r => r.ShiftId == id).ToList());
				rules.Setup(r => r.GetByIdForDepartmentAsync(Dept, It.IsAny<int>())).ReturnsAsync((int _, int id) => Rules.FirstOrDefault(r => r.ReliefRuleId == id));

				var ruleMembers = Wire(new Mock<IReliefRuleMembersRepository>(), RuleMembers, (m, id) => m.ReliefRuleMemberId = id);
				ruleMembers.Setup(r => r.GetForRuleAsync(Dept, It.IsAny<int>())).ReturnsAsync((int _, int id) => RuleMembers.Where(m => m.ReliefRuleId == id).ToList());
				ruleMembers.Setup(r => r.DeleteForRuleAsync(Dept, It.IsAny<int>(), It.IsAny<CancellationToken>()))
					.ReturnsAsync((int _, int id, CancellationToken __) => RuleMembers.RemoveAll(m => m.ReliefRuleId == id));

				var reliefDays = Wire(new Mock<IShiftReliefDaysRepository>(), ReliefDays, (d, id) => d.ShiftReliefDayId = id);
				reliefDays.Setup(r => r.GetForRuleAsync(Dept, It.IsAny<int>(), It.IsAny<DateTime>(), It.IsAny<DateTime>()))
					.ReturnsAsync((int _, int id, DateTime from, DateTime to) => ReliefDays.Where(d => d.ReliefRuleId == id && d.Day >= from.Date && d.Day <= to.Date).ToList());
				reliefDays.Setup(r => r.GetByIdForDepartmentAsync(Dept, It.IsAny<int>())).ReturnsAsync((int _, int id) => ReliefDays.FirstOrDefault(d => d.ShiftReliefDayId == id));

				Shifts.Setup(s => s.GetShiftByIdAsync(ShiftId)).ReturnsAsync(() => Shift);
				Shifts.Setup(s => s.UpdateShiftDatesAsync(Shift, It.IsAny<List<ShiftDay>>(), It.IsAny<CancellationToken>()))
					.Callback((Shift _, List<ShiftDay> days, CancellationToken __) =>
					{
						var next = Shift.Days.Select(d => d.ShiftDayId).DefaultIfEmpty(0).Max();
						foreach (var day in days.Where(d => d.ShiftDayId == 0))
							day.ShiftDayId = ++next;
						Shift.Days = days.ToList();
					})
					.ReturnsAsync(true);
				Shifts.Setup(s => s.GetShiftSignpsForShiftDayAsync(It.IsAny<int>()))
					.ReturnsAsync((int id) => SignupsByDay.TryGetValue(id, out var list) ? list : new List<ShiftSignup>());

				LeaveService.Setup(l => l.SaveReliefAsync(Dept, It.IsAny<string>(), It.IsAny<DateTime>(), It.IsAny<DateTime>(), It.IsAny<string>(), It.IsAny<CancellationToken>()))
					.ReturnsAsync((int _, string userId, DateTime from, DateTime to, string __, CancellationToken ___) =>
					{
						var period = new MemberLeavePeriod { MemberLeavePeriodId = Leave.Count + 1, DepartmentId = Dept, UserId = userId, StartsOn = from, EndsOn = to,
							Source = (int)MemberLeaveSources.Relief, OffDuty = true, PausesTraining = false };
						Leave.Add(period);
						return period;
					});
				LeaveService.Setup(l => l.RemoveReliefAsync(Dept, It.IsAny<int>(), It.IsAny<CancellationToken>()))
					.ReturnsAsync((int _, int id, CancellationToken __) => Leave.RemoveAll(l => l.MemberLeavePeriodId == id) > 0);

				var departments = new Mock<IDepartmentsService>();
				departments.Setup(d => d.GetDepartmentMemberAsync(It.IsAny<string>(), Dept, false))
					.ReturnsAsync((string userId, int _, bool __) => new DepartmentMember { UserId = userId, DepartmentId = Dept, IsAdmin = userId == Admin });
				departments.Setup(d => d.GetDepartmentByIdAsync(Dept, false)).ReturnsAsync(Department);
				var groups = new Mock<IDepartmentGroupsService>();
				groups.Setup(g => g.GetGroupIdsForAllUsersInDepartmentAsync(Dept)).ReturnsAsync(new Dictionary<string, int>());
				groups.Setup(g => g.GetAllGroupAdminsByDepartmentIdAsync(Dept)).ReturnsAsync(new List<DepartmentGroupMember>());
				var roles = new Mock<IPersonnelRolesService>();
				roles.Setup(r => r.GetRolesForUserAsync(It.IsAny<string>(), Dept)).ReturnsAsync(new List<PersonnelRole>());
				var permissions = new Mock<IPermissionsService>();
				permissions.Setup(p => p.GetPermissionByDepartmentTypeAsync(Dept, PermissionTypes.ManageRotations)).ReturnsAsync((Permission)null);
				var flags = new Mock<IFeatureToggleService>();
				flags.Setup(f => f.IsEnabledAsync(FeatureFlagKeys.ShiftsRotations, Dept, true, It.IsAny<IDictionary<string, string>>())).ReturnsAsync(() => Enabled);
				var roster = new Mock<IRosterService>();
				Events.Setup(e => e.SendMessage(It.IsAny<RotationWorkflowEvent>())).Callback((RotationWorkflowEvent e) => Published.Add(e));

				Service = new ShiftRotationService(patterns.Object, rotations.Object, exceptions.Object, rules.Object, ruleMembers.Object, reliefDays.Object,
					Shifts.Object, departments.Object, groups.Object, roles.Object, permissions.Object, flags.Object, LeaveService.Object,
					new Lazy<IRosterService>(() => roster.Object), Events.Object);
			}

			private static Mock<TRepo> Wire<TRepo, T>(Mock<TRepo> mock, List<T> rows, Action<T, int> setId) where TRepo : class, IRepository<T> where T : class, IEntity
			{
				mock.Setup(r => r.InsertAsync(It.IsAny<T>(), It.IsAny<CancellationToken>(), It.IsAny<bool>())).ReturnsAsync((T row, CancellationToken _, bool __) =>
				{
					setId(row, rows.Count + 1);
					rows.Add(row);
					return row;
				});
				mock.Setup(r => r.UpdateAsync(It.IsAny<T>(), It.IsAny<CancellationToken>(), It.IsAny<bool>())).ReturnsAsync((T row, CancellationToken _, bool __) => row);
				mock.Setup(r => r.DeleteAsync(It.IsAny<T>(), It.IsAny<CancellationToken>())).ReturnsAsync((T row, CancellationToken _) => rows.Remove(row));
				return mock;
			}

			public RotationPattern Kelly()
			{
				var pattern = RotationPresets.Find(RotationPresets.Kelly).ToPattern(Dept, "Kelly 24/48");
				pattern.RotationPatternId = Patterns.Count + 1;
				Patterns.Add(pattern);
				return pattern;
			}

			public DateTime Today => DateTime.UtcNow.Date;

			public ShiftRotation Binding(RotationPattern pattern, string crew = "A", DateTime? anchor = null) =>
				new ShiftRotation { DepartmentId = Dept, ShiftId = ShiftId, RotationPatternId = pattern.RotationPatternId, Crew = crew, AnchorDate = anchor ?? Today, GenerateDaysAhead = 30 };
		}

		[Test]
		public async Task Binding_adds_the_crews_days_to_the_horizon_and_a_second_pass_adds_nothing()
		{
			var f = new Fixture();
			var pattern = f.Kelly();
			// A day from last week stays as it is: the past is a record.
			f.Shift.Days.Add(new ShiftDay { ShiftDayId = 900, ShiftId = ShiftId, Day = f.Today.AddDays(-7) });

			var result = await f.Service.SaveRotationAsync(f.Binding(pattern), false, Admin);

			result.Succeeded.Should().BeTrue();
			result.Value.DaysToAdd.Should().HaveCount(11, "days 0, 3, ... 30 of a 30-day horizon");
			f.Shift.Days.Select(d => d.Day).Should().Contain(f.Today.AddDays(-7)).And.Contain(f.Today).And.Contain(f.Today.AddDays(30));
			f.Rotations.Single().GeneratedThrough.Should().Be(f.Today.AddDays(30));
			f.Published.Should().ContainSingle(e => e.Change == RotationWorkflowChanges.DaysGenerated && e.DaysGenerated == 11 && e.ActorUserId == Admin);

			var sweep = await f.Service.GenerateAllAsync(DateTime.UtcNow);
			sweep.DaysAdded.Should().Be(0);
			sweep.Failures.Should().Be(0);
			f.Shift.Days.Should().HaveCount(12);
		}

		[Test]
		public async Task Moving_the_crew_removes_future_days_nobody_signed_up_for_and_keeps_the_others()
		{
			var f = new Fixture();
			var pattern = f.Kelly();
			await f.Service.SaveRotationAsync(f.Binding(pattern), false, Admin);
			var signedUpDay = f.Shift.Days.Single(d => d.Day == f.Today.AddDays(3));
			f.SignupsByDay[signedUpDay.ShiftDayId] = new List<ShiftSignup> { new ShiftSignup { UserId = "m1" } };

			var result = await f.Service.SaveRotationAsync(f.Binding(pattern, "B"), true, Admin);

			result.Value.DaysKept.Should().Equal(f.Today.AddDays(3));
			result.Value.DaysToRemove.Should().HaveCount(9, "A's days 6..30 go; today is left alone");
			f.Shift.Days.Select(d => d.Day).Should().Contain(f.Today).And.Contain(f.Today.AddDays(3)).And.Contain(f.Today.AddDays(1)).And.NotContain(f.Today.AddDays(6));
		}

		[Test]
		public async Task Relief_days_are_written_once_and_a_cancelled_one_stays_cancelled()
		{
			var f = new Fixture();
			var pattern = f.Kelly();
			await f.Service.SaveRotationAsync(f.Binding(pattern), false, Admin);
			var groups = Enumerable.Range(1, 7).ToDictionary(i => "m" + i, i => i);

			var saved = await f.Service.SaveReliefRuleAsync(new ReliefRule { DepartmentId = Dept, ShiftId = ShiftId, Name = "Kelly", EveryNthTour = 7 }, groups, Admin);

			saved.Succeeded.Should().BeTrue();
			var written = f.ReliefDays.Where(d => !d.IsCancelled).ToList();
			written.Should().HaveCount(41, "a tour every 3 days over 121 days, one member off each");
			written.GroupBy(d => d.Day).Should().OnlyContain(g => g.Count() == 1);
			f.Leave.Should().HaveCount(41).And.OnlyContain(l => l.Source == (int)MemberLeaveSources.Relief && !l.PausesTraining && l.OffDuty);
			var first = written.Single(d => d.Day == f.Today);
			first.UserId.Should().Be("m1");
			f.Leave.Single(l => l.MemberLeavePeriodId == first.MemberLeavePeriodId).StartsOn.Should().Be(f.Today.AddHours(7));

			var cancelled = await f.Service.CancelReliefDayAsync(Dept, first.ShiftReliefDayId, Admin);
			cancelled.Succeeded.Should().BeTrue();
			first.IsCancelled.Should().BeTrue();
			first.CancelledByUserId.Should().Be(Admin);

			await f.Service.GenerateAllAsync(DateTime.UtcNow);
			f.ReliefDays.Should().HaveCount(41, "nothing is written twice");
			first.IsCancelled.Should().BeTrue("a person cancelled it");
			f.Leave.Should().HaveCount(40);
		}

		[Test]
		public async Task A_skip_exception_removes_the_future_day_and_its_relief()
		{
			var f = new Fixture();
			var pattern = f.Kelly();
			await f.Service.SaveRotationAsync(f.Binding(pattern), false, Admin);

			var result = await f.Service.SaveExceptionAsync(new ShiftDayException
			{
				DepartmentId = Dept, ShiftId = ShiftId, Day = f.Today.AddDays(6), Kind = (int)ShiftDayExceptionKinds.Holiday, Note = "Station closed"
			}, Admin);

			result.Succeeded.Should().BeTrue();
			f.Shift.Days.Select(d => d.Day).Should().NotContain(f.Today.AddDays(6));
			(await f.Service.SaveExceptionAsync(new ShiftDayException { DepartmentId = Dept, ShiftId = ShiftId, Day = f.Today.AddDays(-1), Kind = 0 }, Admin))
				.Error.Should().Be(RotationErrors.InvalidException, "the past is a record");
		}

		[Test]
		public async Task Only_managers_write_and_nothing_happens_with_the_flag_off()
		{
			var f = new Fixture();
			var pattern = f.Kelly();

			(await f.Service.SaveRotationAsync(f.Binding(pattern), false, Member)).Error.Should().Be(RotationErrors.NotAllowed);
			(await f.Service.SavePatternAsync(RotationPresets.Find(RotationPresets.Pitman).ToPattern(Dept, "2-2-3"), Member)).Error.Should().Be(RotationErrors.NotAllowed);
			f.Enabled = false;
			(await f.Service.SaveRotationAsync(f.Binding(pattern), false, Admin)).Error.Should().Be(RotationErrors.Disabled);
			(await f.Service.GenerateAllAsync(DateTime.UtcNow)).Bindings.Should().Be(0);
			f.Shift.Days.Should().BeEmpty();
		}

		[Test]
		public async Task Saving_a_pattern_validates_the_grid_and_a_changed_grid_bumps_the_version_and_reapplies()
		{
			var f = new Fixture();
			var bad = new RotationPattern { DepartmentId = Dept, Name = "Bad", CycleDays = 3, Crews = "A,B", Grid = "W,O,O" };
			var refused = await f.Service.SavePatternAsync(bad, Admin);
			refused.Error.Should().Be(RotationErrors.InvalidGrid);
			refused.GridError.Should().Be(RotationGridErrors.RowCountMismatch);

			var pattern = (await f.Service.SavePatternAsync(new RotationPattern { DepartmentId = Dept, Name = "Two crews", CycleDays = 2, Crews = "A,B", Grid = "W,O|O,W" }, Admin)).Value;
			await f.Service.SaveRotationAsync(f.Binding(pattern), false, Admin);
			f.Shift.Days.Should().HaveCount(16);

			// An edit posts a new copy (the stored row is not the edited object).
			var edit = new RotationPattern { RotationPatternId = pattern.RotationPatternId, DepartmentId = Dept, Name = pattern.Name, CycleDays = 3, Crews = "A,B", Grid = "W,W,O|O,O,W" };
			var changed = await f.Service.SavePatternAsync(edit, Admin);
			changed.Value.Version.Should().Be(2);
			f.Published.Should().Contain(e => e.Change == RotationWorkflowChanges.PatternChanged && e.PatternVersion == 2);
			f.Shift.Days.Select(d => d.Day).Should().Contain(f.Today.AddDays(1), "A now works two days in three");
			f.Shift.Days.Select(d => d.Day).Should().NotContain(f.Today.AddDays(2));
		}
	}
}

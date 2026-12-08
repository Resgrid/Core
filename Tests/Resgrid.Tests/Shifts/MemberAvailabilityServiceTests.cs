using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using FluentAssertions;
using Moq;
using NUnit.Framework;
using Resgrid.Model;
using Resgrid.Model.Availability;
using Resgrid.Model.Events;
using Resgrid.Model.Providers;
using Resgrid.Model.Repositories;
using Resgrid.Model.Repositories.Queries;
using Resgrid.Model.Roster;
using Resgrid.Model.Services;
using Resgrid.Services;

namespace Resgrid.Tests.Shifts
{
	/// <summary>
	/// Shifts SM4 availability service (shifts plan §4.3, §4.6, SF-35): members keep their own windows; department admins and the group
	/// admins of a member's groups keep theirs (audited); every write raises AvailabilityChanged; labor classes are department-admin only
	/// (audited); Staffing Schedules convert into rows and are turned off; the staffing pass writes a window's level once; segment adjustments
	/// follow the shift-day management scope; nothing works while the flag is off.
	/// </summary>
	[TestFixture]
	public class MemberAvailabilityServiceTests
	{
		private const int Dept = 7;
		private const int Group = 5;
		private const string Admin = "admin";
		private const string Member = "member";
		private const string GroupAdmin = "gadmin";
		private const string Outsider = "outsider";
		private const string Gone = "gone";

		private sealed class Fixture
		{
			public readonly List<MemberAvailability> Windows = new List<MemberAvailability>();
			public readonly List<MemberLaborClass> LaborClasses = new List<MemberLaborClass>();
			public readonly List<ShiftSegmentAdjustment> Adjustments = new List<ShiftSegmentAdjustment>();
			public readonly List<ScheduledTask> Tasks = new List<ScheduledTask>();
			public readonly List<AvailabilityWorkflowEvent> Published = new List<AvailabilityWorkflowEvent>();
			public readonly List<AuditEvent> Audits = new List<AuditEvent>();
			public readonly List<(string UserId, int Level)> StaffingWritten = new List<(string, int)>();
			public readonly List<UserState> States = new List<UserState>();
			public readonly Dictionary<string, ShiftManagementScope> Scopes = new Dictionary<string, ShiftManagementScope>(StringComparer.OrdinalIgnoreCase);
			public readonly Department Department = new Department { DepartmentId = Dept, ManagingUserId = Admin, TimeZone = "UTC" };
			public readonly Mock<IRosterService> Roster = new Mock<IRosterService>();
			public readonly Mock<IScheduledTasksService> ScheduledTasks = new Mock<IScheduledTasksService>();
			public readonly Mock<IUserStateService> UserStates = new Mock<IUserStateService>();
			public readonly Mock<IUnitOfWork> UnitOfWork = new Mock<IUnitOfWork>();
			public readonly Mock<IMemberAvailabilitiesRepository> WindowsRepository;
			public readonly MemberAvailabilityService Service;
			public ShiftDaySchedule Schedule;
			public bool Enabled = true;
			/// <summary>The staffing save throws after its insert (a refused protected write).</summary>
			public bool FailAfterStaffingSave;
			/// <summary>Runs right after the pass reads the department's latest staffings.</summary>
			public Action AfterLatestStatesRead;

			public Fixture()
			{
				var members = new List<DepartmentMember>
				{
					new DepartmentMember { DepartmentId = Dept, UserId = Admin, IsAdmin = true },
					new DepartmentMember { DepartmentId = Dept, UserId = Member },
					new DepartmentMember { DepartmentId = Dept, UserId = GroupAdmin },
					new DepartmentMember { DepartmentId = Dept, UserId = Outsider },
					new DepartmentMember { DepartmentId = Dept, UserId = Gone, IsDeleted = true }
				};

				var windows = WindowsRepository = Wire(new Mock<IMemberAvailabilitiesRepository>(), Windows, (w, id) => w.MemberAvailabilityId = id);
				windows.Setup(r => r.GetForUserAsync(Dept, It.IsAny<string>())).ReturnsAsync((int _, string user) => Windows.Where(w => w.UserId == user && !w.IsDeleted).ToList());
				windows.Setup(r => r.GetForDepartmentAsync(Dept, It.IsAny<DateTime>(), It.IsAny<DateTime>())).ReturnsAsync(() => Windows.Where(w => !w.IsDeleted).ToList());
				windows.Setup(r => r.GetByIdForDepartmentAsync(Dept, It.IsAny<int>())).ReturnsAsync((int _, int id) => Windows.FirstOrDefault(w => w.MemberAvailabilityId == id));
				windows.Setup(r => r.GetWithStaffingLevelAsync(It.IsAny<CancellationToken>())).ReturnsAsync(() => Windows.Where(w => !w.IsDeleted && w.StaffingLevel.HasValue).ToList());

				var laborClasses = Wire(new Mock<IMemberLaborClassesRepository>(), LaborClasses, (c, id) => c.MemberLaborClassId = id);
				laborClasses.Setup(r => r.GetForDepartmentAsync(Dept)).ReturnsAsync(() => LaborClasses.ToList());
				laborClasses.Setup(r => r.GetForUserAsync(Dept, It.IsAny<string>())).ReturnsAsync((int _, string user) => LaborClasses.Where(c => c.UserId == user).ToList());
				laborClasses.Setup(r => r.GetByIdForDepartmentAsync(Dept, It.IsAny<int>())).ReturnsAsync((int _, int id) => LaborClasses.FirstOrDefault(c => c.MemberLaborClassId == id));

				var adjustments = Wire(new Mock<IShiftSegmentAdjustmentsRepository>(), Adjustments, (a, id) => a.ShiftSegmentAdjustmentId = id);
				adjustments.Setup(r => r.GetForShiftDaysAsync(Dept, It.IsAny<IEnumerable<int>>()))
					.ReturnsAsync((int _, IEnumerable<int> ids) => Adjustments.Where(a => ids.Contains(a.ShiftDayId)).ToList());
				adjustments.Setup(r => r.GetByIdForDepartmentAsync(Dept, It.IsAny<int>())).ReturnsAsync((int _, int id) => Adjustments.FirstOrDefault(a => a.ShiftSegmentAdjustmentId == id));

				var departments = new Mock<IDepartmentsService>();
				departments.Setup(d => d.GetDepartmentMemberAsync(It.IsAny<string>(), Dept, false))
					.ReturnsAsync((string user, int _, bool __) => members.FirstOrDefault(m => m.UserId == user));
				departments.Setup(d => d.GetDepartmentByIdAsync(Dept, false)).ReturnsAsync(Department);
				departments.Setup(d => d.GetAllMembersForDepartmentIncludingDeletedAsync(Dept)).ReturnsAsync(members);
				departments.Setup(d => d.GetActiveMemberUserIdsAsync(Dept))
					.ReturnsAsync(() => new HashSet<string>(members.Where(m => !m.IsDeleted).Select(m => m.UserId)));

				var groups = new Mock<IDepartmentGroupsService>();
				groups.Setup(g => g.GetAllGroupAdminsByDepartmentIdAsync(Dept))
					.ReturnsAsync(new List<DepartmentGroupMember> { new DepartmentGroupMember { DepartmentId = Dept, DepartmentGroupId = Group, UserId = GroupAdmin, IsAdmin = true } });
				groups.Setup(g => g.GetAllMembersForGroupAsync(Group)).ReturnsAsync(new List<DepartmentGroupMember>
				{
					new DepartmentGroupMember { DepartmentId = Dept, DepartmentGroupId = Group, UserId = GroupAdmin, IsAdmin = true },
					new DepartmentGroupMember { DepartmentId = Dept, DepartmentGroupId = Group, UserId = Member }
				});

				var settings = new Mock<IDepartmentSettingsService>();
				settings.Setup(s => s.GetDepartmentModuleSettingsAsync(Dept, It.IsAny<bool>())).ReturnsAsync(new DepartmentModuleSettings());
				var flags = new Mock<IFeatureToggleService>();
				flags.Setup(f => f.IsEnabledAsync(FeatureFlagKeys.ShiftsAvailability, Dept, true, It.IsAny<IDictionary<string, string>>())).ReturnsAsync(() => Enabled);
				var customStates = new Mock<ICustomStateService>();
				customStates.Setup(c => c.GetActiveStaffingLevelsForDepartmentAsync(Dept)).ReturnsAsync((CustomState)null);
				var locks = new Mock<IDepartmentLockService>();
				locks.Setup(l => l.IsDepartmentLockedAsync(Dept)).ReturnsAsync(false);

				var events = new Mock<IEventAggregator>();
				events.Setup(e => e.SendMessage(It.IsAny<AvailabilityWorkflowEvent>())).Callback((AvailabilityWorkflowEvent e) => Published.Add(e));
				events.Setup(e => e.SendMessage(It.IsAny<AuditEvent>())).Callback((AuditEvent e) => Audits.Add(e));

				var userStates = UserStates;
				userStates.Setup(u => u.CreateUserStateAsync(It.IsAny<UserState>(), true, It.IsAny<CancellationToken>()))
					.ReturnsAsync((UserState state, bool _, CancellationToken __) =>
					{
						state.UserStateId = States.Count == 0 ? 1 : States.Max(s => s.UserStateId) + 1;
						StaffingWritten.Add((state.UserId, state.State));
						States.Add(state);
						if (FailAfterStaffingSave)
							throw new InvalidOperationException("Protected write blocked");
						return state;
					});
				userStates.Setup(u => u.GetLatestStatesForDepartmentAsync(Dept, true)).ReturnsAsync(() =>
				{
					var read = States.ToList();
					AfterLatestStatesRead?.Invoke();
					return read;
				});
				userStates.Setup(u => u.GetLastUserStateByUserIdAsync(It.IsAny<string>()))
					.ReturnsAsync((string user) => States.Where(s => s.UserId == user).OrderBy(s => s.UserStateId).LastOrDefault());

				ScheduledTasks.Setup(s => s.GetScheduledTasksByUserTypeAsync(It.IsAny<string>(), (int)TaskTypes.UserStaffingLevel))
					.ReturnsAsync((string user, int _) => Tasks.Where(t => t.UserId == user).ToList());
				ScheduledTasks.Setup(s => s.DisabledScheduledTaskByIdAsync(It.IsAny<int>(), It.IsAny<CancellationToken>()))
					.ReturnsAsync((int id, CancellationToken _) =>
					{
						var task = Tasks.First(t => t.ScheduledTaskId == id);
						task.Active = false;
						return task;
					});

				var authorization = new Mock<IAuthorizationService>();
				authorization.Setup(a => a.GetShiftManagementScopeAsync(It.IsAny<string>(), Dept))
					.ReturnsAsync((string user, int _) => Scopes.TryGetValue(user, out var scope) ? scope : ShiftManagementScope.None());
				Scopes[Admin] = new ShiftManagementScope { AllGroups = true };
				Scopes[GroupAdmin] = new ShiftManagementScope { GroupIds = new HashSet<int> { Group } };

				Roster.Setup(r => r.GetScheduleForDayAsync(It.IsAny<int>(), It.IsAny<RosterChecks>(), It.IsAny<CancellationToken>()))
					.ReturnsAsync((int id, RosterChecks _, CancellationToken __) => Schedule != null && Schedule.Day.ShiftDayId == id ? Schedule : null);
				Roster.Setup(r => r.InvalidateAsync(Dept)).Returns(Task.CompletedTask);

				Service = new MemberAvailabilityService(windows.Object, laborClasses.Object, adjustments.Object, departments.Object, groups.Object, settings.Object,
					flags.Object, customStates.Object, locks.Object, events.Object, new Lazy<IUserStateService>(() => userStates.Object),
					new Lazy<IScheduledTasksService>(() => ScheduledTasks.Object), new Lazy<IAuthorizationService>(() => authorization.Object),
					new Lazy<IRosterService>(() => Roster.Object), UnitOfWork.Object);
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

			public static MemberAvailability Weekly(string user, int kind = (int)MemberAvailabilityKinds.Available, int? response = null, int? level = null) => new MemberAvailability
			{
				DepartmentId = Dept, UserId = user, Kind = kind, DaysOfWeek = 2 | 8, StartMinuteOfDay = 480, DurationMinutes = 540, ResponseMinutes = response, StaffingLevel = level
			};

			/// <summary>Shift 40 (groups 5 and 6) day 400 (07:00 to 07:00 next day), Member in group 5 and Outsider with no group.</summary>
			public void ShiftDay(DateTime dayStartUtc)
			{
				var shift = new Shift { ShiftId = 40, DepartmentId = Dept, Name = "A", Groups = new List<ShiftGroup> { new ShiftGroup { DepartmentGroupId = Group }, new ShiftGroup { DepartmentGroupId = Group + 1 } } };
				Schedule = new ShiftDaySchedule
				{
					Shift = shift,
					Day = new ShiftDay { ShiftDayId = 400, ShiftId = 40, Day = dayStartUtc.Date },
					StartsOnUtc = dayStartUtc,
					EndsOnUtc = dayStartUtc.AddDays(1),
					Roster = new List<ShiftDayRosterEntry>
					{
						new ShiftDayRosterEntry { UserId = Member, DepartmentGroupId = Group },
						new ShiftDayRosterEntry { UserId = Outsider }
					}
				};
			}
		}

		[Test]
		public async Task A_member_keeps_their_own_windows_and_every_write_raises_the_event()
		{
			var f = new Fixture();

			var saved = await f.Service.SaveMyAvailabilityAsync(Fixture.Weekly(Member, (int)MemberAvailabilityKinds.Standby, 15), Member);

			saved.Succeeded.Should().BeTrue();
			saved.Value.Source.Should().Be((int)MemberAvailabilitySources.Member);
			saved.Value.CreatedByUserId.Should().Be(Member);
			(await f.Service.GetMyAvailabilityAsync(Dept, Member)).Should().ContainSingle();
			f.Published.Should().ContainSingle(e => e.Action == "Added" && e.ChangedBy == "Member" && e.MemberUserId == Member && e.IsRecurring && e.ResponseMinutes == 15);
			f.Audits.Should().BeEmpty("a member's own changes are not supervisor changes");

			var change = Fixture.Weekly(Member);
			change.MemberAvailabilityId = saved.Value.MemberAvailabilityId;
			(await f.Service.SaveMyAvailabilityAsync(change, Member)).Value.Kind.Should().Be((int)MemberAvailabilityKinds.Available);
			f.Windows.Single().ResponseMinutes.Should().BeNull();

			(await f.Service.DeleteMyAvailabilityAsync(Dept, saved.Value.MemberAvailabilityId, Member)).Succeeded.Should().BeTrue();
			f.Windows.Single().IsDeleted.Should().BeTrue("windows are soft deleted");
			f.Published.Select(e => e.Action).Should().Equal("Added", "Changed", "Removed");
		}

		[Test]
		public async Task Windows_are_validated()
		{
			var f = new Fixture();
			async Task<AvailabilityErrors> Save(Action<MemberAvailability> change)
			{
				var window = Fixture.Weekly(Member);
				change(window);
				return (await f.Service.SaveMyAvailabilityAsync(window, Member)).Error;
			}

			(await Save(w => w.DaysOfWeek = 200)).Should().Be(AvailabilityErrors.InvalidDays);
			(await Save(w => w.StartMinuteOfDay = 1440)).Should().Be(AvailabilityErrors.InvalidStartMinute);
			(await Save(w => w.DurationMinutes = 10)).Should().Be(AvailabilityErrors.InvalidDuration);
			(await Save(w => w.ResponseMinutes = 5)).Should().Be(AvailabilityErrors.ResponseNotStandby);
			(await Save(w => { w.Kind = (int)MemberAvailabilityKinds.Standby; w.ResponseMinutes = 2000; })).Should().Be(AvailabilityErrors.InvalidResponseMinutes);
			(await Save(w => w.StaffingLevel = 99)).Should().Be(AvailabilityErrors.InvalidStaffingLevel);
			(await Save(w => w.StaffingLevel = (int)UserStateTypes.Committed)).Should().Be(AvailabilityErrors.None);
			(await Save(w => { w.DaysOfWeek = 0; w.StartsOnUtc = DateTime.UtcNow; w.EndsOnUtc = DateTime.UtcNow.AddMinutes(-1); })).Should().Be(AvailabilityErrors.InvalidWindow);
			f.Windows.Should().ContainSingle();
		}

		[Test]
		public async Task Supervisors_keep_their_members_windows_and_are_audited()
		{
			var f = new Fixture();

			(await f.Service.SaveMemberAvailabilityAsync(Fixture.Weekly(Member), Outsider)).Error.Should().Be(AvailabilityErrors.NotAllowed);
			(await f.Service.GetMemberAvailabilityAsync(Dept, Member, Outsider)).Error.Should().Be(AvailabilityErrors.NotAllowed);
			(await f.Service.SaveMemberAvailabilityAsync(Fixture.Weekly(Outsider), GroupAdmin)).Error.Should().Be(AvailabilityErrors.NotAllowed, "not in the group admin's group");
			(await f.Service.SaveMemberAvailabilityAsync(Fixture.Weekly(Gone), Admin)).Error.Should().Be(AvailabilityErrors.NotAllowed, "not a current member");

			var byGroupAdmin = await f.Service.SaveMemberAvailabilityAsync(Fixture.Weekly(Member), GroupAdmin);
			byGroupAdmin.Succeeded.Should().BeTrue();
			byGroupAdmin.Value.Source.Should().Be((int)MemberAvailabilitySources.Supervisor);
			f.Audits.Should().ContainSingle(a => a.Type == AuditLogTypes.AvailabilitySetBySupervisor && a.UserId == GroupAdmin && a.Before == null &&
				a.After.Contains("\"MemberAvailabilityId\":" + byGroupAdmin.Value.MemberAvailabilityId));
			f.Published.Should().ContainSingle(e => e.ChangedBy == "Supervisor" && e.ActorUserId == GroupAdmin && e.MemberUserId == Member);

			(await f.Service.SaveMemberAvailabilityAsync(Fixture.Weekly(Outsider), Admin)).Succeeded.Should().BeTrue("department admins supervise everyone");
			(await f.Service.GetMemberAvailabilityAsync(Dept, Member, GroupAdmin)).Value.Should().ContainSingle();

			// A member cannot delete someone else's window through their own list, and an outsider cannot as a supervisor.
			(await f.Service.DeleteMyAvailabilityAsync(Dept, byGroupAdmin.Value.MemberAvailabilityId, Outsider)).Error.Should().Be(AvailabilityErrors.NotFound);
			(await f.Service.DeleteMemberAvailabilityAsync(Dept, byGroupAdmin.Value.MemberAvailabilityId, Outsider, Member)).Error.Should().Be(AvailabilityErrors.NotAllowed);
			// The window must be the member the request names.
			(await f.Service.DeleteMemberAvailabilityAsync(Dept, byGroupAdmin.Value.MemberAvailabilityId, Admin, Outsider)).Error.Should().Be(AvailabilityErrors.NotFound);
			f.Windows.Single(w => w.MemberAvailabilityId == byGroupAdmin.Value.MemberAvailabilityId).IsDeleted.Should().BeFalse();
			(await f.Service.DeleteMemberAvailabilityAsync(Dept, byGroupAdmin.Value.MemberAvailabilityId, GroupAdmin, Member)).Succeeded.Should().BeTrue();
			f.Audits.Should().HaveCount(3);
		}

		[Test]
		public async Task Nothing_works_while_the_flag_is_off()
		{
			var f = new Fixture { Enabled = false };

			(await f.Service.IsEnabledAsync(Dept)).Should().BeFalse();
			(await f.Service.SaveMyAvailabilityAsync(Fixture.Weekly(Member), Member)).Error.Should().Be(AvailabilityErrors.Disabled);
			(await f.Service.GetMyAvailabilityAsync(Dept, Member)).Should().BeEmpty();
			(await f.Service.GetTeamAvailabilityAsync(Dept, Admin, new DateTime(2026, 3, 1), new DateTime(2026, 3, 2))).Error.Should().Be(AvailabilityErrors.Disabled);
			(await f.Service.SaveLaborClassAsync(new MemberLaborClass { DepartmentId = Dept, UserId = Member }, Admin)).Error.Should().Be(AvailabilityErrors.Disabled);
			(await f.Service.ConvertStaffingSchedulesAsync(Dept, Member, Member)).Error.Should().Be(AvailabilityErrors.Disabled);
			(await f.Service.GetAvailableForAsync(Dept, DateTime.UtcNow, DateTime.UtcNow.AddHours(1))).Should().BeEmpty();
			(await f.Service.GetAccessAsync(Dept, Admin)).CanSupervise.Should().BeFalse();
			f.LaborClasses.Add(new MemberLaborClass { MemberLaborClassId = 1, DepartmentId = Dept, UserId = Member, ClassKind = (int)MemberLaborClassKinds.PerDiem });
			(await f.Service.GetLaborClassesAsync(Dept)).Should().BeEmpty("labor class reads are off with the rest of availability");
			(await f.Service.GetLaborClassesOnAsync(Dept, new DateTime(2026, 3, 1))).Should().BeEmpty();
			f.Windows.Should().BeEmpty();
			f.Published.Should().BeEmpty();
		}

		[Test]
		public async Task A_former_member_reads_no_windows_of_their_own()
		{
			var f = new Fixture();
			f.Windows.Add(new MemberAvailability { MemberAvailabilityId = 1, DepartmentId = Dept, UserId = Gone, Kind = 0, DaysOfWeek = 2, StartMinuteOfDay = 480, DurationMinutes = 60 });
			f.Windows.Add(new MemberAvailability { MemberAvailabilityId = 2, DepartmentId = Dept, UserId = Member, Kind = 0, DaysOfWeek = 2, StartMinuteOfDay = 480, DurationMinutes = 60 });

			(await f.Service.GetMyAvailabilityAsync(Dept, Gone)).Should().BeEmpty();
			(await f.Service.GetMyAvailabilityAsync(Dept, Member)).Should().ContainSingle();
		}

		[Test]
		public async Task The_team_view_is_for_supervisors_and_shows_only_their_members()
		{
			var f = new Fixture();
			await f.Service.SaveMyAvailabilityAsync(Fixture.Weekly(Member), Member);
			await f.Service.SaveMyAvailabilityAsync(Fixture.Weekly(Outsider, (int)MemberAvailabilityKinds.Standby, 10), Outsider);
			// 2026-03-02 is a Monday: both weekly windows (Monday and Wednesday) are on it.
			var monday = new DateTime(2026, 3, 2);

			(await f.Service.GetTeamAvailabilityAsync(Dept, Member, monday, monday)).Error.Should().Be(AvailabilityErrors.NotAllowed);
			(await f.Service.GetTeamAvailabilityAsync(Dept, Admin, monday, monday.AddDays(62))).Error.Should().Be(AvailabilityErrors.InvalidRange);
			(await f.Service.GetTeamAvailabilityAsync(Dept, Admin, DateTime.MaxValue.Date.AddDays(-1), DateTime.MaxValue))
				.Error.Should().Be(AvailabilityErrors.InvalidRange, "the last representable day has no midnight after it");

			var group = (await f.Service.GetTeamAvailabilityAsync(Dept, GroupAdmin, monday, monday)).Value.Single();
			group.Windows.Select(w => w.UserId).Should().Equal(Member);
			group.Counts[(int)MemberAvailabilityKinds.Standby].Should().Be(0);

			var all = (await f.Service.GetTeamAvailabilityAsync(Dept, Admin, monday, monday.AddDays(6))).Value;
			all.Should().HaveCount(7);
			all[0].Counts[(int)MemberAvailabilityKinds.Available].Should().Be(1);
			all[0].Counts[(int)MemberAvailabilityKinds.Standby].Should().Be(1);
			all[1].Windows.Should().BeEmpty();

			var usage = await f.Service.GetUsageAsync(Dept);
			usage.MembersWithWindows.Should().Be(2);
			usage.MembersWithStandby.Should().Be(1);
		}

		[Test]
		public async Task Labor_classes_are_for_department_admins_and_audited()
		{
			var f = new Fixture();

			(await f.Service.SaveLaborClassAsync(new MemberLaborClass { DepartmentId = Dept, UserId = Member, ClassKind = 0 }, GroupAdmin)).Error.Should().Be(AvailabilityErrors.NotAllowed);
			(await f.Service.SaveLaborClassAsync(new MemberLaborClass { DepartmentId = Dept, UserId = Member, ClassKind = (int)MemberLaborClassKinds.Custom }, Admin))
				.Error.Should().Be(AvailabilityErrors.InvalidCustomName);
			(await f.Service.SaveLaborClassAsync(new MemberLaborClass { DepartmentId = Dept, UserId = Gone, ClassKind = 0 }, Admin)).Error.Should().Be(AvailabilityErrors.NotAMember);

			var saved = await f.Service.SaveLaborClassAsync(new MemberLaborClass
			{
				DepartmentId = Dept, UserId = Member, ClassKind = (int)MemberLaborClassKinds.PerDiem, EffectiveFrom = new DateTime(2026, 1, 1), EffectiveTo = new DateTime(2026, 6, 30)
			}, Admin);
			saved.Succeeded.Should().BeTrue();
			f.Audits.Should().ContainSingle(a => a.Type == AuditLogTypes.MemberLaborClassChanged && a.After.Contains("\"MemberLaborClassId\":1"));

			(await f.Service.GetLaborClassesOnAsync(Dept, new DateTime(2026, 3, 1))).Should().ContainSingle();
			(await f.Service.GetLaborClassesOnAsync(Dept, new DateTime(2026, 7, 1))).Should().BeEmpty();

			(await f.Service.DeleteLaborClassAsync(Dept, saved.Value.MemberLaborClassId, Member)).Error.Should().Be(AvailabilityErrors.NotAllowed);
			(await f.Service.DeleteLaborClassAsync(Dept, saved.Value.MemberLaborClassId, Admin)).Succeeded.Should().BeTrue();
			f.LaborClasses.Should().BeEmpty();
			f.Audits.Should().HaveCount(2);
			f.Audits[1].After.Should().BeNull();
		}

		[Test]
		public async Task Staffing_schedules_convert_into_rows_and_are_turned_off_not_deleted()
		{
			var f = new Fixture();
			f.Tasks.Add(new ScheduledTask
			{
				ScheduledTaskId = 31, DepartmentId = Dept, UserId = Member, Active = true, TaskType = (int)TaskTypes.UserStaffingLevel, ScheduleType = (int)ScheduleTypes.Weekly,
				Monday = true, Time = "07:00", Data = ((int)UserStateTypes.Available).ToString()
			});
			f.Tasks.Add(new ScheduledTask
			{
				ScheduledTaskId = 32, DepartmentId = Dept, UserId = Member, Active = true, TaskType = (int)TaskTypes.UserStaffingLevel, ScheduleType = (int)ScheduleTypes.Weekly,
				Monday = true, Time = "19:00", Data = ((int)UserStateTypes.Unavailable).ToString()
			});

			(await f.Service.GetStaffingSchedulesAsync(Dept, Member)).Should().HaveCount(2);
			(await f.Service.ConvertStaffingSchedulesAsync(Dept, Member, GroupAdmin)).Error.Should().Be(AvailabilityErrors.NotAllowed, "only the member or a department admin converts");
			(await f.Service.ConvertStaffingSchedulesAsync(Dept, Outsider, Outsider)).Error.Should().Be(AvailabilityErrors.NothingToConvert);

			var converted = await f.Service.ConvertStaffingSchedulesAsync(Dept, Member, Member);

			converted.Succeeded.Should().BeTrue();
			converted.Value.Should().HaveCount(2);
			f.Windows.Should().OnlyContain(w => w.Source == (int)MemberAvailabilitySources.Converted && w.UserId == Member && w.CreatedByUserId == Member);
			f.Windows.Single(w => w.ScheduledTaskId == 31).Kind.Should().Be((int)MemberAvailabilityKinds.Available);
			f.Windows.Single(w => w.ScheduledTaskId == 32).Kind.Should().Be((int)MemberAvailabilityKinds.Unavailable);
			f.Tasks.Should().OnlyContain(t => !t.Active);
			f.ScheduledTasks.Verify(s => s.DisabledScheduledTaskByIdAsync(It.IsAny<int>(), It.IsAny<CancellationToken>()), Times.Exactly(2));
			f.UnitOfWork.Verify(u => u.CommitChanges(), Times.Once, "the rows and the deactivations commit together");
			f.UnitOfWork.Verify(u => u.DiscardChanges(), Times.Never);
			f.ScheduledTasks.Verify(s => s.InvalidateScheduledTasksCache(), Times.Once);
			f.Published.Should().HaveCount(2).And.OnlyContain(e => e.ChangedBy == "Converted" && e.Action == "Added");
			f.Audits.Should().BeEmpty();
			(await f.Service.GetUsageAsync(Dept)).ConvertedWindows.Should().Be(2);
			(await f.Service.ConvertStaffingSchedulesAsync(Dept, Member, Member)).Error.Should().Be(AvailabilityErrors.NothingToConvert);
		}

		[Test]
		public async Task A_department_admin_converting_for_a_member_is_audited()
		{
			var f = new Fixture();
			f.Tasks.Add(new ScheduledTask
			{
				ScheduledTaskId = 31, DepartmentId = Dept, UserId = Member, Active = true, TaskType = (int)TaskTypes.UserStaffingLevel, ScheduleType = (int)ScheduleTypes.Weekly,
				Friday = true, Time = "08:00", Data = "0"
			});

			(await f.Service.ConvertStaffingSchedulesAsync(Dept, Member, Admin)).Succeeded.Should().BeTrue();

			f.Audits.Should().ContainSingle(a => a.Type == AuditLogTypes.AvailabilitySetBySupervisor && a.UserId == Admin);
		}

		[Test]
		public async Task The_staffing_pass_writes_a_windows_level_once()
		{
			var f = new Fixture();
			var now = DateTime.UtcNow;
			var start = now.AddMinutes(2);
			f.Windows.Add(new MemberAvailability
			{
				MemberAvailabilityId = 1, DepartmentId = Dept, UserId = Member, Kind = 0, DaysOfWeek = 0, StartsOnUtc = start, EndsOnUtc = start.AddHours(2),
				StaffingLevel = (int)UserStateTypes.Committed
			});
			f.Windows.Add(new MemberAvailability
			{
				MemberAvailabilityId = 2, DepartmentId = Dept, UserId = Gone, Kind = 0, DaysOfWeek = 0, StartsOnUtc = start, EndsOnUtc = start.AddHours(2), StaffingLevel = 0
			});
			f.Windows.Add(new MemberAvailability
			{
				MemberAvailabilityId = 3, DepartmentId = Dept, UserId = Outsider, Kind = 0, DaysOfWeek = 0, StartsOnUtc = now.AddHours(3), EndsOnUtc = now.AddHours(5), StaffingLevel = 0
			});

			(await f.Service.ApplyStaffingLevelsAsync(now)).Should().Be(1);
			f.StaffingWritten.Should().Equal((Member, (int)UserStateTypes.Committed));

			(await f.Service.ApplyStaffingLevelsAsync(now.AddMinutes(5))).Should().Be(0, "the level was written already");

			f.Enabled = false;
			f.States.Clear();
			(await f.Service.ApplyStaffingLevelsAsync(now)).Should().Be(0, "the flag is off");
		}

		[Test]
		public async Task Segment_adjustments_follow_the_shift_day_scope()
		{
			var f = new Fixture();
			var dayStart = new DateTime(2026, 3, 2, 7, 0, 0, DateTimeKind.Utc);
			f.ShiftDay(dayStart);

			var day = (await f.Service.GetSegmentDayAsync(Dept, 400, GroupAdmin)).Value;
			day.Members.Single(m => m.UserId == Member).CanAdjust.Should().BeTrue();
			day.Members.Single(m => m.UserId == Outsider).CanAdjust.Should().BeFalse("a slot with no group needs the whole shift");

			ShiftSegmentAdjustment Holdover(string user, int hours) => new ShiftSegmentAdjustment
			{
				DepartmentId = Dept, ShiftDayId = 400, UserId = user, Kind = (int)ShiftSegmentAdjustmentKinds.Holdover, EndsOnUtc = dayStart.AddDays(1).AddHours(hours)
			};

			(await f.Service.SaveSegmentAdjustmentAsync(Holdover(Member, 2), Member)).Error.Should().Be(AvailabilityErrors.NotAllowed);
			(await f.Service.SaveSegmentAdjustmentAsync(Holdover(Outsider, 2), GroupAdmin)).Error.Should().Be(AvailabilityErrors.NotAllowed);
			(await f.Service.SaveSegmentAdjustmentAsync(Holdover(Admin, 2), Admin)).Error.Should().Be(AvailabilityErrors.NotOnShiftDay);
			(await f.Service.SaveSegmentAdjustmentAsync(Holdover(Member, 25), GroupAdmin)).Error.Should().Be(AvailabilityErrors.SegmentTooLong);

			var saved = await f.Service.SaveSegmentAdjustmentAsync(Holdover(Member, 2), GroupAdmin);
			saved.Succeeded.Should().BeTrue();
			saved.Value.StartsOnUtc.Should().Be(dayStart.AddDays(1), "a holdover starts when the day ends");
			saved.Value.ShiftId.Should().Be(40);
			f.Audits.Should().ContainSingle(a => a.Type == AuditLogTypes.ShiftSegmentAdjusted && a.After.Contains("\"ShiftSegmentAdjustmentId\":1"));
			f.Roster.Verify(r => r.InvalidateAsync(Dept), Times.Once);

			// Saving the same kind again changes the one row.
			(await f.Service.SaveSegmentAdjustmentAsync(Holdover(Member, 3), GroupAdmin)).Value.ShiftSegmentAdjustmentId.Should().Be(1);
			f.Adjustments.Should().ContainSingle().Which.EndsOnUtc.Should().Be(dayStart.AddDays(1).AddHours(3));

			var partial = new ShiftSegmentAdjustment
			{
				DepartmentId = Dept, ShiftDayId = 400, UserId = Outsider, Kind = (int)ShiftSegmentAdjustmentKinds.Partial, StartsOnUtc = dayStart, EndsOnUtc = dayStart.AddHours(12)
			};
			(await f.Service.SaveSegmentAdjustmentAsync(partial, Admin)).Succeeded.Should().BeTrue();

			(await f.Service.DeleteSegmentAdjustmentAsync(Dept, 1, Outsider)).Error.Should().Be(AvailabilityErrors.NotAllowed);
			(await f.Service.DeleteSegmentAdjustmentAsync(Dept, 1, GroupAdmin)).Succeeded.Should().BeTrue();
			f.Adjustments.Single(a => a.ShiftSegmentAdjustmentId == 1).IsDeleted.Should().BeTrue();
			(await f.Service.GetSegmentDayAsync(Dept, 400, Admin)).Value.Adjustments.Should().ContainSingle(a => a.UserId == Outsider);
		}

		private static ScheduledTask StaffingTask(int id, string time, int level) => new ScheduledTask
		{
			ScheduledTaskId = id, DepartmentId = Dept, UserId = Member, Active = true, TaskType = (int)TaskTypes.UserStaffingLevel, ScheduleType = (int)ScheduleTypes.Weekly,
			Monday = true, Time = time, Data = level.ToString()
		};

		[Test]
		public async Task A_conversion_that_fails_part_way_leaves_the_schedules_running_and_no_rows()
		{
			var f = new Fixture();
			f.Tasks.Add(StaffingTask(31, "07:00", (int)UserStateTypes.Available));
			f.Tasks.Add(StaffingTask(32, "19:00", (int)UserStateTypes.Unavailable));
			f.ScheduledTasks.Setup(s => s.DisabledScheduledTaskByIdAsync(32, It.IsAny<CancellationToken>())).ThrowsAsync(new InvalidOperationException("down"));

			Func<Task> convert = () => f.Service.ConvertStaffingSchedulesAsync(Dept, Member, Admin);

			await convert.Should().ThrowAsync<InvalidOperationException>("a conversion is never reported done while a schedule still runs");
			f.UnitOfWork.Verify(u => u.DiscardChanges(), Times.Once, "the rows and the first deactivation roll back");
			f.UnitOfWork.Verify(u => u.CommitChanges(), Times.Never);
			f.Published.Should().BeEmpty("nothing is announced for a rolled-back conversion");
			f.Audits.Should().BeEmpty();
		}

		[Test]
		public async Task A_conversion_whose_row_cannot_be_written_turns_nothing_off()
		{
			var f = new Fixture();
			f.Tasks.Add(StaffingTask(31, "07:00", (int)UserStateTypes.Available));
			f.WindowsRepository.Setup(r => r.InsertAsync(It.IsAny<MemberAvailability>(), It.IsAny<CancellationToken>(), It.IsAny<bool>()))
				.ThrowsAsync(new InvalidOperationException("down"));

			Func<Task> convert = () => f.Service.ConvertStaffingSchedulesAsync(Dept, Member, Member);

			await convert.Should().ThrowAsync<InvalidOperationException>();
			f.UnitOfWork.Verify(u => u.DiscardChanges(), Times.Once);
			f.ScheduledTasks.Verify(s => s.DisabledScheduledTaskByIdAsync(It.IsAny<int>(), It.IsAny<CancellationToken>()), Times.Never);
			f.Tasks.Should().OnlyContain(t => t.Active);
			f.Published.Should().BeEmpty();
		}

		[Test]
		public async Task A_recurring_window_with_no_effective_date_is_not_caught_up_from_before_it_was_saved()
		{
			var f = new Fixture();
			// Monday 2026-03-02 10:00 UTC: each window starts at 09:00 on Mondays, an hour into the two-hour catch-up.
			var now = new DateTime(2026, 3, 2, 10, 0, 0, DateTimeKind.Utc);
			MemberAvailability Monday(int id, string user, DateTime createdOn, int source = (int)MemberAvailabilitySources.Member, DateTime? effectiveFrom = null) => new MemberAvailability
			{
				MemberAvailabilityId = id, DepartmentId = Dept, UserId = user, Kind = 0, DaysOfWeek = AvailabilityExpander.DaysOf(new[] { DayOfWeek.Monday }),
				StartMinuteOfDay = 9 * 60, DurationMinutes = 8 * 60, StaffingLevel = (int)UserStateTypes.Committed, Source = source, CreatedOn = createdOn, EffectiveFrom = effectiveFrom
			};
			f.Windows.Add(Monday(1, Member, now.AddMinutes(-30)));
			f.Windows.Add(Monday(2, Outsider, now.AddHours(-2)));
			f.Windows.Add(Monday(3, GroupAdmin, now.AddMinutes(-30), (int)MemberAvailabilitySources.Converted));
			f.Windows.Add(Monday(4, Admin, now.AddMinutes(-30), effectiveFrom: now.Date));

			(await f.Service.ApplyStaffingLevelsAsync(now)).Should().Be(3);

			f.StaffingWritten.Select(w => w.UserId).Should().BeEquivalentTo(new[] { Outsider, GroupAdmin, Admin },
				"a window saved after today's start applies from its next start; converted rows and explicit effective dates are caught up");
		}

		[Test]
		public async Task The_staffing_pass_leaves_a_staffing_set_after_its_read_alone()
		{
			var f = new Fixture();
			var now = DateTime.UtcNow;
			f.Windows.Add(new MemberAvailability
			{
				MemberAvailabilityId = 1, DepartmentId = Dept, UserId = Member, Kind = 0, DaysOfWeek = 0, StartsOnUtc = now.AddMinutes(2), EndsOnUtc = now.AddHours(2),
				StaffingLevel = (int)UserStateTypes.Committed
			});
			f.AfterLatestStatesRead = () => f.States.Add(new UserState
			{
				UserStateId = 50, UserId = Member, DepartmentId = Dept, State = (int)UserStateTypes.Unavailable, Timestamp = DateTime.UtcNow
			});

			(await f.Service.ApplyStaffingLevelsAsync(now)).Should().Be(0);

			f.StaffingWritten.Should().BeEmpty("the member's own change came after the pass read their staffing");
		}

		[Test]
		public async Task A_staffing_whose_protected_step_failed_is_protected_and_announced_as_automatic()
		{
			var f = new Fixture { FailAfterStaffingSave = true };
			var now = DateTime.UtcNow;
			f.Windows.Add(new MemberAvailability
			{
				MemberAvailabilityId = 1, DepartmentId = Dept, UserId = Member, Kind = 0, DaysOfWeek = 0, StartsOnUtc = now.AddMinutes(2), EndsOnUtc = now.AddHours(2),
				StaffingLevel = (int)UserStateTypes.Committed
			});

			(await f.Service.ApplyStaffingLevelsAsync(now)).Should().Be(1);

			var saved = f.States.Single().UserStateId;
			f.UserStates.Verify(u => u.ProtectUserStateAsync(Dept, saved, CancellationToken.None), Times.Once);
			f.UserStates.Verify(u => u.AnnounceUserStateAsync(Dept, saved, true), Times.Once);
			f.UserStates.Verify(u => u.AnnounceUserStateAsync(It.IsAny<int>(), It.IsAny<int>()), Times.Never);
		}

		[Test]
		public async Task A_staffing_still_refused_protection_is_not_announced()
		{
			var f = new Fixture { FailAfterStaffingSave = true };
			f.UserStates.Setup(u => u.ProtectUserStateAsync(Dept, It.IsAny<int>(), It.IsAny<CancellationToken>())).ThrowsAsync(new InvalidOperationException("still blocked"));
			var now = DateTime.UtcNow;
			f.Windows.Add(new MemberAvailability
			{
				MemberAvailabilityId = 1, DepartmentId = Dept, UserId = Member, Kind = 0, DaysOfWeek = 0, StartsOnUtc = now.AddMinutes(2), EndsOnUtc = now.AddHours(2),
				StaffingLevel = (int)UserStateTypes.Committed
			});

			(await f.Service.ApplyStaffingLevelsAsync(now)).Should().Be(0);

			f.UserStates.Verify(u => u.AnnounceUserStateAsync(It.IsAny<int>(), It.IsAny<int>(), It.IsAny<bool>()), Times.Never);
		}

		[Test]
		public async Task Segment_adjustments_are_kept_per_slot_and_checked_against_their_own_group()
		{
			var f = new Fixture();
			var dayStart = new DateTime(2026, 3, 2, 7, 0, 0, DateTimeKind.Utc);
			f.ShiftDay(dayStart);
			f.Schedule.Shift.Groups.Add(new ShiftGroup { DepartmentGroupId = Group + 2 });
			f.Schedule.Roster = new List<ShiftDayRosterEntry>
			{
				new ShiftDayRosterEntry { UserId = Member, DepartmentGroupId = Group },
				new ShiftDayRosterEntry { UserId = Member, DepartmentGroupId = Group + 1 }
			};
			ShiftSegmentAdjustment Partial(int? group, int hours, int id = 0) => new ShiftSegmentAdjustment
			{
				ShiftSegmentAdjustmentId = id, DepartmentId = Dept, ShiftDayId = 400, UserId = Member, DepartmentGroupId = group,
				Kind = (int)ShiftSegmentAdjustmentKinds.Partial, StartsOnUtc = dayStart, EndsOnUtc = dayStart.AddHours(hours)
			};

			(await f.Service.SaveSegmentAdjustmentAsync(Partial(Group + 2, 4), Admin)).Error
				.Should().Be(AvailabilityErrors.NotOnShiftDay, "a group of the shift the member has no slot in is not a slot");

			var other = await f.Service.SaveSegmentAdjustmentAsync(Partial(Group + 1, 6), Admin);
			other.Succeeded.Should().BeTrue();

			// The group admin's partial for the member's group 5 slot is its own row, not the group 6 slot's partial changed.
			var mine = await f.Service.SaveSegmentAdjustmentAsync(Partial(Group, 4), GroupAdmin);
			mine.Succeeded.Should().BeTrue();
			mine.Value.ShiftSegmentAdjustmentId.Should().NotBe(other.Value.ShiftSegmentAdjustmentId);
			f.Adjustments.Should().HaveCount(2);

			// Naming the group 6 partial by id, moved to their own group, is refused: the stored adjustment is not theirs to change.
			(await f.Service.SaveSegmentAdjustmentAsync(Partial(Group, 5, other.Value.ShiftSegmentAdjustmentId), GroupAdmin)).Error.Should().Be(AvailabilityErrors.NotFound);
			var stored = f.Adjustments.Single(a => a.ShiftSegmentAdjustmentId == other.Value.ShiftSegmentAdjustmentId);
			stored.DepartmentGroupId.Should().Be(Group + 1);
			stored.EndsOnUtc.Should().Be(dayStart.AddHours(6));

			var day = (await f.Service.GetSegmentDayAsync(Dept, 400, GroupAdmin)).Value;
			day.DeletableAdjustmentIds.Should().BeEquivalentTo(new[] { mine.Value.ShiftSegmentAdjustmentId }, "delete is offered only where the removal is allowed");
			(await f.Service.DeleteSegmentAdjustmentAsync(Dept, other.Value.ShiftSegmentAdjustmentId, GroupAdmin)).Error.Should().Be(AvailabilityErrors.NotAllowed);
			(await f.Service.GetSegmentDayAsync(Dept, 400, Admin)).Value.DeletableAdjustmentIds.Should().HaveCount(2);
		}
	}
}

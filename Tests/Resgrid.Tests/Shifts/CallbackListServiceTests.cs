using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using FluentAssertions;
using Moq;
using Newtonsoft.Json.Linq;
using NUnit.Framework;
using Resgrid.Model;
using Resgrid.Model.Events;
using Resgrid.Model.Hiring;
using Resgrid.Model.Providers;
using Resgrid.Model.Services;
using Resgrid.Model.Vacancies;
using Resgrid.Services;

namespace Resgrid.Tests.Shifts
{
	/// <summary>
	/// Workforce Pro SM6 ranking lists (CallbackListService) over in-memory repositories: the access matrix (not offered, lapsed read-only, no
	/// permission, no seat, admins), list saves with validation and the version check, the membership sync (placements, removals, re-seeds),
	/// manual moves, resets (snapshot first), corrections, the member picklist, replay with the fairness check, the ledger verify and the worker's
	/// scheduled resets.
	/// </summary>
	[TestFixture]
	public class CallbackListServiceTests
	{
		private const int Dept = 7;
		private const int OtherDept = 8;
		private const int Firefighter = 4;
		private const int Officer = 6;
		private const int Station1 = 100;
		private const int ShiftId = 10;
		private const string Admin = "admin";
		private const string Manager = "mgr";
		private const string GroupAdmin = "gadm";
		private const string Plain = "plain";

		private FakeCallbackLists _lists;
		private FakeCallbackListMembers _config;
		private FakeCallbackLedger _ledger;
		private FakeCallbackCheckpoints _checkpoints;
		private FakeCallbackSnapshots _snapshots;
		private FakeVacancies _vacancies;
		private FakeOffers _offers;
		private FakeCampaigns _campaigns;
		private Mock<IWorkforceProAccessService> _access;
		private Mock<IFeatureToggleService> _flags;
		private Mock<IDepartmentsService> _departments;
		private Mock<IDepartmentGroupsService> _groups;
		private Mock<IPersonnelRolesService> _roles;
		private Mock<IPermissionsService> _permissions;
		private Mock<IShiftsService> _shifts;
		private Mock<IEventAggregator> _events;
		private Mock<ICallbackSenioritySource> _seniority;
		private Mock<ICallbackHoursSource> _worked;
		private Mock<IShiftPositionsService> _positions;
		private Mock<IMemberAvailabilityService> _availability;
		private CallbackListService _service;

		private readonly object _gate = new object();
		private WorkforceProSubscriptionStates _state;
		private bool _offered;
		private bool _flagOn;
		private HashSet<string> _seats;
		private Permission _permission;
		private Dictionary<string, DepartmentMember> _members;
		private Dictionary<string, List<PersonnelRole>> _rolesOf;
		private Dictionary<string, DateTime?> _dates;
		private Dictionary<string, (int Position, string Name)> _ranks;
		private List<DepartmentGroupMember> _groupAdmins;
		private List<AuditEvent> _audits;
		private List<CallbackWorkflowEvent> _workflow;
		private int _seniorityReads;

		[SetUp]
		public void SetUp()
		{
			_lists = new FakeCallbackLists();
			_config = new FakeCallbackListMembers();
			_ledger = new FakeCallbackLedger();
			_checkpoints = new FakeCallbackCheckpoints();
			_snapshots = new FakeCallbackSnapshots();
			_vacancies = new FakeVacancies();
			_offers = new FakeOffers();
			_campaigns = new FakeCampaigns();
			_state = WorkforceProSubscriptionStates.Active;
			_offered = true;
			_flagOn = true;
			_seats = new HashSet<string>(StringComparer.OrdinalIgnoreCase) { Admin, Manager, GroupAdmin };
			_permission = null;
			_members = new Dictionary<string, DepartmentMember>(StringComparer.OrdinalIgnoreCase);
			_rolesOf = new Dictionary<string, List<PersonnelRole>>(StringComparer.OrdinalIgnoreCase);
			_dates = new Dictionary<string, DateTime?>(StringComparer.OrdinalIgnoreCase);
			_ranks = new Dictionary<string, (int, string)>(StringComparer.OrdinalIgnoreCase);
			_groupAdmins = new List<DepartmentGroupMember> { new DepartmentGroupMember { DepartmentId = Dept, DepartmentGroupId = Station1, UserId = GroupAdmin, IsAdmin = true } };
			_audits = new List<AuditEvent>();
			_workflow = new List<CallbackWorkflowEvent>();
			_seniorityReads = 0;

			Member(Admin, null, role: 0, isAdmin: true);
			Member(Manager, null, role: Officer);
			Member(GroupAdmin, null, role: 0);
			Member(Plain, null, role: 0);
			Member("ff1", new DateTime(2001, 1, 1));
			Member("ff2", new DateTime(2005, 6, 1));
			Member("ff3", new DateTime(2010, 9, 15));
			Member("ff4", new DateTime(2015, 1, 1));

			_access = new Mock<IWorkforceProAccessService>();
			_access.Setup(a => a.GetAccessAsync(It.IsAny<int>())).ReturnsAsync((int departmentId) => new WorkforceProAccess
			{
				DepartmentId = departmentId, Offered = _offered, State = _state, Packs = 1, PackSize = 10,
				SeatHolderUserIds = new HashSet<string>(_seats, StringComparer.OrdinalIgnoreCase)
			});
			_flags = new Mock<IFeatureToggleService>();
			_flags.Setup(f => f.EvaluateFreshAsync(FeatureFlagKeys.WorkforceHiringAssistant, It.IsAny<int>()))
				.ReturnsAsync(() => new FeatureFlagEvaluation { Key = FeatureFlagKeys.WorkforceHiringAssistant, IsEnabled = _flagOn });

			_departments = new Mock<IDepartmentsService>();
			_departments.Setup(d => d.GetDepartmentMemberAsync(It.IsAny<string>(), It.IsAny<int>(), It.IsAny<bool>())).ReturnsAsync((string userId, int departmentId, bool _) =>
				userId != null && departmentId == Dept && _members.TryGetValue(userId, out var member) ? member : null);
			_departments.Setup(d => d.GetAllMembersForDepartmentAsync(Dept)).ReturnsAsync(() => _members.Values.ToList());
			_departments.Setup(d => d.GetDepartmentByIdAsync(Dept, It.IsAny<bool>()))
				.ReturnsAsync(new Department { DepartmentId = Dept, ManagingUserId = Admin, AdminUsers = new List<string> { Admin }, TimeZone = "UTC" });
			_departments.Setup(d => d.GetAllPersonnelNamesForDepartmentAsync(Dept)).ReturnsAsync(() =>
				_members.Keys.Select(u => new PersonName { UserId = u, FirstName = "Name", LastName = u }).ToList());

			_groups = new Mock<IDepartmentGroupsService>();
			_groups.Setup(g => g.GetAllGroupAdminsByDepartmentIdAsync(Dept)).ReturnsAsync(() => _groupAdmins.ToList());
			_groups.Setup(g => g.GetGroupIdsForAllUsersInDepartmentAsync(Dept)).ReturnsAsync(new Dictionary<string, int> { [GroupAdmin] = Station1 });

			_roles = new Mock<IPersonnelRolesService>();
			_roles.Setup(r => r.GetRolesForUserAsync(It.IsAny<string>(), Dept)).ReturnsAsync((string userId, int _) =>
				_rolesOf.TryGetValue(userId, out var roles) ? roles.ToList() : new List<PersonnelRole>());
			_roles.Setup(r => r.GetAllRolesForUsersInDepartmentAsync(Dept)).ReturnsAsync(() => new Dictionary<string, List<PersonnelRole>>(_rolesOf));

			_permissions = new Mock<IPermissionsService>();
			_permissions.Setup(p => p.GetPermissionByDepartmentTypeAsync(Dept, PermissionTypes.ManageCallbackLists)).ReturnsAsync(() => _permission);

			_shifts = new Mock<IShiftsService>();
			_shifts.Setup(s => s.GetShiftByIdAsync(ShiftId)).ReturnsAsync(new Shift { ShiftId = ShiftId, DepartmentId = Dept, Name = "A Shift" });
			_shifts.Setup(s => s.GetShiftByIdAsync(99)).ReturnsAsync(new Shift { ShiftId = 99, DepartmentId = OtherDept, Name = "Not ours" });
			_shifts.Setup(s => s.GetAllShiftsByDepartmentAsync(Dept)).ReturnsAsync(new List<Shift> { new Shift { ShiftId = ShiftId, DepartmentId = Dept, Name = "A Shift" } });

			_events = new Mock<IEventAggregator>();
			_events.Setup(e => e.SendMessage(It.IsAny<AuditEvent>())).Callback<AuditEvent>(e => { lock (_gate) _audits.Add(e); });
			_events.Setup(e => e.SendMessage(It.IsAny<CallbackWorkflowEvent>())).Callback<CallbackWorkflowEvent>(e => { lock (_gate) _workflow.Add(e); });

			// The seniority source: by date (none last), then user id; rank first: by rank place, then date.
			_seniority = new Mock<ICallbackSenioritySource>();
			_seniority.Setup(s => s.GetSeniorityOrderAsync(Dept, It.IsAny<IReadOnlyCollection<string>>(), It.IsAny<bool>(), It.IsAny<CancellationToken>()))
				.ReturnsAsync((int _, IReadOnlyCollection<string> userIds, bool rankFirst, CancellationToken _) =>
				{
					Interlocked.Increment(ref _seniorityReads);
					var rows = userIds.Select(u => new CallbackSeniorityStanding
					{
						UserId = u,
						SeniorityDate = _dates.TryGetValue(u, out var date) ? date : null,
						DateSource = "profile",
						RankPosition = _ranks.TryGetValue(u, out var rank) ? rank.Position : (int?)null,
						RankName = _ranks.TryGetValue(u, out var named) ? named.Name : null
					});
					var ordered = (rankFirst ? rows.OrderBy(r => r.RankPosition ?? int.MaxValue).ThenBy(r => r.SeniorityDate ?? DateTime.MaxValue)
						: rows.OrderBy(r => r.SeniorityDate ?? DateTime.MaxValue)).ThenBy(r => r.UserId, StringComparer.OrdinalIgnoreCase).ToList();
					for (var i = 0; i < ordered.Count; i++)
						ordered[i].Position = i + 1;
					return ordered;
				});
			_worked = new Mock<ICallbackHoursSource>();
			_worked.Setup(w => w.GetWorkedHoursAsync(Dept, It.IsAny<DateTime>(), It.IsAny<DateTime>(), It.IsAny<CancellationToken>()))
				.ReturnsAsync(new Dictionary<string, decimal>());
			_positions = new Mock<IShiftPositionsService>();
			_positions.Setup(p => p.GetCoveragesAsync(Dept)).ReturnsAsync(new List<PersonnelRoleCoverage>());
			_positions.Setup(p => p.GetPositionsAsync(Dept, It.IsAny<int>())).ReturnsAsync(new List<ShiftPosition>());
			_availability = new Mock<IMemberAvailabilityService>();
			_availability.Setup(a => a.GetLaborClassesOnAsync(Dept, It.IsAny<DateTime>(), null)).ReturnsAsync(new List<MemberLaborClass>());

			_service = new CallbackListService(_lists, _config, _ledger, _checkpoints, _snapshots, _vacancies, _offers, _campaigns, _access.Object, _flags.Object,
				_departments.Object, _groups.Object, _roles.Object, _permissions.Object, _shifts.Object, _events.Object, _seniority.Object, _worked.Object,
				new Lazy<IShiftPositionsService>(() => _positions.Object), new Lazy<IMemberAvailabilityService>(() => _availability.Object));
		}

		// ---------------------------------------------------------------- helpers

		private void Member(string userId, DateTime? since, int role = Firefighter, bool isAdmin = false)
		{
			_members[userId] = new DepartmentMember { DepartmentId = Dept, UserId = userId, IsAdmin = isAdmin };
			_rolesOf[userId] = role == 0 ? new List<PersonnelRole>() : new List<PersonnelRole> { new PersonnelRole { PersonnelRoleId = role, DepartmentId = Dept } };
			_dates[userId] = since;
		}

		private static VacancyActor As(string userId) => new VacancyActor(userId, "10.0.0.1", "tests");

		private static CallbackListPolicy Rotation(CallbackNewMemberPlacements placement = CallbackNewMemberPlacements.BySeniority) => new CallbackListPolicy
		{
			Style = (int)CallbackListStyles.Rotating,
			RoleIds = { Firefighter },
			NewMemberPlacement = (int)placement
		};

		private async Task<CallbackList> SaveAsync(CallbackListPolicy policy, string name = "Overtime", int priority = 0)
		{
			var outcome = await _service.SaveListAsync(Dept, new CallbackListInput { Name = name, Priority = priority, Policy = policy }, As(Admin));
			outcome.Error.Should().Be(HiringErrors.None, string.Join(",", outcome.PolicyErrors));
			return outcome.Value;
		}

		private List<CallbackListCharge> Rows(int listId, CallbackChargeKinds? kind = null) =>
			_ledger.All.Where(r => r.CallbackListId == listId && (!kind.HasValue || r.Kind == (int)kind.Value)).ToList();

		private async Task<List<string>> RankingAsync(int listId, string userId = Admin)
		{
			var detail = await _service.GetListAsync(Dept, listId, userId);
			detail.Error.Should().Be(HiringErrors.None);
			return detail.Value.Ranking.Select(l => l.UserId).ToList();
		}

		private StaffingVacancy Vacancy(DateTime? starts = null) => _vacancies.InsertAsync(new StaffingVacancy
		{
			DepartmentId = Dept,
			ShiftId = ShiftId,
			RoleId = Firefighter,
			StartsOnUtc = starts ?? DateTime.UtcNow.Date.AddDays(2).AddHours(7),
			EndsOnUtc = (starts ?? DateTime.UtcNow.Date.AddDays(2).AddHours(7)).AddHours(12),
			Status = (int)VacancyStatuses.Open,
			CreatedOn = DateTime.UtcNow
		}, CancellationToken.None, true).Result;

		// ---------------------------------------------------------------- access

		[Test]
		public async Task Not_offered_or_flag_off_refuses_every_read_and_write()
		{
			var list = await SaveAsync(Rotation());

			foreach (var off in new Action[] { () => _offered = false, () => { _offered = true; _flagOn = false; } })
			{
				off();
				var access = await _service.GetAccessAsync(Dept, Admin);
				access.Offered.Should().BeFalse();
				access.CanView.Should().BeFalse();
				(await _service.IsLicensedAsync(Dept)).Should().BeFalse();
				(await _service.GetListsAsync(Dept, Admin)).Error.Should().Be(HiringErrors.Unavailable);
				(await _service.GetListAsync(Dept, list.CallbackListId, Admin)).Error.Should().Be(HiringErrors.Unavailable);
				(await _service.SaveListAsync(Dept, new CallbackListInput { Name = "x" }, As(Admin))).Error.Should().Be(HiringErrors.Unavailable);
				(await _service.VerifyChainAsync(Dept, Admin)).Error.Should().Be(HiringErrors.Unavailable);
				(await _service.GetMyListsAsync(Dept, "ff1")).Should().BeEmpty();
			}

			// A failing flag read fails closed.
			_flagOn = true;
			_flags.Setup(f => f.EvaluateFreshAsync(FeatureFlagKeys.WorkforceHiringAssistant, Dept)).ThrowsAsync(new TimeoutException());
			(await _service.GetListsAsync(Dept, Admin)).Error.Should().Be(HiringErrors.Unavailable);
		}

		[Test]
		public async Task A_lapse_leaves_lists_readable_and_refuses_every_write()
		{
			var list = await SaveAsync(Rotation());
			var placed = Rows(list.CallbackListId).Count;
			Member("ff5", new DateTime(2020, 1, 1));
			_state = WorkforceProSubscriptionStates.None;

			var access = await _service.GetAccessAsync(Dept, Admin);
			access.IsReadOnly.Should().BeTrue();
			access.CanView.Should().BeTrue();
			access.CanManage.Should().BeFalse();
			access.ManageRefusal.Should().Be(HiringErrors.WorkforceProRequired);
			var detail = await _service.GetListAsync(Dept, list.CallbackListId, Admin);
			detail.Error.Should().Be(HiringErrors.None);
			detail.Value.Access.IsReadOnly.Should().BeTrue();
			detail.Value.Ranking.Select(l => l.UserId).Should().Equal(new[] { "ff1", "ff2", "ff3", "ff4", "ff5" }, "the new member ranks, unplaced, after the rotation");
			Rows(list.CallbackListId).Should().HaveCount(placed, "a read-only read never writes the ledger");
			(await _service.GetListsAsync(Dept, Admin)).Value.Should().ContainSingle();
			(await _service.GetChargesAsync(Dept, list.CallbackListId, Admin, null, 0, 50)).Error.Should().Be(HiringErrors.None);
			(await _service.VerifyChainAsync(Dept, Admin)).Error.Should().Be(HiringErrors.None);
			(await _service.GetMyListsAsync(Dept, "ff1")).Should().ContainSingle("members keep seeing their place");

			var update = new CallbackListInput { CallbackListId = list.CallbackListId, Version = list.Version, Name = "Renamed", Policy = Rotation() };
			(await _service.SaveListAsync(Dept, update, As(Admin))).Error.Should().Be(HiringErrors.WorkforceProRequired);
			(await _service.SetActiveAsync(Dept, list.CallbackListId, false, As(Admin))).Error.Should().Be(HiringErrors.WorkforceProRequired);
			(await _service.SetMemberAsync(Dept, list.CallbackListId, "ff1", 1, false, 0, As(Admin))).Error.Should().Be(HiringErrors.WorkforceProRequired);
			(await _service.MoveMemberAsync(Dept, list.CallbackListId, "ff1", 2, 1, As(Admin))).Error.Should().Be(HiringErrors.WorkforceProRequired);
			(await _service.ResetListAsync(Dept, list.CallbackListId, As(Admin))).Error.Should().Be(HiringErrors.WorkforceProRequired);
			(await _service.CorrectChargeAsync(Dept, Rows(list.CallbackListId)[0].CallbackListChargeId, true, 0m, 1, As(Admin))).Error
				.Should().Be(HiringErrors.WorkforceProRequired);
			(await _service.RankForVacancyAsync(Dept, list.CallbackListId, null, Admin)).Entries.Should().HaveCount(5, "a ranking can still be read");
			Rows(list.CallbackListId).Should().HaveCount(placed, "no edit, sync or reset writes while lapsed");
			// A campaign started while licensed and still running past the lapse keeps charging its outcomes, so the ledger matches the offers.
			(await _service.RecordOutcomeAsync(Dept, list.CallbackListId, "ff1", CallbackChargeKinds.Accepted, null, null, null, null, null, Admin)).Should().NotBeNull();
			Rows(list.CallbackListId).Should().HaveCount(placed + 1);
			_lists.Get(list.CallbackListId).Name.Should().Be("Overtime");

			// Dunning grace keeps the add-on in force.
			_state = WorkforceProSubscriptionStates.DunningGrace;
			(await _service.SaveListAsync(Dept, update, As(Admin))).Error.Should().Be(HiringErrors.None);
		}

		[Test]
		public async Task Permission_seat_and_membership_decide_reads_and_writes()
		{
			var list = await SaveAsync(Rotation());
			var write = new Func<string, Task<HiringErrors>>(async user =>
				(await _service.SetMemberAsync(Dept, list.CallbackListId, "ff1", 2, false, 0, As(user))).Error);

			// No permission row: department admins only.
			(await _service.GetListsAsync(Dept, Plain)).Error.Should().Be(HiringErrors.NotAllowed);
			(await _service.GetListsAsync(Dept, Manager)).Error.Should().Be(HiringErrors.NotAllowed);
			(await write(Manager)).Should().Be(HiringErrors.NotAllowed);
			(await _service.GetAccessAsync(Dept, Admin)).IsDepartmentAdmin.Should().BeTrue();
			(await write(Admin)).Should().Be(HiringErrors.None);

			// Select roles: the officer may manage; a member without the role may not.
			_permission = new Permission { DepartmentId = Dept, PermissionType = (int)PermissionTypes.ManageCallbackLists, Action = (int)PermissionActions.DepartmentAdminsAndSelectRoles, Data = Officer.ToString() };
			(await _service.GetListsAsync(Dept, Manager)).Error.Should().Be(HiringErrors.None);
			(await write(Manager)).Should().Be(HiringErrors.None);
			(await _service.GetListsAsync(Dept, Plain)).Error.Should().Be(HiringErrors.NotAllowed);
			(await _service.GetListsAsync(Dept, GroupAdmin)).Error.Should().Be(HiringErrors.NotAllowed);

			// Group admins.
			_permission.Action = (int)PermissionActions.DepartmentAndGroupAdmins;
			(await _service.GetListsAsync(Dept, GroupAdmin)).Error.Should().Be(HiringErrors.None);
			(await write(GroupAdmin)).Should().Be(HiringErrors.None);
			(await _service.GetListsAsync(Dept, Manager)).Error.Should().Be(HiringErrors.NotAllowed);

			// Everyone may view; writes still need a seat.
			_permission.Action = (int)PermissionActions.Everyone;
			(await _service.GetListsAsync(Dept, Plain)).Error.Should().Be(HiringErrors.None);
			(await write(Plain)).Should().Be(HiringErrors.SeatRequired);
			var access = await _service.GetAccessAsync(Dept, Plain);
			access.CanView.Should().BeTrue();
			access.CanManage.Should().BeFalse();
			access.ManageRefusal.Should().Be(HiringErrors.SeatRequired);

			// Even an admin needs a seat to write (reads do not).
			_seats.Remove(Admin);
			(await write(Admin)).Should().Be(HiringErrors.SeatRequired);
			(await _service.GetListAsync(Dept, list.CallbackListId, Admin)).Error.Should().Be(HiringErrors.None);

			// A disabled, deleted or unknown member is nobody.
			_members[Plain].IsDisabled = true;
			(await _service.GetAccessAsync(Dept, Plain)).IsMember.Should().BeFalse();
			(await _service.GetListsAsync(Dept, Plain)).Error.Should().Be(HiringErrors.NotAllowed);
			(await _service.GetListsAsync(Dept, "stranger")).Error.Should().Be(HiringErrors.NotAllowed);
			(await _service.GetListsAsync(Dept, null)).Error.Should().Be(HiringErrors.NotAllowed);
		}

		// ---------------------------------------------------------------- saving lists

		[Test]
		public async Task Saving_validates_the_name_policy_lists_and_shift()
		{
			async Task<HiringOutcome<CallbackList>> Save(string name, CallbackListPolicy policy, int? shiftId = null) =>
				await _service.SaveListAsync(Dept, new CallbackListInput { Name = name, Policy = policy, ShiftId = shiftId }, As(Admin));

			(await Save("  ", Rotation())).Error.Should().Be(HiringErrors.InvalidName);
			(await Save(new string('n', CallbackList.MaxNameLength + 1), Rotation())).Error.Should().Be(HiringErrors.InvalidName);
			(await _service.SaveListAsync(Dept, null, As(Admin))).Error.Should().Be(HiringErrors.NotFound);

			var invalid = await Save("Bad", new CallbackListPolicy { Style = 9, PostingMinutes = 1 });
			invalid.Error.Should().Be(HiringErrors.InvalidPolicy);
			invalid.PolicyErrors.Should().BeEquivalentTo(new[] { CallbackPolicyErrors.UnknownStyle, CallbackPolicyErrors.PostingMinutesOutOfRange });

			var unknownList = Rotation();
			unknownList.Fallback.Add(new CallbackFallbackStep { Kind = (int)CallbackFallbackKinds.NextList, CallbackListId = 555 });
			unknownList.MandatoryListId = 556;
			(await Save("Chain", unknownList)).PolicyErrors.Should().Equal(CallbackPolicyErrors.UnknownList);
			(await Save("Shift", Rotation(), 99)).PolicyErrors.Should().Equal(CallbackPolicyErrors.UnknownShift);
			(await Save("Shift", Rotation(), 98)).PolicyErrors.Should().Equal(CallbackPolicyErrors.UnknownShift);
			_lists.All.Should().BeEmpty();
			_audits.Should().BeEmpty();

			// A preset key stands in for a missing policy.
			var preset = await _service.SaveListAsync(Dept, new CallbackListInput { Name = "Hours", PresetKey = CallbackListPresets.LowestHours, ShiftId = ShiftId }, As(Admin));
			preset.Error.Should().Be(HiringErrors.None);
			preset.Value.Style.Should().Be((int)CallbackListStyles.HoursBased);
			CallbackListPolicy.FromJson(preset.Value.Policy).ToJson().Should().Be(CallbackListPresets.Get(CallbackListPresets.LowestHours).Policy.ToJson());
			(await _service.GetListsAsync(Dept, Admin)).Value.Single().ShiftName.Should().Be("A Shift");

			// A chain to an existing list is fine.
			var chained = Rotation();
			chained.Fallback.Add(new CallbackFallbackStep { Kind = (int)CallbackFallbackKinds.NextList, CallbackListId = preset.Value.CallbackListId });
			(await Save("Chain", chained)).Error.Should().Be(HiringErrors.None);
		}

		[Test]
		public async Task A_new_list_is_stored_audited_raised_and_its_members_placed_then_updates_check_the_version()
		{
			var policy = Rotation();
			policy.ResetSchedule = (int)CallbackResetSchedules.Monthly;
			var list = await SaveAsync(policy, "Overtime A");

			var stored = _lists.Get(list.CallbackListId);
			stored.Version.Should().Be(1);
			stored.IsActive.Should().BeTrue();
			stored.Style.Should().Be((int)CallbackListStyles.Rotating);
			stored.FillKinds.Should().Be((int)CallbackFillKinds.Voluntary);
			stored.CreatedByUserId.Should().Be(Admin);
			var nextMonth = new DateTime(DateTime.UtcNow.Year, DateTime.UtcNow.Month, 1, 0, 0, 0, DateTimeKind.Utc).AddMonths(1);
			stored.NextResetOnUtc.Should().Be(nextMonth);
			_audits.Should().ContainSingle(a => a.Type == AuditLogTypes.CallbackListChanged && a.Before == null && a.UserId == Admin && a.IpAddress == "10.0.0.1");
			_workflow.Should().ContainSingle(e => e.Change == CallbackWorkflowChanges.CallbackListChanged && e.CallbackListId == list.CallbackListId &&
			                                      e.Ordering == "Rotating" && e.ActorUserId == Admin);
			// Firefighters only, in seniority order (most senior placed first so each lands at their seed place).
			Rows(list.CallbackListId, CallbackChargeKinds.Placed).Select(r => r.UserId).Should().Equal("ff1", "ff2", "ff3", "ff4");
			Rows(list.CallbackListId).Should().OnlyContain(r => r.ActorUserId == Admin && r.ReasonCode == (int)CallbackNewMemberPlacements.BySeniority);
			(await RankingAsync(list.CallbackListId)).Should().Equal("ff1", "ff2", "ff3", "ff4");

			// A stale version is a conflict; the current one bumps it and keeps the reset schedule.
			var stale = new CallbackListInput { CallbackListId = list.CallbackListId, Version = 0, Name = "Overtime B", Policy = policy };
			(await _service.SaveListAsync(Dept, stale, As(Admin))).Error.Should().Be(HiringErrors.Conflict);
			_lists.Change(list.CallbackListId, l => l.NextResetOnUtc = nextMonth.AddDays(3));
			var updated = await _service.SaveListAsync(Dept, new CallbackListInput { CallbackListId = list.CallbackListId, Version = 1, Name = "Overtime B", Policy = policy, Priority = 2 },
				As(Admin));
			updated.Error.Should().Be(HiringErrors.None);
			updated.Value.Version.Should().Be(2);
			_lists.Get(list.CallbackListId).Name.Should().Be("Overtime B");
			_lists.Get(list.CallbackListId).Priority.Should().Be(2);
			_lists.Get(list.CallbackListId).NextResetOnUtc.Should().Be(nextMonth.AddDays(3), "an unchanged schedule keeps the next reset");
			var changed = _audits.Last(a => a.Type == AuditLogTypes.CallbackListChanged);
			JObject.Parse(changed.Before)["Name"].ToString().Should().Be("Overtime A");
			JObject.Parse(changed.After)["Version"].Value<int>().Should().Be(2);
			Rows(list.CallbackListId).Should().HaveCount(4, "nothing new to place");

			// A changed schedule moves it; Never clears it.
			policy.ResetSchedule = (int)CallbackResetSchedules.Yearly;
			policy.ResetMonth = 1;
			(await _service.SaveListAsync(Dept, new CallbackListInput { CallbackListId = list.CallbackListId, Version = 2, Name = "Overtime B", Policy = policy }, As(Admin)))
				.Value.NextResetOnUtc.Should().Be(new DateTime(DateTime.UtcNow.Year + 1, 1, 1, 0, 0, 0, DateTimeKind.Utc));
			policy.ResetSchedule = (int)CallbackResetSchedules.Never;
			(await _service.SaveListAsync(Dept, new CallbackListInput { CallbackListId = list.CallbackListId, Version = 3, Name = "Overtime B", Policy = policy }, As(Admin)))
				.Value.NextResetOnUtc.Should().BeNull();

			// Not a member of another department; an unknown id is not found.
			(await _service.SaveListAsync(OtherDept, new CallbackListInput { CallbackListId = list.CallbackListId, Version = 4, Name = "x" }, As(Admin))).Error
				.Should().Be(HiringErrors.NotAllowed);
			(await _service.GetListAsync(Dept, 999, Admin)).Error.Should().Be(HiringErrors.NotFound);
		}

		[Test]
		public async Task Archiving_a_list_is_audited_and_an_archived_list_takes_no_moves_or_sync()
		{
			var list = await SaveAsync(Rotation());

			var archived = await _service.SetActiveAsync(Dept, list.CallbackListId, false, As(Admin));
			archived.Error.Should().Be(HiringErrors.None);
			archived.Value.Version.Should().Be(2);
			(await _service.SetActiveAsync(Dept, list.CallbackListId, false, As(Admin))).Value.Version.Should().Be(2, "no change, no write");
			(await _service.GetListsAsync(Dept, Admin)).Value.Should().BeEmpty();
			(await _service.GetListsAsync(Dept, Admin, includeArchived: true)).Value.Should().ContainSingle();
			(await _service.MoveMemberAsync(Dept, list.CallbackListId, "ff3", 1, (int)CallbackOverrideReasons.SupervisorChoice, As(Admin))).Error.Should().Be(HiringErrors.Inactive);
			Member("ff5", new DateTime(2020, 1, 1));
			(await _service.GetListAsync(Dept, list.CallbackListId, Admin)).Error.Should().Be(HiringErrors.None);
			Rows(list.CallbackListId).Should().HaveCount(4, "an archived list is not synced");
			(await _service.RankForVacancyAsync(Dept, list.CallbackListId, null, Admin)).Should().BeNull();
			_workflow.Count(e => e.Change == CallbackWorkflowChanges.CallbackListChanged).Should().Be(2);
		}

		// ---------------------------------------------------------------- membership sync

		[Test]
		public async Task The_sync_places_joiners_removes_leavers_and_reseeds_a_changed_seniority()
		{
			var list = await SaveAsync(Rotation());
			(await _service.RecordOutcomeAsync(Dept, list.CallbackListId, "ff1", CallbackChargeKinds.Accepted, Vacancy(), null, null, null, null, Admin)).Should().NotBeNull();
			(await RankingAsync(list.CallbackListId)).Should().Equal("ff2", "ff3", "ff4", "ff1");

			// A joiner lands at their seniority place; a member losing the role leaves (with their place).
			Member("ff0", new DateTime(2008, 1, 1));
			_rolesOf["ff3"] = new List<PersonnelRole>();
			(await RankingAsync(list.CallbackListId)).Should().Equal("ff2", "ff0", "ff4", "ff1");
			Rows(list.CallbackListId, CallbackChargeKinds.Placed).Last().UserId.Should().Be("ff0");
			Rows(list.CallbackListId, CallbackChargeKinds.Removed).Select(r => r.UserId).Should().Equal("ff3");
			var count = Rows(list.CallbackListId).Count;
			(await RankingAsync(list.CallbackListId)).Should().Equal("ff2", "ff0", "ff4", "ff1");
			Rows(list.CallbackListId).Should().HaveCount(count, "a second read finds nothing to do");

			// A corrected start date re-seeds (effective at the next reset that re-seeds); a disabled member is no longer a member.
			_dates["ff4"] = new DateTime(1999, 1, 1);
			_members["ff2"].IsDisabled = true;
			(await RankingAsync(list.CallbackListId)).Should().Equal("ff0", "ff4", "ff1");
			var reseed = Rows(list.CallbackListId, CallbackChargeKinds.Placed).Last();
			reseed.UserId.Should().Be("ff4");
			reseed.Flags.Should().Be((int)CallbackChargeFlags.Reseed);
			Rows(list.CallbackListId, CallbackChargeKinds.Removed).Select(r => r.UserId).Should().Equal("ff3", "ff2");

			// The returning member is a new placement; their old hours do not come back.
			_rolesOf["ff3"] = new List<PersonnelRole> { new PersonnelRole { PersonnelRoleId = Firefighter, DepartmentId = Dept } };
			var detail = (await _service.GetListAsync(Dept, list.CallbackListId, Admin)).Value;
			detail.Ranking.Select(l => l.UserId).Should().Equal(new[] { "ff0", "ff4", "ff1", "ff3" }, "nobody left has a later seed than ff3: the bottom");
			detail.Ranking.Select(l => l.Position).Should().Equal(1, 2, 3, 4);
			var line = detail.Ranking.Single(l => l.UserId == "ff3");
			line.SeniorityDate.Should().Be(new DateTime(2010, 9, 15));
			line.Name.Should().Be("Name ff3");
			detail.Ranking.Select(l => l.SeniorityPosition).Should().Equal(new int?[] { 3, 1, 2, 4 }, "the source's place among all current members");
			detail.Ranking.Single(l => l.UserId == "ff1").ChargedHours.Should().Be(12m);
			_seniorityReads.Should().BeGreaterThan(0);
		}

		[Test]
		public async Task Exempt_members_keep_their_place_off_the_ranking_and_a_read_only_list_shows_leavers()
		{
			var list = await SaveAsync(Rotation());
			(await _service.SetMemberAsync(Dept, list.CallbackListId, "ff2", 1, true, 0, As(Admin))).Error.Should().Be(HiringErrors.InvalidReason);
			(await _service.SetMemberAsync(Dept, list.CallbackListId, "ff2", 1, true, 7, As(Admin))).Error.Should().Be(HiringErrors.InvalidReason);
			(await _service.SetMemberAsync(Dept, list.CallbackListId, "ff2", 0, false, 0, As(Admin))).Error.Should().Be(HiringErrors.InvalidPosition);
			(await _service.SetMemberAsync(Dept, list.CallbackListId, "ff2", CallbackListPolicyRules.MaxTier + 1, false, 0, As(Admin))).Error.Should().Be(HiringErrors.InvalidPosition);
			(await _service.SetMemberAsync(Dept, list.CallbackListId, "stranger", 1, false, 0, As(Admin))).Error.Should().Be(HiringErrors.InvalidMember);
			(await _service.SetMemberAsync(Dept, 999, "ff2", 1, false, 0, As(Admin))).Error.Should().Be(HiringErrors.NotFound);

			var exempt = await _service.SetMemberAsync(Dept, list.CallbackListId, "FF2", 1, true, (int)CallbackExemptReasons.LightDuty, As(Admin));
			exempt.Error.Should().Be(HiringErrors.None);
			exempt.Value.UserId.Should().Be("ff2", "the member's own id is stored");
			(await _service.SetMemberAsync(Dept, list.CallbackListId, "ff2", 2, true, (int)CallbackExemptReasons.LightDuty, As(Admin))).Value.CallbackListMemberId
				.Should().Be(exempt.Value.CallbackListMemberId, "one row per member and list");
			_config.All.Should().ContainSingle();
			_audits.Last().TargetUserId.Should().Be("ff2");

			var detail = (await _service.GetListAsync(Dept, list.CallbackListId, Admin)).Value;
			detail.Ranking.Select(l => l.UserId).Should().Equal("ff1", "ff3", "ff4");
			detail.Others.Should().ContainSingle(l => l.UserId == "ff2" && l.IsExempt && l.ExemptReasonCode == (int)CallbackExemptReasons.LightDuty && l.Tier == 1,
				"tier 2 is stored but the list does not use tiers");
			var ranking = await _service.RankForVacancyAsync(Dept, list.CallbackListId, null, Admin);
			ranking.Entries.Select(e => e.UserId).Should().Equal("ff1", "ff2", "ff3", "ff4");
			ranking.Exempt.Should().BeEquivalentTo("ff2");
			ranking.ExemptReasons["ff2"].Should().Be((int)CallbackExemptReasons.LightDuty);
			(await _service.GetListsAsync(Dept, Admin)).Value.Single().Exempt.Should().Be(1);

			// Read-only: the member who left stays on the ledger and shows as ineligible.
			_state = WorkforceProSubscriptionStates.None;
			_rolesOf["ff4"] = new List<PersonnelRole>();
			detail = (await _service.GetListAsync(Dept, list.CallbackListId, Admin)).Value;
			detail.Others.Should().Contain(l => l.UserId == "ff4" && l.IsIneligible);
			Rows(list.CallbackListId, CallbackChargeKinds.Removed).Should().BeEmpty();
		}

		[Test]
		public async Task Probation_groups_and_rank_first_filter_and_order_the_members()
		{
			_dates["ff4"] = DateTime.UtcNow.Date.AddDays(-30);
			_ranks["ff3"] = (1, "Captain");
			_ranks["ff4"] = (1, "Captain");
			_ranks["ff1"] = (2, "Firefighter");
			var policy = new CallbackListPolicy { Style = (int)CallbackListStyles.Seniority, RoleIds = { Firefighter }, ProbationDays = 90, RankFirst = true };
			var list = await SaveAsync(policy);

			var detail = (await _service.GetListAsync(Dept, list.CallbackListId, Admin)).Value;
			detail.Ranking.Select(l => l.UserId).Should().Equal(new[] { "ff3", "ff1", "ff2" }, "ff4 is on probation; rank first: the captain, then by date");
			detail.Ranking[0].RankName.Should().Be("Captain");
			detail.Ranking[0].SeniorityPosition.Should().Be(1);

			// Probation ends.
			_dates["ff4"] = DateTime.UtcNow.Date.AddDays(-90);
			(await RankingAsync(list.CallbackListId)).Should().Equal("ff3", "ff4", "ff1", "ff2");

			// Least senior first reverses it.
			policy.SeedSource = (int)CallbackSeedSources.LeastSeniorFirst;
			(await _service.SaveListAsync(Dept, new CallbackListInput { CallbackListId = list.CallbackListId, Version = 1, Name = "Overtime", Policy = policy }, As(Admin)))
				.Error.Should().Be(HiringErrors.None);
			(await RankingAsync(list.CallbackListId)).Should().Equal("ff2", "ff1", "ff4", "ff3");

			// A group filter: only Station 1 (nobody but the group admin, who is not a firefighter).
			policy.GroupIds.Add(Station1);
			(await _service.SaveListAsync(Dept, new CallbackListInput { CallbackListId = list.CallbackListId, Version = 2, Name = "Overtime", Policy = policy }, As(Admin)))
				.Error.Should().Be(HiringErrors.None);
			(await RankingAsync(list.CallbackListId)).Should().BeEmpty();
		}

		// ---------------------------------------------------------------- moves, resets, corrections

		[Test]
		public async Task Manual_moves_need_a_fold_ordered_list_a_reason_and_a_place_on_it()
		{
			var rotation = await SaveAsync(Rotation(), "Rotation");
			var hours = await SaveAsync(new CallbackListPolicy { Style = (int)CallbackListStyles.HoursBased, RoleIds = { Firefighter } }, "Hours");
			var seniority = await SaveAsync(new CallbackListPolicy { Style = (int)CallbackListStyles.Seniority, RoleIds = { Firefighter } }, "Seniority");
			var fixedOrder = await SaveAsync(new CallbackListPolicy { Style = (int)CallbackListStyles.Static, RoleIds = { Firefighter } }, "Static");
			const int reason = (int)CallbackOverrideReasons.SupervisorChoice;

			(await _service.MoveMemberAsync(Dept, hours.CallbackListId, "ff3", 1, reason, As(Admin))).Error.Should().Be(HiringErrors.InvalidPosition);
			(await _service.MoveMemberAsync(Dept, seniority.CallbackListId, "ff3", 1, reason, As(Admin))).Error.Should().Be(HiringErrors.InvalidPosition);
			(await _service.MoveMemberAsync(Dept, rotation.CallbackListId, "ff3", 1, 0, As(Admin))).Error.Should().Be(HiringErrors.InvalidReason);
			(await _service.MoveMemberAsync(Dept, rotation.CallbackListId, "ff3", 1, 42, As(Admin))).Error.Should().Be(HiringErrors.InvalidReason);
			(await _service.MoveMemberAsync(Dept, rotation.CallbackListId, "ff3", 0, reason, As(Admin))).Error.Should().Be(HiringErrors.InvalidPosition);
			(await _service.MoveMemberAsync(Dept, rotation.CallbackListId, "ff3", 5, reason, As(Admin))).Error.Should().Be(HiringErrors.InvalidPosition);
			(await _service.MoveMemberAsync(Dept, rotation.CallbackListId, Plain, 1, reason, As(Admin))).Error.Should().Be(HiringErrors.InvalidMember);
			(await _service.MoveMemberAsync(Dept, 999, "ff3", 1, reason, As(Admin))).Error.Should().Be(HiringErrors.NotFound);
			Rows(rotation.CallbackListId, CallbackChargeKinds.ManualMove).Should().BeEmpty();

			var moved = await _service.MoveMemberAsync(Dept, rotation.CallbackListId, "FF3", 1, reason, As(Admin));
			moved.Error.Should().Be(HiringErrors.None);
			moved.Value.UserId.Should().Be("ff3");
			moved.Value.SortValue.Should().Be(1);
			moved.Value.ReasonCode.Should().Be(reason);
			(await RankingAsync(rotation.CallbackListId)).Should().Equal("ff3", "ff1", "ff2", "ff4");
			var audit = _audits.Last();
			audit.Type.Should().Be(AuditLogTypes.CallbackListChanged);
			JObject.Parse(audit.Before)["Position"].Value<int>().Should().Be(3);
			JObject.Parse(audit.After)["Position"].Value<int>().Should().Be(1);

			(await _service.MoveMemberAsync(Dept, fixedOrder.CallbackListId, "ff1", 4, (int)CallbackOverrideReasons.ContractRequirement, As(Admin))).Error.Should().Be(HiringErrors.None);
			(await RankingAsync(fixedOrder.CallbackListId)).Should().Equal("ff2", "ff3", "ff4", "ff1");
		}

		[Test]
		public async Task A_reset_snapshots_the_order_first_then_appends_the_reset_and_tells_the_audit_and_workflows()
		{
			var policy = Rotation();
			policy.ResetKeepsOrder = true;
			var list = await SaveAsync(policy);
			var vacancy = Vacancy();
			await _service.RecordOutcomeAsync(Dept, list.CallbackListId, "ff1", CallbackChargeKinds.Accepted, vacancy, null, null, null, null, Admin);
			await _service.RecordOutcomeAsync(Dept, list.CallbackListId, "ff2", CallbackChargeKinds.Declined, vacancy, null, null, null, null, Admin);
			(await RankingAsync(list.CallbackListId)).Should().Equal("ff3", "ff4", "ff1", "ff2");
			_workflow.Clear();
			_audits.Clear();

			var reset = await _service.ResetListAsync(Dept, list.CallbackListId, As(Manager));
			reset.Error.Should().Be(HiringErrors.NotAllowed);
			reset = await _service.ResetListAsync(Dept, list.CallbackListId, As(Admin));

			reset.Error.Should().Be(HiringErrors.None);
			reset.Value.Kind.Should().Be((int)CallbackChargeKinds.Reset);
			reset.Value.Flags.Should().Be((int)CallbackChargeFlags.KeepOrder);
			reset.Value.ReasonCode.Should().Be((int)CallbackResetReasons.Manual);
			var snapshot = _snapshots.All.Single();
			snapshot.Purpose.Should().Be((int)CallbackSnapshotPurposes.Reset);
			snapshot.ChargeSequence.Should().Be(reset.Value.Sequence - 1, "the snapshot read the ledger just before the reset");
			snapshot.TakenByUserId.Should().Be(Admin);
			var replay = CallbackSnapshots.Replay(snapshot, _ledger.All);
			replay.IsIntact.Should().BeTrue();
			replay.Entries.Select(e => e.UserId).Should().Equal("ff3", "ff4", "ff1", "ff2");
			replay.Entries.Single(e => e.UserId == "ff1").ChargedHours.Should().Be(12m);
			_audits.Should().ContainSingle(a => a.Type == AuditLogTypes.CallbackListReset);
			var after = JObject.Parse(_audits.Single().After);
			after["Members"].Value<int>().Should().Be(4);
			after["KeepOrder"].Value<bool>().Should().BeTrue();
			_workflow.Should().ContainSingle(e => e.Change == CallbackWorkflowChanges.CallbackListReset && e.MembersReset == 4 && e.ActorUserId == Admin);

			var detail = (await _service.GetListAsync(Dept, list.CallbackListId, Admin)).Value;
			detail.Ranking.Select(l => l.UserId).Should().Equal("ff3", "ff4", "ff1", "ff2");
			detail.Ranking.Should().OnlyContain(l => l.ChargedHours == 0m);
			detail.PeriodStartedOn.Should().Be(reset.Value.OccurredUtc);
		}

		[Test]
		public async Task Corrections_need_a_reason_never_touch_the_member_own_charge_and_show_on_the_charges()
		{
			var policy = CallbackListPresets.Get(CallbackListPresets.LowestHours).Policy;
			policy.RoleIds = new List<int> { Firefighter };
			var list = await SaveAsync(policy);
			var charge = await _service.RecordOutcomeAsync(Dept, list.CallbackListId, "ff1", CallbackChargeKinds.Accepted, Vacancy(), null, null, null, null, Admin);
			charge.Hours.Should().Be(12m);
			var own = await _service.RecordOutcomeAsync(Dept, list.CallbackListId, Admin, CallbackChargeKinds.Declined, Vacancy(), null, null, null, null, Admin, 24m);
			var reset = await _service.ResetListAsync(Dept, list.CallbackListId, As(Admin));

			const int reason = (int)CallbackCorrectionReasons.WrongHours;
			(await _service.CorrectChargeAsync(Dept, own.CallbackListChargeId, true, 0m, reason, As(Admin))).Error.Should().Be(HiringErrors.OwnCharge);
			(await _service.CorrectChargeAsync(Dept, charge.CallbackListChargeId, true, 0m, 0, As(Admin))).Error.Should().Be(HiringErrors.InvalidReason);
			(await _service.CorrectChargeAsync(Dept, charge.CallbackListChargeId, true, 0m, 5, As(Admin))).Error.Should().Be(HiringErrors.InvalidReason);
			(await _service.CorrectChargeAsync(Dept, reset.Value.CallbackListChargeId, true, 0m, reason, As(Admin))).Error.Should().Be(HiringErrors.InvalidPosition);
			(await _service.CorrectChargeAsync(Dept, charge.CallbackListChargeId, false, 0m, reason, As(Admin))).Error.Should().Be(HiringErrors.InvalidPosition);
			(await _service.CorrectChargeAsync(Dept, charge.CallbackListChargeId, false, -12.01m, reason, As(Admin))).Error.Should().Be(HiringErrors.InvalidPosition);
			(await _service.CorrectChargeAsync(Dept, charge.CallbackListChargeId, false, 10000m, reason, As(Admin))).Error.Should().Be(HiringErrors.InvalidPosition);
			(await _service.CorrectChargeAsync(Dept, 999, true, 0m, reason, As(Admin))).Error.Should().Be(HiringErrors.NotFound);
			Rows(list.CallbackListId, CallbackChargeKinds.Correction).Should().BeEmpty();

			var delta = await _service.CorrectChargeAsync(Dept, charge.CallbackListChargeId, false, -4.005m, reason, As(Admin));
			delta.Error.Should().Be(HiringErrors.None);
			delta.Value.Hours.Should().Be(-4.01m, "the delta is rounded to two places");
			delta.Value.CorrectsChargeId.Should().Be(charge.CallbackListChargeId);
			delta.Value.UserId.Should().Be("ff1");
			delta.Value.ActorUserId.Should().Be(Admin);
			var voided = await _service.CorrectChargeAsync(Dept, charge.CallbackListChargeId, true, 99m, (int)CallbackCorrectionReasons.RecordedInError, As(Admin));
			voided.Value.Flags.Should().Be((int)CallbackChargeFlags.Void);
			voided.Value.Hours.Should().Be(0m);
			(await _service.CorrectChargeAsync(Dept, voided.Value.CallbackListChargeId, true, 0m, reason, As(Admin))).Error.Should().Be(HiringErrors.InvalidPosition,
				"a correction is not corrected");
			var audit = _audits.Last();
			audit.Type.Should().Be(AuditLogTypes.CallbackChargeCorrected);
			audit.TargetUserId.Should().Be("ff1");
			JObject.Parse(audit.After)["Void"].Value<bool>().Should().BeTrue();

			var charges = (await _service.GetChargesAsync(Dept, list.CallbackListId, Admin, "FF1", 0, 50)).Value;
			charges.Select(c => (CallbackChargeKinds)c.Charge.Kind).Should().Equal(CallbackChargeKinds.Correction, CallbackChargeKinds.Correction, CallbackChargeKinds.Accepted,
				CallbackChargeKinds.Placed);
			charges.Single(c => c.Charge.CallbackListChargeId == charge.CallbackListChargeId).IsVoided.Should().BeTrue();
			charges.Single(c => c.Charge.CallbackListChargeId == charge.CallbackListChargeId).IsCorrected.Should().BeTrue();
			charges[0].MemberName.Should().Be("Name ff1");
			charges[0].ActorName.Should().Be("Name admin");
			(await _service.GetChargesAsync(Dept, list.CallbackListId, Plain, null, 0, 50)).Error.Should().Be(HiringErrors.NotAllowed);
			(await _service.GetChargesAsync(Dept, 999, Admin, null, 0, 50)).Error.Should().Be(HiringErrors.NotFound);
		}

		// ---------------------------------------------------------------- the member picklist

		[Test]
		public async Task Members_see_their_own_place_and_rows_only()
		{
			var rotation = await SaveAsync(Rotation(), "Rotation");
			var officers = await SaveAsync(new CallbackListPolicy { RoleIds = { Officer } }, "Officers");
			var vacancy = Vacancy();
			await _service.RecordOutcomeAsync(Dept, rotation.CallbackListId, "ff1", CallbackChargeKinds.Accepted, vacancy, null, null, null, null, Admin);
			await _service.RecordOutcomeAsync(Dept, rotation.CallbackListId, "ff2", CallbackChargeKinds.Declined, vacancy, null, null, null, null, Admin);
			await _service.SetMemberAsync(Dept, rotation.CallbackListId, "ff3", 1, true, (int)CallbackExemptReasons.Training, As(Admin));

			var mine = await _service.GetMyListsAsync(Dept, "FF2");

			var position = mine.Should().ContainSingle().Subject;
			position.CallbackListId.Should().Be(rotation.CallbackListId);
			position.ListName.Should().Be("Rotation");
			position.Position.Should().Be(3, "ff4, ff1, ff2 with ff3 exempt");
			position.RankedMembers.Should().Be(3);
			position.Charges.Should().NotBeEmpty().And.OnlyContain(c => c.UserId == "ff2");
			(await _service.GetMyListsAsync(Dept, "ff3")).Single().IsExempt.Should().BeTrue();
			(await _service.GetMyListsAsync(Dept, "ff3")).Single().Position.Should().Be(0);
			(await _service.GetMyListsAsync(Dept, Manager)).Single().CallbackListId.Should().Be(officers.CallbackListId);
			(await _service.GetMyListsAsync(Dept, "stranger")).Should().BeEmpty();
			(await _service.GetMyListsAsync(Dept, null)).Should().BeEmpty();
			_members["ff2"].IsDeleted = true;
			(await _service.GetMyListsAsync(Dept, "ff2")).Should().BeEmpty();
		}

		[Test]
		public async Task Offer_history_is_the_member_own_rows_with_the_vacancy_and_never_another_member_offer()
		{
			var list = await SaveAsync(Rotation());
			var vacancy = Vacancy();
			var own = await _offers.InsertAsync(new VacancyOffer { DepartmentId = Dept, StaffingVacancyId = vacancy.StaffingVacancyId, UserId = "ff1", Token = "t1" }, CancellationToken.None);
			var other = await _offers.InsertAsync(new VacancyOffer { DepartmentId = Dept, StaffingVacancyId = vacancy.StaffingVacancyId, UserId = "ff2", Token = "t2" }, CancellationToken.None);
			await _service.RecordOutcomeAsync(Dept, list.CallbackListId, "ff1", CallbackChargeKinds.Declined, vacancy, null, own.VacancyOfferId, null, null, Admin);
			await _service.RecordOutcomeAsync(Dept, list.CallbackListId, "ff1", CallbackChargeKinds.NoAnswer, vacancy, null, other.VacancyOfferId, null, null, Admin);
			await _service.RecordOutcomeAsync(Dept, list.CallbackListId, "ff2", CallbackChargeKinds.Accepted, vacancy, null, other.VacancyOfferId, null, null, Admin);

			var history = await _service.GetMyOfferHistoryAsync(Dept, "ff1");

			history.Should().HaveCount(2);
			history.Should().OnlyContain(h => h.Charge.UserId == "ff1" && h.Vacancy.StaffingVacancyId == vacancy.StaffingVacancyId && h.ListName == "Overtime");
			history.Single(h => h.Charge.Kind == (int)CallbackChargeKinds.Declined).Offer.VacancyOfferId.Should().Be(own.VacancyOfferId);
			history.Single(h => h.Charge.Kind == (int)CallbackChargeKinds.NoAnswer).Offer.Should().BeNull("another member's offer is never shown");
			(await _service.GetMyOfferHistoryAsync(Dept, "stranger")).Should().BeEmpty();
			_members["ff1"].IsDisabled = true;
			(await _service.GetMyOfferHistoryAsync(Dept, "ff1")).Should().BeEmpty("only current members read their picklist");
			_offered = false;
			(await _service.GetMyOfferHistoryAsync(Dept, "ff2")).Should().BeEmpty();
		}

		// ---------------------------------------------------------------- replay, fairness and the chain

		[Test]
		public async Task Replay_checks_the_snapshot_the_ledger_and_fairness_against_who_filled_the_seat()
		{
			var list = await SaveAsync(Rotation());
			var vacancy = Vacancy();
			var campaign = await _campaigns.InsertAsync(new VacancyCampaign
			{
				DepartmentId = Dept, StaffingVacancyId = vacancy.StaffingVacancyId, CallbackListId = list.CallbackListId, BatchKey = "batch-1"
			}, CancellationToken.None);
			var sibling = await _campaigns.InsertAsync(new VacancyCampaign { DepartmentId = Dept, StaffingVacancyId = vacancy.StaffingVacancyId + 100, BatchKey = "batch-1" },
				CancellationToken.None);
			var ranking = await _service.RankForVacancyAsync(Dept, list.CallbackListId, vacancy, Admin);
			var snapshot = await _service.SnapshotAsync(ranking, CallbackSnapshotPurposes.CampaignStart, vacancy.StaffingVacancyId, campaign.VacancyCampaignId, Admin);
			snapshot.CallbackListSnapshotId.Should().BeGreaterThan(0);

			// ff1 refused (recorded against the sibling campaign of the batch), ff2 was offered and took it.
			await _service.RecordOutcomeAsync(Dept, list.CallbackListId, "ff1", CallbackChargeKinds.Declined, vacancy, sibling.VacancyCampaignId, null, null, null, Admin);
			await _service.RecordOutcomeAsync(Dept, list.CallbackListId, "ff2", CallbackChargeKinds.Offered, vacancy, campaign.VacancyCampaignId, null,
				snapshot.CallbackListSnapshotId, null, Admin);
			await _service.RecordOutcomeAsync(Dept, list.CallbackListId, "ff2", CallbackChargeKinds.Accepted, vacancy, campaign.VacancyCampaignId, null,
				snapshot.CallbackListSnapshotId, null, Admin);
			_vacancies.Change(vacancy.StaffingVacancyId, v =>
			{
				v.Status = (int)VacancyStatuses.Filled;
				v.FilledByUserId = "ff2";
			});

			var replay = await _service.ReplayAsync(Dept, snapshot.CallbackListSnapshotId, Admin);

			replay.Error.Should().Be(HiringErrors.None);
			replay.Value.Result.IsIntact.Should().BeTrue();
			replay.Value.Lines.Select(l => l.UserId).Should().Equal("ff1", "ff2", "ff3", "ff4");
			replay.Value.Lines[0].Name.Should().Be("Name ff1");
			replay.Value.Charges.Select(c => c.Charge.UserId).Should().Equal("ff1", "ff2", "ff2");
			replay.Value.FilledByUserId.Should().Be("ff2");
			replay.Value.Gaps.Should().BeEmpty();
			(await _service.GetSnapshotsForVacancyAsync(Dept, vacancy.StaffingVacancyId, Admin)).Value.Should().ContainSingle();
			(await _service.GetSnapshotsForVacancyAsync(Dept, vacancy.StaffingVacancyId, Plain)).Error.Should().Be(HiringErrors.NotAllowed);

			// Had the seat gone to ff4, ff3 (above, never offered, no reasoned skip) is the gap.
			_vacancies.Change(vacancy.StaffingVacancyId, v => v.FilledByUserId = "ff4");
			replay = await _service.ReplayAsync(Dept, snapshot.CallbackListSnapshotId, Admin);
			replay.Value.Gaps.Select(g => g.UserId).Should().Equal("ff3");
			replay.Value.Gaps[0].Position.Should().Be(3);

			// A tampered snapshot fails the hash; another department's id is not found.
			_snapshots.Change(snapshot.CallbackListSnapshotId, s => s.Entries = s.Entries.Replace("ff3", "ff9"));
			(await _service.ReplayAsync(Dept, snapshot.CallbackListSnapshotId, Admin)).Value.Result.HashMatches.Should().BeFalse();
			(await _service.ReplayAsync(Dept, 999, Admin)).Error.Should().Be(HiringErrors.NotFound);
			(await _service.ReplayAsync(Dept, snapshot.CallbackListSnapshotId, Plain)).Error.Should().Be(HiringErrors.NotAllowed);
		}

		[Test]
		public async Task The_department_ledger_verifies_intact_and_a_changed_row_breaks_it()
		{
			var list = await SaveAsync(Rotation());
			var vacancy = Vacancy();
			var accepted = await _service.RecordOutcomeAsync(Dept, list.CallbackListId, "ff1", CallbackChargeKinds.Accepted, vacancy, null, null, null, null, Admin);
			var now = new DateTime(2030, 1, 1, 0, 0, 0, DateTimeKind.Utc);

			var status = await _service.VerifyDepartmentChainAsync(Dept, now);

			status.IsBroken.Should().BeFalse();
			status.RowsChecked.Should().Be(5);
			status.Sequence.Should().Be(5);
			_checkpoints.Rows[Dept].Sequence.Should().Be(5);
			_checkpoints.Rows[Dept].Hash.Should().Be(_ledger.All.Last().Hash);
			_checkpoints.Rows[Dept].VerifiedOn.Should().Be(now);
			(await _service.GetListAsync(Dept, list.CallbackListId, Admin)).Value.Chain.Verified.Should().BeTrue();

			// More rows verify from the start again and move the mark.
			await _service.RecordOutcomeAsync(Dept, list.CallbackListId, "ff2", CallbackChargeKinds.Declined, vacancy, null, null, null, null, Admin);
			(await _service.VerifyChainAsync(Dept, Admin)).Value.Sequence.Should().Be(6);

			// Hours edited in place: broken at that row; the checkpoint keeps its last good mark.
			_ledger.Change(accepted.CallbackListChargeId, r => r.Hours = 1m);
			status = await _service.VerifyDepartmentChainAsync(Dept, now.AddDays(1));
			status.IsBroken.Should().BeTrue();
			status.BrokenAtSequence.Should().Be(accepted.Sequence);
			_checkpoints.Rows[Dept].Sequence.Should().Be(6);
			_checkpoints.Rows[Dept].IsBroken.Should().BeTrue();
			(await _service.GetListAsync(Dept, list.CallbackListId, Admin)).Value.Chain.IsBroken.Should().BeTrue();
			(await _service.VerifyChainAsync(Dept, Plain)).Error.Should().Be(HiringErrors.NotAllowed);
		}

		// ---------------------------------------------------------------- outcomes, matching and chains

		[Test]
		public async Task Outcomes_follow_the_list_style_and_forced_hire_is_marked_mandatory()
		{
			var seniority = await SaveAsync(new CallbackListPolicy { Style = (int)CallbackListStyles.Seniority, RoleIds = { Firefighter } }, "Seniority");
			var rotation = await SaveAsync(new CallbackListPolicy
			{
				RoleIds = { Firefighter }, MoveIf = (int)(CallbackMoveOutcomes.Accepted | CallbackMoveOutcomes.ForcedHire), ForcedHireHours = (int)CallbackHoursCharges.Actual
			}, "Rotation");
			var vacancy = Vacancy();

			var accepted = await _service.RecordOutcomeAsync(Dept, seniority.CallbackListId, "ff1", CallbackChargeKinds.Accepted, vacancy, 3, 4, 5, null, Admin);
			accepted.Moves.Should().BeFalse("a seniority list never moves anyone");
			accepted.Hours.Should().Be(12m);
			accepted.StaffingVacancyId.Should().Be(vacancy.StaffingVacancyId);
			accepted.VacancyCampaignId.Should().Be(3);
			accepted.VacancyOfferId.Should().Be(4);
			accepted.CallbackListSnapshotId.Should().Be(5);
			var forced = await _service.RecordOutcomeAsync(Dept, rotation.CallbackListId, "ff1", CallbackChargeKinds.ForcedHire, vacancy, null, null, null, null, Admin);
			forced.Moves.Should().BeTrue();
			forced.Hours.Should().Be(12m);
			forced.Flags.Should().Be((int)CallbackChargeFlags.Mandatory);
			var skipped = await _service.RecordOutcomeAsync(Dept, rotation.CallbackListId, "ff2", CallbackChargeKinds.Skipped, vacancy, null, null, null,
				(int)VacancySkipReasons.OnLeave, Admin);
			skipped.Moves.Should().BeFalse();
			skipped.Hours.Should().Be(0m);
			skipped.ReasonCode.Should().Be((int)VacancySkipReasons.OnLeave);
			(await _service.RecordOutcomeAsync(Dept, rotation.CallbackListId, " ", CallbackChargeKinds.Accepted, vacancy, null, null, null, null, Admin)).Should().BeNull();
			(await _service.RecordOutcomeAsync(Dept, 999, "ff1", CallbackChargeKinds.Accepted, vacancy, null, null, null, null, Admin)).Should().BeNull();

			// A failed append is logged and returns nothing (the ledger never undoes the action).
			_ledger.AppendFault = _ => new InvalidOperationException("down");
			(await _service.RecordOutcomeAsync(Dept, rotation.CallbackListId, "ff2", CallbackChargeKinds.Accepted, vacancy, null, null, null, null, Admin)).Should().BeNull();
		}

		[Test]
		public async Task Lists_match_a_vacancy_by_fill_kind_role_group_and_shift_and_chains_resolve_in_order()
		{
			var second = await SaveAsync(new CallbackListPolicy { RoleIds = { Firefighter } }, "Second", 2);
			var first = await SaveAsync(new CallbackListPolicy { RoleIds = { Firefighter, Officer } }, "First", 1);
			await SaveAsync(new CallbackListPolicy { RoleIds = { Officer } }, "Officers", 0);
			await SaveAsync(new CallbackListPolicy { RoleIds = { Firefighter }, GroupIds = { 300 } }, "Other station", 0);
			var mandatory = await SaveAsync(new CallbackListPolicy { RoleIds = { Firefighter }, FillKinds = (int)CallbackFillKinds.Mandatory }, "Mandatory", 0);
			var otherShift = await _service.SaveListAsync(Dept, new CallbackListInput { Name = "B shift", ShiftId = ShiftId, Policy = new CallbackListPolicy() }, As(Admin));
			_lists.Change(otherShift.Value.CallbackListId, l => l.ShiftId = 11);
			var vacancy = Vacancy();
			vacancy.DepartmentGroupId = Station1;

			var voluntary = await _service.MatchListsAsync(vacancy, CallbackFillKinds.Voluntary);
			voluntary.Select(l => l.Name).Should().Equal("First", "Second");
			(await _service.MatchListsAsync(vacancy, CallbackFillKinds.Mandatory)).Select(l => l.Name).Should().Equal("Mandatory");
			(await _service.MatchListsAsync(vacancy, CallbackFillKinds.None)).Should().BeEmpty();
			(await _service.MatchListsAsync(null, CallbackFillKinds.Voluntary)).Should().BeEmpty();

			// Chains: next list, then forced hire; a list already on the chain is not repeated.
			var chained = new CallbackListPolicy { RoleIds = { Firefighter }, MandatoryListId = mandatory.CallbackListId };
			chained.Fallback.Add(new CallbackFallbackStep { Kind = (int)CallbackFallbackKinds.NextList, CallbackListId = second.CallbackListId });
			chained.Fallback.Add(new CallbackFallbackStep { Kind = (int)CallbackFallbackKinds.NextList, CallbackListId = second.CallbackListId });
			chained.Fallback.Add(new CallbackFallbackStep { Kind = (int)CallbackFallbackKinds.ForcedHire });
			(await _service.SaveListAsync(Dept, new CallbackListInput { CallbackListId = first.CallbackListId, Version = 1, Name = "First", Priority = 1, Policy = chained },
				As(Admin))).Error.Should().Be(HiringErrors.None);
			var (chain, forcedHireLast) = await _service.ResolveChainAsync(await _service.FindListAsync(Dept, first.CallbackListId), vacancy);
			chain.Select(l => l.Name).Should().Equal("First", "Second");
			forcedHireLast.Should().BeTrue();
			(await _service.FindListAsync(OtherDept, first.CallbackListId)).Should().BeNull();
			(await _service.FindListAsync(Dept, 0)).Should().BeNull();
		}

		// ---------------------------------------------------------------- the worker

		[Test]
		public async Task Scheduled_resets_are_claimed_once_wait_out_a_lapse_and_move_to_the_next_month()
		{
			var policy = Rotation();
			policy.ResetSchedule = (int)CallbackResetSchedules.Monthly;
			var list = await SaveAsync(policy);
			var due = new DateTime(2030, 3, 1, 0, 0, 0, DateTimeKind.Utc);
			_lists.Change(list.CallbackListId, l => l.NextResetOnUtc = due);
			var now = due.AddMinutes(4);

			_state = WorkforceProSubscriptionStates.None;
			(await _service.RunAsync(now)).Should().Be(0);
			_lists.Get(list.CallbackListId).NextResetOnUtc.Should().Be(due, "a lapsed department's reset waits");
			_state = WorkforceProSubscriptionStates.Active;

			var runs = await Task.WhenAll(Enumerable.Range(0, 4).Select(_ => Task.Run(() => _service.RunAsync(now))));

			runs.Sum().Should().Be(1, "one host claims the reset");
			Rows(list.CallbackListId, CallbackChargeKinds.Reset).Should().ContainSingle(r => r.ReasonCode == (int)CallbackResetReasons.Scheduled && r.ActorUserId == null);
			_snapshots.All.Should().ContainSingle(s => s.Purpose == (int)CallbackSnapshotPurposes.Reset);
			_lists.Get(list.CallbackListId).NextResetOnUtc.Should().Be(new DateTime(2030, 4, 1, 0, 0, 0, DateTimeKind.Utc));
			_lists.Get(list.CallbackListId).LastResetOn.Should().Be(now);
			_workflow.Should().Contain(e => e.Change == CallbackWorkflowChanges.CallbackListReset && e.ActorUserId == null);
			(await _service.RunAsync(now.AddMinutes(1))).Should().Be(0);
		}

		[Test]
		public async Task The_worker_syncs_on_its_minute_and_verifies_ledgers_weekly()
		{
			var list = await SaveAsync(Rotation());
			Member("ff5", new DateTime(2020, 1, 1));
			var hour = new DateTime(2030, 3, 1, 10, 0, 0, DateTimeKind.Utc);

			await _service.RunAsync(hour.AddMinutes(1));
			Rows(list.CallbackListId, CallbackChargeKinds.Placed).Should().HaveCount(4, "the sync runs on minute 2 of each ten");
			(await _service.RunAsync(hour.AddMinutes(CallbackListService.SyncMinute))).Should().Be(1);
			Rows(list.CallbackListId, CallbackChargeKinds.Placed).Last().UserId.Should().Be("ff5");

			_checkpoints.Rows.Should().BeEmpty();
			await _service.RunAsync(hour.AddMinutes(CallbackListService.VerifyMinute));
			_checkpoints.Rows[Dept].Sequence.Should().Be(5);
			var verifiedOn = _checkpoints.Rows[Dept].VerifiedOn;
			await _service.RunAsync(hour.AddHours(1).AddMinutes(CallbackListService.VerifyMinute));
			_checkpoints.Rows[Dept].VerifiedOn.Should().Be(verifiedOn, "verified less than a week ago");
			await _service.RunAsync(hour.AddDays(8).AddMinutes(CallbackListService.VerifyMinute));
			_checkpoints.Rows[Dept].VerifiedOn.Should().Be(hour.AddDays(8).AddMinutes(CallbackListService.VerifyMinute));

			// A lapsed department is not synced.
			_state = WorkforceProSubscriptionStates.None;
			Member("ff6", new DateTime(2021, 1, 1));
			await _service.RunAsync(hour.AddMinutes(12));
			Rows(list.CallbackListId, CallbackChargeKinds.Placed).Should().HaveCount(5);
		}
	}
}

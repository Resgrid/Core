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
	/// PR #602 review fixes (fork C1) to the ranking lists: previews fold the sync in memory, the oncoming-shift fallback follows the campaign's
	/// fill kind and a crew still on duty, members without seniority sort last both ways, cancellation is not an hours outage, re-seeds before
	/// placements, scheduled resets are retried until they commit (and claims move the version), resets bind their snapshot, manual resets record
	/// their date, corrections and moves are decided against the last row, moves take the list page's places, corrections only adjust hours the
	/// fold counts, the charges page reads only its own corrections, and the verify never writes a checkpoint over a later one.
	/// </summary>
	[TestFixture]
	public class CallbackListServicePr602C1Tests
	{
		private const int Dept = 7;
		private const int OtherDept = 8;
		private const int Firefighter = 4;
		private const int Officer = 6;
		private const int ShiftId = 10;
		private const string Admin = "admin";
		private const string Manager = "mgr";

		private FakeCallbackLists _lists;
		private FakeCallbackListMembers _config;
		private FakeCallbackLedger _ledger;
		private FakeCallbackCheckpoints _checkpoints;
		private FakeCallbackSnapshots _snapshots;
		private FakeVacancies _vacancies;
		private Mock<IDepartmentsService> _departments;
		private Mock<IShiftsService> _shifts;
		private Mock<ICallbackHoursSource> _worked;
		private CallbackListService _service;

		private readonly object _gate = new object();
		private Dictionary<string, DepartmentMember> _members;
		private Dictionary<string, List<PersonnelRole>> _rolesOf;
		private Dictionary<string, DateTime?> _dates;
		private Dictionary<string, (int Position, string Name)> _ranks;
		private HashSet<string> _unknownToSource;
		private List<ShiftDaySchedule> _days;
		private List<AuditEvent> _audits;

		[SetUp]
		public void SetUp()
		{
			_lists = new FakeCallbackLists();
			_config = new FakeCallbackListMembers();
			_ledger = new FakeCallbackLedger();
			_checkpoints = new FakeCallbackCheckpoints();
			_snapshots = new FakeCallbackSnapshots();
			_vacancies = new FakeVacancies();
			_members = new Dictionary<string, DepartmentMember>(StringComparer.OrdinalIgnoreCase);
			_rolesOf = new Dictionary<string, List<PersonnelRole>>(StringComparer.OrdinalIgnoreCase);
			_dates = new Dictionary<string, DateTime?>(StringComparer.OrdinalIgnoreCase);
			_ranks = new Dictionary<string, (int, string)>(StringComparer.OrdinalIgnoreCase);
			_unknownToSource = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
			_days = new List<ShiftDaySchedule>();
			_audits = new List<AuditEvent>();

			Member(Admin, null, role: 0, isAdmin: true);
			Member(Manager, null, role: Officer);
			Member("ff1", new DateTime(2001, 1, 1));
			Member("ff2", new DateTime(2005, 6, 1));
			Member("ff3", new DateTime(2010, 9, 15));
			Member("ff4", new DateTime(2015, 1, 1));

			var access = new Mock<IWorkforceProAccessService>();
			access.Setup(a => a.GetAccessAsync(It.IsAny<int>())).ReturnsAsync((int departmentId) => new WorkforceProAccess
			{
				DepartmentId = departmentId, Offered = true, State = WorkforceProSubscriptionStates.Active, Packs = 1, PackSize = 10,
				SeatHolderUserIds = new HashSet<string>(new[] { Admin, Manager }, StringComparer.OrdinalIgnoreCase)
			});
			var flags = new Mock<IFeatureToggleService>();
			flags.Setup(f => f.EvaluateFreshAsync(FeatureFlagKeys.WorkforceHiringAssistant, It.IsAny<int>()))
				.ReturnsAsync(new FeatureFlagEvaluation { Key = FeatureFlagKeys.WorkforceHiringAssistant, IsEnabled = true });

			_departments = new Mock<IDepartmentsService>();
			_departments.Setup(d => d.GetDepartmentMemberAsync(It.IsAny<string>(), It.IsAny<int>(), It.IsAny<bool>())).ReturnsAsync((string userId, int departmentId, bool _) =>
				userId != null && departmentId == Dept && _members.TryGetValue(userId, out var member) ? member : null);
			_departments.Setup(d => d.GetAllMembersForDepartmentAsync(Dept)).ReturnsAsync(() => _members.Values.ToList());
			_departments.Setup(d => d.GetDepartmentByIdAsync(Dept, It.IsAny<bool>()))
				.ReturnsAsync(new Department { DepartmentId = Dept, ManagingUserId = Admin, AdminUsers = new List<string> { Admin }, TimeZone = "UTC" });
			_departments.Setup(d => d.GetAllPersonnelNamesForDepartmentAsync(Dept)).ReturnsAsync(() =>
				_members.Keys.Select(u => new PersonName { UserId = u, FirstName = "Name", LastName = u }).ToList());

			var groups = new Mock<IDepartmentGroupsService>();
			groups.Setup(g => g.GetAllGroupAdminsByDepartmentIdAsync(Dept)).ReturnsAsync(new List<DepartmentGroupMember>());
			groups.Setup(g => g.GetGroupIdsForAllUsersInDepartmentAsync(Dept)).ReturnsAsync(new Dictionary<string, int>());

			var roles = new Mock<IPersonnelRolesService>();
			roles.Setup(r => r.GetRolesForUserAsync(It.IsAny<string>(), Dept)).ReturnsAsync((string userId, int _) =>
				_rolesOf.TryGetValue(userId, out var held) ? held.ToList() : new List<PersonnelRole>());
			roles.Setup(r => r.GetAllRolesForUsersInDepartmentAsync(Dept)).ReturnsAsync(() => new Dictionary<string, List<PersonnelRole>>(_rolesOf));

			var permissions = new Mock<IPermissionsService>();
			permissions.Setup(p => p.GetPermissionByDepartmentTypeAsync(Dept, PermissionTypes.ManageCallbackLists)).ReturnsAsync((Permission)null);

			_shifts = new Mock<IShiftsService>();
			_shifts.Setup(s => s.GetShiftByIdAsync(ShiftId)).ReturnsAsync(new Shift { ShiftId = ShiftId, DepartmentId = Dept, Name = "A Shift" });
			_shifts.Setup(s => s.GetAllShiftsByDepartmentAsync(Dept)).ReturnsAsync(new List<Shift> { new Shift { ShiftId = ShiftId, DepartmentId = Dept, Name = "A Shift" } });
			_shifts.Setup(s => s.GetShiftDaySchedulesOverlappingAsync(Dept, It.IsAny<DateTime>(), It.IsAny<DateTime>())).ReturnsAsync(() => _days.ToList());

			var events = new Mock<IEventAggregator>();
			events.Setup(e => e.SendMessage(It.IsAny<AuditEvent>())).Callback<AuditEvent>(e => { lock (_gate) _audits.Add(e); });

			// The seniority source: by date (none last), then user id; rank first: by rank place, then date. Members it does not know are left out.
			var seniority = new Mock<ICallbackSenioritySource>();
			seniority.Setup(s => s.GetSeniorityOrderAsync(Dept, It.IsAny<IReadOnlyCollection<string>>(), It.IsAny<bool>(), It.IsAny<CancellationToken>()))
				.ReturnsAsync((int _, IReadOnlyCollection<string> userIds, bool rankFirst, CancellationToken _) =>
				{
					var rows = userIds.Where(u => !_unknownToSource.Contains(u)).Select(u => new CallbackSeniorityStanding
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
			var positions = new Mock<IShiftPositionsService>();
			positions.Setup(p => p.GetCoveragesAsync(Dept)).ReturnsAsync(new List<PersonnelRoleCoverage>());
			positions.Setup(p => p.GetPositionsAsync(Dept, It.IsAny<int>())).ReturnsAsync(new List<ShiftPosition>());
			var availability = new Mock<IMemberAvailabilityService>();
			availability.Setup(a => a.GetLaborClassesOnAsync(Dept, It.IsAny<DateTime>(), null)).ReturnsAsync(new List<MemberLaborClass>());

			_service = new CallbackListService(_lists, _config, _ledger, _checkpoints, _snapshots, _vacancies, new FakeOffers(), new FakeCampaigns(), access.Object,
				flags.Object, _departments.Object, groups.Object, roles.Object, permissions.Object, _shifts.Object, events.Object, seniority.Object, _worked.Object,
				new Lazy<IShiftPositionsService>(() => positions.Object), new Lazy<IMemberAvailabilityService>(() => availability.Object));
		}

		// ---------------------------------------------------------------- helpers

		private void Member(string userId, DateTime? since, int role = Firefighter, bool isAdmin = false)
		{
			_members[userId] = new DepartmentMember { DepartmentId = Dept, UserId = userId, IsAdmin = isAdmin };
			_rolesOf[userId] = role == 0 ? new List<PersonnelRole>() : new List<PersonnelRole> { new PersonnelRole { PersonnelRoleId = role, DepartmentId = Dept } };
			_dates[userId] = since;
		}

		private static VacancyActor As(string userId) => new VacancyActor(userId, "10.0.0.1", "tests");

		private static CallbackListPolicy Rotation() => new CallbackListPolicy
		{
			Style = (int)CallbackListStyles.Rotating,
			RoleIds = { Firefighter },
			NewMemberPlacement = (int)CallbackNewMemberPlacements.BySeniority
		};

		private async Task<CallbackList> SaveAsync(CallbackListPolicy policy, string name = "Overtime", int priority = 0, int? shiftId = null)
		{
			var outcome = await _service.SaveListAsync(Dept, new CallbackListInput { Name = name, Priority = priority, ShiftId = shiftId, Policy = policy }, As(Admin));
			outcome.Error.Should().Be(HiringErrors.None, string.Join(",", outcome.PolicyErrors));
			return outcome.Value;
		}

		private List<CallbackListCharge> Rows(int listId, CallbackChargeKinds? kind = null) =>
			_ledger.All.Where(r => r.CallbackListId == listId && (!kind.HasValue || r.Kind == (int)kind.Value)).ToList();

		private async Task<List<string>> RankingAsync(int listId)
		{
			var detail = await _service.GetListAsync(Dept, listId, Admin);
			detail.Error.Should().Be(HiringErrors.None);
			return detail.Value.Ranking.Select(l => l.UserId).ToList();
		}

		private StaffingVacancy Vacancy() => _vacancies.InsertAsync(new StaffingVacancy
		{
			DepartmentId = Dept,
			ShiftId = ShiftId,
			RoleId = Firefighter,
			StartsOnUtc = DateTime.UtcNow.Date.AddDays(2).AddHours(7),
			EndsOnUtc = DateTime.UtcNow.Date.AddDays(2).AddHours(19),
			Status = (int)VacancyStatuses.Open,
			CreatedOn = DateTime.UtcNow
		}, CancellationToken.None, true).Result;

		private ShiftDaySchedule Day(int shiftId, DateTime startsOnUtc) => new ShiftDaySchedule
		{
			Day = new ShiftDay { ShiftId = shiftId },
			StartsOnUtc = startsOnUtc,
			EndsOnUtc = startsOnUtc.AddHours(12)
		};

		private async Task<CallbackList> BoundAsync(string name, int shiftId, CallbackFillKinds kinds)
		{
			var list = await SaveAsync(new CallbackListPolicy { RoleIds = { Firefighter }, FillKinds = (int)kinds }, name, 0, ShiftId);
			_lists.Change(list.CallbackListId, l => l.ShiftId = shiftId);
			return list;
		}

		// ---------------------------------------------------------------- CR005: previews write nothing

		[Test]
		public async Task A_preview_ranks_the_sync_in_memory_and_leaves_the_ledger_as_it_is()
		{
			var list = await SaveAsync(Rotation());
			var written = _ledger.All.Count;
			var tail = _ledger.All.Max(r => r.Sequence);
			Member("ff0", new DateTime(2003, 1, 1));
			_rolesOf["ff3"] = new List<PersonnelRole>();

			var preview = await _service.RankForVacancyAsync(Dept, list.CallbackListId, null, Admin, CancellationToken.None, preview: true);

			preview.Entries.Select(e => e.UserId).Should().Equal(new[] { "ff1", "ff0", "ff2", "ff4" }, "the joiner at their seniority place, the leaver gone");
			preview.ChargeSequence.Should().Be(tail, "the ledger's tail, not the in-memory rows'");
			_ledger.All.Should().HaveCount(written, "a preview writes no placements or removals");

			var start = await _service.RankForVacancyAsync(Dept, list.CallbackListId, null, Admin);

			start.Entries.Select(e => e.UserId).Should().Equal("ff1", "ff0", "ff2", "ff4");
			Rows(list.CallbackListId, CallbackChargeKinds.Placed).Last().UserId.Should().Be("ff0");
			Rows(list.CallbackListId, CallbackChargeKinds.Removed).Select(r => r.UserId).Should().Equal("ff3");
			start.ChargeSequence.Should().Be(_ledger.All.Max(r => r.Sequence));
		}

		// ---------------------------------------------------------------- CR006 / CR104: the oncoming shift's list

		[Test]
		public async Task The_oncoming_shift_list_follows_the_campaign_fill_kind()
		{
			var policy = new CallbackListPolicy { RoleIds = { Firefighter }, FillKinds = (int)(CallbackFillKinds.Voluntary | CallbackFillKinds.Mandatory) };
			policy.Fallback.Add(new CallbackFallbackStep { Kind = (int)CallbackFallbackKinds.OncomingShiftList });
			var primary = await SaveAsync(policy, "Primary");
			await BoundAsync("B voluntary", 11, CallbackFillKinds.Voluntary);
			await BoundAsync("C mandatory", 12, CallbackFillKinds.Mandatory);
			var vacancy = Vacancy();
			_days.Add(Day(11, vacancy.EndsOnUtc));
			_days.Add(Day(12, vacancy.EndsOnUtc.AddHours(1)));
			var from = await _service.FindListAsync(Dept, primary.CallbackListId);

			(await _service.ResolveChainAsync(from, vacancy, CallbackFillKinds.Mandatory)).Lists.Select(l => l.Name)
				.Should().Equal(new[] { "Primary", "C mandatory" }, "a mandatory campaign never falls back to a voluntary-only list");
			(await _service.ResolveChainAsync(from, vacancy, CallbackFillKinds.Voluntary)).Lists.Select(l => l.Name).Should().Equal("Primary", "B voluntary");
			(await _service.ResolveChainAsync(from, vacancy)).Lists.Select(l => l.Name)
				.Should().Equal(new[] { "Primary", "B voluntary" }, "no fill kind given: any kind of the primary list, as before");
		}

		[Test]
		public async Task A_crew_still_on_duty_when_the_seat_ends_is_not_the_oncoming_crew()
		{
			var policy = new CallbackListPolicy { RoleIds = { Firefighter } };
			policy.Fallback.Add(new CallbackFallbackStep { Kind = (int)CallbackFallbackKinds.OncomingShiftList });
			var primary = await SaveAsync(policy, "Primary");
			await BoundAsync("On duty", 11, CallbackFillKinds.Voluntary);
			await BoundAsync("Oncoming", 12, CallbackFillKinds.Voluntary);
			var vacancy = Vacancy();
			_days.Add(Day(11, vacancy.EndsOnUtc.AddMinutes(-15)));
			_days.Add(Day(12, vacancy.EndsOnUtc.AddHours(1)));

			var (chain, _) = await _service.ResolveChainAsync(await _service.FindListAsync(Dept, primary.CallbackListId), vacancy, CallbackFillKinds.Voluntary);

			chain.Select(l => l.Name).Should().Equal("Primary", "Oncoming");
		}

		// ---------------------------------------------------------------- CR103: no seniority sorts last both ways

		[Test]
		public async Task A_member_the_seniority_source_leaves_out_sorts_last_whichever_way_the_list_seeds()
		{
			Member("ff9", new DateTime(2012, 1, 1));
			_unknownToSource.Add("ff9");
			var policy = new CallbackListPolicy { Style = (int)CallbackListStyles.Seniority, RoleIds = { Firefighter } };
			var list = await SaveAsync(policy);
			(await RankingAsync(list.CallbackListId)).Should().Equal("ff1", "ff2", "ff3", "ff4", "ff9");

			policy.SeedSource = (int)CallbackSeedSources.LeastSeniorFirst;
			(await _service.SaveListAsync(Dept, new CallbackListInput { CallbackListId = list.CallbackListId, Version = 1, Name = "Overtime", Policy = policy }, As(Admin)))
				.Error.Should().Be(HiringErrors.None);

			(await RankingAsync(list.CallbackListId)).Should().Equal(new[] { "ff4", "ff3", "ff2", "ff1", "ff9" }, "not first: unknown seniority is never the least senior");
		}

		// ---------------------------------------------------------------- CR102: a cancelled read is not an hours outage

		[Test]
		public async Task A_cancelled_worked_hours_read_stops_the_ranking_and_an_outage_still_ranks()
		{
			var list = await SaveAsync(new CallbackListPolicy
			{
				Style = (int)CallbackListStyles.HoursBased, HoursBasis = (int)CallbackHoursBases.ChargedPlusWorked, RoleIds = { Firefighter }
			});
			using var cancel = new CancellationTokenSource();
			_worked.Setup(w => w.GetWorkedHoursAsync(Dept, It.IsAny<DateTime>(), It.IsAny<DateTime>(), It.IsAny<CancellationToken>()))
				.Returns((int _, DateTime _, DateTime _, CancellationToken token) =>
				{
					cancel.Cancel();
					token.ThrowIfCancellationRequested();
					return Task.FromResult(new Dictionary<string, decimal>());
				});

			Func<Task> ranked = () => _service.RankForVacancyAsync(Dept, list.CallbackListId, null, Admin, cancel.Token);

			await ranked.Should().ThrowAsync<OperationCanceledException>();

			// The source's own timeout (the caller did not cancel) is an outage: ranked from the ledger alone.
			_worked.Setup(w => w.GetWorkedHoursAsync(Dept, It.IsAny<DateTime>(), It.IsAny<DateTime>(), It.IsAny<CancellationToken>()))
				.ThrowsAsync(new TaskCanceledException("timed out"));
			(await _service.RankForVacancyAsync(Dept, list.CallbackListId, null, Admin)).Entries.Should().HaveCount(4);
		}

		// ---------------------------------------------------------------- CR013: re-seeds before placements

		[Test]
		public async Task A_rank_added_above_members_reseeds_them_before_the_joiner_is_placed()
		{
			_ranks["ff1"] = (1, "Captain");
			_ranks["ff2"] = (2, "Lieutenant");
			_ranks["ff3"] = (2, "Lieutenant");
			_ranks["ff4"] = (3, "Firefighter");
			var policy = Rotation();
			policy.RankFirst = true;
			var list = await SaveAsync(policy);
			(await RankingAsync(list.CallbackListId)).Should().Equal("ff1", "ff2", "ff3", "ff4");

			// A rank between Captain and Lieutenant: the later ranks' places move down one, and a member joins at the new rank.
			_ranks["ff2"] = (3, "Lieutenant");
			_ranks["ff3"] = (3, "Lieutenant");
			_ranks["ff4"] = (4, "Firefighter");
			Member("ff0", new DateTime(2020, 1, 1));
			_ranks["ff0"] = (2, "Engineer");

			(await RankingAsync(list.CallbackListId)).Should().Equal(new[] { "ff1", "ff0", "ff2", "ff3", "ff4" }, "the joiner outranks the lieutenants");
			var placed = Rows(list.CallbackListId, CallbackChargeKinds.Placed);
			var joiner = placed.Single(r => r.UserId == "ff0");
			placed.Where(r => (r.Flags & (int)CallbackChargeFlags.Reseed) != 0).Select(r => r.UserId).Should().BeEquivalentTo("ff2", "ff3", "ff4");
			placed.Where(r => (r.Flags & (int)CallbackChargeFlags.Reseed) != 0).Should().OnlyContain(r => r.Sequence < joiner.Sequence);
		}

		// ---------------------------------------------------------------- CR008 / CR163: scheduled resets retried until they commit

		[Test]
		public async Task A_failed_scheduled_reset_holds_a_lease_and_is_retried_and_claims_move_the_version()
		{
			var policy = Rotation();
			policy.ResetSchedule = (int)CallbackResetSchedules.Monthly;
			var list = await SaveAsync(policy);
			var due = new DateTime(2030, 3, 1, 0, 0, 0, DateTimeKind.Utc);
			_lists.Change(list.CallbackListId, l => l.NextResetOnUtc = due);
			var version = _lists.Get(list.CallbackListId).Version;
			var lastReset = _lists.Get(list.CallbackListId).LastResetOn;
			var now = due.AddMinutes(4);
			_ledger.AppendFault = r => r.Kind == (int)CallbackChargeKinds.Reset ? new InvalidOperationException("down") : null;

			(await _service.RunAsync(now)).Should().Be(0);

			var held = _lists.Get(list.CallbackListId);
			held.NextResetOnUtc.Should().Be(now + CallbackListService.ResetLease, "the claim is a lease, not the next period");
			held.LastResetOn.Should().Be(lastReset, "nothing was reset");
			held.Version.Should().Be(version + 1, "a claim moves the version");
			Rows(list.CallbackListId, CallbackChargeKinds.Reset).Should().BeEmpty();
			(await _service.SaveListAsync(Dept, new CallbackListInput { CallbackListId = list.CallbackListId, Version = version, Name = "Overtime", Policy = policy },
				As(Admin))).Error.Should().Be(HiringErrors.Conflict, "an edit read before the claim does not write the schedule back");
			(await _service.RunAsync(now.AddMinutes(5))).Should().Be(0, "the lease holds the list");

			_ledger.AppendFault = null;
			var retry = now + CallbackListService.ResetLease + TimeSpan.FromMinutes(1);
			(await _service.RunAsync(retry)).Should().Be(1);

			var reset = Rows(list.CallbackListId, CallbackChargeKinds.Reset).Should().ContainSingle().Subject;
			reset.ReasonCode.Should().Be((int)CallbackResetReasons.Scheduled);
			var after = _lists.Get(list.CallbackListId);
			after.NextResetOnUtc.Should().Be(new DateTime(2030, 4, 1, 0, 0, 0, DateTimeKind.Utc));
			after.LastResetOn.Should().Be(retry);
			after.Version.Should().Be(version + 3, "the retry's claim and its completion");
		}

		[Test]
		public async Task A_scheduled_reset_whose_host_stopped_after_the_row_is_not_reset_twice()
		{
			var policy = Rotation();
			policy.ResetSchedule = (int)CallbackResetSchedules.Monthly;
			var list = await SaveAsync(policy);
			var due = new DateTime(2030, 3, 1, 0, 0, 0, DateTimeKind.Utc);
			var next = new DateTime(2030, 4, 1, 0, 0, 0, DateTimeKind.Utc);
			_lists.Change(list.CallbackListId, l => l.NextResetOnUtc = due);
			var now = due.AddMinutes(4);
			(await _service.RunAsync(now)).Should().Be(1);
			var reset = Rows(list.CallbackListId, CallbackChargeKinds.Reset).Single();
			reset.SortValue.Should().Be(next.Ticks, "the period it ends");
			reset.CallbackListSnapshotId.Should().Be(_snapshots.All.Single().CallbackListSnapshotId);

			// The host stopped after the row and before moving the schedule: the lease runs out and the list falls due again.
			_lists.Change(list.CallbackListId, l => l.NextResetOnUtc = now + CallbackListService.ResetLease);
			(await _service.RunAsync(now + CallbackListService.ResetLease + TimeSpan.FromMinutes(1))).Should().Be(0);

			Rows(list.CallbackListId, CallbackChargeKinds.Reset).Should().ContainSingle();
			_snapshots.All.Should().ContainSingle();
			_lists.Get(list.CallbackListId).NextResetOnUtc.Should().Be(next);
			_lists.Get(list.CallbackListId).LastResetOn.Should().Be(reset.OccurredUtc);
		}

		// ---------------------------------------------------------------- CR108 / CR107: the reset's snapshot and date

		[Test]
		public async Task A_reset_raced_by_another_row_snapshots_again_and_names_the_snapshot_and_a_manual_reset_records_its_date()
		{
			var list = await SaveAsync(Rotation());
			var vacancy = Vacancy();
			var raced = false;
			_ledger.BeforeConditionalAppend = row =>
			{
				if (raced || row.Kind != (int)CallbackChargeKinds.Reset)
					return;
				raced = true;
				_service.RecordOutcomeAsync(Dept, list.CallbackListId, "ff1", CallbackChargeKinds.Accepted, vacancy, null, null, null, null, Manager)
					.GetAwaiter().GetResult().Should().NotBeNull();
			};
			var before = _lists.Get(list.CallbackListId);

			var reset = await _service.ResetListAsync(Dept, list.CallbackListId, As(Admin));

			reset.Error.Should().Be(HiringErrors.None);
			_snapshots.All.Should().HaveCount(2, "the first snapshot no longer read the list's last row");
			var bound = _snapshots.All.Single(s => s.CallbackListSnapshotId == reset.Value.CallbackListSnapshotId);
			bound.ChargeSequence.Should().Be(reset.Value.Sequence - 1, "the order just before the reset");
			var replay = CallbackSnapshots.Replay(bound, _ledger.All);
			replay.IsIntact.Should().BeTrue();
			replay.Entries.Select(e => e.UserId).Should().Equal(new[] { "ff2", "ff3", "ff4", "ff1" }, "the accepted outcome that raced the reset is in it");
			_audits.Count(a => a.Type == AuditLogTypes.CallbackListReset).Should().Be(1);

			var after = _lists.Get(list.CallbackListId);
			after.LastResetOn.Should().Be(reset.Value.OccurredUtc);
			after.NextResetOnUtc.Should().Be(before.NextResetOnUtc, "a manual reset leaves the schedule");
			after.Version.Should().Be(before.Version);
		}

		// ---------------------------------------------------------------- CR010 / CR109 / CR105: corrections

		[Test]
		public async Task Corrections_racing_each_other_are_decided_one_after_the_other()
		{
			var policy = CallbackListPresets.Get(CallbackListPresets.LowestHours).Policy;
			policy.RoleIds = new List<int> { Firefighter };
			var list = await SaveAsync(policy);
			var charge = await _service.RecordOutcomeAsync(Dept, list.CallbackListId, "ff1", CallbackChargeKinds.Accepted, Vacancy(), null, null, null, null, Admin);
			charge.Hours.Should().Be(12m);
			const int reason = (int)CallbackCorrectionReasons.WrongHours;
			Action<CallbackListCharge> race(CallbackListCharge other)
			{
				var done = false;
				return row =>
				{
					if (done || row.Kind != (int)CallbackChargeKinds.Correction)
						return;
					done = true;
					_ledger.AppendAsync(other).GetAwaiter().GetResult().Should().NotBeNull();
				};
			}
			CallbackListCharge Correction(decimal hours, bool isVoid) => new CallbackListCharge
			{
				DepartmentId = Dept, CallbackListId = list.CallbackListId, UserId = "ff1", Kind = (int)CallbackChargeKinds.Correction, Hours = hours,
				Flags = isVoid ? (int)CallbackChargeFlags.Void : 0, CorrectsChargeId = charge.CallbackListChargeId, ReasonCode = reason, ActorUserId = Manager,
				OccurredUtc = DateTime.UtcNow
			};

			// Another manager's -10 lands first: this -10 would take the hours below zero.
			_ledger.BeforeConditionalAppend = race(Correction(-10m, false));
			(await _service.CorrectChargeAsync(Dept, charge.CallbackListChargeId, false, -10m, reason, As(Admin))).Error.Should().Be(HiringErrors.InvalidPosition);
			Rows(list.CallbackListId, CallbackChargeKinds.Correction).Should().ContainSingle();

			// An unrelated row lands first: decided again and written.
			_ledger.BeforeConditionalAppend = race(new CallbackListCharge
			{
				DepartmentId = Dept, CallbackListId = list.CallbackListId, UserId = "ff2", Kind = (int)CallbackChargeKinds.Declined, OccurredUtc = DateTime.UtcNow
			});
			(await _service.CorrectChargeAsync(Dept, charge.CallbackListChargeId, false, -1m, reason, As(Admin))).Error.Should().Be(HiringErrors.None);

			// A void lands first: the charge takes no more corrections.
			_ledger.BeforeConditionalAppend = race(Correction(0m, true));
			(await _service.CorrectChargeAsync(Dept, charge.CallbackListChargeId, false, -1m, reason, As(Admin))).Error.Should().Be(HiringErrors.InvalidPosition);
			Rows(list.CallbackListId, CallbackChargeKinds.Correction).Should().HaveCount(3);
		}

		[Test]
		public async Task Hours_adjustments_are_refused_on_rows_whose_hours_the_list_never_counts()
		{
			var list = await SaveAsync(Rotation());
			const int reason = (int)CallbackCorrectionReasons.WrongHours;
			var skipped = await _service.RecordOutcomeAsync(Dept, list.CallbackListId, "ff2", CallbackChargeKinds.Skipped, Vacancy(), null, null, null,
				(int)VacancySkipReasons.OnLeave, Admin);
			(await _service.CorrectChargeAsync(Dept, skipped.CallbackListChargeId, false, 2m, reason, As(Admin))).Error.Should().Be(HiringErrors.InvalidPosition);
			(await _service.CorrectChargeAsync(Dept, skipped.CallbackListChargeId, true, 0m, (int)CallbackCorrectionReasons.RecordedInError, As(Admin)))
				.Error.Should().Be(HiringErrors.None, "a void still records the row was wrong");

			_dates["ff4"] = new DateTime(1999, 1, 1);
			await RankingAsync(list.CallbackListId);
			var reseed = Rows(list.CallbackListId, CallbackChargeKinds.Placed).Single(r => (r.Flags & (int)CallbackChargeFlags.Reseed) != 0);
			(await _service.CorrectChargeAsync(Dept, reseed.CallbackListChargeId, false, 1m, reason, As(Admin))).Error.Should().Be(HiringErrors.InvalidPosition);

			var placed = Rows(list.CallbackListId, CallbackChargeKinds.Placed).First(r => r.UserId == "ff3");
			(await _service.CorrectChargeAsync(Dept, placed.CallbackListChargeId, false, 1m, reason, As(Admin))).Error.Should().Be(HiringErrors.None,
				"a placement's starting hours are counted");
		}

		[Test]
		public async Task A_charges_page_marks_its_rows_corrected_by_corrections_off_the_page()
		{
			var policy = CallbackListPresets.Get(CallbackListPresets.LowestHours).Policy;
			policy.RoleIds = new List<int> { Firefighter };
			var list = await SaveAsync(policy);
			var charge = await _service.RecordOutcomeAsync(Dept, list.CallbackListId, "ff1", CallbackChargeKinds.Accepted, Vacancy(), null, null, null, null, Admin);
			const int reason = (int)CallbackCorrectionReasons.WrongHours;
			(await _service.CorrectChargeAsync(Dept, charge.CallbackListChargeId, false, -2m, reason, As(Admin))).Error.Should().Be(HiringErrors.None);
			(await _service.CorrectChargeAsync(Dept, charge.CallbackListChargeId, true, 0m, reason, As(Admin))).Error.Should().Be(HiringErrors.None);

			var page = (await _service.GetChargesAsync(Dept, list.CallbackListId, Admin, "ff1", 2, 1)).Value;

			var line = page.Should().ContainSingle().Subject;
			line.Charge.CallbackListChargeId.Should().Be(charge.CallbackListChargeId);
			line.IsCorrected.Should().BeTrue();
			line.IsVoided.Should().BeTrue();
			(await _ledger.GetCorrectionsForAsync(Dept, new[] { charge.CallbackListChargeId })).Should().HaveCount(2);
			(await _ledger.GetCorrectionsForAsync(OtherDept, new[] { charge.CallbackListChargeId })).Should().BeEmpty();
		}

		// ---------------------------------------------------------------- CR106: moves take the list page's places

		[Test]
		public async Task A_move_takes_the_place_the_list_page_shows_with_exempt_members_left_out()
		{
			var list = await SaveAsync(Rotation());
			const int reason = (int)CallbackOverrideReasons.SupervisorChoice;
			(await _service.SetMemberAsync(Dept, list.CallbackListId, "ff1", 1, true, (int)CallbackExemptReasons.LightDuty, As(Admin))).Error.Should().Be(HiringErrors.None);
			(await RankingAsync(list.CallbackListId)).Should().Equal("ff2", "ff3", "ff4");

			(await _service.MoveMemberAsync(Dept, list.CallbackListId, "ff4", 4, reason, As(Admin))).Error.Should().Be(HiringErrors.InvalidPosition,
				"the page shows three places");
			var moved = await _service.MoveMemberAsync(Dept, list.CallbackListId, "ff4", 2, reason, As(Admin));

			moved.Error.Should().Be(HiringErrors.None);
			(await RankingAsync(list.CallbackListId)).Should().Equal("ff2", "ff4", "ff3");
			moved.Value.SortValue.Should().Be(3, "the fold place behind the exempt member that shows as place 2");
			var audit = _audits.Last(a => a.Type == AuditLogTypes.CallbackListChanged);
			JObject.Parse(audit.Before)["Position"].Value<int>().Should().Be(3);
			JObject.Parse(audit.After)["Position"].Value<int>().Should().Be(2);
		}

		[Test]
		public async Task A_move_the_tiers_cannot_give_is_refused()
		{
			var policy = Rotation();
			policy.UseTiers = true;
			var list = await SaveAsync(policy);
			const int reason = (int)CallbackOverrideReasons.SupervisorChoice;
			(await _service.SetMemberAsync(Dept, list.CallbackListId, "ff1", 2, false, 0, As(Admin))).Error.Should().Be(HiringErrors.None);
			(await RankingAsync(list.CallbackListId)).Should().Equal("ff2", "ff3", "ff4", "ff1");

			(await _service.MoveMemberAsync(Dept, list.CallbackListId, "ff1", 1, reason, As(Admin))).Error.Should().Be(HiringErrors.InvalidPosition,
				"a second-tier member cannot be shown above the first tier");
			Rows(list.CallbackListId, CallbackChargeKinds.ManualMove).Should().BeEmpty();

			(await _service.MoveMemberAsync(Dept, list.CallbackListId, "ff4", 1, reason, As(Admin))).Error.Should().Be(HiringErrors.None);
			(await RankingAsync(list.CallbackListId)).Should().Equal("ff4", "ff2", "ff3", "ff1");
		}

		[Test]
		public async Task A_move_raced_by_another_row_is_decided_again()
		{
			var list = await SaveAsync(Rotation());
			var vacancy = Vacancy();
			var raced = false;
			_ledger.BeforeConditionalAppend = row =>
			{
				if (raced || row.Kind != (int)CallbackChargeKinds.ManualMove)
					return;
				raced = true;
				_service.RecordOutcomeAsync(Dept, list.CallbackListId, "ff2", CallbackChargeKinds.Accepted, vacancy, null, null, null, null, Manager)
					.GetAwaiter().GetResult().Should().NotBeNull();
			};

			var moved = await _service.MoveMemberAsync(Dept, list.CallbackListId, "ff4", 1, (int)CallbackOverrideReasons.SupervisorChoice, As(Admin));

			moved.Error.Should().Be(HiringErrors.None);
			Rows(list.CallbackListId, CallbackChargeKinds.ManualMove).Should().ContainSingle();
			(await RankingAsync(list.CallbackListId)).Should().Equal("ff4", "ff1", "ff3", "ff2");
		}

		// ---------------------------------------------------------------- CR011 / CR007 / CR101: the verify

		[Test]
		public async Task A_verify_never_writes_its_checkpoint_over_one_committed_after_it_read()
		{
			var list = await SaveAsync(Rotation());
			await _service.RecordOutcomeAsync(Dept, list.CallbackListId, "ff1", CallbackChargeKinds.Accepted, Vacancy(), null, null, null, null, Admin);
			var tail = _ledger.All.Last();
			var now = new DateTime(2030, 1, 1, 0, 0, 0, DateTimeKind.Utc);

			// Another verify commits between this one's read and write: this one verifies again from it.
			var first = true;
			_checkpoints.BeforeConditionalWrite = _ =>
			{
				if (!first)
					return;
				first = false;
				_checkpoints.Rows[Dept] = new CallbackChargeChainCheckpoint { DepartmentId = Dept, Sequence = tail.Sequence, Hash = tail.Hash, VerifiedOn = now.AddMinutes(1) };
			};
			var status = await _service.VerifyDepartmentChainAsync(Dept, now);
			status.IsBroken.Should().BeFalse();
			status.Sequence.Should().Be(tail.Sequence);
			_checkpoints.Rows[Dept].Sequence.Should().Be(tail.Sequence);

			// Other verifies keep committing first: theirs stands, this one's result is never written over it.
			var later = now.AddDays(3);
			_checkpoints.BeforeConditionalWrite = _ =>
			{
				var stored = _checkpoints.Rows[Dept];
				_checkpoints.Rows[Dept] = new CallbackChargeChainCheckpoint
				{
					DepartmentId = Dept, Sequence = stored.Sequence + 1, Hash = stored.Hash, VerifiedOn = later, IsBroken = stored.IsBroken
				};
			};
			status = await _service.VerifyDepartmentChainAsync(Dept, now.AddDays(1));
			_checkpoints.Rows[Dept].VerifiedOn.Should().Be(later);
			status.Sequence.Should().Be(_checkpoints.Rows[Dept].Sequence);
		}

		[Test]
		public async Task The_weekly_verify_covers_a_checkpoint_left_without_rows_and_goes_on_past_an_unreadable_checkpoint()
		{
			await SaveAsync(Rotation());
			var old = new DateTime(2029, 1, 1, 0, 0, 0, DateTimeKind.Utc);
			_checkpoints.Rows[OtherDept] = new CallbackChargeChainCheckpoint { DepartmentId = OtherDept, Sequence = 9, Hash = new string('a', 64), VerifiedOn = old };
			_checkpoints.GetFault = d => d == 3 ? new TimeoutException("checkpoint store") : null;
			_checkpoints.Rows[3] = new CallbackChargeChainCheckpoint { DepartmentId = 3, Sequence = 0, Hash = CallbackChargeChain.Genesis, VerifiedOn = old };
			var hour = new DateTime(2030, 3, 1, 10, 0, 0, DateTimeKind.Utc);

			await _service.RunAsync(hour.AddMinutes(CallbackListService.VerifyMinute));

			_checkpoints.Rows[OtherDept].IsBroken.Should().BeTrue("its rows are gone from under the checkpoint");
			_checkpoints.Rows[OtherDept].VerifiedOn.Should().Be(hour.AddMinutes(CallbackListService.VerifyMinute));
			_checkpoints.Rows[Dept].IsBroken.Should().BeFalse("the department after the unreadable one is still verified");
			_checkpoints.Rows[Dept].Sequence.Should().Be(4);
		}
	}
}

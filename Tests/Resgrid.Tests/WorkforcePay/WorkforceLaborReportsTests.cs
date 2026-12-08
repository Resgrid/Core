using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using FluentAssertions;
using Moq;
using NUnit.Framework;
using Resgrid.Model;
using Resgrid.Model.DepartmentTasks;
using Resgrid.Model.Events;
using Resgrid.Model.Providers;
using Resgrid.Model.Repositories;
using Resgrid.Model.Repositories.Queries;
using Resgrid.Model.Services;
using Resgrid.Model.WorkforcePay;
using Resgrid.Services;
using Resgrid.Tests.Services;

namespace Resgrid.Tests.WorkforcePay
{
	/// <summary>
	/// Workforce Pro SM7 labor reports: who reads them (pay setup managers every member, approvers their approval scope, anyone else 403), the
	/// labor hours rows and totals per member and pay period, and the working time average over timecard lines (leave and traded-away time not
	/// counted) with the default rule set's rolling-average check supplying the period and limit.
	/// </summary>
	[TestFixture]
	public class WorkforceLaborReportsTests
	{
		private const int Dept = 52;
		private const string Admin = "admin-user";   // department admin: Manage pay setup by default
		private const string Lead = "lead-user";     // group admin of Station 1: Approve timecards, locked to the group by default
		private const string Crew1 = "crew-1";       // Station 1
		private const string Crew2 = "crew-2";       // Station 2
		private const string Loner = "loner";        // no group
		private const int Station1 = 10;
		private const int Station2 = 20;
		/// <summary>Monday 2026-11-02; weekly pay periods from it.</summary>
		private static readonly DateTime Mon = new DateTime(2026, 11, 2);

		private ShiftLogRows _rows;
		private DateTime _created;
		private Mock<IDepartmentGroupsService> _groups;
		private Mock<IPermissionsService> _permissions;

		[SetUp]
		public void SetUp()
		{
			_rows = new ShiftLogRows();
			_created = new DateTime(2026, 1, 1, 0, 0, 0, DateTimeKind.Utc);
			_groups = new Mock<IDepartmentGroupsService>();
			var station1 = Group(Station1, "Station 1", (Lead, true), (Crew1, false));
			var station2 = Group(Station2, "Station 2", (Crew2, false));
			_groups.Setup(g => g.GetAllGroupsForDepartmentAsync(Dept)).ReturnsAsync(() => new List<DepartmentGroup> { station2, station1 });
			_groups.Setup(g => g.GetGroupForUserAsync(It.IsAny<string>(), Dept)).ReturnsAsync((string user, int _) =>
				new[] { station1, station2 }.FirstOrDefault(g => g.Members.Any(m => m.UserId == user)));
			_permissions = new Mock<IPermissionsService>(); // no rows: the catalog defaults
		}

		private static DepartmentGroup Group(int id, string name, params (string User, bool Admin)[] members) => new DepartmentGroup
		{
			DepartmentGroupId = id, DepartmentId = Dept, Name = name,
			Members = members.Select(m => new DepartmentGroupMember { DepartmentGroupId = id, DepartmentId = Dept, UserId = m.User, IsAdmin = m.Admin }).ToList()
		};

		private WorkforcePayService Service()
		{
			var workforcePro = new Mock<IWorkforceProAccessService>();
			workforcePro.Setup(a => a.GetAccessAsync(Dept)).ReturnsAsync(() => new WorkforceProAccess
			{
				DepartmentId = Dept, Offered = true, State = WorkforceProSubscriptionStates.Active, Packs = 1, PackSize = 25,
				SeatHolderUserIds = new HashSet<string>(new[] { Admin, Lead, Crew1, Crew2, Loner }, StringComparer.OrdinalIgnoreCase)
			});
			var flags = new Mock<IFeatureToggleService>();
			flags.Setup(f => f.EvaluateFreshAsync(It.IsAny<string>(), Dept)).ReturnsAsync(() => new FeatureFlagEvaluation { IsEnabled = true });
			var departments = new Mock<IDepartmentsService>();
			departments.Setup(d => d.GetDepartmentByIdAsync(Dept, It.IsAny<bool>())).ReturnsAsync(() => new Department { DepartmentId = Dept, ManagingUserId = Admin, TimeZone = "UTC" });
			departments.Setup(d => d.GetDepartmentMemberAsync(It.IsAny<string>(), Dept, It.IsAny<bool>())).ReturnsAsync((string user, int department, bool _) =>
				new DepartmentMember { UserId = user, DepartmentId = department, IsAdmin = user == Admin });
			var profiles = new Mock<IUserProfileService>();
			profiles.Setup(p => p.GetAllProfilesForDepartmentAsync(Dept, It.IsAny<bool>())).ReturnsAsync(() => new Dictionary<string, UserProfile>(StringComparer.OrdinalIgnoreCase)
			{
				[Crew1] = new UserProfile { UserId = Crew1, FirstName = "Alex", LastName = "Able" },
				[Crew2] = new UserProfile { UserId = Crew2, FirstName = "Blair", LastName = "Baker" },
				[Lead] = new UserProfile { UserId = Lead, FirstName = "Casey", LastName = "Cole" },
				[Loner] = new UserProfile { UserId = Loner, FirstName = "Drew", LastName = "Dunn" }
			});
			return new WorkforcePayService(_rows, workforcePro.Object, flags.Object, _permissions.Object, departments.Object, _groups.Object,
				new Mock<IPersonnelRolesService>().Object, profiles.Object, new Mock<IShiftStaffingService>().Object, new Mock<ICompensationCostService>().Object,
				new Mock<IUnitOfWork>().Object, new Mock<IAuditLogsRepository>().Object, new Mock<IEventAggregator>().Object,
				new Lazy<IProtectedReadService>(() => new Mock<IProtectedReadService>().Object), new Lazy<IProtectedWriteService>(() => new Mock<IProtectedWriteService>().Object),
				new Lazy<ITimeOffService>(() => new Mock<ITimeOffService>().Object), new Lazy<IWorkforceService>(() => new Mock<IWorkforceService>().Object),
				new Lazy<IBusinessOperationsAccessService>(() => new Mock<IBusinessOperationsAccessService>().Object),
				new Mock<IEmployeeCompensationProfileRepository>().Object, new Mock<IDomainEventOutboxService>().Object);
		}

		private static WorkforcePayActor As(string user) => new WorkforcePayActor { DepartmentId = Dept, UserId = user };

		private T Add<T>(T row) where T : WorkforceRow
		{
			row.DepartmentId = Dept;
			row.CreatedOn = _created = _created.AddSeconds(1);
			row.CreatedBy = Admin;
			_rows.All.Add(row);
			return row;
		}

		private WorkforceTimecard Card(string user, DateTime start, decimal regular, decimal overtime = 0m, decimal leave = 0m,
			TimecardStates state = TimecardStates.Approved) => Add(new WorkforceTimecard
		{
			Id = Guid.NewGuid().ToString("D"), UserId = user, PayCalendarId = "cal", PeriodStart = start, PeriodEnd = start.AddDays(6), State = (int)state,
			RegularHours = regular, OvertimeHours = overtime, LeaveHours = leave, TotalHours = regular + overtime + leave, Content = "sealed-money", Revision = 1
		});

		private void Entry(WorkforceTimecard card, DateTime date, decimal hours, TimeEntrySources source = TimeEntrySources.Roster, string payCodeId = null) =>
			Add(new WorkforceTimeEntry
			{
				Id = Guid.NewGuid().ToString("D"), TimecardId = card.Id, UserId = card.UserId, WorkDate = date, Hours = hours, Source = (int)source, PayCodeId = payCodeId,
				Revision = 1
			});

		private void SeedCards()
		{
			Card(Crew1, Mon, 40m, 8m);
			Card(Crew1, Mon.AddDays(7), 40m, 0m, 8m, TimecardStates.Open);
			Card(Crew2, Mon, 36m);
			Card(Lead, Mon, 42m, 2m);
			Card(Loner, Mon, 24m);
			Card(Crew1, Mon.AddDays(-28), 99m); // outside the range read below
		}

		private static async Task<WorkforcePayException> Refused(Func<Task> call)
		{
			try { await call(); }
			catch (WorkforcePayException ex) { return ex; }
			throw new AssertionException("Expected the call to be refused with a WorkforcePayException.");
		}

		// ---------------------------------------------------------------- labor hours

		[Test]
		public async Task LaborHours_PaySetupManager_SeesEveryMembersCardsInTheRange_WithTotals()
		{
			SeedCards();

			var report = await Service().GetLaborHoursReportAsync(As(Admin), Mon, Mon.AddDays(13));

			report.TimecardCount.Should().Be(5);
			report.MemberCount.Should().Be(4);
			report.Rows.Select(r => r.UserId).Should().Equal(Crew1, Crew1, Crew2, Lead, Loner);
			report.Rows.Select(r => r.Name).Distinct().Should().Equal("Alex Able", "Blair Baker", "Casey Cole", "Drew Dunn");
			report.Rows.First().GroupName.Should().Be("Station 1");
			report.Rows.Last().GroupName.Should().BeNull("a member in no group");
			report.Rows[1].State.Should().Be((int)TimecardStates.Open);
			report.Rows[1].PeriodStart.Should().Be(Mon.AddDays(7));
			report.Totals.RegularHours.Should().Be(182m);
			report.Totals.OvertimeHours.Should().Be(10m);
			report.Totals.LeaveHours.Should().Be(8m);
			report.Totals.TotalHours.Should().Be(200m);
			report.Groups.Select(g => g.Name).Should().Equal("Station 1", "Station 2");
		}

		[Test]
		public async Task LaborHours_GroupFilter_NarrowsToTheGroup()
		{
			SeedCards();

			var report = await Service().GetLaborHoursReportAsync(As(Admin), Mon, Mon.AddDays(13), Station2);

			report.Rows.Select(r => r.UserId).Should().Equal(Crew2);
			report.GroupId.Should().Be(Station2);
		}

		[Test]
		public async Task LaborHours_ApproverLockedToGroup_SeesOnlyTheirGroup()
		{
			SeedCards();
			var service = Service();

			var report = await service.GetLaborHoursReportAsync(As(Lead), Mon, Mon.AddDays(13));

			report.Rows.Select(r => r.UserId).Distinct().Should().BeEquivalentTo(new[] { Crew1, Lead });
			report.Totals.TotalHours.Should().Be(48m + 48m + 44m);
			report.Groups.Select(g => g.GroupId).Should().Equal(Station1);
			(await service.GetLaborHoursReportAsync(As(Lead), Mon, Mon.AddDays(13), Station2)).Rows.Should().BeEmpty("another group is outside their scope");
		}

		[Test]
		public async Task LaborHours_ApproverNotLockedToGroup_SeesEveryMember()
		{
			SeedCards();
			_permissions.Setup(p => p.GetPermissionByDepartmentTypeAsync(Dept, PermissionTypes.ApproveTimecards))
				.ReturnsAsync(new Permission { DepartmentId = Dept, PermissionType = (int)PermissionTypes.ApproveTimecards, Action = (int)PermissionActions.DepartmentAndGroupAdmins, LockToGroup = false });

			var report = await Service().GetLaborHoursReportAsync(As(Lead), Mon, Mon.AddDays(13));

			report.MemberCount.Should().Be(4);
		}

		[Test]
		public async Task LaborReports_MemberWithoutPermission_IsRefused403()
		{
			SeedCards();
			var service = Service();

			var hours = await Refused(() => service.GetLaborHoursReportAsync(As(Crew1), Mon, Mon.AddDays(13)));
			hours.StatusCode.Should().Be(403);
			hours.Code.Should().Be("PermissionRequired");

			var average = await Refused(() => service.GetWorkingTimeAverageReportAsync(As(Crew1), Mon.AddDays(13)));
			average.StatusCode.Should().Be(403);
			average.Code.Should().Be("PermissionRequired");
		}

		[Test]
		public async Task LaborHours_RangeOver400DaysOrReversed_IsRefused400()
		{
			var service = Service();

			(await Refused(() => service.GetLaborHoursReportAsync(As(Admin), Mon, Mon.AddDays(401)))).StatusCode.Should().Be(400);
			(await Refused(() => service.GetLaborHoursReportAsync(As(Admin), Mon, Mon.AddDays(-1)))).Code.Should().Be("InvalidRange");
			(await service.GetLaborHoursReportAsync(As(Admin), Mon, Mon.AddDays(400))).Rows.Should().BeEmpty();
		}

		// ---------------------------------------------------------------- working time average

		[Test]
		public async Task WorkingTime_CountsWorkedLines_NotLeaveOrTradedAwayTime()
		{
			Add(new WorkforcePayCode { Id = "vac", Code = "VAC", Name = "Vacation", Category = (int)PayCodeCategories.Leave, Revision = 1 });
			var card1 = Card(Crew1, Mon, 0m);
			var card2 = Card(Crew1, Mon.AddDays(7), 0m);
			Entry(card1, Mon, 24m);
			Entry(card1, Mon.AddDays(3), 24m, TimeEntrySources.TradeWorked);
			Entry(card1, Mon.AddDays(5), 24m, TimeEntrySources.TradeCredit);
			Entry(card2, Mon.AddDays(8), 10m, TimeEntrySources.Manual, "vac");
			Entry(card2, Mon.AddDays(9), 40m);
			var crew2 = Card(Crew2, Mon, 0m);
			Entry(crew2, Mon.AddDays(1), 12m);

			var report = await Service().GetWorkingTimeAverageReportAsync(As(Admin), Mon.AddDays(13), 2, 40m);

			report.StartDate.Should().Be(Mon);
			report.Weeks.Should().Be(2);
			report.WeeklyLimit.Should().Be(40m);
			report.FromRuleSet.Should().BeFalse();
			report.TimecardCount.Should().Be(3);
			var crew1 = report.Rows.First();
			crew1.UserId.Should().Be(Crew1, "rows are ordered by the average, highest first");
			crew1.WorkedHours.Should().Be(88m);
			crew1.LeaveHours.Should().Be(10m);
			crew1.AverageWeeklyHours.Should().Be(44m);
			crew1.HighestWeekHours.Should().Be(48m);
			crew1.DaysCovered.Should().Be(14);
			crew1.OverLimit.Should().BeTrue();
			crew1.GroupName.Should().Be("Station 1");
			report.Rows.Last().AverageWeeklyHours.Should().Be(6m);
			report.Rows.Last().DaysCovered.Should().Be(7, "Crew 2 has one weekly card in the two weeks");
			report.OverLimitCount.Should().Be(1);
			report.OptOutsChecked.Should().BeFalse("the opt-outs are applied by the caller");
		}

		[Test]
		public async Task WorkingTime_DefaultRuleSetsRollingAverageCheck_SuppliesThePeriodAndLimit_UnlessAsked()
		{
			Add(new WorkforcePayRuleSet
			{
				Id = "rs", Name = "EU crews", Version = 1, EffectiveFrom = new DateTime(2026, 1, 1), PayCalendarId = "cal", WorkPeriodDays = 7, IsDefault = true,
				RulesJson = "[{\"Kind\":106,\"Enabled\":true,\"Weeks\":4,\"Hours\":44}]", Revision = 1
			});
			var service = Service();

			var fromRules = await service.GetWorkingTimeAverageReportAsync(As(Admin), Mon.AddDays(27));
			fromRules.Weeks.Should().Be(4);
			fromRules.WeeklyLimit.Should().Be(44m);
			fromRules.FromRuleSet.Should().BeTrue();
			fromRules.RuleSetName.Should().Be("EU crews");

			var asked = await service.GetWorkingTimeAverageReportAsync(As(Admin), Mon.AddDays(27), 17);
			asked.Weeks.Should().Be(17);
			asked.WeeklyLimit.Should().Be(44m);
			asked.FromRuleSet.Should().BeFalse("the reader's period differs from the rule set's");

			(await Refused(() => service.GetWorkingTimeAverageReportAsync(As(Admin), Mon, 53))).Code.Should().Be("InvalidInput");
		}

		[Test]
		public async Task WorkingTime_WithoutARuleSetCheck_Defaults17WeeksAnd48Hours_AndApproverScopeApplies()
		{
			var card = Card(Crew2, Mon, 0m);
			Entry(card, Mon, 50m);
			var lead = Card(Lead, Mon, 0m);
			Entry(lead, Mon, 30m);

			var report = await Service().GetWorkingTimeAverageReportAsync(As(Lead), Mon.AddDays(6));

			report.Weeks.Should().Be(WorkingTimeAverageCalculator.DefaultWeeks);
			report.WeeklyLimit.Should().Be(WorkingTimeAverageCalculator.DefaultWeeklyLimit);
			report.Rows.Select(r => r.UserId).Should().Equal(Lead);
		}
	}
}

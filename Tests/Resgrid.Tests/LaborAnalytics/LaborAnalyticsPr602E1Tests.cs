using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using FluentAssertions;
using Moq;
using Newtonsoft.Json;
using NUnit.Framework;
using Resgrid.Model;
using Resgrid.Model.DepartmentTasks;
using Resgrid.Model.Events;
using Resgrid.Model.LaborAnalytics;
using Resgrid.Model.Providers;
using Resgrid.Model.Repositories;
using Resgrid.Model.Repositories.Queries;
using Resgrid.Model.Roster;
using Resgrid.Model.Services;
using Resgrid.Model.Workforce;
using Resgrid.Model.WorkforcePay;
using Resgrid.Services;
using Resgrid.Tests.Services;

namespace Resgrid.Tests.LaborAnalytics
{
	/// <summary>
	/// PR #602 review fixes (fork E1) to the SM9 labor analytics reads and the SM7 facts feed: the estimate's quantity is the one the line was
	/// priced on (CR062); the feed reads only the cards overlapping the range and leaves the ledger and rates to leave liability (CR063); every
	/// accrual bank is read (CR151); leave liability's currencies are the selected members' (CR064); the forecasts read their known and history
	/// series apart and say which one is missing (CR065, CR066, CR068), refuse a range longer than they return (CR067) and never count leave
	/// booked ahead as history (CR069); the funding total counts the selected source's members (CR150).
	/// </summary>
	[TestFixture]
	public class LaborAnalyticsPr602E1Tests
	{
		private const int Dept = 62;
		private const string Admin = "admin-user";
		private const string Crew1 = "crew-1";   // Station 1
		private const string Crew2 = "crew-2";   // Station 2
		private const int Station1 = 10;
		private const int Station2 = 20;
		private const string Grant = "grant-token";
		private static readonly DateTime Mon = new DateTime(2026, 11, 2);
		private static readonly DateTime Today = new DateTime(2026, 11, 20); // the clock's department-local date (UTC department)

		private sealed class Clock : TimeProvider { public override DateTimeOffset GetUtcNow() => new DateTimeOffset(2026, 11, 20, 12, 0, 0, TimeSpan.Zero); }

		/// <summary>The in-memory store, recording which tables were listed whole and which were read by date overlap.</summary>
		private sealed class CountingRows : IWorkforceRowRepository
		{
			public readonly ShiftLogRows Inner = new ShiftLogRows();
			public readonly List<Type> Lists = new List<Type>();
			public readonly List<(Type Type, string Start, string End, DateTime From, DateTime Until)> Overlaps = new List<(Type, string, string, DateTime, DateTime)>();
			private IWorkforceRowRepository Store => Inner;

			public Task<T> GetAsync<T>(int departmentId, string id) where T : WorkforceRow => Inner.GetAsync<T>(departmentId, id);
			public Task<List<T>> GetManyAsync<T>(int departmentId, IReadOnlyCollection<string> ids) where T : WorkforceRow => Inner.GetManyAsync<T>(departmentId, ids);
			public Task<List<T>> ListAsync<T>(int departmentId, object filter = null, int skip = 0, int take = 500, bool newestFirst = false) where T : WorkforceRow
			{
				Lists.Add(typeof(T));
				return Inner.ListAsync<T>(departmentId, filter, skip, take, newestFirst);
			}
			public Task<List<T>> ListOverlappingAsync<T>(int departmentId, string startColumn, string endColumn, DateTime from, DateTime until, int skip = 0, int take = 500,
				bool newestFirst = false, CancellationToken cancellationToken = default) where T : WorkforceRow
			{
				Overlaps.Add((typeof(T), startColumn, endColumn, from, until));
				return Store.ListOverlappingAsync<T>(departmentId, startColumn, endColumn, from, until, skip, take, newestFirst, cancellationToken);
			}
			public Task<int> CountAsync<T>(int departmentId, object filter = null) where T : WorkforceRow => Inner.CountAsync<T>(departmentId, filter);
			public Task InsertAsync<T>(T row) where T : WorkforceRow => Inner.InsertAsync(row);
			public Task<bool> UpdateAsync<T>(T row, int? expectedRevision = null) where T : WorkforceRow => Inner.UpdateAsync(row, expectedRevision);
			public Task<int> DeleteAsync<T>(int departmentId, string id) where T : WorkforceRow => Inner.DeleteAsync<T>(departmentId, id);
			public Task LockDepartmentAsync(int departmentId) => Inner.LockDepartmentAsync(departmentId);
			public Task<(List<DepartmentTask> Items, int Total)> QueryTasksAsync(int departmentId, IReadOnlyCollection<int> states, IReadOnlyCollection<(int Kind, string Id)> audiences,
				string claimedBy, string createdBy, bool unclaimedOnly, string categoryId, DateTime? dueBefore, int skip, int take) =>
				Inner.QueryTasksAsync(departmentId, states, audiences, claimedBy, createdBy, unclaimedOnly, categoryId, dueBefore, skip, take);
			public Task<List<DepartmentTask>> DueTasksAsync(int departmentId, DateTime horizon, int take = 1000) => Inner.DueTasksAsync(departmentId, horizon, take);
			public Task<List<int>> DepartmentsWithDueTasksAsync(DateTime horizon, int afterDepartmentId, int take = 500) => Inner.DepartmentsWithDueTasksAsync(horizon, afterDepartmentId, take);
			public Task<int> NextTaskNumberAsync(int departmentId, int year) => Inner.NextTaskNumberAsync(departmentId, year);
			public Task<List<DepartmentTaskEvent>> EventsForTaskAsync(int departmentId, string taskId, int take = 1000) => Inner.EventsForTaskAsync(departmentId, taskId, take);
			public Task<List<(string TaskId, int Kind, int Step)>> SentStepsAsync(int departmentId, IReadOnlyCollection<string> taskIds) => Inner.SentStepsAsync(departmentId, taskIds);
		}

		private CountingRows _rows;
		private DateTime _created;
		private Mock<IDepartmentGroupsService> _groups;
		private Mock<IProtectedReadService> _read;
		private Mock<ITimeOffService> _timeOff;
		private Mock<IRosterService> _roster;
		private Mock<IStaffingVacanciesRepository> _vacancies;
		private Mock<ICompensationCostService> _compensation;
		private List<TimeOffRequest> _approved;

		[SetUp]
		public void SetUp()
		{
			_rows = new CountingRows();
			_created = new DateTime(2026, 1, 1, 0, 0, 0, DateTimeKind.Utc);
			_groups = new Mock<IDepartmentGroupsService>();
			var station1 = Group(Station1, "Station 1", Crew1);
			var station2 = Group(Station2, "Station 2", Crew2);
			_groups.Setup(g => g.GetAllGroupsForDepartmentAsync(Dept)).ReturnsAsync(() => new List<DepartmentGroup> { station1, station2 });
			_groups.Setup(g => g.GetGroupForUserAsync(It.IsAny<string>(), Dept)).ReturnsAsync((string user, int _) =>
				new[] { station1, station2 }.FirstOrDefault(g => g.Members.Any(m => m.UserId == user)));
			// Cards reveal as stored (their test Content is plain JSON).
			_read = new Mock<IProtectedReadService>();
			_read.Setup(r => r.ResolveRecordsEntitiesForReadAsync(It.IsAny<int>(), It.IsAny<IReadOnlyList<(WorkforceTimecard Entity, string RowKey)>>(),
					It.IsAny<IReadOnlyDictionary<string, (Func<WorkforceTimecard, string> Get, Action<WorkforceTimecard, string> Set)>>(), It.IsAny<string>(), It.IsAny<string>(), It.IsAny<CancellationToken>()))
				.ReturnsAsync(new ProtectedReadResult());
			// Approved time off: the requests overlapping the asked range, as the time off service reads them.
			_approved = new List<TimeOffRequest>();
			_timeOff = new Mock<ITimeOffService>();
			_timeOff.Setup(t => t.GetApprovedInRangeAsync(Dept, It.IsAny<DateTime>(), It.IsAny<DateTime>(), It.IsAny<string>()))
				.ReturnsAsync((int _, DateTime fromUtc, DateTime toUtc, string _) => _approved.Where(r => r.StartsOnUtc < toUtc && r.EndsOnUtc > fromUtc).ToList());
			_roster = new Mock<IRosterService>();
			_vacancies = new Mock<IStaffingVacanciesRepository>();
			_vacancies.Setup(v => v.GetForDepartmentAsync(Dept, It.IsAny<DateTime>(), It.IsAny<DateTime>(), It.IsAny<bool>())).ReturnsAsync(new List<StaffingVacancy>());
			_compensation = new Mock<ICompensationCostService>();
		}

		private static DepartmentGroup Group(int id, string name, params string[] members) => new DepartmentGroup
		{
			DepartmentGroupId = id, DepartmentId = Dept, Name = name,
			Members = members.Select(m => new DepartmentGroupMember { DepartmentGroupId = id, DepartmentId = Dept, UserId = m }).ToList()
		};

		private (WorkforcePayService Pay, LaborAnalyticsService Analytics) Services()
		{
			var seats = new HashSet<string>(new[] { Admin, Crew1, Crew2 }, StringComparer.OrdinalIgnoreCase);
			var workforcePro = new Mock<IWorkforceProAccessService>();
			workforcePro.Setup(a => a.GetAccessAsync(Dept)).ReturnsAsync(() => new WorkforceProAccess
			{
				DepartmentId = Dept, Offered = true, State = WorkforceProSubscriptionStates.Active, Packs = 1, PackSize = 25, SeatHolderUserIds = seats
			});
			var flags = new Mock<IFeatureToggleService>();
			flags.Setup(f => f.EvaluateFreshAsync(It.IsAny<string>(), Dept)).ReturnsAsync(new FeatureFlagEvaluation { IsEnabled = true });
			var departments = new Mock<IDepartmentsService>();
			departments.Setup(d => d.GetDepartmentByIdAsync(Dept, It.IsAny<bool>())).ReturnsAsync(() => new Department { DepartmentId = Dept, ManagingUserId = Admin, TimeZone = "UTC" });
			departments.Setup(d => d.GetDepartmentMemberAsync(It.IsAny<string>(), Dept, It.IsAny<bool>())).ReturnsAsync((string user, int department, bool _) =>
				new DepartmentMember { UserId = user, DepartmentId = department, IsAdmin = user == Admin });
			departments.Setup(d => d.GetAllMembersForDepartmentAsync(Dept)).ReturnsAsync(() => new[] { Admin, Crew1, Crew2 }
				.Select(u => new DepartmentMember { UserId = u, DepartmentId = Dept, IsAdmin = u == Admin, RankId = 1 }).ToList());
			var profiles = new Mock<IUserProfileService>();
			profiles.Setup(p => p.GetAllProfilesForDepartmentAsync(Dept, It.IsAny<bool>())).ReturnsAsync(() => new Dictionary<string, UserProfile>(StringComparer.OrdinalIgnoreCase)
			{
				[Crew1] = new UserProfile { UserId = Crew1, FirstName = "Avery", LastName = "Able" },
				[Crew2] = new UserProfile { UserId = Crew2, FirstName = "Blair", LastName = "Baker" },
				[Admin] = new UserProfile { UserId = Admin, FirstName = "Drew", LastName = "Dunn" }
			});
			var roles = new Mock<IPersonnelRolesService>();
			var permissions = new Mock<IPermissionsService>(); // no rows: the catalog defaults
			var uow = new Mock<IUnitOfWork>();
			var write = new Mock<IProtectedWriteService>();
			var pay = new WorkforcePayService(_rows, workforcePro.Object, flags.Object, permissions.Object, departments.Object, _groups.Object, roles.Object, profiles.Object,
				new Mock<IShiftStaffingService>().Object, _compensation.Object, uow.Object, new Mock<IAuditLogsRepository>().Object,
				new Mock<IEventAggregator>().Object, new Lazy<IProtectedReadService>(() => _read.Object), new Lazy<IProtectedWriteService>(() => write.Object),
				new Lazy<ITimeOffService>(() => _timeOff.Object), new Lazy<IWorkforceService>(() => new Mock<IWorkforceService>().Object),
				new Lazy<IBusinessOperationsAccessService>(() => new Mock<IBusinessOperationsAccessService>().Object),
				new Mock<IEmployeeCompensationProfileRepository>().Object, new Mock<IDomainEventOutboxService>().Object);
			var analytics = new LaborAnalyticsService(new Lazy<IWorkforcePayService>(() => pay), _rows, workforcePro.Object, flags.Object, permissions.Object, departments.Object,
				_groups.Object, roles.Object, profiles.Object, new Lazy<ITimeOffService>(() => _timeOff.Object), new Lazy<IRosterService>(() => _roster.Object),
				new Lazy<IShiftPositionsService>(() => new Mock<IShiftPositionsService>().Object), _vacancies.Object, new Mock<IAuditLogsRepository>().Object, uow.Object,
				new Lazy<IProtectedReadService>(() => _read.Object), new Lazy<IProtectedWriteService>(() => write.Object), new Clock());
			return (pay, analytics);
		}

		private static WorkforcePayActor As(string user, string grant = null) => new WorkforcePayActor { DepartmentId = Dept, UserId = user, GrantToken = grant, IpAddress = "10.0.0.9", UserAgent = "tests" };

		private T Add<T>(T row) where T : WorkforceRow
		{
			row.Id ??= Guid.NewGuid().ToString("D");
			row.DepartmentId = Dept;
			row.CreatedOn = _created = _created.AddSeconds(1);
			row.CreatedBy = Admin;
			_rows.Inner.All.Add(row);
			return row;
		}

		/// <summary>A one-week card of hourly lines, each from its own time entry and rated as SM7 rates it (amount per hour).</summary>
		private (WorkforceTimecard Card, List<WorkforceTimeEntry> Entries) Card(string user, DateTime start, params (PayLineKinds Kind, decimal Hours, decimal Rate)[] lines)
		{
			var card = new WorkforceTimecard { Id = Guid.NewGuid().ToString("D"), UserId = user, PayCalendarId = "cal", PeriodStart = start, PeriodEnd = start.AddDays(6), Revision = 1 };
			var entries = lines.Select((l, i) => Add(new WorkforceTimeEntry { TimecardId = card.Id, UserId = user, WorkDate = start.AddDays(i), Hours = l.Hours, Revision = 1 })).ToList();
			card.PayLinesJson = JsonConvert.SerializeObject(lines.Select((l, i) => new PayLine { Date = start.AddDays(i), Kind = (int)l.Kind, Hours = l.Hours, EntryId = entries[i].Id }).ToList());
			card.Content = JsonConvert.SerializeObject(new
			{
				Money = new WorkforceTimecardMoney { Currency = "USD" },
				Lines = lines.Select((l, i) => new { Index = i, Rate = (decimal?)l.Rate, Amount = l.Hours * l.Rate }).ToList()
			});
			Add(card);
			return (card, entries);
		}

		private void Rates(params (string User, string Currency, decimal Hourly)[] rates) =>
			_compensation.Setup(c => c.ResolveMemberProfilesForReadAsync(Dept, It.IsAny<IEnumerable<(string UserId, IReadOnlyCollection<int> RoleIds)>>(), It.IsAny<DateTime>()))
				.ReturnsAsync(() => rates.ToDictionary(r => r.User, r => new MemberCompensation
				{
					Source = MemberCompensation.SourceMember,
					Profile = new EmployeeCompensationProfile
					{
						EmployeeCompensationProfileId = Guid.NewGuid().ToString("D"), DepartmentId = Dept, Scope = (int)CompensationScopes.Member, UserId = r.User,
						EffectiveOn = new DateTime(2026, 1, 1), Currency = r.Currency, PayBasis = (int)PayBases.Hourly, BaseAmountValue = r.Hourly, IsApproved = true
					}
				}, StringComparer.OrdinalIgnoreCase));

		private void Balance(string user, WorkforceAccrualBank bank, decimal hours) =>
			Add(new WorkforceAccrualEntry { UserId = user, BankId = bank.Id, Kind = (int)AccrualEntryKinds.Accrual, Hours = hours, EffectiveOn = new DateTime(2026, 10, 1), SourceKind = (int)AccrualSourceKinds.Manual });

		private static TimeOffRequest Leave(string user, DateTime day, decimal hours) => new TimeOffRequest
		{
			DepartmentId = Dept, UserId = user, StartsOnUtc = day, EndsOnUtc = day.AddDays(1), Hours = hours, State = (int)TimeOffRequestStates.Approved
		};

		private static ShiftDaySchedule Schedule(DateTime day, bool leaveUnavailable, params string[] onLeave) => new ShiftDaySchedule
		{
			Day = new ShiftDay { ShiftDayId = day.DayOfYear, ShiftId = 5, Day = day },
			Shift = new Shift { ShiftId = 5, DepartmentId = Dept },
			LeaveUnavailable = leaveUnavailable,
			Roster = onLeave.Select(u => new ShiftDayRosterEntry { UserId = u, OnLeave = true }).ToList()
		};

		private void Roster(params ShiftDaySchedule[] schedules) =>
			_roster.Setup(r => r.GetSchedulesForLocalDatesAsync(Dept, It.IsAny<DateTime>(), It.IsAny<DateTime>(), It.IsAny<int?>(), It.IsAny<RosterChecks>(), It.IsAny<CancellationToken>()))
				.ReturnsAsync(schedules.ToList());

		private static async Task<LaborAnalyticsException> Refused(Func<Task> call)
		{
			try { await call(); }
			catch (LaborAnalyticsException ex) { return ex; }
			throw new AssertionException("Expected the call to be refused with a LaborAnalyticsException.");
		}

		// ---------------------------------------------------------------- CR062: the line's own quantity

		[Test]
		public async Task E1_EstimatedCost_UsesTheQuantityTheLineWasPricedOn_NotTheCodesBasisToday()
		{
			// The stipend code was per unit when its line was priced (a Flat line, 3 units at 25) and is hourly now; the overtime code was hourly when
			// its line was priced (4 h at 45) and is per unit now. The estimate follows the line as it was priced, never the code as it is today.
			var nowHourly = Add(new WorkforcePayCode { Code = "STIP", Name = "Stipend", Basis = (int)PayCodeBases.Hourly, Multiplier = 1m, IsPaid = true });
			var nowPerUnit = Add(new WorkforcePayCode { Code = "OTX", Name = "Overtime", Basis = (int)PayCodeBases.FlatPerUnit, FlatAmount = 10m, IsPaid = true });
			var card = new WorkforceTimecard { Id = Guid.NewGuid().ToString("D"), UserId = Crew1, PayCalendarId = "cal", PeriodStart = Mon, PeriodEnd = Mon.AddDays(6), Revision = 1 };
			card.PayLinesJson = JsonConvert.SerializeObject(new List<PayLine>
			{
				new PayLine { Date = Mon, Kind = (int)PayLineKinds.Flat, Hours = 0m, Units = 3m, PayCodeId = nowHourly.Id },
				new PayLine { Date = Mon.AddDays(1), Kind = (int)PayLineKinds.Overtime, Hours = 4m, PayCodeId = nowPerUnit.Id }
			});
			card.Content = JsonConvert.SerializeObject(new
			{
				Money = new WorkforceTimecardMoney { Currency = "USD" },
				Lines = new object[] { new { Index = 0, Rate = 25m, Amount = 75m }, new { Index = 1, Rate = 45m, Amount = 180m } }
			});
			Add(card);
			var (pay, _) = Services();

			var facts = await pay.GetLaborAnalyticsFactsAsync(As(Admin, Grant), Mon, Mon.AddDays(6), true);

			facts.MoneyIncluded.Should().BeTrue();
			facts.Facts.OrderBy(f => f.Date).Select(f => f.Amount).Should().Equal(new decimal?[] { 75m, 180m }, "3 units × 25 and 4 h × 45, as each line was priced");
		}

		// ---------------------------------------------------------------- CR063: bounded facts reads

		[Test]
		public async Task E1_FactsFeed_ReadsOnlyTheOverlappingCards_AndNoLedgerOrRates_UnlessBalancesAreAsked()
		{
			Card(Crew1, Mon, (PayLineKinds.Overtime, 4m, 45m));
			Card(Crew1, Mon.AddDays(-70), (PayLineKinds.Overtime, 6m, 45m)); // long before the range
			var bank = Add(new WorkforceAccrualBank { Name = "Vacation", Code = "VAC", Kind = (int)AccrualBankKinds.Vacation });
			Balance(Crew1, bank, 40m);
			Rates((Crew1, "USD", 30m));
			var (pay, _) = Services();

			var facts = await pay.GetLaborAnalyticsFactsAsync(As(Admin, Grant), Mon, Mon.AddDays(6), true);

			facts.TimecardCount.Should().Be(1);
			facts.Facts.Should().ContainSingle().Which.Hours.Should().Be(4m);
			facts.Balances.Should().BeEmpty("only leave liability asks for balances");
			facts.Rates.Should().BeEmpty();
			_rows.Overlaps.Should().ContainSingle().Which.Should().Be((typeof(WorkforceTimecard), nameof(WorkforceTimecard.PeriodStart), nameof(WorkforceTimecard.PeriodEnd), Mon, Mon.AddDays(7)),
				"the range overlap is pushed to the store: [from, to + 1 day)");
			_rows.Lists.Should().NotContain(new[] { typeof(WorkforceTimecard), typeof(WorkforceAccrualEntry), typeof(WorkforceAccrualBank) });
			_compensation.Verify(c => c.ResolveMemberProfilesForReadAsync(It.IsAny<int>(), It.IsAny<IEnumerable<(string UserId, IReadOnlyCollection<int> RoleIds)>>(), It.IsAny<DateTime>()), Times.Never());

			var withBalances = await pay.GetLaborAnalyticsFactsAsync(As(Admin, Grant), Mon, Mon.AddDays(6), true, includeBalances: true);

			withBalances.Balances.Should().ContainSingle().Which.BalanceHours.Should().Be(40m);
			withBalances.Rates.Should().ContainSingle().Which.HourlyRate.Should().Be(30m);
		}

		[Test]
		public async Task E1_RepositoryDefaultOverlap_KeepsRowsTouchingTheRange_AcrossPages()
		{
			// The store's default (test doubles and any store without its own query): the same [start < until, end >= from] rule, every page.
			IWorkforceRowRepository store = _rows.Inner;
			for (var i = 0; i < 5005; i++)
				Add(new WorkforceTimecard { UserId = Crew1, PayCalendarId = "old", PeriodStart = Mon.AddDays(-400), PeriodEnd = Mon.AddDays(-394) });
			var endsOnFrom = Add(new WorkforceTimecard { UserId = Crew1, PayCalendarId = "a", PeriodStart = Mon.AddDays(-6), PeriodEnd = Mon });
			var startsOnLastDay = Add(new WorkforceTimecard { UserId = Crew1, PayCalendarId = "b", PeriodStart = Mon.AddDays(6), PeriodEnd = Mon.AddDays(12) });
			Add(new WorkforceTimecard { UserId = Crew1, PayCalendarId = "c", PeriodStart = Mon.AddDays(7), PeriodEnd = Mon.AddDays(13) }); // starts at until

			var found = await store.ListOverlappingAsync<WorkforceTimecard>(Dept, nameof(WorkforceTimecard.PeriodStart), nameof(WorkforceTimecard.PeriodEnd), Mon, Mon.AddDays(7), 0, 5000);

			found.Select(c => c.Id).Should().BeEquivalentTo(endsOnFrom.Id, startsOnLastDay.Id);
			await FluentActions.Awaiting(() => store.ListOverlappingAsync<WorkforceTimecard>(Dept, nameof(WorkforceTimecard.UserId), nameof(WorkforceTimecard.PeriodEnd), Mon, Mon))
				.Should().ThrowAsync<ArgumentException>();
		}

		// ---------------------------------------------------------------- CR151: every bank

		[Test]
		public async Task E1_Balances_ReadEveryBank_SoAnArchivedBankPastTheFirst200IsLeftOut()
		{
			var banks = Enumerable.Range(0, 205).Select(i => Add(new WorkforceAccrualBank { Name = "Bank " + i, Code = "B" + i, Kind = (int)AccrualBankKinds.Custom, IsArchived = i == 204 })).ToList();
			Balance(Crew1, banks[0], 10m);
			Balance(Crew1, banks[204], 20m);
			var (pay, _) = Services();

			var facts = await pay.GetLaborAnalyticsFactsAsync(As(Admin, Grant), Today, Today, true, includeBalances: true);

			facts.Balances.Should().ContainSingle().Which.BankId.Should().Be(banks[0].Id, "the archived bank, the 205th, is known and left out");
		}

		// ---------------------------------------------------------------- CR064: the selected members' currencies

		[Test]
		public async Task E1_LeaveLiability_ARateInAnotherCurrencyOfAMemberTheFilterLeavesOut_NeverWithholdsTheFigures()
		{
			var bank = Add(new WorkforceAccrualBank { Name = "Vacation", Code = "VAC", Kind = (int)AccrualBankKinds.Vacation });
			Balance(Crew1, bank, 10m);
			Balance(Crew2, bank, 20m);
			Rates((Crew1, "USD", 30m), (Crew2, "CAD", 40m));
			var analytics = Services().Analytics;

			var station1 = await analytics.GetLeaveLiabilityAsync(As(Admin, Grant), new LaborReportFilter { To = Today, GroupId = Station1 });

			station1.MixedCurrencies.Should().BeFalse("only Station 1's member is selected, and their rate is in USD");
			station1.Currency.Should().Be("USD");
			station1.Result.Rows.Should().ContainSingle().Which.HourlyRate.Should().Be(30m);
			station1.Result.TotalAmount.Should().Be(300m);

			var everyone = await analytics.GetLeaveLiabilityAsync(As(Admin, Grant), new LaborReportFilter { To = Today });

			everyone.MixedCurrencies.Should().BeTrue("USD and CAD are never added into one liability");
			everyone.Result.Rows.Should().OnlyContain(r => r.HourlyRate == null);
		}

		// ---------------------------------------------------------------- CR065-CR069: the forecasts

		private static readonly LaborReportFilter NextTwoWeeks = new LaborReportFilter { From = new DateTime(2026, 11, 23), To = new DateTime(2026, 12, 6) };

		[Test]
		public async Task E1_LeaveForecast_AKnownReadThatFails_KeepsThePattern_AndSaysTheKnownFiguresAreMissing()
		{
			_approved.Add(Leave(Crew1, new DateTime(2025, 11, 24), 8m)); // the same week last year (364 days back)
			_timeOff.Setup(t => t.GetApprovedInRangeAsync(Dept, It.Is<DateTime>(d => d >= Today), It.IsAny<DateTime>(), It.IsAny<string>()))
				.ThrowsAsync(new TimeoutException("time off store down"));

			var report = await Services().Analytics.GetLeaveForecastAsync(As(Admin), NextTwoWeeks);

			report.KnownUnavailable.Should().BeTrue();
			report.HistoryUnavailable.Should().BeFalse();
			report.Rows[0].Pattern.Should().Be(8m, "the history is read on its own and survives the failed known read");
			report.Rows[0].PatternYears.Should().Be(1);
		}

		[Test]
		public async Task E1_VacancyForecast_AHistoryReadThatFails_SaysThePatternIsMissing_AndKeepsTheKnownFigures()
		{
			Roster(Schedule(new DateTime(2026, 11, 24), false, Crew1));
			_vacancies.Setup(v => v.GetForDepartmentAsync(Dept, It.IsAny<DateTime>(), It.IsAny<DateTime>(), It.IsAny<bool>())).ThrowsAsync(new TimeoutException("vacancy store down"));

			var report = await Services().Analytics.GetVacancyForecastAsync(As(Admin), NextTwoWeeks);

			report.HistoryUnavailable.Should().BeTrue();
			report.KnownUnavailable.Should().BeFalse();
			report.TotalKnown.Should().Be(1m);
		}

		[Test]
		public async Task E1_VacancyForecast_ADayWhoseLeaveTheRosterCouldNotRead_MarksTheKnownFiguresMissing()
		{
			Roster(Schedule(new DateTime(2026, 11, 24), false, Crew1), Schedule(new DateTime(2026, 11, 25), true));

			var report = await Services().Analytics.GetVacancyForecastAsync(As(Admin), NextTwoWeeks);

			report.KnownUnavailable.Should().BeTrue("nobody is marked on leave on a day whose leave was not read, so its vacancies are missing, not zero");
			report.HistoryUnavailable.Should().BeFalse();
			report.TotalKnown.Should().Be(1m, "the days whose leave was read still count");
		}

		[Test]
		public async Task E1_Forecasts_RefuseARangeLongerThanTheyReturn_BeforeAnyRead_AndTakeTheLongestOne()
		{
			var analytics = Services().Analytics;
			var tooLong = new LaborReportFilter { From = new DateTime(2026, 11, 23), To = new DateTime(2026, 11, 23).AddDays(WeeklyForecaster.MaxWeeks * 7) };

			var leave = await Refused(() => analytics.GetLeaveForecastAsync(As(Admin), tooLong));
			var vacancy = await Refused(() => analytics.GetVacancyForecastAsync(As(Admin), tooLong));

			leave.StatusCode.Should().Be(400);
			leave.Code.Should().Be("InvalidFilter");
			leave.Errors.Should().Equal("Range");
			vacancy.Code.Should().Be("InvalidFilter");
			_timeOff.Verify(t => t.GetApprovedInRangeAsync(It.IsAny<int>(), It.IsAny<DateTime>(), It.IsAny<DateTime>(), It.IsAny<string>()), Times.Never());
			_vacancies.Verify(v => v.GetForDepartmentAsync(It.IsAny<int>(), It.IsAny<DateTime>(), It.IsAny<DateTime>(), It.IsAny<bool>()), Times.Never());

			var longest = new LaborReportFilter { From = tooLong.From, To = tooLong.To.Value.AddDays(-1) };
			var report = await analytics.GetLeaveForecastAsync(As(Admin), longest);
			report.Rows.Should().HaveCount(WeeklyForecaster.MaxWeeks);
			report.To.Should().Be(longest.To.Value, "the reported range is the range the rows cover");
		}

		[Test]
		public async Task E1_LeaveForecast_LeaveBookedAhead_IsNeverAPastYearsSample()
		{
			// A forecast a year and more ahead: its "last year" week is still to come. Leave already booked for it (16 h) is not history; the week two
			// years back (8 h, observed) is the only sample.
			var week = new DateTime(2027, 12, 20); // a Monday
			_approved.Add(Leave(Crew1, week.AddDays(-364), 16m));     // 2026-12-21: booked ahead
			_approved.Add(Leave(Crew1, week.AddDays(-728), 8m));      // 2025-12-22: observed
			var report = await Services().Analytics.GetLeaveForecastAsync(As(Admin), new LaborReportFilter { From = week, To = week.AddDays(6) });

			report.Rows.Should().ContainSingle();
			report.Rows[0].Pattern.Should().Be(8m);
			report.Rows[0].PatternYears.Should().Be(1, "the week one year back has not happened yet");
			_timeOff.Verify(t => t.GetApprovedInRangeAsync(Dept, It.Is<DateTime>(d => d < Today), It.Is<DateTime>(d => d > Today), It.IsAny<string>()), Times.Never(),
				"the history read stops before today");
		}

		[Test]
		public void E1_Forecaster_SkipsAPastWeekNotWhollyObserved_AndCountsWeeks()
		{
			var week = new DateTime(2027, 12, 20);
			var history = new[] { (week.AddDays(-364), 16m), (week.AddDays(-728), 8m) };

			var observed = WeeklyForecaster.Forecast(week, week.AddDays(6), null, history, 3, Today);
			var unbounded = WeeklyForecaster.Forecast(week, week.AddDays(6), null, history, 3);

			observed.Single().Pattern.Should().Be(8m);
			observed.Single().PatternYears.Should().Be(1);
			unbounded.Single().Pattern.Should().Be(12m, "without a cutoff both years are samples (the old behaviour)");
			WeeklyForecaster.WeekCount(new DateTime(2026, 11, 25), new DateTime(2026, 11, 29)).Should().Be(1);
			WeeklyForecaster.WeekCount(new DateTime(2026, 11, 29), new DateTime(2026, 11, 30)).Should().Be(2);
			WeeklyForecaster.WeekCount(new DateTime(2026, 11, 30), new DateTime(2026, 11, 1)).Should().Be(1, "a reversed range forecasts its first week");
		}

		[Test]
		public async Task E1_ForecastExport_LeavesAMissingSeriesBlank_AndSaysSo()
		{
			Roster(Schedule(new DateTime(2026, 11, 24), false, Crew1));
			_vacancies.Setup(v => v.GetForDepartmentAsync(Dept, It.IsAny<DateTime>(), It.IsAny<DateTime>(), It.IsAny<bool>())).ThrowsAsync(new TimeoutException("vacancy store down"));

			var file = await Services().Analytics.ExportAsync(As(Admin), LaborAnalyticsViews.VacancyForecast, NextTwoWeeks, CultureInfo.InvariantCulture);
			var lines = Encoding.UTF8.GetString(file.Content).TrimStart('﻿').Split("\r\n", StringSplitOptions.RemoveEmptyEntries);

			var total = lines.Single(l => l.StartsWith("Total,", StringComparison.Ordinal)).Split(',');
			total[1].Should().NotBeEmpty("the known figures were read");
			total[2].Should().BeEmpty("the pattern is missing, not zero");
			lines.Should().Contain(l => l.Contains("The history could not be read"));
			lines.Should().NotContain(l => l.Contains("Part of the known data"));
		}

		// ---------------------------------------------------------------- CR150: the selected source's members

		[Test]
		public async Task E1_FundingTotal_CountsTheMembersOfTheSelectedSourceOnly()
		{
			var (card1, entries1) = Card(Crew1, Mon, (PayLineKinds.Overtime, 4m, 45m));
			var (card2, entries2) = Card(Crew2, Mon, (PayLineKinds.Overtime, 6m, 45m));
			var grant = Add(new WorkforceFundingSource { Name = "SAFER grant", Kind = (int)FundingSourceKinds.Grant, Revision = 1 });
			var claim = Add(new WorkforceFundingSource { Name = "State claim", Kind = (int)FundingSourceKinds.Grant, Revision = 1 });
			Add(new WorkforceFundingTag { FundingSourceId = grant.Id, TimeEntryId = entries1[0].Id, TimecardId = card1.Id, UserId = Crew1, WorkDate = Mon });
			Add(new WorkforceFundingTag { FundingSourceId = claim.Id, TimeEntryId = entries2[0].Id, TimecardId = card2.Id, UserId = Crew2, WorkDate = Mon });
			var analytics = Services().Analytics;

			var selected = await analytics.GetFundingSummaryAsync(As(Admin, Grant), new LaborReportFilter { From = Mon, To = Mon.AddDays(13), FundingSourceId = grant.Id });
			var all = await analytics.GetFundingSummaryAsync(As(Admin, Grant), new LaborReportFilter { From = Mon, To = Mon.AddDays(13) });

			selected.Rows.Should().ContainSingle().Which.Members.Should().Be(1);
			selected.Totals.Members.Should().Be(1, "the total is the selected source's");
			selected.Totals.OvertimeHours.Should().Be(4m);
			all.Totals.Members.Should().Be(2);
		}
	}
}

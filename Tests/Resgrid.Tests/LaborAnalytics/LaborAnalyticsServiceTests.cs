using System;
using System.Collections.Generic;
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
using Resgrid.Model.Services;
using Resgrid.Model.WorkforcePay;
using Resgrid.Services;
using Resgrid.Tests.Services;

namespace Resgrid.Tests.LaborAnalytics
{
	/// <summary>
	/// Workforce Pro SM9 labor analytics service, over the real SM7 facts feed: the gate (not offered or flag off 404, no read right 403, reads stay
	/// open after a lapse, writes need the licence, the seat and View labor analytics or Manage pay setup), money only for money readers under
	/// their own grant (an approver locked to a group reads that group's hours, never amounts, and never causes a reveal), budgets round-tripped
	/// through protection, one funding source per time entry (tag, move, untag), saved report validation and visibility, and the export audit
	/// (view and row count only, never figures).
	/// </summary>
	[TestFixture]
	public class LaborAnalyticsServiceTests
	{
		private const int Dept = 61;
		private const string Admin = "admin-user";   // department admin: View labor analytics and Manage pay setup by default
		private const string Lead = "lead-user";     // group admin of Station 1: Approve timecards, locked to the group by default
		private const string Crew1 = "crew-1";       // Station 1, no pay rights
		private const string Crew2 = "crew-2";       // Station 2
		private const int Station1 = 10;
		private const int Station2 = 20;
		private const string Grant = "grant-token";
		private static readonly DateTime Mon = new DateTime(2026, 11, 2);

		private sealed class Clock : TimeProvider { public override DateTimeOffset GetUtcNow() => new DateTimeOffset(2026, 11, 20, 12, 0, 0, TimeSpan.Zero); }

		private ShiftLogRows _rows;
		private DateTime _created;
		private bool _offered;
		private WorkforceProSubscriptionStates _state;
		private HashSet<string> _seats;
		private HashSet<string> _flagsOff;
		private Mock<IDepartmentGroupsService> _groups;
		private Mock<IProtectedReadService> _read;
		private Mock<IProtectedWriteService> _write;
		private Mock<IAuditLogsRepository> _audit;
		private List<AuditLog> _audits;

		[SetUp]
		public void SetUp()
		{
			_rows = new ShiftLogRows();
			_created = new DateTime(2026, 1, 1, 0, 0, 0, DateTimeKind.Utc);
			_offered = true;
			_state = WorkforceProSubscriptionStates.Active;
			_seats = new HashSet<string>(new[] { Admin, Lead, Crew1, Crew2 }, StringComparer.OrdinalIgnoreCase);
			_flagsOff = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
			_groups = new Mock<IDepartmentGroupsService>();
			var station1 = Group(Station1, "Station 1", (Lead, true), (Crew1, false));
			var station2 = Group(Station2, "Station 2", (Crew2, false));
			_groups.Setup(g => g.GetAllGroupsForDepartmentAsync(Dept)).ReturnsAsync(() => new List<DepartmentGroup> { station1, station2 });
			_groups.Setup(g => g.GetGroupForUserAsync(It.IsAny<string>(), Dept)).ReturnsAsync((string user, int _) =>
				new[] { station1, station2 }.FirstOrDefault(g => g.Members.Any(m => m.UserId == user)));
			_read = new Mock<IProtectedReadService>();
			_write = new Mock<IProtectedWriteService>();
			_audits = new List<AuditLog>();
			_audit = new Mock<IAuditLogsRepository>();
			_audit.Setup(a => a.InsertAsync(It.IsAny<AuditLog>(), It.IsAny<CancellationToken>(), It.IsAny<bool>())).Callback((AuditLog log, CancellationToken _, bool _) => _audits.Add(log))
				.ReturnsAsync((AuditLog log, CancellationToken _, bool _) => log);
			// Timecards reveal as stored (their test Content is plain JSON); an envelope stays sealed.
			_read.Setup(r => r.ResolveRecordsEntitiesForReadAsync(It.IsAny<int>(), It.IsAny<IReadOnlyList<(WorkforceTimecard Entity, string RowKey)>>(),
					It.IsAny<IReadOnlyDictionary<string, (Func<WorkforceTimecard, string> Get, Action<WorkforceTimecard, string> Set)>>(), It.IsAny<string>(), It.IsAny<string>(), It.IsAny<CancellationToken>()))
				.ReturnsAsync(new ProtectedReadResult());
			// Budgets: sealed to "rgdp:" + base64, unsealed only under the test grant.
			_write.Setup(w => w.PrepareRecordsEntityWriteAsync(It.IsAny<int>(), It.IsAny<WorkforceLaborBudget>(), It.IsAny<WorkforceLaborBudget>(), It.IsAny<string>(),
					It.IsAny<IReadOnlyDictionary<string, (Func<WorkforceLaborBudget, string> Get, Action<WorkforceLaborBudget, string> Set)>>(), It.IsAny<Action>(), It.IsAny<string>(),
					It.IsAny<string>(), It.IsAny<bool>(), It.IsAny<CancellationToken>()))
				.Callback((int _, WorkforceLaborBudget budget, WorkforceLaborBudget _, string _, IReadOnlyDictionary<string, (Func<WorkforceLaborBudget, string> Get, Action<WorkforceLaborBudget, string> Set)> fields,
					Action mark, string _, string _, bool _, CancellationToken _) =>
				{
					foreach (var field in fields.Values) field.Set(budget, ProtectedDataEnvelope.Prefix + Convert.ToBase64String(Encoding.UTF8.GetBytes(field.Get(budget))));
					mark();
				})
				.ReturnsAsync(ProtectedWriteResult.Allowed(true));
			_read.Setup(r => r.ResolveRecordsEntitiesForReadAsync(It.IsAny<int>(), It.IsAny<IReadOnlyList<(WorkforceLaborBudget Entity, string RowKey)>>(),
					It.IsAny<IReadOnlyDictionary<string, (Func<WorkforceLaborBudget, string> Get, Action<WorkforceLaborBudget, string> Set)>>(), It.IsAny<string>(), It.IsAny<string>(), It.IsAny<CancellationToken>()))
				.Callback((int _, IReadOnlyList<(WorkforceLaborBudget Entity, string RowKey)> rows, IReadOnlyDictionary<string, (Func<WorkforceLaborBudget, string> Get, Action<WorkforceLaborBudget, string> Set)> fields,
					string grant, string _, CancellationToken _) =>
				{
					foreach (var (budget, _) in rows)
						foreach (var field in fields.Values)
						{
							var value = field.Get(budget);
							if (grant == Grant && value != null && value.StartsWith(ProtectedDataEnvelope.Prefix, StringComparison.Ordinal))
								field.Set(budget, Encoding.UTF8.GetString(Convert.FromBase64String(value.Substring(ProtectedDataEnvelope.Prefix.Length))));
							else if (grant != Grant) field.Set(budget, ProtectedDataEnvelope.RedactionValue);
						}
				})
				.ReturnsAsync(new ProtectedReadResult());
		}

		private static DepartmentGroup Group(int id, string name, params (string User, bool Admin)[] members) => new DepartmentGroup
		{
			DepartmentGroupId = id, DepartmentId = Dept, Name = name,
			Members = members.Select(m => new DepartmentGroupMember { DepartmentGroupId = id, DepartmentId = Dept, UserId = m.User, IsAdmin = m.Admin }).ToList()
		};

		private (WorkforcePayService Pay, LaborAnalyticsService Analytics) Services()
		{
			var workforcePro = new Mock<IWorkforceProAccessService>();
			workforcePro.Setup(a => a.GetAccessAsync(Dept)).ReturnsAsync(() => !_offered ? WorkforceProAccess.NotOffered(Dept) : new WorkforceProAccess
			{
				DepartmentId = Dept, Offered = true, State = _state, Packs = 1, PackSize = 25, SeatHolderUserIds = new HashSet<string>(_seats, StringComparer.OrdinalIgnoreCase)
			});
			var flags = new Mock<IFeatureToggleService>();
			flags.Setup(f => f.EvaluateFreshAsync(It.IsAny<string>(), Dept)).ReturnsAsync((string key, int _) => new FeatureFlagEvaluation { IsEnabled = !_flagsOff.Contains(key) });
			var departments = new Mock<IDepartmentsService>();
			departments.Setup(d => d.GetDepartmentByIdAsync(Dept, It.IsAny<bool>())).ReturnsAsync(() => new Department { DepartmentId = Dept, ManagingUserId = Admin, TimeZone = "UTC" });
			departments.Setup(d => d.GetDepartmentMemberAsync(It.IsAny<string>(), Dept, It.IsAny<bool>())).ReturnsAsync((string user, int department, bool _) =>
				new DepartmentMember { UserId = user, DepartmentId = department, IsAdmin = user == Admin });
			departments.Setup(d => d.GetAllMembersForDepartmentAsync(Dept)).ReturnsAsync(() => new[] { Admin, Lead, Crew1, Crew2 }
				.Select(u => new DepartmentMember { UserId = u, DepartmentId = Dept, IsAdmin = u == Admin, RankId = u == Crew2 ? 2 : 1 }).ToList());
			var profiles = new Mock<IUserProfileService>();
			profiles.Setup(p => p.GetAllProfilesForDepartmentAsync(Dept, It.IsAny<bool>())).ReturnsAsync(() => new Dictionary<string, UserProfile>(StringComparer.OrdinalIgnoreCase)
			{
				[Crew1] = new UserProfile { UserId = Crew1, FirstName = "=cmd", LastName = "Able" },
				[Crew2] = new UserProfile { UserId = Crew2, FirstName = "Blair", LastName = "Baker" },
				[Lead] = new UserProfile { UserId = Lead, FirstName = "Casey", LastName = "Cole" },
				[Admin] = new UserProfile { UserId = Admin, FirstName = "Drew", LastName = "Dunn" }
			});
			var roles = new Mock<IPersonnelRolesService>();
			var permissions = new Mock<IPermissionsService>(); // no rows: the catalog defaults
			var uow = new Mock<IUnitOfWork>();
			var pay = new WorkforcePayService(_rows, workforcePro.Object, flags.Object, permissions.Object, departments.Object, _groups.Object, roles.Object, profiles.Object,
				new Mock<IShiftStaffingService>().Object, new Mock<ICompensationCostService>().Object, uow.Object, new Mock<IAuditLogsRepository>().Object,
				new Mock<IEventAggregator>().Object, new Lazy<IProtectedReadService>(() => _read.Object), new Lazy<IProtectedWriteService>(() => _write.Object),
				new Lazy<ITimeOffService>(() => new Mock<ITimeOffService>().Object), new Lazy<IWorkforceService>(() => new Mock<IWorkforceService>().Object),
				new Lazy<IBusinessOperationsAccessService>(() => new Mock<IBusinessOperationsAccessService>().Object),
				new Mock<IEmployeeCompensationProfileRepository>().Object, new Mock<IDomainEventOutboxService>().Object);
			var analytics = new LaborAnalyticsService(new Lazy<IWorkforcePayService>(() => pay), _rows, workforcePro.Object, flags.Object, permissions.Object, departments.Object,
				_groups.Object, roles.Object, profiles.Object, new Lazy<ITimeOffService>(() => new Mock<ITimeOffService>().Object),
				new Lazy<IRosterService>(() => new Mock<IRosterService>().Object), new Lazy<IShiftPositionsService>(() => new Mock<IShiftPositionsService>().Object),
				new Mock<IStaffingVacanciesRepository>().Object, _audit.Object, uow.Object, new Lazy<IProtectedReadService>(() => _read.Object),
				new Lazy<IProtectedWriteService>(() => _write.Object), new Clock());
			return (pay, analytics);
		}

		private LaborAnalyticsService Analytics() => Services().Analytics;

		private static WorkforcePayActor As(string user, string grant = null) => new WorkforcePayActor { DepartmentId = Dept, UserId = user, GrantToken = grant, IpAddress = "10.0.0.9", UserAgent = "tests" };

		private static readonly LaborReportFilter November = new LaborReportFilter { From = Mon, To = Mon.AddDays(13) };

		private T Add<T>(T row) where T : WorkforceRow
		{
			row.Id ??= Guid.NewGuid().ToString("D");
			row.DepartmentId = Dept;
			row.CreatedOn = _created = _created.AddSeconds(1);
			row.CreatedBy = Admin;
			_rows.All.Add(row);
			return row;
		}

		/// <summary>A card with one priced line per (kind, hours, amount), each from its own time entry. Each line is rated as SM7 rates it: the rate
		/// is the amount per hour (base rate × the pay code's multiplier), and a line with no amount (comp time) has no rate.</summary>
		private (WorkforceTimecard Card, List<WorkforceTimeEntry> Entries) Card(string user, DateTime start, string content, params (PayLineKinds Kind, decimal Hours, decimal Amount)[] lines)
		{
			var card = new WorkforceTimecard { Id = Guid.NewGuid().ToString("D"), UserId = user, PayCalendarId = "cal", PeriodStart = start, PeriodEnd = start.AddDays(6), Revision = 1 };
			var entries = lines.Select((l, i) => Add(new WorkforceTimeEntry { TimecardId = card.Id, UserId = user, WorkDate = start.AddDays(i), Hours = l.Hours, Revision = 1, ShiftDayId = 500 + i })).ToList();
			card.PayLinesJson = JsonConvert.SerializeObject(lines.Select((l, i) => new PayLine { Date = start.AddDays(i), Kind = (int)l.Kind, Hours = l.Hours, EntryId = entries[i].Id }).ToList());
			card.Content = content ?? JsonConvert.SerializeObject(new
			{
				Money = new WorkforceTimecardMoney { Currency = "USD" },
				Lines = lines.Select((l, i) => new { Index = i, Rate = l.Hours > 0m && l.Amount > 0m ? l.Amount / l.Hours : (decimal?)null, l.Amount }).ToList()
			});
			Add(card);
			return (card, entries);
		}

		private void SeedCards()
		{
			Card(Crew1, Mon, null, (PayLineKinds.Worked, 8m, 240m), (PayLineKinds.Overtime, 4m, 180m), (PayLineKinds.DoubleTime, 2m, 120m));
			Card(Lead, Mon, null, (PayLineKinds.Overtime, 6m, 300m));
			Card(Crew2, Mon, null, (PayLineKinds.Overtime, 10m, 450m), (PayLineKinds.Comp, 3m, 0m));
		}

		private static async Task<LaborAnalyticsException> Refused(Func<Task> call)
		{
			try { await call(); }
			catch (LaborAnalyticsException ex) { return ex; }
			throw new AssertionException("Expected the call to be refused with a LaborAnalyticsException.");
		}

		private void ReadOfCards(Times times) => _read.Verify(r => r.ResolveRecordsEntitiesForReadAsync(It.IsAny<int>(), It.IsAny<IReadOnlyList<(WorkforceTimecard Entity, string RowKey)>>(),
			It.IsAny<IReadOnlyDictionary<string, (Func<WorkforceTimecard, string> Get, Action<WorkforceTimecard, string> Set)>>(), It.IsAny<string>(), It.IsAny<string>(), It.IsAny<CancellationToken>()), times);

		// ---------------------------------------------------------------- gate

		[Test]
		public async Task NotOffered_TheModuleIsHidden_AndEveryReadIs404()
		{
			_offered = false;
			var analytics = Analytics();

			(await analytics.GetAccessAsync(Dept, Admin)).Offered.Should().BeFalse();
			(await Refused(() => analytics.GetOvertimeSpendAsync(As(Admin), November))).StatusCode.Should().Be(404);
		}

		[Test]
		public async Task LaborAnalyticsFlagOff_404_EvenForTheAdmin()
		{
			_flagsOff.Add(FeatureFlagKeys.WorkforceLaborAnalytics);
			var analytics = Analytics();

			(await analytics.GetAccessAsync(Dept, Admin)).Offered.Should().BeFalse();
			var refused = await Refused(() => analytics.GetLeaveLiabilityAsync(As(Admin), November));
			refused.StatusCode.Should().Be(404);
			refused.Code.Should().Be("LaborAnalyticsUnavailable");
		}

		[Test]
		public async Task AMemberWithoutAPayRight_CannotRead()
		{
			var analytics = Analytics();

			var access = await analytics.GetAccessAsync(Dept, Crew1);
			access.Offered.Should().BeTrue();
			access.CanRead.Should().BeFalse();
			(await Refused(() => analytics.GetOvertimeSpendAsync(As(Crew1), November))).Code.Should().Be("PermissionRequired");
		}

		[Test]
		public async Task Admin_ReadsEveryMembersOvertime_WithAmountsUnderTheirGrant()
		{
			SeedCards();

			var report = await Analytics().GetOvertimeSpendAsync(As(Admin, Grant), November);

			report.DepartmentWide.Should().BeTrue();
			report.MoneyIncluded.Should().BeTrue();
			report.Currency.Should().Be("USD");
			report.Rows.Select(r => r.Key).Should().BeEquivalentTo(Crew1, Lead, Crew2);
			report.Totals.OvertimeHours.Should().Be(20m);
			report.Totals.DoubleTimeHours.Should().Be(2m);
			report.Totals.CompHours.Should().Be(3m);
			report.Totals.Amount.Should().Be(1050m, "overtime, double time and comp time lines; the worked line is not overtime");
		}

		[Test]
		public async Task ApproverLockedToTheirGroup_ReadsThatGroupsHoursOnly_AndNeverCausesAReveal()
		{
			SeedCards();

			var report = await Analytics().GetOvertimeSpendAsync(As(Lead, Grant), November);

			report.DepartmentWide.Should().BeFalse();
			report.ScopeGroupId.Should().Be(Station1);
			report.MoneyIncluded.Should().BeFalse();
			report.Rows.Select(r => r.Key).Should().BeEquivalentTo(Crew1, Lead);
			report.Rows.Should().OnlyContain(r => r.Amount == null, "amounts are left out for an hours-only reader, never shown as zero");
			ReadOfCards(Times.Never());
		}

		[Test]
		public async Task SealedCards_LeaveEveryAmountOut_AndSayTheyWereWithheld()
		{
			Card(Crew1, Mon, ProtectedDataEnvelope.Prefix + "c2VhbGVk", (PayLineKinds.Overtime, 4m, 180m));

			var report = await Analytics().GetOvertimeSpendAsync(As(Admin), November);

			report.MoneyWithheld.Should().BeTrue();
			report.MoneyIncluded.Should().BeFalse();
			report.Totals.OvertimeHours.Should().Be(4m);
			report.Totals.Amount.Should().BeNull();
		}

		[Test]
		public async Task OvertimeSpend_ByRank_UsesTheMembershipRank()
		{
			SeedCards();

			var report = await Analytics().GetOvertimeSpendAsync(As(Admin, Grant), new LaborReportFilter { From = Mon, To = Mon.AddDays(13), GroupBy = LaborDimensions.Rank });

			report.Rows.Select(r => (r.Key, r.OvertimeHours)).Should().BeEquivalentTo(new[] { ("1", 10m), ("2", 10m) });
		}

		[Test]
		public async Task AfterALapse_ReadsStayOpen_ButWritesAre402()
		{
			SeedCards();
			_state = WorkforceProSubscriptionStates.None;
			var analytics = Analytics();

			(await analytics.GetAccessAsync(Dept, Admin)).ReadOnly.Should().BeTrue();
			(await analytics.GetOvertimeSpendAsync(As(Admin), November)).Totals.OvertimeHours.Should().Be(20m);
			var refused = await Refused(() => analytics.SaveBudgetAsync(As(Admin, Grant), Budget()));
			refused.StatusCode.Should().Be(402);
			refused.Code.Should().Be("WorkforceProRequired");
		}

		[Test]
		public async Task Writes_NeedTheActorsSeat_AndAManagerRight()
		{
			_seats.Remove(Admin);
			var analytics = Analytics();

			(await Refused(() => analytics.SaveBudgetAsync(As(Admin, Grant), Budget()))).Code.Should().Be("SeatRequired");
			(await Refused(() => analytics.SaveFundingSourceAsync(As(Lead), new WorkforceFundingSource { Name = "FEMA", Kind = (int)FundingSourceKinds.Grant })))
				.Code.Should().Be("PermissionRequired", "an approver reads labor analytics but does not manage it");
		}

		// ---------------------------------------------------------------- budgets

		private static LaborBudgetInput Budget(decimal? amount = 5000m) => new LaborBudgetInput
		{
			Name = "FY27 overtime", StartDate = new DateTime(2026, 11, 1), EndDate = new DateTime(2027, 10, 31), OvertimeAmount = amount, OvertimeHours = 200m, Note = "Council approved"
		};

		[Test]
		public async Task Budget_FiguresAreSealedAtRest_RevealedForAMoneyReader_AndHiddenFromAnHoursOnlyReader()
		{
			var analytics = Analytics();

			var saved = await analytics.SaveBudgetAsync(As(Admin, Grant), Budget());

			var stored = _rows.Of<WorkforceLaborBudget>().Single();
			stored.IsProtected.Should().BeTrue();
			stored.Content.Should().StartWith(ProtectedDataEnvelope.Prefix);
			stored.Content.Should().NotContain("5000");
			saved.OvertimeAmount.Should().Be(5000m);

			var revealed = await analytics.GetBudgetAsync(As(Admin, Grant), stored.Id);
			revealed.OvertimeAmount.Should().Be(5000m);
			revealed.OvertimeHours.Should().Be(200m);
			revealed.Note.Should().Be("Council approved");
			revealed.Withheld.Should().BeFalse();

			var withheld = await analytics.GetBudgetAsync(As(Admin), stored.Id);
			withheld.Withheld.Should().BeTrue();
			withheld.OvertimeAmount.Should().BeNull();

			var hoursOnly = await analytics.GetBudgetAsync(As(Lead, Grant), stored.Id);
			hoursOnly.FiguresHidden.Should().BeTrue();
			hoursOnly.OvertimeAmount.Should().BeNull();

			var audit = _audits.Single(a => a.LogType == (int)AuditLogTypes.LaborBudgetChanged);
			audit.Data.Should().Contain(stored.Id).And.NotContain("5000").And.NotContain("Council");
		}

		[Test]
		public async Task Budget_AnEditWithoutAnAmount_KeepsTheSealedFigures()
		{
			var analytics = Analytics();
			await analytics.SaveBudgetAsync(As(Admin, Grant), Budget());
			var stored = _rows.Of<WorkforceLaborBudget>().Single();
			var sealedContent = stored.Content;

			var input = Budget(null);
			input.Id = stored.Id;
			input.Name = "FY27 overtime (revised)";
			input.Revision = stored.Revision;
			await analytics.SaveBudgetAsync(As(Admin, Grant), input);

			var after = _rows.Of<WorkforceLaborBudget>().Single();
			after.Name.Should().Be("FY27 overtime (revised)");
			after.Content.Should().Be(sealedContent);
			after.Revision.Should().Be(2);
			(await analytics.GetBudgetAsync(As(Admin, Grant), stored.Id)).OvertimeAmount.Should().Be(5000m);
		}

		[Test]
		public async Task Budget_IsValidated()
		{
			var analytics = Analytics();

			(await Refused(() => analytics.SaveBudgetAsync(As(Admin, Grant), Budget(null)))).Code.Should().Be("AmountRequired");
			(await Refused(() => analytics.SaveBudgetAsync(As(Admin, Grant), Budget(-1m)))).Code.Should().Be("InvalidAmount");
			var reversed = Budget();
			reversed.EndDate = reversed.StartDate.AddDays(-1);
			(await Refused(() => analytics.SaveBudgetAsync(As(Admin, Grant), reversed))).Code.Should().Be("InvalidRange");
			var unknownGroup = Budget();
			unknownGroup.GroupId = 999;
			(await Refused(() => analytics.SaveBudgetAsync(As(Admin, Grant), unknownGroup))).Code.Should().Be("GroupNotFound");
			_rows.Of<WorkforceLaborBudget>().Should().BeEmpty();
		}

		// ---------------------------------------------------------------- funding sources and tags

		private WorkforceFundingSource Source(string name, bool archived = false) =>
			Add(new WorkforceFundingSource { Name = name, Kind = (int)FundingSourceKinds.Grant, IsArchived = archived, Revision = 1 });

		[Test]
		public async Task Tagging_OneSourcePerEntry_TagMoveAndUntag()
		{
			var (_, entries) = Card(Crew1, Mon, null, (PayLineKinds.Overtime, 4m, 180m), (PayLineKinds.Overtime, 2m, 90m));
			var grant = Source("SAFER grant");
			var claim = Source("State fire assistance claim");
			var archived = Source("Old grant", true);
			var analytics = Analytics();
			var e1 = entries[0].Id;
			var e2 = entries[1].Id;

			(await analytics.TagEntriesAsync(As(Admin), new LaborTagInput { FundingSourceId = grant.Id, EntryIds = new List<string> { e1, e2 } })).Tagged.Should().Be(2);
			(await analytics.TagEntriesAsync(As(Admin), new LaborTagInput { FundingSourceId = grant.Id, EntryIds = new List<string> { e1 } })).Unchanged.Should().Be(1);
			var moved = await analytics.TagEntriesAsync(As(Admin), new LaborTagInput { FundingSourceId = claim.Id, EntryIds = new List<string> { e1 } });
			moved.Moved.Should().Be(1);
			_rows.Of<WorkforceFundingTag>().Where(t => t.TimeEntryId == e1).Select(t => t.FundingSourceId).Should().Equal(claim.Id);
			(await analytics.TagEntriesAsync(As(Admin), new LaborTagInput { FundingSourceId = null, EntryIds = new List<string> { e2 } })).Untagged.Should().Be(1);
			_rows.Of<WorkforceFundingTag>().Should().ContainSingle();

			(await Refused(() => analytics.TagEntriesAsync(As(Admin), new LaborTagInput { FundingSourceId = archived.Id, EntryIds = new List<string> { e2 } }))).Code.Should().Be("FundingSourceArchived");
			(await Refused(() => analytics.TagEntriesAsync(As(Admin), new LaborTagInput { FundingSourceId = grant.Id, EntryIds = new List<string> { "missing" } }))).Code.Should().Be("TimeEntryNotFound");
			(await Refused(() => analytics.DeleteFundingSourceAsync(As(Admin), claim.Id))).Code.Should().Be("FundingSourceInUse");

			var audits = _audits.Where(a => a.LogType == (int)AuditLogTypes.LaborFundingTagsChanged).ToList();
			audits.Should().HaveCount(4);
			audits[2].Data.Should().Contain("\"Moved\":1");

			var funding = await analytics.GetFundingSummaryAsync(As(Admin, Grant), November);
			funding.Rows.Single(r => r.Key == claim.Id).OvertimeHours.Should().Be(4m);
			funding.Rows.Single(r => r.Key == claim.Id).Amount.Should().Be(180m);
			funding.Rows.Single(r => r.Key == string.Empty).OvertimeHours.Should().Be(2m, "the untagged overtime is its own row");
		}

		[Test]
		public async Task FundingSource_DuplicateActiveNameIsRefused()
		{
			Source("SAFER grant");

			(await Refused(() => Analytics().SaveFundingSourceAsync(As(Admin), new WorkforceFundingSource { Name = "safer grant", Kind = (int)FundingSourceKinds.Grant })))
				.Code.Should().Be("FundingSourceExists");
		}

		[Test]
		public async Task TaggingPage_ListsOvertimeEntries_HoursOnly_WithTheirSource()
		{
			var (_, entries) = Card(Crew1, Mon, null, (PayLineKinds.Worked, 8m, 240m), (PayLineKinds.Overtime, 4m, 180m));
			var grant = Source("SAFER grant");
			var analytics = Analytics();
			await analytics.TagEntriesAsync(As(Admin), new LaborTagInput { FundingSourceId = grant.Id, EntryIds = new List<string> { entries[1].Id } });

			var page = await analytics.GetTaggingPageAsync(As(Admin, Grant), Mon, Mon.AddDays(6));

			page.Entries.Should().ContainSingle();
			page.Entries[0].EntryId.Should().Be(entries[1].Id);
			page.Entries[0].FundingSourceName.Should().Be("SAFER grant");
			(await analytics.GetTaggingPageAsync(As(Admin), Mon, Mon.AddDays(6), untaggedOnly: true)).Entries.Should().BeEmpty();
			ReadOfCards(Times.Never());
		}

		// ---------------------------------------------------------------- saved reports

		[Test]
		public async Task SavedReport_IsValidated()
		{
			var analytics = Analytics();

			var unknown = await Refused(() => analytics.SaveReportAsync(As(Admin), new LaborSavedReportInput { Name = "x", ViewKey = "payroll" }));
			unknown.Code.Should().Be("SavedReportInvalid");
			unknown.Errors.Should().Contain("ViewKey");
			var badFilter = await Refused(() => analytics.SaveReportAsync(As(Admin), new LaborSavedReportInput
			{
				Name = "x", ViewKey = LaborAnalyticsViews.OvertimeSpend, Filter = new LaborReportFilter { GroupBy = "nope", RelativeDays = 0 }
			}));
			badFilter.Errors.Should().Contain(new[] { "GroupBy", "RelativeDays" });
			(await Refused(() => analytics.SaveReportAsync(As(Admin), new LaborSavedReportInput { Name = " ", ViewKey = LaborAnalyticsViews.Funding }))).Errors.Should().Contain("Name");
			_rows.Of<WorkforceLaborSavedReport>().Should().BeEmpty();
		}

		[Test]
		public async Task SavedReport_PrivateIsTheMembersOwn_SharedNeedsAManager()
		{
			var analytics = Analytics();
			var filter = new LaborReportFilter { RelativeDays = 90, GroupBy = LaborDimensions.Station };

			var mine = await analytics.SaveReportAsync(As(Lead), new LaborSavedReportInput { Name = "My station OT", ViewKey = LaborAnalyticsViews.OvertimeSpend, Filter = filter });
			mine.IsMine.Should().BeTrue();
			mine.CanEdit.Should().BeTrue();
			(await Refused(() => analytics.SaveReportAsync(As(Lead), new LaborSavedReportInput { Name = "For all", ViewKey = LaborAnalyticsViews.Funding, IsShared = true })))
				.Code.Should().Be("PermissionRequired");

			var shared = await analytics.SaveReportAsync(As(Admin), new LaborSavedReportInput { Name = "Department OT", ViewKey = LaborAnalyticsViews.OvertimeSpend, Filter = filter, IsShared = true });
			await analytics.SaveReportAsync(As(Admin), new LaborSavedReportInput { Name = "Admin only", ViewKey = LaborAnalyticsViews.LeaveLiability });

			var leads = await analytics.GetSavedReportsAsync(As(Lead));
			leads.Select(r => r.Name).Should().BeEquivalentTo("My station OT", "Department OT");
			leads.Single(r => r.Id == shared.Id).CanEdit.Should().BeFalse();
			leads.Single(r => r.Id == shared.Id).Filter.GroupBy.Should().Be(LaborDimensions.Station);
			(await Refused(() => analytics.DeleteSavedReportAsync(As(Lead), shared.Id))).Code.Should().Be("PermissionRequired");
			(await Refused(() => analytics.GetSavedReportAsync(As(Lead), _rows.Of<WorkforceLaborSavedReport>().Single(r => r.Name == "Admin only").Id))).StatusCode.Should().Be(404);
		}

		// ---------------------------------------------------------------- export

		[Test]
		public async Task Export_AuditsTheViewAndRowCountOnly_AndEscapesFormulaNames()
		{
			SeedCards();

			var file = await Analytics().ExportAsync(As(Admin, Grant), LaborAnalyticsViews.OvertimeSpend, November, System.Globalization.CultureInfo.InvariantCulture);
			var csv = Encoding.UTF8.GetString(file.Content).TrimStart('﻿');

			file.FileName.Should().Be("labor-overtime-spend-20261102-20261115.csv");
			file.RowCount.Should().Be(4, "three members and the total");
			csv.Split("\r\n")[0].Should().EndWith("(USD)");
			csv.Should().Contain("'=cmd Able");
			var audit = _audits.Single(a => a.LogType == (int)AuditLogTypes.LaborReportExported);
			JsonConvert.DeserializeObject<Dictionary<string, object>>(audit.Data).Keys.Should().BeEquivalentTo("View", "Rows");
			audit.Data.Should().NotContain("1050").And.NotContain("450");
		}

		[Test]
		public async Task Export_ForAnHoursOnlyReader_HasNoAmountColumn()
		{
			SeedCards();

			var file = await Analytics().ExportAsync(As(Lead, Grant), LaborAnalyticsViews.OvertimeSpend, November, System.Globalization.CultureInfo.InvariantCulture);
			var header = Encoding.UTF8.GetString(file.Content).TrimStart('﻿').Split("\r\n")[0];

			header.Should().NotContain("Estimated cost").And.NotContain("(USD)");
			(await Refused(() => Analytics().ExportAsync(As(Admin), "payroll", November))).Code.Should().Be("UnknownView");
		}

		// ---------------------------------------------------------------- facts feed

		[Test]
		public async Task FactsFeed_CarriesTheEntrysShiftDay_AndRefusesAnApproversMoney()
		{
			SeedCards();
			var (pay, _) = Services();

			var facts = await pay.GetLaborAnalyticsFactsAsync(As(Lead, Grant), Mon, Mon.AddDays(13), true);

			facts.DepartmentWide.Should().BeFalse();
			facts.MoneyRequested.Should().BeFalse();
			facts.MemberUserIds.Should().BeEquivalentTo(Crew1, Lead);
			facts.Facts.Should().OnlyContain(f => f.Amount == null && f.ShiftDayId != null);
			(await Refused(() => Analytics().GetOvertimeSpendAsync(As(Crew1), November))).StatusCode.Should().Be(403);
		}

		[Test]
		public async Task EstimatedCost_IsHoursOrUnitsTimesTheLinesRate_AndNeverTheStoredAmount()
		{
			// Shifts plan §8 "Hours and rate only": hours × (base rate × multiplier), or units × the code's amount per unit, and nothing else. A
			// stored amount that carries more (components, a load factor) is ignored, and an approver's fixed amount (no rate) adds nothing.
			var stipend = Add(new WorkforcePayCode { Code = "STIP", Name = "Call stipend", Basis = (int)PayCodeBases.FlatPerUnit, FlatAmount = 25m, IsPaid = true });
			var card = new WorkforceTimecard { Id = Guid.NewGuid().ToString("D"), UserId = Crew1, PayCalendarId = "cal", PeriodStart = Mon, PeriodEnd = Mon.AddDays(6), Revision = 1 };
			card.PayLinesJson = JsonConvert.SerializeObject(new List<PayLine>
			{
				new PayLine { Date = Mon, Kind = (int)PayLineKinds.Overtime, Hours = 4m },
				new PayLine { Date = Mon.AddDays(1), Kind = (int)PayLineKinds.Worked, Hours = 0m, Units = 3m, PayCodeId = stipend.Id },
				new PayLine { Date = Mon.AddDays(2), Kind = (int)PayLineKinds.Overtime, Hours = 2m }
			});
			card.Content = JsonConvert.SerializeObject(new
			{
				Money = new WorkforceTimecardMoney { Currency = "USD" },
				Lines = new object[]
				{
					new { Index = 0, Rate = 45m, Amount = 999m },
					new { Index = 1, Rate = 25m, Amount = 75m },
					new { Index = 2, Rate = (decimal?)null, Amount = 500m }
				}
			});
			Add(card);
			var (pay, _) = Services();

			var facts = await pay.GetLaborAnalyticsFactsAsync(As(Admin, Grant), Mon, Mon.AddDays(6), true);

			facts.MoneyIncluded.Should().BeTrue();
			facts.Facts.OrderBy(f => f.Date).Select(f => f.Amount).Should().Equal(new decimal?[] { 180m, 75m, 0m },
				"4 h × 45, 3 units × 25, and the fixed 500 is not hours × rate");
		}
	}
}

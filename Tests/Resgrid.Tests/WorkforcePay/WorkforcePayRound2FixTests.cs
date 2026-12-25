using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Autofac;
using FluentAssertions;
using Moq;
using Newtonsoft.Json;
using NUnit.Framework;
using Resgrid.Model;
using Resgrid.Model.DepartmentTasks;
using Resgrid.Model.Events;
using Resgrid.Model.Providers;
using Resgrid.Model.Reporting;
using Resgrid.Model.Repositories;
using Resgrid.Model.Repositories.Queries;
using Resgrid.Model.Services;
using Resgrid.Model.Workforce;
using Resgrid.Model.WorkforcePay;
using Resgrid.Services;
using Resgrid.Tests.Services;

namespace Resgrid.Tests.WorkforcePay
{
	/// <summary>
	/// PR #599 review round 2 (SM7 timecards): amount-only adjustments priced and exported (K4), every punch read (O19), a card never cut to a
	/// period its calendar no longer has (M2), per-date rates inside a period (O14), no sum across currencies (O15), traded time in punch-only
	/// mode (O16), the reviewed money compared before a freeze (O17), one card per work date across calendars (O18), a payout line tied to its
	/// bank debit (C32, O12), and the Business Ops copy queued durably with the facts it was approved with (O11, O13).
	/// </summary>
	[TestFixture]
	public partial class WorkforcePayRound2FixTests
	{
		private sealed class Clock : TimeProvider
		{
			public DateTimeOffset Now;
			public override DateTimeOffset GetUtcNow() => Now;
		}

		private const int Dept = 41;
		private const string Admin = "admin-user";     // department admin (managing user), seated
		private const string Member = "member-user";   // no role or group, seated
		private const string Reg = "code-reg";
		private const string Ot = "code-ot";
		private const string Cal1 = "cal-1";
		private const string Cal2 = "cal-2";
		/// <summary>Monday 2026-11-16: cal-1 (weekly from Monday 2026-11-02) runs 11-16..11-22.</summary>
		private static readonly DateTime Mon = new DateTime(2026, 11, 16);

		private ShiftLogRows _rows;
		private Clock _clock;
		private DateTime _created;
		private int _shiftDayIds;
		private List<OnShiftHoursEntry> _roster;
		private Func<string, DateTime, MemberCompensation> _rate;
		private List<EmployeeCompensationProfile> _memberProfiles;
		private List<EmployeeCompensationProfile> _defaultProfiles;
		private List<DateTime> _resolvedAsOf;
		private List<AuditLog> _audits;
		private List<(string Producer, DomainEventEnvelope Envelope)> _enqueued;
		private Dictionary<string, WorkforceWorkEntry> _workEntries;
		private List<WorkforceWorkEntry> _saves;
		private Mock<IWorkforceProAccessService> _workforcePro;
		private Mock<IFeatureToggleService> _flags;
		private Mock<IPermissionsService> _permissions;
		private Mock<IDepartmentsService> _departments;
		private Mock<IDepartmentGroupsService> _groups;
		private Mock<IPersonnelRolesService> _roles;
		private Mock<IUserProfileService> _profiles;
		private Mock<IShiftStaffingService> _staffing;
		private Mock<ICompensationCostService> _compensation;
		private Mock<IUnitOfWork> _uow;
		private Mock<IAuditLogsRepository> _audit;
		private Mock<IEventAggregator> _events;
		private Mock<IProtectedReadService> _read;
		private Mock<IProtectedWriteService> _write;
		private Mock<ITimeOffService> _timeOff;
		private Mock<IWorkforceService> _workforce;
		private Mock<IBusinessOperationsAccessService> _businessOps;
		private Mock<IEmployeeCompensationProfileRepository> _profileRows;
		private Mock<IDomainEventOutboxService> _outbox;

		[SetUp]
		public void SetUp()
		{
			_rows = new ShiftLogRows();
			_clock = new Clock { Now = new DateTimeOffset(2026, 11, 20, 12, 0, 0, TimeSpan.Zero) };
			_created = new DateTime(2026, 1, 1, 0, 0, 0, DateTimeKind.Utc);
			_shiftDayIds = 500;
			_roster = new List<OnShiftHoursEntry>();
			_rate = (user, asOf) => Comp(Profile(20m));
			_memberProfiles = new List<EmployeeCompensationProfile>();
			_defaultProfiles = new List<EmployeeCompensationProfile> { Profile(20m) };
			_resolvedAsOf = new List<DateTime>();
			_audits = new List<AuditLog>();
			_enqueued = new List<(string, DomainEventEnvelope)>();
			_workEntries = new Dictionary<string, WorkforceWorkEntry>(StringComparer.Ordinal);
			_saves = new List<WorkforceWorkEntry>();

			_workforcePro = new Mock<IWorkforceProAccessService>();
			_workforcePro.Setup(a => a.GetAccessAsync(Dept)).ReturnsAsync(() => new WorkforceProAccess
			{
				DepartmentId = Dept, Offered = true, State = WorkforceProSubscriptionStates.Active, Packs = 1, PackSize = 25,
				SeatHolderUserIds = new HashSet<string>(new[] { Admin, Member }, StringComparer.OrdinalIgnoreCase)
			});
			_flags = new Mock<IFeatureToggleService>();
			_flags.Setup(f => f.EvaluateFreshAsync(It.IsAny<string>(), Dept)).ReturnsAsync(() => new FeatureFlagEvaluation { IsEnabled = true });
			_permissions = new Mock<IPermissionsService>();
			_departments = new Mock<IDepartmentsService>();
			_departments.Setup(d => d.GetDepartmentByIdAsync(Dept, It.IsAny<bool>())).ReturnsAsync(() => new Department { DepartmentId = Dept, ManagingUserId = Admin, TimeZone = "UTC" });
			_departments.Setup(d => d.GetDepartmentMemberAsync(It.IsAny<string>(), Dept, It.IsAny<bool>())).ReturnsAsync((string user, int department, bool _) =>
				new DepartmentMember { UserId = user, DepartmentId = department, IsAdmin = string.Equals(user, Admin, StringComparison.OrdinalIgnoreCase) });
			_groups = new Mock<IDepartmentGroupsService>();
			_roles = new Mock<IPersonnelRolesService>();
			_profiles = new Mock<IUserProfileService>();
			_staffing = new Mock<IShiftStaffingService>();
			_staffing.Setup(s => s.GetOnShiftHoursAsync(Dept, It.IsAny<DateTime>(), It.IsAny<DateTime>(), It.IsAny<int?>(), It.IsAny<int?>(), It.IsAny<string>()))
				.ReturnsAsync(() => new OnShiftHoursReport
				{
					People = _roster.GroupBy(e => e.UserId).Select(g => new OnShiftHoursPerson { UserId = g.Key, Entries = g.ToList() }).ToList()
				});
			_compensation = new Mock<ICompensationCostService>();
			_compensation.Setup(c => c.ResolveMemberProfilesAsync(Dept, It.IsAny<IEnumerable<(string UserId, IReadOnlyCollection<int> RoleIds)>>(), It.IsAny<DateTime>()))
				.ReturnsAsync((int department, IEnumerable<(string UserId, IReadOnlyCollection<int> RoleIds)> members, DateTime asOf) =>
				{
					_resolvedAsOf.Add(asOf.Date);
					return members.ToDictionary(m => m.UserId, m => _rate(m.UserId, asOf.Date), StringComparer.OrdinalIgnoreCase);
				});
			_uow = new Mock<IUnitOfWork>();
			_audit = new Mock<IAuditLogsRepository>();
			_audit.Setup(a => a.InsertAsync(It.IsAny<AuditLog>(), It.IsAny<CancellationToken>(), It.IsAny<bool>()))
				.ReturnsAsync((AuditLog log, CancellationToken _, bool __) => { _audits.Add(log); return log; });
			_events = new Mock<IEventAggregator>();
			_read = new Mock<IProtectedReadService>();
			_write = new Mock<IProtectedWriteService>();
			Adp<WorkforceTimecard>();
			Adp<WorkforceTimeEntry>();
			Adp<WorkforceTimecardEvent>();
			Adp<WorkforceAccrualEntry>();
			_timeOff = new Mock<ITimeOffService>();
			_timeOff.Setup(t => t.GetTypesAsync(Dept, It.IsAny<bool>())).ReturnsAsync(() => new List<TimeOffType>());
			_timeOff.Setup(t => t.GetApprovedInRangeAsync(Dept, It.IsAny<DateTime>(), It.IsAny<DateTime>(), It.IsAny<string>())).ReturnsAsync(() => new List<TimeOffRequest>());
			_workforce = new Mock<IWorkforceService>();
			_workforce.Setup(w => w.GetOrCreateWorkerForUserAsync(Dept, It.IsAny<string>(), It.IsAny<string>(), It.IsAny<CancellationToken>()))
				.ReturnsAsync((int department, string user, string actor, CancellationToken _) => new WorkforceWorker { WorkforceWorkerId = "w-" + user, DepartmentId = department, UserId = user });
			_workforce.Setup(w => w.GetWorkEntriesForWorkerAsync(Dept, It.IsAny<string>(), It.IsAny<DateTime>(), It.IsAny<DateTime>()))
				.ReturnsAsync(() => _workEntries.Values.Select(Clone).ToList());
			_workforce.Setup(w => w.SaveWorkEntryAsync(It.IsAny<WorkforceWorkEntry>(), It.IsAny<string>(), It.IsAny<string>(), It.IsAny<string>(), It.IsAny<CancellationToken>()))
				.ReturnsAsync((WorkforceWorkEntry entry, string user, string ip, string agent, CancellationToken _) =>
				{
					_saves.Add(Clone(entry));
					_workEntries[entry.ExternalId] = Clone(entry);
					return entry;
				});
			_businessOps = new Mock<IBusinessOperationsAccessService>();
			_businessOps.Setup(b => b.CanUseWorkforceAsync(Dept)).ReturnsAsync(true);
			_businessOps.Setup(b => b.CanUseWorkforceOrThrowAsync(Dept)).ReturnsAsync(true);
			_profileRows = new Mock<IEmployeeCompensationProfileRepository>();
			_profileRows.Setup(p => p.GetMemberProfilesAsync(Dept, It.IsAny<string>())).ReturnsAsync(() => _memberProfiles.AsEnumerable());
			_profileRows.Setup(p => p.GetDefaultsForDepartmentAsync(Dept)).ReturnsAsync(() => _defaultProfiles.AsEnumerable());
			_outbox = new Mock<IDomainEventOutboxService>();
			_outbox.Setup(o => o.EnqueueAsync(Dept, It.IsAny<string>(), It.IsAny<DomainEventEnvelope>(), It.IsAny<CancellationToken>()))
				.ReturnsAsync((int department, string producer, DomainEventEnvelope envelope, CancellationToken _) =>
				{
					_enqueued.Add((producer, envelope));
					return new DomainEventOutboxEntry { DomainEventOutboxId = _enqueued.Count, DepartmentId = department };
				});
		}

		/// <summary>ADP passes the text through unprotected (the department does not enforce protection).</summary>
		private void Adp<T>() where T : WorkforceRow
		{
			_write.Setup(w => w.PrepareRecordsEntityWriteAsync(It.IsAny<int>(), It.IsAny<T>(), It.IsAny<T>(), It.IsAny<string>(),
					It.IsAny<IReadOnlyDictionary<string, (Func<T, string> Get, Action<T, string> Set)>>(), It.IsAny<Action>(), It.IsAny<string>(), It.IsAny<string>(),
					It.IsAny<bool>(), It.IsAny<CancellationToken>()))
				.ReturnsAsync(ProtectedWriteResult.Allowed());
			_read.Setup(r => r.ResolveRecordsEntitiesForReadAsync(It.IsAny<int>(), It.IsAny<IReadOnlyList<(T Entity, string RowKey)>>(),
					It.IsAny<IReadOnlyDictionary<string, (Func<T, string> Get, Action<T, string> Set)>>(), It.IsAny<string>(), It.IsAny<string>(), It.IsAny<CancellationToken>()))
				.ReturnsAsync(new ProtectedReadResult());
		}

		private WorkforcePayService Service(Lazy<IApprovalGateService> approvalGate) => new WorkforcePayService(_rows, _workforcePro.Object, _flags.Object,
			_permissions.Object, _departments.Object, _groups.Object, _roles.Object, _profiles.Object, _staffing.Object, _compensation.Object, _uow.Object, _audit.Object,
			_events.Object, new Lazy<IProtectedReadService>(() => _read.Object), new Lazy<IProtectedWriteService>(() => _write.Object),
			new Lazy<ITimeOffService>(() => _timeOff.Object), new Lazy<IWorkforceService>(() => _workforce.Object),
			new Lazy<IBusinessOperationsAccessService>(() => _businessOps.Object), _profileRows.Object, _outbox.Object, _clock, approvalGate: approvalGate);

		private WorkforcePayService Service(IWorkforcePaySources sources = null) => new WorkforcePayService(_rows, _workforcePro.Object, _flags.Object, _permissions.Object, _departments.Object, _groups.Object,
			_roles.Object, _profiles.Object, _staffing.Object, _compensation.Object, _uow.Object, _audit.Object, _events.Object, new Lazy<IProtectedReadService>(() => _read.Object),
			new Lazy<IProtectedWriteService>(() => _write.Object), new Lazy<ITimeOffService>(() => _timeOff.Object), new Lazy<IWorkforceService>(() => _workforce.Object),
			new Lazy<IBusinessOperationsAccessService>(() => _businessOps.Object), _profileRows.Object, _outbox.Object, _clock, sources);

		// ---------------------------------------------------------------- fixtures

		private static WorkforcePayActor As(string user) => new WorkforcePayActor { DepartmentId = Dept, UserId = user };

		private T Add<T>(T row) where T : WorkforceRow
		{
			row.DepartmentId = Dept;
			if (row.CreatedOn == default) row.CreatedOn = _created = _created.AddSeconds(1);
			row.CreatedBy ??= Admin;
			_rows.All.Add(row);
			return row;
		}

		private void Seed(TimeClockModes mode = TimeClockModes.RosterOnly)
		{
			Add(new WorkforcePayCode
			{
				Id = Reg, Code = "REG", Name = "Regular", Category = (int)PayCodeCategories.Regular, Basis = (int)PayCodeBases.Hourly, Multiplier = 1m,
				CostingPayCode = (int)Resgrid.Model.Workforce.PayCodes.Regular, CountsAsHoursWorked = true, IsPaid = true, SortOrder = 1, Revision = 1
			});
			Add(new WorkforcePayCode
			{
				Id = Ot, Code = "OT", Name = "Overtime", Category = (int)PayCodeCategories.Overtime, Basis = (int)PayCodeBases.Hourly, Multiplier = 1.5m,
				CostingPayCode = (int)Resgrid.Model.Workforce.PayCodes.Overtime, CountsAsHoursWorked = true, IsPaid = true, SortOrder = 2, Revision = 1
			});
			Add(Calendar(Cal1, PayFrequencies.Weekly, true));
			Add(RuleSet("rs-1", Cal1, mode, true));
		}

		private static WorkforcePayCalendar Calendar(string id, PayFrequencies frequency, bool isDefault) => new WorkforcePayCalendar
		{
			Id = id, Name = id, Frequency = (int)frequency, AnchorDate = new DateTime(2026, 11, 2), IsDefault = isDefault, Revision = 1
		};

		private static WorkforcePayRuleSet RuleSet(string id, string calendarId, TimeClockModes mode, bool isDefault, DateTime? effectiveFrom = null) => new WorkforcePayRuleSet
		{
			Id = id, Name = id, Version = 1, EffectiveFrom = effectiveFrom ?? new DateTime(2026, 1, 1), PayCalendarId = calendarId, WorkPeriodDays = 7,
			TimeClockMode = (int)mode, IsDefault = isDefault, RulesJson = "[]", RegularPayCodeId = Reg, OvertimePayCodeId = Ot, Revision = 1
		};

		/// <summary>An 8-hour rostered slot from 08:00 (department time is UTC).</summary>
		private void Shift(string user, DateTime day, string tradedFrom = null, int? tradeId = null)
		{
			var start = day.Date.AddHours(8);
			var end = start.AddHours(8);
			_roster.Add(new OnShiftHoursEntry
			{
				UserId = user, Start = start, End = end, Hours = 8, TradedFromUserId = tradedFrom, ShiftSignupTradeId = tradeId,
				Staffing = new ShiftDayStaffing { ShiftId = 5, ShiftDayId = ++_shiftDayIds, Day = day.Date, Start = start, End = end }
			});
		}

		private void Punch(string user, DateTime at, TimePunchKinds kind) =>
			Add(new WorkforceTimePunch { Id = Guid.NewGuid().ToString("D"), UserId = user, Kind = (int)kind, PunchedOn = at });

		private static EmployeeCompensationProfile Profile(decimal rate, string currency = "USD", string userId = null, DateTime? from = null, DateTime? to = null) =>
			new EmployeeCompensationProfile
			{
				EmployeeCompensationProfileId = Guid.NewGuid().ToString("D"), DepartmentId = Dept,
				Scope = (int)(userId == null ? CompensationScopes.DepartmentDefault : CompensationScopes.Member), UserId = userId,
				EffectiveOn = from ?? new DateTime(2026, 1, 1), ExpiresOn = to, Currency = currency, PayBasis = (int)PayBases.Hourly, BaseAmountValue = rate, IsApproved = true
			};

		private static MemberCompensation Comp(EmployeeCompensationProfile profile) => new MemberCompensation
		{
			Profile = profile, Source = profile.UserId == null ? MemberCompensation.SourceDepartment : MemberCompensation.SourceMember
		};

		private static WorkforceWorkEntry Clone(WorkforceWorkEntry entry) => new WorkforceWorkEntry
		{
			DepartmentId = entry.DepartmentId, WorkforceWorkerId = entry.WorkforceWorkerId, WorkDate = entry.WorkDate, Hours = entry.Hours, HoursType = entry.HoursType,
			IsApproved = entry.IsApproved, ExternalSource = entry.ExternalSource, ExternalId = entry.ExternalId, TimecardLineId = entry.TimecardLineId,
			ShiftDayId = entry.ShiftDayId
		};

		private WorkforceTimecard CardOf(string user, string calendarId = Cal1) =>
			_rows.Of<WorkforceTimecard>().Single(c => c.UserId == user && c.PayCalendarId == calendarId);

		private List<WorkforceTimeEntry> EntriesOf(WorkforceTimecard card) => _rows.Of<WorkforceTimeEntry>().Where(e => e.TimecardId == card.Id).ToList();

		private static List<PayFinding> Findings(WorkforceTimecard card) => JsonConvert.DeserializeObject<List<PayFinding>>(card.FindingsJson ?? "[]");

		private static async Task<WorkforcePayException> Refused(Func<Task> call)
		{
			try { await call(); }
			catch (WorkforcePayException ex) { return ex; }
			throw new AssertionException("Expected the call to be refused with a WorkforcePayException.");
		}

		/// <summary>A leave payout as the accrual adjustment posts it: the bank debit and the card line that pays it ("payout:{debit}").</summary>
		private (WorkforceAccrualEntry Debit, WorkforceTimeEntry Line) Payout(WorkforceTimecard card)
		{
			var debit = Add(new WorkforceAccrualEntry
			{
				Id = "debit-1", UserId = Member, BankId = "bank-vac", Kind = (int)AccrualEntryKinds.Payout, Hours = -8m, EffectiveOn = Mon.AddDays(2),
				SourceKind = (int)AccrualSourceKinds.Manual
			});
			var line = Add(new WorkforceTimeEntry
			{
				Id = "payout-line", TimecardId = card.Id, UserId = Member, WorkDate = Mon.AddDays(2), Hours = 8m, PayCodeId = Reg, Source = (int)TimeEntrySources.Payout,
				SourceRef = "payout:debit-1", Content = JsonConvert.SerializeObject(new TimeEntryContent { Note = "Vacation cash-out", Amount = 100m }), Revision = 1
			});
			return (debit, line);
		}

		private async Task<WorkforceTimecard> MemberCardAsync(DateTime day)
		{
			Shift(Member, day);
			return (await Service().GetMyTimecardAsync(As(Member), day)).Timecard;
		}

		// ---------------------------------------------------------------- K4: amount-only adjustments

		private static PayEngineInput EngineInput(params PayEngineEntry[] entries) => new PayEngineInput
		{
			Period = new PayPeriod(Mon, Mon.AddDays(6)), WorkPeriodAnchor = Mon, WorkPeriodDays = 7, RuleSetVersion = 1, Rules = new List<PayRuleDefinition>(),
			RegularPayCodeId = "REG", OvertimePayCodeId = "OT",
			PayCodes = new Dictionary<string, PayEngineCode>(StringComparer.OrdinalIgnoreCase)
			{
				["REG"] = new PayEngineCode { Id = "REG", Category = PayCodeCategories.Regular },
				["OT"] = new PayEngineCode { Id = "OT", Category = PayCodeCategories.Overtime, Multiplier = 1.5m }
			},
			Entries = entries.ToList()
		};

		[Test]
		public void K4_Engine_KeepsAZeroHourAmountOnlyEntry_AsACodedLineToPrice()
		{
			var tuesday = Mon.AddDays(1);
			var result = TimecardPayEngine.Calculate(EngineInput(
				new PayEngineEntry { Id = "roster", WorkDate = tuesday, Start = tuesday.AddHours(8), End = tuesday.AddHours(16), Hours = 8m, Source = TimeEntrySources.Roster },
				new PayEngineEntry { Id = "allowance", WorkDate = Mon.AddDays(2), Hours = 0m, PayCodeId = "REG", Source = TimeEntrySources.Adjustment, AmountOnly = true },
				new PayEngineEntry { Id = "nocode", WorkDate = Mon.AddDays(3), Hours = 0m, Source = TimeEntrySources.Adjustment, AmountOnly = true },
				new PayEngineEntry { Id = "nothing", WorkDate = Mon.AddDays(3), Hours = 0m, Source = TimeEntrySources.Adjustment }));

			var allowance = result.Lines.Single(l => l.EntryId == "allowance");
			allowance.Hours.Should().Be(0m);
			allowance.Kind.Should().Be((int)PayLineKinds.Coded);
			allowance.PayCodeId.Should().Be("REG");
			result.Lines.Single(l => l.EntryId == "nocode").PayCodeId.Should().Be("REG", "an amount-only line without a code is priced under the rule set's regular code");
			result.Lines.Should().NotContain(l => l.EntryId == "nothing", "a line with neither hours nor an amount still pays nothing");
			result.TotalHours.Should().Be(8m, "an amount adds no hours");
		}

		[Test]
		public void K4_Engine_LeavesOutAnExcludedOrEarlierAmountOnlyEntry()
		{
			var result = TimecardPayEngine.Calculate(EngineInput(
				new PayEngineEntry { Id = "excluded", WorkDate = Mon.AddDays(2), Hours = 0m, PayCodeId = "REG", Source = TimeEntrySources.Adjustment, AmountOnly = true, Excluded = true },
				new PayEngineEntry { Id = "earlier", WorkDate = Mon.AddDays(-2), Hours = 0m, PayCodeId = "REG", Source = TimeEntrySources.Adjustment, AmountOnly = true }));

			result.Lines.Should().BeEmpty();
		}

		[Test]
		public async Task K4_AnAmountOnlyAdjustment_IsPricedAtItsAmount()
		{
			Seed();
			var card = await MemberCardAsync(Mon.AddDays(1));

			var view = await Service().SaveEntryAsync(As(Admin), card.Id, new WorkforceTimeEntryInput
			{
				WorkDate = Mon.AddDays(2), Hours = 0m, Source = (int)TimeEntrySources.Adjustment, PayCodeId = Reg, Amount = 50m, Note = "Uniform allowance"
			});

			var adjustment = _rows.Of<WorkforceTimeEntry>().Single(e => e.Source == (int)TimeEntrySources.Adjustment);
			var line = view.Lines.Single(l => l.EntryId == adjustment.Id);
			line.Hours.Should().Be(0m);
			line.EstimatedCost.Should().Be(50m);
			view.Money.EstimatedLaborCost.Should().Be(210m, "8 rostered hours at 20.00 plus the 50.00 allowance");
			view.Timecard.TotalHours.Should().Be(8m);
		}

		[Test]
		public async Task K4_ThePayrollFile_LeavesOutAnAmountOnlyLine_AndWarns_EvenWithRates()
		{
			// Owner rule 2026-12-08: a payroll file carries hours, units and rates, never an amount, so an amount-only line has nothing the
			// file can say; the preview warns so the amount is entered in the payroll system.
			Seed();
			var card = await MemberCardAsync(Mon.AddDays(1));
			await Service().SaveEntryAsync(As(Admin), card.Id, new WorkforceTimeEntryInput
			{
				WorkDate = Mon.AddDays(2), Source = (int)TimeEntrySources.Adjustment, PayCodeId = Reg, Amount = 50m
			});
			await Service().ApproveTimecardAsync(As(Admin), card.Id, 0);
			(await Service().LockPeriodAsync(As(Admin), Cal1, Mon)).Should().Be(1);
			Add(new WorkforcePayrollExportProfile { Id = "with-rates", Name = "With rates", IncludeAmounts = true });
			Add(new WorkforcePayrollExportProfile { Id = "hours-only", Name = "Hours only", IncludeAmounts = false });

			var withRates = await Service().PreviewExportAsync(As(Admin), "with-rates", Cal1, Mon);
			withRates.LineCount.Should().Be(1, "the file has no amount column for the allowance");
			withRates.Warnings.Should().Contain(WorkforcePayService.AmountOnlyLinesWarning);
			var hoursOnly = await Service().PreviewExportAsync(As(Admin), "hours-only", Cal1, Mon);
			hoursOnly.LineCount.Should().Be(1, "a file of hours has nothing to say about a line with no hours");
			hoursOnly.Warnings.Should().Contain(WorkforcePayService.AmountOnlyLinesWarning);
		}

		// ---------------------------------------------------------------- e-Sign S4: the payroll run approval gates the download

		private async Task<WorkforcePayrollExportBatch> ExportedBatchAsync()
		{
			Seed();
			var card = await MemberCardAsync(Mon.AddDays(1));
			await Service().ApproveTimecardAsync(As(Admin), card.Id, 0);
			(await Service().LockPeriodAsync(As(Admin), Cal1, Mon)).Should().Be(1);
			Add(new WorkforcePayrollExportProfile { Id = "hours-only", Name = "Hours only", IncludeAmounts = false });
			Adp<WorkforcePayrollExportBatch>();
			return await Service().CreateExportBatchAsync(As(Admin), "hours-only", Cal1, Mon);
		}

		private static Lazy<IApprovalGateService> Gate(Resgrid.Model.Approvals.ApprovalGateResult result, string batchId)
		{
			var gate = new Mock<IApprovalGateService>();
			gate.Setup(g => g.CheckAsync(Dept, SignatureSubjectKinds.PayrollRunApproval, batchId)).ReturnsAsync(result);
			return new Lazy<IApprovalGateService>(() => gate.Object);
		}

		[Test]
		public async Task S4_ABatchWithoutAnApprovalChain_Downloads()
		{
			var batch = await ExportedBatchAsync();

			var file = await Service(Gate(new Resgrid.Model.Approvals.ApprovalGateResult { Required = false }, batch.Id)).DownloadExportBatchAsync(As(Admin), batch.Id);

			file.Checksum.Should().Be(batch.Checksum);
		}

		[Test]
		public async Task S4_ABatchAwaitingItsApproval_IsNotHandedToPayroll()
		{
			var batch = await ExportedBatchAsync();

			var refused = await Refused(() => Service(Gate(new Resgrid.Model.Approvals.ApprovalGateResult { Required = true }, batch.Id))
				.DownloadExportBatchAsync(As(Admin), batch.Id));

			refused.StatusCode.Should().Be(409);
			refused.Code.Should().Be("PayrollApprovalRequired");
		}

		[Test]
		public async Task S4_ABatchChangedSinceItsApproval_IsRefusedAsChanged()
		{
			var batch = await ExportedBatchAsync();

			var refused = await Refused(() => Service(Gate(new Resgrid.Model.Approvals.ApprovalGateResult { Required = true, ChangedSinceApproval = true }, batch.Id))
				.DownloadExportBatchAsync(As(Admin), batch.Id));

			refused.Code.Should().Be("PayrollApprovalChanged");
		}

		[Test]
		public async Task S4_AnApprovedBatch_Downloads()
		{
			var batch = await ExportedBatchAsync();

			var file = await Service(Gate(new Resgrid.Model.Approvals.ApprovalGateResult { Required = true, Approved = true }, batch.Id))
				.DownloadExportBatchAsync(As(Admin), batch.Id);

			file.BatchId.Should().Be(batch.Id);
		}

		// ---------------------------------------------------------------- O19: every punch is read

		[Test]
		public async Task A_failed_clock_policy_read_refuses_the_punch()
		{
			Seed(TimeClockModes.PunchesOnly);
			_rows.Of<WorkforcePayRuleSet>().Single().GeofenceMode = (int)TimeClockGeofenceModes.Require;
			_roles.SetupSequence(x => x.GetRolesForUserAsync(Member, Dept)).ReturnsAsync(new List<PersonnelRole>()).ThrowsAsync(new InvalidOperationException("roles unavailable"));

			var error = await Refused(() => Service().PunchAsync(As(Member), new WorkforcePunchInput { Kind = (int)TimePunchKinds.In }));

			error.StatusCode.Should().Be(503);
			error.Code.Should().Be("TimeClockUnavailable");
			_rows.Of<WorkforceTimePunch>().Should().BeEmpty();
		}

		[TestCase(TimeClockModes.PunchesOnly)]
		[TestCase(TimeClockModes.RosterWithPunchExtensions)]
		public async Task Repeated_hour_pays_elapsed_time_and_preserves_both_instants(TimeClockModes mode)
		{
			Seed(mode);
			_departments.Setup(d => d.GetDepartmentByIdAsync(Dept, It.IsAny<bool>()))
				.ReturnsAsync(new Department { DepartmentId = Dept, ManagingUserId = Admin, TimeZone = "Pacific Standard Time" });
			var start = new DateTime(2026, 11, 1, 8, 45, 0, DateTimeKind.Utc);
			Punch(Member, start, TimePunchKinds.In);
			Punch(Member, start.AddMinutes(30), TimePunchKinds.Out);

			await Service().GetMyTimecardAsync(As(Member), start.Date);

			var line = EntriesOf(CardOf(Member)).Single(e => e.Source == (int)TimeEntrySources.TimeClock);
			line.Hours.Should().Be(0.5m);
			line.StartsOnUtc.Should().Be(start);
			line.EndsOnUtc.Should().Be(start.AddMinutes(30));
		}

		[Test]
		public async Task A_rostered_vacancy_through_the_repeated_hour_is_paid_as_one_callback()
		{
			Seed(TimeClockModes.RosterOnly);
			_departments.Setup(d => d.GetDepartmentByIdAsync(Dept, It.IsAny<bool>()))
				.ReturnsAsync(new Department { DepartmentId = Dept, ManagingUserId = Admin, TimeZone = "Pacific Standard Time" });
			var local = new DateTime(2026, 11, 1, 1, 15, 0);
			var starts = new DateTime(2026, 11, 1, 8, 15, 0, DateTimeKind.Utc);
			var ends = starts.AddHours(1);
			_roster.Add(new OnShiftHoursEntry
			{
				UserId = Member, Staffing = new ShiftDayStaffing { ShiftId = 1, ShiftDayId = 15, Start = local.Date },
				Start = local, End = local, StartUtc = starts, EndUtc = ends, Hours = 1,
				RosterSource = ShiftRosterSources.SupervisorAssigned
			});
			var sources = new Mock<IWorkforcePaySources>();
			sources.Setup(x => x.GetFilledVacanciesAsync(Dept, It.IsAny<DateTime>(), It.IsAny<DateTime>()))
				.ReturnsAsync(new List<StaffingVacancy>
				{
					new() { StaffingVacancyId = 21, ShiftDayId = 15, FilledByUserId = Member, StartsOnUtc = starts, EndsOnUtc = ends }
				});

			await Service(sources.Object).GetMyTimecardAsync(As(Member), local.Date);

			var line = EntriesOf(CardOf(Member)).Should().ContainSingle(e => e.Source == (int)TimeEntrySources.Callback).Subject;
			line.Hours.Should().Be(1m);
			line.StartsOnUtc.Should().Be(starts);
			line.EndsOnUtc.Should().Be(ends);
		}

		[Test]
		public async Task A_legacy_roster_reference_and_its_leave_line_keep_their_ids_when_the_keys_gain_a_utc_suffix()
		{
			Seed(TimeClockModes.RosterOnly);
			var local = Mon.AddDays(1).AddHours(8).AddSeconds(30);
			var starts = DateTime.SpecifyKind(local, DateTimeKind.Utc);
			var ends = starts.AddHours(2);
			_roster.Add(new OnShiftHoursEntry
			{
				UserId = Member, Staffing = new ShiftDayStaffing { ShiftId = 1, ShiftDayId = 15, Start = local },
				Start = local, End = local.AddHours(2), StartUtc = starts, EndUtc = ends, Hours = 2,
				RosterSource = ShiftRosterSources.SupervisorAssigned
			});
			var sources = new Mock<IWorkforcePaySources>();
			sources.Setup(x => x.GetFilledVacanciesAsync(Dept, It.IsAny<DateTime>(), It.IsAny<DateTime>()))
				.ReturnsAsync(new List<StaffingVacancy>
				{
					new() { StaffingVacancyId = 21, ShiftDayId = 15, FilledByUserId = Member, StartsOnUtc = starts, EndsOnUtc = ends }
				});
			_timeOff.Setup(x => x.GetTypesAsync(Dept, It.IsAny<bool>()))
				.ReturnsAsync(new List<TimeOffType> { new() { TimeOffTypeId = 4, PayCodeId = Reg } });
			_timeOff.Setup(x => x.GetApprovedInRangeAsync(Dept, It.IsAny<DateTime>(), It.IsAny<DateTime>(), It.IsAny<string>()))
				.ReturnsAsync(new List<TimeOffRequest>
				{
					new() { TimeOffRequestId = 9, UserId = Member, TimeOffTypeId = 4, StartsOnUtc = starts, EndsOnUtc = starts.AddMinutes(30) }
				});
			var service = Service(sources.Object);
			await service.GetMyTimecardAsync(As(Member), local.Date);

			var card = CardOf(Member);
			var entries = EntriesOf(card).ToList();
			entries.Select(e => e.Source).Should().BeEquivalentTo(new[] { (int)TimeEntrySources.Callback, (int)TimeEntrySources.TimeOff });
			var originalKeys = new Dictionary<string, string>();
			const string content = """{"Note":"Reviewed adjustment"}""";
			foreach (var entry in entries)
			{
				originalKeys.Add(entry.Id, entry.SourceRef);
				entry.SourceRef.Should().Contain(":utc");
				entry.SourceRef = entry.SourceRef[..entry.SourceRef.LastIndexOf(":utc", StringComparison.Ordinal)];
				entry.IsExcluded = true;
				entry.SleepInterrupted = true;
				entry.Content = content;
				Add(new Resgrid.Model.LaborAnalytics.WorkforceFundingTag { Id = "tag-" + entry.Id, TimecardId = card.Id, TimeEntryId = entry.Id });
			}

			_clock.Now = _clock.Now.AddMinutes(10);
			await service.GetMyTimecardAsync(As(Member), local.Date);

			var refreshed = EntriesOf(card).ToList();
			refreshed.ToDictionary(e => e.Id, e => e.SourceRef).Should().BeEquivalentTo(originalKeys);
			refreshed.Should().OnlyContain(e => e.IsExcluded && e.SleepInterrupted && e.Content == content);
			_rows.Of<Resgrid.Model.LaborAnalytics.WorkforceFundingTag>().Select(t => t.TimeEntryId).Should().BeEquivalentTo(originalKeys.Keys);
		}

		[Test]
		public async Task Repeated_hour_gaps_keep_distinct_entries_and_preserve_the_legacy_row_flags()
		{
			Seed(TimeClockModes.RosterWithPunchExtensions);
			_departments.Setup(d => d.GetDepartmentByIdAsync(Dept, It.IsAny<bool>()))
				.ReturnsAsync(new Department { DepartmentId = Dept, ManagingUserId = Admin, TimeZone = "Pacific Standard Time" });
			var start = new DateTime(2026, 11, 1, 7, 0, 0, DateTimeKind.Utc);
			Punch(Member, start, TimePunchKinds.In);
			Punch(Member, start.AddHours(4), TimePunchKinds.Out);
			StaffingVacancy Fill(int id, int from, int to) => new StaffingVacancy
			{
				StaffingVacancyId = id, FilledByUserId = Member, StartsOnUtc = start.AddMinutes(from), EndsOnUtc = start.AddMinutes(to)
			};
			var sources = new Mock<IWorkforcePaySources>();
			sources.Setup(x => x.GetFilledVacanciesAsync(Dept, It.IsAny<DateTime>(), It.IsAny<DateTime>()))
				.ReturnsAsync(new List<StaffingVacancy> { Fill(1, 0, 75), Fill(2, 90, 135), Fill(3, 150, 240) });
			var service = Service(sources.Object);
			await service.GetMyTimecardAsync(As(Member), start.Date);

			var card = CardOf(Member);
			List<WorkforceTimeEntry> Gaps() => EntriesOf(card).Where(e => e.Source == (int)TimeEntrySources.Holdover)
				.OrderBy(e => e.StartsOnUtc).ToList();
			var gaps = Gaps();
			gaps.Select(e => e.StartsOnUtc).Should().Equal(start.AddMinutes(75), start.AddMinutes(135));
			gaps.Select(e => e.SourceRef).Should().OnlyHaveUniqueItems();
			gaps.Sum(e => e.Hours).Should().Be(0.5m);

			// Recreate the prior persisted state: the two wall-clock references collided and only the first row was kept.
			var legacy = gaps[0];
			var legacyId = legacy.Id;
			legacy.SourceRef = legacy.SourceRef[..(legacy.SourceRef.LastIndexOf(':') + 1)] + "gap202611010115";
			legacy.IsExcluded = true;
			legacy.SleepInterrupted = true;
			_rows.All.Remove(gaps[1]);

			_clock.Now = _clock.Now.AddMinutes(10);
			await service.GetMyTimecardAsync(As(Member), start.Date);

			gaps = Gaps();
			gaps.Should().HaveCount(2);
			gaps[0].Id.Should().Be(legacyId);
			gaps[0].IsExcluded.Should().BeTrue();
			gaps[0].SleepInterrupted.Should().BeTrue();
			gaps[1].IsExcluded.Should().BeFalse();
			gaps.Select(e => e.SourceRef).Should().OnlyHaveUniqueItems();
		}

		[Test]
		public async Task Historical_search_pages_the_requested_dates_and_an_old_punch_can_be_corrected_only_once()
		{
			Seed(TimeClockModes.PunchesOnly);
			Adp<WorkforceTimePunch>();
			for (var minute = 0; minute <= 1000; minute++) Punch(Member, Mon.AddMinutes(minute), TimePunchKinds.In);
			var original = _rows.Of<WorkforceTimePunch>().First();
			for (var i = 0; i < 2001; i++) Punch(Member, Mon.AddDays(2), TimePunchKinds.Out);

			var history = await Service().GetPunchesAsync(As(Admin), Member, Mon, Mon.AddMinutes(1000));
			history.Should().HaveCount(1001);
			history.First().Id.Should().Be(original.Id);
			var input = new WorkforcePunchInput { UserId = Member, Kind = original.Kind, ReplacesPunchId = original.Id, Void = true, Reason = "Duplicate" };
			await Service().PunchAsync(As(Admin), input);
			(await Refused(() => Service().PunchAsync(As(Admin), input))).Code.Should().Be("PunchAlreadyCorrected");
		}

		[Test]
		public async Task Correction_outside_the_pay_window_supersedes_the_original_and_a_long_shift_keeps_its_clock_out()
		{
			Seed(TimeClockModes.PunchesOnly);
			Punch(Member, Mon.AddHours(8), TimePunchKinds.In);
			Punch(Member, Mon.AddHours(16), TimePunchKinds.Out);
			var original = _rows.Of<WorkforceTimePunch>().Last();
			Add(new WorkforceTimePunch { Id = "later", UserId = Member, Kind = original.Kind, PunchedOn = Mon.AddDays(16), ReplacesPunchId = original.Id });

			await Service().GetMyTimecardAsync(As(Member), Mon);
			var entry = EntriesOf(CardOf(Member)).Single(e => e.Source == (int)TimeEntrySources.TimeClock);
			entry.EndsOnUtc.Should().Be(Mon.AddDays(16));
		}

		[Test]
		public async Task O19_APunchOlderThanTheNewestPage_StillBuildsTheCard()
		{
			Seed(TimeClockModes.PunchesOnly);
			Punch(Member, Mon.AddDays(1).AddHours(8), TimePunchKinds.In);
			Punch(Member, Mon.AddDays(1).AddHours(16), TimePunchKinds.Out);
			// 2,100 punches recorded after them (more than the 2,000-row page the build used to read, newest first), all outside the period.
			for (var i = 0; i < 1050; i++)
			{
				var at = new DateTime(2026, 6, 1, 0, 0, 0, DateTimeKind.Utc).AddHours(i * 3);
				Punch(Member, at, TimePunchKinds.In);
				Punch(Member, at.AddHours(1), TimePunchKinds.Out);
			}

			var view = await Service().GetMyTimecardAsync(As(Member), Mon.AddDays(1));

			view.Timecard.TotalHours.Should().Be(8m);
			EntriesOf(CardOf(Member)).Should().ContainSingle(e => e.Source == (int)TimeEntrySources.TimeClock).Which.Hours.Should().Be(8m);
		}

		// ---------------------------------------------------------------- M2: the period is checked under the lock

		[Test]
		public async Task M2_ACardIsNotCutToAPeriodItsCalendarNoLongerHas()
		{
			Seed();
			Shift(Member, Mon.AddDays(1));
			var edited = false;
			_rows.OnLock = () =>
			{
				if (!edited)
				{
					// A calendar edit commits between this request's period read and its lock (no card existed yet, so the edit was allowed).
					_rows.All.OfType<WorkforcePayCalendar>().Single(c => c.Id == Cal1).AnchorDate = new DateTime(2026, 11, 3);
					edited = true;
				}
				return Task.CompletedTask;
			};

			var refusal = await Refused(() => Service().GetMyTimecardAsync(As(Member), Mon.AddDays(1)));

			refusal.StatusCode.Should().Be(409);
			refusal.Code.Should().Be("Conflict");
			_rows.Of<WorkforceTimecard>().Should().BeEmpty("no card is cut to the old boundaries");

			var view = await Service().GetMyTimecardAsync(As(Member), Mon.AddDays(1));
			view.Timecard.PeriodStart.Should().Be(new DateTime(2026, 11, 17), "the retry reads the calendar as it now is (weeks from Tuesday)");
			view.Timecard.PeriodEnd.Should().Be(new DateTime(2026, 11, 23));
		}

		// ---------------------------------------------------------------- O14 / O15: rates inside the period

		[Test]
		public async Task O14_ARateInForceOnlyInsideThePeriod_PricesItsOwnDays()
		{
			Seed();
			foreach (var day in new[] { 0, 2, 3, 4 }) Shift(Member, Mon.AddDays(day));
			var twoDays = Profile(30m, userId: Member, from: Mon.AddDays(2), to: Mon.AddDays(3));
			_memberProfiles.Add(twoDays);
			_rate = (user, asOf) => Comp(twoDays.Covers(asOf) ? twoDays : Profile(20m));

			var view = await Service().GetMyTimecardAsync(As(Member), Mon);

			view.Lines.Single(l => l.Date == Mon).EstimatedCost.Should().Be(160m);
			view.Lines.Single(l => l.Date == Mon.AddDays(2)).EstimatedCost.Should().Be(240m, "the member's rate covers neither end of the period, but it is in force on this day");
			view.Lines.Single(l => l.Date == Mon.AddDays(3)).EstimatedCost.Should().Be(240m);
			view.Lines.Single(l => l.Date == Mon.AddDays(4)).EstimatedCost.Should().Be(160m, "the department rate is back the day after the member's ends");
			view.Money.EstimatedLaborCost.Should().Be(800m);
			_resolvedAsOf.Should().BeEquivalentTo(new[] { Mon.AddDays(6), Mon, Mon.AddDays(2), Mon.AddDays(4) }, "one resolution per rate change, not one per work date");
		}

		[Test]
		public async Task O14_WithoutTheChangeDates_EveryWorkDateIsResolvedOnItsOwn()
		{
			Seed();
			foreach (var day in new[] { 0, 2, 3, 4 }) Shift(Member, Mon.AddDays(day));
			var twoDays = Profile(30m, userId: Member, from: Mon.AddDays(2), to: Mon.AddDays(3));
			_rate = (user, asOf) => Comp(twoDays.Covers(asOf) ? twoDays : Profile(20m));
			_profileRows.Setup(p => p.GetMemberProfilesAsync(Dept, It.IsAny<string>())).ThrowsAsync(new TimeoutException("profiles busy"));

			var view = await Service().GetMyTimecardAsync(As(Member), Mon);

			view.Lines.Where(l => l.Hours > 0).Select(l => l.EstimatedCost).Should().Equal(160m, 240m, 240m, 160m);
			view.Money.EstimatedLaborCost.Should().Be(800m);
			_resolvedAsOf.Should().BeEquivalentTo(new[] { Mon.AddDays(6), Mon, Mon.AddDays(2), Mon.AddDays(3), Mon.AddDays(4) });
		}

		[Test]
		public async Task O15_ARateInAnotherCurrency_IsNotAddedIntoTheCardsTotals()
		{
			Seed();
			foreach (var day in new[] { 0, 2, 3, 4 }) Shift(Member, Mon.AddDays(day));
			var euro = Profile(30m, "EUR", Member, Mon.AddDays(2), Mon.AddDays(3));
			_memberProfiles.Add(euro);
			_rate = (user, asOf) => Comp(euro.Covers(asOf) ? euro : Profile(20m));

			var view = await Service().GetMyTimecardAsync(As(Member), Mon);

			view.Money.Currency.Should().Be("USD");
			view.Money.EstimatedLaborCost.Should().Be(320m, "the two euro days are not summed into a dollar total");
			view.Money.NeedsReview.Should().BeTrue();
			view.Lines.Where(l => l.Date == Mon.AddDays(2) || l.Date == Mon.AddDays(3)).Should().HaveCount(2).And.OnlyContain(l => l.EstimatedCost == 0m && l.Rate == null);
			var mismatches = view.Findings.Where(f => f.Code == "currency_mismatch").ToList();
			mismatches.Select(f => f.Key).Should().BeEquivalentTo("currency_mismatch:20261118", "currency_mismatch:20261119");
			mismatches.Should().OnlyContain(f => f.Blocks, "approval waits until the rates agree");
			view.Timecard.BlockingCount.Should().Be(2);
		}

		[Test]
		public async Task O15_ACurrencyMismatch_IsCorrected_NotOverridden()
		{
			Seed();
			foreach (var day in new[] { 0, 2, 3, 4 }) Shift(Member, Mon.AddDays(day));
			var euro = Profile(30m, "EUR", Member, Mon.AddDays(2), Mon.AddDays(3));
			_memberProfiles.Add(euro);
			_rate = (user, asOf) => Comp(euro.Covers(asOf) ? euro : Profile(20m));
			var view = await Service().GetMyTimecardAsync(As(Member), Mon);

			var refusal = await Refused(() => Service().OverrideFindingAsync(As(Admin), view.Timecard.Id, "currency_mismatch:20261118", "approve anyway"));

			refusal.StatusCode.Should().Be(409);
			refusal.Code.Should().Be("FindingNeedsCorrection");
			CardOf(Member).BlockingCount.Should().Be(2, "an unpriced line would be approved and exported at zero");
			// An override carried into a rebuild (recorded before this rule) does not clear it either; other blocking findings still can be overridden.
			new PayFinding { Code = "currency_mismatch", Severity = (int)PayRuleSeverities.Block, Overridden = true }.Blocks.Should().BeTrue();
			new PayFinding { Code = "amount_unreadable", Severity = (int)PayRuleSeverities.Block, Overridden = true }.Blocks.Should().BeFalse();
			new PayFinding { RuleKind = 1, Severity = (int)PayRuleSeverities.RequireReason, Overridden = true }.Blocks.Should().BeFalse();
		}

		// ---------------------------------------------------------------- O16: traded time in punch-only mode

		[Test]
		public async Task O16_PunchOnlyMode_PaysTradedTimeAsTheRosterModesDo()
		{
			Seed(TimeClockModes.PunchesOnly);
			Shift(Member, Mon.AddDays(1), tradedFrom: Admin, tradeId: 77);   // the member works the admin's slot, 08:00 to 16:00
			Punch(Member, Mon.AddDays(1).AddHours(8), TimePunchKinds.In);
			Punch(Member, Mon.AddDays(1).AddHours(18), TimePunchKinds.Out);  // two hours past the traded slot

			await Service().GetMyTimecardAsync(As(Member), Mon.AddDays(1));
			await Service().GetMyTimecardAsync(As(Admin), Mon.AddDays(1));

			var worked = EntriesOf(CardOf(Member));
			worked.Should().ContainSingle(e => e.Source == (int)TimeEntrySources.TradeWorked).Which.Hours.Should().Be(8m);
			worked.Should().ContainSingle(e => e.Source == (int)TimeEntrySources.TimeClock).Which.Hours.Should().Be(2m);
			CardOf(Member).TotalHours.Should().Be(2m, "under the scheduled treatment the substitute's traded hours are not their hours worked");
			var credited = EntriesOf(CardOf(Admin));
			credited.Should().ContainSingle(e => e.Source == (int)TimeEntrySources.TradeCredit).Which.Hours.Should().Be(8m);
			CardOf(Admin).TotalHours.Should().Be(8m, "the scheduled member is paid the slot in every time clock mode");
		}

		[Test]
		public async Task O16_AnExcludedPunch_StaysExcluded_WhenATradeLaterSplitsIt()
		{
			Seed(TimeClockModes.PunchesOnly);
			Punch(Member, Mon.AddDays(1).AddHours(8), TimePunchKinds.In);
			Punch(Member, Mon.AddDays(1).AddHours(18), TimePunchKinds.Out);
			var view = await Service().GetMyTimecardAsync(As(Member), Mon.AddDays(1));
			var punched = EntriesOf(CardOf(Member)).Single(e => e.Source == (int)TimeEntrySources.TimeClock);
			await Service().ExcludeEntryAsync(As(Member), view.Timecard.Id, punched.Id, true, "Duplicate of another punch");

			// A trade recorded afterwards splits the punch into a traded piece and the member's own piece, under new references.
			Shift(Member, Mon.AddDays(1), tradedFrom: Admin, tradeId: 77);
			_clock.Now = _clock.Now.AddMinutes(10);
			await Service().GetMyTimecardAsync(As(Member), Mon.AddDays(1));

			var pieces = EntriesOf(CardOf(Member)).Where(e => e.SourceRef != null && e.SourceRef.StartsWith("punch:", StringComparison.Ordinal)).ToList();
			pieces.Select(e => e.Source).Should().BeEquivalentTo(new[] { (int)TimeEntrySources.TradeWorked, (int)TimeEntrySources.TimeClock });
			pieces.Should().OnlyContain(e => e.IsExcluded, "a rebuild does not put back hours someone took off the card");
			CardOf(Member).TotalHours.Should().Be(0m);
		}

		[Test]
		public async Task O16_AShortPieceOfASplitPunch_IsKept()
		{
			Seed(TimeClockModes.PunchesOnly);
			Shift(Member, Mon.AddDays(1), tradedFrom: Admin, tradeId: 77);   // 08:00 to 16:00
			Punch(Member, Mon.AddDays(1).AddHours(8).AddSeconds(-30), TimePunchKinds.In);   // 30 seconds before the traded slot
			Punch(Member, Mon.AddDays(1).AddHours(16), TimePunchKinds.Out);

			await Service().GetMyTimecardAsync(As(Member), Mon.AddDays(1));

			var own = EntriesOf(CardOf(Member)).Where(e => e.Source == (int)TimeEntrySources.TimeClock).ToList();
			own.Should().ContainSingle("a piece under a minute is still time the member punched").Which.Hours.Should().BeGreaterThan(0m);
		}

		// ---------------------------------------------------------------- O17: the money reviewed is compared before a freeze

		[Test]
		public async Task O17_ARateChangeAfterReview_SendsTheCardBackForReview()
		{
			Seed();
			var card = await MemberCardAsync(Mon.AddDays(1));
			_rate = (user, asOf) => Comp(Profile(25m));   // no line, finding or hour moves; only the money does

			var refusal = await Refused(() => Service().SubmitTimecardAsync(As(Member), card.Id, card.Revision));

			refusal.StatusCode.Should().Be(409);
			refusal.Code.Should().Be("TimecardChanged");
			CardOf(Member).State.Should().Be((int)TimecardStates.Open);
			CardOf(Member).Revision.Should().BeGreaterThan(card.Revision, "the repriced card commits, so the member sees what they would sign");
			var reviewed = await Service().GetTimecardAsync(As(Member), card.Id);
			reviewed.Money.EstimatedLaborCost.Should().Be(200m);

			var submitted = await Service().SubmitTimecardAsync(As(Member), card.Id, reviewed.Timecard.Revision);

			submitted.Timecard.State.Should().Be((int)TimecardStates.Submitted);
		}

		[Test]
		public async Task O17_ReviewedPayThatCannotBeRead_KeepsTheCardOpen_AndTheFreezeIsRetryable()
		{
			Seed();
			var card = await MemberCardAsync(Mon.AddDays(1));
			var stored = CardOf(Member);
			stored.Content = ProtectedDataEnvelope.Prefix + "sealed";   // the workload lane cannot open it: the reviewed money is unknown
			var revision = stored.Revision;

			var refusal = await Refused(() => Service().SubmitTimecardAsync(As(Member), card.Id, card.Revision));

			refusal.StatusCode.Should().Be(503);
			refusal.Code.Should().Be("ReviewedPayUnreadable");
			CardOf(Member).State.Should().Be((int)TimecardStates.Open, "the fingerprint alone does not freeze a card whose reviewed money could not be compared");
			CardOf(Member).Revision.Should().Be(revision, "nothing commits");
		}

		[Test]
		public async Task O11_ACardPricedBeforeTheCopyFactsWereKept_DoesNotReadAsChanged()
		{
			Seed();
			var card = await MemberCardAsync(Mon.AddDays(1));
			var stored = _rows.All.OfType<WorkforceTimecard>().Single();
			var lines = JsonConvert.DeserializeObject<List<PayLine>>(stored.PayLinesJson);
			lines.Should().OnlyContain(l => l.Paid == true && l.HoursType == (int)Resgrid.Model.Workforce.PayCodes.Regular, "a card priced now keeps the copy facts on its lines");
			foreach (var line in lines) { line.Paid = null; line.HoursType = null; }
			stored.PayLinesJson = JsonConvert.SerializeObject(lines);

			var submitted = await Service().SubmitTimecardAsync(As(Member), card.Id, card.Revision);

			submitted.Timecard.State.Should().Be((int)TimecardStates.Submitted);
		}

		// ---------------------------------------------------------------- O18: one card per work date

		[Test]
		public async Task O18_ACalendarChangeInsideAPeriod_PaysEachDateOnOneCard()
		{
			Seed();
			Add(Calendar(Cal2, PayFrequencies.Biweekly, false));
			Add(RuleSet("rs-2", Cal2, TimeClockModes.RosterOnly, false, Mon.AddDays(3)));   // the member's own set from Thursday 11-19
			Add(new WorkforcePayMember { Id = "pay-member", UserId = Member, RuleSetId = "rs-2", Revision = 1 });
			Shift(Member, Mon.AddDays(1));
			Shift(Member, Mon.AddDays(4));

			await Service().GetMyTimecardAsync(As(Member), Mon.AddDays(1));
			await Service().GetMyTimecardAsync(As(Member), Mon.AddDays(4));

			var weekly = CardOf(Member, Cal1);
			var biweekly = CardOf(Member, Cal2);
			biweekly.PeriodStart.Should().Be(Mon);
			biweekly.PeriodEnd.Should().Be(Mon.AddDays(13));
			EntriesOf(weekly).Select(e => e.WorkDate).Should().Equal(Mon.AddDays(1));
			EntriesOf(biweekly).Select(e => e.WorkDate).Should().Equal(Mon.AddDays(4));
			weekly.TotalHours.Should().Be(8m);
			biweekly.TotalHours.Should().Be(8m);
			Findings(weekly).Should().ContainSingle(f => f.Code == "other_card").Which.Key.Should().Be("other_card:20261120");
			Findings(weekly).Single(f => f.Code == "other_card").Blocks.Should().BeFalse();
			Findings(biweekly).Should().ContainSingle(f => f.Code == "other_card").Which.Key.Should().Be("other_card:20261117");
		}

		[Test]
		public async Task O18_ADateFrozenOnAnotherCalendarsCard_IsNotPaidAgain()
		{
			Seed();
			var weekly = await MemberCardAsync(Mon.AddDays(4));
			await Service().ApproveTimecardAsync(As(Admin), weekly.Id, 0);
			// The member is then moved to a biweekly calendar from the start of the year: by rule set, every date of the period is now theirs.
			Add(Calendar(Cal2, PayFrequencies.Biweekly, false));
			Add(RuleSet("rs-2", Cal2, TimeClockModes.RosterOnly, false));
			Add(new WorkforcePayMember { Id = "pay-member", UserId = Member, RuleSetId = "rs-2", Revision = 1 });

			await Service().GetMyTimecardAsync(As(Member), Mon.AddDays(4));

			var biweekly = CardOf(Member, Cal2);
			EntriesOf(biweekly).Should().BeEmpty("11-20 is already on the approved weekly card");
			biweekly.TotalHours.Should().Be(0m);
			Findings(biweekly).Should().ContainSingle(f => f.Code == "other_card").Which.Key.Should().Be("other_card:20261120");
		}

		[Test]
		public async Task O18_AnAmountOnlyLineOnAnotherCalendarsCard_DoesNotTakeTheDaysWork()
		{
			Seed();
			var weekly = await MemberCardAsync(Mon.AddDays(1));
			await Service().ApproveTimecardAsync(As(Admin), weekly.Id, 0);
			// The approved weekly card also carries an amount-only adjustment dated 11-20, a day it holds no work for.
			var stored = CardOf(Member, Cal1);
			var lines = JsonConvert.DeserializeObject<List<PayLine>>(stored.PayLinesJson);
			lines.Add(new PayLine { Date = Mon.AddDays(4), PayCodeId = Reg, Hours = 0m, Source = (int)TimeEntrySources.Adjustment });
			stored.PayLinesJson = JsonConvert.SerializeObject(lines);
			Add(Calendar(Cal2, PayFrequencies.Biweekly, false));
			Add(RuleSet("rs-2", Cal2, TimeClockModes.RosterOnly, false));
			Add(new WorkforcePayMember { Id = "pay-member", UserId = Member, RuleSetId = "rs-2", Revision = 1 });
			Shift(Member, Mon.AddDays(4));

			await Service().GetMyTimecardAsync(As(Member), Mon.AddDays(4));

			var biweekly = CardOf(Member, Cal2);
			EntriesOf(biweekly).Select(e => e.WorkDate).Should().Equal(new[] { Mon.AddDays(4) }, "the shift worked on 11-20 is paid; only 11-17's work is the weekly card's");
			Findings(biweekly).Should().ContainSingle(f => f.Code == "other_card").Which.Key.Should().Be("other_card:20261117");
		}

		[Test]
		public async Task O18_BulkGeneration_CutsTheNewCalendarsCard_WhenItTakesOverPartWayThroughThePeriod()
		{
			Seed();
			Add(Calendar(Cal2, PayFrequencies.Biweekly, false));
			Add(RuleSet("rs-2", Cal2, TimeClockModes.RosterOnly, false, Mon.AddDays(3)));   // the member's own set from Thursday 11-19
			Add(new WorkforcePayMember { Id = "pay-member", UserId = Member, RuleSetId = "rs-2", Revision = 1 });
			Shift(Member, Mon.AddDays(1));
			Shift(Member, Mon.AddDays(4));
			_departments.Setup(d => d.GetAllMembersForDepartmentAsync(Dept)).ReturnsAsync(new List<DepartmentMember>
			{
				new DepartmentMember { DepartmentId = Dept, UserId = Admin, IsAdmin = true }, new DepartmentMember { DepartmentId = Dept, UserId = Member }
			});

			var generated = await Service().GenerateTimecardsAsync(As(Admin), Cal2, Mon);

			generated.Should().Be(1, "only the member's rule set reaches the biweekly calendar");
			EntriesOf(CardOf(Member, Cal2)).Select(e => e.WorkDate).Should().Equal(new[] { Mon.AddDays(4) }, "11-17 belongs to the weekly calendar");
		}

		// ---------------------------------------------------------------- C32 / O12: a payout line follows its bank debit

		[Test]
		public async Task C32_ExcludingAPayoutLine_ReversesItsDebit_AndARestoreIsThenRefused()
		{
			Seed();
			var card = await MemberCardAsync(Mon.AddDays(1));
			var (debit, line) = Payout(card);

			var view = await Service().ExcludeEntryAsync(As(Admin), card.Id, line.Id, true, "Paid in last month's run");

			var reversal = _rows.Of<WorkforceAccrualEntry>().Single(e => e.Kind == (int)AccrualEntryKinds.Reversal);
			reversal.ReversesEntryId.Should().Be(debit.Id);
			reversal.Hours.Should().Be(8m, "the hours go back to the bank");
			reversal.BankId.Should().Be(debit.BankId);
			reversal.UserId.Should().Be(Member);
			reversal.EffectiveOn.Should().Be(debit.EffectiveOn);
			_audits.Should().ContainSingle(a => a.LogType == (int)AuditLogTypes.WorkforceAccrualAdjusted && a.ObjectId == reversal.Id);
			view.Entries.Single(e => e.Entry.Id == line.Id).Entry.IsExcluded.Should().BeTrue();

			var restore = await Refused(() => Service().ExcludeEntryAsync(As(Admin), card.Id, line.Id, false, null));

			restore.StatusCode.Should().Be(409);
			restore.Code.Should().Be("PayoutReversed", "the line would pay hours the bank no longer gave up");
			_rows.Of<WorkforceTimeEntry>().Single(e => e.Id == line.Id).IsExcluded.Should().BeTrue();
			_rows.Of<WorkforceAccrualEntry>().Count(e => e.Kind == (int)AccrualEntryKinds.Reversal).Should().Be(1);
		}

		[Test]
		public async Task C32_ADebitAlreadyReversed_IsNotReversedTwice()
		{
			Seed();
			var card = await MemberCardAsync(Mon.AddDays(1));
			var (debit, line) = Payout(card);
			Add(new WorkforceAccrualEntry
			{
				Id = "reversed-elsewhere", UserId = Member, BankId = debit.BankId, Kind = (int)AccrualEntryKinds.Reversal, Hours = 8m, EffectiveOn = debit.EffectiveOn,
				SourceKind = (int)AccrualSourceKinds.Manual, SourceRef = "rev:" + debit.Id, ReversesEntryId = debit.Id
			});

			await Service().ExcludeEntryAsync(As(Admin), card.Id, line.Id, true, "Already reversed in the bank");

			_rows.Of<WorkforceAccrualEntry>().Count(e => e.Kind == (int)AccrualEntryKinds.Reversal).Should().Be(1);
			_rows.Of<WorkforceTimeEntry>().Single(e => e.Id == line.Id).IsExcluded.Should().BeTrue();
		}

		[Test]
		public async Task C32_OnlyAPaySetupManager_RemovesAPayoutLine()
		{
			Seed();
			var card = await MemberCardAsync(Mon.AddDays(1));
			var (_, line) = Payout(card);

			var refusal = await Refused(() => Service().ExcludeEntryAsync(As(Member), card.Id, line.Id, true, "Not taking it"));

			refusal.StatusCode.Should().Be(403);
			refusal.Code.Should().Be("PermissionRequired");
			_rows.Of<WorkforceAccrualEntry>().Should().NotContain(e => e.Kind == (int)AccrualEntryKinds.Reversal);
			_rows.Of<WorkforceTimeEntry>().Single(e => e.Id == line.Id).IsExcluded.Should().BeFalse();
		}

		[Test]
		public async Task O12_ANoteOnAPayoutLine_KeepsItsAmount_AndANewAmountIsRefused()
		{
			Seed();
			var card = await MemberCardAsync(Mon.AddDays(1));
			var (_, line) = Payout(card);

			var view = await Service().SaveEntryAsync(As(Admin), card.Id, new WorkforceTimeEntryInput { Id = line.Id, Note = "Approved by the chief" });

			var content = JsonConvert.DeserializeObject<TimeEntryContent>(_rows.Of<WorkforceTimeEntry>().Single(e => e.Id == line.Id).Content);
			content.Amount.Should().Be(100m, "a note-only edit does not touch the amount the bank debit was paid at");
			content.Note.Should().Be("Approved by the chief");
			view.Entries.Single(e => e.Entry.Id == line.Id).Amount.Should().Be(100m);
			view.Lines.Single(l => l.EntryId == line.Id).EstimatedCost.Should().Be(100m);

			var refusal = await Refused(() => Service().SaveEntryAsync(As(Admin), card.Id, new WorkforceTimeEntryInput { Id = line.Id, Amount = 75m }));

			refusal.StatusCode.Should().Be(409);
			refusal.Code.Should().Be("PayoutAmountFixed");
			JsonConvert.DeserializeObject<TimeEntryContent>(_rows.Of<WorkforceTimeEntry>().Single(e => e.Id == line.Id).Content).Amount.Should().Be(100m);
		}

		// ---------------------------------------------------------------- O11 / O13: the Business Ops copy

		[Test]
		public async Task O11_O13_TheCopyIsQueuedWithTheLock_AndKeepsWhatWasApproved()
		{
			Seed();
			var card = await MemberCardAsync(Mon.AddDays(1));
			await Service().ApproveTimecardAsync(As(Admin), card.Id, 0);
			// Regular is edited to unpaid after the card was approved: the copy still carries the hours as they were approved.
			_rows.All.OfType<WorkforcePayCode>().Single(c => c.Id == Reg).IsPaid = false;

			(await Service().LockPeriodAsync(As(Admin), Cal1, Mon)).Should().Be(1);

			var (producer, envelope) = _enqueued.Single();
			producer.Should().Be(WorkforcePayOutboxListener.ProducerSubsystem);
			envelope.EventName.Should().Be(WorkforcePayOutboxListener.BusinessOpsSyncEventName);
			envelope.AggregateType.Should().Be(WorkforcePayOutboxListener.TimecardAggregateType);
			envelope.AggregateId.Should().Be(card.Id);
			envelope.Payload.Should().BeOfType<WorkforcePayOutboxListener.SyncPayload>().Which.ActorUserId.Should().Be(Admin);
			_outbox.Verify(o => o.DispatchAfterCommitAsync(It.Is<IEnumerable<long>>(ids => ids.Single() == 1L), It.IsAny<CancellationToken>()), Times.Once);
			_saves.Should().BeEmpty("the copy is written by the outbox row, not inside the lock");

			await Service().SyncBusinessOpsCopyAsync(Dept, card.Id, Admin);

			var copy = _workEntries.Values.Single();
			// One copy per timecard line (M0458): keyed by the line and carrying its id and shift day.
			var line = _rows.Of<WorkforceTimeEntry>().Single(e => e.TimecardId == card.Id && e.Hours > 0);
			copy.ExternalId.Should().Be($"{card.Id}:{line.Id}:20261117:{(int)Resgrid.Model.Workforce.PayCodes.Regular}");
			copy.TimecardLineId.Should().Be(line.Id);
			copy.ShiftDayId.Should().Be(line.ShiftDayId);
			copy.ExternalSource.Should().Be(WorkforcePayService.BusinessOpsSource);
			copy.Hours.Should().Be(8m);
			copy.HoursType.Should().Be((int)Resgrid.Model.Workforce.PayCodes.Regular);
			copy.IsApproved.Should().BeTrue();

			await Service().ReopenTimecardAsync(As(Admin), card.Id, "Wrong shift");

			_enqueued.Should().HaveCount(2);
			_enqueued[1].Envelope.AggregateId.Should().Be(card.Id);
			await Service().SyncBusinessOpsCopyAsync(Dept, card.Id, Admin);
			copy = _workEntries.Values.Single();
			copy.Hours.Should().Be(0m, "a reopened card has no approved hours in Business Ops");
			copy.IsApproved.Should().BeFalse();
		}

		[Test]
		public async Task O13_AFailedCopyThrows_SoTheOutboxRetriesIt()
		{
			Seed();
			var card = await MemberCardAsync(Mon.AddDays(1));
			await Service().ApproveTimecardAsync(As(Admin), card.Id, 0);
			(await Service().LockPeriodAsync(As(Admin), Cal1, Mon)).Should().Be(1);
			_workforce.Setup(w => w.SaveWorkEntryAsync(It.IsAny<WorkforceWorkEntry>(), It.IsAny<string>(), It.IsAny<string>(), It.IsAny<string>(), It.IsAny<CancellationToken>()))
				.ThrowsAsync(new TimeoutException("costing tables busy"));

			Func<Task> sync = () => Service().SyncBusinessOpsCopyAsync(Dept, card.Id, Admin);

			await sync.Should().ThrowAsync<TimeoutException>("the outbox marks the row failed and delivers it again");
			CardOf(Member).State.Should().Be((int)TimecardStates.Locked, "the lock committed on its own");
		}

		[Test]
		public async Task O13_AnAccessCheckThatCannotBeEvaluated_Throws_SoTheOutboxRetriesIt()
		{
			Seed();
			var card = await MemberCardAsync(Mon.AddDays(1));
			await Service().ApproveTimecardAsync(As(Admin), card.Id, 0);
			(await Service().LockPeriodAsync(As(Admin), Cal1, Mon)).Should().Be(1);
			_businessOps.Setup(b => b.CanUseWorkforceOrThrowAsync(Dept)).ThrowsAsync(new TimeoutException("billing unreachable"));

			Func<Task> sync = () => Service().SyncBusinessOpsCopyAsync(Dept, card.Id, Admin);

			await sync.Should().ThrowAsync<TimeoutException>("a failed entitlement read is not a confirmed denial: the outbox delivers the row again");
		}

		[Test]
		public async Task O13_TheThrowingWorkforceCheck_PropagatesAFailedRead_WhileThePublicCheckFailsClosed()
		{
			var flags = new Mock<IFeatureToggleService>();
			flags.Setup(f => f.EvaluateFreshAsync(It.IsAny<string>(), Dept)).ThrowsAsync(new TimeoutException("flags unreachable"));
			var access = new BusinessOperationsAccessService(flags.Object, Mock.Of<IDepartmentSettingsService>(), new Resgrid.Services.AddonEntitlementService(Mock.Of<ISubscriptionsService>()));

			(await access.CanUseWorkforceAsync(Dept)).Should().BeFalse();
			Func<Task> strict = () => access.CanUseWorkforceOrThrowAsync(Dept);
			await strict.Should().ThrowAsync<TimeoutException>();

			flags.Setup(f => f.EvaluateFreshAsync(It.IsAny<string>(), Dept)).ReturnsAsync(new FeatureFlagEvaluation { IsEnabled = false });
			(await access.CanUseWorkforceOrThrowAsync(Dept)).Should().BeFalse("a flag that is off is a confirmed denial");
		}

		[Test]
		public async Task O13_AConfirmedAccessDenial_EndsTheSyncWithoutWriting()
		{
			Seed();
			var card = await MemberCardAsync(Mon.AddDays(1));
			await Service().ApproveTimecardAsync(As(Admin), card.Id, 0);
			(await Service().LockPeriodAsync(As(Admin), Cal1, Mon)).Should().Be(1);
			_businessOps.Setup(b => b.CanUseWorkforceOrThrowAsync(Dept)).ReturnsAsync(false);

			await Service().SyncBusinessOpsCopyAsync(Dept, card.Id, Admin);

			_workforce.Verify(w => w.SaveWorkEntryAsync(It.IsAny<WorkforceWorkEntry>(), It.IsAny<string>(), It.IsAny<string>(), It.IsAny<string>(), It.IsAny<CancellationToken>()), Times.Never);
		}

		[Test]
		public async Task O13_TheOutboxListener_HandsTimecardSyncRowsToThePayService_AndLetsItsFailureReachTheOutbox()
		{
			var pay = new Mock<IWorkforcePayService>();
			var builder = new ContainerBuilder();
			builder.RegisterInstance(pay.Object).As<IWorkforcePayService>();
			using var container = builder.Build();
			var bus = new Resgrid.Providers.Bus.EventAggregator();
			_ = new WorkforcePayOutboxListener(bus, container);
			DomainEventDispatchedEvent Row(string producer = WorkforcePayOutboxListener.ProducerSubsystem, string name = WorkforcePayOutboxListener.BusinessOpsSyncEventName,
				string aggregate = WorkforcePayOutboxListener.TimecardAggregateType, string payload = null) => new DomainEventDispatchedEvent
			{
				DepartmentId = Dept, ProducerSubsystem = producer, EventName = name, AggregateType = aggregate, AggregateId = "card-1", EventId = Guid.NewGuid().ToString(),
				PayloadJson = payload ?? JsonConvert.SerializeObject(new WorkforcePayOutboxListener.SyncPayload { TimecardId = "card-1", ActorUserId = Admin })
			};

			await bus.SendMessageAsync(Row());
			await bus.SendMessageAsync(Row(name: "TimecardLocked"));
			await bus.SendMessageAsync(Row(producer: "Checklists"));
			await bus.SendMessageAsync(Row(aggregate: "WorkforceTimeEntry"));

			pay.Verify(p => p.SyncBusinessOpsCopyAsync(Dept, "card-1", Admin), Times.Once, "only a timecard's sync row is handed over");

			await bus.SendMessageAsync(Row(payload: "{not json"));

			pay.Verify(p => p.SyncBusinessOpsCopyAsync(Dept, "card-1", null), Times.Once, "an unreadable payload still syncs the card, as the system");

			pay.Setup(p => p.SyncBusinessOpsCopyAsync(Dept, "card-1", Admin)).ThrowsAsync(new TimeoutException("costing tables busy"));
			Func<Task> send = () => bus.SendMessageAsync(Row());
			await send.Should().ThrowAsync<TimeoutException>("the outbox marks the row failed and delivers it again (DomainEventOutboxService)");
		}
	}
}

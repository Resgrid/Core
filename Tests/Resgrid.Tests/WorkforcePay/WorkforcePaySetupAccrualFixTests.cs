using System;
using System.Collections;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Text;
using System.Threading;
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
using Resgrid.Model.Workforce;
using Resgrid.Model.WorkforcePay;
using Resgrid.Services;
using Resgrid.Services.Workforce;
using Resgrid.Tests.Services;

namespace Resgrid.Tests.WorkforcePay
{
	/// <summary>
	/// PR #599 review fixes for SM7 pay setup, accruals, export and the member rate resolver: the labor report reads pay under the reader's
	/// grant; member rate audits publish after commit; the quick start refuses an incompatible hand-made code; a later-dated default rule set
	/// waits for its date; the member detail reads the profiles once; the payout bank is read under the lock; the balance import's key reads
	/// stay under the SQL Server parameter limit; flat payout lines carry their units; the backdated grant cap; the export's per-kind coverage;
	/// and the resolver's per-profile blanking, currency check and withheld role candidates.
	/// </summary>
	[TestFixture]
	public class WorkforcePaySetupAccrualFixTests
	{
		private const int Dept = 7;
		private const string Admin = "admin-1";
		private const string MemberId = "member-2";
		private const string Grant = "grant-1";
		private static readonly DateTime Today = new DateTime(2026, 12, 7);

		// ---------------------------------------------------------------- backdated grant cap (M6)

		private static WorkforceAccrualEntry Entry(DateTime on, decimal hours) => new WorkforceAccrualEntry { Id = Guid.NewGuid().ToString("N"), BankId = "b", EffectiveOn = on, Hours = hours };

		[Test]
		public void HighestBalanceBetween_ReadsTheBalanceOnTheGrantDate_NotOnlyToday()
		{
			var ledger = new[] { Entry(new DateTime(2026, 11, 1), 36m), Entry(new DateTime(2026, 12, 3), -10m) };
			var bank = new WorkforceAccrualBank { Id = "b", MaxBalanceHours = 40m };

			var highest = AccrualCalculator.HighestBalanceBetween(ledger, new DateTime(2026, 12, 1), Today);

			highest.Should().Be(36m, "the balance on the first of the month, before the usage on the 3rd");
			// Dated on the 1st, an 8 hour grant may add only 4: the balance that day would otherwise read 44 over a 40 hour maximum.
			AccrualCalculator.Capped(bank, highest, 8m).Should().Be(4m);
			AccrualCalculator.Capped(bank, AccrualCalculator.Balance(ledger), 8m).Should().Be(8m, "today's balance alone is what the sweep read before");
		}

		[Test]
		public void HighestBalanceBetween_ACreditDatedAfterTodayIsNotInTheBank()
		{
			var ledger = new[] { Entry(new DateTime(2026, 11, 1), 20m), Entry(new DateTime(2026, 12, 20), 30m) };

			AccrualCalculator.HighestBalanceBetween(ledger, new DateTime(2026, 12, 1), Today).Should().Be(20m);
			AccrualCalculator.HighestBalanceBetween(Array.Empty<WorkforceAccrualEntry>(), new DateTime(2026, 12, 1), Today).Should().Be(0m);
		}

		// ---------------------------------------------------------------- export coverage by value kind (M7)

		private static PayrollExportColumn Col(string field, params string[] codes) => new PayrollExportColumn { Header = field, Field = field, PayCodes = codes.Length == 0 ? null : codes.ToList() };

		private static List<PayrollExportRow> MoneyRows() => new List<PayrollExportRow>
		{
			new PayrollExportRow { EmployeeId = "1", PayCode = "REG", Hours = 8m, Amount = 200m },
			new PayrollExportRow { EmployeeId = "1", PayCode = "OT", Hours = 2m, Amount = 75m }
		};

		[Test]
		public void UncoveredPayCodes_AnAmountColumnDoesNotCarryTheHours()
		{
			// Hours only for REG; an unfiltered amount column takes OT's amount but never its hours.
			var layout = new PayrollExportLayout { IncludeAmounts = true, Columns = new List<PayrollExportColumn> { Col(PayrollExportFields.EmployeeId), Col(PayrollExportFields.Hours, "REG"), Col(PayrollExportFields.Amount) } };

			PayrollExportFormatter.UncoveredPayCodes(layout, MoneyRows()).Should().Equal("OT");
		}

		[Test]
		public void UncoveredPayCodes_AnAmountNoAmountColumnTakesIsReported()
		{
			var layout = new PayrollExportLayout { IncludeAmounts = true, Columns = new List<PayrollExportColumn> { Col(PayrollExportFields.Hours), Col(PayrollExportFields.Amount, "REG") } };
			PayrollExportFormatter.UncoveredPayCodes(layout, MoneyRows()).Should().Equal("OT");

			// Without amounts in the file only the hours count, and an unfiltered hours column takes them all.
			layout.IncludeAmounts = false;
			PayrollExportFormatter.UncoveredPayCodes(layout, MoneyRows()).Should().BeEmpty();
		}

		[Test]
		public void UncoveredPayCodes_AnAmountOnlyAdjustment_NeedsAnAmountColumn()
		{
			var rows = new List<PayrollExportRow>
			{
				new PayrollExportRow { EmployeeId = "1", PayCode = "REG", Hours = 8m, Amount = 200m },
				new PayrollExportRow { EmployeeId = "1", PayCode = "BONUS", Hours = 0m, Amount = 50m }
			};
			// An unfiltered hours column but no amount column: the bonus would reach the file as zero hours with its amount dropped.
			var layout = new PayrollExportLayout { IncludeAmounts = true, Columns = new List<PayrollExportColumn> { Col(PayrollExportFields.EmployeeId), Col(PayrollExportFields.Hours) } };
			PayrollExportFormatter.UncoveredPayCodes(layout, rows).Should().Equal("BONUS");

			layout.Columns.Add(Col(PayrollExportFields.Amount, "REG"));
			PayrollExportFormatter.UncoveredPayCodes(layout, rows).Should().Equal(new[] { "BONUS" }, "an amount column that does not take the code does not carry it");

			layout.Columns.Add(Col(PayrollExportFields.Amount, "BONUS"));
			PayrollExportFormatter.UncoveredPayCodes(layout, rows).Should().BeEmpty();

			layout.IncludeAmounts = false;
			layout.Columns.RemoveAll(c => c.Field == PayrollExportFields.Amount);
			PayrollExportFormatter.UncoveredPayCodes(layout, rows).Should().BeEmpty("without amounts in the file there is no amount to lose");
		}

		// ---------------------------------------------------------------- flat payout units (M5) and the quick start code check (O22)

		[Test]
		public void PayoutUnits_AFlatPerUnitCodeIsPaidPerHourBoughtBack()
		{
			WorkforcePayService.PayoutUnits(new WorkforcePayCode { Basis = (int)PayCodeBases.FlatPerUnit }, -8m).Should().Be(8m);
			WorkforcePayService.PayoutUnits(new WorkforcePayCode { Basis = (int)PayCodeBases.Hourly }, -8m).Should().BeNull();
			WorkforcePayService.PayoutUnits(null, -8m).Should().BeNull();
		}

		[Test]
		public void QuickStartCodeFits_OnlyAPaidCodeOfTheSameCategoryAndBasis()
		{
			var standard = new WorkforcePayCode { Code = "REG", Category = (int)PayCodeCategories.Regular, Basis = (int)PayCodeBases.Hourly, IsPaid = true };

			WorkforcePayService.QuickStartCodeFits(new WorkforcePayCode { Code = "REG", Category = (int)PayCodeCategories.Regular, IsPaid = true }, standard).Should().BeTrue();
			WorkforcePayService.QuickStartCodeFits(new WorkforcePayCode { Code = "REG", Category = (int)PayCodeCategories.Regular, IsPaid = false }, standard).Should().BeFalse();
			WorkforcePayService.QuickStartCodeFits(new WorkforcePayCode { Code = "REG", Category = (int)PayCodeCategories.Overtime, IsPaid = true }, standard).Should().BeFalse();
			WorkforcePayService.QuickStartCodeFits(new WorkforcePayCode { Code = "REG", Category = (int)PayCodeCategories.Regular, Basis = (int)PayCodeBases.FlatPerUnit, IsPaid = true }, standard).Should().BeFalse();
		}

		// ---------------------------------------------------------------- member rate resolver (O20, O21, m5)

		private static EmployeeCompensationProfile Profile(string id, CompensationScopes scope, string baseAmount, int? roleId = null, string userId = null, string currency = "USD") => new EmployeeCompensationProfile
		{
			EmployeeCompensationProfileId = id, DepartmentId = Dept, Scope = (int)scope, PersonnelRoleId = roleId, UserId = userId, EffectiveOn = Today.AddYears(-1),
			PayBasis = (int)PayBases.Hourly, BaseAmount = baseAmount, Currency = currency, StandardHoursPerDay = 8
		};

		/// <summary>An envelope the workload lane cannot open (its key is gone): it stays sealed.</summary>
		private static string Unreadable => ProtectedDataEnvelope.Prefix + "unreadable";

		private sealed class CompensationHarness
		{
			public Mock<IEmployeeCompensationProfileRepository> Profiles { get; } = new Mock<IEmployeeCompensationProfileRepository>();
			public Mock<IProtectedReadService> Read { get; } = new Mock<IProtectedReadService>();

			public CompensationHarness(List<EmployeeCompensationProfile> members, List<EmployeeCompensationProfile> defaults)
			{
				Profiles.Setup(p => p.GetMemberProfilesAsync(Dept, It.IsAny<string>()))
					.ReturnsAsync((int _, string userId) => members.Where(m => userId == null || string.Equals(m.UserId, userId, StringComparison.OrdinalIgnoreCase)).ToList());
				Profiles.Setup(p => p.GetDefaultsForDepartmentAsync(Dept)).ReturnsAsync(defaults);
				// The workload lane opens every envelope but an unreadable one, which it leaves sealed and reports redacted (so the batch reads
				// as not fully resolved).
				var redacted = new List<string>();
				Read.Setup(r => r.ResolveRecordsEntitiesForWorkloadAsync(Dept, It.IsAny<string>(), It.IsAny<IReadOnlyList<(EmployeeCompensationProfile, string)>>(),
						It.IsAny<IReadOnlyDictionary<string, (Func<EmployeeCompensationProfile, string>, Action<EmployeeCompensationProfile, string>)>>(), It.IsAny<CancellationToken>()))
					.Callback((int _, string __, IReadOnlyList<(EmployeeCompensationProfile Entity, string RowKey)> rows, IReadOnlyDictionary<string, (Func<EmployeeCompensationProfile, string> Get, Action<EmployeeCompensationProfile, string> Set)> accessors, CancellationToken ___) =>
					{
						redacted = new List<string>();
						foreach (var row in rows)
							foreach (var pair in accessors)
							{
								var value = pair.Value.Get(row.Entity);
								if (value == Unreadable) redacted.Add(pair.Key);
								else if (value != null && value.StartsWith(ProtectedDataEnvelope.Prefix, StringComparison.Ordinal)) pair.Value.Set(row.Entity, value.Substring(ProtectedDataEnvelope.Prefix.Length));
							}
					})
					.Returns(() => Task.FromResult(new ProtectedReadResult { IsProtected = true, RedactedFields = redacted }));
				// The grant lane for a reader without a grant: every envelope reads REDACTED.
				Read.Setup(r => r.ResolveRecordsEntitiesForReadAsync(Dept, It.IsAny<IReadOnlyList<(EmployeeCompensationProfile, string)>>(),
						It.IsAny<IReadOnlyDictionary<string, (Func<EmployeeCompensationProfile, string>, Action<EmployeeCompensationProfile, string>)>>(), It.IsAny<string>(), It.IsAny<string>(), It.IsAny<CancellationToken>()))
					.Callback((int _, IReadOnlyList<(EmployeeCompensationProfile Entity, string RowKey)> rows, IReadOnlyDictionary<string, (Func<EmployeeCompensationProfile, string> Get, Action<EmployeeCompensationProfile, string> Set)> accessors, string __, string ___, CancellationToken ____) =>
					{
						foreach (var row in rows)
							foreach (var accessor in accessors.Values)
								if (ProtectedDataEnvelope.HasEnvelopePrefix(accessor.Get(row.Entity))) accessor.Set(row.Entity, ProtectedDataEnvelope.RedactionValue);
					})
					.ReturnsAsync(new ProtectedReadResult { IsProtected = true });
			}

			public CompensationCostService Service()
			{
				var pay = new Mock<IEmployeePayComponentRepository>();
				pay.Setup(p => p.GetByProfilesAsync(It.IsAny<IEnumerable<string>>())).ReturnsAsync(new List<EmployeePayComponent>());
				var cost = new Mock<IEmployeeCostComponentRepository>();
				cost.Setup(c => c.GetByProfilesAsync(It.IsAny<IEnumerable<string>>())).ReturnsAsync(new List<EmployeeCostComponent>());
				return new CompensationCostService(Profiles.Object, pay.Object, cost.Object, new Mock<IWorkforceEmploymentRepository>().Object, new Mock<IWorkforceJobAssignmentRepository>().Object,
					new Mock<IEventAggregator>().Object, new Mock<IUnitOfWork>().Object, protectedRead: new Lazy<IProtectedReadService>(() => Read.Object), workers: new Mock<IWorkforceWorkerRepository>().Object);
			}
		}

		[Test]
		public async Task ResolveMemberProfiles_OneUnreadableRate_LeavesTheOtherMembersRatesResolved()
		{
			var readable = Profile("u1-rate", CompensationScopes.Member, ProtectedDataEnvelope.Prefix + "30", userId: "u1");
			var sealedRate = Profile("u2-rate", CompensationScopes.Member, Unreadable, userId: "u2");
			var harness = new CompensationHarness(new List<EmployeeCompensationProfile> { readable, sealedRate }, new List<EmployeeCompensationProfile>());

			var result = await harness.Service().ResolveMemberProfilesAsync(Dept, new[] { ("u1", (IReadOnlyCollection<int>)Array.Empty<int>()), ("u2", (IReadOnlyCollection<int>)Array.Empty<int>()) }, Today);

			result["u1"].Profile.BaseAmountValue.Should().Be(30m, "another member's sealed rate never blanks this one");
			result["u2"].Profile.BaseAmount.Should().BeNull("the engine never prices an unreadable rate");
		}

		[Test]
		public async Task ResolveMemberProfiles_RoleRatesInDifferentCurrencies_AreNotRanked()
		{
			var dollars = Profile("usd", CompensationScopes.RoleDefault, "30", roleId: 1);
			var euros = Profile("eur", CompensationScopes.RoleDefault, "40", roleId: 2, currency: "EUR");
			var harness = new CompensationHarness(new List<EmployeeCompensationProfile>(), new List<EmployeeCompensationProfile> { dollars, euros });

			var costing = await harness.Service().ResolveMemberProfilesAsync(Dept, new[] { ("u1", (IReadOnlyCollection<int>)new[] { 1, 2 }) }, Today);
			var reading = await harness.Service().ResolveMemberProfilesForReadAsync(Dept, new[] { ("u1", (IReadOnlyCollection<int>)new[] { 1, 2 }) }, Today);

			costing.Should().NotContainKey("u1", "40 EUR is not more than 30 USD: no role rate is picked, the member's own rate is the explicit choice");
			reading.Should().NotContainKey("u1");
		}

		[Test]
		public async Task ResolveMemberProfilesForRead_AWithheldRoleRateIsThePick_NotALowerReadableOne()
		{
			var readable = Profile("readable", CompensationScopes.RoleDefault, "30", roleId: 1);
			var withheld = Profile("withheld", CompensationScopes.RoleDefault, ProtectedDataEnvelope.Prefix + "45", roleId: 2);
			var harness = new CompensationHarness(new List<EmployeeCompensationProfile>(), new List<EmployeeCompensationProfile> { readable, withheld });

			var result = await harness.Service().ResolveMemberProfilesForReadAsync(Dept, new[] { ("u1", (IReadOnlyCollection<int>)new[] { 1, 2 }) }, Today);

			result["u1"].Profile.EmployeeCompensationProfileId.Should().Be("withheld", "the withheld rate may be the senior one: the page says withheld rather than show 30");
			WorkforceProtectionSeam.IsUnavailable(result["u1"].Profile.BaseAmount).Should().BeTrue();
			result["u1"].Source.Should().Be(MemberCompensation.SourceRole);
		}

		// ---------------------------------------------------------------- the pay service around an in-memory row store

		private sealed class FixedClock : TimeProvider
		{
			public override DateTimeOffset GetUtcNow() => new DateTimeOffset(Today.AddHours(12), TimeSpan.Zero);
		}

		/// <summary>The in-memory row store, recording the size of every IN list a read sends (one SQL parameter per item on SQL Server).</summary>
		private sealed class PayRows : IWorkforceRowRepository
		{
			public readonly ShiftLogRows Inner = new ShiftLogRows();
			public int MaxInList;
			public int InListReads;

			private void Track(object filter)
			{
				if (filter == null) return;
				foreach (var property in filter.GetType().GetProperties())
					if (property.GetValue(filter) is IEnumerable sequence && !(sequence is string))
					{
						InListReads++;
						MaxInList = Math.Max(MaxInList, sequence.Cast<object>().Count());
					}
			}

			public Task<T> GetAsync<T>(int departmentId, string id) where T : WorkforceRow => Inner.GetAsync<T>(departmentId, id);
			public Task<List<T>> GetManyAsync<T>(int departmentId, IReadOnlyCollection<string> ids) where T : WorkforceRow => Inner.GetManyAsync<T>(departmentId, ids);
			public Task<List<T>> ListAsync<T>(int departmentId, object filter = null, int skip = 0, int take = 500, bool newestFirst = false) where T : WorkforceRow
			{
				Track(filter);
				return Inner.ListAsync<T>(departmentId, filter, skip, take, newestFirst);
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

		private sealed class PayHarness
		{
			public readonly PayRows Rows = new PayRows();
			public ShiftLogRows Store => Rows.Inner;
			public readonly Mock<ICompensationCostService> Compensation = new Mock<ICompensationCostService>();
			public readonly Mock<IProtectedReadService> Read = new Mock<IProtectedReadService>();
			public readonly Mock<IProtectedWriteService> Write = new Mock<IProtectedWriteService>();
			public readonly Mock<IEventAggregator> Events = new Mock<IEventAggregator>();
			public readonly Mock<IUnitOfWork> Uow = new Mock<IUnitOfWork>();
			public readonly Mock<IUserProfileService> Profiles = new Mock<IUserProfileService>();
			public readonly List<string> Steps = new List<string>();
			public int TimecardWorkloadReads;

			public PayHarness()
			{
				Uow.Setup(u => u.CommitChanges()).Callback(() => Steps.Add("commit"));
				Uow.Setup(u => u.DiscardChanges()).Callback(() => Steps.Add("discard"));
				Events.Setup(e => e.SendMessage(It.IsAny<AuditEvent>())).Callback(() => Steps.Add("publish"));
				Compensation.Setup(c => c.GetMemberProfilesAsync(Dept, It.IsAny<string>())).ReturnsAsync(new List<EmployeeCompensationProfile>());
				// The grant lane for timecards: the grant opens the envelope; without it the envelope reads REDACTED.
				Read.Setup(r => r.ResolveRecordsEntitiesForReadAsync(Dept, It.IsAny<IReadOnlyList<(WorkforceTimecard, string)>>(),
						It.IsAny<IReadOnlyDictionary<string, (Func<WorkforceTimecard, string>, Action<WorkforceTimecard, string>)>>(), It.IsAny<string>(), It.IsAny<string>(), It.IsAny<CancellationToken>()))
					.Callback((int _, IReadOnlyList<(WorkforceTimecard Entity, string RowKey)> rows, IReadOnlyDictionary<string, (Func<WorkforceTimecard, string> Get, Action<WorkforceTimecard, string> Set)> accessors, string grant, string __, CancellationToken ___) =>
					{
						foreach (var row in rows)
							foreach (var accessor in accessors.Values)
							{
								var value = accessor.Get(row.Entity);
								if (!ProtectedDataEnvelope.HasEnvelopePrefix(value)) continue;
								accessor.Set(row.Entity, grant == Grant ? value.Substring(ProtectedDataEnvelope.Prefix.Length) : ProtectedDataEnvelope.RedactionValue);
							}
					})
					.ReturnsAsync(new ProtectedReadResult { IsProtected = true });
				Read.Setup(r => r.ResolveRecordsEntitiesForWorkloadAsync(Dept, It.IsAny<string>(), It.IsAny<IReadOnlyList<(WorkforceTimecard, string)>>(),
						It.IsAny<IReadOnlyDictionary<string, (Func<WorkforceTimecard, string>, Action<WorkforceTimecard, string>)>>(), It.IsAny<CancellationToken>()))
					.Callback(() => TimecardWorkloadReads++)
					.ReturnsAsync(new ProtectedReadResult { IsProtected = true });
			}

			public WorkforcePayService Service()
			{
				var access = new Mock<IWorkforceProAccessService>();
				access.Setup(a => a.GetAccessAsync(Dept)).ReturnsAsync(new WorkforceProAccess
				{
					DepartmentId = Dept, Offered = true, State = WorkforceProSubscriptionStates.Active, Packs = 1, PackSize = 10,
					SeatHolderUserIds = new HashSet<string>(StringComparer.OrdinalIgnoreCase) { Admin, MemberId }
				});
				var flags = new Mock<IFeatureToggleService>();
				flags.Setup(f => f.EvaluateFreshAsync(It.IsAny<string>(), Dept)).ReturnsAsync(new FeatureFlagEvaluation { IsEnabled = true });
				var departments = new Mock<IDepartmentsService>();
				departments.Setup(d => d.GetDepartmentMemberAsync(It.IsAny<string>(), Dept, It.IsAny<bool>()))
					.ReturnsAsync((string userId, int _, bool __) => new DepartmentMember { DepartmentId = Dept, UserId = userId, IsAdmin = userId == Admin });
				departments.Setup(d => d.GetDepartmentByIdAsync(Dept, It.IsAny<bool>())).ReturnsAsync(new Department { DepartmentId = Dept, TimeZone = "UTC", ManagingUserId = Admin });
				departments.Setup(d => d.GetAllMembersForDepartmentAsync(Dept)).ReturnsAsync(new List<DepartmentMember>
				{
					new DepartmentMember { DepartmentId = Dept, UserId = Admin, IsAdmin = true }, new DepartmentMember { DepartmentId = Dept, UserId = MemberId }
				});
				var groups = new Mock<IDepartmentGroupsService>();
				groups.Setup(g => g.GetAllGroupsForDepartmentAsync(Dept)).ReturnsAsync(new List<DepartmentGroup>());
				var roles = new Mock<IPersonnelRolesService>();
				roles.Setup(r => r.GetRolesForUserAsync(It.IsAny<string>(), Dept)).ReturnsAsync(new List<PersonnelRole>());
				roles.Setup(r => r.GetAllRolesForUsersInDepartmentAsync(Dept)).ReturnsAsync(new Dictionary<string, List<PersonnelRole>>());
				return new WorkforcePayService(Rows, access.Object, flags.Object, new Mock<IPermissionsService>().Object, departments.Object, groups.Object, roles.Object, Profiles.Object,
					new Mock<IShiftStaffingService>().Object, Compensation.Object, Uow.Object, new Mock<IAuditLogsRepository>().Object, Events.Object,
					new Lazy<IProtectedReadService>(() => Read.Object), new Lazy<IProtectedWriteService>(() => Write.Object), new Lazy<ITimeOffService>(() => new Mock<ITimeOffService>().Object),
					new Lazy<IWorkforceService>(() => new Mock<IWorkforceService>().Object), new Lazy<IBusinessOperationsAccessService>(() => new Mock<IBusinessOperationsAccessService>().Object),
					new Mock<IEmployeeCompensationProfileRepository>().Object, new Mock<IDomainEventOutboxService>().Object, new FixedClock());
			}

			public T Add<T>(T row) where T : WorkforceRow
			{
				row.DepartmentId = Dept;
				if (row.CreatedOn == default) row.CreatedOn = Today.AddDays(-30).AddSeconds(Store.All.Count);
				Store.All.Add(row);
				return row;
			}

			public void SeedPayCodesAndCalendar()
			{
				Add(new WorkforcePayCode { Id = "reg", SystemKey = "regular", Code = "REG", Name = "Regular", Category = (int)PayCodeCategories.Regular, IsPaid = true });
				Add(new WorkforcePayCode { Id = "ot", SystemKey = "overtime", Code = "OT", Name = "Overtime", Category = (int)PayCodeCategories.Overtime, Multiplier = 1.5m, IsPaid = true });
				Add(new WorkforcePayCalendar { Id = "cal", Name = "Payroll", Frequency = (int)PayFrequencies.Biweekly, AnchorDate = new DateTime(2026, 11, 29), IsDefault = true });
			}

			public WorkforcePayRuleSet RuleSet(string id, string name, DateTime effectiveFrom, bool isDefault, int priority = 0) => Add(new WorkforcePayRuleSet
			{
				Id = id, Name = name, EffectiveFrom = effectiveFrom, IsDefault = isDefault, Priority = priority, Version = 1, WorkPeriodDays = 7, PayCalendarId = "cal",
				TimeClockMode = (int)TimeClockModes.RosterOnly, RulesJson = PayRuleJson.Write(PayRulePresets.Rules(PayRulePresets.UsFlsa40, 7)), RegularPayCodeId = "reg", OvertimePayCodeId = "ot"
			});
		}

		private static WorkforcePayActor Actor(string grant = null) => new WorkforcePayActor { DepartmentId = Dept, UserId = Admin, GrantToken = grant };

		// ---------------------------------------------------------------- labor report under the reader's grant (C31)

		private static void SeedSealedCard(PayHarness harness) => harness.Add(new WorkforceTimecard
		{
			Id = "card-1", UserId = MemberId, PayCalendarId = "cal", PeriodStart = Today.AddDays(-13), PeriodEnd = Today, State = (int)TimecardStates.Locked,
			Content = ProtectedDataEnvelope.Prefix + "{}", IsProtected = true
		});

		[Test]
		public async Task LaborReport_WithoutAGrant_WithholdsThePayAmounts_AndNeverUsesTheWorkloadLane()
		{
			var harness = new PayHarness();
			SeedSealedCard(harness);

			var report = await harness.Service().GetLaborCostReportAsync(Actor(), Today.AddDays(-30), Today, "member");

			report.CostsIncluded.Should().BeFalse();
			report.CostsWithheld.Should().BeTrue("the page offers the reveal instead of the amounts");
			report.TimecardCount.Should().Be(1);
			harness.TimecardWorkloadReads.Should().Be(0, "a person reading pay never goes through the costing workload");
		}

		[Test]
		public async Task LaborReport_WithAGrant_IncludesThePayAmounts()
		{
			var harness = new PayHarness();
			SeedSealedCard(harness);

			var report = await harness.Service().GetLaborCostReportAsync(Actor(Grant), Today.AddDays(-30), Today, "member");

			report.CostsIncluded.Should().BeTrue();
			report.CostsWithheld.Should().BeFalse();
			harness.TimecardWorkloadReads.Should().Be(0);
		}

		// ---------------------------------------------------------------- member rate audits after commit (M1) and one profile read (K11)

		private static void SetUpRateWrites(PayHarness harness, bool failSecond)
		{
			harness.Compensation.Setup(c => c.GetMemberProfilesAsync(Dept, MemberId)).ReturnsAsync(() => new List<EmployeeCompensationProfile>
			{
				new EmployeeCompensationProfile { EmployeeCompensationProfileId = "old", DepartmentId = Dept, Scope = (int)CompensationScopes.Member, UserId = MemberId, EffectiveOn = new DateTime(2026, 1, 1), BaseAmount = "25", Currency = "USD" }
			});
			var calls = 0;
			harness.Compensation.Setup(c => c.SaveProfileForTransactionAsync(It.IsAny<EmployeeCompensationProfile>(), It.IsAny<string>(), It.IsAny<string>(), It.IsAny<string>(), It.IsAny<ICollection<AuditEvent>>(), It.IsAny<CancellationToken>()))
				.Returns((EmployeeCompensationProfile profile, string _, string __, string ___, ICollection<AuditEvent> audits, CancellationToken ____) =>
				{
					calls++;
					if (failSecond && calls == 2) throw new InvalidOperationException("workforce_profile_overlap");
					audits.Add(new AuditEvent());
					harness.Steps.Add("save");
					return Task.FromResult(profile);
				});
		}

		[Test]
		public async Task SaveMember_RateAuditsArePublishedOnlyAfterTheTransactionCommits()
		{
			var harness = new PayHarness();
			SetUpRateWrites(harness, failSecond: false);

			await harness.Service().SaveMemberAsync(Actor(), new WorkforcePayMemberInput { UserId = MemberId, BaseAmount = 30m, RateEffectiveOn = Today });

			harness.Steps.Should().Equal("save", "save", "commit", "publish", "publish");
			harness.Compensation.Verify(c => c.SaveProfileAsync(It.IsAny<EmployeeCompensationProfile>(), It.IsAny<string>(), It.IsAny<string>(), It.IsAny<string>(), It.IsAny<CancellationToken>()), Times.Never);
		}

		[Test]
		public async Task SaveMember_ARateChangeThatRollsBackIsNeverAudited()
		{
			var harness = new PayHarness();
			SetUpRateWrites(harness, failSecond: true);

			var act = () => harness.Service().SaveMemberAsync(Actor(), new WorkforcePayMemberInput { UserId = MemberId, BaseAmount = 30m, RateEffectiveOn = Today });

			(await act.Should().ThrowAsync<WorkforcePayException>()).Which.StatusCode.Should().Be(400);
			harness.Steps.Should().Equal("save", "discard");
			harness.Events.Verify(e => e.SendMessage(It.IsAny<AuditEvent>()), Times.Never);
		}

		[Test]
		public async Task GetMember_ReadsTheMembersProfilesOnce()
		{
			var harness = new PayHarness();

			await harness.Service().GetMemberAsync(Actor(), MemberId);

			harness.Compensation.Verify(c => c.GetMemberProfilesAsync(Dept, MemberId), Times.Once);
		}

		// ---------------------------------------------------------------- quick start pay codes (O22)

		private static WorkforcePayQuickStartInput QuickStart() => new WorkforcePayQuickStartInput { PresetKey = PayRulePresets.UsFlsa40, AnchorDate = new DateTime(2026, 11, 29) };

		[Test]
		public async Task QuickStart_AnUnpaidHandMadeRegCode_StopsTheQuickStart_InsteadOfPricingRegularHoursAtNothing()
		{
			var harness = new PayHarness();
			harness.Add(new WorkforcePayCode { Id = "own-reg", Code = "REG", Name = "Volunteer hours", Category = (int)PayCodeCategories.Regular, IsPaid = false });

			var act = () => harness.Service().QuickStartAsync(Actor(), QuickStart());

			var thrown = (await act.Should().ThrowAsync<WorkforcePayException>()).Which;
			thrown.StatusCode.Should().Be(409);
			thrown.Code.Should().Be("QuickStartPayCodeIncompatible");
			harness.Steps.Should().Contain("discard").And.NotContain("commit");
		}

		[Test]
		public async Task QuickStart_APaidHourlyHandMadeRegCode_IsTheRuleSetsRegularCode()
		{
			var harness = new PayHarness();
			harness.Add(new WorkforcePayCode { Id = "own-reg", Code = "REG", Name = "Regular", Category = (int)PayCodeCategories.Regular, IsPaid = true });

			await harness.Service().QuickStartAsync(Actor(), QuickStart());

			harness.Store.Of<WorkforcePayRuleSet>().Should().ContainSingle().Which.RegularPayCodeId.Should().Be("own-reg");
		}

		[Test]
		public async Task QuickStart_NamesTheRuleSetForPeople_NotWithThePresetKey()
		{
			var harness = new PayHarness();
			var input = QuickStart();
			input.PresetKey = PayRulePresets.Us7kFire;

			await harness.Service().QuickStartAsync(Actor(), input);

			harness.Store.Of<WorkforcePayRuleSet>().Should().ContainSingle().Which.Name.Should().Be("Fire protection 7(k) (US FLSA)");
		}

		[Test]
		public void QuickStartRuleSetName_TakesTheCallersLocalizedName_TrimmedAndCappedAt100()
		{
			WorkforcePayService.QuickStartRuleSetName(new WorkforcePayQuickStartInput { PresetKey = PayRulePresets.Us7kFire, RuleSetName = "  Protección contra incendios 7(k)  " })
				.Should().Be("Protección contra incendios 7(k)");
			WorkforcePayService.QuickStartRuleSetName(new WorkforcePayQuickStartInput { PresetKey = PayRulePresets.UsFlsa40, RuleSetName = new string('x', 120) })
				.Should().HaveLength(100);
			WorkforcePayService.QuickStartRuleSetName(new WorkforcePayQuickStartInput { PresetKey = PayRulePresets.UsFlsa40, RuleSetName = "   " })
				.Should().Be("40-hour week (US FLSA)");
		}

		[Test]
		public void EveryPreset_HasADisplayName_AndNoneIsItsKey()
		{
			foreach (var key in PayRulePresets.All.Where(k => k != PayRulePresets.Custom))
				PayRulePresets.DisplayName(key).Should().NotBe("Custom").And.NotBe(key);

			PayRulePresets.DisplayName("custom").Should().Be("Custom");
			PayRulePresets.DisplayName(null).Should().Be("Custom");
		}

		[Test]
		public async Task QuickStart_AnIncompatibleSystemKeyCode_FallsBackToACompatibleCodeMatch()
		{
			// The system-key REG was made unpaid; a paid hourly "REG" by code still fits, so the quick start takes it rather than stopping.
			var harness = new PayHarness();
			harness.Add(new WorkforcePayCode { Id = "sys-reg", SystemKey = "regular", Code = "REGX", Name = "Regular (unpaid)", Category = (int)PayCodeCategories.Regular, IsPaid = false });
			harness.Add(new WorkforcePayCode { Id = "own-reg", Code = "REG", Name = "Regular", Category = (int)PayCodeCategories.Regular, IsPaid = true });

			await harness.Service().QuickStartAsync(Actor(), QuickStart());

			harness.Store.Of<WorkforcePayRuleSet>().Should().ContainSingle().Which.RegularPayCodeId.Should().Be("own-reg");
		}

		// ---------------------------------------------------------------- dated default rule sets (O23)

		private static WorkforcePayRuleSet RuleSetInput(string name, DateTime effectiveFrom) => new WorkforcePayRuleSet
		{
			Name = name, IsDefault = true, EffectiveFrom = effectiveFrom, WorkPeriodDays = 7, TimeClockMode = (int)TimeClockModes.RosterOnly,
			RulesJson = PayRuleJson.Write(PayRulePresets.Rules(PayRulePresets.UsFlsa40, 7)), RegularPayCodeId = "reg", OvertimePayCodeId = "ot", PayCalendarId = "cal"
		};

		[Test]
		public async Task SaveRuleSet_ALaterDatedDefault_LeavesTheDefaultInForceUntilItsDate()
		{
			var harness = new PayHarness();
			harness.SeedPayCodesAndCalendar();
			harness.RuleSet("current", "Current", new DateTime(2026, 1, 1), isDefault: true);

			var saved = await harness.Service().SaveRuleSetAsync(Actor(), RuleSetInput("Next year", new DateTime(2027, 1, 1)));

			harness.Store.Of<WorkforcePayRuleSet>().Single(r => r.Id == "current").IsDefault.Should().BeTrue("today's cards keep the default in force");
			harness.Store.Of<WorkforcePayRuleSet>().Single(r => r.Id == saved.Id).IsDefault.Should().BeTrue();
		}

		[Test]
		public async Task SaveRuleSet_ADefaultForToday_TakesOverToday_AndKeepsTheEarlierAndScheduledOnes()
		{
			var harness = new PayHarness();
			harness.SeedPayCodesAndCalendar();
			harness.RuleSet("old", "Old", new DateTime(2026, 1, 1), isDefault: true);
			harness.RuleSet("scheduled", "Scheduled", new DateTime(2027, 1, 1), isDefault: true);

			var saved = await harness.Service().SaveRuleSetAsync(Actor(), RuleSetInput("Today", Today));

			harness.Store.Of<WorkforcePayRuleSet>().Single(r => r.Id == "old").IsDefault.Should().BeTrue("it still governs the dates before today");
			harness.Store.Of<WorkforcePayRuleSet>().Single(r => r.Id == "scheduled").IsDefault.Should().BeTrue("re-saving today's default never cancels a scheduled one");
			harness.Store.Of<WorkforcePayRuleSet>().Single(r => r.Id == saved.Id).IsDefault.Should().BeTrue();
			(await harness.Service().GetMemberAsync(Actor(), MemberId)).RuleSetName.Should().Be("Today", "the newest default in force governs today");
		}

		[Test]
		public async Task SaveRuleSet_ADefaultForTheSameDate_ReplacesIt()
		{
			var harness = new PayHarness();
			harness.SeedPayCodesAndCalendar();
			harness.RuleSet("same", "Same day", Today, isDefault: true);

			var saved = await harness.Service().SaveRuleSetAsync(Actor(), RuleSetInput("Replacement", Today));

			harness.Store.Of<WorkforcePayRuleSet>().Single(r => r.Id == "same").IsDefault.Should().BeFalse();
			harness.Store.Of<WorkforcePayRuleSet>().Single(r => r.Id == saved.Id).IsDefault.Should().BeTrue();
		}

		[Test]
		public async Task SaveRuleSet_SchedulingALaterDefault_KeepsEveryEarlierDefaultsTimeline()
		{
			// April's default (A), June's (B, in force today in this scenario's terms) and a later one (C): saving C clears neither A nor B, so a
			// rebuild of an April card still finds A rather than whichever set has the best priority.
			var harness = new PayHarness();
			harness.SeedPayCodesAndCalendar();
			harness.RuleSet("a", "April", new DateTime(2026, 4, 1), isDefault: true);
			harness.RuleSet("b", "June", new DateTime(2026, 6, 1), isDefault: true);
			harness.RuleSet("other", "Better priority", new DateTime(2026, 1, 1), isDefault: false, priority: -5);

			await harness.Service().SaveRuleSetAsync(Actor(), RuleSetInput("Next year", new DateTime(2027, 1, 1)));

			harness.Store.Of<WorkforcePayRuleSet>().Where(r => r.IsDefault).Select(r => r.Name).Should().BeEquivalentTo("April", "June", "Next year");
		}

		[Test]
		public async Task RuleSetFor_OfTheDefaultsInForce_TheNewestEffectiveFromIsTheDefault()
		{
			var harness = new PayHarness();
			harness.SeedPayCodesAndCalendar();
			harness.RuleSet("older", "Older", new DateTime(2026, 1, 1), isDefault: true, priority: 0);
			harness.RuleSet("newer", "Newer", new DateTime(2026, 12, 1), isDefault: true, priority: 5);

			var member = await harness.Service().GetMemberAsync(Actor(), MemberId);

			member.RuleSetName.Should().Be("Newer", "the default that took over on the 1st, not the better priority");
		}

		// ---------------------------------------------------------------- payout bank read under the lock (M3)

		[Test]
		public async Task AdjustAccrual_APayoutCodeSetOnTheBankBeforeTheLock_IsHonoured()
		{
			var harness = new PayHarness();
			harness.SeedPayCodesAndCalendar();
			harness.RuleSet("rules", "Rules", new DateTime(2026, 1, 1), isDefault: true);
			harness.Add(new WorkforcePayCode { Id = "payout", Code = "BUY", Name = "Buyback", Category = (int)PayCodeCategories.Regular, IsPaid = true });
			harness.Add(new WorkforceAccrualBank { Id = "bank", Name = "Vacation", Code = "VAC", AllowNegative = true });
			// Another administrator gives the bank its payout code after this request read the bank and before it takes the lock.
			harness.Store.OnLock = () =>
			{
				harness.Store.Of<WorkforceAccrualBank>().Single().PayoutPayCodeId = "payout";
				return Task.CompletedTask;
			};

			var act = () => harness.Service().AdjustAccrualAsync(Actor(), new WorkforceAccrualAdjustInput { UserId = MemberId, BankId = "bank", Hours = 8m, Kind = (int)AccrualEntryKinds.Payout, Reason = "Buyback" });

			(await act.Should().ThrowAsync<WorkforcePayException>()).Which.Code.Should().Be("TimecardNotOpen", "the payout is paid on an open card, as the bank now says");
			harness.Store.Of<WorkforceAccrualEntry>().Should().BeEmpty();
		}

		// ---------------------------------------------------------------- balance import key reads (M4)

		[Test]
		public async Task ImportBalances_ManyImportKeys_AreReadInChunksUnderTheParameterLimit()
		{
			var harness = new PayHarness();
			harness.Add(new WorkforceAccrualBank { Id = "bank", Name = "Vacation", Code = "VAC" });
			harness.Profiles.Setup(p => p.GetAllProfilesForDepartmentAsync(Dept, It.IsAny<bool>()))
				.ReturnsAsync(new Dictionary<string, UserProfile> { [MemberId] = new UserProfile { UserId = MemberId, MembershipEmail = "member@example.org" } });
			// One balance per day: 2,500 import keys ("import:bank:yyyyMMdd"), one already posted by an earlier import.
			var dates = Enumerable.Range(0, 2500).Select(i => Today.AddDays(-i)).ToList();
			harness.Add(new WorkforceAccrualEntry
			{
				Id = "earlier", BankId = "bank", UserId = MemberId, Hours = 1m, EffectiveOn = dates[1500], Kind = (int)AccrualEntryKinds.Opening, SourceKind = (int)AccrualSourceKinds.Import,
				SourceRef = "import:bank:" + dates[1500].ToString("yyyyMMdd", CultureInfo.InvariantCulture)
			});
			var csv = new StringBuilder();
			foreach (var date in dates) csv.Append("member@example.org,VAC,1,").Append(date.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture)).Append('\n');

			var result = await harness.Service().ImportBalancesAsync(Actor(), csv.ToString(), dryRun: true);

			result.Errors.Should().BeEmpty();
			result.Imported.Should().Be(2499);
			result.Skipped.Should().Be(1, "the key posted earlier is found in its chunk");
			harness.Rows.MaxInList.Should().BeLessThanOrEqualTo(1000, "SQL Server takes at most 2,100 parameters per command");
			harness.Rows.InListReads.Should().Be(3);
		}
	}
}

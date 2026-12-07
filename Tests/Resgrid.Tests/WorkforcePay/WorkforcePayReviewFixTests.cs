using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using FluentAssertions;
using Moq;
using NUnit.Framework;
using Resgrid.Model;
using Resgrid.Model.Providers;
using Resgrid.Model.Repositories;
using Resgrid.Model.Repositories.Queries;
using Resgrid.Model.Services;
using Resgrid.Model.Workforce;
using Resgrid.Model.WorkforcePay;
using Resgrid.Services;
using Resgrid.Services.Workforce;

namespace Resgrid.Tests.WorkforcePay
{
	/// <summary>PR #599 review fixes for SM7 time and pay: strict rule JSON, effective-dated balance checks, the balance import's header row,
	/// comp lines carrying what was approved, and the member rate resolver (role tie-break on resolved rates, grant read lane, employee fallback).</summary>
	[TestFixture]
	public class WorkforcePayReviewFixTests
	{
		// ---------------------------------------------------------------- rule JSON

		[Test]
		public void TryParseStrict_RefusesMalformedJson_InsteadOfAnEmptyRuleSet()
		{
			PayRuleJson.TryParseStrict("[{\"Kind\": 0,", out _).Should().BeFalse();
			PayRuleJson.TryParseStrict("{\"Kind\": 0}", out _).Should().BeFalse();
			PayRuleJson.TryParseStrict("null", out _).Should().BeFalse();
		}

		[Test]
		public void TryParseStrict_RefusesANullRule()
		{
			PayRuleJson.TryParseStrict("[null]", out _).Should().BeFalse();
			PayRuleJson.TryParseStrict("[{\"Kind\": 0, \"Hours\": 40}, null]", out _).Should().BeFalse();
		}

		[Test]
		public void TryParseStrict_KeepsAnExplicitEmptyListAndValidRules()
		{
			PayRuleJson.TryParseStrict("[]", out var empty).Should().BeTrue();
			empty.Should().BeEmpty();
			PayRuleJson.TryParseStrict("  ", out var blank).Should().BeTrue();
			blank.Should().BeEmpty();
			PayRuleJson.TryParseStrict("[{\"Kind\": 0, \"Hours\": 40}]", out var rules).Should().BeTrue();
			rules.Should().ContainSingle().Which.Hours.Should().Be(40m);
		}

		[Test]
		public void Validate_ReportsANullRule_InsteadOfThrowing()
		{
			PayRuleJson.Validate(new List<PayRuleDefinition> { null }).Should().Equal("rule_invalid");
		}

		// ---------------------------------------------------------------- effective-dated balance

		private static WorkforceAccrualEntry Entry(DateTime on, decimal hours) => new WorkforceAccrualEntry { Id = Guid.NewGuid().ToString("N"), BankId = "b", EffectiveOn = on, Hours = hours };

		[Test]
		public void LowestBalanceFrom_ALaterCreditNeverCoversADebitToday()
		{
			var today = new DateTime(2026, 12, 6);
			var ledger = new[] { Entry(today.AddMonths(1), 8m) };

			AccrualCalculator.LowestBalanceFrom(ledger, today, -8m).Should().Be(-8m);
		}

		[Test]
		public void LowestBalanceFrom_ACreditOnTheDebitDateCounts()
		{
			var today = new DateTime(2026, 12, 6);
			var ledger = new[] { Entry(today, 8m) };

			AccrualCalculator.LowestBalanceFrom(ledger, today, -8m).Should().Be(0m);
		}

		[Test]
		public void LowestBalanceFrom_ADebitAlreadyDatedLaterStillCounts()
		{
			var today = new DateTime(2026, 12, 6);
			var ledger = new[] { Entry(today.AddDays(-10), 8m), Entry(today.AddDays(20), -8m) };

			// Today alone leaves 0, but the debit already booked for later would take the bank to -8.
			AccrualCalculator.LowestBalanceFrom(ledger, today, -8m).Should().Be(-8m);
			AccrualCalculator.LowestBalanceFrom(ledger.Take(1), today, -8m).Should().Be(0m);
		}

		// ---------------------------------------------------------------- balance import header

		private static readonly Dictionary<string, HashSet<string>> Keys = new Dictionary<string, HashSet<string>>(StringComparer.OrdinalIgnoreCase)
		{
			["123"] = new HashSet<string>(StringComparer.OrdinalIgnoreCase) { "user-123" }
		};

		private static readonly List<WorkforceAccrualBank> Banks = new List<WorkforceAccrualBank> { new WorkforceAccrualBank { Id = "b", Code = "VACATION" } };

		[Test]
		public void ImportHeader_AHeaderRowIsRecognized()
		{
			WorkforcePayService.IsBalanceImportHeader(new[] { "Employee", "Bank", "Hours", "As of" }, Keys, Banks).Should().BeTrue();
		}

		[Test]
		public void ImportHeader_AFirstDataRowWithBadHoursIsNotAHeader()
		{
			// A known bank code, or a known member key, makes the row data: reported as hours_invalid, never dropped silently.
			WorkforcePayService.IsBalanceImportHeader(new[] { "456", "VACATION", "oops" }, Keys, Banks).Should().BeFalse();
			WorkforcePayService.IsBalanceImportHeader(new[] { "123", "SICK", "oops" }, Keys, Banks).Should().BeFalse();
			WorkforcePayService.IsBalanceImportHeader(new[] { "456", "SICK", "8,5" }, Keys, Banks).Should().BeFalse();
		}

		// ---------------------------------------------------------------- comp lines carry what was priced

		[Test]
		public void CompLines_CarryTheBankAndMultiplierTheyWerePricedWith()
		{
			var start = new DateTime(2026, 11, 1);
			var entries = Enumerable.Range(0, 10).Select(i => new PayEngineEntry
			{
				Id = "t" + i.ToString("00"), WorkDate = start.AddDays(i * 3), Start = start.AddDays(i * 3).AddHours(7), End = start.AddDays(i * 3).AddHours(31), Hours = 24m, Source = TimeEntrySources.Roster
			}).ToList();
			var input = new PayEngineInput
			{
				Period = new PayPeriod(start, start.AddDays(27)), WorkPeriodAnchor = start, WorkPeriodDays = 28, RuleSetVersion = 1,
				Rules = new List<PayRuleDefinition>
				{
					new PayRuleDefinition { Kind = (int)PayRuleKinds.WorkPeriodOvertime, Hours = 212m },
					new PayRuleDefinition { Kind = (int)PayRuleKinds.CompTime, BankId = "comp", Multiplier = 2m }
				},
				RegularPayCodeId = "REG", OvertimePayCodeId = "OT",
				PayCodes = new Dictionary<string, PayEngineCode>(StringComparer.OrdinalIgnoreCase)
				{
					["REG"] = new PayEngineCode { Id = "REG", Category = PayCodeCategories.Regular },
					["OT"] = new PayEngineCode { Id = "OT", Category = PayCodeCategories.Overtime, Multiplier = 1.5m },
					["COMP"] = new PayEngineCode { Id = "COMP", Category = PayCodeCategories.CompEarned, AccrualBankId = "comp" }
				},
				Entries = entries, CompElectionHours = 4m
			};

			var result = TimecardPayEngine.Calculate(input);

			var comp = result.Lines.Where(l => l.Kind == (int)PayLineKinds.Comp).ToList();
			comp.Should().NotBeEmpty();
			comp.Should().OnlyContain(l => l.CompBankId == "comp" && l.CompMultiplier == 2m);
			comp.Sum(l => l.Hours * l.CompMultiplier.Value).Should().Be(result.CompCreditHours);
		}

		// ---------------------------------------------------------------- member rate resolver

		private const int DepartmentId = 7;
		private static readonly DateTime AsOf = new DateTime(2026, 12, 6);

		private static EmployeeCompensationProfile Profile(string id, CompensationScopes scope, string baseAmount, int? roleId = null, string userId = null) => new EmployeeCompensationProfile
		{
			EmployeeCompensationProfileId = id, DepartmentId = DepartmentId, Scope = (int)scope, PersonnelRoleId = roleId, UserId = userId, EffectiveOn = AsOf.AddYears(-1),
			PayBasis = (int)PayBases.Hourly, BaseAmount = baseAmount, Currency = "USD", StandardHoursPerDay = 8
		};

		private sealed class Harness
		{
			public Mock<IEmployeeCompensationProfileRepository> Profiles { get; } = new Mock<IEmployeeCompensationProfileRepository>();
			public Mock<IProtectedReadService> Read { get; } = new Mock<IProtectedReadService>();
			public Mock<IWorkforceEmploymentRepository> Employments { get; } = new Mock<IWorkforceEmploymentRepository>();
			public Mock<IWorkforceWorkerRepository> Workers { get; } = new Mock<IWorkforceWorkerRepository>();
			public int WorkloadCalls;

			public Harness(List<EmployeeCompensationProfile> members, List<EmployeeCompensationProfile> defaults)
			{
				Profiles.Setup(p => p.GetMemberProfilesAsync(DepartmentId, It.IsAny<string>()))
					.ReturnsAsync((int _, string userId) => members.Where(m => userId == null || string.Equals(m.UserId, userId, StringComparison.OrdinalIgnoreCase)).ToList());
				Profiles.Setup(p => p.GetDefaultsForDepartmentAsync(DepartmentId)).ReturnsAsync(defaults);
				// The workload lane decrypts: an envelope "rgdp:<value>" becomes "<value>".
				Read.Setup(r => r.ResolveRecordsEntitiesForWorkloadAsync(DepartmentId, It.IsAny<string>(), It.IsAny<IReadOnlyList<(EmployeeCompensationProfile, string)>>(),
						It.IsAny<IReadOnlyDictionary<string, (Func<EmployeeCompensationProfile, string>, Action<EmployeeCompensationProfile, string>)>>(), It.IsAny<CancellationToken>()))
					.Callback((int _, string __, IReadOnlyList<(EmployeeCompensationProfile Entity, string RowKey)> rows, IReadOnlyDictionary<string, (Func<EmployeeCompensationProfile, string> Get, Action<EmployeeCompensationProfile, string> Set)> accessors, CancellationToken ___) =>
					{
						WorkloadCalls++;
						foreach (var row in rows)
							foreach (var accessor in accessors.Values)
							{
								var value = accessor.Get(row.Entity);
								if (value != null && value.StartsWith(ProtectedDataEnvelope.Prefix, StringComparison.Ordinal)) accessor.Set(row.Entity, value.Substring(ProtectedDataEnvelope.Prefix.Length));
							}
					})
					.ReturnsAsync(new ProtectedReadResult { IsProtected = true });
				// The grant lane for a reader without a grant: every envelope reads REDACTED.
				Read.Setup(r => r.ResolveRecordsEntitiesForReadAsync(DepartmentId, It.IsAny<IReadOnlyList<(EmployeeCompensationProfile, string)>>(),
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
				return new CompensationCostService(Profiles.Object, pay.Object, cost.Object, Employments.Object, new Mock<IWorkforceJobAssignmentRepository>().Object,
					new Mock<IEventAggregator>().Object, new Mock<IUnitOfWork>().Object, protectedRead: new Lazy<IProtectedReadService>(() => Read.Object), workers: Workers.Object);
			}
		}

		[Test]
		public async Task ResolveMemberProfiles_RoleTieBreak_ComparesResolvedRates_NotEnvelopes()
		{
			// Both role defaults are sealed: before the fix both ranked 0 and the first (lower) one won.
			var low = Profile("low", CompensationScopes.RoleDefault, ProtectedDataEnvelope.Prefix + "20", roleId: 1);
			var high = Profile("high", CompensationScopes.RoleDefault, ProtectedDataEnvelope.Prefix + "35", roleId: 2);
			var harness = new Harness(new List<EmployeeCompensationProfile>(), new List<EmployeeCompensationProfile> { low, high });

			var result = await harness.Service().ResolveMemberProfilesAsync(DepartmentId, new[] { ("u1", (IReadOnlyCollection<int>)new[] { 1, 2 }) }, AsOf);

			result["u1"].Profile.EmployeeCompensationProfileId.Should().Be("high");
			result["u1"].Source.Should().Be(MemberCompensation.SourceRole);
			result["u1"].Profile.BaseAmountValue.Should().Be(35m);
			harness.WorkloadCalls.Should().Be(1, "one workload decrypt for every candidate");
		}

		[Test]
		public async Task ResolveMemberProfilesForRead_UsesTheGrantLane_AndLeavesWithheldRatesDetectable()
		{
			var own = Profile("own", CompensationScopes.Member, ProtectedDataEnvelope.Prefix + "41", userId: "u1");
			var harness = new Harness(new List<EmployeeCompensationProfile> { own }, new List<EmployeeCompensationProfile>());

			var result = await harness.Service().ResolveMemberProfilesForReadAsync(DepartmentId, new[] { ("u1", (IReadOnlyCollection<int>)Array.Empty<int>()) }, AsOf);

			harness.WorkloadCalls.Should().Be(0, "a person reading pay never goes through the costing workload");
			result["u1"].Source.Should().Be(MemberCompensation.SourceMember);
			WorkforceProtectionSeam.IsUnavailable(result["u1"].Profile.BaseAmount).Should().BeTrue();
		}

		[Test]
		public async Task ResolveProfile_MemberRateCovers_EmployeeProfilesAreNotQueried()
		{
			var own = Profile("own", CompensationScopes.Member, "30", userId: "u1");
			var harness = new Harness(new List<EmployeeCompensationProfile> { own }, new List<EmployeeCompensationProfile>());
			harness.Employments.Setup(e => e.GetByIdForDepartmentAsync("emp", DepartmentId)).ReturnsAsync(new WorkforceEmployment { WorkforceEmploymentId = "emp", WorkforceWorkerId = "w1", DepartmentId = DepartmentId });
			harness.Workers.Setup(w => w.GetByIdForDepartmentAsync("w1", DepartmentId)).ReturnsAsync(new WorkforceWorker { WorkforceWorkerId = "w1", UserId = "u1", DepartmentId = DepartmentId });

			var (profile, isFallback) = await harness.Service().ResolveProfileAsync("emp", null, DepartmentId, AsOf);

			profile.EmployeeCompensationProfileId.Should().Be("own");
			isFallback.Should().BeFalse();
			harness.Profiles.Verify(p => p.GetByEmploymentAsync(It.IsAny<string>()), Times.Never);
		}

		[Test]
		public async Task ResolveProfile_NoMemberRate_FallsBackToTheEmployeeProfile()
		{
			var employee = Profile("emp-profile", CompensationScopes.Employee, "28");
			employee.WorkforceEmploymentId = "emp";
			var harness = new Harness(new List<EmployeeCompensationProfile>(), new List<EmployeeCompensationProfile>());
			harness.Profiles.Setup(p => p.GetByEmploymentAsync("emp")).ReturnsAsync(new List<EmployeeCompensationProfile> { employee });
			harness.Employments.Setup(e => e.GetByIdForDepartmentAsync("emp", DepartmentId)).ReturnsAsync(new WorkforceEmployment { WorkforceEmploymentId = "emp", WorkforceWorkerId = "w1", DepartmentId = DepartmentId });
			harness.Workers.Setup(w => w.GetByIdForDepartmentAsync("w1", DepartmentId)).ReturnsAsync(new WorkforceWorker { WorkforceWorkerId = "w1", UserId = "u1", DepartmentId = DepartmentId });

			var (profile, _) = await harness.Service().ResolveProfileAsync("emp", null, DepartmentId, AsOf);

			profile.EmployeeCompensationProfileId.Should().Be("emp-profile");
		}
	}
}

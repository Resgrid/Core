using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.RegularExpressions;
using System.Threading.Tasks;
using FluentAssertions;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;
using NUnit.Framework;
using Resgrid.Model.Workforce;
using Resgrid.Model.WorkforcePay;
using Resgrid.Services;

namespace Resgrid.Tests.WorkforcePay
{
	/// <summary>
	/// Owner rule 2026-12-08 (shifts plan §8 "Hours and rate only"): Workforce Pro never calculates withholdings, taxes, dues, deductions, benefits,
	/// pension, workers' comp, garnishments, net pay or any other pay component. It sends hours (or units) per pay code at the rate (base rate ×
	/// the pay code's multiplier, or the unit rate) to the payroll system. Hours × rate appears in reports only as an estimated labor cost: never
	/// as pay, never with components, employer or loaded cost, and never in a payroll export file.
	/// </summary>
	[TestFixture]
	public class WorkforcePayHoursAndRateOnlyGuardTests
	{
		/// <summary>The compensation profile's components and the field costing calculator's component math (everything but the base rate).</summary>
		private static readonly Regex Forbidden = new Regex(
			@"EmployeePayComponent|EmployeeCostComponent|PayComponents|EmployerCost|LoadedCost|CalculateLabor|LaborCostInput|LaborWorkQuantity|LaborCostResult|FieldCostCalculator\.(?!HourlyRate\b)\w+",
			RegexOptions.Compiled);

		/// <summary>Time and pay: the engine, contracts, GDPR section, MVC and v4 controllers, their models and the views.</summary>
		private static readonly string[] Scanned =
		{
			"Core/Resgrid.Services/WorkforcePay",
			"Core/Resgrid.Model/WorkforcePay",
			"Core/Resgrid.Services/WorkforcePayGdprExportSection.cs",
			"Web/Resgrid.Web/Areas/User/Controllers/TimePayController.cs",
			"Web/Resgrid.Web/Areas/User/Controllers/TimePayReportsController.cs",
			"Web/Resgrid.Web/Areas/User/Models/TimePay",
			"Web/Resgrid.Web/Areas/User/Views/TimePay",
			"Web/Resgrid.Web.Services/Controllers/v4/TimePayController.cs",
			"Web/Resgrid.Web.Services/Models/v4/TimePay"
		};

		private static string RepositoryRoot()
		{
			var directory = new DirectoryInfo(TestContext.CurrentContext.TestDirectory);
			while (directory != null && !System.IO.File.Exists(Path.Combine(directory.FullName, "Resgrid.sln")))
				directory = directory.Parent;

			directory.Should().NotBeNull("the repository root should be locatable from the test directory");
			return directory!.FullName;
		}

		private static IEnumerable<string> Sources(string root, string path)
		{
			var full = Path.Combine(root, path.Replace('/', Path.DirectorySeparatorChar));
			if (System.IO.File.Exists(full)) return new[] { full };
			Directory.Exists(full).Should().BeTrue($"{path} is part of time and pay; if it moved, move the scan with it");
			return Directory.EnumerateFiles(full, "*.*", SearchOption.AllDirectories)
				.Where(f => f.EndsWith(".cs", StringComparison.OrdinalIgnoreCase) || f.EndsWith(".cshtml", StringComparison.OrdinalIgnoreCase));
		}

		// ---------------------------------------------------------------- (a) no component math in time and pay

		[Test]
		public void Time_and_pay_never_references_pay_components_employer_or_loaded_cost_or_the_component_calculator()
		{
			var root = RepositoryRoot();
			var files = Scanned.SelectMany(path => Sources(root, path)).Distinct(StringComparer.OrdinalIgnoreCase).ToList();
			files.Should().HaveCountGreaterThan(20, "the scan has to reach the time and pay sources to guard them");

			var hits = new List<string>();
			foreach (var file in files)
			{
				var lines = System.IO.File.ReadAllLines(file);
				for (var index = 0; index < lines.Length; index++)
					foreach (Match match in Forbidden.Matches(lines[index]))
						hits.Add($"{Path.GetRelativePath(root, file)}:{index + 1}: {match.Value}");
			}

			hits.Should().BeEmpty("time and pay sends hours and rates; pay components, employer and loaded costs are the payroll system's to calculate " +
				"(only FieldCostCalculator.HourlyRate, the base rate, may be used)");
		}

		[Test]
		public void No_time_and_pay_contract_has_a_gross_pay_component_employer_loaded_or_net_pay_member()
		{
			var removed = new[] { "GrossPay", "PremiumPay", "PayComponents", "EmployerCost", "LoadedCost", "NetPay", "LoadFactor" };
			var members = typeof(WorkforceTimecardMoney).Assembly.GetTypes()
				.Where(t => t.Namespace == typeof(WorkforceTimecardMoney).Namespace)
				.SelectMany(t => t.GetProperties().Select(p => $"{t.Name}.{p.Name}"))
				.ToList();

			members.Should().Contain("WorkforceTimecardMoney.EstimatedLaborCost").And.Contain("WorkforceLaborCostRow.EstimatedPremiumCost");
			members.Where(m => removed.Any(r => m.EndsWith("." + r, StringComparison.Ordinal))).Should().BeEmpty();
			typeof(PayrollExportRow).GetProperty("Amount").Should().BeNull("a payroll row carries hours, units and rates, never an amount");
		}

		// ---------------------------------------------------------------- (b) the export has no amount

		private static PayrollExportLayout SavedWithAnAmountColumn(PayrollExportFormats format = PayrollExportFormats.Csv) => new PayrollExportLayout
		{
			Format = format, Grouping = PayrollExportGroupings.PerLine, IncludeAmounts = true,
			Columns = new List<PayrollExportColumn>
			{
				new PayrollExportColumn { Header = "Code", Field = PayrollExportFields.PayCode },
				new PayrollExportColumn { Header = "Hours", Field = PayrollExportFields.Hours },
				new PayrollExportColumn { Header = "Rate", Field = PayrollExportFields.Rate },
				new PayrollExportColumn { Header = "Amount", Field = PayrollExportFields.LegacyAmount }
			}
		};

		private static List<PayrollExportRow> OvertimeRow() => new List<PayrollExportRow>
		{
			new PayrollExportRow { EmployeeId = "E1", PayCode = "OT", Hours = 2m, Rate = 45m }
		};

		[Test]
		public void The_export_fields_have_no_amount_and_a_saved_amount_column_is_refused()
		{
			PayrollExportFields.All.Should().NotContain(PayrollExportFields.LegacyAmount)
				.And.NotContain(f => f.IndexOf("amount", StringComparison.OrdinalIgnoreCase) >= 0, "a layout may pick hours, units and rates, never an amount");
			PayrollExportFields.Money.Should().BeEquivalentTo(new[] { PayrollExportFields.Rate }, "Include rates adds the rate, nothing else");

			PayrollExportFormatter.Validate(SavedWithAnAmountColumn()).Should().Contain("export_amount_removed");
			foreach (var key in PayrollExportPresets.All)
				PayrollExportLayout.From(PayrollExportPresets.Create(key, "Payroll")).Columns.Should().NotContain(c => c.Field == PayrollExportFields.LegacyAmount, key);
		}

		[Test]
		public void A_saved_amount_column_is_written_empty()
		{
			var layout = SavedWithAnAmountColumn();
			PayrollExportFormatter.HasAmountColumn(layout).Should().BeTrue();

			PayrollExportFormatter.Render(layout, OvertimeRow()).Should().Be("Code,Hours,Rate,Amount\r\nOT,2.00,45.00,\r\n");
			layout.IncludeAmounts = false;
			PayrollExportFormatter.Render(layout, OvertimeRow()).Should().Be("Code,Hours,Amount\r\nOT,2.00,\r\n", "the column keeps the file's shape, empty");

			var workbook = PayrollExportFormatter.RenderFile(SavedWithAnAmountColumn(PayrollExportFormats.Xlsx), OvertimeRow());
			using var zip = new System.IO.Compression.ZipArchive(new MemoryStream(workbook), System.IO.Compression.ZipArchiveMode.Read);
			string sheet;
			using (var reader = new StreamReader(zip.GetEntry("xl/worksheets/sheet1.xml").Open())) sheet = reader.ReadToEnd();
			sheet.Should().Contain("<v>2").And.Contain("<v>45").And.NotContain(">90", "the workbook carries no hours × rate");
		}

		// ---------------------------------------------------------------- (d) money stored before the rule

		private const string StoredBeforeTheRule =
			"{\"Currency\":\"USD\",\"BaseRate\":25.0,\"RateSource\":\"member\",\"GrossPay\":812.5,\"PayComponents\":40.0,\"EmployerCost\":60.0,\"LoadedCost\":912.5," +
			"\"NeedsReview\":true,\"ReviewReasons\":[\"NoRate\"]}";

		[Test]
		public void Money_stored_before_the_rule_loads_with_the_estimate_read_from_GrossPay_and_never_writes_the_old_keys()
		{
			var money = JsonConvert.DeserializeObject<WorkforceTimecardMoney>(StoredBeforeTheRule);

			money.EstimatedLaborCost.Should().Be(812.5m, "the estimate was stored as GrossPay");
			money.BaseRate.Should().Be(25m);
			money.Currency.Should().Be("USD");
			money.NeedsReview.Should().BeTrue();
			money.ReviewReasons.Should().Equal("NoRate");

			var written = JObject.Parse(JsonConvert.SerializeObject(money));
			written.Properties().Select(p => p.Name).Should().Contain("EstimatedLaborCost")
				.And.NotContain(new[] { "GrossPay", "PayComponents", "EmployerCost", "LoadedCost", "LegacyEstimatedLaborCost" });
			written["EstimatedLaborCost"].Value<decimal>().Should().Be(812.5m);
		}

		[Test]
		public void Both_estimate_keys_load_and_a_loaded_cost_is_never_read_as_the_estimate()
		{
			JsonConvert.DeserializeObject<WorkforceTimecardMoney>("{\"EstimatedLaborCost\":10.5}").EstimatedLaborCost.Should().Be(10.5m);
			JsonConvert.DeserializeObject<WorkforceTimecardMoney>("{\"GrossPay\":7.25}").EstimatedLaborCost.Should().Be(7.25m);
			JsonConvert.DeserializeObject<WorkforceTimecardMoney>("{\"LoadedCost\":99.0}").EstimatedLaborCost.Should().Be(0m, "a loaded cost is never read as the estimate");
		}
	}

	/// <summary>Hours and rate only (owner rule 2026-12-08) through the service, on the round 2 harness (same fixture, partial class).</summary>
	public partial class WorkforcePayRound2FixTests
	{
		/// <summary>A profile with everything the old component math priced: an hourly EMS component paid on overtime hours, a 35 % employer
		/// burden and its own overtime multiplier. None of it may reach the estimate.</summary>
		private static EmployeeCompensationProfile WithComponents(decimal rate)
		{
			var profile = Profile(rate);
			profile.RateMultipliersJson = "{\"Overtime\":3}";
			profile.PayComponents = new List<EmployeePayComponent>
			{
				new EmployeePayComponent
				{
					EmployeePayComponentId = "ems", Category = (int)PayComponentCategories.Ems, Basis = (int)PayComponentBases.PerHour, AmountValue = 4m,
					PaidForEachOvertimeHour = true, Name = "EMS"
				}
			};
			profile.CostComponents = new List<EmployeeCostComponent>
			{
				new EmployeeCostComponent
				{
					EmployeeCostComponentId = "burden", Category = (int)CostComponentCategories.EmployerPayrollTax, Basis = (int)CostComponentBases.PercentOfEligiblePay,
					RateAmountValue = 35m, Name = "Burden"
				}
			};
			return profile;
		}

		[Test]
		public async Task HoursAndRateOnly_ALinesEstimate_IsHoursTimesBaseRateTimesThePayCodeMultiplier_EvenWithComponentsOnTheProfile()
		{
			Seed();
			var profile = WithComponents(20m);
			_rate = (user, asOf) => Comp(profile);
			var card = await MemberCardAsync(Mon.AddDays(1));

			var view = await Service().SaveEntryAsync(As(Admin), card.Id, new WorkforceTimeEntryInput
			{
				WorkDate = Mon.AddDays(1), Hours = 2m, Source = (int)TimeEntrySources.Holdover, PayCodeId = Ot, Note = "Held over"
			});

			var regular = view.Lines.Where(l => l.PayCodeId == Reg).ToList();
			regular.Sum(l => l.Hours).Should().Be(8m);
			regular.Should().OnlyContain(l => l.Rate == 20m);
			regular.Sum(l => l.EstimatedCost).Should().Be(160m, "8 h × 20.00");
			var overtime = view.Lines.Where(l => l.PayCodeId == Ot).ToList();
			overtime.Sum(l => l.Hours).Should().Be(2m);
			overtime.Should().OnlyContain(l => l.Rate == 30m, "the base rate × the pay code's multiplier (1.5), never the profile's own multipliers");
			overtime.Sum(l => l.EstimatedCost).Should().Be(60m, "2 h × 20.00 × 1.5");
			view.Money.EstimatedLaborCost.Should().Be(220m, "hours × rate only: no EMS hourly component and no employer burden");
			view.Money.BaseRate.Should().Be(20m);

			var stored = JObject.Parse(CardOf(Member).Content);
			((JObject)stored["Money"]).Properties().Select(p => p.Name).Should().NotContain(new[] { "GrossPay", "PayComponents", "EmployerCost", "LoadedCost" });
			stored["Money"]["EstimatedLaborCost"].Value<decimal>().Should().Be(220m);
		}

		/// <summary>Timecard content as it was stored before 2026-12-08: the estimate named GrossPay, with component, employer and loaded totals.</summary>
		private const string ContentBeforeTheRule =
			"{\"Money\":{\"Currency\":\"USD\",\"BaseRate\":20.0,\"GrossPay\":160.0,\"PayComponents\":32.0,\"EmployerCost\":67.2,\"LoadedCost\":259.2," +
			"\"NeedsReview\":false,\"ReviewReasons\":[]},\"Lines\":[{\"Index\":0,\"Rate\":20.0,\"Amount\":160.0}]}";

		private async Task<WorkforceTimecard> LockedCardPricedBeforeTheRuleAsync()
		{
			Seed();
			var card = await MemberCardAsync(Mon.AddDays(1));
			await Service().ApproveTimecardAsync(As(Admin), card.Id, 0);
			(await Service().LockPeriodAsync(As(Admin), Cal1, Mon)).Should().Be(1);
			CardOf(Member).Content = ContentBeforeTheRule;
			return card;
		}

		[Test]
		public async Task HoursAndRateOnly_ACardPricedBeforeTheRule_ShowsItsEstimate_OnTheCardTheBoardAndTheReport()
		{
			var card = await LockedCardPricedBeforeTheRuleAsync();

			var detail = await Service().GetTimecardAsync(As(Admin), card.Id);
			detail.Money.EstimatedLaborCost.Should().Be(160m, "read from the stored GrossPay");
			detail.Lines.Should().ContainSingle().Which.EstimatedCost.Should().Be(160m);

			var board = await Service().GetBoardAsync(As(Admin), Cal1, Mon);
			board.MoneyVisible.Should().BeTrue();
			board.Rows.Single(r => r.UserId == Member).EstimatedLaborCost.Should().Be(160m);

			var report = await Service().GetLaborCostReportAsync(As(Admin), Mon, Mon.AddDays(6), "member");
			report.CostsIncluded.Should().BeTrue();
			report.Totals.EstimatedLaborCost.Should().Be(160m, "the line estimates, never loaded with the stored component or employer totals");
			report.Totals.EstimatedPremiumCost.Should().Be(0m);
		}

		[Test]
		public async Task HoursAndRateOnly_AProfileSavedWithAnAmountColumn_ExportsItEmpty_AndThePreviewWarns()
		{
			await LockedCardPricedBeforeTheRuleAsync();
			Add(new WorkforcePayrollExportProfile
			{
				Id = "legacy", Name = "Saved with an amount column", Format = (int)PayrollExportFormats.Csv, Grouping = (int)PayrollExportGroupings.PerLine, IncludeAmounts = true,
				ColumnsJson = JsonConvert.SerializeObject(new[]
				{
					new PayrollExportColumn { Header = "Code", Field = PayrollExportFields.PayCode }, new PayrollExportColumn { Header = "Hours", Field = PayrollExportFields.Hours },
					new PayrollExportColumn { Header = "Rate", Field = PayrollExportFields.Rate }, new PayrollExportColumn { Header = "Amount", Field = "amount" }
				})
			});

			var preview = await Service().PreviewExportAsync(As(Admin), "legacy", Cal1, Mon);

			preview.Warnings.Should().Contain(WorkforcePayService.AmountColumnEmptyWarning);
			preview.SampleText.Split(new[] { "\r\n" }, StringSplitOptions.RemoveEmptyEntries).Should().Equal("Code,Hours,Rate,Amount", "REG,8.00,20.00,");
		}
	}
}

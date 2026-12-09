using System;
using System.Collections.Generic;
using System.Linq;
using FluentAssertions;
using NUnit.Framework;
using Resgrid.Model.WorkforcePay;

namespace Resgrid.Tests.WorkforcePay
{
	/// <summary>
	/// PR #602 review fix CR073 (fork E1): a payroll file that writes a rate keeps lines at different rates on their own rows (a mid-period raise
	/// is two rows, never one row with a blank rate); lines at the same rate still combine, and a layout without a rate groups as before. A rate
	/// cell that still takes lines at different rates (one row per member) is flagged for the preview's warning. The file carries hours and rates
	/// only, never an amount.
	/// </summary>
	[TestFixture]
	public class PayrollExportFormatterPr602E1Tests
	{
		private static readonly DateTime Start = new DateTime(2026, 11, 22);

		private static PayrollExportRow Row(string code, decimal hours, decimal? rate, int day = 0) => new PayrollExportRow
		{
			EmployeeId = "E100", FirstName = "Bo", LastName = "Adams", TimecardId = "tc1", PeriodStart = Start, PeriodEnd = Start.AddDays(13), WorkDate = Start.AddDays(day),
			PayCode = code, PayCodeName = code, Hours = hours, Rate = rate
		};

		/// <summary>8 h and 2 h of REG at 30.00, then 4 h of REG at 32.00 after a raise, and 6 h of OT at 45.00.</summary>
		private static List<PayrollExportRow> Raise() => new List<PayrollExportRow>
		{
			Row("REG", 8m, 30m, 0), Row("REG", 2m, 30m, 0), Row("REG", 4m, 32m, 0), Row("OT", 6m, 45m, 1)
		};

		private static PayrollExportColumn Col(string header, string field, params string[] codes) =>
			new PayrollExportColumn { Header = header, Field = field, PayCodes = codes.Length == 0 ? null : codes.ToList() };

		private static PayrollExportLayout Layout(PayrollExportGroupings grouping, bool includeRates, params PayrollExportColumn[] columns) => new PayrollExportLayout
		{
			Format = PayrollExportFormats.Csv, Grouping = grouping, IncludeAmounts = includeRates, Columns = columns.ToList()
		};

		private static IEnumerable<string> Lines(string file) => file.Split("\r\n", StringSplitOptions.RemoveEmptyEntries).Skip(1);

		[TestCase(PayrollExportGroupings.PerPeriod)]
		[TestCase(PayrollExportGroupings.PerDay)]
		public void E1_ALayoutWithARate_KeepsEachRateOnItsOwnRow(PayrollExportGroupings grouping)
		{
			var layout = Layout(grouping, true, Col("Employee", PayrollExportFields.EmployeeId), Col("Code", PayrollExportFields.PayCode),
				Col("Hours", PayrollExportFields.Hours), Col("Rate", PayrollExportFields.Rate));

			Lines(PayrollExportFormatter.Render(layout, Raise())).Should().BeEquivalentTo("E100,REG,10.00,30.00", "E100,REG,4.00,32.00", "E100,OT,6.00,45.00");
			PayrollExportFormatter.Group(Raise(), layout).Should().HaveCount(3, "the preview's counts follow the file");
			PayrollExportFormatter.MergesRates(layout, Raise()).Should().BeFalse();
		}

		[Test]
		public void E1_ALayoutWithoutARate_GroupsAsBefore()
		{
			var hoursOnly = Layout(PayrollExportGroupings.PerPeriod, false, Col("Employee", PayrollExportFields.EmployeeId), Col("Code", PayrollExportFields.PayCode),
				Col("Hours", PayrollExportFields.Hours), Col("Rate", PayrollExportFields.Rate));
			var noRateColumn = Layout(PayrollExportGroupings.PerPeriod, true, Col("Employee", PayrollExportFields.EmployeeId), Col("Code", PayrollExportFields.PayCode),
				Col("Hours", PayrollExportFields.Hours));

			Lines(PayrollExportFormatter.Render(hoursOnly, Raise())).Should().BeEquivalentTo("E100,REG,14.00", "E100,OT,6.00");
			Lines(PayrollExportFormatter.Render(noRateColumn, Raise())).Should().BeEquivalentTo("E100,REG,14.00", "E100,OT,6.00");
			PayrollExportFormatter.Group(Raise(), hoursOnly).Should().HaveCount(2);
			PayrollExportFormatter.Group(Raise(), PayrollExportGroupings.PerPeriod).Should().HaveCount(2, "the grouping-only overload is unchanged");
			PayrollExportFormatter.MergesRates(hoursOnly, Raise()).Should().BeFalse("a file without rates has no rate cell to merge");
		}

		[Test]
		public void E1_OneRowPerMember_ARateCellAcrossTwoRatesIsBlank_AndFlagged()
		{
			var layout = Layout(PayrollExportGroupings.PerMember, true, Col("Employee", PayrollExportFields.EmployeeId), Col("Regular", PayrollExportFields.Hours, "REG"),
				Col("Regular rate", PayrollExportFields.Rate, "REG"), Col("Overtime rate", PayrollExportFields.Rate, "OT"));

			Lines(PayrollExportFormatter.Render(layout, Raise())).Should().Equal("E100,14.00,,45.00");
			PayrollExportFormatter.MergesRates(layout, Raise()).Should().BeTrue("the regular rate cell takes 30.00 and 32.00");

			var oneRate = Raise().Where(r => r.Rate != 32m).ToList();
			Lines(PayrollExportFormatter.Render(layout, oneRate)).Should().Equal("E100,10.00,30.00,45.00");
			PayrollExportFormatter.MergesRates(layout, oneRate).Should().BeFalse();

			var acrossCodes = Layout(PayrollExportGroupings.PerMember, true, Col("Employee", PayrollExportFields.EmployeeId), Col("Rate", PayrollExportFields.Rate));
			PayrollExportFormatter.MergesRates(acrossCodes, oneRate).Should().BeTrue("one rate column across REG at 30.00 and OT at 45.00");
		}
	}
}

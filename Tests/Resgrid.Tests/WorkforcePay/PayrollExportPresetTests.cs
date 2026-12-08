using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Xml.Linq;
using FluentAssertions;
using NUnit.Framework;
using Resgrid.Model.WorkforcePay;

namespace Resgrid.Tests.WorkforcePay
{
	/// <summary>
	/// Every export preset's file: header, column order and rows for one month of two members (Adams: regular on one day in two lines,
	/// overtime, double time and leave; Baker: regular). The provider layouts follow published import specifications (sources in
	/// <see cref="PayrollExportPresets.SourceUrl"/>); these tests pin the layouts so a change to one is deliberate.
	/// </summary>
	[TestFixture]
	public class PayrollExportPresetTests
	{
		private static readonly DateTime Start = new DateTime(2026, 11, 1);
		private static readonly DateTime End = new DateTime(2026, 11, 30);

		private static PayrollExportRow Adams(int day, string code, string name, decimal hours, decimal rate) => new PayrollExportRow
		{
			EmployeeId = "100", FirstName = "Ana", LastName = "Adams", Email = "ana@example.test", CostCenter = "200", Group = "Station 1", TimecardId = "tc1",
			PeriodStart = Start, PeriodEnd = End, WorkDate = Start.AddDays(day - 1), PayCode = code, PayCodeName = name, Hours = hours, Rate = rate
		};

		private static List<PayrollExportRow> Rows() => new List<PayrollExportRow>
		{
			new PayrollExportRow
			{
				EmployeeId = "47", FirstName = "Bo", LastName = "Baker", Group = "Station 2", TimecardId = "tc2", PeriodStart = Start, PeriodEnd = End, WorkDate = Start.AddDays(1),
				PayCode = "REG", PayCodeName = "Regular", Hours = 16m, Rate = 25m
			},
			Adams(2, "REG", "Regular", 8m, 30m), Adams(2, "REG", "Regular", 4m, 30m), Adams(3, "OT", "Overtime", 6m, 45m), Adams(4, "DT", "Double time", 2m, 60m),
			Adams(5, "LV", "Paid leave", 12m, 30m)
		};

		private static string Render(string key)
		{
			var layout = PayrollExportLayout.From(PayrollExportPresets.Create(key, "Payroll"));
			PayrollExportFormatter.Validate(layout).Should().BeEmpty(key);
			return PayrollExportFormatter.Render(layout, Rows());
		}

		private static string Lines(params string[] lines) => string.Concat(lines.Select(l => l + "\r\n"));

		// ---------------------------------------------------------------- generic layouts

		[Test]
		public void EarningsPerPeriodCsv_WritesCodeNameHoursAndRate_NeverAnAmount()
		{
			// Owner rule 2026-12-08: the file carries hours at the rate; the payroll system calculates the amount.
			var profile = PayrollExportPresets.Create(PayrollExportPresets.EarningsPerPeriodCsv, "Payroll");
			profile.IncludeAmounts.Should().BeTrue("Include rates");
			PayrollExportLayout.From(profile).Columns.Should().NotContain(c => c.Field == PayrollExportFields.LegacyAmount);
			Render(PayrollExportPresets.EarningsPerPeriodCsv).Should().Be(Lines(
				"Employee ID,Last Name,First Name,Period Start,Period End,Earning Code,Earning Name,Hours,Rate",
				"100,Adams,Ana,2026-11-01,2026-11-30,DT,Double time,2.00,60.00",
				"100,Adams,Ana,2026-11-01,2026-11-30,LV,Paid leave,12.00,30.00",
				"100,Adams,Ana,2026-11-01,2026-11-30,OT,Overtime,6.00,45.00",
				"100,Adams,Ana,2026-11-01,2026-11-30,REG,Regular,12.00,30.00",
				"47,Baker,Bo,2026-11-01,2026-11-30,REG,Regular,16.00,25.00"));
		}

		[Test]
		public void TimesheetPerDayTsv_WritesOneTabSeparatedRowPerDayAndCode()
		{
			Render(PayrollExportPresets.TimesheetPerDayTsv).Should().Be(Lines(
				"Employee ID\tEmployee Name\tWork Date\tEarning Code\tHours\tCost Center\tGroup",
				"100\tAna Adams\t2026-11-02\tREG\t12.00\t200\tStation 1",
				"100\tAna Adams\t2026-11-03\tOT\t6.00\t200\tStation 1",
				"100\tAna Adams\t2026-11-04\tDT\t2.00\t200\tStation 1",
				"100\tAna Adams\t2026-11-05\tLV\t12.00\t200\tStation 1",
				"47\tBo Baker\t2026-11-02\tREG\t16.00\t\tStation 2"));
		}

		[Test]
		public void HoursByCodePerMemberCsv_PutsTheStandardCodesInTheirColumnsAndTheRestInOther()
		{
			Render(PayrollExportPresets.HoursByCodePerMemberCsv).Should().Be(Lines(
				"Employee ID,Last Name,First Name,Period Start,Period End,Regular Hours,Overtime Hours,Double Time Hours,Other Hours,Total Hours",
				"100,Adams,Ana,2026-11-01,2026-11-30,12.00,6.00,2.00,12.00,32.00",
				"47,Baker,Bo,2026-11-01,2026-11-30,16.00,,,,16.00"));
		}

		[Test]
		public void SemicolonPerPeriod_UsesDecimalCommaAndDayMonthYear()
		{
			Render(PayrollExportPresets.SemicolonPerPeriod).Should().Be(Lines(
				"Employee ID;Last Name;First Name;Period Start;Period End;Pay Code;Hours;Cost Center",
				"100;Adams;Ana;01.11.2026;30.11.2026;DT;2,00;200",
				"100;Adams;Ana;01.11.2026;30.11.2026;LV;12,00;200",
				"100;Adams;Ana;01.11.2026;30.11.2026;OT;6,00;200",
				"100;Adams;Ana;01.11.2026;30.11.2026;REG;12,00;200",
				"47;Baker;Bo;01.11.2026;30.11.2026;REG;16,00;"));
		}

		// ---------------------------------------------------------------- provider layouts

		[Test]
		public void AdpRunTimeSheet_VersionRowTitlesAndElevenFields()
		{
			Render(PayrollExportPresets.AdpRunTimeSheet).Should().Be(Lines(
				"##GENERIC## V1.0",
				"Company Code,Pay Frequency,Pay Period Start Date,Pay Period End Date,Employee ID,Earnings Code,Pay Hours,Dollars,Separate Check,Worked In Dept,Rate Code",
				"SET-ME,SET-ME,11/01/2026,11/30/2026,100,DT,2.00,,0,,BASE",
				"SET-ME,SET-ME,11/01/2026,11/30/2026,100,LV,12.00,,0,,BASE",
				"SET-ME,SET-ME,11/01/2026,11/30/2026,100,OT,6.00,,0,,BASE",
				"SET-ME,SET-ME,11/01/2026,11/30/2026,100,REG,12.00,,0,,BASE",
				"SET-ME,SET-ME,11/01/2026,11/30/2026,47,REG,16.00,,0,,BASE"));
		}

		[Test]
		public void AdpWorkforceNowPaydata_RegularAndOvertimeColumnsThenHours3()
		{
			Render(PayrollExportPresets.AdpWorkforceNowPaydata).Should().Be(Lines(
				"Co Code,Batch ID,File #,Reg Hours,O/T Hours,Hours 3 Code,Hours 3 Amount",
				"SET-ME,RESGRID,100,,,DT,2.00",
				"SET-ME,RESGRID,100,,,LV,12.00",
				"SET-ME,RESGRID,100,,6.00,,",
				"SET-ME,RESGRID,100,12.00,,,",
				"SET-ME,RESGRID,47,16.00,,,"));
		}

		[Test]
		public void PaychexFlexSpi_SixteenFieldsInOrder()
		{
			var text = Render(PayrollExportPresets.PaychexFlexSpi);
			var lines = text.Split(new[] { "\r\n" }, StringSplitOptions.RemoveEmptyEntries);
			lines[0].Should().Be("CLIENT ID,WORKER ID,ORG,JOB NUMBER,PAY COMPONENT,RATE,RATE NUMBER,HOURS,UNITS,LINE DATE,AMOUNT,CHECK SEQ NUMBER,OVERRIDE STATE,OVERRIDE LOCAL,OVERRIDE LOCAL JURISDICTION,LABOR ASSIGNMENT");
			lines[1].Should().Be("SET-ME,100,,,DT,,,2.00,,,,,,,,");
			lines.Last().Should().Be("SET-ME,47,,,REG,,,16.00,,,,,,,,");
			lines.Skip(1).Should().OnlyContain(l => l.Count(c => c == ',') == 15);
		}

		[Test]
		public void BrightPayUkHourly_OneRowPerEmployeeWithTheTemplateHeadings()
		{
			Render(PayrollExportPresets.BrightPayUkHourly).Should().Be(Lines(
				"Employee first name,Employee surname,Employee works number,Payment 1 - Number of normal hours,Payment 1 - Number of time and a half hours,Payment 1 - Number of double time hours",
				"Ana,Adams,100,12.00,6.00,2.00",
				"Bo,Baker,47,16.00,,"));

			// Leave has no BrightPay column in this layout: the preview warns before the batch is written.
			var layout = PayrollExportLayout.From(PayrollExportPresets.Create(PayrollExportPresets.BrightPayUkHourly, "Payroll"));
			PayrollExportFormatter.UncoveredPayCodes(layout, Rows()).Should().Equal("LV");
		}

		[Test]
		public void StaffologyPayments_OnePaymentPerRowWithExactFieldNames()
		{
			Render(PayrollExportPresets.StaffologyPayments).Should().Be(Lines(
				"Payroll Code,Employee Name,Pay Code,Hours",
				"100,Ana Adams,DT,2.00",
				"100,Ana Adams,LV,12.00",
				"100,Ana Adams,OT,6.00",
				"100,Ana Adams,REG,12.00",
				"47,Bo Baker,REG,16.00"));
		}

		[Test]
		public void IrisClockIn_NoHeaderInEmployeeCodeOrderWithTwoDecimals()
		{
			// Employee code order is numeric (47 before 100), not the default name order (Adams before Baker).
			Render(PayrollExportPresets.IrisClockIn).Should().Be(Lines(
				"47,REG,16.00",
				"100,DT,2.00",
				"100,LV,12.00",
				"100,OT,6.00",
				"100,REG,12.00"));
		}

		[Test]
		public void DatevLodas_HeaderBlockThenStandardMovementRecords()
		{
			Render(PayrollExportPresets.DatevLodas).Should().Be(Lines(
				"[Allgemein]",
				"Ziel=LODAS",
				"Version_SST=1.0",
				"BeraterNr=SET-ME",
				"MandantenNr=SET-ME",
				"Datumsformat=TT.MM.JJJJ",
				"",
				"[Satzbeschreibung]",
				"21;u_lod_bwd_buchung_standard;pnr#bwd;abrechnung_zeitraum#bwd;bs_wert_butab#bwd;bs_nr#bwd;la_eigene#bwd;",
				"",
				"[Bewegungsdaten]",
				"21;100;01.11.2026;2,00;1;DT;",
				"21;100;01.11.2026;12,00;1;LV;",
				"21;100;01.11.2026;6,00;1;OT;",
				"21;100;01.11.2026;12,00;1;REG;",
				"21;47;01.11.2026;16,00;1;REG;"));
		}

		[Test]
		public void LexwareLohnGehalt_FieldNamesTheImportMapsOnItsOwn()
		{
			Render(PayrollExportPresets.LexwareLohnGehalt).Should().Be(Lines(
				"Jahr;Monat;Personalnummer;Lohnartnummer;Wert",
				"2026;11;100;DT;2,00",
				"2026;11;100;LV;12,00",
				"2026;11;100;OT;6,00",
				"2026;11;100;REG;12,00",
				"2026;11;47;REG;16,00"));
		}

		[Test]
		public void LoketVariabeleGegevens_OneRowPerEmployeeWithComponentColumns()
		{
			Render(PayrollExportPresets.LoketVariabeleGegevens).Should().Be(Lines(
				"aanslnr;persnr;ploeg;SET-ME-REG;SET-ME-OT",
				"SET-ME;100;1;12,00;6,00",
				"SET-ME;47;1;16,00;"));
		}

		// ---------------------------------------------------------------- catalog guards

		[Test]
		public void ProviderLayouts_CiteAPublicSource_AndGenericOnesDoNot()
		{
			var providers = new[]
			{
				PayrollExportPresets.AdpRunTimeSheet, PayrollExportPresets.AdpWorkforceNowPaydata, PayrollExportPresets.PaychexFlexSpi, PayrollExportPresets.BrightPayUkHourly,
				PayrollExportPresets.StaffologyPayments, PayrollExportPresets.IrisClockIn, PayrollExportPresets.DatevLodas, PayrollExportPresets.LexwareLohnGehalt,
				PayrollExportPresets.LoketVariabeleGegevens
			};
			foreach (var key in PayrollExportPresets.All)
			{
				var url = PayrollExportPresets.SourceUrl(key);
				if (providers.Contains(key)) url.Should().StartWith("https://", key);
				else url.Should().BeNull(key);
			}
			PayrollExportPresets.All.Should().OnlyHaveUniqueItems();
			PayrollExportPresets.SourceUrl(null).Should().BeNull();
		}

		[Test]
		public void EveryPreset_HasALabel_AndProviderLabelsSayToVerify()
		{
			var directory = new DirectoryInfo(TestContext.CurrentContext.TestDirectory);
			while (directory != null && !File.Exists(Path.Combine(directory.FullName, "Resgrid.sln"))) directory = directory.Parent;
			directory.Should().NotBeNull();
			var english = XDocument.Load(Path.Combine(directory!.FullName, "Core", "Resgrid.Localization", "Areas", "User", "TimePay", "TimePay.en.resx")).Root!.Elements("data")
				.ToDictionary(d => (string)d.Attribute("name"), d => (string)d.Element("value"));

			foreach (var key in PayrollExportPresets.All)
			{
				english.Should().ContainKey("ExportPreset_" + key.Replace('-', '_'));
				var label = english["ExportPreset_" + key.Replace('-', '_')];
				if (PayrollExportPresets.IsProviderLayout(key)) label.Should().EndWith("import layout (verify against your provider)", key);
				// Resgrid exports to payroll; it never claims a file is compliant, certified or guaranteed.
				label.Should().NotContainAny("compliant", "certified", "guarantee");
			}
			english.Should().ContainKey("Warning_pay_codes_not_in_layout");
			english.Should().ContainKeys("FormatSemicolon", "FormatPipe", "GroupingPerMember");
		}

		[Test]
		public void QuickStartFallback_UnknownKeyIsCsvPerDay()
		{
			PayrollExportPresets.Create("no-such-layout", "Payroll").PresetKey.Should().Be(PayrollExportPresets.CsvPerDay);
		}
	}
}

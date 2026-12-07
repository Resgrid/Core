using System;
using System.Collections.Generic;
using System.Linq;
using FluentAssertions;
using Newtonsoft.Json.Linq;
using NUnit.Framework;
using Resgrid.Model.WorkforcePay;

namespace Resgrid.Tests.WorkforcePay
{
	/// <summary>
	/// The layout options payroll import specifications need beyond plain columns: pay code columns (regular and overtime hours in their own
	/// columns, "any other earning" code and hours), one row per member, per-column decimals, date format and decimal comma, always-quoted
	/// columns and the semicolon and pipe delimiters.
	/// </summary>
	[TestFixture]
	public class PayrollExportLayoutTests
	{
		private static readonly DateTime Start = new DateTime(2026, 11, 22);
		private static readonly DateTime End = new DateTime(2026, 12, 5);

		internal static List<PayrollExportRow> Rows() => new List<PayrollExportRow>
		{
			new PayrollExportRow { EmployeeId = "E200", FirstName = "Ana", LastName = "Zeller", TimecardId = "tc2", PeriodStart = Start, PeriodEnd = End, WorkDate = Start.AddDays(1), PayCode = "REG", PayCodeName = "Regular", Hours = 12m, CostCenter = "St 2" },
			new PayrollExportRow { EmployeeId = "E100", FirstName = "Bo", LastName = "Adams; Jr.", TimecardId = "tc1", PeriodStart = Start, PeriodEnd = End, WorkDate = Start, PayCode = "REG", PayCodeName = "Regular", Hours = 8m, CostCenter = "St 1", Rate = 30m, Amount = 240m },
			new PayrollExportRow { EmployeeId = "E100", FirstName = "Bo", LastName = "Adams; Jr.", TimecardId = "tc1", PeriodStart = Start, PeriodEnd = End, WorkDate = Start, PayCode = "REG", PayCodeName = "Regular", Hours = 4.125m, CostCenter = "St 1", Rate = 30m, Amount = 123.75m },
			new PayrollExportRow { EmployeeId = "E100", FirstName = "Bo", LastName = "Adams; Jr.", TimecardId = "tc1", PeriodStart = Start, PeriodEnd = End, WorkDate = Start.AddDays(3), PayCode = "OT", PayCodeName = "Overtime", Hours = 6m, CostCenter = "St 1", Rate = 45m, Amount = 270m },
			new PayrollExportRow { EmployeeId = "E100", FirstName = "Bo", LastName = "Adams; Jr.", TimecardId = "tc1", PeriodStart = Start, PeriodEnd = End, WorkDate = Start.AddDays(5), PayCode = "lv", PayCodeName = "Paid leave", Hours = 12m, CostCenter = "St 1", Rate = 30m, Amount = 360m }
		};

		private static PayrollExportColumn Col(string header, string field, string[] codes = null, string[] except = null) =>
			new PayrollExportColumn { Header = header, Field = field, PayCodes = codes?.ToList(), ExceptPayCodes = except?.ToList() };

		[Test]
		public void PayCodeColumns_SplitRegularOvertimeAndOtherEarnings()
		{
			var layout = new PayrollExportLayout
			{
				Format = PayrollExportFormats.Csv, Grouping = PayrollExportGroupings.PerPeriod,
				Columns = new List<PayrollExportColumn>
				{
					Col("Employee ID", PayrollExportFields.EmployeeId), Col("Reg Hours", PayrollExportFields.Hours, new[] { "REG" }), Col("O/T Hours", PayrollExportFields.Hours, new[] { "OT" }),
					Col("Hours 3 Code", PayrollExportFields.PayCode, except: new[] { "reg", "OT" }), Col("Hours 3 Amount", PayrollExportFields.Hours, except: new[] { "REG", "OT" })
				}
			};
			PayrollExportFormatter.Validate(layout).Should().BeEmpty();

			// Pay code matching ignores case ("lv" is other earnings, "reg" excludes REG); rows sort by code, ordinal.
			PayrollExportFormatter.Render(layout, Rows()).Should().Be(
				"Employee ID,Reg Hours,O/T Hours,Hours 3 Code,Hours 3 Amount\r\n" +
				"E100,,6.00,,\r\n" +
				"E100,12.13,,,\r\n" +
				"E100,,,lv,12.00\r\n" +
				"E200,12.00,,,\r\n");
		}

		[Test]
		public void PerMember_PutsEachPayCodeInItsColumnOnOneRow()
		{
			var layout = new PayrollExportLayout
			{
				Format = PayrollExportFormats.Csv, Grouping = PayrollExportGroupings.PerMember, IncludeAmounts = true,
				Columns = new List<PayrollExportColumn>
				{
					Col("Employee", PayrollExportFields.EmployeeId), Col("Regular", PayrollExportFields.Hours, new[] { "REG" }), Col("Overtime", PayrollExportFields.Hours, new[] { "OT" }),
					Col("Other", PayrollExportFields.Hours, except: new[] { "REG", "OT" }), Col("Regular rate", PayrollExportFields.Rate, new[] { "REG" }),
					Col("Total hours", PayrollExportFields.Hours), Col("Gross", PayrollExportFields.Amount)
				}
			};
			PayrollExportFormatter.Validate(layout).Should().BeEmpty();

			PayrollExportFormatter.Render(layout, Rows()).Should().Be(
				"Employee,Regular,Overtime,Other,Regular rate,Total hours,Gross\r\n" +
				"E100,12.13,6.00,12.00,30.00,30.13,993.75\r\n" +
				"E200,12.00,,,,12.00,\r\n");

			// The preview's counts follow the file: one row per member.
			var grouped = PayrollExportFormatter.Group(Rows(), PayrollExportGroupings.PerMember);
			grouped.Should().HaveCount(2);
			grouped.Sum(r => r.Hours).Should().Be(42.125m);
		}

		[Test]
		public void PerMember_RefusesSingleCodeFields()
		{
			var layout = new PayrollExportLayout
			{
				Format = PayrollExportFormats.Csv, Grouping = PayrollExportGroupings.PerMember,
				Columns = new List<PayrollExportColumn> { Col("Code", PayrollExportFields.PayCode), Col("Date", PayrollExportFields.WorkDate), Col("Name", PayrollExportFields.PayCodeName) }
			};
			PayrollExportFormatter.Validate(layout).Should().BeEquivalentTo("export_code_per_member");
		}

		[Test]
		public void Semicolon_WithDecimalCommaColumnDateFormatAndQuotedColumn()
		{
			var layout = new PayrollExportLayout
			{
				Format = PayrollExportFormats.Semicolon, Grouping = PayrollExportGroupings.PerPeriod,
				Columns = new List<PayrollExportColumn>
				{
					new PayrollExportColumn { Header = "Personalnummer", Field = PayrollExportFields.EmployeeId, Quote = true },
					new PayrollExportColumn { Header = "Name", Field = PayrollExportFields.LastName },
					new PayrollExportColumn { Header = "Bis", Field = PayrollExportFields.PeriodEnd, DateFormat = "dd.MM.yyyy" },
					new PayrollExportColumn { Header = "Von", Field = PayrollExportFields.PeriodStart },
					new PayrollExportColumn { Header = "Lohnart", Field = PayrollExportFields.PayCode },
					new PayrollExportColumn { Header = "Stunden", Field = PayrollExportFields.Hours, DecimalSeparator = ",", Decimals = 3 }
				}
			};
			PayrollExportFormatter.Validate(layout).Should().BeEmpty();

			var text = PayrollExportFormatter.Render(layout, Rows());
			text.Split(new[] { "\r\n" }, StringSplitOptions.RemoveEmptyEntries).Should().Equal(
				"\"Personalnummer\";Name;Bis;Von;Lohnart;Stunden",
				"\"E100\";\"Adams; Jr.\";05.12.2026;2026-11-22;OT;6,000",
				"\"E100\";\"Adams; Jr.\";05.12.2026;2026-11-22;REG;12,125",
				"\"E100\";\"Adams; Jr.\";05.12.2026;2026-11-22;lv;12,000",
				"\"E200\";Zeller;05.12.2026;2026-11-22;REG;12,000");
			PayrollExportFormatter.ContentType(PayrollExportFormats.Semicolon).Should().Be("text/csv");
			PayrollExportFormatter.Extension(PayrollExportFormats.Semicolon).Should().Be("csv");
		}

		[Test]
		public void Pipe_IsDelimitedText()
		{
			var layout = new PayrollExportLayout
			{
				Format = PayrollExportFormats.Pipe, Grouping = PayrollExportGroupings.PerPeriod, IncludeHeader = false,
				Columns = new List<PayrollExportColumn> { Col("Id", PayrollExportFields.EmployeeId), Col("Code", PayrollExportFields.PayCode), Col("Hours", PayrollExportFields.Hours) }
			};
			PayrollExportFormatter.Render(layout, Rows().Take(1)).Should().Be("E200|REG|12.00\r\n");
			PayrollExportFormatter.Delimiter(PayrollExportFormats.Pipe).Should().Be("|");
			PayrollExportFormatter.Extension(PayrollExportFormats.Pipe).Should().Be("txt");
		}

		[Test]
		public void FixedWidth_DecimalCommaAndColumnDecimals()
		{
			var layout = new PayrollExportLayout
			{
				Format = PayrollExportFormats.FixedWidth, Grouping = PayrollExportGroupings.PerPeriod, IncludeHeader = false,
				Columns = new List<PayrollExportColumn>
				{
					new PayrollExportColumn { Field = PayrollExportFields.EmployeeId, Width = 5 },
					new PayrollExportColumn { Field = PayrollExportFields.Hours, Width = 7, AlignRight = true, PadChar = "0", Decimals = 1, DecimalSeparator = "," }
				}
			};
			PayrollExportFormatter.Render(layout, Rows().Take(1)).Should().Be("E200 00012,0\r\n");
		}

		[Test]
		public void Json_FilteredOutCellsAreNull()
		{
			var layout = new PayrollExportLayout
			{
				Format = PayrollExportFormats.Json, Grouping = PayrollExportGroupings.PerPeriod,
				Columns = new List<PayrollExportColumn> { Col("id", PayrollExportFields.EmployeeId), Col("regular", PayrollExportFields.Hours, new[] { "REG" }), Col("overtime", PayrollExportFields.Hours, new[] { "OT" }) }
			};
			var items = JArray.Parse(PayrollExportFormatter.Render(layout, Rows().Take(1)));
			items[0]["regular"].Value<decimal>().Should().Be(12m);
			items[0]["overtime"].Type.Should().Be(JTokenType.Null);
		}

		[Test]
		public void FileLines_AreWrittenAboveTheHeaderInTheirOrder()
		{
			var layout = new PayrollExportLayout
			{
				Format = PayrollExportFormats.FixedWidth, Grouping = PayrollExportGroupings.PerPeriod,
				Columns = new List<PayrollExportColumn>
				{
					new PayrollExportColumn { Field = PayrollExportFields.FileLine, Constant = "##GENERIC## V1.0" },
					new PayrollExportColumn { Header = "Id", Field = PayrollExportFields.EmployeeId, Width = 5 },
					new PayrollExportColumn { Field = PayrollExportFields.FileLine, Constant = "" },
					new PayrollExportColumn { Header = "Hours", Field = PayrollExportFields.Hours, Width = 6, AlignRight = true }
				}
			};
			// File lines need no width and are not columns.
			PayrollExportFormatter.Validate(layout).Should().BeEmpty();
			PayrollExportFormatter.Render(layout, Rows().Take(1)).Should().Be("##GENERIC## V1.0\r\n\r\nId   Hours \r\nE200  12.00\r\n");

			layout.Format = PayrollExportFormats.Csv;
			PayrollExportFormatter.Render(layout, Rows().Take(1)).Should().Be("##GENERIC## V1.0\r\n\r\nId,Hours\r\nE200,12.00\r\n");

			layout.Format = PayrollExportFormats.Json;
			PayrollExportFormatter.Validate(layout).Should().Contain("export_line_json");

			PayrollExportFormatter.Validate(new PayrollExportLayout
			{
				Format = PayrollExportFormats.Csv, Columns = new List<PayrollExportColumn> { new PayrollExportColumn { Field = PayrollExportFields.FileLine, Constant = "x" } }
			}).Should().Contain("export_columns_required");
		}

		[Test]
		public void Sort_OrdersNumbersAsNumbersBeforeText()
		{
			var rows = new[] { "B7", "10", "9", "A1" }.Select((id, i) => new PayrollExportRow
			{
				EmployeeId = id, LastName = "N" + i, TimecardId = "tc" + i, PeriodStart = Start, PeriodEnd = End, PayCode = "REG", Hours = 1m
			}).ToList();
			var layout = new PayrollExportLayout
			{
				Format = PayrollExportFormats.Csv, Grouping = PayrollExportGroupings.PerPeriod, IncludeHeader = false,
				Columns = new List<PayrollExportColumn> { new PayrollExportColumn { Field = PayrollExportFields.EmployeeId, Sort = 1 } }
			};
			PayrollExportFormatter.Render(layout, rows).Should().Be("9\r\n10\r\nA1\r\nB7\r\n");
		}

		[Test]
		public void UncoveredPayCodes_OnlyWhenEveryValueColumnPicksCodes()
		{
			var picking = new PayrollExportLayout
			{
				Format = PayrollExportFormats.Csv, Grouping = PayrollExportGroupings.PerMember,
				Columns = new List<PayrollExportColumn> { Col("Id", PayrollExportFields.EmployeeId), Col("Regular", PayrollExportFields.Hours, new[] { "REG" }), Col("OT", PayrollExportFields.Hours, new[] { "ot" }) }
			};
			PayrollExportFormatter.UncoveredPayCodes(picking, Rows()).Should().Equal("lv");

			picking.Columns.Add(Col("Total", PayrollExportFields.Hours));
			PayrollExportFormatter.UncoveredPayCodes(picking, Rows()).Should().BeEmpty();

			var plain = new PayrollExportLayout { Format = PayrollExportFormats.Csv, Columns = new List<PayrollExportColumn> { Col("Code", PayrollExportFields.PayCode) } };
			PayrollExportFormatter.UncoveredPayCodes(plain, Rows()).Should().BeEmpty();
		}

		[Test]
		public void Validate_RejectsBadColumnOptions()
		{
			PayrollExportFormatter.Validate(new PayrollExportLayout
			{
				Format = PayrollExportFormats.Csv, Grouping = PayrollExportGroupings.PerLine,
				Columns = new List<PayrollExportColumn>
				{
					new PayrollExportColumn { Field = PayrollExportFields.Hours, Decimals = 9, DecimalSeparator = "x" },
					new PayrollExportColumn { Field = PayrollExportFields.WorkDate, DateFormat = "%" }
				}
			}).Should().BeEquivalentTo("export_decimals_invalid", "export_separator_invalid", "export_date_format_invalid");
		}

		[Test]
		public void Columns_RoundTripTheNewOptionsAndOmitUnsetOnes()
		{
			var json = PayrollExportFormatter.WriteColumns(new[]
			{
				new PayrollExportColumn { Header = "Reg Hours", Field = PayrollExportFields.Hours, PayCodes = new List<string> { "REG" }, Decimals = 2, DecimalSeparator = ",", DateFormat = "MM/dd/yyyy", Quote = true },
				new PayrollExportColumn { Header = "Code", Field = PayrollExportFields.PayCode }
			});
			json.Should().NotContain("\"Quote\":false").And.NotContain("ExceptPayCodes");
			var columns = PayrollExportFormatter.ParseColumns(json);
			columns[0].PayCodes.Should().Equal("REG");
			columns[0].Decimals.Should().Be(2);
			columns[0].DecimalSeparator.Should().Be(",");
			columns[0].DateFormat.Should().Be("MM/dd/yyyy");
			columns[0].Quote.Should().BeTrue();
			columns[1].Quote.Should().BeFalse();
		}
	}
}

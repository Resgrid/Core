using System;
using System.Globalization;
using System.Linq;
using FluentAssertions;
using NUnit.Framework;
using Resgrid.Model;
using Resgrid.Model.DepartmentTasks;
using Resgrid.Services;

namespace Resgrid.Tests.Services
{
	/// <summary>
	/// PR #596 review (CR55): the scheduled "Task completion and overdue" PDF shows the subscriber's number format, as it already shows their dates;
	/// the CSV and Excel data stay invariant.
	/// </summary>
	[TestFixture]
	public sealed class Pr596ForkCTaskReportPdfTests
	{
		private static DepartmentTaskReport Report() => new DepartmentTaskReport
		{
			FromUtc = new DateTime(2026, 10, 1, 0, 0, 0, DateTimeKind.Utc), UntilUtc = new DateTime(2026, 10, 31, 0, 0, 0, DateTimeKind.Utc),
			Rows = { new DepartmentTaskReportRow { Label = "Alex Morgan", Created = 4, Completed = 2, AverageHoursToComplete = 1.5 } },
			Total = new DepartmentTaskReportRow { Label = "Total", Created = 4, Completed = 2, AverageHoursToComplete = 1.5 }
		};

		[Test]
		public void The_pdf_average_uses_the_subscribers_decimal_separator()
		{
			var html = DepartmentTaskScheduledReportService.Html(Report(), new Department { DepartmentId = 1, Name = "Springfield", TimeZone = "UTC" }, CultureInfo.GetCultureInfo("fr"));

			html.Should().Contain(">1,5<", "a French subscriber reads 1,5");
			html.Should().NotContain(">1.5<");
		}

		[Test]
		public void The_csv_and_excel_rows_stay_invariant()
		{
			var previous = CultureInfo.CurrentCulture;
			try
			{
				CultureInfo.CurrentCulture = CultureInfo.GetCultureInfo("fr");
				DepartmentTaskReportDocuments.Rows(Report()).Select(r => r[8]).Should().Equal("1.5", "1.5");
				DepartmentTaskReportDocuments.Rows(Report(), CultureInfo.GetCultureInfo("de")).Select(r => r[8]).Should().Equal("1,5", "1,5");
			}
			finally { CultureInfo.CurrentCulture = previous; }
		}
	}
}

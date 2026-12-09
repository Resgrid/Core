using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using FluentAssertions;
using Moq;
using NUnit.Framework;
using Resgrid.Model.Repositories;
using Resgrid.Model.WorkforcePay;
using Resgrid.Services;

namespace Resgrid.Tests.Shifts
{
	/// <summary>
	/// PR #602 review fix (fork C1, CR012): the worked callback hours are read for the period only (a date range the store applies before paging),
	/// and every page of the period is read, so a department's older lines never crowd the period's lines out of a capped read.
	/// </summary>
	[TestFixture]
	public class TimecardCallbackHoursSourcePr602C1Tests
	{
		private const int Dept = 7;

		[Test]
		public async Task Worked_hours_read_the_period_by_date_range_and_every_page_of_it()
		{
			var from = new DateTime(2030, 3, 1, 15, 30, 0);
			var to = new DateTime(2030, 4, 1, 2, 0, 0);
			var pages = new List<List<WorkforceTimeEntry>>
			{
				Enumerable.Range(0, TimecardCallbackHoursSource.Page).Select(i => Line(i % 2 == 0 ? "a" : "B", new DateTime(2030, 3, 2), 1m)).ToList(),
				new List<WorkforceTimeEntry>
				{
					Line("b", new DateTime(2030, 3, 31), 2.5m),
					Line("a", new DateTime(2030, 4, 1), 100m), // the range's end is exclusive: never counted
					Line(" ", new DateTime(2030, 3, 5), 7m)
				}
			};
			var filters = new List<object>();
			var skips = new List<int>();
			var rows = new Mock<IWorkforceRowRepository>();
			rows.Setup(r => r.ListAsync<WorkforceTimeEntry>(Dept, It.IsAny<object>(), It.IsAny<int>(), It.IsAny<int>(), false, It.IsAny<CancellationToken>()))
				.ReturnsAsync((int _, object filter, int skip, int take, bool _, CancellationToken _) =>
				{
					filters.Add(filter);
					skips.Add(skip);
					take.Should().Be(TimecardCallbackHoursSource.Page);
					var index = skip / TimecardCallbackHoursSource.Page;
					return index < pages.Count ? pages[index] : new List<WorkforceTimeEntry>();
				});

			var hours = await new TimecardCallbackHoursSource(rows.Object).GetWorkedHoursAsync(Dept, from, to);

			skips.Should().Equal(new[] { 0, TimecardCallbackHoursSource.Page }, "the short second page is the last");
			hours["a"].Should().Be(TimecardCallbackHoursSource.Page / 2);
			hours["b"].Should().Be(TimecardCallbackHoursSource.Page / 2 + 2.5m, "user ids compare without case");
			hours.Should().HaveCount(2);
			foreach (var filter in filters)
			{
				var range = filter.GetType().GetProperty("WorkDate").GetValue(filter).Should().BeOfType<WorkforceRowRange>().Subject;
				range.From.Should().Be(from.Date);
				range.Until.Should().Be(to.Date);
				((int[])filter.GetType().GetProperty("Source").GetValue(filter)).Should().BeEquivalentTo(new[] { (int)TimeEntrySources.Callback, (int)TimeEntrySources.Holdover });
				filter.GetType().GetProperty("IsExcluded").GetValue(filter).Should().Be(false);
			}
		}

		[Test]
		public async Task An_empty_period_reads_nothing()
		{
			var rows = new Mock<IWorkforceRowRepository>(MockBehavior.Strict);

			var hours = await new TimecardCallbackHoursSource(rows.Object).GetWorkedHoursAsync(Dept, new DateTime(2030, 3, 2), new DateTime(2030, 3, 2, 23, 0, 0));

			hours.Should().BeEmpty();
		}

		private static WorkforceTimeEntry Line(string userId, DateTime workDate, decimal hours) => new WorkforceTimeEntry
		{
			UserId = userId,
			WorkDate = workDate,
			Hours = hours,
			Source = (int)TimeEntrySources.Callback
		};
	}
}

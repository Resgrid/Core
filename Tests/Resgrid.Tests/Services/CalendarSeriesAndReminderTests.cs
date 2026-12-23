using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using FluentAssertions;
using Moq;
using NUnit.Framework;
using Resgrid.Model;
using Resgrid.Model.Helpers;

namespace Resgrid.Tests.Services
{
	/// <summary>Repeating events on dates some months do not have, and when a reminder is due. The department is in US Eastern time.</summary>
	[TestFixture]
	public class CalendarSeriesAndReminderTests : CalendarServiceTests.with_the_calendar_service
	{
		private static CalendarItem Item(DateTime startUtc, RecurrenceTypes recurrence) => new CalendarItem
		{
			CalendarItemId = 512, DepartmentId = 999, Title = "Drill", Start = DateTime.SpecifyKind(startUtc, DateTimeKind.Utc),
			End = DateTime.SpecifyKind(startUtc.AddHours(2), DateTimeKind.Utc), RecurrenceType = (int)recurrence
		};

		private async Task<List<DateTime>> LocalStartsAsync(CalendarItem item) =>
			(await _calendarService.CreateRecurrenceCalendarItemsAsync(item, item.Start.AddHours(-1))).Select(x => x.Start.TimeConverter(_testDepartment)).ToList();

		[Test]
		public async Task Monthly_on_the_31st_falls_on_the_last_day_of_a_shorter_month()
		{
			var item = Item(new DateTime(2027, 1, 31, 17, 30, 0), RecurrenceTypes.Monthly);
			item.RepeatOnDay = 31;

			var starts = await LocalStartsAsync(item);

			starts.Should().HaveCount(12);
			starts.Take(4).Select(x => x.Date).Should().Equal(new DateTime(2027, 2, 28), new DateTime(2027, 3, 31), new DateTime(2027, 4, 30), new DateTime(2027, 5, 31));
			starts.Should().OnlyContain(x => x.Hour == 12 && x.Minute == 30);
		}

		[Test]
		public async Task Monthly_on_the_last_friday_works_in_months_with_four_fridays()
		{
			var item = Item(new DateTime(2026, 12, 25, 17, 30, 0), RecurrenceTypes.Monthly);
			item.RepeatOnWeek = (int)RepeatOnMonthTypes.Last;
			item.RepeatOnDay = (int)DayOfWeek.Friday;

			var starts = await LocalStartsAsync(item);

			starts.Should().HaveCount(12);
			starts.Should().OnlyContain(x => x.DayOfWeek == DayOfWeek.Friday && x.AddDays(7).Month != x.Month);
		}

		[Test]
		public async Task Yearly_repeats_on_the_local_date_and_february_29_on_the_28th()
		{
			// 9 PM on April 20 in the department, already April 21 in UTC.
			(await LocalStartsAsync(Item(new DateTime(2027, 4, 21, 1, 0, 0), RecurrenceTypes.Yearly))).First().Should().Be(new DateTime(2028, 4, 20, 21, 0, 0));
			(await LocalStartsAsync(Item(new DateTime(2028, 2, 29, 17, 0, 0), RecurrenceTypes.Yearly))).First().Date.Should().Be(new DateTime(2029, 2, 28));
		}

		[Test]
		public async Task A_reminder_is_due_in_the_pass_before_its_time_or_shortly_after_a_missed_one()
		{
			var now = new DateTime(2026, 12, 20, 12, 0, 0, DateTimeKind.Utc);
			CalendarItem Due(int id, int minutesFromNow) => new CalendarItem
			{
				CalendarItemId = id, DepartmentId = 999, Reminder = (int)CalendarItemReminderTypes.FiveMinutes, Start = now.AddMinutes(minutesFromNow + 5)
			};
			_calendarItemRepositoryMock.Setup(x => x.GetAllCalendarItemsToNotifyAsync(It.IsAny<DateTime>()))
				.ReturnsAsync(new List<CalendarItem> { Due(1, 28), Due(2, 6), Due(3, 5), Due(4, 0), Due(5, -29), Due(6, -31) });

			var due = await _calendarService.GetCalendarItemsToNotifyAsync(now);

			due.Select(x => x.CalendarItemId).Should().Equal(3, 4, 5);
		}
	}
}

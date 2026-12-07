using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using FluentAssertions;
using Moq;
using NUnit.Framework;
using Resgrid.Model.Lms;
using Resgrid.Model.Services;
using Resgrid.Services;

namespace Resgrid.Tests.Services
{
	/// <summary>
	/// Shifts SM1 (SF-22): the LMS side of the roster's class-session port. Only enrolled members asked about, only live sessions that
	/// overlap the window; instants come back as UTC.
	/// </summary>
	[TestFixture]
	public class LmsRosterTrainingBookingsTests
	{
		private const int DepartmentId = 4;
		private static readonly DateTime From = new DateTime(2026, 5, 1, 0, 0, 0, DateTimeKind.Utc);
		private static readonly DateTime To = new DateTime(2026, 5, 2, 0, 0, 0, DateTimeKind.Utc);

		[Test]
		public async Task Only_enrolled_members_on_live_overlapping_sessions_are_booked()
		{
			var classes = new Mock<ILmsClassService>();
			classes.Setup(x => x.GetSessionsAsync(DepartmentId, From, To)).ReturnsAsync(new List<LmsClassSession>
			{
				new LmsClassSession { LmsClassSessionId = 1, Title = "Pump ops", StartsOn = From.AddHours(9), EndsOn = From.AddHours(12) },
				new LmsClassSession { LmsClassSessionId = 2, Title = "Cancelled", StartsOn = From.AddHours(9), EndsOn = From.AddHours(12), CancelledOn = From },
				new LmsClassSession { LmsClassSessionId = 3, Title = "Tomorrow", StartsOn = To.AddHours(1), EndsOn = To.AddHours(3) }
			});
			classes.Setup(x => x.GetEnrollmentsAsync(DepartmentId, It.IsAny<IEnumerable<int>>()))
				.ReturnsAsync((int _, IEnumerable<int> ids) => new List<LmsClassEnrollment>
				{
					new LmsClassEnrollment { LmsClassSessionId = 1, UserId = "ALICE", Status = (int)LmsClassEnrollmentStatuses.Enrolled },
					new LmsClassEnrollment { LmsClassSessionId = 1, UserId = "bob", Status = (int)LmsClassEnrollmentStatuses.Waitlisted },
					new LmsClassEnrollment { LmsClassSessionId = 1, UserId = "carol", Status = (int)LmsClassEnrollmentStatuses.Enrolled }
				}.Where(e => ids.Contains(e.LmsClassSessionId)).ToList());

			var bookings = await new LmsRosterTrainingBookings(classes.Object).GetBookingsAsync(DepartmentId, From, To, new List<string> { "alice", "bob" });

			var booking = bookings.Should().ContainSingle().Subject;
			booking.UserId.Should().Be("ALICE");
			booking.SessionId.Should().Be(1);
			booking.Title.Should().Be("Pump ops");
			booking.StartsOnUtc.Should().Be(From.AddHours(9));
			booking.StartsOnUtc.Kind.Should().Be(DateTimeKind.Utc);
			booking.EndsOnUtc.Should().Be(From.AddHours(12));
		}

		[Test]
		public async Task No_members_means_no_reads()
		{
			var classes = new Mock<ILmsClassService>(MockBehavior.Strict);

			var bookings = await new LmsRosterTrainingBookings(classes.Object).GetBookingsAsync(DepartmentId, From, To, new List<string>());

			bookings.Should().BeEmpty();
		}
	}
}

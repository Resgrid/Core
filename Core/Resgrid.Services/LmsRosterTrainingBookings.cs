using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using Resgrid.Model.Lms;
using Resgrid.Model.Roster;
using Resgrid.Model.Services;

namespace Resgrid.Services
{
	/// <summary>
	/// The LMS side of the roster's class-session port (SF-22): enrolled members on live sessions overlapping a window. Lives in the LMS
	/// layer so the roster never references LMS types.
	/// </summary>
	public class LmsRosterTrainingBookings : IRosterTrainingBookings
	{
		private readonly ILmsClassService _lmsClassService;

		public LmsRosterTrainingBookings(ILmsClassService lmsClassService)
		{
			_lmsClassService = lmsClassService;
		}

		public async Task<List<RosterTrainingBooking>> GetBookingsAsync(int departmentId, DateTime fromUtc, DateTime toUtc, ICollection<string> userIds)
		{
			var bookings = new List<RosterTrainingBooking>();
			if (departmentId <= 0 || userIds == null || userIds.Count == 0 || toUtc <= fromUtc)
				return bookings;

			var sessions = ((await _lmsClassService.GetSessionsAsync(departmentId, fromUtc, toUtc)) ?? new List<LmsClassSession>())
				.Where(x => x != null && !x.CancelledOn.HasValue && x.EndsOn > x.StartsOn && x.StartsOn < toUtc && x.EndsOn > fromUtc)
				.GroupBy(x => x.LmsClassSessionId)
				.ToDictionary(x => x.Key, x => x.First());
			if (sessions.Count == 0)
				return bookings;

			var wanted = new HashSet<string>(userIds.Where(x => x != null), StringComparer.OrdinalIgnoreCase);
			foreach (var enrollment in (await _lmsClassService.GetEnrollmentsAsync(departmentId, sessions.Keys) ?? new List<LmsClassEnrollment>())
				         .Where(x => x?.UserId != null && x.Status == (int)LmsClassEnrollmentStatuses.Enrolled && wanted.Contains(x.UserId) &&
				                     sessions.ContainsKey(x.LmsClassSessionId)))
			{
				var session = sessions[enrollment.LmsClassSessionId];
				bookings.Add(new RosterTrainingBooking
				{
					UserId = enrollment.UserId,
					SessionId = session.LmsClassSessionId,
					Title = session.Title,
					StartsOnUtc = DateTime.SpecifyKind(session.StartsOn, DateTimeKind.Utc),
					EndsOnUtc = DateTime.SpecifyKind(session.EndsOn, DateTimeKind.Utc)
				});
			}

			return bookings;
		}
	}
}

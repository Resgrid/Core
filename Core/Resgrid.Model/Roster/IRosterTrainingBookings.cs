using System;
using System.Collections.Generic;
using System.Threading.Tasks;

namespace Resgrid.Model.Roster
{
	/// <summary>
	/// The roster's port for class sessions a member is booked on (SF-22 overlap check). The roster is baseline code and never depends on
	/// LMS types (the LMS can stay dark or be removed, LmsRulesTests §17.3); the LMS layer implements this port over its own class service.
	/// </summary>
	public interface IRosterTrainingBookings
	{
		/// <summary>
		/// Live (not cancelled) sessions in the department that overlap [fromUtc, toUtc), one row per enrolled member in
		/// <paramref name="userIds"/>. Never null.
		/// </summary>
		Task<List<RosterTrainingBooking>> GetBookingsAsync(int departmentId, DateTime fromUtc, DateTime toUtc, ICollection<string> userIds);
	}

	/// <summary>One member's place on one class session, in UTC.</summary>
	public class RosterTrainingBooking
	{
		public string UserId { get; set; }

		public int SessionId { get; set; }

		public string Title { get; set; }

		public DateTime StartsOnUtc { get; set; }

		public DateTime EndsOnUtc { get; set; }
	}
}

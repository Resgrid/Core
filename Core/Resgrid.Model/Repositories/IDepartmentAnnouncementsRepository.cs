using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using Resgrid.Model.Announcements;

namespace Resgrid.Model.Repositories
{
	/// <summary>Department announcements, their audience rules and the members' acknowledgements (M0511).</summary>
	public interface IDepartmentAnnouncementsRepository : IRepository<DepartmentAnnouncement>
	{
		/// <summary>The department's announcements with their audiences, newest start first.</summary>
		Task<List<DepartmentAnnouncement>> GetForDepartmentAsync(int departmentId, CancellationToken cancellationToken = default);

		/// <summary>One announcement of the department with its audience; null when there is none.</summary>
		Task<DepartmentAnnouncement> GetAsync(int departmentId, int announcementId, CancellationToken cancellationToken = default);

		/// <summary>Showing at <paramref name="utcNow"/> and not closed by the member at the current revision, oldest start first, with audiences.</summary>
		Task<List<DepartmentAnnouncement>> GetUnacknowledgedAsync(int departmentId, string userId, DateTime utcNow, CancellationToken cancellationToken = default);

		/// <summary>Announcements scheduled or showing at <paramref name="utcNow"/>.</summary>
		Task<int> CountOpenAsync(int departmentId, DateTime utcNow, CancellationToken cancellationToken = default);

		/// <summary>Inserts the announcement with its audience in one transaction.</summary>
		Task<DepartmentAnnouncement> CreateAsync(DepartmentAnnouncement announcement, CancellationToken cancellationToken = default);

		/// <summary>
		/// Writes the text, times, push request and audience, raising the revision in the database when <paramref name="showAgain"/>.
		/// SendPush asks for a push, once more when one was already sent; without it a push not sent yet is called off. False when it was
		/// withdrawn or ended meanwhile.
		/// </summary>
		Task<bool> UpdateContentAsync(DepartmentAnnouncement announcement, bool showAgain, DateTime utcNow, CancellationToken cancellationToken = default);

		/// <summary>False when it is not the department's or was already withdrawn.</summary>
		Task<bool> WithdrawAsync(int departmentId, int announcementId, string userId, DateTime utcNow, CancellationToken cancellationToken = default);

		/// <summary>Records that a member closed a revision. Repeats are harmless: the first time is kept.</summary>
		Task AcknowledgeAsync(DepartmentAnnouncementAck ack, CancellationToken cancellationToken = default);

		/// <summary>The acknowledgements of one revision.</summary>
		Task<List<DepartmentAnnouncementAck>> GetAcksAsync(int departmentId, int announcementId, int revision, CancellationToken cancellationToken = default);

		/// <summary>How many members closed the current revision, by announcement id (none = absent).</summary>
		Task<Dictionary<int, int>> GetAckCountsAsync(int departmentId, CancellationToken cancellationToken = default);

		/// <summary>Showing announcements of every department whose push is still to be sent.</summary>
		Task<List<DepartmentAnnouncement>> GetPushDueAsync(DateTime utcNow, int take, CancellationToken cancellationToken = default);

		/// <summary>Takes the push of one announcement for this worker. False when another took it, or it stopped showing meanwhile.</summary>
		Task<bool> TryClaimPushAsync(int announcementId, DateTime utcNow, CancellationToken cancellationToken = default);
	}
}

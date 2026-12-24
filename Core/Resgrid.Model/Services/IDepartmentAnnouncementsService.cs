using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using Resgrid.Model.Announcements;

namespace Resgrid.Model.Services
{
	/// <summary>
	/// Department announcements: a publisher writes a message and each member it is for sees it full screen in the apps until they tap to
	/// continue. The service enforces who may publish; the controllers only shape input and output.
	/// </summary>
	public interface IDepartmentAnnouncementsService
	{
		/// <summary>Whether the user may publish, edit and withdraw announcements and read receipts (Publish Announcements, 157, or a department admin).</summary>
		Task<bool> CanPublishAsync(int departmentId, string userId);

		/// <summary>The announcements the member still has to close, oldest start first.</summary>
		Task<List<DepartmentAnnouncement>> GetActiveForUserAsync(int departmentId, string userId, CancellationToken cancellationToken = default);

		/// <summary>
		/// Records that the member closed a revision. <paramref name="acknowledgedOnUtc"/> is the device's time when it was offline; a time in
		/// the future or before the announcement existed becomes now. False when the department has no such announcement or revision.
		/// </summary>
		Task<bool> AcknowledgeAsync(int departmentId, string userId, int announcementId, int revision, DateTime? acknowledgedOnUtc, CancellationToken cancellationToken = default);

		/// <summary>Every announcement of the department, newest start first; null when the user may not publish.</summary>
		Task<List<DepartmentAnnouncement>> GetAllAsync(int departmentId, string userId, CancellationToken cancellationToken = default);

		/// <summary>How many members closed the current revision, by announcement id. For publishers; empty otherwise.</summary>
		Task<Dictionary<int, int>> GetAckCountsAsync(int departmentId, string userId, CancellationToken cancellationToken = default);

		/// <summary>Who has and has not closed one announcement; null when there is none or the user may not publish.</summary>
		Task<DepartmentAnnouncementReceipts> GetReceiptsAsync(int departmentId, string userId, int announcementId, CancellationToken cancellationToken = default);

		/// <summary>Publishes a new announcement, or edits one that is scheduled or showing.</summary>
		Task<DepartmentAnnouncementResult> SaveAsync(int departmentId, DepartmentAnnouncementInput input, DepartmentAnnouncementActor actor, CancellationToken cancellationToken = default);

		Task<DepartmentAnnouncementResult> WithdrawAsync(int departmentId, int announcementId, DepartmentAnnouncementActor actor, CancellationToken cancellationToken = default);

		/// <summary>Worker 110: sends the pushes that are due, each claimed first so two hosts never send one twice. Returns how many announcements were pushed.</summary>
		Task<int> SendDuePushesAsync(DateTime utcNow, CancellationToken cancellationToken = default);
	}
}

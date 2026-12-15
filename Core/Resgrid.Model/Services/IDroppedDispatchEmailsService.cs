using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;

namespace Resgrid.Model.Services
{
	/// <summary>
	/// Dispatch emails that reached a department's (or a group's) dispatch address and did not become a call (M0503), so the
	/// department can see on its CAD updates page that they arrived, and test them against its email format.
	/// </summary>
	public interface IDroppedDispatchEmailsService
	{
		/// <summary>
		/// Records one dropped email. Fails open: never throws and never waits on the caller's cancellation, so the inbound answer
		/// (403) is the same whether or not the row could be written. False when it could not. <c>departmentGroupId</c> is the group whose
		/// dispatch address the email reached; null for the department's own address.
		/// </summary>
		Task<bool> RecordAsync(int departmentId, int? departmentGroupId, CallEmailUpdateSources source, int formatType, DroppedDispatchEmailReasons reason,
			CallEmail email);

		/// <summary>
		/// The department's newest <paramref name="take"/> dropped emails, newest first; null when they could not be read (logged),
		/// so a page can say so instead of showing an empty list. Never throws.
		/// </summary>
		Task<List<DroppedDispatchEmail>> GetRecentForDepartmentAsync(int departmentId, int take = DroppedDispatchEmailsDefaults.PageSize,
			CancellationToken cancellationToken = default);

		/// <summary>Deletes rows past the retention; the CleanOIDC worker (command 13) runs it.</summary>
		Task<int> PurgeExpiredAsync(CancellationToken cancellationToken = default);
	}

	public static class DroppedDispatchEmailsDefaults
	{
		/// <summary>How many dropped emails the CAD updates page lists.</summary>
		public const int PageSize = 25;

		/// <summary>Days a dropped email is kept.</summary>
		public const int RetentionDays = 14;
	}
}

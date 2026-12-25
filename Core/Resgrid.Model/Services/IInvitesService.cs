using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;

namespace Resgrid.Model.Services
{
	/// <summary>What <see cref="IInvitesService.CreateJoinInviteAsync"/> did.</summary>
	public enum JoinInviteResult
	{
		Sent = 0,
		/// <summary>An invitation to that address is still waiting for an answer; nothing was sent.</summary>
		AlreadyPending = 1,
		/// <summary>The department's daily cap on emails to typed addresses refused it; nothing was saved or sent.</summary>
		LimitReached = 2
	}

	/// <summary>
	/// Interface IInvitesService
	/// </summary>
	public interface IInvitesService
	{
		/// <summary>
		/// Gets all invites for department asynchronous.
		/// </summary>
		/// <param name="departmentId">The department identifier.</param>
		/// <returns>Task&lt;List&lt;Invite&gt;&gt;.</returns>
		Task<List<Invite>> GetAllInvitesForDepartmentAsync(int departmentId);

		/// <summary>
		/// Creates the invites asynchronous.
		/// </summary>
		/// <param name="department">The department.</param>
		/// <param name="addingUserId">The adding user identifier.</param>
		/// <param name="emailAddresses">The email addresses.</param>
		/// <param name="cancellationToken">The cancellation token that can be used by other objects or threads to receive notice of cancellation.</param>
		/// <returns>
		/// False when the batch would pass the department's daily cap on emails to typed addresses
		/// (<see cref="IDepartmentAbuseLimiter.TryAcquireExternalEmailAsync"/>); no invite is then saved or sent.
		/// </returns>
		Task<bool> CreateInvitesAsync(Department department, string addingUserId, List<string> emailAddresses, CancellationToken cancellationToken = default(CancellationToken));

		/// <summary>
		/// Invites the owner of an existing Resgrid account to join the department. They become a member only when they sign in to
		/// that account and accept (<see cref="IImportActivationService.AcceptJoinInvitationAsync"/>).
		/// </summary>
		Task<JoinInviteResult> CreateJoinInviteAsync(Department department, string addingUserId, string emailAddress, CancellationToken cancellationToken = default(CancellationToken));

		/// <summary>
		/// Gets the invite by code asynchronous.
		/// </summary>
		/// <param name="inviteCode">The invite code.</param>
		/// <returns>Task&lt;Invite&gt;.</returns>
		Task<Invite> GetInviteByCodeAsync(Guid inviteCode);

		/// <summary>
		/// Completes the invite asynchronous.
		/// </summary>
		/// <param name="inviteCode">The invite code.</param>
		/// <param name="userId">The user identifier.</param>
		/// <param name="cancellationToken">The cancellation token that can be used by other objects or threads to receive notice of cancellation.</param>
		/// <returns>Task&lt;Invite&gt;.</returns>
		Task<Invite> CompleteInviteAsync(Guid inviteCode, string userId, CancellationToken cancellationToken = default(CancellationToken));

		/// <summary>
		/// Resends the invite asynchronous.
		/// </summary>
		/// <param name="inviteId">The invite identifier.</param>
		/// <param name="cancellationToken">The cancellation token that can be used by other objects or threads to receive notice of cancellation.</param>
		/// <returns>
		/// True when the invite was sent again; false when it does not exist or the department's daily cap on emails to typed
		/// addresses (<see cref="IDepartmentAbuseLimiter.TryAcquireExternalEmailAsync"/>) refused it.
		/// </returns>
		Task<bool> ResendInviteAsync(int inviteId, CancellationToken cancellationToken = default(CancellationToken));

		/// <summary>
		/// Deletes the invite asynchronous.
		/// </summary>
		/// <param name="inviteId">The invite identifier.</param>
		/// <param name="cancellationToken">The cancellation token that can be used by other objects or threads to receive notice of cancellation.</param>
		/// <returns>Task&lt;System.Boolean&gt;.</returns>
		Task<bool> DeleteInviteAsync(int inviteId, CancellationToken cancellationToken = default(CancellationToken));

		/// <summary>
		/// Gets the invite by identifier asynchronous.
		/// </summary>
		/// <param name="inviteId">The invite identifier.</param>
		/// <returns>Task&lt;Invite&gt;.</returns>
		Task<Invite> GetInviteByIdAsync(int inviteId);

		/// <summary>
		/// Gets the invite by email asynchronous.
		/// </summary>
		/// <param name="emailAddress">The email address.</param>
		/// <returns>Task&lt;Invite&gt;.</returns>
		Task<Invite> GetInviteByEmailAsync(string emailAddress);
	}
}
